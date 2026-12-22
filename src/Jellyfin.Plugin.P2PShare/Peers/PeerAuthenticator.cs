using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Peers;

/// <summary>
/// Authenticates against peers and caches the resulting tokens.
/// </summary>
/// <remarks>
/// HANDOFF §4.6 / §11: auth is a dedicated non-admin Jellyfin user account per peer, via
/// <c>POST /Users/AuthenticateByName</c>. Tokens never expire, so a successful exchange is
/// cached in <c>peers.json</c> and reused indefinitely.
/// </remarks>
public sealed class PeerAuthenticator
{
    private readonly ILogger<PeerAuthenticator> _logger;
    private readonly IHttpClientFactory _httpClientFactory;

    /// <summary>
    /// Initializes a new instance of the <see cref="PeerAuthenticator"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    /// <param name="httpClientFactory">HTTP client factory.</param>
    public PeerAuthenticator(ILogger<PeerAuthenticator> logger, IHttpClientFactory httpClientFactory)
    {
        _logger = logger;
        _httpClientFactory = httpClientFactory;
    }

    /// <summary>
    /// Authenticates against a peer, storing the resulting token on <paramref name="config"/>.
    /// </summary>
    /// <param name="config">Peer to authenticate to. Updated in place on success.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when a usable token is present afterwards.</returns>
    public async Task<bool> AuthenticateAsync(PeerConfig config, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(config.BaseUrl)
            || string.IsNullOrWhiteSpace(config.Username)
            || string.IsNullOrWhiteSpace(config.Password))
        {
            _logger.LogWarning("Peer {Peer} is missing base URL or credentials", Describe(config));
            return false;
        }

        // A shared constant DeviceId makes peers evict each other's sessions (HANDOFF §4.6).
        if (string.IsNullOrWhiteSpace(config.DeviceId))
        {
            _logger.LogWarning("Peer {Peer} has no DeviceId; refusing to authenticate", Describe(config));
            return false;
        }

        var http = _httpClientFactory.CreateClient(PeerClientFactory.HttpClientName);

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri(config.BaseUrl.TrimEnd('/') + "/Users/AuthenticateByName", UriKind.Absolute))
        {
            Content = JsonContent.Create(new
            {
                Username = config.Username,
                Pw = config.Password
            })
        };

        // Jellyfin requires the authorization header to name the client and device even for
        // the unauthenticated login call.
        request.Headers.TryAddWithoutValidation(
            "Authorization",
            string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"MediaBrowser Client=\"P2PShare\", Device=\"P2PShare\", DeviceId=\"{config.DeviceId}\", Version=\"0.1.0\""));

        try
        {
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Authentication to peer {Peer} failed: HTTP {Status}",
                    Describe(config),
                    (int)response.StatusCode);
                return false;
            }

            var payload = await response.Content
                .ReadFromJsonAsync<AuthResult>(JsonOptions, cancellationToken)
                .ConfigureAwait(false);

            var token = payload?.AccessToken;
            if (string.IsNullOrEmpty(token))
            {
                _logger.LogWarning("Peer {Peer} returned no access token", Describe(config));
                return false;
            }

            config.AccessToken = token;
            _logger.LogInformation("Authenticated to peer {Peer}", Describe(config));
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            // A peer being unreachable must not fail the whole run (HANDOFF §12).
            _logger.LogWarning(ex, "Could not reach peer {Peer} for authentication", Describe(config));
            return false;
        }
    }

    private static string Describe(PeerConfig config)
        => string.IsNullOrWhiteSpace(config.Name) ? config.BaseUrl : config.Name;

    private sealed class AuthResult
    {
        public string? AccessToken { get; set; }

        public UserDto? User { get; set; }
    }

    private sealed class UserDto
    {
        /// <summary>
        /// Gets or sets the user id.
        /// </summary>
        /// <remarks>
        /// Held as a string, not a Guid: Jellyfin serialises ids in the 32-character "N" form
        /// (no dashes), which System.Text.Json refuses to convert to Guid and throws on —
        /// "The JSON value could not be converted to System.Guid. Path: $.User.Id". Verified in
        /// the container.
        /// </remarks>
        public string? Id { get; set; }

        public string? Name { get; set; }
    }

    /// <summary>
    /// JSON options for peer responses.
    /// </summary>
    /// <remarks>
    /// Web defaults give case-insensitive matching, which matters because Jellyfin's own casing
    /// is not guaranteed to match these property names.
    /// </remarks>
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}
