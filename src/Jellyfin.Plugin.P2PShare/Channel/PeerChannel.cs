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
using Jellyfin.Plugin.P2PShare.Native;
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
/// The default view and the fallback for media outside the optional movies and shows libraries.
/// </para>
/// <para>
/// design-decisions §6: the word "channel" never appears in the UI. <see cref="Name"/> renders as
/// "Alice's Library".
/// </para>
/// </remarks>
public class PeerChannel : IChannel, IRequiresMediaInfoCallback, IDisposable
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

    /// <summary>
    /// Prefix marking a drill-down into one series inside a peer.
    /// </summary>
    private const string SeriesFolderPrefix = "series:";

    /// <summary>
    /// Prefix marking a drill-down into one season inside a series.
    /// </summary>
    private const string SeasonFolderPrefix = "season:";

    private readonly ManifestCache _manifestCache;
    private readonly ILibraryManager _libraryManager;
    private readonly IServerApplicationHost _applicationHost;
    private readonly StreamTokenService _streamTokens;
    private readonly Cache.CacheStore _cacheStore;
    private readonly ILogger<PeerChannel> _logger;
    private readonly Lock _versionLock = new();
    private long _libraryRevision;
    private string? _previousInputs;
    private string _browseVersion = string.Empty;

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
        Cache.CacheStore cacheStore,
        ILogger<PeerChannel> logger)
    {
        _manifestCache = manifestCache;
        _libraryManager = libraryManager;
        _applicationHost = applicationHost;
        _streamTokens = streamTokens;
        _cacheStore = cacheStore;
        _logger = logger;
        if (libraryManager is not null)
        {
            libraryManager.ItemAdded += OnLibraryChange;
            libraryManager.ItemRemoved += OnLibraryChange;
            libraryManager.ItemUpdated += OnLibraryChange;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_libraryManager is not null)
        {
            _libraryManager.ItemAdded -= OnLibraryChange;
            _libraryManager.ItemRemoved -= OnLibraryChange;
            _libraryManager.ItemUpdated -= OnLibraryChange;
        }

        GC.SuppressFinalize(this);
    }

    private void OnLibraryChange(object? sender, ItemChangeEventArgs args)
    {
        // Reconciliation of our own channel must not invalidate itself.
        if (args.Item is (Video or MediaBrowser.Controller.Entities.Audio.Audio) && args.Item.ChannelId == Guid.Empty)
        {
            Interlocked.Increment(ref _libraryRevision);
        }
    }

    /// <inheritdoc />
    public string Name => ChannelName;

    internal const string ChannelName = "Shared";

    /// <inheritdoc />
    public string Description => "Media shared with you by other Jellyfin instances.";

    /// <inheritdoc />
    public string DataVersion => BrowseVersion(
        Plugin.Instance?.Configuration.Peers ?? [], Interlocked.Read(ref _libraryRevision), _manifestCache.GetCatalogueVersion() + Plugin.Instance?.Configuration.EnableNativeLibraries);

    // ChannelManager treats a cached folder as proof that the database already holds its
    // contents. Hiding, showing and hiding again within three hours must therefore use
    // three different versions, even though the first and last inputs are identical.
    internal string BrowseVersion(IEnumerable<PeerConfig> peers, long libraryRevision, string catalogue)
    {
        var enabled = peers.Where(p => p.Enabled).ToArray();
        var inputs = System.Text.Json.JsonSerializer.Serialize(new
        {
            Catalogue = catalogue,
            Local = enabled.Any(p => p.HideOwnedItems || p.ShowDuplicateBadge) ? libraryRevision : 0,
            Peers = enabled.Select(p => new { Id = p.ResolvePeerId(), p.Name, p.HideOwnedItems, p.ShowDuplicateBadge })
        });

        lock (_versionLock)
        {
            if (!string.Equals(inputs, _previousInputs, StringComparison.Ordinal))
            {
                _previousInputs = inputs;
                _browseVersion = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
            }

            return _browseVersion;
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
            return Plugin.Instance?.Configuration is { } config && ChannelPeers(config).Any();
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

        // Series and season drill-downs.
        //
        // The peer is not part of these ids: a series is identified by its name alone, which is all
        // the manifest publishes. Two peers sharing the same series therefore resolve to one folder,
        // which is the behaviour wanted — the same show from either source is the same show, and the
        // episodes beneath it carry their own owner.
        if (folderId.StartsWith(SeriesFolderPrefix, StringComparison.Ordinal))
        {
            var seriesName = folderId[SeriesFolderPrefix.Length..];
            return Task.FromResult(BuildSeasons(seriesName, configuration, query));
        }

        if (folderId.StartsWith(SeasonFolderPrefix, StringComparison.Ordinal))
        {
            return Task.FromResult(BuildSeasonContents(folderId, configuration, query));
        }

        return Task.FromResult(new ChannelItemResult { Items = Array.Empty<ChannelItemInfo>() });
    }

    /// <summary>
    /// Lists the seasons of one series, across every enabled peer.
    /// </summary>
    /// <param name="seriesName">The series to list.</param>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="query">Paging parameters.</param>
    /// <returns>The season folders for that series.</returns>
    private ChannelItemResult BuildSeasons(
        string seriesName,
        PluginConfiguration configuration,
        InternalChannelItemQuery query)
    {
        var episodes = EpisodesForSeries(configuration, seriesName);
        var check = episodes.Where(e => e.Peer.HideOwnedItems).Select(e => e.Entry.Item).ToList();
        var ownership = check.Count > 0 ? BuildOwnershipIndex(check, LoadImportedPaths(configuration)) : null;
        var seasons = BuildSeasonFolders(seriesName, VisibleEpisodes(episodes, ownership));
        return new ChannelItemResult
        {
            Items = ApplyPaging(seasons, query),
            TotalRecordCount = seasons.Count
        };
    }

    internal static IEnumerable<StoredManifestItem> VisibleEpisodes(
        IEnumerable<(StoredManifestItem Entry, PeerConfig Peer)> episodes,
        LocalOwnershipIndex? ownership)
        => episodes.Where(e => !e.Peer.HideOwnedItems || ownership?.Find(e.Entry.Item) is null).Select(e => e.Entry);

    internal List<ChannelItemInfo> BuildSeasonFolders(string seriesName, IEnumerable<StoredManifestItem> episodes)
    {
        return episodes
            .GroupBy(e => e.Item.ParentIndexNumber ?? 0)
            .OrderBy(g => g.Key)
            .Select(g => new ChannelItemInfo
            {
                Id = string.Create(CultureInfo.InvariantCulture, $"{SeasonFolderPrefix}{seriesName}:{g.Key}"),
                Name = string.Create(CultureInfo.InvariantCulture, $"Season {g.Key}"),
                Type = ChannelItemType.Folder,
                FolderType = ChannelFolderType.Season,
                MediaType = ChannelMediaType.Video,
                IndexNumber = g.Key,

                // Season artwork, so the drill-down renders the same poster the folder listing does.
                ImageUrl = g.Select(e => BuildParentImageUrl(e, ImageKind.Season))
                    .FirstOrDefault(url => url is not null),

                Overview = g.Count() == 1
                    ? "1 episode"
                    : string.Create(CultureInfo.InvariantCulture, $"{g.Count()} episodes")
            })
            .ToList();
    }

    /// <summary>
    /// Lists the episodes of one season.
    /// </summary>
    /// <param name="folderId">The season folder id, <c>season:&lt;series&gt;:&lt;number&gt;</c>.</param>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="query">Paging parameters.</param>
    /// <returns>The episodes in that season.</returns>
    private ChannelItemResult BuildSeasonContents(
        string folderId,
        PluginConfiguration configuration,
        InternalChannelItemQuery query)
    {
        var payload = folderId[SeasonFolderPrefix.Length..];

        // Split from the RIGHT: a series name may itself contain a colon, a season number cannot.
        var separator = payload.LastIndexOf(':');
        if (separator <= 0
            || !int.TryParse(
                payload[(separator + 1)..],
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var seasonNumber))
        {
            _logger.LogWarning("Malformed season folder id {FolderId}", folderId);
            return new ChannelItemResult { Items = Array.Empty<ChannelItemInfo>(), TotalRecordCount = 0 };
        }

        var seriesName = payload[..separator];
        var episodes = EpisodesForSeries(configuration, seriesName, seasonNumber)
            .OrderBy(e => e.Entry.Item.IndexNumber ?? 0)
            .ToList();

        var ownershipItems = episodes
            .Where(e => e.Peer.HideOwnedItems || e.Peer.ShowDuplicateBadge)
            .Select(e => e.Entry.Item)
            .ToList();
        var ownership = ownershipItems.Count > 0
            ? BuildOwnershipIndex(ownershipItems, LoadImportedPaths(configuration))
            : null;

        var items = new List<ChannelItemInfo>();
        foreach (var (entry, peer) in episodes)
        {
            var localMatch = peer.HideOwnedItems || peer.ShowDuplicateBadge ? ownership?.Find(entry.Item) : null;

            // The hide/badge decision is per peer, and a series can span peers, so it is applied
            // from the entry's OWN owner rather than globally.
            if (peer.HideOwnedItems && localMatch is not null)
            {
                continue;
            }

            items.Add(ToChannelItem(entry, localMatch, peer.ShowDuplicateBadge));
        }

        return new ChannelItemResult
        {
            Items = ApplyPaging(items, query),
            TotalRecordCount = items.Count
        };
    }

    /// <summary>
    /// Collects every advertised episode of a series, paired with its owning peer.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="seriesName">The series name to match.</param>
    /// <param name="seasonNumber">Optional season to restrict the lookup to.</param>
    /// <returns>The matching entries and their peer configuration.</returns>
    private List<(StoredManifestItem Entry, PeerConfig Peer)> EpisodesForSeries(
        PluginConfiguration configuration,
        string seriesName,
        int? seasonNumber = null)
    {
        var results = new List<(StoredManifestItem Entry, PeerConfig Peer)>();

        foreach (var peer in ChannelPeers(configuration))
        {
            foreach (var entry in _manifestCache.GetSeriesItems(peer.ResolvePeerId(), seriesName, seasonNumber))
            {
                if ((!configuration.EnableNativeLibraries || !NativeCatalog.CanIndex(entry))
                    && IsEpisode(entry.Item)
                    && string.Equals(SeriesNameOf(entry.Item), seriesName, StringComparison.Ordinal))
                {
                    results.Add((entry, peer));
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Loads the set of paths this plugin imported, or null when unavailable.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <returns>The paths, or null.</returns>
    private HashSet<string>? LoadImportedPaths(PluginConfiguration configuration)
    {
        try
        {
            return new HashSet<string>(
                _cacheStore.ListImportedPaths(),
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            _logger.LogWarning(ex, "Could not list imported paths; already-imported items may still be listed");
            return null;
        }
    }

    private IEnumerable<PeerConfig> ChannelPeers(PluginConfiguration config)
        => config.Peers.Where(p => p.Enabled && (!config.EnableNativeLibraries
            || _manifestCache.ChannelOnlyCount(p.ResolvePeerId()) > 0));

    private ChannelItemResult BuildTopLevel(PluginConfiguration configuration, InternalChannelItemQuery query)
    {
        var peers = ChannelPeers(configuration).ToList();

        // One peer: skip the pointless intermediate folder and show its items directly.
        if (peers.Count == 1)
        {
            var peer = peers[0];
            return BuildItemsForPeer(peer.ResolvePeerId(), configuration, query, supportsFolderType: true);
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

        foreach (var peer in ChannelPeers(configuration))
        {
            var peerId = peer.ResolvePeerId();
            var count = configuration.EnableNativeLibraries
                ? _manifestCache.ChannelOnlyCount(peerId) : _manifestCache.GetPeerSummary(peerId).ItemCount;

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
        var stored = configuration.EnableNativeLibraries
            ? _manifestCache.GetCurrentItems(peerId).Where(row => !NativeCatalog.CanIndex(row)).ToArray()
            : _manifestCache.GetItemsForPeer(peerId);

        var peer = configuration.Peers.FirstOrDefault(
            p => string.Equals(p.ResolvePeerId(), peerId, StringComparison.Ordinal));
        var hideOwned = peer?.HideOwnedItems ?? false;
        var showBadge = peer?.ShowDuplicateBadge ?? true;

        var items = new List<ChannelItemInfo>();

        // A grouped episode needs no badge in this view. Only include it in ownership
        // checks if hiding could remove it before the series folders are built.
        var ownershipItems = stored
            .Where(entry => hideOwned || (showBadge && !(IsEpisode(entry.Item) && SeriesNameOf(entry.Item) is not null)))
            .Select(entry => entry.Item)
            .ToList();
        var ownership = ownershipItems.Count > 0
            ? BuildOwnershipIndex(ownershipItems, LoadImportedPaths(configuration))
            : null;

        // Episodes are grouped into series and seasons; films are listed directly.
        //
        // A flat list puts every episode of every series side by side, which is unusable for a
        // show with a dozen seasons. Jellyfin has first-class folder types for this, and
        // ChannelManager maps them onto real Series and Season entities
        // (ChannelManager.cs:993-994), so the client gets genuine season navigation, correct
        // numbering and next-episode behaviour rather than a wall of episode names.
        var episodesBySeries = new Dictionary<string, List<StoredManifestItem>>(StringComparer.Ordinal);

        foreach (var entry in stored)
        {
            var localMatch = ownership?.Find(entry.Item);

            // An item this plugin already imported counts as OWNED, exactly like media the user
            // had before pairing. The local copy is a complete, verified, hardlink-free file in
            // the library, so it plays whether or not the peer is ever reachable again — which is
            // the whole point of importing. Leaving it in the channel as well would show the same
            // film twice and invite a second download of bytes already on disk.
            if (hideOwned && localMatch is not null)
            {
                continue;
            }

            if (IsEpisode(entry.Item) && SeriesNameOf(entry.Item) is { } seriesName)
            {
                if (!episodesBySeries.TryGetValue(seriesName, out var bucket))
                {
                    bucket = new List<StoredManifestItem>();
                    episodesBySeries[seriesName] = bucket;
                }

                bucket.Add(entry);
                continue;
            }

            items.Add(ToChannelItem(entry, localMatch, showBadge));
        }

        items.AddRange(BuildSeriesFolders(episodesBySeries));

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

    /// <summary>
    /// Determines whether a catalogue entry is an episode.
    /// </summary>
    /// <param name="item">The manifest item.</param>
    /// <returns>True for an episode.</returns>
    private static bool IsEpisode(ManifestItem item)
        => string.Equals(item.Kind, "Episode", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the series an episode belongs to.
    /// </summary>
    /// <param name="item">The manifest item.</param>
    /// <returns>The series name, or null when the episode does not name one.</returns>
    /// <remarks>
    /// An episode without a series name cannot be grouped, so it falls through to the flat list.
    /// That keeps a malformed entry visible and playable instead of dropping it.
    /// </remarks>
    private static string? SeriesNameOf(ManifestItem item)
        => string.IsNullOrWhiteSpace(item.SeriesName) ? null : item.SeriesName.Trim();

    /// <summary>
    /// Lists series at the root. Only the series drill-down owns the season folders.
    /// </summary>
    /// <param name="episodesBySeries">Episodes grouped by series name.</param>
    /// <returns>Series folders ordered by name.</returns>
    /// <remarks>
    /// Only seasons and episodes the peer actually advertises appear. A series missing some
    /// episodes simply shows the ones it has; nothing is padded with placeholders, so the list
    /// reflects what is genuinely available to play.
    /// </remarks>
    private IEnumerable<ChannelItemInfo> BuildSeriesFolders(
        Dictionary<string, List<StoredManifestItem>> episodesBySeries)
    {
        foreach (var (seriesName, episodes) in episodesBySeries.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            var episodeCount = episodes.Count;

            yield return new ChannelItemInfo
            {
                // Stable per (series, peer): the name is the only identifier the peer publishes for
                // a series, and it does not change between syncs. A drifting id here would orphan
                // the series on every sync and reset watch state on the episodes beneath it.
                Id = string.Concat(SeriesFolderPrefix, seriesName),
                Name = seriesName,
                Type = ChannelItemType.Folder,
                FolderType = ChannelFolderType.Series,

                // Series and Season are video concepts; Jellyfin's own television entities carry
                // no audio media type.
                MediaType = ChannelMediaType.Video,
                Overview = episodeCount == 1
                    ? "1 episode"
                    : string.Create(CultureInfo.InvariantCulture, $"{episodeCount} episodes"),

                // Surfaced so the client can label the folder without inspecting its children.
                ProductionYear = episodes
                    .Where(e => e.Item.ProductionYear.HasValue)
                    .Select(e => e.Item.ProductionYear)
                    .OrderBy(y => y)
                    .FirstOrDefault(),

                // The peer's own series poster, proxied locally.
                //
                // An episode normally carries no artwork of its own: Jellyfin keeps a show's
                // poster on the Series entity, so the URL is built from whichever episode in the
                // group advertises a series id and tag. They all describe the same show, so the
                // first non-null wins.
                ImageUrl = episodes
                    .Select(e => BuildParentImageUrl(e, ImageKind.Series))
                    .FirstOrDefault(url => url is not null)
            };
        }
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
            overview = string.Concat(SourceQuality.OwnershipNotice, overview);
        }

        overview = string.Concat(SourceQuality.From(item).Details, "\n\n", overview);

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
            MediaType = item.IsAudio
                ? ChannelMediaType.Audio
                : ChannelMediaType.Video,
            ContentType = item.Kind switch
            {
                "Episode" => ChannelMediaContentType.Episode,
                "Movie" => ChannelMediaContentType.Movie,
                _ => ChannelMediaContentType.Clip
            },

            // Metadata is relayed from the owner rather than re-scraped locally, so the peer's
            // item keeps the identity it was matched with (design-decisions §5.4 relies on those ids too).
            Overview = overview,
            ProductionYear = item.ProductionYear,
            PremiereDate = item.PremiereDate,
            OfficialRating = item.OfficialRating,
            CommunityRating = item.CommunityRating,
            RunTimeTicks = item.RunTimeTicks,
            // ChannelManager enumerates these even if the owner has no metadata.
            Genres = new List<string>(item.Genres),
            Studios = new List<string>(item.Studios),
            People = BuildPeople(item),
            IndexNumber = item.IndexNumber,
            ParentIndexNumber = item.ParentIndexNumber,
            SeriesName = item.SeriesName,
            ProviderIds = new Dictionary<string, string>(item.ProviderIds, StringComparer.OrdinalIgnoreCase),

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

            // Parse by NAME only. Enum.TryParse also accepts a numeric string, so a peer sending
            // Type = "5" would bind an arbitrary enumeration member instead of failing to Unknown.
            var kind = Enum.TryParse<PersonKind>(person.Type, ignoreCase: true, out var parsed)
                && Enum.IsDefined(parsed)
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
    internal static string StripMetadataSuffix(string id)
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
    /// <param name="imageUrl">The poster URL generated by BuildImageUrl.</param>
    /// <returns>An id that round-trips through a URL and changes with the metadata.</returns>
    /// <remarks>
    /// The cache key alone is stable, which is what drill-down and playback need. But a stable id
    /// also means Jellyfin keeps the first version of an item forever, because it only writes
    /// metadata when the item is new. Appending a short metadata digest gives both properties:
    /// unchanged items keep their identity and watch state, changed ones are rebuilt.
    /// </remarks>
    private static string BuildMetadataAwareId(string cacheKey, ManifestItem item, string? imageUrl)
    {
        // BuildImageUrl appends a short-lived access token as the last parameter.
        // Keep the full URL on ChannelItemInfo, but use only its stable portion for identity.
        var artwork = imageUrl ?? string.Empty;
        var tokenStart = artwork.IndexOf("&streamToken=", StringComparison.Ordinal);
        if (tokenStart >= 0)
        {
            artwork = artwork[..tokenStart];
        }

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
            .Append(artwork);

        var digest = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(material.ToString()));

        // 16 hex chars is ample to distinguish revisions without making the URL unwieldy.
        return string.Concat(cacheKey, "-", Convert.ToHexStringLower(digest)[..16]);
    }

    /// <summary>
    /// Which parent entity an image belongs to.
    /// </summary>
    /// <remarks>
    /// Jellyfin keeps a show's poster on the Series and a season's on the Season, so an episode's own
    /// image tags are usually empty. A grouped folder has no peer item of its own, so its artwork is
    /// fetched from the parent entity that does hold it.
    /// </remarks>
    private enum ImageKind
    {
        /// <summary>The Series entity.</summary>
        Series,

        /// <summary>The Season entity.</summary>
        Season
    }

    /// <summary>
    /// Builds a proxied image URL for an episode's series or season artwork.
    /// </summary>
    /// <param name="entry">The episode's catalogue entry.</param>
    /// <param name="kind">Which parent to take the artwork from.</param>
    /// <returns>An absolute image URL, or null when the peer published no such artwork.</returns>
    /// <remarks>
    /// <para>
    /// Reuses the existing per-item image proxy by addressing the PARENT's id, so no new route or
    /// token format is needed: the proxy already accepts any peer item id and validates the token
    /// against it.
    /// </para>
    /// <para>
    /// Null whenever the peer advertised no artwork for that parent. That is the common case for a
    /// library whose shows were never scraped, and returning null lets the client fall back to its
    /// own placeholder rather than rendering a broken image.
    /// </para>
    /// </remarks>
    private string? BuildParentImageUrl(StoredManifestItem entry, ImageKind kind)
    {
        var item = entry.Item;

        var (parentId, tag) = kind switch
        {
            ImageKind.Series => (item.SeriesId, item.SeriesImageTag),
            _ => (item.SeasonId, item.SeasonImageTag)
        };

        if (string.IsNullOrEmpty(parentId) || string.IsNullOrEmpty(tag))
        {
            return null;
        }

        var peer = Plugin.Instance?.Configuration.Peers.FirstOrDefault(
            p => string.Equals(p.ResolvePeerId(), entry.PeerServerId, StringComparison.Ordinal));

        if (peer is null || string.IsNullOrWhiteSpace(peer.BaseUrl))
        {
            return null;
        }

        // Absolute, for the same reason the item image URL must be: ChannelManager stores ImageUrl
        // via SetImagePath, which treats a non-http value as a local file and silently renders none.
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{_applicationHost.GetApiUrlForLocalAccess()}/P2PShare/Image/{entry.PeerServerId}/{Uri.EscapeDataString(parentId)}?type=Primary&tag={Uri.EscapeDataString(tag)}&streamToken={Uri.EscapeDataString(_streamTokens.IssueImage(entry.PeerServerId, parentId, "Primary", tag))}");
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
            p => string.Equals(p.ResolvePeerId(), entry.PeerServerId, StringComparison.Ordinal));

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
            $"{_applicationHost.GetApiUrlForLocalAccess()}/P2PShare/Image/{entry.PeerServerId}/{Uri.EscapeDataString(entry.PeerItemId)}?type={Uri.EscapeDataString(imageType)}&tag={Uri.EscapeDataString(tag)}&streamToken={Uri.EscapeDataString(_streamTokens.IssueImage(entry.PeerServerId, entry.PeerItemId, imageType, tag))}");
    }

    /// <summary>
    /// Provider ids that identify a SINGLE title and are therefore safe to match on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An allowlist rather than a denylist, because the failure mode is silent and destructive: an
    /// unrecognised id that identifies a group rather than a title makes unrelated films look like
    /// duplicates, and with "hide items I may already own" enabled they vanish from the channel.
    /// A new provider appearing in a manifest must not be able to reintroduce that by default.
    /// </para>
    /// <para>
    /// <c>TmdbCollection</c> is the id that caused the observed bug. It identifies a FRANCHISE, so
    /// every film in a series shares it: bob's "Little Fockers" and alice's already-owned "Meet
    /// the Parents" both carry <c>TmdbCollection = 51509</c>, and the channel concluded she owned
    /// the former. The same collision would hide Mad Max 2 and 3 for anyone owning Mad Max 1, since
    /// all three share <c>TmdbCollection = 8945</c>. Ids of that shape — collections, lists,
    /// people — must never be compared.
    /// </para>
    /// </remarks>
    private static readonly HashSet<string> SingleTitleProviderIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "Imdb",
        "Tmdb",
        "Tvdb",
        "TvRage",
        "AniDB",
        "AniList",
        "MyAnimeList"
    };

    /// <summary>
    /// Determines whether a provider id names one title rather than a group.
    /// </summary>
    /// <param name="key">The provider key from the manifest.</param>
    /// <returns>True when the id is safe to match on.</returns>
    internal static bool IsSingleTitleProviderId(string key)
        => !string.IsNullOrWhiteSpace(key) && SingleTitleProviderIds.Contains(key);

    // Kept as a small single-item adapter for callers that already have the import set.
    private BaseItem? FindLocalMatch(ManifestItem item, HashSet<string>? importedPaths)
        => BuildOwnershipIndex(new[] { item }, importedPaths).Find(item);

    private LocalOwnershipIndex BuildOwnershipIndex(IEnumerable<ManifestItem> items, HashSet<string>? importedPaths)
        => new(
            items,
            query =>
            {
                try
                {
                    return _libraryManager.GetItemList(query);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Duplicate lookup failed");
                    return Array.Empty<BaseItem>();
                }
            },
            importedPaths ?? Enumerable.Empty<string>(),
            path =>
            {
                try
                {
                    return _libraryManager.FindByPath(path, isFolder: false);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not resolve imported file {Path}", path);
                    return null;
                }
            });

    /// <inheritdoc />
    /// <remarks>
    /// design-decisions §3.1: every decision that governs whether playback direct-plays or transcodes is
    /// set here, and the values must be truthful. <c>IsRemote</c> in particular must be
    /// <c>false</c>: when true, Jellyfin may hard-disable direct play and direct stream, and
    /// audio can 302-redirect straight to the raw peer URL, bypassing the cache entirely.
    /// </remarks>
    public Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
    {
        // The id we hand out carries a metadata digest suffix (see BuildMetadataAwareId), while
        // the manifest is keyed by the bare cache key, so strip the suffix before looking up.
        // Without this, playback silently resolves no media source at all.
        // Strip the metadata suffix FIRST. The id handed out is always "<cacheKey>-<16 hex>", so
        // querying the raw id first missed every time and cost an extra SQLite round trip per
        // media-info resolution — which happens per item on a detail page.
        var bareId = StripMetadataSuffix(id);
        var stored = _manifestCache.GetPlaybackItem(bareId, Plugin.Instance?.Configuration.Peers ?? [])
            ?? _manifestCache.GetItem(bareId)
            ?? (string.Equals(bareId, id, StringComparison.Ordinal) ? null : _manifestCache.GetItem(id));
        if (stored is null)
        {
            return Task.FromResult<IEnumerable<MediaSourceInfo>>(Array.Empty<MediaSourceInfo>());
        }

        return Task.FromResult<IEnumerable<MediaSourceInfo>>(
            [BuildSource(stored, _applicationHost.GetApiUrlForLocalAccess(), _streamTokens)]);
    }

    internal static MediaSourceInfo BuildSource(StoredManifestItem stored, string localUrl, StreamTokenService tokens)
    {
        var item = stored.Item;

        return new MediaSourceInfo
        {
            // MUST be a Guid. Clients echo this back as MediaSourceId, and Jellyfin parses it with
            // Guid.Parse for trickplay (DynamicHlsHelper.cs:337) and when resolving the source
            // (StreamingHelpers.cs:135). Using the raw 64-char cache key here throws
            // "Guid should contain 32 digits with 4 dashes" and playback dies with a fatal
            // player error — observed in testing on the HLS/transcode path.
            Id = Cache.MediaSourceIdentity.ToMediaSourceId(stored.CacheKey).ToString("N", CultureInfo.InvariantCulture),
            Name = SourceQuality.From(item).Details,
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
                $"{localUrl}/P2PShare/Stream/{stored.CacheKey}?streamToken={Uri.EscapeDataString(tokens.Issue(stored.CacheKey))}"),

            RunTimeTicks = item.RunTimeTicks,

            // MediaSourceInfo.Bitrate is int?, unlike the long? we carry in the manifest.
            Bitrate = item.Bitrate is { } bitrate && bitrate <= int.MaxValue ? (int)bitrate : null,

            // Advertise the real size so the client's seek bar and buffering logic are sane.
            Size = item.SizeBytes,
            MediaStreams = item.MediaStreams.Where(s => !s.IsExternal).Select(ToMediaStream).ToList()
        };
    }

    internal static MediaStream ToMediaStream(ManifestStream stream)
    {
        var type = stream.Type switch
        {
            "Video" => MediaStreamType.Video,
            "Audio" => MediaStreamType.Audio,
            "Subtitle" => MediaStreamType.Subtitle,
            "EmbeddedImage" => MediaStreamType.EmbeddedImage,
            _ => MediaStreamType.Data
        };

        var mediaStream = new MediaStream
        {
            Index = stream.Index,
            Type = type,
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
            IsForced = stream.IsForced,
            IsHearingImpaired = stream.IsHearingImpaired,
            Title = stream.Title,
            IsInterlaced = stream.IsInterlaced ?? false,
            ChannelLayout = stream.ChannelLayout,
            Language = stream.Language,
            IsDefault = stream.IsDefault,
            Width = stream.Width,
            Height = stream.Height,
            BitRate = stream.BitRate,
            Channels = stream.Channels,
            SampleRate = stream.SampleRate,
            IsExternal = false,
            SupportsExternalStream = false
        };

        // A text codec makes Jellyfin try to extract a local subtitle file from
        // this HTTP source. That filter fails when the file does not exist. Bitmap
        // formats need no text extraction. Keep their real codec so compatible
        // players can select them without forcing a server-side burn-in.
        if (type == MediaStreamType.Subtitle)
        {
            mediaStream.Codec = stream.Codec?.ToLowerInvariant() switch
            {
                "dvd_subtitle" => "dvdsub",
                "hdmv_pgs_subtitle" => "pgssub",
                _ => stream.Codec
            };
            if (mediaStream.IsTextSubtitleStream)
            {
                mediaStream.Codec = null;
            }
        }

        return mediaStream;
    }

    /// <inheritdoc />
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
        => Task.FromResult(new DynamicImageResponse { HasImage = false });

    /// <inheritdoc />
    public IEnumerable<ImageType> GetSupportedChannelImages() => Array.Empty<ImageType>();

    /// <summary>
    /// Returns the whole folder unless the caller explicitly requests a page.
    /// </summary>
    /// <remarks>
    /// Jellyfin 12.4 reconciles the provider response with the library before it applies
    /// client paging. Truncating that response makes every later item look absent.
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

        if (start == 0 && query.Limit is not > 0)
        {
            return ordered;
        }

        var limit = query.Limit is > 0 ? query.Limit.Value : ordered.Count - start;
        return ordered.Skip(start).Take(limit).ToList();
    }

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
