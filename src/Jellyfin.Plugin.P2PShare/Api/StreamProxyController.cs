using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.P2PShare.Api;

/// <summary>
/// The local Range-aware cache proxy: the route Jellyfin and ffmpeg read shared items from.
/// </summary>
/// <remarks>
/// <para>
/// design-decisions §3.2: the in-progress file is <b>never</b> exposed as <c>Protocol.File</c>. This
/// endpoint resolves not-yet-downloaded ranges by fetching them from the owning peer, so the
/// client sees a stable, seekable byte stream even while the download is still running.
/// </para>
/// <para>
/// design-decisions §3.3: ffmpeg fetches this URL directly for a transcode, issuing its own non-linear
/// range requests, possibly at the same time as a direct-play relay on the same cache key.
/// Everything is delegated to <see cref="StreamCoordinator"/>, which serialises writers.
/// </para>
/// </remarks>
[ApiController]
[Authorize]
[Route("P2PShare")]
public class StreamProxyController : ControllerBase
{
    private readonly StreamCoordinator _coordinator;
    private readonly ManifestCache _manifestCache;
    private readonly CacheStore _cacheStore;
    private readonly StreamTokenService _streamTokens;
    private readonly ILogger<StreamProxyController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamProxyController"/> class.
    /// </summary>
    /// <param name="coordinator">Range coordinator.</param>
    /// <param name="manifestCache">Manifest cache, to resolve cache keys to items and owners.</param>
    /// <param name="cacheStore">Cache store.</param>
    /// <param name="streamTokens">Validates the token a transcoder presents.</param>
    /// <param name="logger">Logger.</param>
    public StreamProxyController(
        StreamCoordinator coordinator,
        ManifestCache manifestCache,
        CacheStore cacheStore,
        StreamTokenService streamTokens,
        ILogger<StreamProxyController> logger)
    {
        _coordinator = coordinator;
        _manifestCache = manifestCache;
        _cacheStore = cacheStore;
        _streamTokens = streamTokens;
        _logger = logger;
    }

