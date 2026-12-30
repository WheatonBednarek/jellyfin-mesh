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
/// design-decisions §3.5: plugin controllers are not <c>[Authorize]</c> by default, so every peer-facing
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
    /// design-decisions §9: the pairing runbook creates one user per peer named <c>peer-&lt;name&gt;</c>.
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
    /// design-decisions §3.5: one token per (UserId, DeviceId). A shared constant would make two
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
        => IsAuthorizedPeer(user, null, out reason);

    /// <summary>
    /// Decides whether the current principal may read the shared libraries.
    /// </summary>
    /// <param name="user">The authenticated principal.</param>
    /// <param name="configuration">Plugin configuration, used to verify the library grant.</param>
    /// <param name="reason">A human-readable reason when access is refused.</param>
    /// <returns>True when the caller is a permitted peer account.</returns>
    /// <remarks>
    /// When <paramref name="configuration"/> is supplied, the account's Jellyfin library grant is
    /// verified against the libraries the plugin actually shares. Without it the check degrades to
    /// the naming convention alone, which is a *label*, not a permission: any ordinary local user
    /// called <c>peer-something</c> would otherwise read every shared byte.
    /// </remarks>
    public bool IsAuthorizedPeer(ClaimsPrincipal? user, PluginConfiguration? configuration, out string reason)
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

        if (jellyfinUser.HasPermission(PermissionKind.IsDisabled))
        {
            reason = "This peer account has been disabled.";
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

        // The naming convention alone is not a boundary. Verify the account was actually granted
        // exactly the libraries this server shares: an account that can see more than we share
        // would turn a per-library grant into a whole-server one.
        if (configuration is not null
            && !HasExactlyTheSharedLibraries(jellyfinUser, configuration, out var grantReason))
        {
            reason = grantReason;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Verifies a peer account's library grant matches what this server shares.
    /// </summary>
    /// <param name="user">The Jellyfin user.</param>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="reason">Why the grant was rejected.</param>
    /// <returns>True when the grant is an exact, non-empty match.</returns>
    /// <remarks>
    /// Jellyfin enforces <c>UserPolicy.EnabledFolders</c> server-side for its own endpoints, so
    /// this is defence in depth for the plugin's routes: <c>/P2PShare/Manifest</c> builds its
    /// answer from the plugin's own configuration and never consults the user's policy.
    /// </remarks>
    private static bool HasExactlyTheSharedLibraries(
        Jellyfin.Database.Implementations.Entities.User user,
        PluginConfiguration configuration,
        out string reason)
    {
        var shared = configuration.Share.LibraryIds;

        if (shared.Count == 0)
        {
            reason = "No library is shared, so no peer may read anything.";
            return false;
        }

        // EnableAllFolders means the account can see every library on the server, which is wider
        // than any per-library grant and therefore never an acceptable peer account.
        if (user.HasPermission(PermissionKind.EnableAllFolders))
        {
            reason = "Peer accounts must not have access to all folders; grant only the shared libraries.";
            return false;
        }

        var granted = GetEnabledFolders(user);
        if (granted.Count == 0)
        {
            reason = "The account has not been granted any library.";
            return false;
        }

        // Every library the account may see must be one we share. A peer account granted an
        // extra, unshared library is a misconfiguration that would widen the disclosure surface.
        var sharedSet = new HashSet<Guid>(shared);
        foreach (var libraryId in granted)
        {
            if (!sharedSet.Contains(libraryId))
            {
                reason = string.Create(
                    CultureInfo.InvariantCulture,
                    $"The account can see library {libraryId}, which this server does not share.");
                return false;
            }
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>
    /// Reads the library (collection folder) ids a user has been granted.
    /// </summary>
    /// <param name="user">The Jellyfin user.</param>
    /// <returns>The granted library ids, or an empty list when the grant cannot be read.</returns>
    /// <remarks>
    /// <para>
    /// Exposed so peer-facing routes can scope their own answers to the calling account. The
    /// manifest route in particular must not advertise an item merely because its library is in
    /// the server's share list: the account asking may not have been granted that library.
    /// Reading the grant in exactly one place keeps the route and the authorization check from
    /// drifting apart, which is how a "verified" grant becomes a decorative one.
    /// </para>
    /// <para>
    /// An unreadable grant returns an empty list rather than throwing. Callers treat that as
    /// "this account may see nothing", which fails closed; the alternative — propagating the
    /// error or guessing — would either break the route or widen the disclosure.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<Guid> GetGrantedLibraryIds(Jellyfin.Database.Implementations.Entities.User user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return GetEnabledFolders(user);
    }

    /// <summary>
    /// Reads the collection folders a user is permitted to see.
    /// </summary>
    /// <param name="user">The Jellyfin user.</param>
    /// <returns>The granted library ids, or an empty list.</returns>
    /// <remarks>
    /// Read through the preference API rather than the strongly-typed policy members because the
    /// preference name is the stable contract across Jellyfin releases.
    /// </remarks>
    private static List<Guid> GetEnabledFolders(Jellyfin.Database.Implementations.Entities.User user)
    {
        try
        {
            return user.GetPreferenceValues<Guid>(PreferenceKind.EnabledFolders).ToList();
        }
        catch (Exception)
        {
            // An unreadable grant is not a verified grant.
            return new List<Guid>();
        }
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
    /// Resolves the Jellyfin user a principal authenticated as.
    /// </summary>
    /// <param name="user">The authenticated principal.</param>
    /// <returns>The user, or null when the principal names no known account.</returns>
    /// <remarks>
    /// <para>
    /// Mirrors the identity resolution inside <see cref="IsAuthorizedPeer(ClaimsPrincipal?, PluginConfiguration?, out string)"/>
    /// so a route that has already been authorized can look the same account up again without
    /// re-deriving the claim type. The claim is matched case-insensitively because
    /// <c>CustomAuthenticationHandler</c> emits it on the token, and ASP.NET's inbound claim
    /// type mapping rewrites claim types on the way in (Jellyfin.Api/Constants/
    /// InternalClaimTypes.cs).
    /// </para>
    /// <para>
    /// A caller that cannot resolve a user must fail closed. Returning null here rather than an
    /// empty grant keeps "unknown account" distinguishable from "account granted nothing" at the
    /// call site, even though both must end in an empty result.
    /// </para>
    /// </remarks>
    public Jellyfin.Database.Implementations.Entities.User? ResolveUser(ClaimsPrincipal? user)
    {
        if (user is null)
        {
            return null;
        }

        var userIdText = FindClaim(user, UserIdClaim);
        if (!Guid.TryParse(userIdText, out var userId))
        {
            return null;
        }

        return _userManager.GetUserById(userId);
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
    /// design-decisions §2 decision 8: first reachable peer in configured order serves the whole item.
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
