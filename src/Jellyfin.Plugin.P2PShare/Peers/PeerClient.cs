using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;

namespace Jellyfin.Plugin.P2PShare.Peers;

/// <summary>
/// A typed HTTP client for one peer instance.
/// </summary>
public sealed class PeerClient : IDisposable
{
    private readonly HttpClient _http;

    /// <summary>
    /// Initializes a new instance of the <see cref="PeerClient"/> class.
    /// </summary>
    /// <param name="config">The peer configuration.</param>
    /// <param name="http">The underlying HTTP client.</param>
    public PeerClient(PeerConfig config, HttpClient http)
    {
        Config = config;
        _http = http;
    }

    /// <summary>
    /// Gets the peer configuration.
    /// </summary>
    public PeerConfig Config { get; }

    /// <summary>
    /// Gets the underlying client, for callers that need to issue custom requests.
    /// </summary>
    public HttpClient Http => _http;

    /// <summary>
    /// Gets the peer's API key header value.
    /// </summary>
    /// <remarks>
    /// HANDOFF §4.6: API keys are unconditionally administrators, so this is a *user token*,
    /// never an API key.
    /// </remarks>
    public string? AccessToken => string.IsNullOrEmpty(Config.AccessToken) ? null : Config.AccessToken;

    /// <summary>
    /// Builds an absolute URL on the peer.
    /// </summary>
    /// <param name="relativePath">Path beginning with a slash.</param>
    /// <returns>The absolute URI.</returns>
    public Uri BuildUri(string relativePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(relativePath);

        var baseUrl = Config.BaseUrl.TrimEnd('/');
        return new Uri(string.Concat(baseUrl, relativePath), UriKind.Absolute);
    }

    /// <summary>
    /// Gets a value indicating whether the peer is configured well enough to call.
    /// </summary>
    public bool IsUsable =>
        Config.Enabled
        && !string.IsNullOrWhiteSpace(Config.BaseUrl)
        && !string.IsNullOrWhiteSpace(Config.AccessToken);

    /// <inheritdoc />
    public void Dispose() => _http.Dispose();
}