    /// <summary>
    /// Gets the current plugin configuration.
    /// </summary>
    /// <remarks>
    /// Read per request rather than captured in the constructor. Jellyfin's
    /// <c>BasePlugin&lt;T&gt;.UpdateConfiguration</c> REPLACES the configuration object
    /// (MediaBrowser.Common/Plugins/BasePluginOfT.cs:163-172), so a field captured at controller
    /// construction keeps serving the pre-save snapshot forever: adding a peer, changing the
    /// cache limit, or disabling sharing had no effect until the server was restarted.
    /// </remarks>
    private PluginConfiguration Configuration => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Serves a byte range of a cache entry, downloading what is missing.
    /// </summary>
    /// <param name="cacheKey">The content-identity key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A streamed response with correct range semantics.</returns>
    // [AllowAnonymous] deliberately overrides the class-level [Authorize].
    //
    // A transcode makes ffmpeg fetch this URL as its own process, with no session and therefore
    // no way to satisfy [Authorize]; it receives a 401 and playback fails with "fatal player
    // error". Because [Authorize] short-circuits before the action body runs, the authenticated
    // check cannot live inside the action while the attribute is still active.
    //
    // This is NOT an open endpoint. The action itself requires either an authenticated user or a
    // valid stream token, which is HMAC-signed, expiring, and bound to one cache key, so it can
    // read exactly one already-shared file and nothing else.
    [AllowAnonymous]
    [HttpGet("Stream/{cacheKey}")]
    [HttpHead("Stream/{cacheKey}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status206PartialContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status416RangeNotSatisfiable)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> GetStream(
        string cacheKey,
        [FromQuery] string? streamToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(cacheKey))
        {
            return BadRequest("Missing cache key.");
        }

        // Reject a malformed key before it is used as a file name, a database key, or an HMAC
        // signing input. Cheaper and clearer than failing deeper in the stack.
        if (!CacheStore.IsWellFormedCacheKey(cacheKey))
        {
            return BadRequest("Malformed cache key.");
        }

        // A transcoder (ffmpeg) fetches this URL itself, with no session, so it cannot satisfy
        // [Authorize]. It carries a single-item token instead (see StreamTokenService). A normal
        // authenticated user still works through the attribute.
        var authenticated = User?.Identity?.IsAuthenticated == true;

        if (!authenticated)
        {
            if (!_streamTokens.Validate(cacheKey, streamToken, out var reason))
            {
                // Debug, not Warning: this route is reachable without credentials, so an
                // unauthenticated attacker could drive unbounded log growth and disk fill simply
                // by repeating invalid requests. The detail stays in the log; the response does
                // not echo "expired" vs "forged" vs "wrong item", which was a validity oracle.
                _logger.LogDebug("Refusing stream request for {Key}: {Reason}", cacheKey, reason);
                return StatusCode(StatusCodes.Status401Unauthorized, "Not authorized.");
            }
        }

        var stored = _manifestCache.GetItem(cacheKey);

        // A completed cache file must keep working even if the peer never returns
        // (design-decisions §5.2: stale, not deleted). So resolve a local copy first.
        var record = await _cacheStore.GetRecordAsync(cacheKey).ConfigureAwait(false);
        var localPath = ResolveLocalPath(record, cacheKey);

        var isHead = HttpMethods.IsHead(Request.Method);

        if (localPath is not null && record?.State == CacheEntryState.Complete)
        {
            // Complete file: let ASP.NET do the range maths. This is the only case where
            // PhysicalFileResult is correct, because the length is now stable.
            var contentType = ResolveContentType(stored?.Item.Container);
            return new PhysicalFileResult(localPath, contentType) { EnableRangeProcessing = true };
        }

        // Resolve the owning peer BEFORE bailing out on a missing catalogue entry, so a local
        // copy still serves when the peer has been disabled or removed from configuration. The
        // remark at the top of this method promises exactly that; the previous order only
        // honoured it when the catalogue entry was missing as well.
        var peer = stored is null
            ? null
            : Configuration.Peers.FirstOrDefault(
                p => p.Enabled && string.Equals(p.ResolvePeerId(), stored.PeerServerId, StringComparison.Ordinal));

        if (stored is null || peer is null)
        {
            if (localPath is not null)
            {
                // We have bytes but no usable catalogue entry: the peer is gone. Serve what we
                // have rather than failing playback of content that is already on disk.
                return new PhysicalFileResult(localPath, "application/octet-stream")
                {
                    EnableRangeProcessing = true
                };
            }

            if (stored is null)
            {
                return NotFound("Unknown cache key. No peer advertises this item and no local copy exists.");
            }

            return NotFound("The peer that owns this item is no longer configured.");
        }

        var disposition = ParseRange(Request.Headers[HeaderNames.Range], stored.Item.SizeBytes, out var offset, out var length);

        // A syntactically valid but unsatisfiable range must be 416, not a 200 pretending the
        // header was absent. RFC 9110 §14.2 requires it, and clients use the distinction.
        if (disposition == RangeDisposition.Unsatisfiable)
        {
            Response.Headers[HeaderNames.ContentRange] = stored.Item.SizeBytes > 0
                ? string.Create(CultureInfo.InvariantCulture, $"bytes */{stored.Item.SizeBytes}")
                : "bytes */*";
            return StatusCode(StatusCodes.Status416RangeNotSatisfiable);
        }

        // A multi-range request is answered with the whole entity, which RFC 9110 permits when
        // the server does not support multipart ranges — but it must still be a truthful full
        // response, so the resident clamp below applies to it exactly as it does to a plain GET.
        var wantsWholeEntity = disposition is RangeDisposition.None or RangeDisposition.MultipleRanges;
        if (wantsWholeEntity)
        {
            offset = 0;
            length = null;
        }

        // Reject a request that starts past the end of the entity with a truthful 416, as the
        // ProducesResponseType list has always claimed. Previously this fell through and the
        // client got a 502 "the peer could not supply this item" — blaming the peer for a
        // request the client got wrong.
        if (stored.Item.SizeBytes > 0 && offset >= stored.Item.SizeBytes)
        {
            Response.Headers[HeaderNames.ContentRange] = string.Create(
                CultureInfo.InvariantCulture,
                $"bytes */{stored.Item.SizeBytes}");
            return StatusCode(StatusCodes.Status416RangeNotSatisfiable);
        }

        // A HEAD must not trigger a download: the body is discarded, so the network fill would be
        // pure waste. Answer from the catalogue entry alone, which is enough for every client
        // that probes with HEAD before issuing a ranged GET.
        if (isHead)
        {
            Response.Headers[HeaderNames.AcceptRanges] = "bytes";
            var totalForHead = stored.Item.SizeBytes > 0
                ? stored.Item.SizeBytes
                : (record?.TotalBytes > 0 ? record.TotalBytes : (long?)null);

            if (totalForHead is { } headTotal)
            {
                Response.ContentLength = headTotal;
                Response.Headers[HeaderNames.ContentRange] = string.Create(
                    CultureInfo.InvariantCulture,
                    $"bytes 0-{headTotal - 1}/{headTotal}");
            }

            Response.ContentType = ResolveContentType(stored.Item.Container);
            return Ok();
        }

        // Resolve a local-only range without touching the network when we already hold the bytes.
        // A Completed entry whose final path is missing (the Windows "rename refused" case) is
        // served through the coordinator's local fast path instead of re-fetching from the peer.
        RangeStream range;
        try
        {
            // Fail fast and clearly when a peer is unreachable, rather than hanging the player
            // (design-decisions §7).
            range = await _coordinator
                .OpenRangeAsync(Configuration, peer, stored.Item, offset, length, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not open a range for cache key {Key} from peer {Peer}",
                cacheKey,
                peer.Name);
            return StatusCode(StatusCodes.Status502BadGateway, "The peer could not supply this item.");
        }

        // The response may only promise bytes that exist on disk. range.ResidentEnd is the
        // exclusive end the coordinator has actually made readable. Clamping to it is what keeps
        // Content-Length honest for a file that is still growing; without it a bounded seek into
        // undownloaded territory advertised a length the FileStream could not produce, which
        // HTTP/2 answers with RST_STREAM and HTTP/1.1 as a silently truncated body.
        var total = range.TotalBytes > 0 ? range.TotalBytes : stored.Item.SizeBytes;

        // Hand the reader registration to ASP.NET. RangeStream is the ONLY releaser of the
        // handle's reader count, and FileStreamResult disposes only the inner stream, so without
        // this registration every streamed key leaked a reader permanently — and CacheEvictor
        // refuses any key with ActiveReaders > 0, so the cache ceiling became unenforceable and
        // each key also leaked an open FileStream for the process lifetime.
        Response.RegisterForDispose(range);
        var contentTypeResolved = ResolveContentType(stored.Item.Container);

        if (wantsWholeEntity)
        {
            // Whole-file request with no Range header. Expose the entity, but never advertise
            // more than is resident: either send a truthful 206 covering the resident window, or
            // let chunked transfer describe a growing body.
            var residentLength = Math.Max(0, range.ResidentEnd - offset);
            var fullyResident = total > 0 && residentLength >= total - offset;

            if (total > 0)
            {
                Response.Headers[HeaderNames.AcceptRanges] = "bytes";

                if (fullyResident)
                {
                    // Everything is already on disk, so a plain 200 with a real length is honest.
                    Response.ContentLength = total - offset;
                }
                else
                {
                    // Still downloading. `LengthLimitedStream.Length` is what ASP.NET turns into
                    // Content-Length, so pinning the wrapper to `total` here would re-introduce
                    // exactly the lie this branch exists to avoid. Pin it to the resident prefix
                    // and let the response be a truthful 206; the client re-requests the rest.
                    Response.StatusCode = StatusCodes.Status206PartialContent;
                    Response.Headers[HeaderNames.ContentRange] = string.Create(
                        CultureInfo.InvariantCulture,
                        $"bytes {offset}-{range.ResidentEnd - 1}/{total}");
                    Response.ContentLength = residentLength;
                }
            }
            else
            {
                Response.Headers[HeaderNames.AcceptRanges] = "bytes";
            }

            // Expose exactly the bytes that exist. When the size is unknown the wrapper limit
            // stays -1 so the stream reports no length and ASP.NET uses chunked transfer, which is
            // the correct encoding for a body whose end is not yet known.
            var wholeStream = total > 0
                ? new LengthLimitedStream(range.Stream, residentLength)
                : range.Stream;

            return new FileStreamResult(wholeStream, contentTypeResolved);
        }

        // Partial content. Emit explicit, truthful headers: Jellyfin relays these verbatim and
        // a lying Content-Range breaks seeking.
        var end = length is { } len && len > 0
            ? offset + len - 1
            : (total > 0 ? total - 1 : offset);

        // Clamp the advertised end to what is resident. A bounded range past the downloaded
        // region is answered with the prefix that actually exists rather than a broken promise.
        var maxResidentEnd = range.ResidentEnd - 1;
        if (maxResidentEnd < offset)
        {
            // Nothing at all is resident for this offset. That is a genuine 416.
            Response.Headers[HeaderNames.ContentRange] = total > 0
                ? string.Create(CultureInfo.InvariantCulture, $"bytes */{total}")
                : "bytes */*";
            await range.DisposeAsync().ConfigureAwait(false);
            return StatusCode(StatusCodes.Status416RangeNotSatisfiable);
        }

        if (end > maxResidentEnd)
        {
            end = maxResidentEnd;
        }

        Response.StatusCode = StatusCodes.Status206PartialContent;
        Response.Headers[HeaderNames.AcceptRanges] = "bytes";

        if (total > 0)
        {
            Response.Headers[HeaderNames.ContentRange] = string.Create(
                CultureInfo.InvariantCulture,
                $"bytes {offset}-{end}/{total}");
            Response.ContentLength = end - offset + 1;
        }
        else
        {
            Response.Headers[HeaderNames.ContentRange] = string.Create(
                CultureInfo.InvariantCulture,
                $"bytes {offset}-{end}/*");
        }

        // Expose exactly the requested range. Without this, ASP.NET derives Content-Length from the
        // underlying file (which the coordinator reads ahead of), so a 1 KiB request advertised a
        // megabyte and the headers stopped being truthful.
        var limited = end >= offset
            ? new LengthLimitedStream(range.Stream, end - offset + 1)
            : range.Stream;

        return new FileStreamResult(limited, contentTypeResolved);
    }

