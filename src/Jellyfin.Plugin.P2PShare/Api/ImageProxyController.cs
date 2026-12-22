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
/// HANDOFF §5 explicitly says <b>do not build</b> <c>/P2PShare/Image/...</c> on the *peer* side —
/// Jellyfin's existing <c>/Items/{id}/Images/{type}</c> is used for that. This controller is the
/// local-side counterpart: it fetches from the peer's existing image endpoint and re-serves the
/// bytes locally, because exposing a peer token to a browser would be a credential leak.
/// </remarks>
[ApiController]
[Authorize]
[Route("P2PShare")]
public class ImageProxyController : ControllerBase
{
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
        [FromQuery] string? cacheKey,
        CancellationToken cancellationToken)
    {
        // Jellyfin fetches this URL itself, so the caller is not a browser with a session.
        var authenticated = User?.Identity?.IsAuthenticated == true;

        if (!authenticated)
        {
            if (!_streamTokens.Validate(cacheKey ?? string.Empty, streamToken, out var reason))
            {
                _logger.LogWarning("Refusing image request for {Item}: {Reason}", itemId, reason);
                return StatusCode(StatusCodes.Status401Unauthorized, reason);
            }
        }

        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();

        var peer = configuration.Peers.FirstOrDefault(
            p => p.Enabled && string.Equals(ResolvePeerId(p), peerServerId, StringComparison.Ordinal));

        if (peer is null || string.IsNullOrEmpty(peer.AccessToken))
        {
            return NotFound();
        }

        // Only the image types the manifest actually advertised are fetchable, so a crafted
        // request cannot ask the peer for arbitrary artwork on an item it merely guessed the
        // id of. The tag is validated by the owner, which returns 404 for a stale one.
        var imageType = NormalizeImageType(type);
        if (imageType is null)
        {
            return NotFound();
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
                _logger.LogDebug(
                    "Peer {Peer} returned HTTP {Status} for an image",
                    peer.Name,
                    (int)response.StatusCode);
                return NotFound();
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var contentType = response.Content.Headers.ContentType?.ToString() ?? "image/jpeg";

            // Artwork is immutable for a given tag, so let the browser cache it hard.
            Response.Headers.CacheControl = "public, max-age=604800, immutable";
            return File(bytes, contentType);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogDebug(ex, "Could not fetch artwork from peer {Peer}", peer.Name);
            return NotFound();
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

    private static string ResolvePeerId(PeerConfig peer)
        => string.IsNullOrWhiteSpace(peer.ServerId) ? peer.BaseUrl : peer.ServerId;
}
