using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;
using Jellyfin.Plugin.P2PShare.Peers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Cache;

/// <summary>
/// Resolves byte ranges for local playback, downloading from peers on demand.
/// </summary>
/// <remarks>
/// <para>
/// design-decisions §3.2 / §4.3: this is the heart of the project. Jellyfin will not serve a growing
/// file (<c>PhysicalFileResult</c> trusts the on-disk length; <c>ProgressiveFileStream</c>
/// cannot seek), and two independent consumers — a direct-play relay and ffmpeg — may read the
/// same cache key concurrently, non-linearly.
/// </para>
/// <para>
/// Strategy: extend a single contiguous high-water mark from zero. A read wholly inside the
/// extent is served locally; a read beyond it triggers a Range request to the owning peer for
/// the missing interval, optionally reading ahead. Readers of the same key share one
/// <see cref="CacheEntryHandle"/>, so there is exactly one writer.
/// </para>
/// </remarks>
public sealed class StreamCoordinator
{
    private static long _fetchCalls;
    private static long _fetchBytes;
    private static long _readAheadFailures;

    /// <summary>
    /// Diagnostic counters, exposed so a runtime test can assert request efficiency.
    /// </summary>
    public static (long Calls, long Bytes) FetchStats => (Interlocked.Read(ref _fetchCalls), Interlocked.Read(ref _fetchBytes));

    /// <summary>
    /// Gets the number of background read-ahead attempts that failed.
    /// </summary>
    /// <remarks>
    /// Surfaced alongside <see cref="FetchStats"/> so a quietly failing prefetch — the usual
    /// cause of a player that stalls a few seconds into playback — is visible to an operator
    /// instead of only appearing in a debug-level log line.
    /// </remarks>
    public static long ReadAheadFailures => Interlocked.Read(ref _readAheadFailures);

    /// <summary>
    /// Bytes fetched beyond the requested interval to reduce round trips during linear playback.
    /// </summary>
    /// <remarks>
    /// ffmpeg probes with a very large budget (-probesize 1G by default in Jellyfin's command
    /// line) and reads sequentially while doing so. A small read-ahead turns that into many
    /// round trips, each of which has to acquire the entry gate and issue an HTTP request, so the
    /// window is deliberately large: it is bounded by the file size anyway, and anything fetched
    /// is wanted by a linear reader moments later.
    /// </remarks>
    private const long ReadAheadBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Bytes an open-ended request blocks on before returning the first byte.
    /// </summary>
    /// <remarks>
    /// Small enough that playback starts promptly, large enough that a sequential reader is not
    /// immediately starved. Continuation is handled by the background prefetch.
    /// </remarks>
    internal const long InitialChunkBytes = 256L * 1024;

    /// <summary>
    /// Size of the copy buffer used when relaying peer bytes into the cache.
    /// </summary>
    private const int CopyBufferBytes = 1024 * 1024;

    private readonly CacheStore _cacheStore;
    private readonly CacheVerifier _verifier;
    private readonly PeerClientFactory _clientFactory;

    private readonly Import.ImportService _importService;
    private readonly ILogger<StreamCoordinator> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamCoordinator"/> class.
    /// </summary>
    /// <param name="cacheStore">Cache store.</param>
    /// <param name="verifier">Completion verifier and promoter.</param>
    /// <param name="clientFactory">Peer client factory.</param>
    /// <param name="importService">
    /// Used to import a download the moment it completes. ImportService does not depend on this
    /// type, so a direct reference is safe and is clearer than resolving it from the container.
    /// </param>
    /// <param name="logger">Logger.</param>
    public StreamCoordinator(
        CacheStore cacheStore,
        CacheVerifier verifier,
        PeerClientFactory clientFactory,
        Import.ImportService importService,
        ILogger<StreamCoordinator> logger)
    {
        _cacheStore = cacheStore;
        _verifier = verifier;
        _clientFactory = clientFactory;
        _importService = importService;
        _logger = logger;
    }