    /// <summary>
    /// Describes how a <c>Range</c> header was interpreted.
    /// </summary>
    /// <remarks>
    /// The distinction matters: conflating "no Range header" with "a Range header I chose not to
    /// honour" made a multi-range request look like a plain GET, so the response advertised the
    /// whole entity while only a few megabytes had been fetched.
    /// </remarks>
    internal enum RangeDisposition
    {
        /// <summary>No Range header, or an unparseable one: serve the whole entity.</summary>
        None,

        /// <summary>A single satisfiable range.</summary>
        Single,

        /// <summary>Syntactically valid but cannot be satisfied against the known size.</summary>
        Unsatisfiable,

        /// <summary>More than one range: we serve the whole entity instead of multipart.</summary>
        MultipleRanges
    }

    /// <summary>
    /// Parses a single-range <c>Range</c> header.
    /// </summary>
    /// <param name="header">The raw header value.</param>
    /// <param name="totalSize">Known total size, or 0/-1 when unknown.</param>
    /// <param name="offset">The resolved inclusive start offset.</param>
    /// <param name="length">The resolved length; null means "to the end".</param>
    /// <returns>How the header was interpreted.</returns>
    /// <remarks>
    /// Only a single range is honoured. Multi-range requests would require a multipart response,
    /// and neither Jellyfin's relay nor ffmpeg needs them (design-decisions §5.1: linear playback).
    /// Exposed as internal so the range semantics can be unit-tested directly — a bug here is a
    /// broken seek, which is the single most user-visible failure this plugin can have.
    /// </remarks>
    internal static RangeDisposition ParseRange(string? header, long totalSize, out long offset, out long? length)
    {
        offset = 0;
        length = null;

        if (string.IsNullOrWhiteSpace(header))
        {
            return RangeDisposition.None;
        }

        var value = header.Trim();

        if (!value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            // An unrecognised unit: ignore the header and serve the whole entity (RFC 9110 allows
            // a server to ignore Range entirely).
            return RangeDisposition.None;
        }

        // Multi-range: answered with the whole entity rather than multipart, which RFC 9110
        // explicitly allows when multipart/byteranges is unsupported.
        if (value.Contains(',', StringComparison.Ordinal))
        {
            return RangeDisposition.MultipleRanges;
        }

        var spec = value["bytes=".Length..].Trim();
        var dash = spec.IndexOf('-', StringComparison.Ordinal);
        if (dash < 0)
        {
            return RangeDisposition.None;
        }

        var startText = spec[..dash].Trim();
        var endText = spec[(dash + 1)..].Trim();

        // Suffix form: "bytes=-N" means the final N bytes.
        if (startText.Length == 0)
        {
            if (!long.TryParse(endText, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix)
                || suffix <= 0)
            {
                // "bytes=-0" is unsatisfiable; a non-numeric suffix is malformed.
                return suffix == 0 && totalSize > 0 ? RangeDisposition.Unsatisfiable : RangeDisposition.None;
            }

            if (totalSize <= 0)
            {
                // Size not yet known: cannot resolve a suffix range. Serving the whole entity is
                // the only truthful option.
                return RangeDisposition.None;
            }

            var start = Math.Max(0, totalSize - suffix);
            offset = start;
            length = totalSize - start;
            return RangeDisposition.Single;
        }

        if (!long.TryParse(startText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedOffset))
        {
            return RangeDisposition.None;
        }

        // A start beyond the known end is unsatisfiable, which is a 416 rather than a silent
        // fallback to the whole entity.
        if (totalSize > 0 && parsedOffset >= totalSize)
        {
            return RangeDisposition.Unsatisfiable;
        }

        offset = parsedOffset;

        if (endText.Length == 0)
        {
            // Open-ended "bytes=N-".
            return RangeDisposition.Single;
        }

        if (!long.TryParse(endText, NumberStyles.None, CultureInfo.InvariantCulture, out var end))
        {
            return RangeDisposition.Single;
        }

        if (end < offset)
        {
            // Reversed range: treat as open-ended rather than producing a negative length.
            return RangeDisposition.Single;
        }

        length = end - offset + 1;
        return RangeDisposition.Single;
    }

    private static string? ResolveLocalPath(CacheEntryRecord? record, string cacheKey)
    {
        if (record?.FinalPath is { Length: > 0 } final && System.IO.File.Exists(final))
        {
            return final;
        }

        if (record?.PartPath is { Length: > 0 } part
            && System.IO.File.Exists(part)
            && record.State == CacheEntryState.Complete)
        {
            return part;
        }

        return null;
    }

    private static string ResolveContentType(string? container)
    {
        if (string.IsNullOrWhiteSpace(container))
        {
            return "application/octet-stream";
        }

        return container.ToLowerInvariant() switch
        {
            "mkv" => "video/x-matroska",
            "mp4" or "m4v" => "video/mp4",
            "avi" => "video/x-msvideo",
            "mov" => "video/quicktime",
            "ts" => "video/mp2t",
            "webm" => "video/webm",
            "mp3" => "audio/mpeg",
            "flac" => "audio/flac",
            "m4a" => "audio/mp4",
            "ogg" => "audio/ogg",
            "wav" => "audio/wav",
            _ => "application/octet-stream"
        };
    }
}
