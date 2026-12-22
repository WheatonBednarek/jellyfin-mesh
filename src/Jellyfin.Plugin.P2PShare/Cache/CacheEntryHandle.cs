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
/// HANDOFF §4.3 / §8: two independent consumers hit the stream endpoint for the same cache key —
/// Jellyfin relaying a direct-play request, and ffmpeg fetching the URL itself for a transcode.
/// ffmpeg seeks non-linearly. Both may be active at once. This type is the single point that
/// serialises writes and guarantees a reader never observes a hole.
/// </para>
/// <para>
/// The cache only ever extends a single contiguous high-water mark from zero (HANDOFF §6.1):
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
    private long _inFlightTo;

    // Readers currently holding the file open. Eviction must not run while this is non-zero.
    private int _activeReaders;

    private FileStream? _file;

    /// <summary>
    /// Initializes a new instance of the <see cref="CacheEntryHandle"/> class.
    /// </summary>
    /// <param name="cacheKey">The content-identity key for this entry.</param>
    /// <param name="partPath">Absolute path of the <c>.part</c> file.</param>
    public CacheEntryHandle(string cacheKey, string partPath)
    {
        CacheKey = cacheKey;
        PartPath = partPath;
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
    /// Gets the number of bytes known to be present and contiguous from offset zero.
    /// </summary>
    /// <remarks>
    /// HANDOFF §6.2: the contiguous extent is recoverable from the <c>.part</c> file's length,
    /// so no separate index is needed. This is only sound because writes are strictly
    /// append-at-high-water-mark; see <see cref="AppendAsync"/>.
    /// </remarks>
    public long BytesPresent
    {
        get
        {
            try
            {
                var info = new FileInfo(PartPath);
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
    public bool IsComplete => TotalBytes >= 0 && BytesPresent >= TotalBytes;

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
    /// required by HANDOFF §6.2 and the definition of done.
    /// </para>
    /// </remarks>
    public bool IsFillInProgress => _inFlightFill is { IsCompleted: false };

    /// <summary>
    /// Records the total size advertised by the peer.
    /// </summary>
    /// <param name="totalBytes">Total length, or -1 when unknown.</param>
    public void SetTotalBytes(long totalBytes) => TotalBytes = totalBytes;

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
        _file ??= new FileStream(
            PartPath,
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
            Interlocked.Increment(ref _activeReaders);
        }
        finally
        {
            _gate.Release();
        }

        // A separate handle per reader keeps each reader's Position independent; the shared
        // FileStream above is only used by the writer.
        return new FileStream(
            PartPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 64 * 1024,
            FileOptions.Asynchronous);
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

            // Fast path: already have it.
            if (BytesPresent >= requiredEnd)
            {
                return;
            }

            Task fill;
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (BytesPresent >= requiredEnd)
                {
                    return;
                }

                // Coalesce: if a fill is already running, await it rather than starting a
                // second appender, then re-check on the next iteration.
                if (_inFlightFill is { IsCompleted: false })
                {
                    fill = _inFlightFill;
                }
                else
                {
                    var from = BytesPresent;
                    _inFlightTo = requiredEnd;
                    _inFlightFill = FillAsync(from, requiredEnd, fetch, cancellationToken);
                    fill = _inFlightFill;
                }
            }
            finally
            {
                _gate.Release();
            }

            var before = BytesPresent;

            // Await outside the gate so other readers can enter.
            try
            {
                await fill.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // The failed fill is cleared so the next attempt can retry; the caller sees
                // the failure via the loop's progress check.
                await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    _inFlightFill = null;
                }
                finally
                {
                    _gate.Release();
                }

                throw;
            }

            // Termination guard. Without this, a fetch that makes no progress (a peer that has
            // gone away, or one that keeps answering with zero bytes) leaves BytesPresent
            // unchanged and this loop spins forever. Fail with a clear signal instead — HANDOFF
            // §8 requires an unreachable peer to fail fast, never to hang the player.
            if (BytesPresent <= before)
            {
                var stalledAt = BytesPresent;
                await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    _inFlightFill = null;
                }
                finally
                {
                    _gate.Release();
                }

                if (stalledAt < requiredEnd)
                {
                    throw new IOException(
                        string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"Peer stopped supplying data for '{CacheKey}' at offset {stalledAt} "
                            + $"while {requiredEnd} bytes were required."));
                }

                return;
            }
        }
    }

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

            // Flush to the OS so readers on separate handles observe the new length immediately.
            await file.FlushAsync(cancellationToken).ConfigureAwait(false);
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
        var buffer = new byte[256 * 1024];
        var offset = from;

        while (BytesPresent < requiredEnd)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var want = (int)Math.Min(buffer.Length, Math.Max(requiredEnd - offset, buffer.Length));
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
            _gate.Dispose();
            _writeGate.Dispose();
        }
    }
}
