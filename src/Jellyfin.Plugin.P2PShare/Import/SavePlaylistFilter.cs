using System.Security.Claims;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Import;

internal static class SavePlaylistIdentity
{
    internal static bool TryGetUser(ClaimsPrincipal principal, out Guid userId)
    {
        userId = Guid.Empty;
        return principal.Identity?.IsAuthenticated == true
            && !string.Equals(principal.FindFirst("Jellyfin-IsApiKey")?.Value, "true", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(principal.FindFirst("Jellyfin-UserId")?.Value, out userId)
            && userId != Guid.Empty;
    }
}

/// <summary>Observes successful native playlist additions without scanning existing entries.</summary>
public sealed class SavePlaylistFilter(
    SavePlaylistStore store, ManualSave saves, IAuthorizationService authorization, ILogger<SavePlaylistFilter> logger) : IAsyncActionFilter
{
    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.ActionDescriptor is not ControllerActionDescriptor { ControllerName: "Playlists", ActionName: "AddItemToPlaylist" }
            || !SavePlaylistIdentity.TryGetUser(context.HttpContext.User, out var userId)
            || !context.ActionArguments.TryGetValue("playlistId", out var playlistValue) || playlistValue is not Guid playlistId
            || !context.ActionArguments.TryGetValue("ids", out var idsValue) || idsValue is not Guid[] { Length: 1 } ids
            || (context.ActionArguments.TryGetValue("userId", out var requestedUser) && requestedUser is Guid requested && requested != userId))
        {
            await next().ConfigureAwait(false);
            return;
        }

        var result = await next().ConfigureAwait(false);
        if (result.Exception is not null || result.Canceled || result.Result is not NoContentResult) return;
        try
        {
            var authorized = await authorization.AuthorizeAsync(context.HttpContext.User, Policies.RequiresElevation).ConfigureAwait(false);
            if (authorized.Succeeded && await store.Get(userId).ConfigureAwait(false) == playlistId)
            {
                saves.StartItem(ids[0]);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not queue an item from the save playlist for user {UserId}", userId);
        }
    }
}
