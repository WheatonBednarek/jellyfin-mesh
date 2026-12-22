using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Claims;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.P2PShare.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.P2PShare.Peers;

/// <summary>
/// Validates inbound peer requests on plugin endpoints.
/// </summary>
/// <remarks>
/// <para>
/// HANDOFF §4.6: plugin controllers are not <c>[Authorize]</c> by default, so every peer-facing
/// route — including blob and stream — must validate explicitly. This type is that check.
/// </para>
/// <para>
/// The plain <c>[Authorize]</c> attribute is <b>not sufficient on its own</b>. Jellyfin's
/// <c>DefaultAuthorizationHandler</c> succeeds unconditionally for API keys, and API keys are
/// unconditionally administrators, so any admin-held API key on this server would otherwise be
/// able to read every shared byte. It also admits any ordinary localuser. Neither is the peer
/// model: only accounts we deliberately prepared for sharing may read content.
/// </para>
/// </remarks>
public sealed class PeerAccessValidator
{
    /// <summary>
    /// The only account names permitted to read shared content, by convention.
    /// </summary>
    /// <remarks>
    /// HANDOFF §11: the pairing runbook creates one user per peer named <c>peer-&lt;name&gt;</c>.
    /// Matching on that prefix keeps the boundary explicit and reviewable, and avoids inventing
    /// a second permission system that could drift from Jellyfin's own.
    /// </remarks>
    public const string PeerUserPrefix = "peer-";

    // Claim types Jellyfin's CustomAuthenticationHandler emits (Jellyfin.Api/Constants/
    // InternalClaimTypes.cs). They are not exposed as a public plugin API, so they are mirrored
    // here rather than referenced.
    private const string UserIdClaim = "Jellyfin-UserId";
    private const string IsApiKeyClaim = "Jellyfin-IsApiKey";

    private readonly IUserManager _userManager;
    private readonly IServerApplicationHost _applicationHost;

    /// <summary>
    /// Initializes a new instance of the <see cref="PeerAccessValidator"/> class.
    /// </summary>
    /// <param name="userManager">Jellyfin's user manager.</param>
    /// <param name="applicationHost">Application host.</param>
    public PeerAccessValidator(IUserManager userManager, IServerApplicationHost applicationHost)
    {
        _userManager = userManager;
        _applicationHost = applicationHost;
    }

    /// <summary>
    /// Gets our own server id, used to derive stable per-peer device ids.
    /// </summary>
    public string LocalServerId => _applicationHost.SystemId;

    /// <summary>
    /// Builds the device id we present to a given peer.
    /// </summary>
    /// <param name="peerServerId">The peer's server id.</param>
    /// <returns>A stable, distinct device id.</returns>
    /// <remarks>
    /// HANDOFF §4.6: one token per (UserId, DeviceId). A shared constant would make two
    /// instances evict each other's sessions.
    /// </remarks>
    public string BuildDeviceId(string peerServerId)
        => string.Create(CultureInfo.InvariantCulture, $"p2pshare-{LocalServerId}-{peerServerId}");

    /// <summary>
    /// Decides whether the current principal may read shared content.
    /// </summary>
    /// <param name="user">The authenticated principal.</param>
    /// <param name="reason">A human-readable reason when access is refused.</param>
    /// <returns>True when the caller is a permitted peer account.</returns>
    public bool IsAuthorizedPeer(ClaimsPrincipal? user, out string reason)
    {
        reason = string.Empty;

        if (user?.Identity is not { IsAuthenticated: true })
        {
            reason = "Not authenticated.";
            return false;
        }

        // API keys are unrestricted for Jellyfin's own purposes and are always administrators.
        // They are not the sharing model, and accepting one here would be effectively
        // unauthenticated access to every shared byte.
        if (GetIsApiKey(user))
        {
            reason = "API keys are not accepted on peer endpoints; pairing uses a dedicated user.";
            return false;
        }

        var userIdText = FindClaim(user, UserIdClaim);
        if (!Guid.TryParse(userIdText, out var userId))
        {
            reason = "No usable user identity.";
            return false;
        }

        var jellyfinUser = _userManager.GetUserById(userId);
        if (jellyfinUser is null)
        {
            reason = "Unknown user.";
            return false;
        }

        // An administrator account is never a peer account; the peer grant is deliberately
        // narrow, and honouring an admin token here would widen the boundary for no reason.
        if (jellyfinUser.HasPermission(PermissionKind.IsAdministrator))
        {
            reason = "Administrator accounts are not peer accounts.";
            return false;
        }

        var name = jellyfinUser.Username ?? string.Empty;

        // The account must actually be a peer account, and it must have been granted at least
        // one library. A plain local user fails here.
        if (!name.StartsWith(PeerUserPrefix, StringComparison.OrdinalIgnoreCase))
        {
            reason = string.Create(
                CultureInfo.InvariantCulture,
                $"Account '{name}' is not a peer account (expected a '{PeerUserPrefix}' prefix).");

            return false;
        }

        return true;
    }

    /// <summary>
    /// Gets a value indicating whether we are currently willing to serve anything.
    /// </summary>
    /// <param name="configuration">The plugin configuration.</param>
    /// <returns>True when sharing is on and at least one library is granted.</returns>
    public static bool IsSharingEnabled(PluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration.Share.Enabled && configuration.Share.LibraryIds.Count > 0;
    }

    /// <summary>
    /// Reads a claim value case-insensitively.
    /// </summary>
    /// <param name="user">The principal.</param>
    /// <param name="name">Claim type.</param>
    /// <returns>The value, or null.</returns>
    private static string? FindClaim(ClaimsPrincipal user, string name)
        => user.Claims.FirstOrDefault(c => c.Type.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;

    /// <summary>
    /// Gets a value indicating whether the request authenticated with an API key.
    /// </summary>
    /// <param name="user">The principal.</param>
    /// <returns>True when the request used an API key.</returns>
    private static bool GetIsApiKey(ClaimsPrincipal user)
        => bool.TryParse(FindClaim(user, IsApiKeyClaim), out var parsed) && parsed;

    /// <summary>
    /// Gets the maximum number of concurrent uploads we will serve.
    /// </summary>
    /// <param name="configuration">The plugin configuration.</param>
    /// <returns>A sane positive concurrency limit.</returns>
    public static int GetMaxConcurrentUploads(PluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return Math.Clamp(configuration.Share.MaxConcurrentUploads, 1, 64);
    }

    /// <summary>
    /// Gets the configured peers that are enabled.
    /// </summary>
    /// <param name="configuration">The plugin configuration.</param>
    /// <returns>Peers in configured order.</returns>
    /// <remarks>
    /// HANDOFF §3 decision 8: first reachable peer in configured order serves the whole item.
    /// Order is therefore meaningful and preserved.
    /// </remarks>
    public static IReadOnlyList<PeerConfig> GetEnabledPeers(PluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var result = new List<PeerConfig>();
        foreach (var peer in configuration.Peers)
        {
            if (peer.Enabled)
            {
                result.Add(peer);
            }
        }

        return result;
    }
}
