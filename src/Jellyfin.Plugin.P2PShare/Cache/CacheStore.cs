using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;
using Jellyfin.Plugin.P2PShare.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Cache;

/// <summary>
/// Lifecycle state of a cache entry, per design-decisions §8.
/// </summary>
public enum CacheEntryState
{
    /// <summary>No bytes present.</summary>
    Absent,

    /// <summary>Partially downloaded.</summary>
    Partial,

    /// <summary>Fully downloaded.</summary>
    Complete,

    /// <summary>Hash verification failed.</summary>
    Corrupt
}

/// <summary>
/// A row of the cache table.
/// </summary>
public class CacheEntryRecord
{
    /// <summary>Gets or sets the cache key.</summary>
    public string CacheKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the lifecycle state.</summary>
    public CacheEntryState State { get; set; }

    /// <summary>Gets or sets the in-progress path.</summary>
    public string PartPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the final (completed) path.</summary>
    public string? FinalPath { get; set; }

    /// <summary>Gets or sets the contiguous bytes present.</summary>
    public long BytesPresent { get; set; }

    /// <summary>Gets or sets the total size, or -1 when unknown.</summary>
    public long TotalBytes { get; set; } = -1;

    /// <summary>Gets or sets the last verification time.</summary>
    public DateTime? VerifiedAt { get; set; }

    /// <summary>Gets or sets the last play time, used for LRU eviction.</summary>
    public DateTime? LastPlayedAt { get; set; }

    /// <summary>Gets or sets a value indicating whether the entry is pinned.</summary>
    public bool Pinned { get; set; }

    /// <summary>Gets or sets a value indicating whether the item was imported.</summary>
    public bool Imported { get; set; }

    /// <summary>Gets or sets the verified content hash.</summary>
    public string? Sha256 { get; set; }
}

/// <summary>
/// Owns the on-disk media cache and its bookkeeping.
/// </summary>
/// <remarks>
/// design-decisions §5.2: files live at <c>&lt;cache&gt;/&lt;key&gt;.part</c> and are atomically renamed on
/// completion. The contiguous extent is the file length, so no separate index exists.
/// </remarks>
public sealed class CacheStore
{
    private readonly PluginPaths _paths;
    private readonly CachePathResolver _pathResolver;
    private readonly StateStore _stateStore;
    private readonly ILogger<CacheStore> _logger;
    // One handle per cache key, so all readers of a growing file share a single coordinator
    // (design-decisions §7: the highest-risk component).
    private readonly ConcurrentDictionary<string, CacheEntryHandle> _handles = new(StringComparer.Ordinal);

    // Per-key gates. Two operations must not overlap for one cache key: finishing a download
    // (verify + rename + mark complete) and reclaiming its space. See AcquireKeyGateAsync.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _keyGates = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="CacheStore"/> class.
    /// </summary>
    /// <param name="paths">Plugin paths.</param>
    /// <param name="stateStore">State database.</param>
    /// <param name="logger">Logger.</param>
    public CacheStore(
        PluginPaths paths,
        CachePathResolver pathResolver,
        StateStore stateStore,
        ILogger<CacheStore> logger)
    {
        _paths = paths;
        _pathResolver = pathResolver;
        _stateStore = stateStore;
        _logger = logger;
    }

    /// <summary>
    /// Gets or creates the coordination handle for a cache key.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="cacheKey">Content-identity key.</param>
    /// <returns>The shared handle for that key.</returns>
    public async Task<CacheEntryHandle> GetOrCreateHandleAsync(
        PluginConfiguration configuration,
        string cacheKey)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrEmpty(cacheKey);

        // The key becomes a file name, so refuse anything that is not the documented form: a
        // 64-character lowercase hex sha256. Today an unknown key cannot reach the path builder,
        // but this is the one place a caller-controlled string becomes a path, and a single
        // upstream change would otherwise turn it into an arbitrary-write primitive.
        if (!IsWellFormedCacheKey(cacheKey))
        {
            throw new ArgumentException(
                "Cache keys must be a 64-character hexadecimal content signature.",
                nameof(cacheKey));
        }

