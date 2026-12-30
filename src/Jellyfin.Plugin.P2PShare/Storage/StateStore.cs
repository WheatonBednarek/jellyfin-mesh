using System;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.P2PShare.Storage;

/// <summary>
/// Owns the SQLite database described in design-decisions §8, deliberately separate from
/// <c>peers.json</c> (secrets there, state here).
/// </summary>
public sealed class StateStore : IDisposable
{
    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly object _initLock = new();
    private volatile bool _initialized;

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
                -- What each peer has told us it holds (design-decisions §8).
                --
                -- The key is (peer_server_id, cache_key), NOT cache_key alone. The cache key is a
                -- content signature with no peer identity in it, so two peers offering the same
                -- file produced the same key and the second sync OVERWROTE the first peer's row —
                -- reassigning peer_server_id. One peer's channel then showed zero items and the
                -- other's items were fetched from the wrong server. Verified against real SQLite:
                -- two peers, one row, all items attributed to whichever synced last.
                CREATE TABLE IF NOT EXISTS manifest_item (
                    cache_key       TEXT NOT NULL,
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
                    last_seen_at    TEXT NOT NULL,
                    PRIMARY KEY (peer_server_id, cache_key)
                );
                CREATE INDEX IF NOT EXISTS ix_manifest_peer ON manifest_item(peer_server_id);
                CREATE INDEX IF NOT EXISTS ix_manifest_snapshot ON manifest_item(peer_server_id, last_seen_at);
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
                -- before anything is committed to disk (design-decisions §5.3).
                CREATE TABLE IF NOT EXISTS import_plan (
                    cache_key    TEXT NOT NULL,
                    peer_server_id TEXT NOT NULL,
                    target_path  TEXT NOT NULL,
                    status       TEXT NOT NULL,
                    reason       TEXT NULL,
                    created_at   TEXT NOT NULL,
                    PRIMARY KEY (cache_key, target_path)
                );

                -- Schema version, so a structural change can migrate an existing database.
                -- CREATE TABLE IF NOT EXISTS silently does nothing to a table that already
                -- exists, so a key change needs explicit migration or deployed databases keep
                -- the old shape forever.
                CREATE TABLE IF NOT EXISTS schema_version (
                    version INTEGER NOT NULL
                );
                """;
            command.ExecuteNonQuery();

            // Migrate on a SEPARATE connection that this method owns and commits.
            //
            // Running the rebuild on the caller's pooled connection left it uncommitted: the
            // migrating connection saw the new schema while every other connection — and the file
            // itself — still showed the old single-column key, so the collision this migration
            // exists to fix reappeared on the next write. A dedicated connection with an explicit
            // commit is what actually persists the change.
            using (var migration = new SqliteConnection(_connectionString))
            {
                migration.Open();
                MigrateManifestPrimaryKey(migration);
            }

            _initialized = true;
        }
    }

    /// <summary>
    /// Migrates <c>manifest_item</c> from a single-column to a composite primary key.
    /// </summary>
    /// <param name="connection">An open connection.</param>
    /// <remarks>
    /// <para>
    /// Pre-composite-key databases declared <c>cache_key</c> alone as the primary key, which made
    /// two peers sharing a file fight over one row. SQLite cannot alter a primary key in place, so
    /// the table is rebuilt: create the new shape, copy, drop, rename.
    /// </para>
    /// <para>
    /// The copy de-duplicates defensively with <c>GROUP BY</c> even though the old key could not
    /// have held duplicates — belt and braces, since this runs against live user data.
    /// </para>
    /// </remarks>
    private static void MigrateManifestPrimaryKey(SqliteConnection connection)
    {
        if (CurrentSchemaVersion(connection) >= 2)
        {
            return;
        }

        // Only rebuild when the old single-column key is actually present. A database created by
        // this release already has the composite key, so it is simply stamped as current.
        if (!ManifestPrimaryKeyIsCacheKeyOnly(connection))
        {
            SetSchemaVersion(connection, 2);
            return;
        }

        // Run the rebuild inside an explicit transaction and COMMIT it.
        //
        // This must commit explicitly: without it the DDL is left in an implicit transaction that
        // the pooled connection never commits, so the migrating connection sees the new schema
        // while every other connection still sees the old single-column key — and the collision
        // this migration exists to fix reappears on the next write.
        using (var transaction = connection.BeginTransaction())
        {
            using (var migrate = connection.CreateCommand())
            {
                migrate.Transaction = transaction;
                migrate.CommandText = """
                    DROP INDEX IF EXISTS ix_manifest_peer;
                    DROP INDEX IF EXISTS ix_manifest_item;

                    ALTER TABLE manifest_item RENAME TO manifest_item_old;

                    CREATE TABLE manifest_item (
                        cache_key       TEXT NOT NULL,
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
                        last_seen_at    TEXT NOT NULL,
                        PRIMARY KEY (peer_server_id, cache_key)
                    );

                    INSERT INTO manifest_item
                        (cache_key, peer_server_id, peer_item_id, name, kind, run_time_ticks, size_bytes,
                         container, bitrate, payload_json, production_year, series_name, parent_index,
                         index_number, first_seen_at, last_seen_at)
                    SELECT cache_key, peer_server_id, peer_item_id, name, kind, run_time_ticks, size_bytes,
                           container, bitrate, payload_json, production_year, series_name, parent_index,
                           index_number, first_seen_at, last_seen_at
                    FROM manifest_item_old
                    GROUP BY peer_server_id, cache_key;

                    DROP TABLE manifest_item_old;

                    CREATE INDEX IF NOT EXISTS ix_manifest_peer ON manifest_item(peer_server_id);
                    CREATE INDEX IF NOT EXISTS ix_manifest_item ON manifest_item(peer_server_id, peer_item_id);
                    """;
                migrate.ExecuteNonQuery();
            }

            transaction.Commit();
        }

        SetSchemaVersion(connection, 2);
    }

    /// <summary>
    /// Determines whether <c>manifest_item</c> still has the old single-column key.
    /// </summary>
    /// <param name="connection">An open connection.</param>
    /// <returns>True when <c>cache_key</c> alone is the primary key.</returns>
    private static bool ManifestPrimaryKeyIsCacheKeyOnly(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('manifest_item') WHERE pk > 0";

        var primaryKeyColumns = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        return primaryKeyColumns == 1;
    }

    private static int CurrentSchemaVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_version";
        return (int)Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void SetSchemaVersion(SqliteConnection connection, int version)
    {
        using var transaction = connection.BeginTransaction();

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM schema_version; INSERT INTO schema_version (version) VALUES ($version);";
            command.Parameters.AddWithValue("$version", version);
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Connections are pooled and short-lived; nothing persistent to release.
        SqliteConnection.ClearAllPools();
    }
}
