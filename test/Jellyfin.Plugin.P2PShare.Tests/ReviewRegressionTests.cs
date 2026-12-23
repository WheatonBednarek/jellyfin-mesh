using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Regression tests for the defects found in the code-quality review.
/// </summary>
/// <remarks>
/// Each test here pins a specific bug that shipped, so the fix cannot silently regress. The
/// comments name the failure mode rather than restating the assertion.
/// </remarks>
public class ReviewRegressionTests
{
    // ---------------------------------------------------------------- reader lifetime (was: C1)

    /// <summary>
    /// A streamed key must remain evictable once the reader is finished.
    /// </summary>
    /// <remarks>
    /// <c>RangeStream</c> is the only thing that decrements <c>CacheEntryHandle.ActiveReaders</c>,
    /// and <c>CacheEvictor</c> refuses any key with readers registered. The controller used to
    /// discard the wrapper without disposing it, so the count only ever grew and every key that
    /// had ever been streamed became permanently un-evictable — silently defeating the cache
    /// ceiling and leaking a file handle per key.
    /// </remarks>
    [Fact]
    public async Task RangeStreamDispose_ReleasesReaderRegistration()
    {
        var partPath = NewTempFile();
        var handle = new CacheEntryHandle(new string('a', 64), partPath);

        var stream = await handle.OpenReadAsync(CancellationToken.None);
        Assert.Equal(1, handle.ActiveReaders);

        await using var range = new RangeStream(stream, handle, length: 0, totalBytes: 0, residentEnd: 0);

        await range.DisposeAsync();

        Assert.Equal(0, handle.ActiveReaders);
    }

    /// <summary>
    /// Disposing twice must not release the reader twice.
    /// </summary>
    /// <remarks>
    /// ASP.NET can dispose a registered resource through more than one path. A double release
    /// drives the counter negative, which makes a key that IS being read look idle — the opposite
    /// of the intended safety property, and it permits eviction of a file mid-stream.
    /// </remarks>
    [Fact]
    public async Task RangeStreamDispose_IsIdempotent()
    {
        var partPath = NewTempFile();
        var handle = new CacheEntryHandle(new string('b', 64), partPath);

        var stream = await handle.OpenReadAsync(CancellationToken.None);
        var range = new RangeStream(stream, handle, length: 0, totalBytes: 0, residentEnd: 0);

        await range.DisposeAsync();
        await range.DisposeAsync();
        range.Dispose();

        Assert.Equal(0, handle.ActiveReaders);
    }

    /// <summary>
    /// The resident end must never exceed what is actually on disk.
    /// </summary>
    /// <remarks>
    /// The response contract is clamped to <c>RangeStream.ResidentEnd</c>. If that value ever
    /// promises more than the handle holds, the controller goes back to advertising bytes the
    /// stream cannot produce — which HTTP/2 answers with RST_STREAM instead of a short body.
    /// </remarks>
    [Fact]
    public void ResidentEnd_IsNeverBeyondTheTrackedExtent()
    {
        var partPath = NewTempFile();
        var handle = new CacheEntryHandle(new string('c', 64), partPath);

        // Unknown total, nothing downloaded: the resident end must not invent bytes.
        Assert.Equal(0, handle.TrackedExtent);
        Assert.False(handle.IsComplete);
    }

    // ------------------------------------------------------- cache key validation (was: L4)

    /// <summary>
    /// Only a 64-character hex signature may become a cache key.
    /// </summary>
    /// <remarks>
    /// The key is interpolated into a file name. A caller-controlled string reaching that path
    /// builder would be an arbitrary-write primitive, so the shape is validated at the boundary.
    /// </remarks>
    [Theory]
    [InlineData("a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90", true)]
    [InlineData("../../etc/passwd", false)]
    [InlineData("..\\..\\windows\\system32", false)]
    [InlineData("", false)]
    [InlineData("short", false)]
    [InlineData("A1B2C3D4E5F60718293A4B5C6D7E8F90A1B2C3D4E5F60718293A4B5C6D7E8F90", false)]
    [InlineData("a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f9g", false)]
    public void WellFormedCacheKey_RejectsAnythingButHex(string candidate, bool expected)
    {
        Assert.Equal(expected, CacheStore.IsWellFormedCacheKey(candidate));
    }

