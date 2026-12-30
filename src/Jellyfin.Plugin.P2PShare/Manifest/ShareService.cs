using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Storage;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Manifest;

/// <summary>
/// Builds the manifest of items we are willing to serve to peers.
/// </summary>
/// <remarks>
/// design-decisions §4 / §11: the manifest is a convenience layer. The <b>security boundary is the
/// library grant</b> (<c>UserPolicy.EnabledFolders</c>), which Jellyfin enforces server-side
/// regardless of plugin correctness. Everything here assumes the caller has already been
/// authenticated by Jellyfin and can only see the libraries granted to its account.
/// </remarks>
public sealed class ShareService
{
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly IImageProcessor _imageProcessor;
    private readonly ILogger<ShareService> _logger;
    private readonly StateStore _stateStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="ShareService"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="mediaSourceManager">Media source manager, for stream metadata.</param>
    /// <param name="imageProcessor">Computes the artwork cache tags peers use.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="stateStore">State database.</param>
    public ShareService(
        ILibraryManager libraryManager,
        IMediaSourceManager mediaSourceManager,
        IImageProcessor imageProcessor,
        ILogger<ShareService> logger,
        StateStore stateStore)
    {
        _libraryManager = libraryManager;
        _mediaSourceManager = mediaSourceManager;
        _imageProcessor = imageProcessor;
        _logger = logger;
        _stateStore = stateStore;
    }

    /// <summary>
    /// Builds the manifest advertised to peers.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The manifest payload.</returns>
    /// <remarks>
    /// Equivalent to calling the account-aware overload with a <see langword="null"/> grant, which
    /// means "every shared library". Callers that know which account is asking should use the
    /// overload instead, so the manifest is scoped to that account's own grant.
    /// </remarks>
    public Task<ManifestDocument> BuildAsync(
        PluginConfiguration configuration,
        CancellationToken cancellationToken)
        => BuildAsync(configuration, null, cancellationToken);

    /// <summary>
    /// Builds the manifest advertised to a specific peer account.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="grantedLibraryIds">
    /// The library ids the requesting account has been granted, or <see langword="null"/> to
    /// advertise every shared library (the historical, account-agnostic behaviour).
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The manifest payload.</returns>
    /// <remarks>
    /// <para>
    /// design-decisions §3.5: the server's share list is not the same thing as any one peer's grant. A
    /// peer account is granted a <em>subset</em> of the shared libraries, and the manifest must
    /// reflect that subset. Building from <c>Share.LibraryIds</c> alone handed a peer granted only
    /// library A the names, paths, provider ids and artwork tags of libraries B and C as well —
    /// a metadata and path disclosure. File bytes were never at risk
    /// (<c>PeerBlobController.IsInSharedLibrary</c> re-checks the grant), but the manifest told
    /// that account what exists.
    /// </para>
    /// <para>
    /// This is defence in depth, exactly like the blob route:
    /// <see cref="Peers.PeerAccessValidator.IsAuthorizedPeer(ClaimsPrincipal?, PluginConfiguration?, out string)"/>
    /// already rejects an account whose grant is not a subset of the shared list, so in the
    /// intended configuration the intersection below is a no-op. It exists so a future caller, a
    /// partially-configured account, or a validator regression cannot silently turn a
    /// per-library grant into a whole-server one.
    /// </para>
    /// <para>
    /// The intersection can only ever <em>shrink</em> the set. A granted id that this server does
    /// not share is dropped rather than honoured: an unshared library must never become visible
    /// merely because an account happens to list it.
    /// </para>
    /// </remarks>
    public async Task<ManifestDocument> BuildAsync(
        PluginConfiguration configuration,
        IEnumerable<Guid>? grantedLibraryIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var items = new List<ManifestItem>();
        var parents = new Dictionary<Guid, ManifestParent>();

        foreach (var libraryId in ResolveSharedLibraries(configuration, grantedLibraryIds))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var folder = _libraryManager.GetItemById(libraryId);
            if (folder is null)
            {
                _logger.LogWarning("Shared library {LibraryId} no longer exists; skipping", libraryId);
                continue;
            }

            // One synchronous stat per file over a distant NFS mount can outlast the
            // reverse proxy timeout. Overlap only the file metadata reads. Keep
            // Jellyfin's library traversal, metadata services, hashes and output in order.
            var options = new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = cancellationToken };
            foreach (var batch in EnumerateShareableItems(folder).Chunk(128))
            {
                var files = new FileInfo?[batch.Length];
                await Parallel.ForEachAsync(Enumerable.Range(0, batch.Length), options, (index, _) =>
                {
                    files[index] = ReadFileInfo(batch[index].Path);
                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);

                for (var index = 0; index < batch.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (files[index] is not { } file)
                    {
                        continue;
                    }

                    var manifestItem = await BuildItemAsync(batch[index], file, folder.Path, configuration, parents, cancellationToken)
                        .ConfigureAwait(false);
                    items.Add(manifestItem);
                }
            }
        }

