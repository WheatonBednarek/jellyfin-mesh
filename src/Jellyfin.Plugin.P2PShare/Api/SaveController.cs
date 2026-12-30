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

    /// <summary>List saves in queue order.</summary>
    [HttpGet("Queue")]
    public IActionResult Queue() { saves.StartQueue(); return Ok(saves.Queue); }

    /// <summary>Find destinations for a managed Jellyfin item.</summary>
    [HttpGet("Item/{itemId:guid}")]
    public IActionResult Item(Guid itemId) => Ok(saves.Item(itemId));

    /// <summary>Dismiss an inactive entry without touching files or stopping a transfer.</summary>
    [HttpPost("{id}/Dismiss")]
    public IActionResult Dismiss(string id) => Ok(new { Removed = saves.Dismiss(id) });

    /// <summary>Retry a failed or cancelled save.</summary>
    [HttpPost("{id}/Retry")]
    public IActionResult Retry(string id) => Ok(saves.Retry(id));

    /// <summary>Start a save using a server-generated choice.</summary>
    [HttpPost("{id}")]
    public IActionResult Start(string id) => Ok(saves.Start(id));

    /// <summary>Stop this save if still active.</summary>
    [HttpPost("{id}/Cancel")]
    public IActionResult Cancel(string id)
    {
        return Ok(saves.Cancel(id));
    }
}