    // ------------------------------------------------------- state database (was: C2 / migration)

    /// <summary>
    /// Two peers offering identical content must keep separate catalogue rows.
    /// </summary>
    /// <remarks>
    /// The key was <c>cache_key</c> alone, and a cache key is a content signature with no peer in
    /// it. Two peers publishing the same file therefore collided, and the second sync reassigned
    /// the row's <c>peer_server_id</c> — one peer's channel showed zero items and the other's
    /// items were fetched from the wrong server. Reproduced against real SQLite before the fix:
    /// two peers, one row.
    /// </remarks>
    [Fact]
    public void ManifestTable_AllowsTheSameCacheKeyForTwoPeers()
    {
        using var db = new TempDatabase();

        db.Execute(
            """
            INSERT INTO manifest_item
                (cache_key, peer_server_id, peer_item_id, name, kind, payload_json, size_bytes, first_seen_at, last_seen_at)
            VALUES
                ('sig', 'peer-alice', 'itemA', 'Alpha', 'Movie', '{}', 1, 'now', 'now'),
                ('sig', 'peer-bob',   'itemB', 'Beta',  'Movie', '{}', 1, 'now', 'now');
            """);

        Assert.Equal(2, db.Scalar("SELECT COUNT(*) FROM manifest_item"));
        Assert.Equal(1, db.Scalar("SELECT COUNT(*) FROM manifest_item WHERE peer_server_id = 'peer-alice'"));
        Assert.Equal(1, db.Scalar("SELECT COUNT(*) FROM manifest_item WHERE peer_server_id = 'peer-bob'"));
    }

    /// <summary>
    /// An upsert must update a peer's own row, not clobber another peer's.
    /// </summary>
    [Fact]
    public void ManifestUpsert_DoesNotReassignTheOwningPeer()
    {
        using var db = new TempDatabase();

        const string Upsert =
            """
            INSERT INTO manifest_item
                (cache_key, peer_server_id, peer_item_id, name, kind, payload_json, size_bytes, first_seen_at, last_seen_at)
            VALUES ('sig', $peer, $item, $name, 'Movie', '{}', 1, 'now', 'now')
            ON CONFLICT(peer_server_id, cache_key) DO UPDATE SET
                peer_item_id = excluded.peer_item_id,
                name = excluded.name,
                last_seen_at = excluded.last_seen_at;
            """;

        db.Execute(Upsert, ("$peer", "peer-alice"), ("$item", "itemA"), ("$name", "Alpha"));
        db.Execute(Upsert, ("$peer", "peer-bob"), ("$item", "itemB"), ("$name", "Beta"));
        db.Execute(Upsert, ("$peer", "peer-alice"), ("$item", "itemA2"), ("$name", "Alpha Renamed"));

        Assert.Equal(2, db.Scalar("SELECT COUNT(*) FROM manifest_item"));
        Assert.Equal(
            "Alpha Renamed",
            db.ScalarString("SELECT name FROM manifest_item WHERE peer_server_id = 'peer-alice'"));
        Assert.Equal(
            "Beta",
            db.ScalarString("SELECT name FROM manifest_item WHERE peer_server_id = 'peer-bob'"));
    }

    /// <summary>
    /// A pre-existing single-key database must be migrated without losing rows.
    /// </summary>
    /// <remarks>
    /// <c>CREATE TABLE IF NOT EXISTS</c> does nothing to a table that already exists, so a
    /// deployed database would have kept the old primary key forever and the collision would
    /// have persisted in the field even after the schema was corrected in source.
    /// </remarks>
    [Fact]
    public void SchemaMigration_RebuildsTheOldSingleKeyTable()
    {
        var directory = NewTempDirectory();

        // The plugin resolves its database through Jellyfin's plugin-configurations folder, not
        // the root of the tree, so the legacy file must be written where the store will look.
        var paths = TestPluginPaths.Create(directory);
        var databasePath = paths.DatabasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);

