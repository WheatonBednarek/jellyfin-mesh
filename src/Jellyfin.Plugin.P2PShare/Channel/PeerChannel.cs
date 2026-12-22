using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;
using Jellyfin.Data.Enums;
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

        // Computed before the id, because the id must change when the artwork URL does.
        var primaryImageUrl = BuildImageUrl(entry, "Primary");

        // Prefer the owner's own plot summary. Falling back to a generic sentence keeps every
        // row informative, but a real overview is what makes the item look like a library item.
        var overview = string.IsNullOrWhiteSpace(item.Overview)
            ? "Shared by a peer. Plays by downloading from the peer while streaming."
            : item.Overview;

        if (showBadge && localMatch is not null)
        {
            overview = string.Concat("You may already own this. ", overview);
        }

        return new ChannelItemInfo
        {
            // This id is echoed back to us as FolderId on drill-down, and is also what the
            // client uses to fetch media info, so it must round-trip through the URL.
            //
            // It ALSO has to change whenever the item's metadata changes, which is not obvious.
            // ChannelManager only assigns Genres/Overview/ProviderIds/Ratings inside
            // `if (isNew)` (ChannelManager.cs:1028-1043), and `isNew` is true only when the item
            // is absent from the library database. The item's Guid is derived by hashing THIS
            // string with the channel name (ChannelManager.cs:951), so returning a new id is the
            // only way to force an existing channel item to pick up fresh metadata.
            //
            // The suffix is a digest of the metadata, not of the bytes: artwork or plot changes
            // must produce a new id, while a plain re-sync of unchanged data must not, or every
            // sync would orphan the previous item and reset its watch state.
            Id = BuildMetadataAwareId(entry.CacheKey, item, primaryImageUrl),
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

            // Metadata is relayed from the owner rather than re-scraped locally, so the peer's
            // item keeps the identity it was matched with (HANDOFF §6.4 relies on those ids too).
            Overview = overview,
            ProductionYear = item.ProductionYear,
            PremiereDate = item.PremiereDate,
            OfficialRating = item.OfficialRating,
            CommunityRating = item.CommunityRating,
            RunTimeTicks = item.RunTimeTicks,
            Genres = item.Genres.Count > 0 ? new List<string>(item.Genres) : null,
            Studios = item.Studios.Count > 0 ? new List<string>(item.Studios) : null,
            People = BuildPeople(item),
            IndexNumber = item.IndexNumber,
            ParentIndexNumber = item.ParentIndexNumber,
            SeriesName = item.SeriesName,
            ProviderIds = item.ProviderIds.Count > 0
                ? new Dictionary<string, string>(item.ProviderIds, StringComparer.OrdinalIgnoreCase)
                : null,

            // Channel artwork is consumed as a URL: ChannelManager calls
            // SetImagePath(ImageType.Primary, info.ImageUrl) (ChannelManager.cs:1133-1135), so
            // this must be an ABSOLUTE, fetchable address. A relative one is treated as a local
            // file path and no image is stored at all.
            ImageUrl = primaryImageUrl
        };
    }

    /// <summary>
    /// Converts manifest credits into the people the channel DTO expects.
    /// </summary>
    /// <param name="item">The manifest item.</param>
    /// <returns>Credits ordered by billing, or null when there are none.</returns>
    /// <remarks>
    /// PersonInfo.Type is a Jellyfin.Data.Enums.PersonKind, not MediaBrowser.Model.Entities
    /// .PersonType, and PersonKind carries an Unknown member for credits this plugin does not
    /// recognise — so no fallback guess is needed.
    /// </remarks>
    private static List<PersonInfo>? BuildPeople(ManifestItem item)
    {
        if (item.People.Count == 0)
        {
            return null;
        }

        var people = new List<PersonInfo>(item.People.Count);

        foreach (var person in item.People)
        {
            if (string.IsNullOrWhiteSpace(person.Name))
            {
                continue;
            }

            var kind = Enum.TryParse<PersonKind>(person.Type, ignoreCase: true, out var parsed)
                ? parsed
                : PersonKind.Unknown;

            people.Add(new PersonInfo
            {
                Name = person.Name,
                Type = kind,
                Role = person.Role,
                SortOrder = person.SortOrder
            });
        }

        return people.Count > 0 ? people : null;
    }

    /// <summary>
    /// Removes the metadata digest suffix from a channel item id.
    /// </summary>
    /// <param name="id">The id previously returned to Jellyfin.</param>
    /// <returns>The bare cache key.</returns>
    /// <remarks>
    /// Cache keys are 64 hex characters and the suffix is "-" plus 16 hex characters, so the
    /// boundary is unambiguous. An id without a suffix is returned unchanged.
    /// </remarks>
    private static string StripMetadataSuffix(string id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return string.Empty;
        }

        var dash = id.LastIndexOf('-');
        if (dash <= 0 || id.Length - dash - 1 != 16)
        {
            return id;
        }

        return id[..dash];
    }

    /// <summary>
    /// Builds the channel item id, incorporating a digest of the item's metadata.
    /// </summary>
    /// <param name="cacheKey">The content-identity key.</param>
    /// <param name="item">The manifest item.</param>
    /// <returns>An id that round-trips through a URL and changes with the metadata.</returns>
    /// <remarks>
    /// The cache key alone is stable, which is what drill-down and playback need. But a stable id
    /// also means Jellyfin keeps the first version of an item forever, because it only writes
    /// metadata when the item is new. Appending a short metadata digest gives both properties:
    /// unchanged items keep their identity and watch state, changed ones are rebuilt.
    /// </remarks>
    private static string BuildMetadataAwareId(string cacheKey, ManifestItem item, string? imageUrl)
    {
        var material = new System.Text.StringBuilder();
        material.Append(item.Name).Append('\u001f')
            .Append(item.Overview).Append('\u001f')
            .Append(item.ProductionYear).Append('\u001f')
            .Append(item.PremiereDate).Append('\u001f')
            .Append(item.OfficialRating).Append('\u001f')
            .Append(item.CommunityRating).Append('\u001f')
            .Append(item.RunTimeTicks).Append('\u001f')
            .Append(string.Join(',', item.Genres)).Append('\u001f')
            .Append(string.Join(',', item.Studios)).Append('\u001f')
            .Append(item.SeriesName).Append('\u001f')
            .Append(item.ParentIndexNumber).Append('\u001f')
            .Append(item.IndexNumber).Append('\u001f')
            .Append(string.Join(',', item.ImageTags.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => kv.Key + "=" + kv.Value)))
            .Append('\u001f')
            .Append(string.Join(',', item.ProviderIds.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => kv.Key + "=" + kv.Value)))
            .Append('\u001f')

            // The image URL is included because ChannelManager stores an image only for a NEW item
            // (ChannelManager.cs:1133). If the URL format changes, the id must change with it or
            // the item keeps rendering with no artwork.
            .Append(imageUrl ?? string.Empty);

        var digest = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(material.ToString()));

        // 16 hex chars is ample to distinguish revisions without making the URL unwieldy.
        return string.Concat(cacheKey, "-", Convert.ToHexStringLower(digest)[..16]);
    }

    private string? BuildImageUrl(StoredManifestItem entry, string imageType)
    {
        // Only advertise artwork the owner actually reported, and use the owner's own tag so the
        // URL changes when their artwork does.
        if (!entry.Item.ImageTags.TryGetValue(imageType, out var tag) || string.IsNullOrEmpty(tag))
        {
            return null;
        }

        var peer = Plugin.Instance?.Configuration.Peers.FirstOrDefault(
            p => string.Equals(ResolvePeerId(p), entry.PeerServerId, StringComparison.Ordinal));

        if (peer is null || string.IsNullOrWhiteSpace(peer.BaseUrl))
        {
            return null;
        }

        // Routed through the local proxy so the browser never needs peer credentials, and so
        // artwork is cached locally rather than re-fetched from the peer on every scroll.
        //
        // The URL MUST be absolute. ChannelManager passes ImageUrl to
        // BaseItemExtensions.SetImagePath (BaseItemExtensions.cs:45), which stores the value as an
        // image only when it StartsWith("http"); anything else is treated as a LOCAL FILE and
        // silently produces no image at all. A server-relative path therefore fails with no error
        // anywhere — the item simply renders without artwork.
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{_applicationHost.GetApiUrlForLocalAccess()}/P2PShare/Image/{entry.PeerServerId}/{Uri.EscapeDataString(entry.PeerItemId)}?type={Uri.EscapeDataString(imageType)}&tag={Uri.EscapeDataString(tag)}&cacheKey={Uri.EscapeDataString(entry.CacheKey)}&streamToken={Uri.EscapeDataString(_streamTokens.Issue(entry.CacheKey))}");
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
        // The id we hand out carries a metadata digest suffix (see BuildMetadataAwareId), while
        // the manifest is keyed by the bare cache key, so strip the suffix before looking up.
        // Without this, playback silently resolves no media source at all.
        var stored = _manifestCache.GetItem(id) ?? _manifestCache.GetItem(StripMetadataSuffix(id));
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
