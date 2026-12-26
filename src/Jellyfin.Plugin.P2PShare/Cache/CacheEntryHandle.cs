using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.P2PShare.Cache;

/// <summary>
/// Coordinates concurrent readers of a single cache file while it is still being downloaded.
/// </summary>
/// <remarks>
/// <para>
/// design-decisions §3.3 / §8: two independent consumers hit the stream endpoint for the same cache key —
/// Jellyfin relaying a direct-play request, and ffmpeg fetching the URL itself for a transcode.
/// ffmpeg seeks non-linearly. Both may be active at once. This type is the single point that
/// serialises writes and guarantees a reader never observes a hole.
/// </para>
/// <para>
/// The cache only ever extends a single contiguous high-water mark from zero (design-decisions §5.1):
/// no sparse multi-range bitmap. A read beyond the high-water mark triggers a targeted fetch of
/// the missing interval and blocks that reader until the bytes land.
/// </para>
/// </remarks>
public sealed class CacheEntryHandle : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Serialises appends; see AppendAsync.
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    // A single writer task at a time. Extra requests for the same interval await it rather
    // than issuing duplicate upstream fetches.
    private Task? _inFlightFill;
    private long _inFlightTarget;

    // Signalled after each flushed append so a reader need not wait for the entire fill.
    private readonly object _progressLock = new();
    private TaskCompletionSource<bool> _progress = NewProgressSignal();

    // Readers currently holding the file open. Eviction must not run while this is non-zero.
    private int _activeReaders;

    // Number of bytes appended so far, maintained under _writeGate. Authoritative for the
    // contiguous extent while a process is writing; BytesPresent re-derives it from disk for the
    // cross-restart case.
    private long _extent;

    private FileStream? _file;
    private int _disposed;

    /// <summary>
    /// Path the file currently lives at, which changes when the entry is promoted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Promotion RENAMES <c>&lt;key&gt;.part</c> to <c>&lt;key&gt;</c> once the hash verifies.
    /// The handle outlives that rename — it is cached for the process lifetime — so a handle that
    /// only ever remembered the <c>.part</c> name would try to open a file that no longer exists.
    /// </para>
    /// <para>
    /// Observed exactly that: playback of a fully downloaded, verified, imported film failed with
    /// <c>FileNotFoundException ... .part</c> inside <see cref="OpenReadAsync"/>, because the
    /// promotion had renamed the file moments earlier on the same request. The bytes were present
    /// and correct; only the name the reader used was stale.
    /// </para>
    /// </remarks>
    private string _currentPath;

    /// <summary>
    /// Initializes a new instance of the <see cref="CacheEntryHandle"/> class.
    /// </summary>
    /// <param name="cacheKey">The content-identity key for this entry.</param>
    /// <param name="partPath">Absolute path of the <c>.part</c> file.</param>
    public CacheEntryHandle(string cacheKey, string partPath)
    {
        CacheKey = cacheKey;
        PartPath = partPath;
        _currentPath = partPath;

        // Resume: if a .part file is already present, its length IS the contiguous extent
        // (design-decisions §5.2), so seed the tracked extent from it rather than assuming zero.
        try
        {
            var info = new FileInfo(partPath);
            if (info.Exists)
            {
                _extent = info.Length;
            }
        }
        catch (IOException)
        {
            // Leave the extent at zero; the file will be re-fetched from the start.
        }
    }

    /// <summary>
    /// Gets the cache key.
    /// </summary>
    public string CacheKey { get; }

    /// <summary>
    /// Gets the path of the in-progress file.
    /// </summary>
    public string PartPath { get; }

    /// <summary>
    /// Gets the path the file currently occupies, following promotion.
    /// </summary>
    /// <remarks>
    /// This is what readers must open. It equals <see cref="PartPath"/> until the entry is
    /// promoted, then becomes the final name.
    /// </remarks>
    public string CurrentPath => Volatile.Read(ref _currentPath);

    /// <summary>
    /// Records that the file was renamed on completion.
    /// </summary>
    /// <param name="finalPath">The promoted path.</param>
    /// <remarks>
    /// Called by the verifier as part of promotion. Without it the handle keeps pointing at the
    /// vanished <c>.part</c> name and every subsequent read of a completed entry throws.
    /// </remarks>
    public void SetCurrentPath(string finalPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(finalPath);

        _gate.Wait();
        try
        {
            if (string.Equals(CurrentPath, finalPath, StringComparison.Ordinal))
            {
                return;
            }

            Volatile.Write(ref _currentPath, finalPath);

            // The writer still refers to the old name. Reopen it at the promoted path if
            // it is ever needed again. The gate also protects readers opening a path.
            _file?.Dispose();
            _file = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Gets the number of bytes known to be present and contiguous from offset zero.
    /// </summary>
    /// <remarks>
    /// design-decisions §5.2: the contiguous extent is recoverable from the <c>.part</c> file's length,
    /// so no separate index is needed. This is only sound because writes are strictly
    /// append-at-high-water-mark; see <see cref="AppendAsync"/>.
    /// </remarks>
    public long BytesPresent
    {
        get
        {
            try
            {
                var info = new FileInfo(CurrentPath);
                return info.Exists ? info.Length : 0;
            }
            catch (IOException)
            {
                return 0;
            }
        }
    }

    /// <summary>
    /// Gets the total size in bytes, once known from the peer's response.
    /// </summary>
    public long TotalBytes { get; private set; } = -1;

    /// <summary>
    /// Gets a value indicating whether the whole file is present locally.
    /// </summary>
    public bool IsComplete => TotalBytes >= 0 && TrackedExtent >= TotalBytes;

    /// <summary>
    /// Gets the number of bytes this process has confirmed present and contiguous from zero.
    /// </summary>
    /// <remarks>
    /// Prefers the tracked extent, falling back to the file length when this handle has not
    /// written anything yet (a resumed download, or a file completed by a previous run).
    /// </remarks>
    public long TrackedExtent
    {
        get
        {
            var tracked = Volatile.Read(ref _extent);
            return tracked > 0 ? tracked : BytesPresent;
        }
    }

    /// <summary>
    /// Gets the number of readers currently streaming from this entry.
    /// </summary>
    public int ActiveReaders => Volatile.Read(ref _activeReaders);

    /// <summary>
    /// Gets a value indicating whether a download fill is currently in flight for this entry.
    /// </summary>
    /// <remarks>
    /// This is the signal eviction needs: a file may legitimately be deleted once no fill is
    /// running and no reader is attached.
    /// <para>
    /// It deliberately does <b>not</b> report whether the internal writer stream has ever been
    /// opened. That stream is created on first write and only closed on dispose, which never
    /// happens during normal operation (the cache store keeps handles for the process lifetime),
    /// so using it as the guard would make every key that was ever written permanently
    /// un-evictable and the cache would grow without bound — silently defeating the size ceiling
    /// required by design-decisions §5.2 and the definition of done.
    /// </para>
    /// </remarks>
    public bool IsFillInProgress => _inFlightFill is { IsCompleted: false };

    /// <summary>
    /// Gets a value indicating whether this handle can be retired.
    /// </summary>
    /// <remarks>
    /// The store uses this to prune its per-key dictionaries. A handle is only safe to dispose
    /// once nothing is reading it and no fill is writing it, and its writer stream must be closed
    /// or a long-lived server leaks one file descriptor per distinct cache key it has ever served.
    /// </remarks>
    public bool IsIdle => ActiveReaders <= 0 && !IsFillInProgress && Volatile.Read(ref _disposed) == 0;

    /// <summary>
    /// Records the total size advertised by the peer.
    /// </summary>
    /// <param name="totalBytes">Total length, or -1 when unknown.</param>
    /// <remarks>
    /// Also rejects a part file that is longer than the advertised total. That means a torn or
    /// mismatched download — resuming would append new bytes onto the end of bytes of unknown
    /// provenance and produce a corrupt file that still plays for a while, so the extent is reset
    /// to force a clean re-download from zero.
    /// </remarks>
    public void SetTotalBytes(long totalBytes)
    {
        TotalBytes = totalBytes;

        if (totalBytes <= 0)
        {
            return;
        }

        var onDisk = BytesPresent;
        if (onDisk > totalBytes && Volatile.Read(ref _extent) > 0)
        {
            // Reset the tracked extent; the stale bytes are truncated on the next append, which
            // starts again at offset zero.
            Volatile.Write(ref _extent, 0);
            TruncateToZero();
        }
    }

    /// <summary>
    /// Empties the part file, discarding a mismatched download.
    /// </summary>
    private void TruncateToZero()
    {
        try
        {
            var file = GetOrCreateWriter();
            file.SetLength(0);
            file.Flush();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // If the truncate fails the extent stays at zero and the next append overwrites from
            // the start, which is still correct for the contiguous-extent invariant.
        }
    }

    /// <summary>
    /// Gets the writer stream, creating it on first use.
    /// </summary>
    /// <remarks>
    /// The writer stream is created lazily by whichever path needs it first. Downloading
    /// normally begins before the first read (the proxy fills the extent, then hands out a
    /// stream), so the writer must not depend on a read having happened.
    /// </remarks>
    private FileStream GetOrCreateWriter()
    {
        if (_file is not null)
        {
            return _file;
        }

        // Create the containing directory here, not only in the cache store.
        //
        // The store creates it when a handle is first built, but the directory can disappear
        // afterwards — an operator clearing the cache volume, a container restart with a fresh
        // bind mount, a resume against a stale database row. Opening then fails with
        // FileNotFoundException from deep inside the download path, which surfaces to the user as
        // "the peer could not supply this item" and looks like a peer fault. Creating it at the
        // point of use makes the writer self-sufficient.
        var directory = Path.GetDirectoryName(CurrentPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _file = new FileStream(
            CurrentPath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 64 * 1024,
            FileOptions.Asynchronous);

        return _file;
    }

    /// <summary>
    /// Registers a reader and opens the underlying file, creating it if necessary.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An open read stream positioned at zero.</returns>
    public async Task<FileStream> OpenReadAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            GetOrCreateWriter();

            // Open while holding the same gate used by path updates. Register only after the
            // constructor succeeds, so a failed open cannot pin this entry against eviction.
            var stream = new FileStream(
                CurrentPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 64 * 1024,
                FileOptions.Asynchronous);
            Interlocked.Increment(ref _activeReaders);
            return stream;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Releases a reader registration.
    /// </summary>
    public void ReleaseReader() => Interlocked.Decrement(ref _activeReaders);

    /// <summary>
    /// Ensures the contiguous extent reaches <paramref name="requiredEnd"/> (exclusive),
    /// fetching from the peer if necessary.
    /// </summary>
    /// <param name="requiredEnd">Exclusive end offset the caller needs.</param>
    /// <param name="fetch">
    /// Fetch callback: given (offset, length), writes bytes into the part file starting at
    /// <paramref name="requiredEnd"/>'s predecessor high-water mark. It must append
    /// contiguously and return the number of bytes written, or 0 at end of stream.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes once the extent covers the request, or the peer ended.</returns>
    public async Task EnsureExtentAsync(
        long requiredEnd,
        Func<long, long, CancellationToken, Task<long>> fetch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fetch);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TrackedExtent >= requiredEnd)
            {
                return;
            }

            Task fill;
            long fillTarget;
            bool ownsFill;
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (TrackedExtent >= requiredEnd)
                {
                    return;
                }

                // A fill belongs to its initiating request. Other readers can stop waiting
                // independently, but must never start another writer until it actually ends.
                ownsFill = _inFlightFill is not { IsCompleted: false };
                if (ownsFill)
                {
                    _inFlightTarget = requiredEnd;
                    _inFlightFill = FillAsync(TrackedExtent, requiredEnd, fetch, cancellationToken);
                }

                fill = _inFlightFill!;
                fillTarget = _inFlightTarget;
            }
            finally
            {
                _gate.Release();
            }

            // A writer must finish its fetch (and observe failures) before handing off to
            // read-ahead. Only readers of a shorter interval should race the append signal.
            if (ownsFill)
            {
                await fill.ConfigureAwait(false);
                if (TrackedExtent < requiredEnd)
                {
                    throw new IOException($"Peer stopped at offset {TrackedExtent} before {requiredEnd}.");
                }

                return;
            }

            while (true)
            {
                Task progress;
                lock (_progressLock)
                {
                    // Read the extent and capture the signal together: an append between these
                    // operations would otherwise leave this waiter asleep until another append.
                    if (TrackedExtent >= requiredEnd)
                    {
                        return;
                    }

                    progress = _progress.Task;
                }

                await Task.WhenAny(fill, progress).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!fill.IsCompleted)
                {
                    continue;
                }

                try
                {
                    await fill.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Its owner left. The writer has stopped, so this reader can resume the
                    // contiguous fill from the flushed extent with its own cancellation token.
                    break;
                }

                if (TrackedExtent >= requiredEnd)
                {
                    return;
                }

                if (TrackedExtent >= fillTarget)
                {
                    // This writer fulfilled its own shorter request. Continue from its end.
                    break;
                }

                throw new IOException(
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"Peer stopped supplying data for '{CacheKey}' at offset {TrackedExtent} "
                        + $"while {fillTarget} bytes were required."));
            }
        }
    }

    private static TaskCompletionSource<bool> NewProgressSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Appends bytes at the current high-water mark.
    /// </summary>
    /// <param name="buffer">Source buffer.</param>
    /// <param name="count">Number of bytes to append.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the bytes are flushed.</returns>
    /// <remarks>
    /// Strictly append-only and single-writer. This invariant is what makes
    /// <see cref="BytesPresent"/> a valid contiguous extent with no index.
    /// </remarks>
    private async Task AppendAsync(byte[] buffer, int count, CancellationToken cancellationToken)
    {
        // Serialises "seek to end, then write" so two appenders cannot interleave or overwrite
        // each other. The caller is expected to be a single logical writer, but a fill that is
        // being retried while another reader triggers its own fill makes overlap possible, and
        // a torn append would corrupt the contiguous-extent invariant.
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var file = GetOrCreateWriter();

            file.Seek(0, SeekOrigin.End);
            await file.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);

            // Push to the OS page cache so other handles observe the new length immediately.
            await file.FlushAsync(cancellationToken).ConfigureAwait(false);

            // Keep the tracked extent in step with what is actually on disk. Readers and the
            // staleness check below depend on this, and re-stat-ing the file per chunk is both
            // slower and racier than maintaining it here under the write gate.
            lock (_progressLock)
            {
                Volatile.Write(ref _extent, _extent + count);
                var previous = _progress;
                _progress = NewProgressSignal();
                previous.TrySetResult(true);
            }

            // Flush to the OS, but WITHOUT forcing a synchronous disk write.
            //
            // This is load-bearing and the distinction matters:
            //   * Removing the flush entirely was WRONG. FileStream buffers internally, so the
            //     OS file length does not grow, and readers opening their own handle (the stream
            //     proxy does exactly that) see a zero-length file — while the writer believes the
            //     bytes are present. Observed as BytesPresent=0 with an "OK" fill.
            //   * Flushing with flushToDisk: true was also wrong. That forces a synchronous disk
            //     round trip per chunk, measured at ~28 MB/s versus 2.65 GB/s reading the same
            //     bytes directly from the peer: a ~95x slowdown that made playback spin.
            //
            // flushToDisk: false pushes the buffer into the OS page cache, which is what readers
            // actually need, and costs a memory copy rather than a device write. Durability is
            // not required here: a crash mid-download leaves a short .part file, which is exactly
            // the resumable state design-decisions §5.2 describes.
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task FillAsync(
        long from,
        long requiredEnd,
        Func<long, long, CancellationToken, Task<long>> fetch,
        CancellationToken cancellationToken)
    {
        var offset = from;

        while (offset < requiredEnd)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Ask for EVERYTHING still missing, in one call, rather than one buffer's worth.
            //
            // The previous version clamped this to a 256 KiB buffer, so a 64 MiB read-ahead
            // became 256 separate HTTP requests: measured at 9,397 upstream calls and 2.46 GB
            // pulled to satisfy a single 100 MiB request, with the player spinning for 90
            // seconds. The fetch callback already streams the response internally, so it can
            // take a large want and should get it.
            var remaining = requiredEnd - offset;
            var want = (int)Math.Min(remaining, int.MaxValue);

            // The writer appends at the end of the file, so the offset the fetch was told to
            // read from MUST equal it. If they diverge, bytes land at the wrong position and the
            // contiguous-extent invariant is silently broken — corrupt media that still plays
            // for a while. Fail loudly instead.
            var appendAt = TrackedExtent;
            if (offset != appendAt)
            {
                throw new InvalidOperationException(
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"Fill offset {offset} does not match the append position {appendAt} for '{CacheKey}'; refusing to write at a position that would corrupt the cache file."));
            }

            var read = await fetch(offset, want, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                // Peer signalled end of stream. Stop; the caller decides whether that is an
                // error (short read) or completion.
                return;
            }

            // fetch() writes through this entry so the append stays single-writer.
            offset += read;
        }
    }

    /// <summary>
    /// Writes bytes fetched from the peer at the current high-water mark.
    /// </summary>
    /// <param name="buffer">Source buffer.</param>
    /// <param name="count">Bytes to write.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when written.</returns>
    public Task WriteAtHighWaterMarkAsync(byte[] buffer, int count, CancellationToken cancellationToken)
        => AppendAsync(buffer, count, cancellationToken);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // Idempotent, and it does NOT dispose the semaphores.
        //
        // Disposing a SemaphoreSlim that another thread may be waiting on either throws
        // ObjectDisposedException in that waiter or lets a later Release() hit a disposed object.
        // A second DisposeAsync would also re-enter WaitAsync on a disposed semaphore. Marking a
        // flag and letting the GC collect the primitives is both simpler and safer; the resources
        // that genuinely need releasing here is the file handle.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_file is not null)
            {
                await _file.DisposeAsync().ConfigureAwait(false);
                _file = null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
