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

            var changed = files.Changed;
            changed |= await EnsureLibrary(NativeFiles.Movies, "Shared Movies", CollectionTypeOptions.movies, files.MovieCount).ConfigureAwait(false);
            changed |= await EnsureLibrary(NativeFiles.Shows, "Shared Shows", CollectionTypeOptions.tvshows, files.EpisodeCount).ConfigureAwait(false);
            if (changed)
            {
                library.QueueLibraryScan();
            }

            if (!config.EnableNativeLibraries)
            {
                return changed ? "Shared library entries removed. Library scan queued." : null;
            }

            var movies = files.MovieCount == 1 ? "1 movie" : $"{files.MovieCount} movies";
            var episodes = files.EpisodeCount == 1 ? "1 episode" : $"{files.EpisodeCount} episodes";
            return $"{movies} and {episodes}. " + (changed ? "Library scan queued." : "Libraries up to date.");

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
