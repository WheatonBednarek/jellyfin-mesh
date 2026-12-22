using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Peers;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Api;

/// <summary>
/// Serves the original file bytes of a shared item, with HTTP Range support.
/// </summary>
/// <remarks>
/// <para>
/// HANDOFF §5: this route cannot be replaced by <c>/Videos/{id}/stream</c>. That endpoint
/// resolves the item through the owner's library and runs bytes through Jellyfin's own pipeline,
/// so you inherit the owner's transcode decisions (and remux is disabled, so you may get a full
/// re-encode rather than the original file), you cannot request an arbitrary byte range of the
/// original, and you cannot verify integrity against the catalogue hash.
/// </para>
/// <para>
/// Range semantics matter: Jellyfin's <c>GetStaticRemoteStreamResult</c> is a transparent relay
/// that forwards the client's <c>Range</c> upstream and mirrors back the status,
/// <c>Content-Range</c>, <c>Content-Length</c> and <c>Accept-Ranges</c>. If these headers lie,
/// seeking breaks for the peer's user.
/// </para>
/// </remarks>
[ApiController]
[Authorize]
[Route("P2PShare")]
public class PeerBlobController : ControllerBase
{
    private readonly ILibraryManager _libraryManager;
    private readonly PeerAccessValidator _validator;
    private readonly PluginConfiguration _configuration;
    private readonly ILogger<PeerBlobController> _logger;
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="PeerBlobController"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager, to resolve the item to a real path.</param>
    /// <param name="validator">Peer authorization check.</param>
    /// <param name="logger">Logger.</param>
    public PeerBlobController(
        ILibraryManager libraryManager,
        PeerAccessValidator validator,
        ILogger<PeerBlobController> logger)
    {
        _libraryManager = libraryManager;
        _validator = validator;
        _logger = logger;
        _configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();
    }

    /// <summary>
    /// Serves a byte range of an item's original file.
    /// </summary>
    /// <param name="itemId">The item id, in the 32-char hex form used by the manifest.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The requested bytes, or an error status.</returns>
    [HttpGet("Blob/{itemId}")]
    [HttpHead("Blob/{itemId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status206PartialContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetBlob(string itemId, CancellationToken cancellationToken)
    {
        if (!_validator.IsAuthorizedPeer(User, out var reason))
        {
            return StatusCode(StatusCodes.Status403Forbidden, reason);
        }

        if (!PeerAccessValidator.IsSharingEnabled(_configuration))
        {
            return StatusCode(StatusCodes.Status403Forbidden, "Sharing is not enabled on this server.");
        }

        if (!Guid.TryParseExact(itemId, "N", out var id))
        {
            return NotFound("Malformed item id.");
        }

        var item = _libraryManager.GetItemById(id);
        if (item is null)
        {
            return NotFound("No such item.");
        }

        // Defence in depth. Jellyfin already enforces UserPolicy.EnabledFolders server-side
        // (HANDOFF §4.6), but a plugin route that bypasses that check on a guessable id would be
        // a disclosure bug, so verify the item is genuinely inside a shared library.
        if (!IsInSharedLibrary(item))
        {
            _logger.LogWarning("Peer requested item {ItemId} outside the shared libraries; refusing", itemId);
            return StatusCode(StatusCodes.Status403Forbidden, "That item is not shared.");
        }

        var path = item.Path;
        if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
        {
            return NotFound("The file backing this item is no longer present.");
        }

        if (!ContentTypes.TryGetContentType(path, out var contentType))
        {
            contentType = "application/octet-stream";
        }

        // A real, complete file: PhysicalFileResult computes ranges against the on-disk length,
        // which is exactly correct here (HANDOFF §4.2 — the growing-file caveat applies to the
        // *cache proxy*, not to a finished source file).
        return new PhysicalFileResult(path, contentType) { EnableRangeProcessing = true };
    }

    /// <summary>
    /// Determines whether an item lives inside one of the shared libraries.
    /// </summary>
    /// <param name="item">The item to test.</param>
    /// <returns>True when the item is shareable.</returns>
    private bool IsInSharedLibrary(MediaBrowser.Controller.Entities.BaseItem item)
    {
        var shared = _configuration.Share.LibraryIds;
        if (shared.Count == 0)
        {
            return false;
        }

        // Walk up to the owning top-level folder and compare ids.
        var current = item;
        while (current is not null)
        {
            if (shared.Contains(current.Id))
            {
                return true;
            }

            current = current.GetParent();
        }

        return false;
    }
}
