using System;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Peers;

/// <summary>
/// Creates and caches one <see cref="PeerClient"/> per configured peer.
/// </summary>
public sealed class PeerClientFactory : IDisposable
{
    /// <summary>
    /// The named HTTP client used for all peer traffic.
    /// </summary>
    public const string HttpClientName = "P2PSharePeer";

    private readonly ConcurrentDictionary<string, PeerClient> _clients = new(StringComparer.Ordinal);
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<PeerClientFactory> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PeerClientFactory"/> class.
    /// </summary>
    /// <param name="httpClientFactory">HTTP client factory.</param>
    /// <param name="logger">Logger.</param>
    public PeerClientFactory(IHttpClientFactory httpClientFactory, ILogger<PeerClientFactory> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>
    /// Gets a client for a peer, creating it on first use.
    /// </summary>
    /// <param name="config">Peer configuration.</param>
    /// <returns>A client bound to that peer.</returns>
    public PeerClient GetClient(PeerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var key = string.IsNullOrWhiteSpace(config.ServerId) ? config.BaseUrl : config.ServerId;
        var client = _clients.GetOrAdd(
            key,
            _ =>
            {
                // No automatic redirect following: a peer that 302s to an external host would
                // silently receive our bearer token.
                var http = _httpClientFactory.CreateClient(HttpClientName);
                return new PeerClient(config, http);
            });

        // A cached client holds a reference to the PeerConfig it was built from. Jellyfin replaces
        // the whole configuration object on save (BasePluginOfT.cs:163-172), so after the operator
        // edits a peer — a new address, a rotated token — the cached client would keep sending
        // requests to the OLD base URL with the OLD credentials. Rebuild when the binding has
        // moved on.
        if (!ReferenceEquals(client.Config, config))
        {
            _clients.TryUpdate(key, new PeerClient(config, _httpClientFactory.CreateClient(HttpClientName)), client);

            if (_clients.TryGetValue(key, out var refreshed) && !ReferenceEquals(refreshed, client))
            {
                client.Dispose();
                return refreshed;
            }
        }

        return client;
    }

    /// <summary>
    /// Drops a cached client so configuration changes take effect.
    /// </summary>
    /// <param name="serverId">Peer server id.</param>
    /// <remarks>
    /// Kept for callers that know a peer's identity changed out of band. Ordinary configuration
    /// edits are handled automatically by <see cref="GetClient"/>, which detects that the peer
    /// object it was handed is no longer the one the cached client was built from.
    /// </remarks>
    public void Invalidate(string serverId)
    {
        if (_clients.TryRemove(serverId, out var client))
        {
            client.Dispose();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var client in _clients.Values)
        {
            client.Dispose();
        }

        _clients.Clear();
    }
}
