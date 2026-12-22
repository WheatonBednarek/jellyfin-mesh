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
    private readonly string _databasePath;
    private readonly object _initLock = new();
    private bool _initialized;

    /// <summary>
    /// Initializes a new instance of the <see cref="StateStore"/> class.
    /// </summary>
    /// <param name="paths">Resolved plugin paths.</param>
    public StateStore(PluginPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        _databasePath = paths.DatabasePath;

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,

            // Pooling is left ON for throughput, but it carries a sharp edge: a pooled connection
            // holds the file open, so if state.db is deleted out from under a running server the
            // pool keeps serving the now-unlinked inode forever. The plugin then appears to work
            // while persisting nothing, and a restart does not recover it. EnsureDatabaseExists
            // below closes that hole.
            Pooling = true
        }.ToString();
    }

    /// <summary>
    /// Opens a connection, creating the schema on first use.
    /// </summary>
    /// <returns>An open connection the caller must dispose.</returns>
    public SqliteConnection OpenConnection()
    {
        EnsureDatabaseExists();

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

    /// <summary>
    /// Guarantees the database file exists before a connection is opened.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Needed because connection pooling holds an open handle to the file. If state.db is
    /// deleted outside the plugin — an operator cleaning up, a restore, a container bind-mount
    /// reset — the pool keeps serving the unlinked inode, so every write goes to a file with no
    /// name and every read comes back with the old data. The plugin looks healthy while
    /// persisting nothing, and restarting does not help, because the pool is what is stuck.
    /// </para>
    /// <para>
    /// Observed exactly this during testing: a 6.9 GB cache and three manifest rows were
    /// reported while <c>state.db</c> was absent from disk entirely.
    /// </para>
    /// <para>
    /// Dropping the pools when the file has gone is what forces SQLite to create a fresh one.
    /// This is cheap: after the first call the file exists and the check is a single stat.
    /// </para>
    /// </remarks>
    private void EnsureDatabaseExists()
    {
        if (File.Exists(_databasePath))
        {
            return;
        }

        SqliteConnection.ClearAllPools();

        var directory = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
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
