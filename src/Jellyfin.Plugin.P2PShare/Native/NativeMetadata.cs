using Jellyfin.Plugin.P2PShare.Channel;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;
using Jellyfin.Plugin.P2PShare.Peers;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.P2PShare.Native;

/// <summary>Supplies exact media details after Jellyfin's shortcut probe, and artwork for local caching.</summary>
public sealed class NativeMetadata(NativeCatalog catalog, IMediaStreamRepository streams, PeerClientFactory clients)
    : ICustomMetadataProvider<Movie>, ICustomMetadataProvider<Episode>, IDynamicImageProvider, IHasItemChangeMonitor
{
    internal const string ProviderName = "P2P Share";

    /// <inheritdoc />
    public string Name => ProviderName;

    /// <inheritdoc />
    public bool HasChanged(BaseItem item, IDirectoryService directoryService)
    {
        if (!Supports(item))
        {
            return false;
        }

        var path = item is Series or Season ? Path.Combine(item.Path, NativeCatalog.ParentMarker) : item.Path;
        if (directoryService.GetFile(path) is not { } file)
        {
            return false;
        }

        // A restart or unavailable peer may have interrupted the image pass.
        return file.LastWriteTimeUtc > item.DateLastRefreshed
            || (!item.HasImage(ImageType.Primary) && catalog.Resolve(item.Path) is { } row
                && OffersPoster(row.Item, item));
    }

    /// <inheritdoc />
    public Task<ItemUpdateType> FetchAsync(Movie item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => Populate(item, cancellationToken);

    /// <inheritdoc />
    public Task<ItemUpdateType> FetchAsync(Episode item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => Populate(item, cancellationToken);

    private Task<ItemUpdateType> Populate(Video video, CancellationToken token)
    {
        if (catalog.Resolve(video.Path) is not { Item: var item })
        {
            return Task.FromResult(ItemUpdateType.None);
        }

        var tracks = item.MediaStreams.Where(s => !s.IsExternal).Select(PeerChannel.ToMediaStream).ToList();
        var primary = tracks.FirstOrDefault(s => s.Type == MediaStreamType.Video);
        video.RunTimeTicks = item.RunTimeTicks;
        video.Container = item.Container;
        video.Size = item.SizeBytes;
        video.TotalBitrate = item.Bitrate is > 0 and <= int.MaxValue ? (int)item.Bitrate.Value : null;
        video.Width = primary?.Width ?? 0;
        video.Height = primary?.Height ?? 0;
        video.DefaultVideoStreamIndex = primary?.Index;
        video.HasSubtitles = tracks.Any(s => s.Type == MediaStreamType.Subtitle);
        streams.SaveMediaStreams(video.Id, tracks, token);
        return Task.FromResult(ItemUpdateType.MetadataImport);
    }

    /// <inheritdoc />
    public bool Supports(BaseItem item) => item is Movie or Series or Season or Episode && catalog.Owns(item.Path);

    /// <inheritdoc />
    public IEnumerable<ImageType> GetSupportedImages(BaseItem item)
    {
        if (item is not (Movie or Series))
        {
            return [ImageType.Primary];
        }

        // Jellyfin waits for every advertised image on one movie before it
        // advances. Fill the poster grid before asking for logos and backdrops.
        if (item is Movie && !item.HasImage(ImageType.Primary)
            && catalog.Resolve(item.Path) is { } row && OffersPoster(row.Item, item))
        {
            return [ImageType.Primary];
        }

        return [ImageType.Primary, ImageType.Backdrop, ImageType.Logo, ImageType.Thumb, ImageType.Banner];
    }

    internal static bool OffersPoster(ManifestItem media, BaseItem item)
        => item switch
        {
            Series => HasPrimary(media.SeriesMetadata?.ImageTags, media.SeriesImageTag),
            Season => HasPrimary(media.SeasonMetadata?.ImageTags, media.SeasonImageTag),
            _ => HasPrimary(media.ImageTags, media.PrimaryImageTag)
        };

    private static bool HasPrimary(Dictionary<string, string>? tags, string? fallback)
        => !string.IsNullOrEmpty(tags?.GetValueOrDefault("Primary") ?? fallback);

    /// <inheritdoc />
    public async Task<DynamicImageResponse> GetImage(BaseItem item, ImageType type, CancellationToken cancellationToken)
    {
        if (catalog.Resolve(item.Path) is not { } row)
        {
            return new();
        }

        var media = row.Item;
        var (id, tags, primary) = item switch
        {
            Series => (media.SeriesId, media.SeriesMetadata?.ImageTags, media.SeriesImageTag),
            Season => (media.SeasonId, media.SeasonMetadata?.ImageTags, media.SeasonImageTag),
            _ => (media.ItemId, media.ImageTags, media.PrimaryImageTag)
        };
        var tag = tags?.GetValueOrDefault(type.ToString()) ?? (type == ImageType.Primary ? primary : null);
        var peer = Plugin.Instance?.Configuration.Peers.FirstOrDefault(p => p.Enabled && p.ResolvePeerId() == row.PeerServerId);
        if (!ManifestCache.IsWellFormedItemId(id) || string.IsNullOrEmpty(tag) || string.IsNullOrEmpty(peer?.AccessToken))
        {
            return new();
        }

        // Let Jellyfin store the image locally. No URL bearing a token survives a restart.
        var client = clients.GetClient(peer);
        var format = type == ImageType.Logo ? "Png" : "Jpg";
        var width = type == ImageType.Primary ? 780 : 1920;
        var url = client.BuildUri($"/Items/{id}/Images/{type}?format={format}&maxWidth={width}&tag={Uri.EscapeDataString(tag)}");
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Authorization", $"MediaBrowser Token=\"{peer.AccessToken}\"");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var response = await client.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            var mime = response.Content.Headers.ContentType?.MediaType;
            if (!response.IsSuccessStatusCode || mime is not ("image/jpeg" or "image/png"))
            {
                return new();
            }

            await response.Content.LoadIntoBufferAsync(16 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            var image = new DynamicImageResponse { HasImage = true, Stream = new MemoryStream(bytes, writable: false) };
            image.SetFormatFromMimeType(mime);
            return image;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A peer image timeout must not cancel the parent library operation.
            return new();
        }
        catch (HttpRequestException)
        {
            return new();
        }
    }
}
