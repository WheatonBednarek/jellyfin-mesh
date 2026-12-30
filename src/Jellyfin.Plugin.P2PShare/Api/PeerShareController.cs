using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;
using Jellyfin.Plugin.P2PShare.Peers;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.P2PShare.Api;

/// <summary>
/// The endpoints peers call: manifest, info, and blob bytes.
/// </summary>
/// <remarks>
/// <para>
/// design-decisions §4: only the manifest and the blob route are genuinely new; auth, item listing,
/// metadata and images all reuse existing Jellyfin APIs.
/// </para>
/// <para>
/// design-decisions §3.5: plugin controllers are <b>not</b> <c>[Authorize]</c> by default, so every
/// action here carries one explicitly. This is a content-disclosure boundary.
/// </para>
/// </remarks>
[ApiController]
[Authorize]
[Route("P2PShare")]
public class PeerShareController : ControllerBase
{
    private readonly ShareService _shareService;
    private readonly PeerAccessValidator _validator;

    /// <summary>
    /// Initializes a new instance of the <see cref="PeerShareController"/> class.
    /// </summary>
    /// <param name="shareService">Manifest builder.</param>
    /// <param name="validator">Peer authorization check.</param>
    public PeerShareController(ShareService shareService, PeerAccessValidator validator)
    {
        _shareService = shareService;
        _validator = validator;
    }

    /// <summary>
    /// Gets the current plugin configuration.
    /// </summary>
    /// <remarks>
    /// Read per request, never captured: Jellyfin replaces the configuration object on save
    /// (BasePluginOfT.cs:163-172), so a constructor snapshot would keep serving stale sharing
    /// settings — a security-relevant failure, since this decides what peers may read.
    /// </remarks>
    private PluginConfiguration Configuration => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Gets the manifest of everything we are willing to serve.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The manifest, or 403 when sharing is off.</returns>
    [HttpGet("Manifest")]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<ManifestDocument>> GetManifest(CancellationToken cancellationToken)
    {
        if (!_validator.IsAuthorizedPeer(User, Configuration, out var reason))
        {
            return StatusCode(StatusCodes.Status403Forbidden, reason);
        }

        if (!PeerAccessValidator.IsSharingEnabled(Configuration))
        {
            // Sharing is off: say so plainly rather than returning an empty manifest, which
            // would look like "this peer has nothing" instead of "this peer declined".
            return StatusCode(StatusCodes.Status403Forbidden, "Sharing is not enabled on this server.");
        }

        var document = await _shareService.BuildAsync(Configuration, ResolveGrantedLibraryIds(), cancellationToken)
            .ConfigureAwait(false);
        document.ServerId = _validator.LocalServerId;
        Response.Headers[PeerSavePolicy.Header] = CallerLimit()?.AllowSaves == false ? "false" : "true";
        if (ApplyManifestValidator(HttpContext, document))
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        return document;
    }

    private PeerLimit? CallerLimit()
    {
        var userId = _validator.ResolveUser(User)?.Id;
        return Configuration.Share.PeerLimits?.FirstOrDefault(l => l.UserId == userId);
    }

    private static int Effective(int server, int peer) =>
        server <= 0 ? Math.Max(0, peer) : peer <= 0 ? server : Math.Min(server, peer);

    // Only compare after authorization and library scoping. The timestamp can change
    // without any catalogue change, so the HTTP validator uses weak comparison.
    internal static bool ApplyManifestValidator(HttpContext context, ManifestDocument document)
    {
        var tag = new EntityTagHeaderValue(ShareService.ComputeETag(document), isWeak: true);
        context.Response.GetTypedHeaders().ETag = tag;
        context.Response.Headers.CacheControl = "private, no-cache";
        return context.Request.GetTypedHeaders().IfNoneMatch?.Any(
            candidate => candidate.Equals(EntityTagHeaderValue.Any) || candidate.Compare(tag, useStrongComparison: false)) == true;
    }

