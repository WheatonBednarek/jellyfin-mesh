using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Peers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Api;

/// <summary>
/// Proxies artwork from peers so the browser never needs peer credentials.
/// </summary>
/// <remarks>
/// design-decisions §4 explicitly says <b>do not build</b> <c>/P2PShare/Image/...</c> on the *peer* side —
/// Jellyfin's existing <c>/Items/{id}/Images/{type}</c> is used for that. This controller is the
/// local-side counterpart: it fetches from the peer's existing image endpoint and re-serves the
/// bytes locally, because exposing a peer token to a browser would be a credential leak.
/// </remarks>
[ApiController]
[Authorize]
[Route("P2PShare")]
public class ImageProxyController : ControllerBase
{
    /// <summary>
    /// Largest artwork payload accepted from a peer.
    /// </summary>
    /// <remarks>
    /// Artwork is small. The previous code buffered whatever the peer returned into a single
    /// <c>byte[]</c> with no cap, so a malicious or broken peer could drive the server into an
    /// <c>OutOfMemoryException</c> by answering an image request with a multi-gigabyte body.
    /// </remarks>
    private const long MaxImageBytes = 32L * 1024 * 1024;

    private readonly PeerClientFactory _clientFactory;
    private readonly StreamTokenService _streamTokens;
    private readonly ILogger<ImageProxyController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ImageProxyController"/> class.
    /// </summary>
    /// <param name="clientFactory">Peer client factory.</param>
    /// <param name="streamTokens">Validates the token used when Jellyfin fetches the image itself.</param>
    /// <param name="logger">Logger.</param>
    public ImageProxyController(
        PeerClientFactory clientFactory,
        StreamTokenService streamTokens,
        ILogger<ImageProxyController> logger)
    {
        _clientFactory = clientFactory;
        _streamTokens = streamTokens;
        _logger = logger;
    }

    /// <summary>
    /// Fetches a peer item's primary image and re-serves it.
    /// </summary>
    /// <param name="peerServerId">Peer server id.</param>
    /// <param name="itemId">The peer's item id.</param>
    /// <param name="type">The image type: Primary, Backdrop, Thumb, Logo, Banner, Art, Disc.</param>
    /// <param name="tag">The image tag, forwarded for cache validation.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The image bytes, or 404.</returns>
    // [AllowAnonymous] overrides the class-level [Authorize] for the same reason the stream route
    // does: Jellyfin fetches a remote image server-side via
    // ILibraryManager.ConvertImageToLocal (ImageController.cs:1894), with no user session, so it
    // cannot satisfy [Authorize] and the image request fails with 401. The action enforces its own
    // check instead — an authenticated user, or a valid token bound to the item being requested.
    [AllowAnonymous]
    [HttpGet("Image/{peerServerId}/{itemId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetImage(
        string peerServerId,
        string itemId,
        [FromQuery] string? type,
        [FromQuery] string? tag,
        [FromQuery] string? streamToken,
        CancellationToken cancellationToken)
    {
        // Only the image types the manifest actually advertised are fetchable, so a crafted
        // request cannot ask the peer for arbitrary artwork on an item it merely guessed the id of.
        var imageType = NormalizeImageType(type);
        if (imageType is null)
        {
            return NotFound();
        }

        // Jellyfin fetches this URL itself, so the caller is not a browser with a session.
        var authenticated = User?.Identity?.IsAuthenticated == true;

        if (!authenticated || Plugin.Instance?.Configuration.EnableNativeLibraries == true)
        {
            // The token must authorise the resource ACTUALLY fetched: this peer, this item, this
            // image type. Validating it against a caller-supplied cacheKey query parameter proved
            // nothing — the caller chose both the key and the token, and the values used to build
            // the upstream URL were never covered. Any leaked image URL therefore became a bearer
            // credential for arbitrary artwork enumeration within the granted library.
            if (!_streamTokens.ValidateImage(peerServerId, itemId, imageType, tag, streamToken, out var reason))
            {
                // Debug for the same reason as the stream route: reachable without credentials.
                _logger.LogDebug("Refusing image request for {Item}: {Reason}", itemId, reason);

                // A flat body: echoing the validator's reason told an unauthenticated prober
                // whether a token was genuine-but-mismatched, expired, or forged.
                return StatusCode(StatusCodes.Status401Unauthorized, "Not authorized.");
            }
        }

        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();

        var peer = configuration.Peers.FirstOrDefault(
            p => p.Enabled && string.Equals(p.ResolvePeerId(), peerServerId, StringComparison.Ordinal));

        if (peer is null || string.IsNullOrEmpty(peer.AccessToken))
        {
            // A peer we cannot authenticate to is a server-side fault, not a missing image;
            // reporting 404 made "artwork is gone" indistinguishable from "peer is misconfigured".
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "The peer is not available.");
        }

        var client = _clientFactory.GetClient(peer);
        var path = string.Create(
            CultureInfo.InvariantCulture,
            $"/Items/{Uri.EscapeDataString(itemId)}/Images/{imageType}");

        if (!string.IsNullOrEmpty(tag))
        {
            path = string.Concat(path, "?tag=", Uri.EscapeDataString(tag));
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, client.BuildUri(path));
        request.Headers.TryAddWithoutValidation(
            "Authorization",
            string.Concat("MediaBrowser Token=\"", peer.AccessToken, "\""));

        try
        {
            using var response = await client.Http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return NotFound();
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Peer {Peer} returned HTTP {Status} for an image",
                    peer.Name,
                    (int)response.StatusCode);
                return StatusCode(StatusCodes.Status502BadGateway, "The peer could not supply this image.");
            }

