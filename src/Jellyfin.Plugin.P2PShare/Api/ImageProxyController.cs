using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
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
    private readonly ILogger<ImageProxyController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ImageProxyController"/> class.
    /// </summary>
    /// <param name="clientFactory">Peer client factory.</param>
    /// <param name="logger">Logger.</param>
    public ImageProxyController(PeerClientFactory clientFactory, ILogger<ImageProxyController> logger)
    {
        _clientFactory = clientFactory;
        _logger = logger;
    }

    /// <summary>
    /// Fetches a peer item's primary image and re-serves it.
    /// </summary>
    /// <param name="peerServerId">Peer server id.</param>
    /// <param name="itemId">The peer's item id.</param>
    /// <param name="tag">The image tag, forwarded for cache validation.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The image bytes, or 404.</returns>
    [HttpGet("Image/{peerServerId}/{itemId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetImage(
        string peerServerId,
        string itemId,
        [FromQuery] string? tag,
        CancellationToken cancellationToken)
    {
        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();

        var peer = configuration.Peers.FirstOrDefault(
            p => p.Enabled && string.Equals(ResolvePeerId(p), peerServerId, StringComparison.Ordinal));

        if (peer is null || string.IsNullOrEmpty(peer.AccessToken))
        {
            return NotFound();
        }

        var client = _clientFactory.GetClient(peer);
        var path = string.Create(
            CultureInfo.InvariantCulture,
            $"/Items/{Uri.EscapeDataString(itemId)}/Images/Primary");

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

    private static string ResolvePeerId(PeerConfig peer)
        => string.IsNullOrWhiteSpace(peer.ServerId) ? peer.BaseUrl : peer.ServerId;
}
