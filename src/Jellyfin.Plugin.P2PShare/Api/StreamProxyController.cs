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
/// HANDOFF §4.2: the in-progress file is <b>never</b> exposed as <c>Protocol.File</c>. This
/// endpoint resolves not-yet-downloaded ranges by fetching them from the owning peer, so the
/// client sees a stable, seekable byte stream even while the download is still running.
/// </para>
/// <para>
/// HANDOFF §4.3: ffmpeg fetches this URL directly for a transcode, issuing its own non-linear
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
    private readonly PluginConfiguration _configuration;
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
        _configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();
    }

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

        // A transcoder (ffmpeg) fetches this URL itself, with no session, so it cannot satisfy
        // [Authorize]. It carries a single-item token instead (see StreamTokenService). A normal
        // authenticated user still works through the attribute.
        var authenticated = User?.Identity?.IsAuthenticated == true;

        if (!authenticated)
        {
            if (!_streamTokens.Validate(cacheKey, streamToken, out var reason))
            {
                _logger.LogWarning("Refusing stream request for {Key}: {Reason}", cacheKey, reason);
                return StatusCode(StatusCodes.Status401Unauthorized, reason);
            }
        }

        var stored = _manifestCache.GetItem(cacheKey);

        // A completed cache file must keep working even if the peer never returns
        // (HANDOFF §6.2: stale, not deleted). So resolve a local copy first.
        var record = await _cacheStore.GetRecordAsync(cacheKey).ConfigureAwait(false);
        var localPath = ResolveLocalPath(record, cacheKey);

        if (localPath is not null && record?.State == CacheEntryState.Complete)
        {
            // Complete file: let ASP.NET do the range maths. This is the only case where
            // PhysicalFileResult is correct, because the length is now stable.
            var contentType = ResolveContentType(stored?.Item.Container);
            return new PhysicalFileResult(localPath, contentType) { EnableRangeProcessing = true };
        }

        if (stored is null)
        {
            if (localPath is not null)
            {
                // We have bytes but no catalogue entry: the peer is gone. Serve what we have.
                return new PhysicalFileResult(localPath, "application/octet-stream")
                {
                    EnableRangeProcessing = true
                };
            }

            return NotFound("Unknown cache key. No peer advertises this item and no local copy exists.");
        }

        var peer = _configuration.Peers.FirstOrDefault(
            p => p.Enabled && string.Equals(ResolvePeerId(p), stored.PeerServerId, StringComparison.Ordinal));

        if (peer is null)
        {
            return NotFound("The peer that owns this item is no longer configured.");
        }

        var (offset, length) = ParseRange(Request.Headers[HeaderNames.Range], stored.Item.SizeBytes);

        RangeStream range;
        try
        {
            // Fail fast and clearly when a peer is unreachable, rather than hanging the player
            // (HANDOFF §8).
            range = await _coordinator
                .OpenRangeAsync(_configuration, peer, stored.Item, offset, length, cancellationToken)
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

        var total = range.TotalBytes > 0 ? range.TotalBytes : stored.Item.SizeBytes;
        var contentTypeResolved = ResolveContentType(stored.Item.Container);

        if (length is null && offset == 0)
        {
            // Whole-file request. If the size is known we can still advertise it; otherwise we
            // deliberately omit Content-Length and rely on chunked transfer, which is legal for
            // HTTP/1.1 and is what a growing file must do.
            if (total > 0)
            {
                Response.Headers[HeaderNames.AcceptRanges] = "bytes";
                Response.ContentLength = total;
            }
            else
            {
                Response.Headers[HeaderNames.AcceptRanges] = "bytes";
            }

            // No explicit range: expose the whole remaining entity. When the total is known the
            // wrapper pins Content-Length to it; when it is not, the stream length stays unknown and
            // ASP.NET falls back to chunked transfer, which is correct for a growing file.
            var wholeStream = total > 0
                ? new LengthLimitedStream(range.Stream, total - offset)
                : range.Stream;

            return new FileStreamResult(wholeStream, contentTypeResolved);
        }

        // Partial content. Emit explicit, truthful headers: Jellyfin relays these verbatim and
        // a lying Content-Range breaks seeking.
        var end = length is { } len && len > 0
            ? offset + len - 1
            : (total > 0 ? total - 1 : offset);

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
    /// Parses a single-range <c>Range</c> header.
    /// </summary>
    /// <param name="header">The raw header value.</param>
    /// <param name="totalSize">Known total size, or 0/-1 when unknown.</param>
    /// <returns>The resolved offset and length; a null length means "to the end".</returns>
    /// <remarks>
    /// Only a single range is honoured. Multi-range requests would require a multipart response,
    /// and neither Jellyfin's relay nor ffmpeg needs them (HANDOFF §6.1: linear playback).
    /// Exposed as internal so the range semantics can be unit-tested directly — a bug here is a
    /// broken seek, which is the single most user-visible failure this plugin can have.
    /// </remarks>
    internal static (long Offset, long? Length) ParseRange(string? header, long totalSize)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return (0, null);
        }

        var value = header.Trim();

        // A multi-range request is answered with the whole entity, which is explicitly allowed.
        if (!value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)
            || value.Contains(',', StringComparison.Ordinal))
        {
            return (0, null);
        }

        var spec = value["bytes=".Length..].Trim();
        var dash = spec.IndexOf('-', StringComparison.Ordinal);
        if (dash < 0)
        {
            return (0, null);
        }

        var startText = spec[..dash].Trim();
        var endText = spec[(dash + 1)..].Trim();

        // Suffix form: "bytes=-N" means the final N bytes.
        if (startText.Length == 0)
        {
            if (!long.TryParse(endText, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix)
                || suffix <= 0 || totalSize <= 0)
            {
                return (0, null);
            }

            var start = Math.Max(0, totalSize - suffix);
            return (start, totalSize - start);
        }

        if (!long.TryParse(startText, NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
        {
            return (0, null);
        }

        if (endText.Length == 0)
        {
            return (offset, null);
        }

        if (!long.TryParse(endText, NumberStyles.None, CultureInfo.InvariantCulture, out var end))
        {
            return (offset, null);
        }

        if (end < offset)
        {
            return (offset, null);
        }

        return (offset, end - offset + 1);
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

    private static string ResolvePeerId(Configuration.PeerConfig peer)
        => string.IsNullOrWhiteSpace(peer.ServerId) ? peer.BaseUrl : peer.ServerId;
}
