using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Channel;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.P2PShare.Native;

/// <summary>Reconciles metadata-only Jellyfin libraries after manual and scheduled sync.</summary>
public sealed class NativeLibraries(
    NativeCatalog catalog, ManifestCache cache, ILibraryManager library, CacheStore store,
    IMediaSourceManager sources, IProviderManager providers, IDirectoryService directories)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal static Guid? DedicatedFolder(IEnumerable<VirtualFolderInfo> folders, string path)
    {
        var folder = folders.FirstOrDefault(f => f.Locations is [var root] && root == path);
        return Guid.TryParse(folder?.ItemId, out var id) && id != Guid.Empty ? id : null;
    }

    // Use Jellyfin's own folder query without presentation grouping. Otherwise
    // incomplete entries collapse into a single row precisely when counting matters.
    private IEnumerable<BaseItem> Indexed()
    {
        var folders = library.GetVirtualFolders(false);
        foreach (var name in new[] { NativeFiles.Movies, NativeFiles.Shows })
        {
            var path = Path.Combine(catalog.Root, name);
            if (DedicatedFolder(folders, path) is not { } id || library.GetItemById(id) is not Folder folder)
                continue;
            var rows = folder.GetItemList(new InternalItemsQuery
            {
                Recursive = true,
                GroupByPresentationUniqueKey = false,
                IncludeItemTypes = [name == NativeFiles.Movies ? BaseItemKind.Movie : BaseItemKind.Episode]
            });
            foreach (var item in rows)
                if (catalog.Owns(item.Path)) yield return item;
        }
    }

    internal object Coverage()
    {
        var rows = Indexed().ToList();
        return new
        {
            Movies = rows.Count(i => i is MediaBrowser.Controller.Entities.Movies.Movie),
            Episodes = rows.Count(i => i is MediaBrowser.Controller.Entities.TV.Episode),
            Images = rows.Count(i => i.HasImage(ImageType.Primary)),
            Total = rows.Count
        };
    }

    internal async Task<string?> SyncAsync(PluginConfiguration config, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!config.EnableNativeLibraries && !Directory.Exists(catalog.Root))
            {
                return null;
            }

            if (config.EnableNativeLibraries && sources is not NativeSources)
            {
                throw new InvalidOperationException("Native playback requires the Jellyfin 12.4 media source registration.");
            }

            var files = new NativeFiles(catalog.Root);
            if (config.EnableNativeLibraries)
            {
                var entries = config.Peers.Where(p => p.Enabled)
                    .SelectMany(p => cache.GetCurrentItems(p.ResolvePeerId())
                        .Where(NativeCatalog.CanIndex).Select(row => (Row: row, Hide: p.HideOwnedItems)))
                    .ToList();

                // Don't count yesterday's projection as a local copy of itself.
                var owned = new LocalOwnershipIndex(
                    entries.Where(e => e.Hide).Select(e => e.Row.Item),
                    query => library.GetItemList(query),
                    store.ListImportedPaths(),
                    path => library.FindByPath(path, false),
                    catalog.Owns);

                foreach (var (row, hide) in entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (!hide || owned.Find(row.Item) is null)
                    {
                        files.Add(row);
                    }
                }
            }

            token.ThrowIfCancellationRequested();
            files.Prune();
            foreach (var path in files.ChangedPaths)
            {
                directories.Invalidate(path);
            }

            var changed = files.Changed;
            changed |= await EnsureLibrary(NativeFiles.Movies, "Shared Movies", CollectionTypeOptions.movies, files.MovieCount).ConfigureAwait(false);
            changed |= await EnsureLibrary(NativeFiles.Shows, "Shared Shows", CollectionTypeOptions.tvshows, files.EpisodeCount).ConfigureAwait(false);
            if (changed)
            {
                // In 12.4 the initial refresh saves the presentation key only after
                // remote images finish. Without it, hundreds of new movies collapse
                // into a single result. Queue local metadata for BOTH libraries first.
                var folders = library.GetVirtualFolders(false);
                var targets = new List<(Guid Id, string Folder)>();
                var fallback = false;
                foreach (var name in new[] { NativeFiles.Movies, NativeFiles.Shows })
                {
                    var path = Path.Combine(catalog.Root, name);
                    if (!files.ChangedPaths.Any(p => p.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    if (DedicatedFolder(folders, path) is { } id)
                    {
                        targets.Add((id, name));
                        providers.QueueRefresh(id, new MetadataRefreshOptions(directories)
                        {
                            ImageRefreshMode = MetadataRefreshMode.None
                        }, RefreshPriority.High);
                    }
                    else
                    {
                        // Jellyfin can lag behind AddVirtualFolder. Never apply
                        // special refresh options to a mixed or unrelated library.
                        fallback = true;
                    }
                }

                if (fallback || targets.Count == 0)
                {
                    library.QueueLibraryScan();
                }

                // Revisit missing art after metadata, without replacing existing
                // images or re-running other metadata providers.
                if (config.EnableNativeLibraries)
                {
                    foreach (var (id, folder) in targets)
                    {
                        QueueImages(id, RefreshPriority.Normal);
                        if (folder == NativeFiles.Movies && files.MovieCount > 0)
                        {
                            // NativeMetadata offers only the primary image on a
                            // posterless movie. This pass fills secondary artwork.
                            QueueImages(id, RefreshPriority.Low);
                        }
                    }
                }
            }

            else if (config.EnableNativeLibraries && files.PosterPaths.Count > 0)
            {
                // A failed fetch does not change the peer's ETag. Retry only
                // missing primary images advertised in the current snapshot.
                foreach (var item in Indexed())
                {
                    token.ThrowIfCancellationRequested();
                    if (!item.HasImage(ImageType.Primary) && files.PosterPaths.Contains(item.Path))
                        QueueImages(item.Id, RefreshPriority.Normal);
                }
            }

            // Jellyfin keeps existing artwork during an ordinary scan. Replace it only
            // when the peer actually changes the image tags for an indexed item.
            foreach (var path in files.RefreshArtwork)
            {
                var parent = Path.GetFileName(path) == NativeCatalog.ParentMarker;
                if (library.FindByPath(parent ? Path.GetDirectoryName(path)! : path, parent) is { } item)
                {
                    providers.QueueRefresh(item.Id, new MetadataRefreshOptions(directories)
                    {
                        ImageRefreshMode = MetadataRefreshMode.FullRefresh,
                        ReplaceAllImages = true
                    }, RefreshPriority.Low);
                }
            }

            if (!config.EnableNativeLibraries)
            {
                return changed ? "Shared library entries removed. Library scan queued." : null;
            }

            var movies = files.MovieCount == 1 ? "1 movie" : $"{files.MovieCount} movies";
            var episodes = files.EpisodeCount == 1 ? "1 episode" : $"{files.EpisodeCount} episodes";
            return $"{movies} and {episodes}. " + (changed ? "Library scan queued." : "Libraries up to date.");

            void QueueImages(Guid id, RefreshPriority priority)
                => providers.QueueRefresh(id, new MetadataRefreshOptions(directories)
                {
                    MetadataRefreshMode = MetadataRefreshMode.None,
                    ImageRefreshMode = MetadataRefreshMode.FullRefresh
                }, priority);

            async Task<bool> EnsureLibrary(string folder, string name, CollectionTypeOptions type, int count)
            {
                var path = Path.Combine(catalog.Root, folder);
                if (count == 0 || library.GetVirtualFolders(false).Any(f => f.Locations.Contains(path, StringComparer.Ordinal)))
                {
                    return false;
                }

                var options = new LibraryOptions
                {
                    PathInfos = [new MediaPathInfo(path)],
                    EnableAutomaticSeriesGrouping = false,
                    TypeOptions = new[] { "Movie", "Series", "Season", "Episode" }
                        .Select(kind => new TypeOptions
                        {
                            Type = kind,
                            MetadataFetchers = [NativeMetadata.ProviderName],
                            ImageFetchers = [NativeMetadata.ProviderName]
                        }).ToArray()
                };
                await library.AddVirtualFolder(name, type, options, refreshLibrary: false).ConfigureAwait(false);
                return true;
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
