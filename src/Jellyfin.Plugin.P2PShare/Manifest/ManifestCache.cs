using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;
using Jellyfin.Plugin.P2PShare.Peers;
using Jellyfin.Plugin.P2PShare.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Manifest;

/// <summary>
/// Persists and retrieves the manifests pulled from peers.
/// </summary>
public sealed class ManifestCache
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly StateStore _stateStore;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _fallbackCounts = new();

    // Jellyfin checks channel visibility for every user view. Count once per snapshot.
    internal int ChannelOnlyCount(string peerId)
        => _fallbackCounts.GetOrAdd(peerId, id => GetCurrentItems(id).Count(row => !Native.NativeCatalog.CanIndex(row)));

    private readonly ILogger<ManifestCache> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ManifestCache"/> class.
    /// </summary>
    /// <param name="stateStore">State database.</param>
    /// <param name="logger">Logger.</param>
    public ManifestCache(StateStore stateStore, ILogger<ManifestCache> logger)
    {
        _stateStore = stateStore;
        _logger = logger;
    }

    /// <summary>
    /// Replaces all stored items for a peer with a freshly pulled manifest.
    /// </summary>
    /// <param name="peerServerId">Peer server id.</param>
    /// <param name="document">The manifest just fetched.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of items stored.</returns>
    /// <remarks>
    /// design-decisions §5.2: an item disappearing from the manifest marks it <b>stale, not deleted</b>.
    /// Rows are therefore kept so a complete cache file keeps working even if the peer never
    /// returns. An unchanged manifest refreshes peer status without rewriting its item rows.
    /// </remarks>
    public async Task<int> ReplacePeerManifestAsync(
        string peerServerId,
        ManifestDocument document,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(peerServerId);
        ArgumentNullException.ThrowIfNull(document);

        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var etag = ShareService.ComputeETag(document);

        using var connection = _stateStore.OpenConnection();
        using var transaction = connection.BeginTransaction();

        cancellationToken.ThrowIfCancellationRequested();
        using (var unchanged = connection.CreateCommand())
        {
            unchanged.Transaction = transaction;
            unchanged.CommandText = """
                UPDATE peer_state SET last_sync_at = $now, reachable = 1, last_error = NULL
                WHERE server_id = $peer AND manifest_etag = $etag
                RETURNING item_count
                """;
            unchanged.Parameters.AddWithValue("$peer", peerServerId);
            unchanged.Parameters.AddWithValue("$etag", etag);
            unchanged.Parameters.AddWithValue("$now", now);
            var count = unchanged.ExecuteScalar();
            if (count is not null)
            {
                transaction.Commit();
                return Convert.ToInt32(count, CultureInfo.InvariantCulture);
            }
        }

        var stored = 0;

        foreach (var item in document.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(item.IdentitySignature))
            {
                _logger.LogWarning("Manifest item {ItemId} from {Peer} has no identity signature; skipping", item.ItemId, peerServerId);
                continue;
            }

            // The item id is peer-supplied and is later interpolated into an upstream request URL
            // as OUR authenticated credential's target. Accept only the documented shape, a
            // 32-character hex Guid in "N" form, so a peer cannot steer that fetch at an arbitrary
            // path on its own server.
            if (!IsWellFormedItemId(item.ItemId))
            {
                _logger.LogWarning(
                    "Manifest item from {Peer} has a malformed item id; skipping",
                    peerServerId);
                continue;
            }

            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO manifest_item
                    (cache_key, peer_server_id, peer_item_id, name, kind, run_time_ticks, size_bytes,
                     container, bitrate, payload_json, production_year, series_name, parent_index,
                     index_number, first_seen_at, last_seen_at)
                VALUES ($key, $peer, $item, $name, $kind, $runtime, $size, $container, $bitrate,
                        $payload, $year, $series, $parent, $index, $now, $now)
                ON CONFLICT(peer_server_id, cache_key) DO UPDATE SET
                    peer_item_id   = excluded.peer_item_id,
                    name           = excluded.name,
                    kind           = excluded.kind,
                    run_time_ticks = excluded.run_time_ticks,
                    size_bytes     = excluded.size_bytes,
                    container      = excluded.container,
                    bitrate        = excluded.bitrate,
                    payload_json   = excluded.payload_json,
                    production_year= excluded.production_year,
                    series_name    = excluded.series_name,
                    parent_index   = excluded.parent_index,
                    index_number   = excluded.index_number,
                    last_seen_at   = excluded.last_seen_at
                """;
            command.Parameters.AddWithValue("$key", item.IdentitySignature);
            command.Parameters.AddWithValue("$peer", peerServerId);
            command.Parameters.AddWithValue("$item", item.ItemId);
            command.Parameters.AddWithValue("$name", item.Name);
            command.Parameters.AddWithValue("$kind", item.Kind);
            command.Parameters.AddWithValue("$runtime", (object?)item.RunTimeTicks ?? DBNull.Value);
            command.Parameters.AddWithValue("$size", item.SizeBytes);
            command.Parameters.AddWithValue("$container", item.Container);
            command.Parameters.AddWithValue("$bitrate", (object?)item.Bitrate ?? DBNull.Value);
            command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(item, JsonOptions));
            command.Parameters.AddWithValue("$year", (object?)item.ProductionYear ?? DBNull.Value);
            command.Parameters.AddWithValue("$series", (object?)item.SeriesName ?? DBNull.Value);
            command.Parameters.AddWithValue("$parent", (object?)item.ParentIndexNumber ?? DBNull.Value);
            command.Parameters.AddWithValue("$index", (object?)item.IndexNumber ?? DBNull.Value);
            command.Parameters.AddWithValue("$now", now);
            command.ExecuteNonQuery();
            stored++;
        }

        using (var peerCommand = connection.CreateCommand())
        {
            peerCommand.Transaction = transaction;
            peerCommand.CommandText = """
                INSERT INTO peer_state (server_id, last_sync_at, reachable, manifest_etag, item_count, last_error)
                VALUES ($peer, $now, 1, $etag, $count, NULL)
                ON CONFLICT(server_id) DO UPDATE SET
                    last_sync_at = excluded.last_sync_at,
                    reachable = 1,
                    manifest_etag = excluded.manifest_etag,
                    item_count = excluded.item_count,
                    last_error = NULL
                """;
            peerCommand.Parameters.AddWithValue("$peer", peerServerId);
            peerCommand.Parameters.AddWithValue("$now", now);
            peerCommand.Parameters.AddWithValue("$etag", etag);
            // The count we actually accepted, not what the peer claimed: item_count drives the
            // channel's data version, and reporting advertised-but-rejected items would make it
            // disagree with the rows that exist.
            peerCommand.Parameters.AddWithValue("$count", stored);
            peerCommand.ExecuteNonQuery();
        }

        transaction.Commit();
        _fallbackCounts.TryRemove(peerServerId, out _);

        if (stored != document.Items.Count)
        {
            _logger.LogWarning(
                "Peer {Peer} advertised {Advertised} items but only {Stored} were usable; the rest were skipped",
                peerServerId,
                document.Items.Count,
                stored);
        }

        _logger.LogInformation("Stored {Count} manifest items for peer {Peer}", stored, peerServerId);
        return stored;
    }

    /// <summary>
    /// Determines whether a peer-supplied item id has the expected shape.
    /// </summary>
    /// <param name="itemId">The candidate id.</param>
    /// <returns>True when it is a 32-character hexadecimal Guid.</returns>
    /// <remarks>
    /// Jellyfin serialises ids in the 32-character "N" form (no dashes). Anything else cannot be a
    /// real item id, and since this value is concatenated into a URL we call with our own token,
    /// rejecting it here keeps a hostile peer from choosing what we ask its server for.
    /// </remarks>
    public static bool IsWellFormedItemId(string? itemId)
    {
        if (itemId is null || itemId.Length != 32)
        {
            return false;
        }

        foreach (var character in itemId)
        {
            var isHex = (character >= '0' && character <= '9')
                || (character >= 'a' && character <= 'f')
                || (character >= 'A' && character <= 'F');

            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Gets all known items, across peers, newest sighting first.
    /// </summary>
    /// <returns>The stored items.</returns>
    public IReadOnlyList<StoredManifestItem> GetAllItems()
        => Query("SELECT cache_key, peer_server_id, peer_item_id, name, kind, size_bytes, payload_json, last_seen_at FROM manifest_item");

    /// <summary>
    /// Gets all known items for one peer.
    /// </summary>
    /// <param name="peerServerId">Peer server id.</param>
    /// <returns>The stored items.</returns>
    public IReadOnlyList<StoredManifestItem> GetItemsForPeer(string peerServerId)
        => Query(
            "SELECT cache_key, peer_server_id, peer_item_id, name, kind, size_bytes, payload_json, last_seen_at "
            + "FROM manifest_item WHERE peer_server_id = $peer "
            + "ORDER BY name COLLATE NOCASE, cache_key",
            command => command.Parameters.AddWithValue("$peer", peerServerId));

    internal int CurrentCount(string peerId)
    {
        using var connection = _stateStore.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT item_count FROM peer_state WHERE server_id = $peer";
        command.Parameters.AddWithValue("$peer", peerId);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // A replacement stamps every accepted row with the same timestamp, even on pre-upgrade
    // databases. A 304 updates last_sync_at only. An explicit empty manifest has no current rows.
    internal IReadOnlyList<StoredManifestItem> GetCurrentItems(string peerId)
        => Query(
            """
            SELECT cache_key, peer_server_id, peer_item_id, name, kind, size_bytes, payload_json, last_seen_at
            FROM manifest_item
            WHERE peer_server_id = $peer
              AND (SELECT item_count FROM peer_state WHERE server_id = $peer) > 0
              AND last_seen_at = (SELECT MAX(last_seen_at) FROM manifest_item WHERE peer_server_id = $peer)
            ORDER BY peer_item_id, cache_key
            """,
            command => command.Parameters.AddWithValue("$peer", peerId));

    // A disabled or stale peer can sort before the peer currently advertising this file.
    // Prefer a live grant in configured order, retaining the old lookup for offline cache use.
    internal StoredManifestItem? GetPlaybackItem(string key, IEnumerable<PeerConfig> peers)
    {
        var ids = peers.Where(p => p.Enabled).Select(p => p.ResolvePeerId()).ToArray();
        if (ids.Length == 0)
        {
            return null;
        }

        return Query(
            """
            SELECT m.cache_key, m.peer_server_id, m.peer_item_id, m.name, m.kind, m.size_bytes, m.payload_json, m.last_seen_at
            FROM json_each($peers) AS p
            JOIN manifest_item AS m ON m.peer_server_id = p.value AND m.cache_key = $key
            JOIN peer_state AS s ON s.server_id = m.peer_server_id
            WHERE s.item_count > 0 AND m.last_seen_at =
                (SELECT MAX(last_seen_at) FROM manifest_item WHERE peer_server_id = m.peer_server_id)
            ORDER BY s.reachable DESC, p.key LIMIT 1
            """,
            command =>
            {
                command.Parameters.AddWithValue("$peers", JsonSerializer.Serialize(ids));
                command.Parameters.AddWithValue("$key", key);
            }).FirstOrDefault();
    }

    internal IReadOnlyList<StoredManifestItem> GetItemsByKeys(IEnumerable<string> keys, IEnumerable<string> peers)
        => Query(
            """
            SELECT cache_key, peer_server_id, peer_item_id, name, kind, size_bytes, payload_json, last_seen_at
            FROM manifest_item
            WHERE peer_server_id IN (SELECT value FROM json_each($peers))
              AND cache_key IN (SELECT value FROM json_each($keys))
            ORDER BY peer_server_id
            """,
            command =>
            {
                command.Parameters.AddWithValue("$peers", JsonSerializer.Serialize(peers));
                command.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(keys));
            });

    // Filter on manifest columns before deserializing. Opening one season
    // should not load every film, cast list and episode the peer advertises.
    internal IReadOnlyList<StoredManifestItem> GetSeriesItems(string peerServerId, string series, int? season)
        => Query(
            """
            SELECT cache_key, peer_server_id, peer_item_id, name, kind, size_bytes, payload_json, last_seen_at
            FROM manifest_item
            WHERE peer_server_id = $peer AND trim(series_name, char(32, 9, 10, 13)) = $series
                AND ($season IS NULL OR coalesce(parent_index, 0) = $season)
            ORDER BY name COLLATE NOCASE, cache_key
            """,
            command =>
            {
                command.Parameters.AddWithValue("$peer", peerServerId);
                command.Parameters.AddWithValue("$series", series);
                command.Parameters.AddWithValue("$season", (object?)season ?? DBNull.Value);
            });

    /// <summary>Gets the persisted status of one peer without loading its item payloads.</summary>
    /// <param name="peerServerId">Peer server id.</param>
    /// <returns>Known row count, latest item sighting and latest successful sync.</returns>
    public (int ItemCount, DateTime? LastItemSeenUtc, DateTime? LastSyncUtc) GetPeerSummary(string peerServerId)
    {
        ArgumentNullException.ThrowIfNull(peerServerId);
        using var connection = _stateStore.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*), MAX(last_seen_at),
                (SELECT last_sync_at FROM peer_state WHERE server_id = $peer)
            FROM manifest_item WHERE peer_server_id = $peer
            """;
        command.Parameters.AddWithValue("$peer", peerServerId);
        using var reader = command.ExecuteReader();
        reader.Read();
        return (reader.GetInt32(0), ReadUtc(reader, 1), ReadUtc(reader, 2));
    }

    private static DateTime? ReadUtc(Microsoft.Data.Sqlite.SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal)
            ? null
            : DateTime.Parse(reader.GetString(ordinal), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    /// <summary>
    /// Looks up a single item by cache key.
    /// </summary>
    /// <param name="cacheKey">Identity signature.</param>
    /// <returns>The item, or null.</returns>
    /// <remarks>
    /// The key is no longer unique on its own: two peers offering identical content legitimately
    /// produce the same signature. The owner is disambiguated by the deterministic secondary
    /// ordering below, so a given key always resolves to the same peer across calls — necessary
    /// because callers use the result to decide which server to fetch bytes from.
    /// </remarks>
    public StoredManifestItem? GetItem(string cacheKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheKey);

        return Query(
            "SELECT cache_key, peer_server_id, peer_item_id, name, kind, size_bytes, payload_json, last_seen_at "
            + "FROM manifest_item WHERE cache_key = $key "
            + "ORDER BY peer_server_id",
            command => command.Parameters.AddWithValue("$key", cacheKey))
            .FirstOrDefault();
    }

    /// <summary>
    /// Looks up a single item by cache key within one peer.
    /// </summary>
    /// <param name="peerServerId">The owning peer's server id.</param>
    /// <param name="cacheKey">Identity signature.</param>
    /// <returns>The item, or null.</returns>
    public StoredManifestItem? GetItemForPeer(string peerServerId, string cacheKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(peerServerId);
        ArgumentException.ThrowIfNullOrEmpty(cacheKey);

        return Query(
            "SELECT cache_key, peer_server_id, peer_item_id, name, kind, size_bytes, payload_json, last_seen_at "
            + "FROM manifest_item WHERE cache_key = $key AND peer_server_id = $peer",
            command =>
            {
                command.Parameters.AddWithValue("$key", cacheKey);
                command.Parameters.AddWithValue("$peer", peerServerId);
            })
            .FirstOrDefault();
    }

    /// <summary>
    /// Records that a peer could not be reached.
    /// </summary>
    /// <param name="peerServerId">Peer server id.</param>
    /// <param name="error">The error text.</param>
    /// <returns>A task.</returns>
    public Task MarkUnreachableAsync(string peerServerId, string error)
    {
        using var connection = _stateStore.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO peer_state (server_id, last_sync_at, reachable, item_count, last_error)
            VALUES ($peer, NULL, 0, 0, $error)
            ON CONFLICT(server_id) DO UPDATE SET reachable = 0, last_error = excluded.last_error
            """;
        command.Parameters.AddWithValue("$peer", peerServerId);
        command.Parameters.AddWithValue("$error", error ?? string.Empty);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Records that a peer answered, without rewriting its catalogue.
    /// </summary>
    /// <param name="peerServerId">Peer server id.</param>
    /// <returns>A task.</returns>
    /// <remarks>
    /// Needed for the 304 path: an unchanged manifest is still a successful sync, and leaving the
    /// row marked unreachable would report a healthy peer as offline.
    /// </remarks>
    public Task MarkReachableAsync(string peerServerId)
    {
        ArgumentException.ThrowIfNullOrEmpty(peerServerId);

        using var connection = _stateStore.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE peer_state
            SET reachable = 1, last_sync_at = $now, last_error = NULL
            WHERE server_id = $peer
            """;
        command.Parameters.AddWithValue("$peer", peerServerId);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Gets the stored manifest etag for a peer, if one was recorded.
    /// </summary>
    /// <param name="peerServerId">Peer server id.</param>
    /// <returns>The etag, or null.</returns>
    /// <remarks>
    /// Durable, unlike the etag kept on the configuration object: Jellyfin replaces the
    /// configuration instance on every save, which silently discarded anything written to it.
    /// </remarks>
    public string? GetStoredEtag(string peerServerId)
    {
        ArgumentException.ThrowIfNullOrEmpty(peerServerId);

        using var connection = _stateStore.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT manifest_etag FROM peer_state WHERE server_id = $peer";
        command.Parameters.AddWithValue("$peer", peerServerId);

        var value = command.ExecuteScalar();
        // Legacy validators only covered IDs and sizes. Sending one to an older peer could yield
        // 304 while artwork or stream metadata has changed, so force a full refresh after upgrade.
        return value is string etag && etag.StartsWith("\"v2-", StringComparison.Ordinal) ? etag : null;
    }

    /// <summary>
    /// Gets a token that changes whenever the stored catalogue changes.
    /// </summary>
    /// <returns>An opaque change token.</returns>
    /// <remarks>
    /// <para>
    /// Backs the channel's <c>DataVersion</c>. The previous implementation derived it from
    /// <c>PeerConfig.ManifestEtag</c>, which was assigned in memory and never persisted — and
    /// Jellyfin replaces the configuration object on save (BasePluginOfT.cs:163-172), so the value
    /// was routinely empty. A constant DataVersion is not cosmetic: ChannelManager hashes it into
    /// its on-disk channel cache filename, so a stale value means the item list is served from
    /// cache indefinitely and newly synced manifests never appear.
    /// </para>
    /// <para>
    /// Read from the database so it changes exactly when the data does, and survives a restart.
    /// </para>
    /// </remarks>
    public string GetCatalogueVersion()
    {
        try
        {
            using var connection = _stateStore.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT
                    (SELECT COUNT(*) FROM manifest_item),
                    (SELECT COALESCE(MAX(last_seen_at), '') FROM manifest_item),
                    (SELECT COALESCE(SUM(item_count), 0) FROM peer_state)
                """;

            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                return "p2pshare-empty";
            }

            var count = reader.GetInt64(0);
            var newest = reader.GetString(1);
            var advertised = reader.GetInt64(2);

            return string.Create(
                CultureInfo.InvariantCulture,
                $"p2pshare-{count}-{advertised}-{newest}");
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            // A database that cannot be read must not make the channel version flap between
            // values on every call; report a stable constant instead.
            _logger.LogWarning(ex, "Could not read the catalogue version for the channel data version");
            return "p2pshare-unknown";
        }
    }

    private List<StoredManifestItem> Query(string sql, Action<Microsoft.Data.Sqlite.SqliteCommand>? bind = null)
    {
        var results = new List<StoredManifestItem>();

        using var connection = _stateStore.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        bind?.Invoke(command);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var payload = reader.GetString(6);
            results.Add(new StoredManifestItem
            {
                CacheKey = reader.GetString(0),
                PeerServerId = reader.GetString(1),
                PeerItemId = reader.GetString(2),
                Name = reader.GetString(3),
                Kind = reader.GetString(4),
                SizeBytes = reader.GetInt64(5),
                Item = JsonSerializer.Deserialize<ManifestItem>(payload, JsonOptions) ?? new ManifestItem(),
                LastSeenAt = DateTime.Parse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            });
        }

        return results;
    }
}

/// <summary>
/// A manifest item plus the peer it came from.
/// </summary>
public class StoredManifestItem
{
    /// <summary>Gets or sets the cache key.</summary>
    public string CacheKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the owning peer's server id.</summary>
    public string PeerServerId { get; set; } = string.Empty;

    /// <summary>Gets or sets the peer's item id.</summary>
    public string PeerItemId { get; set; } = string.Empty;

    /// <summary>Gets or sets the display name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the item kind.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the advertised size.</summary>
    public long SizeBytes { get; set; }

    /// <summary>Gets or sets the full manifest payload.</summary>
    public ManifestItem Item { get; set; } = new();

    /// <summary>Gets or sets when the peer last advertised this item.</summary>
    public DateTime LastSeenAt { get; set; }
}