        return new ManifestDocument
        {
            GeneratedAtUtc = DateTime.UtcNow,
            Items = items
        };
    }

    /// <summary>
    /// Works out which libraries a manifest may enumerate.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="grantedLibraryIds">The requesting account's grant, or null for "all shared".</param>
    /// <returns>The library ids to walk, in the order configured.</returns>
    /// <remarks>
    /// <para>
    /// Order is preserved from the shared list rather than from the grant, so the manifest stays
    /// stable across calls that differ only in how the caller enumerated the account's folders
    /// (Jellyfin stores <c>EnabledFolders</c> as an unordered preference).
    /// </para>
    /// <para>
    /// A null grant keeps the historical behaviour and <b>not</b> an empty one: an absent grant
    /// means "no account was named", whereas an empty grant means "this account may see nothing".
    /// Collapsing the two would either leak everything to an ungranted account or break every
    /// caller that predates the account-aware path.
    /// </para>
    /// </remarks>
    internal static IReadOnlyList<Guid> ResolveSharedLibraries(
        PluginConfiguration configuration,
        IEnumerable<Guid>? grantedLibraryIds)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var shared = configuration.Share.LibraryIds;
        if (grantedLibraryIds is null)
        {
            // A copy rather than the live list: the caller must not be able to mutate the server's
            // sharing configuration by way of a return value.
            return shared.ToList();
        }

        var granted = grantedLibraryIds.ToHashSet();

        // Iterating `shared` (not `granted`) is what makes this an intersection and not a union:
        // an id that is granted but unshared is simply never reached.
        var scoped = new List<Guid>(shared.Count);
        foreach (var libraryId in shared)
        {
            if (granted.Contains(libraryId))
            {
                scoped.Add(libraryId);
            }
        }

        return scoped;
    }

    private IEnumerable<BaseItem> EnumerateShareableItems(BaseItem folder)
    {
        // Recursive walk over real library items. Channels and virtual items are skipped:
        // we only ever serve bytes that exist on disk.
        if (folder is not Folder folderItem)
        {
            yield break;
        }

        foreach (var child in folderItem.GetRecursiveChildren())
        {
            // design-decisions §5: embedded subtitles only, and no sidecar sharing. A file that is
            // itself a subtitle is not a media item.
            if ((child is Video or MediaBrowser.Controller.Entities.Audio.Audio)
                && IsShareablePath(child.Path))
            {
                yield return child;
            }
        }
    }

    internal static bool IsShareablePath(string? path)
        => !string.Equals(Path.GetExtension(path), ".strm", StringComparison.OrdinalIgnoreCase);

    private FileInfo? ReadFileInfo(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info : null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            _logger.LogWarning(ex, "Cannot stat {Path}; skipping from manifest", path);
            return null;
        }
    }

    private async Task<ManifestItem> BuildItemAsync(
        BaseItem item,
        FileInfo info,
        string? libraryRoot,
        PluginConfiguration configuration,
        Dictionary<Guid, ManifestParent> parents,
        CancellationToken cancellationToken)
    {
        var path = item.Path!;
        var relative = BuildRelativePath(libraryRoot, path);
        var signature = ContentIdentity.ComputeSignature(relative, info.Length, info.LastWriteTimeUtc);

        var manifestItem = new ManifestItem
        {
            ItemId = item.Id.ToString("N", CultureInfo.InvariantCulture),
            Name = item.Name ?? Path.GetFileNameWithoutExtension(path),
            OriginalTitle = item.OriginalTitle,
            Tagline = item.Tagline,
            ProductionYear = item.ProductionYear,
            RunTimeTicks = item.RunTimeTicks,
            Container = NormalizeContainer(info.Extension),
            SizeBytes = info.Length,
            Bitrate = item is Video video ? video.TotalBitrate : null,
            Kind = ClassifyKind(item),
            IdentitySignature = signature,
            ProviderIds = new Dictionary<string, string>(item.ProviderIds, StringComparer.OrdinalIgnoreCase),

            // Full metadata travels in the manifest so the receiving side renders artwork, plot,
            // ratings and cast without re-scraping. The owner is the only side that knows which
            // provider matched, so re-fetching could silently pick a different release.
            Overview = item.Overview,
            CommunityRating = item.CommunityRating,
            OfficialRating = item.OfficialRating,
            PremiereDate = item.PremiereDate,
            Genres = item.Genres is { Length: > 0 } genres ? new List<string>(genres) : new List<string>(),
            Studios = item.Studios is { Length: > 0 } studios ? new List<string>(studios) : new List<string>(),
            ImageTags = BuildImageTags(item)
        };

        if (item is MediaBrowser.Controller.Entities.TV.Episode episode)
        {
            manifestItem.SeriesName = episode.SeriesName;
            manifestItem.ParentIndexNumber = episode.ParentIndexNumber;
            manifestItem.IndexNumber = episode.IndexNumber;
            manifestItem.IndexNumberEnd = episode.IndexNumberEnd;

            // Series and season identity, plus their artwork tags.
            //
            // Jellyfin keeps a show's poster on the Series entity and a season's on the Season
            // entity; an individual episode usually has neither. The receiving side groups
            // episodes into synthetic series and season folders, so without these fields those
            // folders have nothing to render and appear blank. Carrying the parent ids lets it
            // address the peer's own artwork through the existing image proxy.
            PopulateSeriesIdentity(episode, manifestItem, parents);
        }

        // Cast and crew, so the peer's detail page has credits like a normal library item.
        manifestItem.People = BuildPeople(item);

        // design-decisions §3.1: MediaStreams must be populated with real indices. A missing video or
        // audio stream reads as "unprobed" and triggers a probe against the peer.
        PopulateStreams(item, manifestItem);

        // design-decisions §3.1: Bitrate must always be populated or Jellyfin substitutes 40 Mbps.
        manifestItem.Bitrate ??= manifestItem.MediaStreams
            .Where(s => s.BitRate.HasValue)
            .Select(s => (long)s.BitRate!.Value)
            .DefaultIfEmpty(0)
            .Sum();

        if (manifestItem.Bitrate is null or 0)
        {
            // Last resort: derive an average from size and duration so the field is never absent.
            if (item.RunTimeTicks is > 0)
            {
                var seconds = TimeSpan.FromTicks(item.RunTimeTicks.Value).TotalSeconds;
                if (seconds > 0)
                {
                    manifestItem.Bitrate = (long)(info.Length * 8 / seconds);
                }
            }

            manifestItem.Bitrate ??= 1;
        }

        // PrimaryImageTag is a convenience mirror of ImageTags["Primary"], kept because the image
        // proxy and the channel both read it directly.
        //
        // This must run unconditionally. It previously sat inside the bitrate fallback above, so
        // it only ever ran for an item whose bitrate was null or zero — which is almost nothing,
        // since Video.TotalBitrate and a probed audio stream both populate Bitrate. Every normal
        // item therefore shipped with ImageTags["Primary"] set but PrimaryImageTag null, and the
        // consumers that read the mirror directly saw no artwork.
        if (manifestItem.ImageTags.TryGetValue("Primary", out var primaryTag))
        {
            manifestItem.PrimaryImageTag = primaryTag;
        }

        // Optional eager hashing. Off by default: hashing a large library up front is an
        // expensive IO-bound first run (design-decisions §7).
        if (configuration.Share.ComputeHashEagerly)
        {
            manifestItem.Sha256 = await ContentIdentity
                .ComputeSha256Async(path, cancellationToken)
                .ConfigureAwait(false);
        }

        return manifestItem;
    }

    private void PopulateStreams(
        BaseItem item,
        ManifestItem manifestItem)
    {
        try
        {
            // GetStaticMediaSources is the synchronous, probe-free accessor: it reads what the
            // library already knows, which is precisely what we advertise so a peer does not
            // have to probe us.
            var sources = _mediaSourceManager.GetStaticMediaSources(item, enablePathSubstitution: false);
            var primary = sources.Count > 0 ? sources[0] : null;
            if (primary?.MediaStreams is null)
            {
                return;
            }

            foreach (var stream in primary.MediaStreams)
            {
                // Embedded subtitles only (design-decisions §1 non-goals): never advertise a sidecar,
                // because the blob route deliberately will not serve separate files.
                if (stream.Type == MediaBrowser.Model.Entities.MediaStreamType.Subtitle
                    && stream.IsExternal)
                {
                    continue;
                }

                manifestItem.MediaStreams.Add(new ManifestStream
                {
                    Index = stream.Index,
                    Type = stream.Type.ToString(),
                    Codec = stream.Codec,
                    Profile = stream.Profile,
                    Level = stream.Level,
                    AverageFrameRate = stream.AverageFrameRate,
                    RealFrameRate = stream.RealFrameRate,
                    BitDepth = stream.BitDepth,
                    PixelFormat = stream.PixelFormat,
                    ColorRange = stream.ColorRange,
                    ColorSpace = stream.ColorSpace,
                    ColorTransfer = stream.ColorTransfer,
                    ColorPrimaries = stream.ColorPrimaries,
                    IsInterlaced = stream.Type == MediaBrowser.Model.Entities.MediaStreamType.Video
                        ? stream.IsInterlaced : null,
                    ChannelLayout = stream.ChannelLayout,
                    Language = stream.Language,
                    IsDefault = stream.IsDefault,
                    IsForced = stream.IsForced,
                    IsHearingImpaired = stream.IsHearingImpaired,
                    Title = stream.Title,
                    Width = stream.Width,
                    Height = stream.Height,
                    BitRate = stream.BitRate,
                    Channels = stream.Channels,
                    SampleRate = stream.SampleRate,
                    DisplayTitle = stream.DisplayTitle,
                    IsExternal = false
                });
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read media streams for {Item}; advertising file-level metadata only", item.Name);
        }
    }

    private static string ClassifyKind(BaseItem item) => item switch
    {
        MediaBrowser.Controller.Entities.TV.Episode => "Episode",
        MediaBrowser.Controller.Entities.Audio.Audio => "Audio",
        Video => "Movie",
        _ => "Video"
    };

    /// <summary>
    /// Copies a series' and season's identity and artwork tags onto an episode's manifest entry.
    /// </summary>
    /// <param name="episode">The episode being published.</param>
    /// <param name="manifestItem">The entry being built.</param>
    /// <remarks>
    /// <para>
    /// Walks the episode's parent chain rather than trusting <c>SeriesId</c>/<c>SeasonId</c> on the
    /// episode alone. Jellyfin populates those on a fully scanned item, but a library mid-scan or an
    /// item resolved through a channel can have the names without the ids, and a wrong or missing id
    /// here means the peer's series folder renders no artwork.
    /// </para>
    /// <para>
    /// Everything is best effort. Artwork is decoration: a failure to resolve a parent must never
    /// drop the episode from the manifest, which would make a playable item disappear.
    /// </para>
    /// </remarks>
    private void PopulateSeriesIdentity(
        MediaBrowser.Controller.Entities.TV.Episode episode,
        ManifestItem manifestItem,
        Dictionary<Guid, ManifestParent> parents)
    {
        try
        {
            var series = ResolveParent<MediaBrowser.Controller.Entities.TV.Series>(episode, episode.SeriesId);
            if (series is not null)
            {
                manifestItem.SeriesId = series.Id.ToString("N", CultureInfo.InvariantCulture);
                manifestItem.SeriesMetadata = GetParentMetadata(series, parents);
                manifestItem.SeriesImageTag = manifestItem.SeriesMetadata.ImageTags.GetValueOrDefault("Primary");
            }

            var season = ResolveParent<MediaBrowser.Controller.Entities.TV.Season>(episode, episode.SeasonId);
            if (season is not null)
            {
                manifestItem.SeasonId = season.Id.ToString("N", CultureInfo.InvariantCulture);
                manifestItem.SeasonMetadata = GetParentMetadata(season, parents);
                manifestItem.SeasonImageTag = manifestItem.SeasonMetadata.ImageTags.GetValueOrDefault("Primary");
            }
        }
        catch (Exception ex)
        {
            // Never let artwork bookkeeping remove a playable episode from the manifest.
            _logger.LogDebug(ex, "Could not resolve series identity for {Episode}", episode.Name);
        }
    }

    private ManifestParent GetParentMetadata(BaseItem item, Dictionary<Guid, ManifestParent> parents)
    {
        if (parents.TryGetValue(item.Id, out var cached))
        {
            return cached;
        }

        // Parent data repeats for every episode on the wire, so cap credits and build it once.
        var metadata = new ManifestParent
        {
            Name = item.Name,
            Overview = item.Overview,
            ProductionYear = item.ProductionYear,
            PremiereDate = item.PremiereDate,
            Genres = item.Genres is { Length: > 0 } genres ? new List<string>(genres) : new List<string>(),
            Studios = item.Studios is { Length: > 0 } studios ? new List<string>(studios) : new List<string>(),
            OfficialRating = item.OfficialRating,
            CommunityRating = item.CommunityRating,
            ProviderIds = new Dictionary<string, string>(item.ProviderIds, StringComparer.OrdinalIgnoreCase),
            ImageTags = BuildImageTags(item),
            People = BuildPeople(item, 20)
        };
        parents[item.Id] = metadata;
        return metadata;
    }

    /// <summary>
    /// Resolves a parent entity by id, falling back to the library lookup.
    /// </summary>
    /// <typeparam name="T">The expected parent type.</typeparam>
    /// <param name="episode">The episode.</param>
    /// <param name="parentId">The id recorded on the episode, which may be empty.</param>
    /// <returns>The parent, or null when it cannot be resolved.</returns>
    private T? ResolveParent<T>(BaseItem episode, Guid parentId)
        where T : BaseItem
    {
        if (parentId != Guid.Empty && _libraryManager.GetItemById(parentId) is T direct)
        {
            return direct;
        }

        // Fall back to the live parent chain. GetParent() may return the containing folder rather
        // than the Series or Season, so the chain is walked rather than trusted at one hop.
        for (var parent = episode.GetParent(); parent is not null; parent = parent.GetParent())
        {
            if (parent is T typed)
            {
                return typed;
            }
        }

        return null;
    }

    /// <summary>
    /// Builds the artwork tag map advertised to peers.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <returns>Image type to tag.</returns>
    /// <remarks>
    /// Uses Jellyfin's own <c>IImageProcessor.GetImageCacheTag</c>, which is the same call
    /// <c>DtoService</c> makes when it populates <c>ImageTags</c> for the API
    /// (Emby.Server.Implementations/Dto/DtoService.cs:865). Deriving the tag by hand would drift
    /// from what the image endpoint expects, and a mismatched tag is served as a 404.
    /// </remarks>
    private Dictionary<string, string> BuildImageTags(BaseItem item)
    {
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (item.ImageInfos is not { Length: > 0 } images)
        {
            return tags;
        }

        foreach (var image in images)
        {
            try
            {
                var tag = _imageProcessor.GetImageCacheTag(item, image);
                if (!string.IsNullOrEmpty(tag))
                {
                    tags.TryAdd(image.Type.ToString(), tag);
                }
            }
            catch (Exception ex)
            {
                // A missing or unreadable image must not fail the whole manifest.
                _logger.LogDebug(ex, "Could not compute an image tag for {Item}", item.Name);
            }
        }

        return tags;
    }

    /// <summary>
    /// Reads the credited people for an item.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <returns>The credits, already ordered for billing.</returns>
    private List<ManifestPerson> BuildPeople(BaseItem item, int limit = int.MaxValue)
    {
        var people = new List<ManifestPerson>();

        try
        {
            var credits = _libraryManager.GetPeople(item);
            if (credits is null)
            {
                return people;
            }

            foreach (var person in credits)
            {
                if (string.IsNullOrWhiteSpace(person.Name))
                {
                    continue;
                }

                people.Add(new ManifestPerson
                {
                    Name = person.Name,
                    Type = person.Type.ToString(),
                    Role = person.Role,
                    SortOrder = person.SortOrder
                });
                if (people.Count >= limit)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read people for {Item}", item.Name);
        }

        return people;
    }

    private static string NormalizeContainer(string extension)
        => extension.TrimStart('.').ToLowerInvariant();

    private static string BuildRelativePath(string? libraryRoot, string path)
    {
        if (string.IsNullOrEmpty(libraryRoot))
        {
            return Path.GetFileName(path);
        }

        try
        {
            var relative = Path.GetRelativePath(libraryRoot, path);
            return relative.StartsWith("..", StringComparison.Ordinal) ? Path.GetFileName(path) : relative;
        }
        catch (ArgumentException)
        {
            return Path.GetFileName(path);
        }
    }

    /// <summary>
    /// Computes the ETag peers use to skip unchanged manifests.
    /// </summary>
    /// <param name="document">The manifest.</param>
    /// <returns>A quoted etag string.</returns>
    public static string ComputeETag(ManifestDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        // The generation time changes on every request. All item fields, including artwork and
        // stream metadata, affect the catalogue and must participate in the validator. The prefix
        // prevents old ID-only validators from falsely matching after an upgrade.
        using var hash = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        JsonSerializer.Serialize(stream, document.Items);
        stream.FlushFinalBlock();
        return string.Create(CultureInfo.InvariantCulture, $"\"v2-{Convert.ToHexStringLower(hash.Hash!)}\"");
    }
}
