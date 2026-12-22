# Handoff — Jellyfin P2P Share Plugin

**For:** the implementing agent
**From:** design session (lead)
**Status:** design settled; no code written yet
**Companion doc:** `docs/jellyfin-p2p-share-design.html` — full rationale, diagrams, and the source-level evidence behind every claim below. Read it. This handoff is the *actionable* summary; the HTML is the *why*.

---

## 1. What we're building

A Jellyfin plugin that lets independent Jellyfin instances **share** media with each other. Not mirroring, not syncing — sharing, lazily.

- Each instance publishes a **daily manifest** of what it's willing to serve.
- Remote items appear in the local instance as a **channel** (a top-level "My Media" entry), clearly separate from your own libraries.
- When a user presses play on a remote item, the plugin **downloads from the peer and streams simultaneously** ("download-while-streaming").
- The completed file is **cached** locally, so later watches are local and work with the peer offline.
- On completion / nightly sweep, the item is **imported** into a real Jellyfin library (hardlinked), so it becomes a normal library item.

**Auth** is via dedicated non-admin Jellyfin **user accounts**, one per peer. API keys are unusable (they are unconditionally administrators — see §4).

**Target:** Jellyfin 10.10+ / .NET 9. All findings verified at `jellyfin/jellyfin` commit `248e0dbfa8125a092f998a0a8abcf3837a030e9e`.

---

## 2. Non-goals — do not build these

- Two-way library synchronisation
- Watch-progress / watched-state sync (explicitly out of scope; would need conflict resolution + peer write access)
- NAT traversal, hole punching, relays, DHT, any central directory. Peers must be mutually reachable (LAN/VPN/public hostname).
- Content pre-seeding, background mirroring, prefetch of any kind
- Multi-peer racing / load balancing / mid-stream failover
- Cache encryption at rest (considered and rejected — see §7)
- Subtitle sidecar (`.srt`/`.ass`) sharing — **embedded subtitles only** (see §6)

---

## 3. Settled design decisions

Do not re-litigate these without a good reason; they were each decided deliberately.

| # | Decision | Detail |
|---|---|---|
| 1 | **Remote items surface via `IChannel`** | Not virtual library items. Keeps peer state out of the local library DB. |
| 2 | **Reuse existing Jellyfin APIs wherever possible** | Only **two** endpoints are genuinely new (see §5). |
| 3 | **Grant an existing library directly** | `UserPolicy.EnabledFolders` takes library GUIDs. Create a new library *only* to share a subset. |
| 4 | **One non-admin user per peer** | Because API keys can't be scoped. |
| 5 | **Cache proxy is Range-aware and served over HTTP** | Mandatory — a growing file cannot be served as `Protocol.File` (see §4.2). |
| 6 | **Content-hash cache keys** | Dedupe identical bytes across peers. |
| 7 | **Embedded subtitles only** | Sidecars are ignored. Document that peers must mux subtitles into the container. |
| 8 | **Multi-peer: pick one, deterministically** | First reachable in configured order serves the whole item. No racing. |
| 9 | **No prefetch** | Nothing is fetched except in response to a play. |
| 10 | **No cache encryption** | Rejected. |
| 11 | **Import via hardlink, explicit or automatic** | Triggered on playback-stop + a nightly sweep (see §6). |
| 12 | **Duplicates show twice** | Local and remote copies are separate entries. Optional "you may already own this" badge via `ProviderIds` matching. **Never** auto-hide. |

---

## 4. Verified constraints — these are not negotiable

Every item here was read out of Jellyfin's source, not assumed. Ignoring any of them produces bugs that look like player or network problems.

### 4.1 Fields on `MediaSourceInfo` that decide whether playback works

| Field | Required value | Why |
|---|---|---|
| `Protocol` | `Http` | Selects Jellyfin's proxy path. `File` hits `PhysicalFileResult`, which trusts on-disk length. |
| `IsRemote` | **`false`** | If `true`, `ForceRemoteSourceTranscoding` can hard-disable direct play *and* direct stream; audio may 302-redirect to the raw URL, bypassing your cache entirely. |
| `Path` | must **not** contain `.m3u` | `MediaSourceManager.SupportsDirectStream` forces support off on that substring. |
| `Bitrate` | always populate | `IsBitrateLimitExceeded` substitutes 40 Mbps when absent → unintended transcode. |
| `MediaStreams` | populate fully, real indices | Missing video/audio streams or `Index == -1` reads as "unprobed" → triggers a metadata refresh/probe against the peer. |
| `RunTimeTicks` | populate | Drives the seek bar and clamps transcode `-ss`. |
| `Id` | populate | Clients echo it as `MediaSourceId`; normalization relies on it. |
| `Container` | populate | Matched against the client profile; wrong value → unnecessary transcode. |

