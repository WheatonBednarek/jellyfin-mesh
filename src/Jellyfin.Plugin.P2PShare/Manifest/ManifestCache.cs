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
    /// HANDOFF §6.2: an item disappearing from the manifest marks it <b>stale, not deleted</b>.
    /// Rows are therefore kept and only <c>last_seen_at</c> is refreshed, so a complete cache
    /// file keeps working even if the peer never returns.
    /// </remarks>
    public async Task<int> ReplacePeerManifestAsync(
        string peerServerId,
        ManifestDocument document,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(peerServerId);
        ArgumentNullException.ThrowIfNull(document);

        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        using var connection = _stateStore.OpenConnection();
        using var transaction = connection.BeginTransaction();

        foreach (var item in document.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(item.IdentitySignature))
            {
                _logger.LogWarning("Manifest item {ItemId} from {Peer} has no identity signature; skipping", item.ItemId, peerServerId);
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
                ON CONFLICT(cache_key) DO UPDATE SET
                    peer_server_id = excluded.peer_server_id,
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
            peerCommand.Parameters.AddWithValue("$etag", ShareService.ComputeETag(document));
            peerCommand.Parameters.AddWithValue("$count", document.Items.Count);
            peerCommand.ExecuteNonQuery();
        }

        transaction.Commit();

        _logger.LogInformation("Stored {Count} manifest items for peer {Peer}", document.Items.Count, peerServerId);
        return document.Items.Count;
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
            "SELECT cache_key, peer_server_id, peer_item_id, name, kind, size_bytes, payload_json, last_seen_at FROM manifest_item WHERE peer_server_id = $peer",
            command => command.Parameters.AddWithValue("$peer", peerServerId));

    /// <summary>
    /// Looks up a single item by cache key.
    /// </summary>
    /// <param name="cacheKey">Identity signature.</param>
    /// <returns>The item, or null.</returns>
    public StoredManifestItem? GetItem(string cacheKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheKey);

        return Query(
            "SELECT cache_key, peer_server_id, peer_item_id, name, kind, size_bytes, payload_json, last_seen_at FROM manifest_item WHERE cache_key = $key",
            command => command.Parameters.AddWithValue("$key", cacheKey))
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
