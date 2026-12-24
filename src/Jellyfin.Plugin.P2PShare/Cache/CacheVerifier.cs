using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Manifest;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Cache;

/// <summary>
/// Verifies a finished download and publishes it under its final name.
/// </summary>
/// <remarks>
/// <para>
/// design-decisions §5.2: <c>&lt;cache&gt;/&lt;sha256&gt;.part</c> → verify the hash → atomic <c>rename()</c>
/// to the final name. Resumability falls out of the same design: the part file's length <em>is</em>
/// the contiguous extent, so an interrupted download resumes instead of restarting.
/// </para>
/// <para>
/// The rename is attempted but never required. A reader can hold the part file open
/// (<see cref="CacheEntryHandle"/> opens it with <c>FileShare.Delete</c>), which is fine on Unix
/// and refused on Windows. In that case the entry is still complete and correct — only its name
/// is provisional — so this class settles for the part path and says so loudly rather than
/// failing a finished download.
/// </para>
/// </remarks>
public sealed class CacheVerifier
{
    private readonly CacheStore _cacheStore;
    private readonly CachePathResolver _pathResolver;
    private readonly Import.ImportPlanner _importPlanner;
    private readonly Manifest.ManifestCache _manifestCache;
    private readonly ILogger<CacheVerifier> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="CacheVerifier"/> class.
    /// </summary>
    /// <param name="cacheStore">Cache store.</param>
    /// <param name="logger">Logger.</param>
    public CacheVerifier(
        CacheStore cacheStore,
        CachePathResolver pathResolver,
        Import.ImportPlanner importPlanner,
        Manifest.ManifestCache manifestCache,
        ILogger<CacheVerifier> logger)
    {
        _cacheStore = cacheStore;
        _pathResolver = pathResolver;
        _importPlanner = importPlanner;
        _manifestCache = manifestCache;
        _logger = logger;
    }

    /// <summary>
    /// Computes the true sha256 of a file's contents.
    /// </summary>
    /// <param name="path">Absolute path to read.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Lowercase hex sha256.</returns>
    /// <remarks>
    /// Delegates to <see cref="ContentIdentity.ComputeSha256Async"/>: design-decisions §7 resolved the
    /// content-hash question as "cheap proxy in the manifest, real sha256 only when bytes are
    /// actually downloaded", and this is that second half.
    /// </remarks>
    public Task<string> VerifyAsync(string path, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        return ContentIdentity.ComputeSha256Async(path, ct);
    }

    /// <summary>
    /// Verifies a fully downloaded entry, promotes it to its final name and marks it complete.
    /// </summary>
    /// <param name="record">The cache row for the entry.</param>
    /// <param name="expectedSha256">
    /// The hash the manifest advertised, when the owner computed one eagerly. Null means "the
    /// manifest has no hash", which is not the same as "any hash will do".
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The record as it now stands on disk and in the database.</returns>
    /// <remarks>
    /// Never throws for the "rename refused" case, and never promotes an entry whose bytes do not
    /// match a hash the peer published — that becomes <see cref="CacheEntryState.Corrupt"/> so the
    /// next play re-downloads it instead of serving corrupt media forever.
    /// </remarks>
    public async Task<CacheEntryRecord> FinalizeAsync(
        CacheEntryRecord record,
        string? expectedSha256,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);

