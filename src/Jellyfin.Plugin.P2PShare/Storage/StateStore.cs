using System;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.P2PShare.Storage;

/// <summary>
/// Owns the SQLite database described in HANDOFF §9, deliberately separate from
/// <c>peers.json</c> (secrets there, state here).
/// </summary>
public sealed class StateStore : IDisposable
{
    private readonly string _connectionString;
    private readonly object _initLock = new();
    private bool _initialized;

    /// <summary>
    /// Initializes a new instance of the <see cref="StateStore"/> class.
    /// </summary>
    /// <param name="paths">Resolved plugin paths.</param>
    public StateStore(PluginPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();
    }

    /// <summary>
    /// Opens a connection, creating the schema on first use.
    /// </summary>
    /// <returns>An open connection the caller must dispose.</returns>
    public SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();

        // WAL keeps the nightly sweep and live playback from blocking each other.
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=10000;";
            pragma.ExecuteNonQuery();
        }

        EnsureSchema(connection);
        return connection;
    }

    private void EnsureSchema(SqliteConnection connection)
    {
        lock (_initLock)
        {
            if (_initialized)
            {
                return;
            }

            using var command = connection.CreateCommand();
            command.CommandText = """
                -- What each peer has told us it holds (HANDOFF §9).
                CREATE TABLE IF NOT EXISTS manifest_item (
                    cache_key       TEXT PRIMARY KEY,
                    peer_server_id  TEXT NOT NULL,
                    peer_item_id    TEXT NOT NULL,
                    name            TEXT NOT NULL,
                    kind            TEXT NOT NULL,
                    run_time_ticks  INTEGER NULL,
                    size_bytes      INTEGER NOT NULL,
                    container       TEXT NULL,
                    bitrate         INTEGER NULL,
                    payload_json    TEXT NOT NULL,
                    production_year INTEGER NULL,
                    series_name     TEXT NULL,
                    parent_index    INTEGER NULL,
                    index_number    INTEGER NULL,
                    first_seen_at   TEXT NOT NULL,
                    last_seen_at    TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_manifest_peer ON manifest_item(peer_server_id);
                CREATE INDEX IF NOT EXISTS ix_manifest_item ON manifest_item(peer_server_id, peer_item_id);

                -- Local byte cache. state is one of absent|partial|complete|corrupt.
                CREATE TABLE IF NOT EXISTS cache_entry (
                    cache_key       TEXT PRIMARY KEY,
                    state           TEXT NOT NULL,
                    part_path       TEXT NOT NULL,
                    final_path      TEXT NULL,
                    bytes_present   INTEGER NOT NULL DEFAULT 0,
                    total_bytes     INTEGER NOT NULL DEFAULT -1,
                    verified_at     TEXT NULL,
                    last_played_at  TEXT NULL,
                    pinned          INTEGER NOT NULL DEFAULT 0,
                    imported        INTEGER NOT NULL DEFAULT 0,
                    sha256          TEXT NULL,
                    last_error      TEXT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_cache_state ON cache_entry(state);

                -- Per-peer sync bookkeeping.
                CREATE TABLE IF NOT EXISTS peer_state (
                    server_id     TEXT PRIMARY KEY,
                    last_sync_at  TEXT NULL,
                    last_error    TEXT NULL,
                    reachable     INTEGER NOT NULL DEFAULT 0,
                    manifest_etag TEXT NULL,
                    item_count    INTEGER NOT NULL DEFAULT 0
                );

                -- Records planned/pending imports so the dry-run view can show them
                -- before anything is committed to disk (HANDOFF §6.3).
                CREATE TABLE IF NOT EXISTS import_plan (
                    cache_key    TEXT NOT NULL,
                    peer_server_id TEXT NOT NULL,
                    target_path  TEXT NOT NULL,
                    status       TEXT NOT NULL,
                    reason       TEXT NULL,
                    created_at   TEXT NOT NULL,
                    PRIMARY KEY (cache_key, target_path)
                );
                """;
            command.ExecuteNonQuery();
            _initialized = true;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Connections are pooled and short-lived; nothing persistent to release.
        SqliteConnection.ClearAllPools();
    }
}