`SupportsDirectPlay`/`SupportsTranscoding`/`SupportsDirectStream`/`SupportsProbing` default to `true` in the ctor — you generally don't need to set them.

**Note:** as of this commit, DirectStream (remux) is disabled server-wide (`options.EnableDirectStream = false` in `MediaInfoHelper`, with the comment "direct-stream http streaming is currently broken"). Plan for **DirectPlay or full transcode** only.

### 4.2 Why the cache must be served over HTTP by your own controller

- **Local file** → `PhysicalFileResult { EnableRangeProcessing = true }`. ASP.NET Core computes ranges against the file's **current on-disk length**. For a still-growing file, a seek past the downloaded region returns a short read, and the length contract shifts under the client.
- **"Infinite" stream** → `ProgressiveFileStream`, which explicitly refuses to seek: `CanSeek => false`, and `Length`/`Position`/`Seek` all throw `NotSupportedException`.
- **There is no `.part` handling anywhere in Jellyfin** (grep returns nothing). No growing-file-aware static file server exists.

**Therefore:** never expose the in-progress file as `Protocol.File`. Publish `Protocol.Http` pointing at your Range-aware endpoint, which resolves not-yet-downloaded ranges by fetching them from the peer.

Jellyfin is a transparent relay for `Protocol.Http` sources: `FileStreamResponseHelpers.GetStaticRemoteStreamResult` forwards the client's `Range` header upstream and mirrors back the status, `Content-Range`, `Content-Length` and `Accept-Ranges`. If your headers lie, seeking breaks.

### 4.3 Two independent consumers will hit your stream endpoint

- **Direct play** → Jellyfin relays via `FileStreamResponseHelpers`.
- **Transcode** → **ffmpeg** fetches your URL directly (`EncodingUtils.GetInputArgument` passes the raw URL as `-i`), issuing its own range requests and seeks.

Both can be active **at once** on the same `cacheKey`. Your proxy must tolerate concurrent, independent readers — this is the single highest-risk area of the build.

### 4.4 How to serve bytes at all

- Plugin controllers are **auto-registered** as MVC application parts: `ApplicationHost.GetApiPluginAssemblies()` finds `ControllerBase` subclasses in loaded plugin assemblies, and `Startup` passes them to `AddApplicationPart`. So a plain controller is the supported way to serve bytes.
- `IChannel` + `IRequiresMediaInfoCallback` supplies **metadata only** — the paired `ChannelDynamicMediaSourceProvider.OpenMediaSource` literally throws `NotImplementedException`.
- `IMediaSourceProvider` is the hook for injecting sources into real items (not needed if you use a channel).
- `src/Jellyfin.LiveTv/TunerHosts/SharedHttpStream.cs` is the closest prior art (downloads to a temp file while serving, exposes it via `Protocol.Http`). **Read it for the concurrent-write/read pattern — but do not try to reuse it:** its serving route is hardcoded, keyed to Jellyfin's own open-streams dictionary, and non-seekable.

### 4.5 Plugin infrastructure that works

- `IPluginServiceRegistrator.RegisterServices(IServiceCollection, IServerApplicationHost)` — your DI hook. Requires a **parameterless constructor**. Verified call site: `ApplicationHost.RegisterServices` → `_pluginManager.RegisterServices(serviceCollection)` at line 492, into the same container `Startup.ConfigureServices` later adds hosted services to. **So `AddHostedService<T>()` from your registrator works.**
- `IScheduledTask` for the daily manifest pull and the nightly import sweep.
- `ILibraryManager.QueueLibraryScan()` and `ILibraryMonitor.ReportFileSystemChanged(path)` for import notification.
- `ISessionManager.PlaybackStopped` (`EventHandler<PlaybackStopEventArgs>`, with `PlayedToCompletion`) for the import trigger.
- `ISessionManager.Sessions` → `SessionInfo.NowPlayingItem` / `PlayState` for the "is anyone still watching this?" guard.
- `IMediaSourceProvider` and `IChannel` implementations are both discovered via `GetExports<T>()`, which walks plugin assemblies.