        // design-decisions §5.2: completion and eviction are mutually exclusive. Hold the key's gate from
        // before the file is measured until after the row has been rewritten, so a concurrent
        // eviction pass cannot delete the file this method is about to rename and bless.
        using (await _cacheStore.AcquireKeyGateAsync(record.CacheKey).ConfigureAwait(false))
        {
            var partPath = ResolvePartPath(record);
            if (!File.Exists(partPath))
            {
                _logger.LogWarning(
                    "Cannot finalize {Key}: no file at {Path}",
                    record.CacheKey,
                    partPath);
                record.State = CacheEntryState.Absent;
                return record;
            }

            // Re-read the length rather than trusting the row: the entry may have finished after
            // the caller fetched it, and the file length is the authoritative contiguous extent
            // (design-decisions §5.2).
            var fileBytes = new FileInfo(partPath).Length;
            if (record.TotalBytes <= 0 || fileBytes < record.TotalBytes)
            {
                _logger.LogDebug(
                    "Cache entry {Key} is not complete yet: {Present} of {Total} bytes",
                    record.CacheKey,
                    fileBytes,
                    record.TotalBytes);
                return record;
            }

            var actualSha256 = await VerifyAsync(partPath, ct).ConfigureAwait(false);

            // SECURITY NOTE, deliberately recorded rather than silently assumed.
            //
            // `expectedSha256` comes from the SAME peer that supplied the bytes, so a match proves
            // only that the transfer was not corrupted in flight — it is a transport-integrity
            // check, NOT an authenticity control. A malicious peer can always publish a manifest
            // whose hash matches the content it serves. There is no trust anchor available here
            // without an out-of-band exchange between operators, so this code deliberately does
            // not pretend to offer one. What it does guarantee is that a TRUNCATED or corrupted
            // download is never promoted, which is the failure mode that actually occurs.
            //
            // The hash is frequently absent, too: `ShareConfig.ComputeHashEagerly` defaults to
            // false, so peers usually advertise no hash at all and this whole comparison is
            // skipped. Verification is therefore "best effort, when the peer chose to publish".
            if (!string.IsNullOrEmpty(expectedSha256)
                && !string.Equals(expectedSha256, actualSha256, StringComparison.OrdinalIgnoreCase))
            {
                // A known hash that does not match is corruption, not a naming problem: never
                // promote, and record the mismatch so the entry is not mistaken for cacheable.
                _logger.LogError(
                    "Cache entry {Key} failed verification: expected {Expected}, computed {Actual}",
                    record.CacheKey,
                    expectedSha256,
                    actualSha256);

                _cacheStore.UpdateCompletion(
                    record.CacheKey,
                    CacheEntryState.Corrupt,
                    fileBytes,
                    record.TotalBytes,
                    partPath,
                    null);

                record.State = CacheEntryState.Corrupt;
                record.BytesPresent = fileBytes;
                record.FinalPath = partPath;
                record.Sha256 = null;
                return record;
            }

            var finalPath = partPath;

            // Promote STRAIGHT INTO THE LIBRARY when an import path is configured.
            //
            // This is the single location design: the downloaded bytes are renamed once, to the
            // name and folder the library will scan, and playback then reads them from there. No
            // hardlink and no second copy exist anywhere, so the film occupies exactly one place
            // on disk.
            //
            // The previous design promoted inside the cache directory and then HARDLINKED into the
            // library. That was an optimisation to avoid a second copy, but it made the import
            // target's filesystem layout load-bearing: a hardlink cannot cross a Docker mount
            // root, and it failed with EXDEV even between two mounts backing the identical host
            // directory. The plugin degraded that to a full copy, so the "optimisation" silently
            // doubled storage whenever the layout was not exactly right — and it forced the cache
            // and the library to share a mount forever.
            //
            // Moving instead of linking removes the constraint entirely: the library can live on
            // any filesystem, and there is still only ever one copy of the bytes.
            var libraryPath = ResolveLibraryPath(record);
            var wantFinalPath = libraryPath ?? ResolveFinalPath(record, partPath);

            try
            {
                if (libraryPath is not null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(libraryPath)!);
                }

                // design-decisions §5.2: atomic publish. Overwrite is safe because a previous promotion of
                // the same content-hash key produced byte-identical content.
                File.Move(partPath, wantFinalPath, overwrite: true);
                finalPath = wantFinalPath;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Expected on Windows while a reader still holds the part file open, which is
                // normal for a transcoding session. The entry is complete and hash-correct under
                // its part name, so record the part path as the final path and carry on.
                _logger.LogWarning(
                    ex,
                    "Could not rename cache entry {Key} to {Final}; leaving it at {Part}. "
                    + "The entry is complete and verified, but keeps its .part name until the next attempt.",
                    record.CacheKey,
                    wantFinalPath,
                    partPath);
            }

