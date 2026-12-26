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
/// design-decisions §2 decision 1: remote items surface via <see cref="IChannel"/>, not virtual library
/// items, so peer state never enters the local library database and a departed peer leaves no
/// orphaned rows.
/// </para>
/// <para>
/// design-decisions §6: the word "channel" never appears in the UI. <see cref="Name"/> renders as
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
    }

    /// <inheritdoc />
    public string Name => "Shared";

    /// <inheritdoc />
    public string Description => "Media shared with you by other Jellyfin instances.";

    /// <inheritdoc />
    // Bumping this string invalidates Jellyfin's cached copy of channel items, which is how a
    // freshly pulled manifest becomes visible without a restart.
    //
    // Derived from the database, not from the configuration object. The etag kept on
    // PeerConfig was assigned in memory and never persisted, and Jellyfin replaces the
    // configuration instance on every save (BasePluginOfT.cs:163-172), so it was routinely
    // empty — collapsing this to a constant. ChannelManager hashes DataVersion into its on-disk
    // channel cache filename, so a constant value means the item list is served from cache
    // forever and a newly synced manifest is never shown.
    // Older cache files can describe a partial folder even after an interrupted refresh.
    public string DataVersion => "stable-artwork-v3-" + _manifestCache.GetCatalogueVersion();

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

        var seasons = episodes
            .GroupBy(e => e.Entry.Item.ParentIndexNumber ?? 0)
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
                ImageUrl = g.Select(e => BuildParentImageUrl(e.Entry, ImageKind.Season))
                    .FirstOrDefault(url => url is not null),

                Overview = g.Count() == 1
                    ? "1 episode"
                    : string.Create(CultureInfo.InvariantCulture, $"{g.Count()} episodes")
            })
            .ToList();

        return new ChannelItemResult
        {
            Items = ApplyPaging(seasons, query),
            TotalRecordCount = seasons.Count
        };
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
        var episodes = EpisodesForSeries(configuration, seriesName)
            .Where(e => (e.Entry.Item.ParentIndexNumber ?? 0) == seasonNumber)
            .OrderBy(e => e.Entry.Item.IndexNumber ?? 0)
            .ToList();

        var importedPaths = LoadImportedPaths(configuration);

        var items = new List<ChannelItemInfo>();
        foreach (var (entry, peer) in episodes)
        {
            var localMatch = FindLocalMatch(entry.Item, importedPaths);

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
    /// <returns>The matching entries and their peer configuration.</returns>
    private List<(StoredManifestItem Entry, PeerConfig Peer)> EpisodesForSeries(
        PluginConfiguration configuration,
        string seriesName)
    {
        var results = new List<(StoredManifestItem Entry, PeerConfig Peer)>();

        foreach (var peer in configuration.Peers.Where(p => p.Enabled))
        {
            foreach (var entry in _manifestCache.GetItemsForPeer(peer.ResolvePeerId()))
            {
                if (IsEpisode(entry.Item)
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

    private ChannelItemResult BuildTopLevel(PluginConfiguration configuration, InternalChannelItemQuery query)
    {
        var peers = configuration.Peers.Where(p => p.Enabled).ToList();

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

        foreach (var peer in configuration.Peers.Where(p => p.Enabled))
        {
            var peerId = peer.ResolvePeerId();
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
            p => string.Equals(p.ResolvePeerId(), peerId, StringComparison.Ordinal));
        var hideOwned = peer?.HideOwnedItems ?? false;
        var showBadge = peer?.ShowDuplicateBadge ?? true;

        var items = new List<ChannelItemInfo>();

        // Films this plugin already fetched and published into a library. Loaded once per listing
        // rather than per item, and only when a check needs it.
        HashSet<string>? importedPaths = null;
        if (showBadge || hideOwned)
        {
            try
            {
                importedPaths = new HashSet<string>(
                    _cacheStore.ListImportedPaths(),
                    OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex)
            {
                // Fall back to treating nothing as imported. The worst case is a listing that
                // shows an item the user already has locally, which beats failing the channel.
                _logger.LogWarning(ex, "Could not list imported paths; already-imported items may still be listed");
            }
        }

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
              var localMatch = FindLocalMatch(entry.Item, importedPaths);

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
    /// Builds one folder per series, each containing one folder per season.
    /// </summary>
    /// <param name="episodesBySeries">Episodes grouped by series name.</param>
    /// <returns>Folder items, ordered by series then season.</returns>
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
            var seasons = episodes
                .GroupBy(e => e.Item.ParentIndexNumber ?? 0)
                .OrderBy(g => g.Key)
                .ToList();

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

            foreach (var season in seasons)
            {
                var ordered = season.OrderBy(e => e.Item.IndexNumber ?? 0).ToList();

                yield return new ChannelItemInfo
                {
                    Id = string.Create(
                        CultureInfo.InvariantCulture,
                        $"{SeasonFolderPrefix}{seriesName}:{season.Key}"),
                    Name = string.Create(CultureInfo.InvariantCulture, $"Season {season.Key}"),
                      Type = ChannelItemType.Folder,
                      FolderType = ChannelFolderType.Season,
                      MediaType = ChannelMediaType.Video,
                      IndexNumber = season.Key,

                      // The peer's own season poster, proxied locally. Same reasoning as the series
                      // folder: a season entity holds the artwork, not the episode.
                      ImageUrl = ordered
                          .Select(e => BuildParentImageUrl(e, ImageKind.Season))
                          .FirstOrDefault(url => url is not null),

                      Overview = ordered.Count == 1
                          ? "1 episode"
                          : string.Create(CultureInfo.InvariantCulture, $"{ordered.Count} episodes")
                };
            }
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
    /// Looks for a local item with the same provider ids, for the "you may already own this" badge.
    /// </summary>
    /// <param name="item">The remote item.</param>
    /// <returns>A matching local item, or null.</returns>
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

    /// <summary>
    /// Looks for a local item that satisfies this remote item — pre-existing or previously imported.
    /// </summary>
    /// <param name="item">The remote item to match.</param>
    /// <param name="importedPaths">Paths the plugin published into a library, or null.</param>
    /// <returns>A local item that means the user already has these bytes, or null.</returns>
    /// <remarks>
    /// <para>
    /// Two things count as owned. Media the user had before pairing, identified by a shared
    /// provider id, and anything this plugin already imported — an imported film is a complete,
    /// verified file in the library that plays with the peer offline, so re-offering it in the
    /// channel would duplicate the listing and invite a needless second download.
    /// </para>
    /// <para>
    /// An imported copy is matched by PATH rather than by provider id. The path is recorded when
    /// the file is published and does not depend on Jellyfin having run a metadata refresh, so
    /// the import is recognised immediately — whereas an id-based match only succeeds once the
    /// metadata provider has stamped the new file, leaving a window where the item looks unowned.
    /// </para>
    /// <para>
    /// Channel items are still excluded. They belong to the remote catalogue rather than the
    /// user's library, and matching the channel against itself would hide everything.
    /// </para>
    /// </remarks>
    private BaseItem? FindLocalMatch(ManifestItem item, HashSet<string>? importedPaths)
    {
        if (item.ProviderIds.Count == 0)
        {
            return FindImportedMatch(item, importedPaths);
        }

        try
        {
            foreach (var (key, value) in item.ProviderIds)
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                // Only compare ids that name a single title. A collection id is shared by every
                // film in a franchise, so matching on it makes unrelated titles look like
                // duplicates — and a false duplicate is hidden, not merely mislabelled.
                if (!IsSingleTitleProviderId(key))
                {
                    continue;
                }

                var matches = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    HasAnyProviderId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [key] = value },
                    Recursive = true,
                    Limit = 8
                });

                foreach (var candidate in matches)
                {
                    if (candidate is null)
                    {
                        continue;
                    }

                    // Skip channel items, which belong to the remote catalogue rather than the
                    // user's own library.
                    if (candidate.ChannelId != Guid.Empty)
                    {
                        continue;
                    }

                    return candidate;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Duplicate lookup failed for {Name}", item.Name);
        }

        // No pre-existing copy by id. Fall back to the import record, which recognises a file this
        // plugin fetched even before Jellyfin has refreshed its metadata.
        return FindImportedMatch(item, importedPaths);
    }

    /// <summary>
    /// Recognises a library file the plugin imported for this remote item.
    /// </summary>
    /// <param name="item">The remote item.</param>
    /// <param name="importedPaths">Paths the plugin published, or null when not looked up.</param>
    /// <returns>The library item at that path, or null.</returns>
    /// <remarks>
    /// Resolved through the library manager so the returned object is a real library item, which
    /// keeps the duplicate-badge path working for imported films as well as pre-owned ones.
    /// </remarks>
    private BaseItem? FindImportedMatch(ManifestItem item, HashSet<string>? importedPaths)
    {
        if (importedPaths is null || importedPaths.Count == 0)
        {
            return null;
        }

        foreach (var path in importedPaths)
        {
            BaseItem? libraryItem;
            try
            {
                libraryItem = _libraryManager.FindByPath(path, isFolder: false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not resolve the imported file for {Name}", item.Name);
                continue;
            }

            if (libraryItem is null)
            {
                continue;
            }

            // The import record is keyed by cache key, not by remote item, so confirm this really
            // is the same film before treating it as owned. Provider ids are the only stable link
            // between a catalogue entry and the file that was fetched for it.
            if (SharesProviderId(item, libraryItem))
            {
                return libraryItem;
            }
        }

        return null;
    }

    /// <summary>
    /// Determines whether two items refer to the same title.
    /// </summary>
    /// <param name="remote">The catalogue entry.</param>
    /// <param name="local">The library item.</param>
    /// <returns>True when they share at least one provider id.</returns>
    private static bool SharesProviderId(ManifestItem remote, BaseItem local)
    {
        foreach (var (key, value) in remote.ProviderIds)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            // Same rule as the library search: a collection id is shared by a whole franchise, so
            // comparing it would tie an imported film to every other film in its series.
            if (!IsSingleTitleProviderId(key))
            {
                continue;
            }

            if (local.ProviderIds.TryGetValue(key, out var localValue)
                && string.Equals(localValue, value, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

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
        var stored = _manifestCache.GetItem(bareId)
            ?? (string.Equals(bareId, id, StringComparison.Ordinal) ? null : _manifestCache.GetItem(id));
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

        var mediaStream = new MediaStream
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
            IsExternal = false,
            SupportsExternalStream = false
        };

        // Subtitles must be advertised WITHOUT a text codec.
        //
        // Jellyfin decides to burn a subtitle in by extracting it to a local .srt, and it decides
        // whether extraction is possible from the CODEC (MediaStream.IsTextSubtitleStream is
        // derived from IsTextFormat(Codec)). Extraction reads the media through the server's own
        // subtitle pipeline, which knows nothing about this plugin's HTTP stream — the source is
        // Protocol.Http with no attached MediaAttachment, so the .srt is never written. ffmpeg is
        // then handed a filter graph naming a file that does not exist and dies before decoding a
        // single frame:
        //
        //   [Parsed_subtitles_1] Unable to open "/config/data/subtitles/76/.../2.srt"
        //   [AVFilterGraph] Error initializing filters
        //   FFmpeg exited with code 254
        //
        // The user-visible symptom is "playback failed" on any title carrying a subtitle track,
        // which is nearly all of them. Clearing the codec makes IsTextSubtitleStream false, so the
        // track is still listed but is never selected for extraction or burn-in.
        if (type == MediaStreamType.Subtitle)
        {
            mediaStream.Codec = null;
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
