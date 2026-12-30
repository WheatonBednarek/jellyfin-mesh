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
    /// design-decisions §3.5: API keys are unconditionally administrators, so this is a *user token*,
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

        // An absolute path passed to new Uri(base, path) drops Jellyfin's reverse-proxy prefix.
        // Join under the validated authority, even for a path beginning with two slashes.
        var root = BuildBaseUri().GetLeftPart(UriPartial.Path).TrimEnd('/');
        return new Uri(root + "/" + relativePath.TrimStart('/'), UriKind.Absolute);
    }

    /// <summary>
    /// Gets the peer's validated base URI.
    /// </summary>
    /// <returns>The base URI.</returns>
    /// <exception cref="InvalidOperationException">The configured base URL is unusable.</exception>
    /// <remarks>
    /// Validates the scheme rather than passing the operator's string straight to
    /// <see cref="Uri"/>. Without an allowlist a BaseUrl of <c>file:///etc/</c> or any other
    /// scheme was accepted, and the authentication POST would then be attempted against it.
    /// The check lives here so every caller — manifest, blob, image and authentication — shares
    /// one decision.
    /// </remarks>
    public Uri BuildBaseUri()
    {
        var baseUrl = Config.BaseUrl.TrimEnd('/');

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException(
                string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"Peer '{Config.Name}' has an unparseable base URL."));
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException(
                string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"Peer '{Config.Name}' uses the unsupported scheme '{uri.Scheme}'; only http and https are allowed."));
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            // Credentials in the URL would be sent as a Basic header to whatever host is named,
            // and would be logged with the URL.
            throw new InvalidOperationException(
                string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"Peer '{Config.Name}' embeds credentials in its base URL; use the username and password fields instead."));
        }

        return uri;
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