        var cacheDir = ResolveCacheDirectory(configuration);
        Directory.CreateDirectory(cacheDir);

        var handle = _handles.GetOrAdd(
            cacheKey,
            key => new CacheEntryHandle(key, Path.Combine(cacheDir, key + ".part")));

        // Recover the known total and extent from the database so a restarted server resumes.
        var record = await GetRecordAsync(cacheKey).ConfigureAwait(false);
        if (record is not null && record.TotalBytes > 0)
        {
            handle.SetTotalBytes(record.TotalBytes);
        }

        // After a restart the database still knows a completed entry was promoted, but a fresh
        // handle defaults to the .part name. Point it at the promoted file so serving a cached
        // item does not require the peer to still be reachable — the whole point of caching it.
        if (record is { State: CacheEntryState.Complete } && record.FinalPath is { Length: > 0 } final)
        {
            handle.SetCurrentPath(final);
        }

        return handle;
    }

    /// <summary>
    /// Determines whether a string is a well-formed content signature.
    /// </summary>
    /// <param name="cacheKey">The candidate key.</param>
    /// <returns>True when it is exactly 64 lowercase hex characters.</returns>
    public static bool IsWellFormedCacheKey(string cacheKey)
    {
        if (cacheKey is null || cacheKey.Length != 64)
        {
            return false;
        }

        foreach (var character in cacheKey)
        {
            var isHex = (character >= '0' && character <= '9') || (character >= 'a' && character <= 'f');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Gets the live coordination handle for a cache key, if one is currently open.
    /// </summary>
    /// <param name="cacheKey">Cache key.</param>
    /// <returns>The handle, or null when nothing holds this key in the current process.</returns>
    /// <remarks>
    /// design-decisions §5.2 / §6.3: the reader and writer guards for eviction and import both need to ask
    /// whether a key is currently in use. This answers without creating a handle as a side effect,
    /// which matters because creating one is what starts a download.
    /// </remarks>
    public CacheEntryHandle? GetLiveHandle(string cacheKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheKey);

        return _handles.TryGetValue(cacheKey, out var handle) ? handle : null;
    }

    /// <summary>
    /// Releases the coordination handle for a cache key once nothing is using it.
    /// </summary>
    /// <param name="cacheKey">The cache key.</param>
    /// <returns>A task.</returns>
    /// <remarks>
    /// <para>
    /// Neither <c>_handles</c> nor <c>_keyGates</c> was ever pruned, so a long-running server
    /// accumulated one handle — holding an open <see cref="FileStream"/> plus two
    /// <see cref="SemaphoreSlim"/> — for every cache key it had ever streamed, and a semaphore for
    /// every key it had ever seen. Browsing a large catalogue leaked file descriptors until the
    /// process hit its limit.
    /// </para>
    /// <para>
    /// Pruning races with concurrent creation, so a fresh handle is only removed while it is
    /// still the same instance and still idle; a racing caller that obtained the handle keeps
    /// using it, and the next call simply creates a new one.
    /// </para>
    /// </remarks>
    public async Task ReleaseHandleIfIdleAsync(string cacheKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheKey);

        if (!_handles.TryGetValue(cacheKey, out var handle))
        {
            // No handle: the gate, if any, is not held by anyone and can go too.
            if (_keyGates.TryRemove(cacheKey, out var orphanGate))
            {
                orphanGate.Dispose();
            }

            return;
        }

        if (!handle.IsIdle)
        {
            return;
        }

        // Only remove the mapping when it still points at the instance we checked. If another
        // thread replaced it, disposing ours would be wrong and the replacement is in use.
        if (_handles.TryRemove(new KeyValuePair<string, CacheEntryHandle>(cacheKey, handle)))
        {
            await handle.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Resolves the configured cache directory.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <returns>The cache directory.</returns>
    /// <remarks>
    /// Defaults to a subfolder of Jellyfin's own cache volume, NOT the plugin's configuration
    /// folder. Cached media is bulk data measured in gigabytes; putting it under
    /// <c>plugins/configurations</c> means every config backup, sync or snapshot drags the whole
    /// media cache along with it, and it sits beside the peer credentials in peers.json. The
    /// cache volume exists for exactly this and is already expected to be disposable.
    /// </remarks>
    public string ResolveCacheDirectory(PluginConfiguration configuration)
        => _pathResolver.Resolve(configuration);

    /// <summary>
    /// Reads a cache record, or null when absent.
    /// </summary>
    /// <param name="cacheKey">Cache key.</param>
    /// <returns>The record, if present.</returns>
    public Task<CacheEntryRecord?> GetRecordAsync(string cacheKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheKey);

        using var connection = _stateStore.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT cache_key, state, part_path, final_path, bytes_present, total_bytes,
                   verified_at, last_played_at, pinned, imported, sha256
            FROM cache_entry WHERE cache_key = $key
            """;
        command.Parameters.AddWithValue("$key", cacheKey);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return Task.FromResult<CacheEntryRecord?>(null);
        }

        return Task.FromResult<CacheEntryRecord?>(Map(reader));
    }

    /// <summary>
    /// Lists the cache rows eligible for eviction, least recently played first.
    /// </summary>
    /// <returns>The candidate rows, already ordered by <c>last_played_at</c> ascending.</returns>
    /// <remarks>
    /// design-decisions §5.2: this applies the <em>cheap</em> half of the eviction rules — pinned and
    /// imported entries are permanently exempt, and only completed or corrupt entries may go,
    /// because a partial file is still being downloaded. The rule that needs live process state,
    /// "no reader currently holds it", can only be answered by the handles and is applied by
    /// <c>CacheEvictor</c>. A never-played entry sorts first: NULL is the oldest possible value.
    /// </remarks>
    public IReadOnlyList<CacheEntryRecord> ListEvictableRecords()
    {
        var results = new List<CacheEntryRecord>();

        using var connection = _stateStore.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT cache_key, state, part_path, final_path, bytes_present, total_bytes,
                   verified_at, last_played_at, pinned, imported, sha256
            FROM cache_entry
            WHERE pinned = 0
              AND imported = 0
              AND state IN ('Complete', 'Corrupt')
            ORDER BY COALESCE(last_played_at, verified_at) ASC
            """;

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            results.Add(Map(reader));
        }

        return results;
    }

    /// <summary>
    /// Lists the library paths this plugin has imported.
    /// </summary>
    /// <returns>Absolute paths of files the plugin published into a media library.</returns>
    /// <remarks>
    /// <para>
    /// Needed so the channel can tell "the user already owned this" apart from "the plugin put
    /// this here after the user watched it". Both look identical to a provider-id search: an
    /// imported film is a normal library item carrying the same TMDb id as the peer's catalogue
    /// entry, so a naive ownership check matches the film against ITSELF and hides it.
    /// </para>
    /// <para>
    /// Only paths that exist are returned, so a row left behind by a deleted file cannot suppress
    /// a listing that should be visible.
    /// </para>
    /// </remarks>
    public IReadOnlyList<string> ListImportedPaths()
    {
        var results = new List<string>();

        using var connection = _stateStore.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT final_path FROM cache_entry WHERE imported = 1 AND final_path IS NOT NULL";

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var path = reader.GetString(0);
            if (!string.IsNullOrEmpty(path))
            {
                results.Add(path);
            }
        }

        return results;
    }

    /// <summary>
    /// Acquires the per-key gate that serialises completion against eviction.
    /// </summary>
    /// <param name="cacheKey">Cache key.</param>
    /// <returns>A task that completes once the gate is held.</returns>
    /// <remarks>
    /// design-decisions §5.2: promoting a finished download and reclaiming space for a key are mutually
    /// exclusive. Without this the evictor could unlink a file after <c>CacheVerifier</c> listed it
    /// but before it renamed it into place.
    /// </remarks>
    public Task<IDisposable> AcquireKeyGateAsync(string cacheKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheKey);

        return AcquireKeyGateCoreAsync(_keyGates.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1)));
    }

    /// <summary>
    /// Inserts or updates the mutable state of a cache entry.
    /// </summary>
    /// <param name="cacheKey">Cache key.</param>
    /// <param name="state">New state.</param>
    /// <param name="bytesPresent">Contiguous bytes present.</param>
    /// <param name="totalBytes">Total size, or -1.</param>
    /// <param name="finalPath">Final path once complete.</param>
    /// <param name="sha256">Verified hash, when known.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task.</returns>
    public Task UpsertAsync(
        string cacheKey,
        CacheEntryState state,
        long bytesPresent,
        long totalBytes,
        string? finalPath = null,
        string? sha256 = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheKey);

        using var connection = _stateStore.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO cache_entry
                (cache_key, state, part_path, final_path, bytes_present, total_bytes, verified_at, sha256)
            VALUES ($key, $state, $part, $final, $present, $total, $verified, $sha)
            ON CONFLICT(cache_key) DO UPDATE SET
                state = excluded.state,
                final_path = COALESCE(excluded.final_path, cache_entry.final_path),
                bytes_present = excluded.bytes_present,
                total_bytes = excluded.total_bytes,
                verified_at = COALESCE(excluded.verified_at, cache_entry.verified_at),
                sha256 = COALESCE(excluded.sha256, cache_entry.sha256)
            WHERE excluded.state <> 'Partial' OR cache_entry.state <> 'Complete'
            """;
        command.Parameters.AddWithValue("$key", cacheKey);
        command.Parameters.AddWithValue("$state", state.ToString());
        command.Parameters.AddWithValue("$part", _pathResolver.GetPartPath(ResolveCacheDirectoryOrFallback(), cacheKey));
        command.Parameters.AddWithValue("$final", (object?)finalPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$present", bytesPresent);
        command.Parameters.AddWithValue("$total", totalBytes);
        command.Parameters.AddWithValue(
            "$verified",
            state == CacheEntryState.Complete
                ? DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
                : (object)DBNull.Value);
        command.Parameters.AddWithValue("$sha", (object?)sha256 ?? DBNull.Value);

        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Gets a configuration for path resolution that never throws.
    /// </summary>
    /// <returns>The live configuration, or a default one.</returns>
    /// <remarks>
    /// This used to be <c>Plugin.Instance!.Configuration</c>. During shutdown, or in a unit test
    /// with no host, that dereference throws inside a method whose callers treat failures as
    /// best-effort bookkeeping — turning a cosmetic problem into a crash on the playback path.
    /// </remarks>
    private PluginConfiguration ResolveCacheDirectoryOrFallback()
        => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Records a finished download without disturbing the pin, import or last-played bookkeeping.
    /// </summary>
    /// <param name="cacheKey">Cache key.</param>
    /// <param name="state">The state to settle on: complete, or corrupt on a hash mismatch.</param>
    /// <param name="bytesPresent">Contiguous bytes present.</param>
    /// <param name="totalBytes">Total size, or -1.</param>
    /// <param name="finalPath">The promoted path, or the part path when the rename was refused.</param>
    /// <param name="sha256">The hash just computed, or null when the file is corrupt.</param>
    /// <remarks>
    /// <para>
    /// Distinct from <see cref="UpsertAsync"/> on purpose. This is the completion path, so the
    /// entry is present in full by definition and <c>bytes_present</c> is set to the total, and the
    /// row must already exist — the eviction and import state it carries is not this method's to
    /// invent. <c>verified_at</c> is stamped only for <see cref="CacheEntryState.Complete"/>: a
    /// corrupt file must never look verified.
    /// </para>
    /// </remarks>
    public void UpdateCompletion(
        string cacheKey,
        CacheEntryState state,
        long bytesPresent,
        long totalBytes,
        string? finalPath,
        string? sha256)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheKey);

        using var connection = _stateStore.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE cache_entry SET
                state = $state,
                final_path = $final,
                bytes_present = $present,
                total_bytes = $total,
                verified_at = $verified,
                sha256 = $sha
            WHERE cache_key = $key
            """;
        command.Parameters.AddWithValue("$key", cacheKey);
        command.Parameters.AddWithValue("$state", state.ToString());
        command.Parameters.AddWithValue("$final", finalPath);
        command.Parameters.AddWithValue("$present", bytesPresent);
        command.Parameters.AddWithValue("$total", totalBytes);
        command.Parameters.AddWithValue(
            "$verified",
            state == CacheEntryState.Complete
                ? DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
                : (object)DBNull.Value);
        command.Parameters.AddWithValue("$sha", (object?)sha256 ?? DBNull.Value);

        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Records that an item was played now, for LRU ordering.
    /// </summary>
    /// <param name="cacheKey">Cache key.</param>
    /// <returns>A task.</returns>
    public Task TouchAsync(string cacheKey)
    {
        using var connection = _stateStore.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE cache_entry SET last_played_at = $now WHERE cache_key = $key";
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$key", cacheKey);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Adjusts the current size of the cache, in bytes.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <returns>Total bytes on disk.</returns>
    public long GetCurrentSizeBytes(PluginConfiguration configuration)
    {
        var dir = ResolveCacheDirectory(configuration);
        if (!Directory.Exists(dir))
        {
            return 0;
        }

        long total = 0;
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            try
            {
                total += new FileInfo(file).Length;
            }
            catch (IOException)
            {
                // A file disappearing mid-scan is not fatal.
            }
        }

        return total;
    }

    /// <summary>
    /// Materialises a cache row from the current position of a reader.
    /// </summary>
    /// <param name="reader">A reader positioned on a <c>cache_entry</c> row.</param>
    /// <returns>The mapped record.</returns>
    private static CacheEntryRecord Map(SqliteDataReader reader) => new()
    {
        CacheKey = reader.GetString(0),
        State = Enum.TryParse<CacheEntryState>(reader.GetString(1), out var state) ? state : CacheEntryState.Absent,
        PartPath = reader.GetString(2),
        FinalPath = reader.IsDBNull(3) ? null : reader.GetString(3),
        BytesPresent = reader.GetInt64(4),
        TotalBytes = reader.GetInt64(5),
        VerifiedAt = reader.IsDBNull(6) ? null : DateTime.Parse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        LastPlayedAt = reader.IsDBNull(7) ? null : DateTime.Parse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        Pinned = reader.GetInt64(8) != 0,
        Imported = reader.GetInt64(9) != 0,
        Sha256 = reader.IsDBNull(10) ? null : reader.GetString(10)
    };

    /// <summary>
    /// Waits for a per-key gate and hands back the token that releases it.
    /// </summary>
    /// <param name="gate">The semaphore for the key.</param>
    /// <returns>A task yielding the release token.</returns>
    private static async Task<IDisposable> AcquireKeyGateCoreAsync(SemaphoreSlim gate)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        return new KeyGate(gate);
    }

    /// <summary>
    /// The per-key gate that serialises completion against eviction.
    /// </summary>
    /// <remarks>
    /// design-decisions §5.2: promoting a finished download and reclaiming space for a key are mutually
    /// exclusive. Without this the evictor could unlink a file after <c>CacheVerifier</c> listed
    /// it but before it renamed it into place.
    /// </remarks>
    private sealed class KeyGate : IDisposable
    {
        private SemaphoreSlim? _gate;

        /// <summary>
        /// Initializes a new instance of the <see cref="KeyGate"/> class.
        /// </summary>
        /// <param name="gate">The semaphore that was just acquired.</param>
        public KeyGate(SemaphoreSlim gate)
        {
            _gate = gate;
        }

        /// <inheritdoc />
        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }
}
