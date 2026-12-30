using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.P2PShare.Peers;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.P2PShare.Api;

/// <summary>Shows the administrator which local accounts consume outgoing capacity.</summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("P2PShare/Activity")]
public sealed class ActivityController(PeerUploadLimiter limiter, IUserManager users) : ControllerBase
{
    /// <summary>Returns peer grants and upload usage since server startup.</summary>
    [HttpGet]
    public IActionResult Activity()
    {
        var usage = limiter.Snapshot();
        var peers = users.GetUsers()
            .Where(user => user.Username.StartsWith(PeerAccessValidator.PeerUserPrefix, StringComparison.OrdinalIgnoreCase)
                && !user.HasPermission(PermissionKind.IsAdministrator))
            .Select(user =>
            {
                var current = usage.Peers.FirstOrDefault(p => p.UserId == user.Id);
                return new
                {
                    UserId = user.Id, Name = user.Username,
                    LibraryIds = PeerAccessValidator.GetGrantedLibraryIds(user),
                    AllFolders = user.HasPermission(PermissionKind.EnableAllFolders),
                    Disabled = user.HasPermission(PermissionKind.IsDisabled),
                    ActiveUploads = current?.ActiveUploads ?? 0, TotalBytes = current?.TotalBytes ?? 0
                };
            }).ToArray();
        return Ok(new { usage.ActiveUploads, usage.TotalBytes, Peers = peers });
    }
}