            // Refuse an oversized body before allocating for it.
            if (response.Content.Headers.ContentLength is { } declared && declared > MaxImageBytes)
            {
                _logger.LogWarning(
                    "Peer {Peer} advertised a {Bytes}-byte image, over the {Limit}-byte cap",
                    peer.Name,
                    declared,
                    MaxImageBytes);
                return StatusCode(StatusCodes.Status502BadGateway, "The peer supplied an oversized image.");
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);

            // Content-Length can lie or be absent, so re-check what actually arrived.
            if (bytes.Length > MaxImageBytes)
            {
                _logger.LogWarning(
                    "Peer {Peer} sent a {Bytes}-byte image, over the {Limit}-byte cap",
                    peer.Name,
                    bytes.LongLength,
                    MaxImageBytes);
                return StatusCode(StatusCodes.Status502BadGateway, "The peer supplied an oversized image.");
            }

            var contentType = response.Content.Headers.ContentType?.ToString() ?? "image/jpeg";

            // Artwork is immutable for a given tag, so let the browser cache it hard.
            Response.Headers.CacheControl = "public, max-age=604800, immutable";
            return File(bytes, contentType);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The client went away. Never disguise a disconnect as a missing image.
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Could not fetch artwork from peer {Peer}", peer.Name);
            return StatusCode(StatusCodes.Status502BadGateway, "The peer could not be reached.");
        }
    }

    /// <summary>
    /// Validates and canonicalises an image type from the query string.
    /// </summary>
    /// <param name="type">The requested type, or null for the default.</param>
    /// <returns>The canonical type name, or null when it is not one we serve.</returns>
    private static string? NormalizeImageType(string? type)
    {
        if (string.IsNullOrWhiteSpace(type))
        {
            return "Primary";
        }

        // An allowlist rather than a passthrough: the value is interpolated into an upstream URL.
        return type.ToLowerInvariant() switch
        {
            "primary" => "Primary",
            "backdrop" => "Backdrop",
            "thumb" => "Thumb",
            "logo" => "Logo",
            "banner" => "Banner",
            "art" => "Art",
            "disc" => "Disc",
            _ => null
        };
    }
}
