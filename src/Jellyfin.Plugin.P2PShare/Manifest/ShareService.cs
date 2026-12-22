using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Storage;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Manifest;

/// <summary>
/// Builds the manifest of items we are willing to serve to peers.
/// </summary>
/// <remarks>
/// HANDOFF §5 / §11: the manifest is a convenience layer. The <b>security boundary is the
/// library grant</b> (<c>UserPolicy.EnabledFolders</c>), which Jellyfin enforces server-side
/// regardless of plugin correctness. Everything here assumes the caller has already been
/// authenticated by Jellyfin and can only see the libraries granted to its account.
/// </remarks>
public sealed class ShareService
{
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly ILogger<ShareService> _logger;
    private readonly StateStore _stateStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="ShareService"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="mediaSourceManager">Media source manager, for stream metadata.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="stateStore">State database.</param>
    public ShareService(
        ILibraryManager libraryManager,
        IMediaSourceManager mediaSourceManager,
        ILogger<ShareService> logger,
        StateStore stateStore)
    {
        _libraryManager = libraryManager;
        _mediaSourceManager = mediaSourceManager;
        _logger = logger;
        _stateStore = stateStore;
    }

    /// <summary>
    /// Builds the manifest advertised to peers.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The manifest payload.</returns>
    public async Task<ManifestDocument> BuildAsync(
        PluginConfiguration configuration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var items = new List<ManifestItem>();

        foreach (var libraryId in configuration.Share.LibraryIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var folder = _libraryManager.GetItemById(libraryId);
            if (folder is null)
            {
                _logger.LogWarning("Shared library {LibraryId} no longer exists; skipping", libraryId);
                continue;
            }

            foreach (var item in EnumerateShareableItems(folder))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var manifestItem = await BuildItemAsync(item, folder.Path, configuration, cancellationToken)
                    .ConfigureAwait(false);

                if (manifestItem is not null)
                {
                    items.Add(manifestItem);
                }
            }
        }

        return new ManifestDocument
        {
            ServerId = Plugin.Instance?.Id.ToString("N", CultureInfo.InvariantCulture) ?? string.Empty,
            GeneratedAtUtc = DateTime.UtcNow,
            Items = items
        };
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
            // HANDOFF §6: embedded subtitles only, and no sidecar sharing. A file that is
            // itself a subtitle is not a media item.
            if (child is Video or MediaBrowser.Controller.Entities.Audio.Audio)
            {
                yield return child;
            }
        }
    }

    private async Task<ManifestItem?> BuildItemAsync(
        BaseItem item,
        string? libraryRoot,
        PluginConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var path = item.Path;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return null;
        }

        FileInfo info;
        try
        {
            info = new FileInfo(path);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Cannot stat {Path}; skipping from manifest", path);
            return null;
        }

        var relative = BuildRelativePath(libraryRoot, path);
        var signature = ContentIdentity.ComputeSignature(relative, info.Length, info.LastWriteTimeUtc);

        var manifestItem = new ManifestItem
        {
            ItemId = item.Id.ToString("N", CultureInfo.InvariantCulture),
            Name = item.Name ?? Path.GetFileNameWithoutExtension(path),
            ProductionYear = item.ProductionYear,
            RunTimeTicks = item.RunTimeTicks,
            Container = NormalizeContainer(info.Extension),
            SizeBytes = info.Length,
            Bitrate = item is Video video ? video.TotalBitrate : null,
            Kind = ClassifyKind(item),
            IdentitySignature = signature,
            ProviderIds = new Dictionary<string, string>(item.ProviderIds, StringComparer.OrdinalIgnoreCase),

            // Jellyfin's ItemImageInfo carries no tag string, so the cache-busting token is the
            // image's own modification stamp — which is exactly what changes when artwork changes.
            PrimaryImageTag = item.ImageInfos is { Length: > 0 } images
                ? images[0].DateModified.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : null
        };

        if (item is MediaBrowser.Controller.Entities.TV.Episode episode)
        {
            manifestItem.SeriesName = episode.SeriesName;
            manifestItem.ParentIndexNumber = episode.ParentIndexNumber;
            manifestItem.IndexNumber = episode.IndexNumber;
        }

        // HANDOFF §4.1: MediaStreams must be populated with real indices. A missing video or
        // audio stream reads as "unprobed" and triggers a probe against the peer.
        PopulateStreams(item, manifestItem);

        // HANDOFF §4.1: Bitrate must always be populated or Jellyfin substitutes 40 Mbps.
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

        // Optional eager hashing. Off by default: hashing a large library up front is an
        // expensive IO-bound first run (HANDOFF §8).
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
                // Embedded subtitles only (HANDOFF §2 non-goals): never advertise a sidecar,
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
                    Language = stream.Language,
                    IsDefault = stream.IsDefault,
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
        Video => "Movie",
        _ => "Video"
    };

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

        var material = new StringBuilder();
        foreach (var item in document.Items)
        {
            material.Append(item.ItemId).Append('|')
                .Append(item.IdentitySignature).Append('|')
                .Append(item.SizeBytes).Append('\n');
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material.ToString()));
        return string.Create(CultureInfo.InvariantCulture, $"\"{Convert.ToHexStringLower(hash)[..32]}\"");
    }
}
