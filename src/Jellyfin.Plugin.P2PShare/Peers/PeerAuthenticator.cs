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
/// design-decisions §3.5 / §11: auth is a dedicated non-admin Jellyfin user account per peer, via
/// <c>POST /Users/AuthenticateByName</c>. Tokens never expire, so a successful exchange is
/// cached in <c>peers.json</c> and reused indefinitely.
/// </remarks>
public sealed class PeerAuthenticator
{
    private readonly ILogger<PeerAuthenticator> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly PeerAccessValidator _validator;

    /// <summary>
    /// Initializes a new instance of the <see cref="PeerAuthenticator"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    /// <param name="httpClientFactory">HTTP client factory.</param>
    /// <param name="validator">Supplies the stable, distinct per-peer device id.</param>
    public PeerAuthenticator(
        ILogger<PeerAuthenticator> logger,
        IHttpClientFactory httpClientFactory,
        PeerAccessValidator validator)
    {
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _validator = validator;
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

        // Derive the device id when it is not set, rather than refusing to authenticate.
        //
        // design-decisions §3.5 requires a STABLE, DISTINCT device id per peer relationship: Jellyfin issues
        // one token per (UserId, DeviceId), so a shared constant makes two instances evict each
        // other's sessions. PeerAccessValidator.BuildDeviceId already produces exactly the right
        // value — p2pshare-<ourServerId>-<peerServerId> — but nothing ever called it, and the
        // configuration page has no field to type one into. The result was that a fully configured
        // peer could never authenticate: sync ran, logged "has no DeviceId; refusing to
        // authenticate", and completed having done nothing.
        //
        // Deriving here rather than in the caller means it holds for every path that authenticates,
        // and an existing installation heals itself on the next sync without editing XML by hand.
        if (string.IsNullOrWhiteSpace(config.DeviceId))
        {
            config.DeviceId = _validator.BuildDeviceId(ResolvePeerIdentity(config));
            _logger.LogInformation(
                "Peer {Peer} had no DeviceId; derived {DeviceId}",
                Describe(config),
                config.DeviceId);
        }

        // Route through PeerClient so the scheme allowlist applies before credentials are sent.
        using var client = new PeerClient(config, _httpClientFactory.CreateClient(PeerClientFactory.HttpClientName));

        Uri authenticateUri;
        try
        {
            authenticateUri = client.BuildUri("/Users/AuthenticateByName");
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Peer {Peer} has an unusable base URL", Describe(config));
            return false;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, authenticateUri)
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
            using var response = await client.Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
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

            // Jellyfin returns its stable identity on login. A manual ID remains authoritative.
            // Never let one peer claim another configured peer's manifest or credentials.
            if (string.IsNullOrWhiteSpace(config.ServerId)
                && Guid.TryParseExact(payload?.ServerId, "N", out var serverId))
            {
                var id = serverId.ToString("N");
                if (Plugin.Instance?.Configuration.Peers.Any(other => !ReferenceEquals(other, config)
                    && string.Equals(other.ServerId, id, StringComparison.OrdinalIgnoreCase)) == true)
                {
                    _logger.LogWarning("This peer server is already configured");
                    return false;
                }

                config.ServerId = id;
            }

            config.AccessToken = token;
            _logger.LogInformation("Authenticated to peer {Peer}", Describe(config));

            // Persist the token (and any derived device id) so a restart reuses them instead of
            // authenticating again. Tokens never expire, so this is the difference between one
            // exchange per peer and one per peer per restart.
            _logger.TryPersistPeerCredentials();

            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            // A peer being unreachable must not fail the whole run (design-decisions §10).
            _logger.LogWarning(ex, "Could not reach peer {Peer} for authentication", Describe(config));
            return false;
        }
    }

    private static string Describe(PeerConfig config)
        => string.IsNullOrWhiteSpace(config.Name) ? config.BaseUrl : config.Name;

    /// <summary>
    /// Gets the identity to key a derived device id on.
    /// </summary>
    /// <param name="config">The peer configuration.</param>
    /// <returns>The peer's server id, or its base URL when the id is not set.</returns>
    /// <remarks>
    /// The server id is preferred because it survives the peer moving host or port; the URL is a
    /// fallback for an unconfigured entry. Either way the value must be STABLE across restarts —
    /// a device id that changes per run would abandon the previous token and re-authenticate every
    /// time, which is exactly the churn the stable id exists to avoid.
    /// </remarks>
    private static string ResolvePeerIdentity(PeerConfig config)
        => string.IsNullOrWhiteSpace(config.ServerId) ? config.BaseUrl : config.ServerId;

    private sealed class AuthResult
    {
        public string? ServerId { get; set; }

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