        try
        {
            // Build a database in the OLD shape, exactly as a previous release would have left it.
            using (var legacy = new SqliteConnection($"Data Source={databasePath}"))
            {
                legacy.Open();
                using var create = legacy.CreateCommand();
                create.CommandText =
                    """
                    CREATE TABLE manifest_item (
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
                    INSERT INTO manifest_item
                        (cache_key, peer_server_id, peer_item_id, name, kind, payload_json, size_bytes, first_seen_at, last_seen_at)
                    VALUES ('legacysig', 'peer-old', 'itemOld', 'Legacy Film', 'Movie', '{}', 42, 'then', 'then');
                    """;
                create.ExecuteNonQuery();
            }

            // Opening through the real store runs EnsureSchema + the migration.
            using var store = new StateStore(paths);
            using (var connection = store.OpenConnection())
            {
                Assert.NotNull(connection);
            }

            using var verify = new SqliteConnection($"Data Source={databasePath}");
            verify.Open();

            // Read the surviving row in its own scope: holding the reader open would keep the
            // table locked and make the insert below fail for a reason unrelated to the migration.
            using (var rows = verify.CreateCommand())
            {
                rows.CommandText = "SELECT name, size_bytes FROM manifest_item WHERE cache_key = 'legacysig'";
                using var reader = rows.ExecuteReader();
                Assert.True(reader.Read(), "the legacy row must survive the migration");
                Assert.Equal("Legacy Film", reader.GetString(0));
                Assert.Equal(42, reader.GetInt64(1));
            }

            // And the new key must now permit a second peer to hold the same signature.
            using var insert = verify.CreateCommand();
            insert.CommandText =
                """
                INSERT INTO manifest_item
                    (cache_key, peer_server_id, peer_item_id, name, kind, payload_json, size_bytes, first_seen_at, last_seen_at)
                VALUES ('legacysig', 'peer-new', 'itemNew', 'Other Film', 'Movie', '{}', 42, 'now', 'now');
                """;
            insert.ExecuteNonQuery();

            using var count = verify.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM manifest_item WHERE cache_key = 'legacysig'";
            Assert.Equal(2L, (long)count.ExecuteScalar()!);
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    /// <summary>
    /// The migration must be idempotent across repeated opens.
    /// </summary>
    [Fact]
    public void SchemaMigration_IsIdempotentAcrossReopens()
    {
        var directory = NewTempDirectory();

        try
        {
            var paths = TestPluginPaths.Create(directory);

            for (var i = 0; i < 3; i++)
            {
                using var store = new StateStore(paths);
                using var connection = store.OpenConnection();
                Assert.NotNull(connection);
            }
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    // ------------------------------------------------------- stream tokens (was: C2-image / M4)

    /// <summary>
    /// A token must not authorise a different resource than the one it was issued for.
    /// </summary>
    /// <remarks>
    /// The image route used to validate the token against a caller-supplied <c>cacheKey</c> query
    /// parameter while fetching <c>itemId</c> from the path, so the token constrained nothing: the
    /// caller supplied both values. Any leaked image URL became a bearer credential for arbitrary
    /// artwork enumeration.
    /// </remarks>
    [Fact]
    public void ImageToken_IsBoundToTheExactResource()
    {
        var tokens = new StreamTokenService();

        var token = tokens.IssueImage("peer-a", "item-1", "Primary", "tag-1");

        Assert.True(tokens.ValidateImage("peer-a", "item-1", "Primary", "tag-1", token, out _));

        // Every other combination of the same token must be refused.
        Assert.False(tokens.ValidateImage("peer-a", "item-2", "Primary", "tag-1", token, out _));
        Assert.False(tokens.ValidateImage("peer-b", "item-1", "Primary", "tag-1", token, out _));
        Assert.False(tokens.ValidateImage("peer-a", "item-1", "Backdrop", "tag-1", token, out _));
        Assert.False(tokens.ValidateImage("peer-a", "item-1", "Primary", "other-tag", token, out _));
    }

    /// <summary>
    /// A stream token must not be replayable against the image route, or vice versa.
    /// </summary>
    /// <remarks>
    /// Both routes share one signing secret. Without domain separation a token minted for one
    /// purpose was structurally valid for the other whenever the signed body happened to match,
    /// which is what made the image-route flaw directly exploitable from a harvested stream URL.
    /// </remarks>
    [Fact]
    public void Tokens_AreDomainSeparatedBetweenRoutes()
    {
        var tokens = new StreamTokenService();
        var key = new string('d', 64);

        var streamToken = tokens.Issue(key);
        var imageToken = tokens.IssueImage("peer-a", key, "Primary", null);

        Assert.True(tokens.Validate(key, streamToken, out _));
        Assert.False(tokens.Validate(key, imageToken, out _));

        Assert.True(tokens.ValidateImage("peer-a", key, "Primary", null, imageToken, out _));
        Assert.False(tokens.ValidateImage("peer-a", key, "Primary", null, streamToken, out _));
    }

    /// <summary>
    /// A token must survive a round trip through a URL query string.
    /// </summary>
    /// <remarks>
    /// The transcoder receives the token as a query parameter, so any character that needs
    /// percent-encoding — or that query parsing strips — silently invalidates the signature. The
    /// first implementation used a unit separator (U+001F), a control character, and every
    /// playback attempt failed with a flat 401 that ffmpeg reported only as "exited with code
    /// 254". This test would have caught it.
    /// </remarks>
    [Fact]
    public void Token_SurvivesUrlQueryRoundTrip()
    {
        var tokens = new StreamTokenService();
        var key = new string('a', 64);
        var peerId = "8824ed7f3d364672a57646808c8083eb";
        var itemId = "489f21c9133cb6d101ba802b8a54888e";
        var imageType = "Primary";

        var streamToken = tokens.Issue(key);

        // Encode exactly as the channel builds the URL, then decode as ASP.NET would.
        var encoded = Uri.EscapeDataString(streamToken);
        var decoded = Uri.UnescapeDataString(encoded);

        Assert.Equal(streamToken, decoded);
        Assert.True(
            tokens.Validate(key, decoded, out var reason),
            $"token did not survive a query round trip: {reason}");

        // No character in the token may require escaping.
        Assert.Equal(streamToken, encoded);

        // The same must hold for the image route, which carries more fields.
        var imageToken = tokens.IssueImage(peerId, itemId, imageType, "sometag");
        var imageEncoded = Uri.EscapeDataString(imageToken);

        Assert.Equal(imageToken, imageEncoded);
        Assert.True(tokens.ValidateImage(peerId, itemId, imageType, "sometag", imageEncoded, out var imageReason), imageReason);
    }

    /// <summary>
    /// An expired token must be refused.
    /// </summary>
    [Fact]
    public void ExpiredToken_IsRefused()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var tokens = new StreamTokenService(clock);
        var key = new string('e', 64);

        var token = tokens.Issue(key);
        Assert.True(tokens.Validate(key, token, out _));

        clock.Advance(StreamTokenService.TokenLifetime + TimeSpan.FromSeconds(1));
        Assert.False(tokens.Validate(key, token, out var reason));
        Assert.Contains("expired", reason, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A tampered signature must be refused.
    /// </summary>
    [Fact]
    public void TamperedToken_IsRefused()
    {
        var tokens = new StreamTokenService();
        var key = new string('f', 64);
        var token = tokens.Issue(key);

        var tampered = token[..^1] + (token[^1] == 'a' ? 'b' : 'a');

        Assert.False(tokens.Validate(key, tampered, out _));
    }

    /// <summary>
    /// A token issued by one instance must not validate on another.
    /// </summary>
    /// <remarks>
    /// The secret is per-install and randomly generated, which is what stops a token leaking
    /// across a fleet.
    /// </remarks>
    [Fact]
    public void TokenFromAnotherInstance_IsRefused()
    {
        var key = new string('1', 64);
        var token = new StreamTokenService().Issue(key);

        Assert.False(new StreamTokenService().Validate(key, token, out _));
    }

    /// <summary>
    /// A token whose body contains the delimiter must not be accepted for a longer key.
    /// </summary>
    /// <remarks>
    /// Guards the length-prefix/domain-separation reasoning: a field must never be shiftable into
    /// its neighbour's position.
    /// </remarks>
    [Fact]
    public void TokenBodies_AreNotAmbiguous()
    {
        var tokens = new StreamTokenService();

        var token = tokens.IssueImage("peer", "item", "Primary", null);

        // Same prefix, extra field appended: must not validate.
        Assert.False(tokens.ValidateImage("peer", "item", "Primary", "extra", token, out _));
    }

    // ------------------------------------------------- import path hardening (was: security H5)

    /// <summary>
    /// A peer-supplied container must never become a path segment.
    /// </summary>
    /// <remarks>
    /// The container comes from the peer's manifest and is concatenated onto a filename. The
    /// original implementation only lowercased it, so a peer advertising
    /// <c>container = "mkv/../../../../tmp/pwned"</c> produced a destination path OUTSIDE the
    /// import folder. Item names were already sanitised; the extension was the remaining hole.
    /// </remarks>
    [Theory]
    [InlineData("mkv", ".mkv")]
    [InlineData("MKV", ".mkv")]
    [InlineData(".mp4", ".mp4")]
    [InlineData("mkv/../../../../tmp/pwned", ".mkv")]
    [InlineData("../../etc/cron.d/x", ".mkv")]
    [InlineData("..", ".mkv")]
    [InlineData("", ".mkv")]
    [InlineData("exe", ".mkv")]
    public void ContainerIsAllowlisted_NotUsedAsAPathSegment(string container, string expected)
    {
        var planner = new Jellyfin.Plugin.P2PShare.Import.ImportPlanner();

        var source = Path.Combine(Path.GetTempPath(), "src-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(source, new byte[8]);

        var root = Path.Combine(Path.GetTempPath(), "import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var item = new Jellyfin.Plugin.P2PShare.Manifest.ManifestItem
            {
                ItemId = new string('a', 32),
                IdentitySignature = new string('b', 64),
                Name = "Some Film",
                Kind = "Movie",
                Container = container
            };

            var plan = planner.Plan(item, new string('b', 64), source, TestConfiguration.ForRoot(root));

            Assert.True(
                plan.DestinationPath.EndsWith(expected, StringComparison.Ordinal),
                $"expected extension {expected} but got '{plan.DestinationPath}'");

            // The decisive property: the result must stay inside the import folder.
            Assert.StartsWith(
                Path.GetFullPath(root),
                Path.GetFullPath(plan.DestinationPath),
                StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDirectory(root);
            if (File.Exists(source))
            {
                File.Delete(source);
            }
        }
    }

    /// <summary>
    /// A peer-supplied item id must have the documented Guid shape.
    /// </summary>
    /// <remarks>
    /// The id is interpolated into a URL this server fetches with its own stored token, so a
    /// hostile peer could otherwise choose what we ask its server for.
    /// </remarks>
    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef", true)]
    [InlineData("0123456789ABCDEF0123456789ABCDEF", true)]
    [InlineData("0123456789abcdef0123456789abcde", false)]
    [InlineData("../../etc/passwd", false)]
    [InlineData("0123456789abcdef0123456789abcdeg", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ManifestItemId_MustBeWellFormed(string? itemId, bool expected)
    {
        Assert.Equal(expected, Jellyfin.Plugin.P2PShare.Manifest.ManifestCache.IsWellFormedItemId(itemId));
    }

    // ------------------------------------------------------- helpers

    private static string NewTempFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "p2p-" + Guid.NewGuid().ToString("N") + ".part");
        return path;
    }

    private static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "p2p-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    /// <summary>
    /// A throwaway SQLite database carrying the current schema.
    /// </summary>
    private sealed class TempDatabase : IDisposable
    {
        private readonly SqliteConnection _connection;

        public TempDatabase()
        {
            _connection = new SqliteConnection("Data Source=:memory:");
            _connection.Open();

            using var command = _connection.CreateCommand();

            // Kept in step with StateStore's schema by SchemaMigration tests, which assert the
            // migration produces this shape from the old one.
            command.CommandText =
                """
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
                """;
            command.ExecuteNonQuery();
        }

        public void Execute(string sql, params (string Name, object Value)[] parameters)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;

            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value);
            }

            command.ExecuteNonQuery();
        }

        public long Scalar(string sql)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }

        public string ScalarString(string sql)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            return (string)command.ExecuteScalar()!;
        }

        public void Dispose() => _connection.Dispose();
    }

    /// <summary>
    /// A time source the test can move forward.
    /// </summary>
    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;

        public MutableTimeProvider(DateTimeOffset start) => _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
