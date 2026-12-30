using Jellyfin.Plugin.P2PShare.Import;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.P2PShare.Api;

/// <summary>Opt in to a private native playlist for saving shared titles.</summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("P2PShare/Save/Playlist")]
public sealed class SavePlaylistController(SavePlaylistStore store) : ControllerBase
{
    /// <summary>Gets the current user's linked playlist.</summary>
    [HttpGet]
    public async Task<IActionResult> Get()
    {
        if (!SavePlaylistIdentity.TryGetUser(User, out var userId)) return Forbid();
        var id = await store.Get(userId).ConfigureAwait(false);
        return Ok(Describe(id));
    }

    /// <summary>Creates and links a private video playlist for the current administrator.</summary>
    [HttpPost]
    public async Task<IActionResult> Enable()
    {
        if (!SavePlaylistIdentity.TryGetUser(User, out var userId)) return Forbid();
        return Ok(Describe(await store.Enable(userId).ConfigureAwait(false)));
    }

    /// <summary>Unlinks the playlist without deleting it or its contents.</summary>
    [HttpDelete]
    public async Task<IActionResult> Disable()
    {
        if (!SavePlaylistIdentity.TryGetUser(User, out var userId)) return Forbid();
        await store.Disable(userId).ConfigureAwait(false);
        return Ok(Describe(null));
    }

    private static object Describe(Guid? id) => new
    {
        Enabled = id.HasValue,
        Name = SavePlaylistStore.PlaylistName,
        Id = id,
        Message = id.HasValue ? "Add one shared movie or episode to this playlist to save it." : "Playlist saving is off."
    };
}