### 4.6 Auth model (drives the whole pairing design)

- Admin access is an ASP.NET **role claim**, not the old `IRequiresElevation` marker. **Older plugin examples are stale for this version.**
- `CustomAuthenticationHandler` assigns `Administrator` unconditionally when `IsApiKey`:

  ```csharp
  var role = UserRoles.User;
  if (authorizationInfo.IsApiKey
      || (authorizationInfo.User?.HasPermission(PermissionKind.IsAdministrator) ?? false))
      role = UserRoles.Administrator;
  ```

  → **API keys cannot be scoped. This is why we use user accounts.**
- `UserPolicy.EnabledFolders` is a `Guid[]` of collection-folder (library) IDs. Enforced server-side: `ItemsController` returns **401** for a non-granted library (`!item.IsVisible(user)`), plus `Folder.IsVisible` and `BaseItem` traversal.
- **`UserPolicy` ctor defaults are permissive** — `EnableAllFolders = true`, `EnableContentDownloading = true`, `EnableRemoteAccess = true`. **You must set `EnableAllFolders = false` explicitly** or the peer sees everything.
- `DefaultAuthorizationHandler` fails any non-API-key request when `!isInLocalNetwork && !user.HasPermission(EnableRemoteAccess)`. A remote peer **needs `EnableRemoteAccess = true`**.
- **Tokens never expire.** No TTL on the `Device` entity. Revocation = row deletion, reachable via `ISessionManager.RevokeUserTokens(userId, currentToken)`, or by changing the password / disabling the user.
- **One token per (UserId, DeviceId)** — `SessionManager.GetAuthorizationToken` logs out existing sessions for the same device. Each peer needs a **stable, distinct `DeviceId`** (derive from the peer's own server ID). A shared constant makes peers evict each other.
- **No per-token revoke endpoint exists.** `DevicesController` is class-level elevated and deletes by device ID across all users. Operationally: rotate by changing the password.
- **Plugin controllers are NOT `[Authorize]` by default.** You must validate tokens explicitly on every peer-facing endpoint, including blob and stream routes.
- **No "shared folder" concept exists in Jellyfin** (grep confirms zero hits). Grant granularity stops at the library boundary. `EnablePublicSharing` is dead code — no enforcement anywhere.

### 4.7 Programmatic user setup (fully supported, no admin UI needed)

```csharp
Task<User> CreateUserAsync(string name);                    // no password param
Task UpdatePolicyAsync(Guid userId, UserPolicy policy);
Task UpdateUserAsync(User user);
```

`UpdatePolicyAsync` maps every field 1:1 onto `PermissionKind.*` / `PreferenceKind.*`. Password is set separately.

---

## 5. API surface — reuse first

**Only two endpoints are genuinely new.** Verified: `GET /Items?parentId=<lib>&recursive=true&fields=MediaStreams` returns stream metadata (codec/resolution/bitrate), so most of the catalogue needs no custom endpoint.

| Need | Endpoint | Status |
|---|---|---|
| Authenticate peer | `POST /Users/AuthenticateByName` | **reuse** |
| List peer's items | `GET /Items?...&fields=MediaStreams` | **reuse** |
| Item metadata | `GET /Items/{id}` | **reuse** |
| Artwork | `GET /Items/{id}/Images/{type}` | **reuse** |
| Catalogue (one round trip + content hash) | `GET /P2PShare/Manifest` | optional |
| Handshake / capabilities | `GET /P2PShare/Info` | optional |
| **Original file bytes with ranges** | `GET`/`HEAD /P2PShare/Blob/{itemId}` | **required** |
| **Local Range-aware cache proxy** | `GET`/`HEAD /P2PShare/Stream/{cacheKey}` | **required** |

**Why `/Videos/{id}/stream` cannot replace the blob endpoint:** it resolves the item through the *owner's* library and runs bytes through Jellyfin's own pipeline. You'd inherit the owner's transcode decisions (and remux is disabled, so you may get a full re-encode rather than the original file), you cannot request an arbitrary byte range of the original, and you cannot verify integrity against the catalogue hash.

**Do not build** `/P2PShare/Image/...` — use Jellyfin's existing image endpoints.

**Browser note (from the design Q&A):** a browser with a token can call `/Items` and `/Videos/{id}/stream`, so catalogue discovery can be prototyped that way. What a browser cannot do is serve targeted byte ranges of an original file or serve a still-growing cache — which is precisely why the plugin exists.

---

## 6. Playback, caching, and import

### 6.1 First play (uncached)

1. User plays a remote item from the shared channel.
2. Plugin returns `MediaSourceInfo` per §4.1, `Path` → `/P2PShare/Stream/{cacheKey}`.
3. Jellyfin decides direct-play vs transcode from the supplied streams — **no probe against the peer**.
4. Jellyfin proxies the client request (forwarding `Range`) to your endpoint.
5. Plugin opens a Range request to the owning peer, writes to `cache/<hash>.part` **and** relays to the client simultaneously.
6. Seeking into undownloaded territory issues a targeted Range fetch for that interval, and backfills opportunistically.

**Only extend a single contiguous high-water mark from zero.** Sparse multi-range caching brings a bitmap, more failure modes, and no benefit for linear playback. The proxy interface doesn't change if this is added later.

### 6.2 Cache lifecycle

- Path: `<cache>/<sha256>.part` → verify hash → atomic `rename()` to final name.
- Resumability: contiguous extent is recoverable from the `.part` file's length; no separate index.
- Eviction: LRU by last-played, configurable ceiling, pinning supported, **never evict while a stream is open, and never evict an imported item**.
- A peer's item disappearing from the manifest marks it **stale, not deleted**. A complete cache file keeps working even if the peer never returns.

### 6.3 Import into a real library

This was decided late and matters: "watch it and it moves into my library" requires **real, scan-indexed files**, because a Jellyfin library *is* a set of folders on disk.

**Mechanism:** hardlink the completed cache file into a media folder, then notify the library.

```
/cache/<hash>.part  --hardlink-->  /media/shared/Some Film (1999)/Some Film (1999).mkv
```

**Triggers (use both):**

1. **On `PlaybackStopped`** → schedule a check for that `cacheKey`. Import if complete + unheld, after a short grace period. Note this event fires when the *user* stops, which is not necessarily when the *download* finished — treat it as "check now", not "move now".
2. **Nightly sweep** → catches everything the event misses: abandoned downloads, completes after the user left, server restarts. **Ship this first if building incrementally; it alone is correct.** The stop event is a latency optimisation.

**Guard conditions before any import (all required):**
- Cache entry is `complete` and hash-verified
- No active session has it in `NowPlayingItem` (`ISessionManager.Sessions`)
- No background backfill is still writing it

**Critical implementation notes:**
- **Hardlink, do not move.** Moving breaks the cache proxy's URL for any in-flight stream. Hardlinks also cost zero extra space on the same filesystem. Detect cross-device up front and fall back to copy-then-delete-cache, with a clear log.
- **Notify, don't rescan.** Use `ILibraryMonitor.ReportFileSystemChanged(path)` per import. Keep `QueueLibraryScan()` as a fallback for the nightly sweep only — a full scan per import is heavy.
- **Naming is the messy part.** Correct scraping depends on Jellyfin's convention: `Some Film (1999)/Some Film (1999).mkv`; TV needs `Season 01/S01E02.ext`. The manifest carries name, year and provider IDs, so it's achievable — but build a **dry-run/diagnostic view** showing generated paths *before* committing, and handle collisions and special characters deliberately.
- **Target library:** default to a dedicated, plugin-owned library (e.g. `CollectionType.movies`, named "Shared Imports"). This avoids polluting curated libraries. Because it's a real `ICollectionFolder` with `CollectionType.movies`, users who want it merged into their Movies tile can enable Jellyfin's **view grouping** (`UserView.IsEligibleForGrouping` requires `ICollectionFolder` + eligible collection type — a `Channel` can never be grouped, which is why import is the only route to "in line with my movies").
- **Auto-import consumes permanent storage.** Default it on for completed watches, but give it a per-peer toggle and a size cap, and make imported items permanently exempt from eviction. Otherwise a 100 GB cache limit silently becomes a full disk.

### 6.4 Duplicates

Local and remote copies are **separate entries** and both remain visible. Optional convenience: match remote items against local ones via `ProviderIds` (TMDb/IMDb) and show a **"you may already own this"** badge, with an opt-in per-peer "hide items I already own" filter that defaults **off**.

Never auto-hide or auto-merge. Matching is heuristic (different cuts share a TMDb ID; files can be mistagged), and hiding a genuinely unavailable item is worse than showing a duplicate. Content-hash cache keys still dedupe the *bytes* — two entries, one file on disk.

---

## 7. Decisions already made — don't redo this thinking

- **Subtitles: embedded only.** Sidecar `.srt`/`.ass` on the peer are ignored by the download route. Document that peers must mux subtitles into the container.
- **Multi-peer: pick one peer** (first reachable, configured order) for the whole item. No racing, no failover.
- **Prefetch: none.**
- **Cache encryption: rejected.** Threat model is weak (files sit on an operator-controlled box; the key must live there too for unattended playback), and it fights range serving — whole-file encryption breaks seeks, per-block needs an index and alignment layer. Full-disk encryption is the right answer and is orthogonal. **Do not add this to the backlog.**
- **Channel naming:** never surface the word "channel" in the UI. Render as "Alice's Library" / "Shared — Alice". `Channel.Name` is just a string you control.

---

## 8. Risk register — ordered by likelihood of biting you

| Risk | Severity | Mitigation |
|---|---|---|
| **Concurrent readers of one growing file** (client direct play + ffmpeg transcode) | **High** | Build a real per-key reader coordinator with locking and offset-aware writes **from the start**. Retrofitting is painful. Most likely source of subtle corruption. |
| ffmpeg issues arbitrary seeks at your endpoint | High | Endpoint must tolerate non-linear read patterns, not just sequential. |
| Naming-convention errors on import | Medium | Dry-run view; deliberate collision/special-char handling. |
| Hardlink across filesystems | Medium | Detect up front; explicit copy fallback; never silently move. |
| DirectStream/remux disabled → more transcodes than expected | Medium | Get manifest stream metadata right so DirectPlay succeeds whenever legitimate. |
| Peer offline at play time | Medium | Cached items work; uncached must **fail fast and clearly**, never hang the player. |
| No token expiry / no per-token revoke | Medium | Document rotating via password change. |
| Manifest scale | Low | A few thousand items ≈ few MB. Full pull first; add `?since=` only if measured. |
| **Where does the content hash come from?** | **Open** | Jellyfin stores **no** file hash on `BaseItem` (only `ProviderIds`; the ETag is just `DateLastSaved`). The plugin must compute sha256 — at share time (potentially expensive over a large library) or lazily on first request. **Decide this before Phase 1** — cache identity and dedupe both depend on it. |

---

## 9. Data model sketch

Two stores, deliberately separate.

**`peers.json`** (secrets live only here; restrict file permissions): `cachePath`, `cacheLimitBytes`, per-peer `{serverId, name, baseUrl, username, password, deviceId, accessToken, enabled}`, plus share config `{enabled, libraryIds, maxConcurrentUploads}`.

**`state.db`** (SQLite):
- `manifest_item(cache_key PK, peer_server_id, peer_item_id, name, kind, run_time_ticks, size_bytes, container, bitrate, payload_json, first_seen_at, last_seen_at)`
- `cache_entry(cache_key PK, state, part_path, final_path, bytes_present, total_bytes, verified_at, last_played_at, pinned)`
- `peer_state(server_id PK, last_sync_at, last_error, reachable, manifest_etag)`

`state` ∈ `absent | partial | complete | corrupt`. `last_seen_at` supports the stale-not-deleted rule.

---

## 10. Build order

| Phase | Deliverable | Proves |
|---|---|---|
| **0 — Skeleton** | Plugin project, config page, `IPluginServiceRegistrator`, one authenticated controller. Verify a peer token passes and anonymous fails. | Controllers reachable; auth works. |
| **1 — Manifest** | Manifest builder + controller + `IScheduledTask` + local storage. **Decide the content-hash strategy here.** | Daily pull works; scoped peer sees only the granted library. |
| **2 — Browse** | `IChannel` over manifest data; cached local artwork. | Remote catalogue renders in "My Media". |
| **3 — Blob serving** | `/P2PShare/Blob/{itemId}` with correct Range semantics against real files. | Byte serving correct and probeable. |
| **4 — Cache proxy** | `/P2PShare/Stream/{cacheKey}` + `.part` management + reader coordinator. Direct-play a remote item end to end. | **The central risk. If this works, the project works.** |
| **5 — Hardening** | Concurrency coalescing, hash verification, resumability, LRU eviction, offline behaviour, error surfacing. | Survives a peer vanishing mid-stream. |
| **6 — Import** | Hardlink import, stop-event trigger, nightly sweep, guard conditions, naming rules, dry-run view. | Items land in a real library correctly scraped. |
| **7 — Polish** | Pairing UI, cache management page, per-peer status, duplicate badge, bilingual-free simple UI. | An admin can run it without reading the design doc. |

**Sequencing rationale:** Phase 4 is where the design lives or dies. Phases 0–3 exist to de-risk it cheaply, so that when the proxy misbehaves, the fault is unambiguously in the proxy.

---

## 11. Pairing runbook (document this for users)

1. Owner decides what to share: **grant an existing library directly**, or create a dedicated library for a subset (grant granularity stops at the library boundary).
2. Owner creates a user for the peer, e.g. `peer-b`, with a generated password.
3. Owner applies the locked-down policy — **note `EnableAllFolders = false` is mandatory**:

```csharp
var policy = new UserPolicy {
    IsAdministrator            = false,
    EnableAllFolders           = false,              // CRITICAL — default is true
    EnabledFolders             = [ sharedLibraryId ],
    EnableRemoteAccess         = true,               // peer is off-LAN
    EnableContentDownloading   = false,
    EnableContentDeletion      = false,
    EnableCollectionManagement = false,
    EnableSubtitleManagement   = false,
    EnableLiveTvAccess         = false,
    EnableSyncTranscoding      = false,
    EnableMediaConversion      = false,
    EnableAllDevices           = false,
    EnabledDevices             = [ peerDeviceId ],
    EnablePublicSharing        = false
};
await _userManager.UpdatePolicyAsync(peerUserId, policy);
```

4. Credentials handed over out of band. Peer exchanges them via `POST /Users/AuthenticateByName` with a **stable, distinct `DeviceId`**.
5. Subsequent calls use the cached token (which never expires).

**Optionally:** the plugin can filter items *beyond* the library grant (e.g. "share only items tagged `shareable`"). Treat this as a **convenience layer only** — it's enforced by your code, so a bug is a disclosure. The library grant is enforced by Jellyfin regardless of plugin correctness. Prefer the library boundary for anything that matters.

---

## 12. Definition of done

- [ ] Peer authenticates as a scoped non-admin user; cannot see non-granted libraries (verify 401); cannot reach admin endpoints
- [ ] Daily manifest pull succeeds; unreachable peers don't fail the run
- [ ] Remote items browse in a "My Media" entry named after the peer
- [ ] First play downloads-while-streaming, with **working seeks** into undownloaded regions
- [ ] Concurrent direct-play + ffmpeg transcode of the same item produce correct bytes (the hard test — run it explicitly)
- [ ] Second play is fully local, instant, and works with the peer offline
- [ ] Interrupted download resumes
- [ ] Completed item imports into a real library via hardlink with correct metadata; survives cache eviction
- [ ] Peer going away mid-stream fails cleanly, fast, with a clear message
- [ ] Cache respects its size ceiling; never evicts open or imported items

---

## 13. Working notes for the implementer

- The companion HTML has the full evidence trail (exact file paths, code quotes) behind §4. Use it when a constraint seems surprising — every one of them was read out of source, and several contradict older Jellyfin docs and plugin examples.
- **Re-verify §4 on any Jellyfin upgrade.** This version replaced the legacy elevation marker with a role claim, which alone invalidates most existing plugin examples. Pin your target version and re-check.
- Nothing in this design was executed at runtime; all findings are static analysis. The first thing worth doing in Phase 0 is confirming a plugin controller is actually reachable and that auth behaves as described.
- If a constraint in §4 blocks you, do **not** work around it silently — it's load-bearing. Raise it.
