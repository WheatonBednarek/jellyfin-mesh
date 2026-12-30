using System;
using System.Globalization;
using System.Linq;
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
/// design-decisions §4: this route cannot be replaced by <c>/Videos/{id}/stream</c>. That endpoint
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
    private readonly PeerUploadLimiter _uploadLimiter;
    private readonly ILogger<PeerBlobController> _logger;
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="PeerBlobController"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager, to resolve the item to a real path.</param>
    /// <param name="validator">Peer authorization check.</param>
    /// <param name="uploadLimiter">Enforces the concurrent-upload ceiling we advertise to peers.</param>
    /// <param name="logger">Logger.</param>
    public PeerBlobController(
        ILibraryManager libraryManager,
        PeerAccessValidator validator,
        PeerUploadLimiter uploadLimiter,
        ILogger<PeerBlobController> logger)
    {
        _libraryManager = libraryManager;
        _validator = validator;
        _uploadLimiter = uploadLimiter;
        _logger = logger;
    }

    /// <summary>
    /// Gets the current plugin configuration.
    /// </summary>
    /// <remarks>
    /// Read per request, never captured at construction: Jellyfin replaces the configuration
    /// object on save (BasePluginOfT.cs:163-172), so a captured snapshot would keep serving
    /// pre-save values — including which libraries are shared — until the server restarted.
    /// </remarks>
    private PluginConfiguration Configuration => Plugin.Instance?.Configuration ?? new PluginConfiguration();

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
        if (!_validator.IsAuthorizedPeer(User, Configuration, out var reason))
        {
            return StatusCode(StatusCodes.Status403Forbidden, reason);
        }

        var peerUser = _validator.ResolveUser(User);
        if (peerUser is null || peerUser.Id == Guid.Empty)
        {
            return StatusCode(StatusCodes.Status403Forbidden, "No usable user identity.");
        }

        var isSave = string.Equals(Request.Headers["X-Mesh-Action"].ToString(), "save", StringComparison.OrdinalIgnoreCase);
        if (isSave && !_uploadLimiter.AllowsSave(peerUser.Id))
        {
            return StatusCode(StatusCodes.Status403Forbidden, "Saves are disabled for this peer.");
        }

        if (!PeerAccessValidator.IsSharingEnabled(Configuration))
        {
            return StatusCode(StatusCodes.Status403Forbidden, "Sharing is not enabled on this server.");
        }

        if (!Guid.TryParseExact(itemId, "N", out var id))
        {
            return NotFound("Malformed item id.");
        }

        var item = _libraryManager.GetItemById(id);
        if (item is null || !Manifest.ShareService.IsShareablePath(item.Path))
        {
            return NotFound("No such item.");
        }

        // Defence in depth. Jellyfin already enforces UserPolicy.EnabledFolders server-side
        // (design-decisions §3.5), but a plugin route that bypasses that check on a guessable id would be
        // a disclosure bug, so verify the item is genuinely inside a shared library.
        if (!IsInSharedLibrary(item, peerUser))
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

        // HEAD transfers no media and does not occupy an upload slot.
        if (HttpMethods.IsHead(Request.Method))
        {
            return new PhysicalFileResult(path, contentType) { EnableRangeProcessing = true };
        }

        // The lease belongs to the response, not the action, which returns before streaming.
        var lease = await _uploadLimiter.AcquireAsync(peerUser.Id, cancellationToken).ConfigureAwait(false);
        Response.RegisterForDispose(lease);

        // A request may have waited while access or the save policy changed.
        if (!PeerAccessValidator.IsSharingEnabled(Configuration)
            || !_validator.IsAuthorizedPeer(User, Configuration, out _)
            || _validator.ResolveUser(User) is not { } current || !IsInSharedLibrary(item, current)
            || (isSave && !_uploadLimiter.AllowsSave(current.Id))) return Forbid();
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, useAsync: true);
        var paced = new PacedReadStream(file, _uploadLimiter, peerUser.Id, isSave);
        return new FileStreamResult(paced, contentType) { EnableRangeProcessing = true };
    }

    /// <summary>
    /// Determines whether an item lives inside one of the shared libraries.
    /// </summary>
    /// <param name="item">The item to test.</param>
    /// <param name="user">The authenticated peer user.</param>
    /// <returns>True when the item is shareable.</returns>
    /// <remarks>
    /// <para>
    /// Uses <c>ILibraryManager.GetCollectionFolders</c>, which is how Jellyfin's own
    /// <c>BaseItem.IsVisible(User)</c> resolves an item to the libraries it belongs to
    /// (MediaBrowser.Controller/Entities/BaseItem.cs:1596). Walking <c>GetParent()</c> instead
    /// does NOT work in Jellyfin 12.x: for an item at
    /// <c>/media/bob/The Holdovers (2023)/The Holdovers (2023).mp4</c> the parent chain is
    /// <c>movie -> bob -> root</c>, and the granted library id
    /// (<c>/config/root/default/Movies</c>) never appears in it. That mismatch silently refused
    /// every legitimate byte request with a 403 the peer could not explain.
    /// </para>
    /// <para>
    /// The path prefix is kept as a secondary signal for items with no collection folder.
    /// </para>
    /// </remarks>
    private bool IsInSharedLibrary(MediaBrowser.Controller.Entities.BaseItem item, Jellyfin.Database.Implementations.Entities.User user)
    {
        var granted = PeerAccessValidator.GetGrantedLibraryIds(user);
        var shared = Configuration.Share.LibraryIds.Intersect(granted).ToList();
        if (shared.Count == 0)
        {
            return false;
        }

        try
        {
            var folders = _libraryManager.GetCollectionFolders(item);
            if (folders.Any(folder => shared.Contains(folder.Id)))
            {
                return true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve collection folders for item {ItemId}", item.Id);
        }

        // Fallback: compare against each library's own filesystem path.
        //
        // The comparison MUST be separator-aware. A bare StartsWith made the library
        // "/media/bob/Movies" also contain "/media/bob/Movies2" and "/media/bob/Movies-Private",
        // so a peer granted one library could read every sibling whose path merely shared a
        // string prefix. Pairing the separator with a case-sensitivity decision that matches the
        // host filesystem keeps this honest on both Linux and Windows.
        if (item.Path is { Length: > 0 } itemPath)
        {
            foreach (var libraryId in shared)
            {
                var libraryFolder = _libraryManager.GetItemById(libraryId);
                if (libraryFolder is not MediaBrowser.Controller.Entities.Folder folder || folder.Path is not { Length: > 0 } libraryPath)
                {
                    continue;
                }

                if (IsPathInside(itemPath, libraryPath))
                {
                    return true;
                }
            }
        }

        _logger.LogWarning(
            "Item {ItemId} ({Path}) is not inside a shared library. Shared ids: {Shared}",
            item.Id,
            item.Path,
            string.Join(", ", shared));

        return false;
    }

    /// <summary>
    /// Determines whether a file path lies inside a directory, without prefix confusion.
    /// </summary>
    /// <param name="itemPath">The candidate file path.</param>
    /// <param name="libraryPath">The library root.</param>
    /// <returns>True when the item is genuinely under the root.</returns>
    /// <remarks>
    /// Uses the platform's own comparison rules (case-insensitive on Windows, case-sensitive
    /// elsewhere) and requires either an exact match or a directory-separator boundary, so
    /// "Movies2" can never satisfy a grant of "Movies". Both paths are normalised first so a
    /// trailing separator or a mixed-separator spelling cannot defeat the check.
    /// </remarks>
    private static bool IsPathInside(string itemPath, string libraryPath)
    {
        string normalizedRoot;
        string normalizedItem;

        try
        {
            normalizedRoot = System.IO.Path.GetFullPath(libraryPath)
                .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            normalizedItem = System.IO.Path.GetFullPath(itemPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.IO.PathTooLongException or System.IO.IOException)
        {
            // An unparseable path is not evidence of a grant.
            return false;
        }

        if (normalizedRoot.Length == 0)
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (normalizedItem.Equals(normalizedRoot, comparison))
        {
            return true;
        }

        return normalizedItem.StartsWith(
            normalizedRoot + System.IO.Path.DirectorySeparatorChar,
            comparison);
    }
}
