# Jellyfin 12.4 API contracts — verified for the blob/stream path

Every line was read out of `.scratch/jellyfin-12.4` (tag `v12.4`) and the load-bearing ones were
spot-checked by hand. Citations are `path:line` relative to the source root.

## The decision that shapes Phase 3/4

`Jellyfin.Api/Helpers/FileStreamResponseHelpers.cs` has exactly three public methods:

| Method | Signature | Behaviour |
|---|---|---|
| `GetStaticRemoteStreamResult` | `(StreamState, HttpClient, HttpContext, CancellationToken)` → `Task<ActionResult>` :29 | **A proxy, not a range engine.** Forwards the client `Range` verbatim upstream (:45-53); mirrors back only `Accept-Ranges` (:74, default literal `"none"` :61), `Content-Range` (:77-80, only if upstream sent one) and `Content-Length` (:83-86); copies status straight through (:92). |
| `GetStaticFileResult` | `(string path, string contentType)` → `ActionResult` :105 | One line (:109): `new PhysicalFileResult(path, contentType) { EnableRangeProcessing = true }`. **The only `EnableRangeProcessing` in Jellyfin.Api** (grep-verified). ASP.NET computes ranges itself. |
| `GetTranscodedFile` | `(StreamState, bool isHeadRequest, HttpContext, ITranscodeManager, string, TranscodingJobType, CancellationTokenSource)` :123 | Sets `Accept-Ranges: none` (:135), wraps in `ProgressiveFileStream`. |

`PhysicalFileResult` computes ranges against the file's **current on-disk length**, so it is safe
only for a **completed** cache file — never for a `.part` still growing (design-decisions §3.2). Plan:

- complete file → `GetStaticFileResult` (correct 206/Content-Range/Content-Length for free)
- in-progress file → hand-rolled `Protocol.Http` proxy that resolves undownloaded ranges from the peer

## Channel contract

**There is no channel-root sentinel.** `ChannelManager.cs:717-724`:

```csharp
var parentItem = query.ParentId.IsEmpty()
    ? channel
    : _libraryManager.GetItemById(query.ParentId);
var itemsResult = await GetChannelItems(
    channelProvider, query.User,
    parentItem is Channel ? null : parentItem.ExternalId,   // <-- FolderId
    null, false, cancellationToken)
```

- top level → `FolderId == null`
- drill-down → `FolderId == parentItem.ExternalId`, i.e. **verbatim the `ChannelItemInfo.Id` you returned**
  (`item.ExternalId = info.Id`, :1115)
- `"root"` exists only as a cache-filename literal (:916); it is never passed to the plugin

Jellyfin builds `InternalChannelItemQuery` without `StartIndex` or `Limit` (:859–867).
Return the full folder in that case. `GetChannelItemsInternal` reconciles all returned IDs
with the library and then applies the client query (:709–789). A default limit here hides
everything after the first page. Supply empty genre and studio lists for untagged titles.
`GetChannelItemEntityAsync` enumerates both collections unconditionally (:1030–1031).

`ChannelItemType` (`Channels/ChannelItemType.cs:6-17`) has exactly two values: `Media = 0`, `Folder = 1`.
For `Type == Media`, `item.Path = info.MediaSources.FirstOrDefault()?.Path` (:1131) — **first element wins**.

`IsEnabledFor(string userId)` is called per user at :231; the id format is set at :221 to
`user.Id.ToString("N", CultureInfo.InvariantCulture)` → **32-char lowercase hex, no hyphens**.
It is wrapped in a try/catch that returns `false` on throw (:229-236), so **an exception silently
hides the whole channel**. It is *not* called on drill-down; per-user filtering is the plugin's job.

## Channel items cannot get a server-opened stream

`ChannelDynamicMediaSourceProvider.OpenMediaSource` throws: `ChannelDynamicMediaSourceProvider.cs:38-41`.
`IRequiresMediaInfoCallback.GetChannelItemMediaInfo` has exactly one caller in the tree
(`ChannelManager.cs:411`); the returned sources reach playback as **descriptions only**, via
`MediaSourceManager.GetPlaybackMediaSources` (`MediaSourceManager.cs:200`, appended :206-230,
`SupportsDirectStream` re-derived :209-212, Http paths forced `true` :280-301).

**Therefore the working path is: return `Type = Media`, with `MediaSources[0].Path` = our
`/P2PShare/Stream/{cacheKey}` URL and `Protocol = Http`, and let the client fetch it directly.**
Setting `OpenToken`/`LiveStreamId` routes the client into the throwing method — do not.

Live-stream variant (`IsLiveStream = true`) is unusable here: `ProgressiveFileStream` is
range-incapable (`CanSeek => false` :55, `Length` throws :61, `Seek` throws :129) and sends no
`Content-Length`.

## Shared catalogue refresh

After peer authentication and library filtering, the manifest uses a weak HTTP ETag
over the serialized items. Repeating the request with a matching `If-None-Match` returns
304. A new generation timestamp alone does not change the validator. A changed stream,
credit, artwork tag or item does. Receivers also skip unchanged database writes when
an older server always returns 200.

The channel identity excludes expiring poster tokens. Season folders belong to their
series only. Reusing the same season ID at the root and inside its series can cause
Jellyfin to move it between parents during refresh.

## Auth

- `[Authorize]` (`Microsoft.AspNetCore.Authorization`) → authenticated via `options.DefaultPolicy`
  (`ApiServiceCollectionExtensions.cs:65-68`).
- Admin → **`[Authorize(Policy = Policies.RequiresElevation)]`**, `Policies` in
  `MediaBrowser.Common.Api` (`MediaBrowser.Common/Api/Policies.cs:16`), registered at
  `ApiServiceCollectionExtensions.cs:86-89` as `.RequireClaim(ClaimTypes.Role, UserRoles.Administrator)`.
- Stack both attributes. **No custom authorize attribute exists.**
- ⚠️ **`Policies.LocalAccessOnly` is declared (`Policies.cs:21`) but never registered** — using it
  throws at runtime.
- User id from a controller: `HttpContext.User.GetUserId()` (`Jellyfin.Api.Extensions.ClaimsPrincipalExtensions:18`).
- ⚠️ `LiveTvController.GetLiveStreamFile` (:1145-1161) has **no `[Authorize]`** — do not copy its posture.
- Plugin controllers are auto-registered (`ApplicationHost.GetApiPluginAssemblies()` :1010-1022,
  `typeof(ControllerBase).IsAssignableFrom`) and added via `AddApplicationPart`
  (`ApiServiceCollectionExtensions.cs:158-161`). **No attribute is needed for registration — but
  design-decisions §3.5 requires explicit auth on every peer-facing route, including blob and stream.**

## Consequence for the build

`GetStaticFileResult` (ranged `PhysicalFileResult`) is the *easy* path and is correct **only once a
cache entry is complete**. Everything hard about this project lives in the window before that,
which is exactly why design-decisions §3.2 forbids exposing the in-progress file as `Protocol.File`.
