using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Peers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Manifest;

/// <summary>
/// Pulls manifests from peers.
/// </summary>
/// <remarks>
/// design-decisions §10: an unreachable peer must not fail the run. Each peer is attempted
/// independently and failures are recorded rather than thrown.
/// </remarks>
public sealed class ManifestService
{
    /// <summary>
    /// Options for reading a peer's manifest.
    /// </summary>
    /// <remarks>
    /// Web defaults give case-insensitive property matching, which is load-bearing: Jellyfin's
    /// serializer emits PascalCase and a case-sensitive read drops the entire metadata payload.
    /// </remarks>
    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions =
        new(System.Text.Json.JsonSerializerDefaults.Web);

    // A scheduled and a dashboard sync can overlap. Concurrent logins on the same
    // Jellyfin device invalidate each other's tokens.
    private readonly SemaphoreSlim _sync = new(1, 1);
    private readonly PeerAuthenticator _authenticator;
    private readonly PeerClientFactory _clientFactory;
    private readonly ManifestCache _cache;
    private readonly ILogger<ManifestService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ManifestService"/> class.
    /// </summary>
    /// <param name="authenticator">Peer authenticator.</param>
    /// <param name="clientFactory">Peer client factory.</param>
    /// <param name="cache">Manifest cache.</param>
    /// <param name="logger">Logger.</param>
    public ManifestService(
        PeerAuthenticator authenticator,
        PeerClientFactory clientFactory,
        ManifestCache cache,
        ILogger<ManifestService> logger)
    {
        _authenticator = authenticator;
        _clientFactory = clientFactory;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>
    /// Pulls and stores the manifest for every enabled peer.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="progress">Progress sink, 0-100.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of peers successfully synced.</returns>
    public async Task<int> SyncAllAsync(
        PluginConfiguration configuration,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var peers = PeerAccessValidator.GetEnabledPeers(configuration);
        if (peers.Count == 0)
        {
            progress?.Report(100);
            return 0;
        }

        var succeeded = 0;
        for (var i = 0; i < peers.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var peer = peers[i];
            try
            {
                if (await SyncPeerAsync(peer, cancellationToken).ConfigureAwait(false))
                {
                    succeeded++;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Never let one peer break the run.
                _logger.LogWarning(ex, "Manifest sync failed for peer {Peer}", Describe(peer));
                await _cache.MarkUnreachableAsync(peer.ResolvePeerId(), ex.Message).ConfigureAwait(false);
            }

            progress?.Report((i + 1) * 100.0 / peers.Count);
        }

        return succeeded;
    }

    /// <summary>
    /// Pulls the manifest from a single peer.
    /// </summary>
    /// <param name="peer">The peer.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True on success.</returns>
    public async Task<bool> SyncPeerAsync(PeerConfig peer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(peer);

        await _sync.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The streaming client has no body timeout. Catalogue and login requests
            // need one so a stalled peer cannot indefinitely block everyone else.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            return await PullAsync(peer, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await _cache.MarkUnreachableAsync(peer.ResolvePeerId(), "sync timed out").ConfigureAwait(false);
            return false;
        }
        finally
        {
            _sync.Release();
        }
    }

    private async Task<bool> PullAsync(PeerConfig peer, CancellationToken cancellationToken)
    {
        var peerId = peer.ResolvePeerId();

        if (string.IsNullOrWhiteSpace(peer.BaseUrl))
        {
            _logger.LogWarning("Peer {Peer} has no base URL configured", Describe(peer));
            await _cache.MarkUnreachableAsync(peerId, "no base URL configured").ConfigureAwait(false);
            return false;
        }

        // Tokens never expire, so only authenticate when we have none (design-decisions §3.5).
        if (string.IsNullOrEmpty(peer.AccessToken))
        {
            if (!await _authenticator.AuthenticateAsync(peer, cancellationToken).ConfigureAwait(false))
            {
                await _cache.MarkUnreachableAsync(peerId, "authentication failed").ConfigureAwait(false);
                return false;
            }
        }

        peerId = peer.ResolvePeerId();
        var client = _clientFactory.GetClient(peer);
        using var request = new HttpRequestMessage(HttpMethod.Get, client.BuildUri("/P2PShare/Manifest"));
        ApplyAuth(request, peer);

        // Cheap change detection, which the code has always advertised but never performed: the
        // peer sets an ETag on this route, so send it back and let the peer answer 304. Without
        // this every sync downloaded, re-serialized and re-wrote the entire catalogue even when
        // nothing had changed.
        var storedEtag = _cache.GetStoredEtag(peerId);
        if (!string.IsNullOrEmpty(storedEtag))
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", storedEtag);
        }

        using var response = await client.Http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            if (string.IsNullOrEmpty(storedEtag))
            {
                await _cache.MarkUnreachableAsync(peerId, "unexpected HTTP 304").ConfigureAwait(false);
                return false;
            }

            PeerSavePolicy.Observe(peer, response, _logger);
            // Unchanged: refresh the liveness row so the peer is not reported as unreachable just
            // because it had nothing new to say.
            _logger.LogDebug("Peer {Peer} manifest is unchanged", Describe(peer));
            await _cache.MarkReachableAsync(peerId).ConfigureAwait(false);
            return true;
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            // The token was revoked out of band. Re-authenticate once and retry.
            _logger.LogInformation("Peer {Peer} rejected our token; re-authenticating", Describe(peer));
            peer.AccessToken = string.Empty;

            if (!await _authenticator.AuthenticateAsync(peer, cancellationToken).ConfigureAwait(false))
            {
                await _cache.MarkUnreachableAsync(peerId, "re-authentication failed").ConfigureAwait(false);
                return false;
            }

            using var retry = new HttpRequestMessage(HttpMethod.Get, client.BuildUri("/P2PShare/Manifest"));
            ApplyAuth(retry, peer);

            using var retryResponse = await client.Http
                .SendAsync(retry, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            return await HandleManifestResponseAsync(peer, peer.ResolvePeerId(), retryResponse, cancellationToken)
                .ConfigureAwait(false);
        }

        return await HandleManifestResponseAsync(peer, peerId, response, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<bool> HandleManifestResponseAsync(
        PeerConfig peer,
        string peerId,
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                PeerSavePolicy.Observe(peer, response, _logger);
            var message = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"HTTP {(int)response.StatusCode}");
            _logger.LogWarning("Peer {Peer} manifest request failed: {Message}", Describe(peer), message);
            await _cache.MarkUnreachableAsync(peerId, message).ConfigureAwait(false);
            return false;
        }

        // JsonOptions is REQUIRED here, not cosmetic.
        //
        // Without it, ReadFromJsonAsync uses JsonSerializerDefaults.General, whose property
        // matching is case-SENSITIVE. A peer serializes with PascalCase ("Overview",
        // "ImageTags"), so a case-sensitive read silently binds nothing and every field that is
        // not an exact name match — the whole metadata payload — is dropped without an error.
        // Web defaults are case-insensitive, which is what makes a peer's payload bind.
        var document = await response.Content
            .ReadFromJsonAsync<ManifestDocument>(JsonOptions, cancellationToken)
            .ConfigureAwait(false);

        if (document is null)
        {
            await _cache.MarkUnreachableAsync(peerId, "empty manifest").ConfigureAwait(false);
            return false;
        }

        PeerSavePolicy.Observe(peer, response, _logger);
        await _cache.ReplacePeerManifestAsync(peerId, document, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static void ApplyAuth(HttpRequestMessage request, PeerConfig peer)
    {
        if (!string.IsNullOrEmpty(peer.AccessToken))
        {
            // A user token, never an API key (design-decisions §3.5).
            request.Headers.TryAddWithoutValidation("Authorization", "MediaBrowser Token=\"" + peer.AccessToken + "\"");
        }
    }

    private static string Describe(PeerConfig peer)
        => string.IsNullOrWhiteSpace(peer.Name) ? peer.BaseUrl : peer.Name;
}