    /// <summary>
    /// Resolves the libraries the calling peer account has been granted.
    /// </summary>
    /// <returns>The granted library ids, or an empty collection when the account cannot be resolved.</returns>
    /// <remarks>
    /// <para>
    /// The share list is a server-wide setting; the grant is per account. Handing the grant to
    /// <see cref="ShareService.BuildAsync(PluginConfiguration, IEnumerable{Guid}?, CancellationToken)"/>
    /// stops a peer granted one library from receiving manifest entries for the others.
    /// </para>
    /// <para>
    /// This fails <b>closed</b>: an account that cannot be resolved, or whose grant cannot be
    /// read, yields an empty collection and therefore an empty manifest. Falling back to "all
    /// shared libraries" here would undo the fix precisely when the request is least understood.
    /// </para>
    /// <para>
    /// In the intended configuration this changes nothing:
    /// <see cref="PeerAccessValidator.IsAuthorizedPeer(ClaimsPrincipal?, PluginConfiguration?, out string)"/>
    /// has already run and rejects any account whose grant is not a subset of the shared list.
    /// Like the blob route's re-check, it is defence in depth against a validator regression or a
    /// future caller that forgets the account.
    /// </para>
    /// </remarks>
    private IReadOnlyList<Guid> ResolveGrantedLibraryIds()
    {
        var user = _validator.ResolveUser(User);
        if (user is null)
        {
            return Array.Empty<Guid>();
        }

        return PeerAccessValidator.GetGrantedLibraryIds(user);
    }

    /// <summary>
    /// Gets a capabilities handshake, so a peer can report why sharing is unavailable.
    /// </summary>
    /// <returns>Basic state about this server's sharing setup.</returns>
    [HttpGet("Info")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<ShareInfoResponse> GetInfo()
    {
        if (!_validator.IsAuthorizedPeer(User, Configuration, out var reason))
        {
            return StatusCode(StatusCodes.Status403Forbidden, reason);
        }

        var enabled = PeerAccessValidator.IsSharingEnabled(Configuration);

        var limits = CallerLimit();
        var share = Configuration.Share;
        var rate = Effective(share.MaxUploadMbps, limits?.MaxMbps ?? 0);
        return new ShareInfoResponse
        {
            PluginVersion = typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "0.1.0",
            SharingEnabled = enabled,
            SharedLibraryCount = ResolveGrantedLibraryIds().Count,
            MaxConcurrentUploads = Effective(PeerAccessValidator.GetMaxConcurrentUploads(Configuration), limits?.MaxConcurrentUploads ?? 0),
            AllowSaves = limits?.AllowSaves ?? true,
            MaxUploadMbps = rate,
            MaxSaveMbps = Effective(rate, Effective(share.MaxSaveMbps, limits?.MaxSaveMbps ?? 0)),
            MaxSyncMbps = Effective(rate, Effective(share.MaxSyncMbps, limits?.MaxSyncMbps ?? 0)),
            Message = enabled
                ? "Sharing is enabled."
                : "Sharing is disabled on this server, or no library has been granted."
        };
    }
}

/// <summary>
/// Response for <c>GET /P2PShare/Info</c>.
/// </summary>
public class ShareInfoResponse
{
    /// <summary>Gets the owner's permission for explicit saves.</summary>
    public bool AllowSaves { get; init; }
    /// <summary>Gets the effective total ceiling in Mbps, zero for unlimited.</summary>
    public int MaxUploadMbps { get; init; }
    /// <summary>Gets the effective save ceiling in Mbps, zero for unlimited.</summary>
    public int MaxSaveMbps { get; init; }
    /// <summary>Gets the effective sync ceiling in Mbps, zero for unlimited.</summary>
    public int MaxSyncMbps { get; init; }

    /// <summary>Gets or sets the plugin version.</summary>
    public string PluginVersion { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether sharing is on.</summary>
    public bool SharingEnabled { get; set; }

    /// <summary>Gets or sets how many libraries are granted.</summary>
    public int SharedLibraryCount { get; set; }

    /// <summary>Gets or sets the concurrent upload ceiling.</summary>
    public int MaxConcurrentUploads { get; set; }

    /// <summary>Gets or sets a human-readable explanation.</summary>
    public string Message { get; set; } = string.Empty;
}
