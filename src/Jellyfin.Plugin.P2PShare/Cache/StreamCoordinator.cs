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
/// HANDOFF §4.2 / §4.3: this is the heart of the project. Jellyfin will not serve a growing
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
    /// <summary>
    /// Bytes fetched beyond the requested interval to reduce round trips during linear playback.
    /// </summary>
    private const long ReadAheadBytes = 8L * 1024 * 1024;

    private readonly CacheStore _cacheStore;
    private readonly CacheVerifier _verifier;
    private readonly PeerClientFactory _clientFactory;
    private readonly ILogger<StreamCoordinator> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamCoordinator"/> class.
    /// </summary>
    /// <param name="cacheStore">Cache store.</param>
    /// <param name="verifier">Completion verifier and promoter.</param>
    /// <param name="clientFactory">Peer client factory.</param>
    /// <param name="logger">Logger.</param>
    public StreamCoordinator(
        CacheStore cacheStore,
        CacheVerifier verifier,
        PeerClientFactory clientFactory,
        ILogger<StreamCoordinator> logger)
    {
        _cacheStore = cacheStore;
        _verifier = verifier;
        _clientFactory = clientFactory;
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

        var total = item.SizeBytes > 0 ? item.SizeBytes : -1;
        if (total > 0)
        {
            handle.SetTotalBytes(total);
        }

        // Clamp the request to the known size so a client asking for more than exists
        // still gets a well-formed response.
        if (total > 0 && offset >= total)
        {
            offset = total;
            length = 0;
        }

        var effectiveLength = length ?? (total > 0 ? total - offset : -1);

        // Make sure the interval we are about to hand out is actually on disk. This blocks
        // until it is, which is what makes a seek into undownloaded territory work.
        if (effectiveLength != 0)
        {
            var requiredEnd = effectiveLength > 0
                ? offset + effectiveLength
                : offset + ReadAheadBytes;

            if (total > 0)
            {
                requiredEnd = Math.Min(requiredEnd, total);
            }
            else if (effectiveLength > 0)
            {
                requiredEnd = offset + effectiveLength;
            }

            await handle.EnsureExtentAsync(
                requiredEnd,
                (from, want, ct) => FetchIntoCacheAsync(configuration, peer, item, handle, from, (int)Math.Min(want, int.MaxValue), ct),
                cancellationToken).ConfigureAwait(false);

            // Record progress so the entry exists in the database. Without this the cache file
            // grows on disk with no row describing it: completeness is never detected, promotion
            // never runs, eviction cannot see it, and a restart forgets it entirely.
            // Verified at runtime: a full 2.7 GB .part file with an empty cache_entry table.
            await PersistProgressAsync(configuration, handle, item).ConfigureAwait(false);

            // If that fill completed the file, verify and promote it now. Doing it here — rather
            // than only in the nightly sweep — means a watched item becomes a normal cache entry
            // (hash-verified, renamed off .part) as soon as it is fully downloaded.
            await TryFinalizeAsync(handle, item, cancellationToken).ConfigureAwait(false);
        }

        var stream = await handle.OpenReadAsync(cancellationToken).ConfigureAwait(false);
        stream.Seek(offset, SeekOrigin.Begin);

        // Release the reader registration when the response finishes with this stream.
        return new RangeStream(stream, handle, effectiveLength, total);
    }

    /// <summary>
    /// Writes the current progress of a cache entry to the state database.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="handle">The entry handle.</param>
    /// <param name="item">The manifest item.</param>
    /// <returns>A task.</returns>
    /// <remarks>
    /// HANDOFF §6.2: the <c>.part</c> file's length IS the contiguous extent, so resumability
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

            var state = total > 0 && present >= total
                ? CacheEntryState.Complete
                : CacheEntryState.Partial;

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
    /// Verifies and promotes a cache entry once its bytes are all present.
    /// </summary>
    /// <param name="handle">The entry handle.</param>
    /// <param name="item">The manifest item, for the peer-published hash.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task.</returns>
    /// <remarks>
    /// HANDOFF §6.2: <c>.part</c> becomes the final name only after the hash verifies. A failure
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
            if (record is null || record.State == CacheEntryState.Complete)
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

        // Ask for exactly the interval we are missing. The peer's blob endpoint is
        // range-correct against real files, so this resolves a seek directly.
        request.Headers.Range = new RangeHeaderValue(from, from + want - 1);

        using var response = await client.Http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        // 200 means the peer ignored the range and is sending the whole file; accept it only
        // if it starts at zero, otherwise the cache would gain a hole.
        if (response.StatusCode == HttpStatusCode.OK && from != 0)
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Peer {peer.Name} ignored range request at offset {from} for item {item.ItemId}."));
        }

        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
        {
            throw new IOException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Peer returned HTTP {(int)response.StatusCode} for item {item.ItemId}."));
        }

        if (response.Content.Headers.ContentLength is { } declared && declared > 0)
        {
            if (total <= 0 && response.Content.Headers.ContentRange?.Length is { } rangeTotal)
            {
                handle.SetTotalBytes(rangeTotal);
            }
        }

        await using var source = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);

        var buffer = new byte[256 * 1024];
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

        return written;
    }
}

/// <summary>
/// A stream over a byte range of a cache entry, plus the lengths needed for correct headers.
/// </summary>
public sealed class RangeStream : IAsyncDisposable
{
    private readonly CacheEntryHandle _handle;
    private readonly bool _ownsHandle;

    /// <summary>
    /// Initializes a new instance of the <see cref="RangeStream"/> class.
    /// </summary>
    /// <param name="stream">The underlying readable stream.</param>
    /// <param name="handle">The cache entry handle to release on disposal.</param>
    /// <param name="length">Exposed length, or -1 for "to end".</param>
    /// <param name="totalBytes">Total file size, or -1 when unknown.</param>
    /// <param name="ownsHandle">Whether disposing also disposes the handle.</param>
    public RangeStream(Stream stream, CacheEntryHandle handle, long length, long totalBytes, bool ownsHandle = false)
    {
        Stream = stream;
        _handle = handle;
        Length = length;
        TotalBytes = totalBytes;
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

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await Stream.DisposeAsync().ConfigureAwait(false);

        if (_handle is not null)
        {
            _handle.ReleaseReader();
            if (_ownsHandle)
            {
                await _handle.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
