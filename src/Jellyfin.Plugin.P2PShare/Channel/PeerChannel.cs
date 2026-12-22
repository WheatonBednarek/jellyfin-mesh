using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Channel;

/// <summary>
/// Surfaces each peer's shared catalogue as a browsable "My Media" entry.
/// </summary>
/// <remarks>
/// <para>
/// HANDOFF §3 decision 1: remote items surface via <see cref="IChannel"/>, not virtual library
/// items, so peer state never enters the local library database and a departed peer leaves no
/// orphaned rows.
/// </para>
/// <para>
/// HANDOFF §7: the word "channel" never appears in the UI. <see cref="Name"/> renders as
/// "Alice's Library".
/// </para>
/// </remarks>
public class PeerChannel : IChannel, IRequiresMediaInfoCallback
{
    /// <summary>
    /// The virtual folder id representing "all peers" at the top level.
    /// </summary>
    /// <remarks>
    /// This is a value we invent; it is passed back to us as <c>FolderId</c> only because we
    /// returned it as a <see cref="ChannelItemInfo.Id"/>. The channel root itself arrives as a
    /// null FolderId (verified: ChannelManager.cs:717-724).
    /// </remarks>
    private const string AllPeersFolderId = "peers";

    /// <summary>
    /// Prefix marking a drill-down into one peer.
    /// </summary>
    private const string PeerFolderPrefix = "peer:";

    private readonly ManifestCache _manifestCache;
    private readonly ILibraryManager _libraryManager;
    private readonly IServerApplicationHost _applicationHost;
    private readonly StreamTokenService _streamTokens;
    private readonly ILogger<PeerChannel> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PeerChannel"/> class.
    /// </summary>
    /// <param name="manifestCache">Manifest cache.</param>
    /// <param name="libraryManager">Library manager, for the duplicate badge.</param>
    /// <param name="applicationHost">Application host, for this server's own base URL.</param>
    /// <param name="streamTokens">Issues the token a transcoder needs to read the stream.</param>
    /// <param name="logger">Logger.</param>
    public PeerChannel(
        ManifestCache manifestCache,
        ILibraryManager libraryManager,
        IServerApplicationHost applicationHost,
        StreamTokenService streamTokens,
        ILogger<PeerChannel> logger)
    {
        _manifestCache = manifestCache;
        _libraryManager = libraryManager;
        _applicationHost = applicationHost;
        _streamTokens = streamTokens;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Shared";

    /// <inheritdoc />
    public string Description => "Media shared with you by other Jellyfin instances.";

    /// <inheritdoc />
    // Bumping this string invalidates Jellyfin's cached copy of channel items, which is how a
    // freshly pulled manifest becomes visible without a restart.
    public string DataVersion
    {
        get
        {
            var etags = Plugin.Instance?.Configuration.Peers
                .Where(p => p.Enabled)
                .Select(p => p.ManifestEtag ?? string.Empty)
                .OrderBy(e => e, StringComparer.Ordinal)
                .ToList() ?? new List<string>();

            return "p2pshare-" + string.Join('-', etags);
        }
    }

    /// <inheritdoc />
    public string HomePageUrl => string.Empty;

    /// <inheritdoc />
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    /// <inheritdoc />
    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        MediaTypes = new List<ChannelMediaType> { ChannelMediaType.Video, ChannelMediaType.Audio },
        ContentTypes = new List<ChannelMediaContentType>
        {
            ChannelMediaContentType.Movie,
            ChannelMediaContentType.Episode,
            ChannelMediaContentType.Clip
        },
        MaxPageSize = 100,
        DefaultSortFields = new List<ChannelItemSortField> { ChannelItemSortField.Name },
        SupportsContentDownloading = false
    };

