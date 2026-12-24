using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Cache;

/// <summary>
/// What an eviction pass removed, so the caller can log or surface it.
/// </summary>
public sealed class EvictionResult
{
    /// <summary>
    /// Gets the cache keys whose bytes were deleted, in the order they were evicted.
    /// </summary>
    public List<string> EvictedKeys { get; } = new();

    /// <summary>
    /// Gets the number of bytes actually reclaimed from disk.
    /// </summary>
    /// <remarks>
    /// This is the measured size of the files that were deleted, not the size the database
    /// believed they had. An imported entry can be hardlinked, in which case only the last link
    /// frees space (design-decisions §5.3) — the eviction rules forbid that case, but the number here is
    /// still measured rather than assumed.
    /// </remarks>
    public long BytesReclaimed { get; set; }

    /// <summary>
    /// Gets the size of the cache before the pass, in bytes.
    /// </summary>
    public long BytesBefore { get; set; }

    /// <summary>
    /// Gets the size of the cache after the pass, in bytes, or -1 when it was not re-measured.
    /// </summary>
    public long BytesAfter { get; set; } = -1;

    /// <summary>
    /// Gets the cache ceiling this pass was run against, in bytes.
    /// </summary>
    public long LimitBytes { get; set; }

    /// <summary>
    /// Gets the keys that were needed to get under the ceiling but could not be evicted.
    /// </summary>
    /// <remarks>
    /// An empty list alongside a still-oversized cache means every remaining entry is pinned,
    /// imported, or being read right now — the honest answer is that the limit cannot be met
    /// without violating a rule from design-decisions §5.2, so the pass stops and says so.
    /// </remarks>
    public List<string> SkippedKeys { get; } = new();

    /// <summary>
    /// Gets the number of candidate rows the pass considered.
    /// </summary>
    public int CandidatesConsidered { get; set; }

    /// <summary>
    /// Gets a value indicating whether the cache ended the pass under its ceiling.
    /// </summary>
    public bool UnderLimit => LimitBytes <= 0 || BytesAfter < 0 || BytesAfter <= LimitBytes;
}

/// <summary>
/// Keeps the media cache under its configured ceiling by evicting least-recently-played entries.
/// </summary>
/// <remarks>
/// <para>
/// design-decisions §5.2: LRU by last-played, a configurable ceiling, pinning supported, and — the rules
/// that matter more than the ordering — <b>never evict while a stream is open, and never evict an
/// imported item</b>.
/// </para>
/// <para>
/// Ordering comes from <c>cache_entry.last_played_at</c> ascending: the oldest play goes first,
/// and an entry that has never been played sorts oldest of all. Entries are only ever evicted as
/// whole files, never truncated, because the cache is served by byte range (design-decisions §5.1) and a
/// shortened file silently invalidates every offset a reader already holds.
/// </para>
/// </remarks>
public sealed class CacheEvictor
{
    private readonly CacheStore _cacheStore;
    private readonly ILogger<CacheEvictor> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="CacheEvictor"/> class.
    /// </summary>
    /// <param name="cacheStore">Cache store.</param>
    /// <param name="logger">Logger.</param>
    public CacheEvictor(CacheStore cacheStore, ILogger<CacheEvictor> logger)
    {
        _cacheStore = cacheStore;
        _logger = logger;
    }

    /// <summary>
    /// Evicts least-recently-played entries until the cache is at or below its ceiling.
    /// </summary>
    /// <param name="config">Plugin configuration, supplying the cache path and ceiling.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A summary of what was removed and what could not be.</returns>
    /// <remarks>
    /// A ceiling of zero or less disables eviction entirely, matching the intuition that "0 bytes"
    /// is a misconfiguration rather than an instruction to delete the whole cache.
    /// </remarks>
    public async Task<EvictionResult> EvictToLimitAsync(PluginConfiguration config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);

        var result = new EvictionResult { LimitBytes = config.CacheLimitBytes };

        if (config.CacheLimitBytes <= 0)
        {
            _logger.LogDebug("Cache limit is disabled; skipping eviction");
            return result;
        }

        var cacheDirectory = _cacheStore.ResolveCacheDirectory(config);

