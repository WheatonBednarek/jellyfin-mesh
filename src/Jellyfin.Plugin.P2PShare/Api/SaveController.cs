using Jellyfin.Plugin.P2PShare.Import;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.P2PShare.Api;

/// <summary>Administrator-only, single-title permanent saves.</summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("P2PShare/Save")]
public sealed class SaveController(ManualSave saves) : ControllerBase
{
    /// <summary>Search current grants and preview valid library destinations.</summary>
    [HttpGet("Search")]
    public IActionResult Search([FromQuery] string query) => Ok(saves.Search(query));

    /// <summary>Show the last save, including progress while running.</summary>
    [HttpGet("Status")]
    public IActionResult Status() => Ok(saves.Status);

    /// <summary>Start a save using a server-generated choice.</summary>
    [HttpPost("{id}")]
    public IActionResult Start(string id) => Ok(saves.Start(id));

    /// <summary>Stop this save if still active.</summary>
    [HttpPost("{id}/Cancel")]
    public IActionResult Cancel(string id)
    {
        saves.Cancel(id);
        return Ok(saves.Status);
    }
}