    /// <summary>
    /// Opens a readable stream over a byte range, fetching what is missing.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="peer">The peer that owns the item.</param>
    /// <param name="item">The manifest item.</param>
    /// <param name="offset">Inclusive start offset.</param>
    /// <param name="length">Number of bytes to expose, or null for "to end of file".</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A stream the caller can copy to the response, plus the resolved total length.</returns>
    public async Task<RangeStream> OpenRangeAsync(
        PluginConfiguration configuration,
        PeerConfig peer,
        ManifestItem item,
        long offset,
        long? length,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(peer);
        ArgumentNullException.ThrowIfNull(item);

        var cacheKey = item.IdentitySignature;
        var handle = await _cacheStore.GetOrCreateHandleAsync(configuration, cacheKey).ConfigureAwait(false);

        var total = item.SizeBytes > 0 ? item.SizeBytes : handle.TotalBytes;
        if (total <= 0)
        {
            // Older manifests can omit the size. Discover it on the first GET before
            // computing the response bounds. Never mistake an initial buffer for EOF.
            using var probe = await OpenPeerRangeAsync(peer, item, 0, 1, -1, cancellationToken).ConfigureAwait(false);
            total = (probe.StatusCode == HttpStatusCode.PartialContent
                ? probe.Content.Headers.ContentRange?.Length
                : probe.Content.Headers.ContentLength) ?? -1;
            if (total <= 0)
            {
                throw new IOException("The peer did not supply the original file length.");
            }
        }

        handle.SetTotalBytes(total);
        offset = Math.Min(offset, total);
        var effectiveLength = Math.Min(length ?? total - offset, total - offset);

        // A probe near the end of an MP4 must not download the gap. Relay that
        // range directly without creating a sparse file or advancing its extent.
        if (effectiveLength > 0 && offset > handle.TrackedExtent)
        {
            var response = await OpenPeerRangeAsync(peer, item, offset, effectiveLength, total, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                return new RangeStream(new LengthLimitedStream(body, effectiveLength), response, effectiveLength, total);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        var end = checked(offset + effectiveLength);

        async Task ExtendAsync(long position, CancellationToken ct)
        {
            var requiredEnd = position + Math.Min(end - position, InitialChunkBytes);
            await handle.EnsureExtentAsync(
                requiredEnd,
                (from, want, token) => FetchIntoCacheAsync(configuration, peer, item, handle, from, (int)Math.Min(want, int.MaxValue), token),
                ct).ConfigureAwait(false);

            // The background writer records its own progress. Avoid a database write for
            // every small read that catches up to it, and create the row before it can finish.
            if (!handle.IsFillInProgress)
            {
                await PersistProgressAsync(configuration, handle, item).ConfigureAwait(false);
                if (handle.IsComplete)
                {
                    await TryFinalizeAsync(handle, item, ct).ConfigureAwait(false);
                }
                else if (handle.TrackedExtent < end)
                {
                    QueueReadAhead(configuration, peer, item, handle, handle.TrackedExtent, end, cancellationToken);
                }
            }
        }

        if (effectiveLength != 0)
        {
            await ExtendAsync(offset, cancellationToken).ConfigureAwait(false);
            await TouchAsync(handle.CacheKey).ConfigureAwait(false);
        }

        FileStream file;
        // The verifier can rename the part file between path selection and opening it.
        using (await _cacheStore.AcquireKeyGateAsync(cacheKey).ConfigureAwait(false))
        {
            file = await handle.OpenReadAsync(cancellationToken).ConfigureAwait(false);
        }

        file.Seek(offset, SeekOrigin.Begin);
        var residentEnd = Math.Min(handle.TrackedExtent, end);
        Stream stream = residentEnd < end
            ? new ProgressiveReadStream(file, end, () => handle.TrackedExtent, ExtendAsync)
            : new LengthLimitedStream(file, Math.Max(0, residentEnd - offset));

        return new RangeStream(stream, handle, effectiveLength, total, residentEnd);
    }

    /// <summary>
    /// Writes the current progress of a cache entry to the state database.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="handle">The entry handle.</param>
    /// <param name="item">The manifest item.</param>
    /// <returns>A task.</returns>
    /// <remarks>
    /// design-decisions §5.2: the <c>.part</c> file's length IS the contiguous extent, so resumability
    /// needs no separate index — but the row must still exist, or nothing downstream (completion,
    /// eviction, import, restart recovery) can see the entry at all.
    /// </remarks>
    private async Task PersistProgressAsync(
        PluginConfiguration configuration,
        CacheEntryHandle handle,
        ManifestItem item)
    {
        try
        {
            var present = handle.BytesPresent;
            var total = handle.TotalBytes > 0 ? handle.TotalBytes : item.SizeBytes;

            // Always Partial, even when every byte has arrived.
            //
            // Complete means "hash verified and promoted off .part", and only
            // CacheVerifier.FinalizeAsync may assert that. Marking it Complete here on byte count
            // alone made TryFinalizeAsync skip its own work — it returns early for a Complete
            // record — so the file stayed named .part forever and was never imported. Observed
            // exactly that: a 1.5 GB file, byte-complete, permanently .part, with the database
            // insisting it was done.
            var state = CacheEntryState.Partial;

            await _cacheStore.UpsertAsync(
                handle.CacheKey,
                state,
                present,
                total > 0 ? total : -1).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Never fail playback because bookkeeping could not be written.
            _logger.LogWarning(ex, "Could not record cache progress for {Key}", handle.CacheKey);
        }
    }

    /// <summary>
    /// Records that a cache entry was just played, for LRU eviction ordering.
    /// </summary>
    /// <param name="cacheKey">The cache key.</param>
    /// <returns>A task.</returns>
    /// <remarks>
    /// Best-effort: failing to record a play must never fail playback, and the entry simply keeps
    /// its previous position in the eviction order.
    /// </remarks>
    private async Task TouchAsync(string cacheKey)
    {
        try
        {
            await _cacheStore.TouchAsync(cacheKey).ConfigureAwait(false);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            _logger.LogDebug(ex, "Could not record the last-played time for {Key}", cacheKey);
        }
    }

    /// <summary>
    /// Verifies and promotes a cache entry once its bytes are all present.
    /// </summary>
    /// <param name="handle">The entry handle.</param>
    /// <param name="item">The manifest item, for the peer-published hash.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task.</returns>
    /// <remarks>
    /// design-decisions §5.2: <c>.part</c> becomes the final name only after the hash verifies. A failure
    /// here must never break playback of bytes that are already correct on disk, so every failure
    /// is logged and swallowed — the nightly sweep will retry.
    /// </remarks>
    private async Task TryFinalizeAsync(
        CacheEntryHandle handle,
        ManifestItem item,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!handle.IsComplete)
            {
                return;
            }

            var record = await _cacheStore.GetRecordAsync(handle.CacheKey).ConfigureAwait(false);
            if (record is null)
            {
                return;
            }

            // "Complete" alone is not proof the work is done — a row can claim Complete while the
            // file is still named .part, if an older build recorded it on byte count. Treat a
            // missing final path as unfinished so the promotion still happens.
            var alreadyPromoted = record.State == CacheEntryState.Complete
                && record.FinalPath is { Length: > 0 }
                && File.Exists(record.FinalPath);

            if (alreadyPromoted)
            {
                return;
            }

            record.BytesPresent = handle.BytesPresent;
            record.TotalBytes = handle.TotalBytes;

            var finalized = await _verifier
                .FinalizeAsync(record, item.Sha256, cancellationToken)
                .ConfigureAwait(false);

            _logger.LogInformation(
                "Cache entry {Key} finalized as {State}",
                handle.CacheKey,
                finalized.State);

            // Import as soon as the bytes are verified and complete, rather than waiting for
            // playback to stop or the 03:00 sweep. The watch-stop trigger fires when the USER
            // stops, which is not when the download finishes, so an item left playing or a
            // download completing after the user walks away would sit in the cache indefinitely
            // and only appear in the library the next night. Importing here makes "watch it and
            // it joins your library" happen while the user is still watching.
            if (finalized.State == CacheEntryState.Complete)
            {
                await TryImportAsync(handle.CacheKey, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not finalize cache entry {Key}", handle.CacheKey);
        }
    }

    /// <summary>
    /// Extends the cache beyond what the current request needs, without blocking it.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="peer">The owning peer.</param>
    /// <param name="item">The manifest item.</param>
    /// <param name="handle">The cache entry handle.</param>
    /// <param name="from">Offset the foreground request already reached.</param>
    /// <param name="responseEnd">Exclusive end of this response.</param>
    /// <param name="requestCancellationToken">Stops read-ahead if the player leaves.</param>
    /// <remarks>
    /// Deliberately fire-and-forget and failure-tolerant. A background fill that fails is not an
    /// error the user should see: the next foreground read simply re-requests those bytes. This
    /// exists purely so linear playback keeps the cache ahead of the reader, which is what stops
    /// a player from stalling mid-stream.
    /// </remarks>
    private void QueueReadAhead(
        PluginConfiguration configuration,
        PeerConfig peer,
        ManifestItem item,
        CacheEntryHandle handle,
        long from,
        long responseEnd,
        CancellationToken requestCancellationToken)
    {
        // A request that is already cancelled (the player disconnected while we were filling the
        // foreground extent) must not seed a brand-new background download. Without this, every
        // aborted seek left a full read-ahead window being pulled from the peer for a file nobody
        // was watching, and the running fill blocked eviction for that key.
        if (requestCancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (from >= responseEnd)
        {
            return;
        }

        var target = from + Math.Min(responseEnd - from, ReadAheadBytes);

        // Tie the background fill to the request that spawned it. When the client goes away the
        // token fires and the read-ahead stops instead of continuing to consume peer bandwidth.
        var readAheadCts = CancellationTokenSource.CreateLinkedTokenSource(requestCancellationToken);

        _ = Task.Run(
            async () =>
            {
                try
                {
                    await handle.EnsureExtentAsync(
                        target,
                        (f, want, ct) => FetchIntoCacheAsync(
                            configuration,
                            peer,
                            item,
                            handle,
                            f,
                            (int)Math.Min(want, int.MaxValue),
                            ct),
                        readAheadCts.Token).ConfigureAwait(false);

                    if (!handle.IsComplete)
                    {
                        await PersistProgressAsync(configuration, handle, item).ConfigureAwait(false);
                    }

                    // Finalize HERE as well as on the foreground path.
                    //
                    // A download is usually completed by this background prefetch, not by the
                    // request the user made: the foreground returns as soon as the bytes it asked
                    // for have arrived, and the read-ahead finishes the rest. Without this call
                    // the file sits complete on disk but still named .part, never promoted and
                    // never imported — which is exactly what was observed, with three fully
                    // downloaded films stuck as .part files.
                    await TryFinalizeAsync(handle, item, readAheadCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The client disconnected, so the read-ahead is simply no longer wanted.
                    _logger.LogDebug("Background read-ahead cancelled for {Key}", handle.CacheKey);
                }
                catch (Exception ex)
                {
                    // Warning, not Debug: a persistently failing read-ahead is the difference
                    // between smooth playback and a stalling player, and Debug is invisible in
                    // a default Jellyfin log. Surface it so an operator can see it.
                    Interlocked.Increment(ref _readAheadFailures);
                    _logger.LogWarning(ex, "Background read-ahead stopped for {Key} at {Offset}", handle.CacheKey, from);
                }
                finally
                {
                    readAheadCts.Dispose();
                }
            },
            CancellationToken.None);
    }

    /// <summary>
    /// Imports a just-completed cache entry into the library, if import is configured.
    /// </summary>
    /// <param name="cacheKey">The cache key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task.</returns>
    /// <remarks>
    /// Failures are logged and swallowed: an import that cannot proceed (no import folder, dry
    /// run enabled, size cap exceeded, still being watched) is a normal outcome, and it must never
    /// disturb playback that has already succeeded. The nightly sweep remains the backstop.
    /// </remarks>
    private async Task TryImportAsync(string cacheKey, CancellationToken cancellationToken)
    {
        try
        {
            var configuration = Plugin.Instance?.Configuration;
            if (configuration is null || !configuration.HasAnyImportPath)
            {
                return;
            }

            await _importService
                .TryImportAsync(configuration, cacheKey, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Eager import failed for {Key}; the nightly sweep will retry", cacheKey);
        }
    }

    internal static void RecordRelayBytes(long count) => Interlocked.Add(ref _fetchBytes, count);

    internal async Task<HttpResponseMessage> OpenPeerRangeAsync(
        PeerConfig peer,
        ManifestItem item,
        long from,
        long want,
        long total,
        CancellationToken cancellationToken,
        bool isSave = false)
    {
        var client = _clientFactory.GetClient(peer);
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            client.BuildUri("/P2PShare/Blob/" + Uri.EscapeDataString(item.ItemId)));

        if (!string.IsNullOrEmpty(peer.AccessToken))
        {
            request.Headers.TryAddWithoutValidation(
                "Authorization",
                string.Concat("MediaBrowser Token=\"", peer.AccessToken, "\""));
        }

        if (isSave) request.Headers.Add("X-Mesh-Action", "save");

        // Ask for exactly the interval we are missing. The peer's blob endpoint is
        // range-correct against real files, so this resolves a seek directly.
        request.Headers.Range = new RangeHeaderValue(from, from + want - 1);

        var response = await client.Http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        var range = response.Content.Headers.ContentRange;
        var length = response.Content.Headers.ContentLength;
        if ((response.StatusCode == HttpStatusCode.PartialContent
                && range?.From == from && range.To == from + want - 1
                && string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
                && (length is null || length == want)
                && (total <= 0 || range.Length is null || range.Length == total))
            || (response.StatusCode == HttpStatusCode.OK && from == 0 && (!isSave || want == total)
                && (total <= 0 || length is null || length == total)))
        {
            Interlocked.Increment(ref _fetchCalls);
            return response;
        }

        response.Dispose();
        if (isSave && response.StatusCode == HttpStatusCode.Forbidden)
            throw new InvalidOperationException("The owner declined this save. Sync the connection to check access.");
        throw new IOException(
            $"Peer returned HTTP {(int)response.StatusCode} without the requested range at offset {from}.");
    }

    /// <summary>
    /// Fetches a byte range from the peer and appends it at the cache's high-water mark.
    /// </summary>
    private async Task<long> FetchIntoCacheAsync(
        PluginConfiguration configuration,
        PeerConfig peer,
        ManifestItem item,
        CacheEntryHandle handle,
        long from,
        int want,
        CancellationToken cancellationToken)
    {
        // The high-water mark may have advanced while we waited; only append what is missing.
        var current = handle.BytesPresent;
        if (from < current)
        {
            from = current;
        }

        var total = handle.TotalBytes;
        if (total > 0 && from >= total)
        {
            return 0;
        }

        if (total > 0)
        {
            want = (int)Math.Min(want, total - from);
        }

        using var response = await OpenPeerRangeAsync(peer, item, from, want, total, cancellationToken).ConfigureAwait(false);

        await using var source = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);

        var buffer = new byte[Math.Min(want, CopyBufferBytes)];
        long written = 0;

        while (written < want)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var toRead = (int)Math.Min(buffer.Length, want - written);
            var read = await source.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            // Single-writer invariant: the handle appends at the current high-water mark.
            await handle.WriteAtHighWaterMarkAsync(buffer, read, cancellationToken).ConfigureAwait(false);
            written += read;
        }

        Interlocked.Add(ref _fetchBytes, written);
        return written;
    }
}

/// <summary>
/// A stream over a byte range of a cache entry, plus the lengths needed for correct headers.
/// </summary>
public sealed class RangeStream : IAsyncDisposable, IDisposable
{
    private readonly CacheEntryHandle? _handle;
    private readonly HttpResponseMessage? _upstream;
    private readonly bool _ownsHandle;
    private int _disposed;

    internal RangeStream(LengthLimitedStream stream, HttpResponseMessage upstream, long length, long totalBytes)
    {
        Stream = stream;
        _upstream = upstream;
        Length = length;
        TotalBytes = totalBytes;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RangeStream"/> class.
    /// </summary>
    /// <param name="stream">The underlying readable stream.</param>
    /// <param name="handle">The cache entry handle to release on disposal.</param>
    /// <param name="length">Exposed length, or -1 for "to end".</param>
    /// <param name="totalBytes">Total file size, or -1 when unknown.</param>
    /// <param name="residentEnd">
    /// Exclusive end of bytes already on disk when the response opened.
    /// </param>
    /// <param name="ownsHandle">Whether disposing also disposes the handle.</param>
    public RangeStream(
        Stream stream,
        CacheEntryHandle handle,
        long length,
        long totalBytes,
        long residentEnd,
        bool ownsHandle = false)
    {
        Stream = stream;
        _handle = handle;
        Length = length;
        TotalBytes = totalBytes;
        ResidentEnd = residentEnd;
        _ownsHandle = ownsHandle;
    }

    /// <summary>
    /// Gets the readable stream.
    /// </summary>
    public Stream Stream { get; }

    /// <summary>
    /// Gets the number of bytes this stream exposes, or -1 for "until end of file".
    /// </summary>
    public long Length { get; }

    /// <summary>
    /// Gets the total size of the underlying file, or -1 when unknown.
    /// </summary>
    public long TotalBytes { get; }

    /// <summary>
    /// Gets the exclusive end offset that is actually resident on disk.
    /// </summary>
    /// <remarks>
    /// The bounded response can extend the cache or relay the requested interval
    /// directly from the peer. This snapshot only describes the initial resident bytes.
    /// </remarks>
    public long ResidentEnd { get; }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // Idempotent: ASP.NET may dispose the wrapper through more than one path, and releasing
        // the reader twice would drive the count negative and re-enable eviction of a live file.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await Stream.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            ReleaseRange();
            if (_ownsHandle && _handle is not null)
            {
                await _handle.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private void ReleaseRange()
    {
        if (_upstream is not null)
        {
            // A relayed range always uses LengthLimitedStream, whose position counts
            // bytes actually read, even when the player cancelled early.
            StreamCoordinator.RecordRelayBytes(Stream.Position);
            _upstream.Dispose();
        }

        _handle?.ReleaseReader();
    }

    /// <summary>
    /// Synchronously disposes the range.
    /// </summary>
    /// <remarks>
    /// ASP.NET's <c>RegisterForDispose</c> takes <see cref="IDisposable"/>, and the synchronous
    /// path must release the reader registration just as reliably as the asynchronous one — that
    /// registration is what stops the evictor deleting a file a client is mid-read of.
    /// </remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            Stream.Dispose();
        }
        finally
        {
            ReleaseRange();
        }
    }
}