        // One measurement up front. Deleting a known number of bytes would be cheaper, but the
        // database's idea of a file's size can be stale, and a cache that quietly stays over its
        // ceiling is worse than one extra directory scan on a nightly sweep.
        var currentBytes = _cacheStore.GetCurrentSizeBytes(config);
        result.BytesBefore = currentBytes;

        if (currentBytes <= config.CacheLimitBytes)
        {
            result.BytesAfter = currentBytes;
            return result;
        }

        var candidates = _cacheStore.ListEvictableRecords();
        result.CandidatesConsidered = candidates.Count;

        _logger.LogInformation(
            "Cache holds {Used} bytes against a {Limit}-byte ceiling; {Count} entries are eligible for eviction",
            currentBytes,
            config.CacheLimitBytes,
            candidates.Count);

        foreach (var record in candidates)
        {
            ct.ThrowIfCancellationRequested();

            if (currentBytes <= config.CacheLimitBytes)
            {
                break;
            }

            // design-decisions §5.2: eviction and promotion are mutually exclusive. Holding the key's gate
            // stops CacheVerifier renaming a finished download into place underneath us.
            using (await _cacheStore.AcquireKeyGateAsync(record.CacheKey).ConfigureAwait(false))
            {
                if (!CanEvict(record, out var reason))
                {
                    _logger.LogDebug("Skipping eviction of {Key}: {Reason}", record.CacheKey, reason);
                    result.SkippedKeys.Add(record.CacheKey);
                    continue;
                }

                var reclaimed = DeleteEntry(record, cacheDirectory);
                if (reclaimed < 0)
                {
                    result.SkippedKeys.Add(record.CacheKey);
                    continue;
                }

                // Retire the coordination handle now the bytes are gone. The handle owns an open
                // FileStream and two semaphores, and neither the handle table nor the per-key gate
                // table was ever pruned — so a long-running server leaked one file descriptor per
                // distinct key it had ever streamed until it exhausted the limit.
                await _cacheStore.ReleaseHandleIfIdleAsync(record.CacheKey).ConfigureAwait(false);

                currentBytes -= reclaimed;
                result.BytesReclaimed += reclaimed;
                result.EvictedKeys.Add(record.CacheKey);

                _logger.LogInformation(
                    "Evicted cache entry {Key}, reclaiming {Bytes} bytes (last played {LastPlayed})",
                    record.CacheKey,
                    reclaimed,
                    FormatInstant(record.LastPlayedAt));
            }
        }

        result.BytesAfter = _cacheStore.GetCurrentSizeBytes(config);

        if (result.BytesAfter > config.CacheLimitBytes)
        {
            _logger.LogWarning(
                "Cache is still {Used} bytes against a {Limit}-byte ceiling after eviction; "
                + "{Pinned} entries are pinned, imported or open and cannot be reclaimed. "
                + "Raise the ceiling or unpin items from the cache management page.",
                result.BytesAfter,
                config.CacheLimitBytes,
                result.SkippedKeys.Count);
        }
        else if (result.EvictedKeys.Count > 0)
        {
            _logger.LogInformation(
                "Evicted {Count} cache entries, reclaiming {Bytes} bytes; cache now {Used} of {Limit}",
                result.EvictedKeys.Count,
                result.BytesReclaimed,
                result.BytesAfter,
                config.CacheLimitBytes);
        }