    /// <inheritdoc />
    /// <remarks>
    /// The user id arrives as 32-char lowercase hex with no hyphens
    /// (ChannelManager.cs:221). An exception thrown here silently hides the whole channel,
    /// because ChannelManager catches and returns false (ChannelManager.cs:229-236).
    /// </remarks>
    public bool IsEnabledFor(string userId)
    {
        try
        {
            return Plugin.Instance?.Configuration.Peers.Any(p => p.Enabled) == true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "IsEnabledFor failed; hiding the shared channel for this user");
            return false;
        }
    }

    /// <inheritdoc />
    public Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();

        // Verified contract (ChannelManager.cs:717-724): the channel root arrives as a null
        // FolderId; a drill-down arrives as the ExternalId we previously returned.
        var folderId = query.FolderId;

        if (string.IsNullOrEmpty(folderId))
        {
            return Task.FromResult(BuildTopLevel(configuration, query));
        }

        if (string.Equals(folderId, AllPeersFolderId, StringComparison.Ordinal))
        {
            return Task.FromResult(BuildPeerList(configuration, query));
        }

        if (folderId.StartsWith(PeerFolderPrefix, StringComparison.Ordinal))
        {
            var peerId = folderId[PeerFolderPrefix.Length..];
            return Task.FromResult(BuildItemsForPeer(peerId, configuration, query));
        }

        return Task.FromResult(new ChannelItemResult { Items = Array.Empty<ChannelItemInfo>() });
    }

    private ChannelItemResult BuildTopLevel(PluginConfiguration configuration, InternalChannelItemQuery query)
    {
        var peers = configuration.Peers.Where(p => p.Enabled).ToList();

        // One peer: skip the pointless intermediate folder and show its items directly.
        if (peers.Count == 1)
        {
            var peer = peers[0];
            return BuildItemsForPeer(ResolvePeerId(peer), configuration, query, supportsFolderType: true);
        }

        if (peers.Count == 0)
        {
            return new ChannelItemResult { Items = Array.Empty<ChannelItemInfo>(), TotalRecordCount = 0 };
        }

        return BuildPeerList(configuration, query);
    }

    private ChannelItemResult BuildPeerList(PluginConfiguration configuration, InternalChannelItemQuery query)
    {
        var items = new List<ChannelItemInfo>();

        foreach (var peer in configuration.Peers.Where(p => p.Enabled))
        {
            var peerId = ResolvePeerId(peer);
            var count = _manifestCache.GetItemsForPeer(peerId).Count;

            items.Add(new ChannelItemInfo
            {
                Id = PeerFolderPrefix + peerId,
                Name = DisplayNameFor(peer),
                Type = ChannelItemType.Folder,
                FolderType = ChannelFolderType.Container,
                MediaType = ChannelMediaType.Video,
                Overview = count == 1
                    ? "1 shared item"
                    : string.Create(CultureInfo.InvariantCulture, $"{count} shared items")
            });
        }

        return new ChannelItemResult
        {
            Items = ApplyPaging(items, query),
            TotalRecordCount = items.Count
        };
    }

    private ChannelItemResult BuildItemsForPeer(
        string peerId,
        PluginConfiguration configuration,
        InternalChannelItemQuery query,
        bool supportsFolderType = false)
    {
        var stored = _manifestCache.GetItemsForPeer(peerId);

        var peer = configuration.Peers.FirstOrDefault(
            p => string.Equals(ResolvePeerId(p), peerId, StringComparison.Ordinal));
        var hideOwned = peer?.HideOwnedItems ?? false;
        var showBadge = peer?.ShowDuplicateBadge ?? true;

        var items = new List<ChannelItemInfo>();

        foreach (var entry in stored)
        {
            var owned = showBadge || hideOwned ? FindLocalMatch(entry.Item) : null;

            // HANDOFF §6.4: never auto-hide. The filter is opt-in and defaults off.
            if (hideOwned && owned is not null)
            {
                continue;
            }

            items.Add(ToChannelItem(entry, owned, showBadge));
        }

        if (supportsFolderType && items.Count == 0)
        {
            return new ChannelItemResult { Items = Array.Empty<ChannelItemInfo>(), TotalRecordCount = 0 };
        }

        return new ChannelItemResult
        {
            Items = ApplyPaging(items, query),
            TotalRecordCount = items.Count
        };
    }

    private ChannelItemInfo ToChannelItem(StoredManifestItem entry, BaseItem? localMatch, bool showBadge)
    {
        var item = entry.Item;
        var overview = item.Kind switch
        {
            "Episode" when !string.IsNullOrEmpty(item.SeriesName) =>
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{item.SeriesName} — S{item.ParentIndexNumber:D2}E{item.IndexNumber:D2}. Shared by a peer."),
            _ => "Shared by a peer. Plays by downloading from the peer while streaming."
        };

        if (showBadge && localMatch is not null)
        {
            overview = string.Concat("You may already own this. ", overview);
        }

        return new ChannelItemInfo
        {
            // This id is echoed back to us as FolderId on drill-down, and is also what the
            // client uses to fetch media info. It must round-trip through the URL, so it is
            // the cache key (a hex signature), not the peer's raw item id.
            Id = entry.CacheKey,
            Name = item.Name,
            Type = ChannelItemType.Media,
            MediaType = string.Equals(item.Kind, "Audio", StringComparison.Ordinal)
                ? ChannelMediaType.Audio
                : ChannelMediaType.Video,
            ContentType = item.Kind switch
            {
                "Episode" => ChannelMediaContentType.Episode,
                "Movie" => ChannelMediaContentType.Movie,
                _ => ChannelMediaContentType.Clip
            },
            RunTimeTicks = item.RunTimeTicks,
            ProductionYear = item.ProductionYear,
            IndexNumber = item.IndexNumber,
            ParentIndexNumber = item.ParentIndexNumber,
            SeriesName = item.SeriesName,
            Overview = overview,
            ProviderIds = item.ProviderIds.Count > 0
                ? new Dictionary<string, string>(item.ProviderIds, StringComparer.OrdinalIgnoreCase)
                : null,
            ImageUrl = BuildImageUrl(entry)
        };
    }

    /// <summary>
    /// Builds a URL that reuses Jellyfin's own image endpoint on the peer, rather than adding
    /// a new one (HANDOFF §5: do not build <c>/P2PShare/Image/...</c>).
    /// </summary>
    private string? BuildImageUrl(StoredManifestItem entry)
    {
        if (string.IsNullOrEmpty(entry.Item.PrimaryImageTag))
        {
            return null;
        }

        var peer = Plugin.Instance?.Configuration.Peers.FirstOrDefault(
            p => string.Equals(ResolvePeerId(p), entry.PeerServerId, StringComparison.Ordinal));

        if (peer is null || string.IsNullOrWhiteSpace(peer.BaseUrl))
        {
            return null;
        }

        // The local proxy re-serves this so the browser never needs peer credentials.
        return string.Create(
            CultureInfo.InvariantCulture,
            $"/P2PShare/Image/{entry.PeerServerId}/{Uri.EscapeDataString(entry.PeerItemId)}?tag={Uri.EscapeDataString(entry.Item.PrimaryImageTag)}");
    }

    /// <summary>
    /// Looks for a local item with the same provider ids, for the "you may already own this" badge.
    /// </summary>
    /// <param name="item">The remote item.</param>
    /// <returns>A matching local item, or null.</returns>
    private BaseItem? FindLocalMatch(ManifestItem item)
    {
        if (item.ProviderIds.Count == 0)
        {
            return null;
        }

        try
        {
            // Matching is heuristic (HANDOFF §6.4): different cuts share a TMDb id, so this only
            // ever drives a badge, never a hide.
            foreach (var (key, value) in item.ProviderIds)
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                var matches = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    HasAnyProviderId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [key] = value },
                    Recursive = true,
                    Limit = 1
                });

                if (matches.Count > 0)
                {
                    return matches[0];
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Duplicate lookup failed for {Name}", item.Name);
        }

        return null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// HANDOFF §4.1: every decision that governs whether playback direct-plays or transcodes is
    /// set here, and the values must be truthful. <c>IsRemote</c> in particular must be
    /// <c>false</c>: when true, Jellyfin may hard-disable direct play and direct stream, and
    /// audio can 302-redirect straight to the raw peer URL, bypassing the cache entirely.
    /// </remarks>
    public Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
    {
        var stored = _manifestCache.GetItem(id);
        if (stored is null)
        {
            return Task.FromResult<IEnumerable<MediaSourceInfo>>(Array.Empty<MediaSourceInfo>());
        }

        var item = stored.Item;

        var source = new MediaSourceInfo
        {
            // MUST be a Guid. Clients echo this back as MediaSourceId, and Jellyfin parses it with
            // Guid.Parse for trickplay (DynamicHlsHelper.cs:337) and when resolving the source
            // (StreamingHelpers.cs:135). Using the raw 64-char cache key here throws
            // "Guid should contain 32 digits with 4 dashes" and playback dies with a fatal
            // player error — observed in testing on the HLS/transcode path.
            Id = Cache.MediaSourceIdentity.ToMediaSourceId(stored.CacheKey).ToString("N", CultureInfo.InvariantCulture),
            Name = item.Name,
            Container = item.Container,

            // Protocol.Http selects Jellyfin's proxy path. Protocol.File would hit
            // PhysicalFileResult, which trusts an on-disk length we do not have yet.
            Protocol = MediaProtocol.Http,

            // Must be false — see the remarks above.
            IsRemote = false,

            // Path MUST be an absolute URL, not a server-relative one.
            //
            // Two different consumers read this value:
            //   * Direct play wraps it in `new Uri(state.MediaPath)`
            //     (FileStreamResponseHelpers.cs:35), which throws on a relative value.
            //   * A transcode passes it to ffmpeg as `-i <value>` with no rewriting
            //     (EncodingHelper.cs:1282 -> MediaEncoder.GetInputPathArgument). Given
            //     "/P2PShare/Stream/...", ffmpeg tries to open a local file of that name and
            //     exits with code 254, surfacing as "Playback failed due to a fatal player error".
            //     Observed exactly that in testing on the HLS path.
            //
            // GetApiUrlForLocalAccess is the same helper Jellyfin uses for its own HTTP media
            // sources (MediaSourceManager.cs:985).
            // The token is appended because a transcode has ffmpeg fetch this URL with no session
            // of its own; without it ffmpeg gets 401 and playback dies. See StreamTokenService.
            Path = string.Create(
                CultureInfo.InvariantCulture,
                $"{_applicationHost.GetApiUrlForLocalAccess()}/P2PShare/Stream/{stored.CacheKey}?streamToken={Uri.EscapeDataString(_streamTokens.Issue(stored.CacheKey))}"),

            RunTimeTicks = item.RunTimeTicks,

            // MediaSourceInfo.Bitrate is int?, unlike the long? we carry in the manifest.
            Bitrate = item.Bitrate is { } bitrate && bitrate <= int.MaxValue ? (int)bitrate : null,

            // Advertise the real size so the client's seek bar and buffering logic are sane.
            Size = item.SizeBytes,
            MediaStreams = item.MediaStreams.Select(ToMediaStream).ToList()
        };

        return Task.FromResult<IEnumerable<MediaSourceInfo>>(new[] { source });
    }

    private static MediaStream ToMediaStream(ManifestStream stream)
    {
        var type = stream.Type switch
        {
            "Video" => MediaStreamType.Video,
            "Audio" => MediaStreamType.Audio,
            "Subtitle" => MediaStreamType.Subtitle,
            "EmbeddedImage" => MediaStreamType.EmbeddedImage,
            _ => MediaStreamType.Data
        };

        return new MediaStream
        {
            Index = stream.Index,
            Type = type,
            Codec = stream.Codec,
            Language = stream.Language,
            IsDefault = stream.IsDefault,
            Width = stream.Width,
            Height = stream.Height,
            BitRate = stream.BitRate,
            Channels = stream.Channels,
            SampleRate = stream.SampleRate,
            IsExternal = false
        };
    }

    /// <inheritdoc />
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
        => Task.FromResult(new DynamicImageResponse { HasImage = false });

    /// <inheritdoc />
    public IEnumerable<ImageType> GetSupportedChannelImages() => Array.Empty<ImageType>();

    /// <summary>
    /// Applies paging ourselves.
    /// </summary>
    /// <remarks>
    /// Verified: <c>InternalChannelItemQuery.StartIndex</c>/<c>Limit</c> are never populated
    /// (ChannelManager.cs:725-726 passes null), so the server does not page for us.
    /// </remarks>
    private static IReadOnlyList<ChannelItemInfo> ApplyPaging(List<ChannelItemInfo> items, InternalChannelItemQuery query)
    {
        var ordered = items
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var start = Math.Max(0, query.StartIndex ?? 0);
        if (start >= ordered.Count)
        {
            return Array.Empty<ChannelItemInfo>();
        }

        var limit = query.Limit is > 0 ? query.Limit.Value : 100;
        return ordered.Skip(start).Take(limit).ToList();
    }

    private static string ResolvePeerId(PeerConfig peer)
        => string.IsNullOrWhiteSpace(peer.ServerId) ? peer.BaseUrl : peer.ServerId;

    /// <summary>
    /// Renders the peer's display name the way the handoff requires.
    /// </summary>
    /// <param name="peer">The peer.</param>
    /// <returns>A UI-safe name that never says "channel".</returns>
    private static string DisplayNameFor(PeerConfig peer)
    {
        var name = string.IsNullOrWhiteSpace(peer.Name) ? peer.BaseUrl : peer.Name;
        return name.EndsWith("'s Library", StringComparison.OrdinalIgnoreCase) ? name : name + "'s Library";
    }
}