            // Record a final path only when the file is genuinely there. Persisting a path that
            // does not exist poisons every later attempt, because FinalPath takes priority when
            // choosing where to promote to.
            var recordedFinalPath = File.Exists(finalPath) ? finalPath : null;

            // Tell the live handle where the bytes went. The handle is cached for the process
            // lifetime and is what every reader opens, so leaving it pointing at the now-vanished
            // .part name made playback of a fully downloaded, verified film fail with
            // FileNotFoundException on the very next read.
            if (recordedFinalPath is not null)
            {
                _cacheStore.GetLiveHandle(record.CacheKey)?.SetCurrentPath(recordedFinalPath);
            }

            _cacheStore.UpdateCompletion(
                record.CacheKey,
                CacheEntryState.Complete,
                fileBytes,
                record.TotalBytes,
                recordedFinalPath,
                actualSha256);

            record.State = CacheEntryState.Complete;
            record.BytesPresent = fileBytes;
            record.FinalPath = finalPath;
            record.Sha256 = actualSha256;
            record.VerifiedAt = DateTime.UtcNow;

            _logger.LogInformation(
                "Cache entry {Key} verified ({Bytes} bytes, sha256 {Sha})",
                record.CacheKey,
                fileBytes,
                actualSha256);

            return record;
        }
    }

    /// <summary>
    /// Gets how many contiguous bytes of a download are already on disk, so it can resume.
    /// </summary>
    /// <param name="record">The cache row for the entry.</param>
    /// <returns>The resume offset in bytes, or 0 when nothing usable is present.</returns>
    /// <remarks>
    /// design-decisions §5.2: the part file's length <em>is</em> the contiguous extent, because writes are
    /// strictly append-at-high-water-mark (<see cref="CacheEntryHandle"/>). That makes resuming a
    /// single <c>length</c> call with no index and no persisted offset to drift out of sync.
    /// A file longer than the advertised total is a torn or mismatched download, so it reports 0
    /// to force a clean restart rather than appending to bytes of unknown provenance.
    /// </remarks>
    /// <remarks>
    /// Retained as a tested helper even though the live resume path is
    /// <see cref="CacheEntryHandle"/>'s constructor: that constructor seeds its extent from the
    /// file length, and it applies the same oversized-file rejection below via
    /// <see cref="CacheEntryHandle.SetTotalBytes"/> so a torn download cannot be appended to.
    /// </remarks>
    internal long GetResumableOffset(CacheEntryRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        var partPath = ResolvePartPath(record);

        long length;
        try
        {
            var info = new FileInfo(partPath);
            if (!info.Exists)
            {
                return 0;
            }

            length = info.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not size the part file for {Key}; resuming from zero", record.CacheKey);
            return 0;
        }

        if (length <= 0)
        {
            return 0;
        }

        if (record.TotalBytes > 0 && length > record.TotalBytes)
        {
            _logger.LogWarning(
                "Cache entry {Key} holds {Present} bytes but the peer advertised {Total}; restarting the download",
                record.CacheKey,
                length,
                record.TotalBytes);
            return 0;
        }

        return length;
    }

    /// <summary>
    /// Computes where a completed entry should be published inside the media library.
    /// </summary>
    /// <param name="record">The cache row being completed.</param>
    /// <returns>The library path, or null when no import path is configured.</returns>
    /// <remarks>
    /// <para>
    /// Returns null unless an import path is configured, is present on disk, and the item can be
    /// resolved in the catalogue. Any of those missing means "leave the bytes in the cache",
    /// which is always safe: playback works from there and the nightly sweep can import later.
    /// </para>
    /// <para>
    /// Deliberately does NOT consult the auto-import toggle or the size cap. Those control
    /// whether a film is <em>adopted into the library</em>, which is a policy decision the sweep
    /// already owns. This method answers only "where would it go", and refusing to publish here
    /// would leave a complete, verified file stranded in a cache that the evictor will not
    /// reclaim — the worst of both outcomes.
    /// </para>
    /// </remarks>
    private string? ResolveLibraryPath(CacheEntryRecord record)
    {
        var configuration = Plugin.Instance?.Configuration;
        if (configuration is null || !configuration.HasAnyImportPath)
        {
            return null;
        }

        // A row that already names a library path is done; do not compute it twice.
        if (record.FinalPath is { Length: > 0 } existing
            && !existing.EndsWith(".part", StringComparison.Ordinal)
            && File.Exists(existing))
        {
            return existing;
        }

        var stored = _manifestCache.GetItem(record.CacheKey);
        if (stored is null)
        {
            // No catalogue entry: the peer's listing is gone, so we cannot name the file. Leaving
            // it in the cache is correct; the name is unrecoverable anyway.
            return null;
        }

        try
        {
            var plan = _importPlanner.Plan(
                stored.Item,
                record.CacheKey,
                record.PartPath,
                configuration);

            return plan.IsActionable && plan.DestinationPath.Length > 0
                ? plan.DestinationPath
                : null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            _logger.LogWarning(ex, "Could not compute a library path for {Key}", record.CacheKey);
            return null;
        }
    }

    /// <summary>
    /// Resolves the <c>.part</c> path for an entry, deriving it when the row has none.
    /// </summary>
    /// <param name="record">The cache row.</param>
    /// <returns>An absolute path.</returns>
    /// <remarks>
    /// Every row written by <see cref="CacheStore"/> carries a part path, so this is a fallback for
    /// hand-inserted or migrated rows only.
    /// </remarks>
    private string ResolvePartPath(CacheEntryRecord record)
    {
        // Resolved LIVE, never from record.PartPath.
        //
        // PartPath is written into the database when a download starts, so it is a snapshot of a
        // path the operator can change at any time. Trusting it first meant that moving the cache
        // directory left every existing row pointing at the old root, and finalize reported
        // "no file at <old path>" while the bytes sat under the new one. The file stayed .part
        // forever and was never imported. A derived path does not belong in persistent state.
        var configuration = Plugin.Instance?.Configuration;
        if (configuration is not null)
        {
            var live = _pathResolver.GetPartPath(configuration, record.CacheKey);
            if (File.Exists(live))
            {
                return live;
            }

            if (!string.IsNullOrEmpty(record.PartPath) && File.Exists(record.PartPath))
            {
                return record.PartPath;
            }

            // Name the live location in the error, which is where we actually expect it.
            return live;
        }

        return !string.IsNullOrEmpty(record.PartPath)
            ? record.PartPath
            : Path.Combine(AppContext.BaseDirectory, record.CacheKey + ".part");
    }

    /// <summary>
    /// Chooses the name a completed entry should carry.
    /// </summary>
    /// <param name="record">The cache row.</param>
    /// <param name="partPath">The current part path.</param>
    /// <returns>The final path to rename to.</returns>
    private static string ResolveFinalPath(CacheEntryRecord record, string partPath)
    {
        // A previously chosen final path is reused only when it sits in the SAME directory as the
        // file being promoted.
        //
        // It is otherwise a stale snapshot: the cache root can be reconfigured, and an earlier
        // attempt at the old location leaves a FinalPath pointing at a directory that may no
        // longer exist. Honouring that produced
        //   DirectoryNotFoundException: Could not find a part of the path '/cache/p2pshare/...'
        // and the entry kept its .part name forever. Deriving the name from the part path is
        // always correct, because the part path is resolved live.
        if (record.FinalPath is { Length: > 0 } final
            && !string.Equals(final, partPath, StringComparison.Ordinal)
            && string.Equals(
                Path.GetDirectoryName(final),
                Path.GetDirectoryName(partPath),
                StringComparison.Ordinal))
        {
            return final;
        }

        // design-decisions §5.2: the final name is simply the part name without the suffix.
        const string suffix = ".part";
        if (partPath.EndsWith(suffix, StringComparison.Ordinal))
        {
            return partPath[..^suffix.Length];
        }

        return string.Create(CultureInfo.InvariantCulture, $"{partPath}.complete");
    }
}