        return result;
    }

    /// <summary>
    /// Applies every permanence and in-use rule before a single byte is deleted.
    /// </summary>
    /// <param name="record">The candidate row.</param>
    /// <param name="reason">The rule that blocked eviction, when the result is false.</param>
    /// <returns>True when the entry may be deleted.</returns>
    private bool CanEvict(CacheEntryRecord record, out string reason)
    {
        // Defence in depth: ListEvictableRecords already filters these, but the rules are
        // load-bearing enough (design-decisions §5.2) to be asserted at the point of deletion too.
        if (record.Pinned)
        {
            reason = "pinned";
            return false;
        }

        if (record.Imported)
        {
            // design-decisions §5.2/§6.3: imported items are permanently exempt.
            //
            // This also protects the library copy. A completed entry is published straight into
            // the library, so its FinalPath is a real library file rather than a name inside the
            // cache directory — and the guard in DeleteEntry refuses any path outside the cache,
            // so eviction could not remove it even if this exemption were lifted.
            reason = "imported";
            return false;
        }

        if (record.State is not (CacheEntryState.Complete or CacheEntryState.Corrupt))
        {
            // design-decisions §5.2: a partial file is still being downloaded. Deleting it under a running
            // stream would truncate a file a reader holds open — the §8 high-risk failure.
            reason = string.Create(
                CultureInfo.InvariantCulture,
                $"state is {record.State}, not complete or corrupt");
            return false;
        }

        // design-decisions §5.2: never evict while a stream is open. A reader registered on the handle, or
        // a shared writer stream held for an in-progress download, both forbid deletion.
        var handle = _cacheStore.GetLiveHandle(record.CacheKey);
        if (handle is not null)
        {
            if (handle.ActiveReaders > 0)
            {
                reason = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{handle.ActiveReaders} active reader(s)");
                return false;
            }

            if (handle.IsFillInProgress)
            {
                reason = "a download fill is still writing this entry";
                return false;
            }
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>
    /// Deletes the files backing one cache entry.
    /// </summary>
    /// <param name="record">The entry to remove.</param>
    /// <param name="cacheDirectory">The resolved cache directory.</param>
    /// <returns>Bytes reclaimed, or -1 when the entry was left in place.</returns>
    /// <remarks>
    /// design-decisions §5.1/§6.2: the cache is served over byte range, so an entry is removed in full or
    /// not at all. Both names a completed entry can carry are unlinked — see
    /// <c>CacheVerifier.PromoteAsync</c>, which may legitimately leave the part name as the final
    /// path when a reader blocks the rename on Windows.
    /// </remarks>
    private long DeleteEntry(CacheEntryRecord record, string cacheDirectory)
    {
        // Never trust a path out of the database with a recursive delete. Anything that resolves
        // outside the cache directory is a corrupted row, not an eviction.
        if (!IsInside(record.PartPath, cacheDirectory)
            || (record.FinalPath is { Length: > 0 } && !IsInside(record.FinalPath, cacheDirectory)))
        {
            _logger.LogWarning(
                "Refusing to evict {Key}: its recorded path lies outside the cache directory",
                record.CacheKey);
            return -1;
        }

        var partPath = string.IsNullOrEmpty(record.PartPath)
            ? Path.Combine(cacheDirectory, record.CacheKey + ".part")
            : record.PartPath;

        long reclaimed = 0;

        // The promoted name first, then the part name: when the rename succeeded only the final
        // path exists, and when it was blocked the two are the same file and the second delete is
        // a no-op.
        if (record.FinalPath is { Length: > 0 } finalPath)
        {
            reclaimed += TryDelete(finalPath, record.CacheKey);
        }

        reclaimed += TryDelete(partPath, record.CacheKey);

        return reclaimed;
    }

    private long TryDelete(string path, string cacheKey)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return 0;
            }

            var length = info.Length;
            info.Delete();
            return length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Windows will refuse this outright while a handle is open, and a reader can always
            // arrive between the check above and this line. Leaving the file is the safe outcome:
            // the next pass retries, and a stale row costs disk, not correctness.
            _logger.LogWarning(
                ex,
                "Could not delete the cache file for {Key}; leaving the entry in place",
                cacheKey);
            return -1;
        }
    }

    private static bool IsInside(string path, string directory)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        try
        {
            var root = Path.GetFullPath(directory);
            var candidate = Path.GetFullPath(path);

            if (string.Equals(root, candidate, StringComparison.Ordinal))
            {
                return false;
            }

            var prefix = root.EndsWith(Path.DirectorySeparatorChar)
                ? root
                : root + Path.DirectorySeparatorChar;

            return candidate.StartsWith(prefix, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
                                    or IOException or UnauthorizedAccessException)
        {
            // IOException/UnauthorizedAccessException are reachable from GetFullPath on some
            // configurations; letting one escape aborted the entire eviction pass rather than
            // skipping the single dubious row.
            return false;
        }
    }

    private static string FormatInstant(DateTime? instant)
        => instant?.ToString("O", CultureInfo.InvariantCulture) ?? "never";
}
