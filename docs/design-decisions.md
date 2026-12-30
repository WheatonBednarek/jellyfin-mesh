# Design decisions and constraints

The settled design for the P2P Share plugin, and the constraints it must not violate.

> **Provenance.** This document replaces `HANDOFF.md`, which was a *handoff brief* written before
> any code existed — addressed "for the implementing agent", with a status line reading "design
> settled; no code written yet". That brief did its job: the plugin was implemented from it. It was
> then left in the repository, where its stale framing and 155 cross-references from source
> comments made it look permanent. The still-live content was moved here; the scaffolding around it
> (build order, phase plan, "open questions", working notes for the implementer) was dropped
> because the work it describes is done.
>
> Sections are numbered as before, so existing "§N" references in code comments still resolve. The
> old §1, §10, §13 and parts of §9 described a *plan* and are deliberately gone; where a code
> comment cites a removed section, that check has been completed and the comment now states the
> fact directly.

## 1. Non-goals — do not build these

- Two-way library synchronisation
- Watch-progress / watched-state sync (would need conflict resolution + peer write access)
- NAT traversal, hole punching, relays, DHT, any central directory. Peers must be mutually
  reachable (LAN/VPN/public hostname).
- Content pre-seeding, background mirroring, prefetch of any kind
- Multi-peer racing / load balancing / mid-stream failover
- Cache encryption at rest (considered and rejected — see §7)
- Subtitle sidecar (`.srt`/`.ass`) sharing — **embedded subtitles only** (see §6)

## 2. Settled design decisions

Do not re-litigate these without a good reason; they were each decided deliberately.

| # | Decision | Detail |
|---|---|---|
| 1 | **Choose a receiving view** | Keep `IChannel` for existing installs and unsupported kinds. Optionally index metadata-only movie and TV libraries for clients that omit channels. |
| 2 | **Reuse existing Jellyfin APIs wherever possible** | Only **two** endpoints are genuinely new (see §5). |
| 3 | **Grant an existing library directly** | `UserPolicy.EnabledFolders` takes library GUIDs. Create a new library *only* to share a subset. |
| 4 | **One non-admin user per peer** | Because API keys can't be scoped. |
| 5 | **Cache proxy is Range-aware and served over HTTP** | Mandatory — a growing file cannot be served as `Protocol.File` (see §3.2). |
| 6 | **Content-hash cache keys** | Dedupe identical bytes across peers. |
| 7 | **Embedded subtitles only** | Sidecars are ignored. Document that peers must mux subtitles into the container. |
| 8 | **Multi-peer: pick one, deterministically** | First reachable in configured order serves the whole item. No racing. |
| 9 | **No prefetch** | Nothing is fetched except in response to a play. |
| 10 | **No cache encryption** | Rejected. |
| 11 | **Import by publishing into the library** | Triggered on playback-stop + a nightly sweep (see §5). Superseded the original hardlink design — see the note in §5. |
| 12 | **Per-peer duplicate handling** | Preserve existing preferences. New dashboard peers start with hiding selected. |

## 3. Verified constraints — these are not negotiable

Every item here was read out of Jellyfin's source, not assumed. Ignoring any of them produces bugs
that look like player or network problems. Re-verified against v12.4 in
[jellyfin-12.4-constraints.md](jellyfin-12.4-constraints.md); **re-verify on every Jellyfin upgrade.**

### 3.1 `MediaSourceInfo` fields that decide whether playback works

| Field | Required value | Why |
|---|---|---|
| `Protocol` | `Http` | Selects Jellyfin's proxy path. `File` hits `PhysicalFileResult`, which trusts on-disk length. |
| `IsRemote` | **`false`** | If `true`, `ForceRemoteSourceTranscoding` can hard-disable direct play *and* direct stream; audio may 302-redirect to the raw URL, bypassing the cache entirely. |
| `Path` | must **not** contain `.m3u` | `MediaSourceManager.SupportsDirectStream` forces support off on that substring. |
| `Bitrate` | always populate | `IsBitrateLimitExceeded` substitutes 40 Mbps when absent → unintended transcode. |
| `MediaStreams` | populate fully, real indices | Missing video/audio streams or `Index == -1` reads as "unprobed" → triggers a metadata refresh/probe against the peer. |
| `RunTimeTicks` | populate | Drives the seek bar and clamps transcode `-ss`. |
| `Id` | populate | Clients echo it as `MediaSourceId`; normalization relies on it. |
| `Container` | populate | Matched against the client profile; wrong value → unnecessary transcode. |

`SupportsDirectPlay`/`SupportsTranscoding`/`SupportsDirectStream`/`SupportsProbing` default to
`true` in the ctor — you generally don't need to set them.

**Note:** DirectStream (remux) is disabled server-wide (`options.EnableDirectStream = false` in
`MediaInfoHelper`). Plan for **DirectPlay or full transcode** only.

### 3.2 Why the cache must be served over HTTP by our own controller

- **Local file** → `PhysicalFileResult { EnableRangeProcessing = true }`. ASP.NET Core computes
  ranges against the file's **current on-disk length**. For a still-growing file, a seek past the
  downloaded region returns a short read, and the length contract shifts under the client.
- **"Infinite" stream** → `ProgressiveFileStream`, which refuses to seek: `CanSeek => false`, and
  `Length`/`Position`/`Seek` all throw `NotSupportedException`.
- **There is no `.part` handling anywhere in Jellyfin.** No growing-file-aware static file server
  exists.

**Therefore:** never expose the in-progress file as `Protocol.File`. Publish `Protocol.Http`
pointing at the Range-aware endpoint, which resolves not-yet-downloaded ranges by fetching them
from the peer.

Jellyfin is a transparent relay for `Protocol.Http` sources:
`FileStreamResponseHelpers.GetStaticRemoteStreamResult` forwards the client's `Range` header
upstream and mirrors back the status, `Content-Range`, `Content-Length` and `Accept-Ranges`. If the
headers lie, seeking breaks.

### 3.3 Two independent consumers will hit the stream endpoint

- **Direct play** → Jellyfin relays via `FileStreamResponseHelpers`.
- **Transcode** → **ffmpeg** fetches the URL directly (`EncodingUtils.GetInputArgument` passes the
  raw URL as `-i`), issuing its own range requests and seeks.

Both can be active **at once** on the same `cacheKey`. The proxy must tolerate concurrent,
independent readers — the single highest-risk area of the build.

### 3.4 How to serve bytes at all

- Plugin controllers are **auto-registered** as MVC application parts, so a plain controller is the
  supported way to serve bytes.
- `IChannel` + `IRequiresMediaInfoCallback` supplies **metadata only** — the paired
  `ChannelDynamicMediaSourceProvider.OpenMediaSource` throws `NotImplementedException`.
- `IMediaSourceProvider` is the hook for injecting sources into real items (not needed with a
  channel).
- `src/Jellyfin.LiveTv/TunerHosts/SharedHttpStream.cs` is the closest prior art (downloads to a
  temp file while serving, exposes it via `Protocol.Http`). Useful for the concurrent-write/read
  pattern, but its serving route is hardcoded, keyed to Jellyfin's own open-streams dictionary, and
  non-seekable — it cannot be reused.

### 3.5 Auth model (drives the whole pairing design)

- Admin access is an ASP.NET **role claim**, not the old `IRequiresElevation` marker. **Older
  plugin examples are stale for this version.**
- `CustomAuthenticationHandler` assigns `Administrator` unconditionally when `IsApiKey` — so
  **API keys cannot be scoped.** This is why pairing uses user accounts.
- `UserPolicy.EnabledFolders` is a `Guid[]` of library IDs, enforced server-side: `ItemsController`
  returns **401** for a non-granted library (`!item.IsVisible(user)`).
- **`UserPolicy` ctor defaults are permissive** — `EnableAllFolders = true`,
  `EnableContentDownloading = true`, `EnableRemoteAccess = true`. **`EnableAllFolders = false` must
  be set explicitly** or the peer sees everything.
- `DefaultAuthorizationHandler` fails any non-API-key request when `!isInLocalNetwork &&
  !user.HasPermission(EnableRemoteAccess)`. A remote peer **needs `EnableRemoteAccess = true`**.
- **Tokens never expire.** Revocation = row deletion, or changing the password / disabling the user.
- **One token per (UserId, DeviceId)** — a shared constant device id makes peers evict each other.
  Each peer needs a stable, distinct `DeviceId`, derived from the peer's own server ID.
- **No per-token revoke endpoint exists.** Operationally: rotate by changing the password.
- **Plugin controllers are NOT `[Authorize]` by default.** Tokens must be validated explicitly on
  every peer-facing endpoint, including blob and stream routes.
- **No "shared folder" concept exists in Jellyfin.** Grant granularity stops at the library
  boundary.

## 4. API surface — reuse first

**Only two endpoints are genuinely new.** `GET /Items?parentId=<lib>&recursive=true&fields=MediaStreams`
returns stream metadata, so most of the catalogue needs no custom endpoint.

| Need | Endpoint | Status |
|---|---|---|
| Authenticate peer | `POST /Users/AuthenticateByName` | reuse |
| List peer's items | `GET /Items?...&fields=MediaStreams` | reuse |
| Item metadata / artwork | `GET /Items/{id}`, `GET /Items/{id}/Images/{type}` | reuse |
| Catalogue + content hash | `GET /P2PShare/Manifest` | plugin |
| Handshake / capabilities | `GET /P2PShare/Info` | plugin |
| **Original file bytes with ranges** | `GET`/`HEAD /P2PShare/Blob/{itemId}` | **required** |
| **Local Range-aware cache proxy** | `GET`/`HEAD /P2PShare/Stream/{cacheKey}` | **required** |

**Why `/Videos/{id}/stream` cannot replace the blob endpoint:** it resolves the item through the
*owner's* library and runs bytes through Jellyfin's own pipeline — inheriting the owner's transcode
decisions, and (because remux is disabled) potentially yielding a full re-encode rather than the
original file. It also cannot serve an arbitrary byte range of the original or verify integrity
against the catalogue hash.

## 5. Playback, caching, and import

### 5.1 First play (uncached)

1. User plays a remote item from the shared channel.
2. Plugin returns `MediaSourceInfo` per §3.1, `Path` → `/P2PShare/Stream/{cacheKey}`.
3. Jellyfin decides direct-play vs transcode from the supplied streams — **no probe against the peer**.
4. Jellyfin proxies the client request (forwarding `Range`) to the endpoint.
5. For linear playback the proxy waits for up to 256 KiB, then serves flushed bytes from
   the growing file. Readers at the current end wait for the next append. One writer
   reads ahead in windows of up to 64 MiB inside the response bounds. A cancelled reader
   can leave without cancelling a different reader's download.
6. For a seek beyond the cached prefix the proxy requests the exact interval, checks
   the peer's 206 response and relays it without writing a hole. Subsequent linear
   playback can still complete the cache from its original end.

The proxy reports the original length on HEAD without downloading media. GET returns
200 for the whole file or 206 for a single range. If a legacy manifest omits the size,
the first GET probes one byte to discover the total before promising a response length.

### 5.2 Cache lifecycle

- Path: `<cache>/<sha256>.part` → verify hash → atomic `rename()` to final name.
- Resumability: contiguous extent is recoverable from the `.part` file's length; no separate index.
- Eviction: LRU by last-played, configurable ceiling, pinning supported, **never evict while a
  stream is open, and never evict an imported item**.
- A peer's item disappearing from the manifest marks it **stale, not deleted**. A complete cache
  file keeps working even if the peer never returns.

### 5.3 Import into a real library

"Watch it and it moves into my library" requires **real, scan-indexed files**, because a Jellyfin
library *is* a set of folders on disk.

**Mechanism — publish, do not hardlink.** The completed file is placed into the import folder and
read back from there, so the bytes are renamed once with no second copy. This **supersedes** the
original hardlink design: hardlinking avoided a copy but made the import target's mount layout
load-bearing, because a hardlink cannot cross a Docker mount root — measured on this host, it fails
with `EXDEV` even between two mounts backing the identical host directory — so the plugin silently
fell back to copying and duplicated several GB. Publishing by rename removes the constraint.

**Triggers (both):**

1. **On `PlaybackStopped`** → check that `cacheKey` after a short grace period. This fires when the
   *user* stops, which is not necessarily when the *download* finished — treat it as "check now",
   not "move now".
2. **Nightly sweep** → catches what the event misses: abandoned downloads, completions after the
   user left, server restarts. **This alone is sufficient**; the stop event is a latency
   optimisation.

**Guard conditions before any import (all required):**

- Cache entry is `complete` and hash-verified
- No active session has it in `NowPlayingItem`
- No background backfill is still writing it

**Naming** follows Jellyfin's convention: `Some Film (1999)/Some Film (1999).mkv`; TV needs
`Season 01/S01E02.ext`. `GET /P2PShare/Import/Plan` is the dry-run view showing generated paths
before committing.

**Auto-import consumes permanent storage.** On by default per peer, with a per-peer size cap, and
imported items are permanently exempt from eviction. Otherwise a size ceiling silently becomes a
full disk.

### 5.4 Duplicates

Local and remote entries keep separate identities. Matching uses title-specific provider IDs
and a conservative title/year or episode fallback. The per-peer setting controls visibility.
A managed shortcut is excluded from ownership checks so it cannot hide itself on the next sync.

### 5.5 Standard libraries on Jellyfin 12.4

Clients that skip channels need ordinary Movie, Series, Season and Episode records.
Sync writes NFO metadata and comment-only shortcuts in a private, plugin-owned tree.
Jellyfin indexes them with its normal scanner. The shortcut path depends on peer identity
and item ID, so a plot edit does not create another watch-history entry. A root marker
keeps `Folder.IsLibraryFolderAccessible` true when the last title goes away.

`MediaSourceManager.GetPlaybackMediaSources` forces a remote probe for every .strm
before asking dynamic providers and retains the original static source. The plugin
wraps Jellyfin's singleton and handles only its own markers. It provides exact stream
indices, the native item ID, a fresh signed HTTP URL and the user's playback permissions.
The client response filter publishes the request-facing origin and base path for signed
sources. This matters when ffmpeg can reach an internal container IP but the browser cannot.
Check these integration points and run `docker/native-smoke.py` on any server upgrade.

## 6. Decisions already made — don't redo this thinking

- **Subtitles: embedded only.** Sidecar `.srt`/`.ass` on the peer are ignored by the download route.
- **Multi-peer: pick one peer** (first reachable, configured order) for the whole item.
- **Prefetch: none.**
- **Cache encryption: rejected.** The threat model is weak (files sit on an operator-controlled box;
  the key must live there too for unattended playback), and it fights range serving — whole-file
  encryption breaks seeks, per-block needs an index and alignment layer. Full-disk encryption is the
  right answer and is orthogonal. **Do not add this to the backlog.**
- **Channel naming:** never surface the word "channel" in the UI. Render as "Alice's Library".

## 7. Risk register — ordered by likelihood of biting you

| Risk | Severity | Mitigation |
|---|---|---|
| **Concurrent readers of one growing file** (client direct play + ffmpeg transcode) | **High** | A real per-key reader coordinator with locking and offset-aware writes. Retrofitting is painful. Most likely source of subtle corruption. |
| ffmpeg issues arbitrary seeks at the endpoint | High | Endpoint must tolerate non-linear read patterns, not just sequential. |
| Naming-convention errors on import | Medium | Dry-run view; deliberate collision/special-char handling. |
| Import target on another filesystem | Medium | Detect up front; explicit fallback; never silently lose the file. |
| DirectStream/remux disabled → more transcodes than expected | Medium | Get manifest stream metadata right so DirectPlay succeeds whenever legitimate. |
| Peer offline at play time | Medium | Cached items work; uncached must **fail fast and clearly**, never hang the player. |
| No token expiry / no per-token revoke | Medium | Document rotating via password change. |
| Manifest scale | Low | A few thousand items ≈ few MB. Full pull first; add `?since=` only if measured. |

## 8. Data model

Two stores, deliberately separate.

**`peers.json`** (secrets live only here; owner-only permissions): `cachePath`,
`cacheLimitBytes`, per-peer `{serverId, name, baseUrl, username, password, deviceId, accessToken,
enabled}`, plus share config `{enabled, libraryIds, maxConcurrentUploads}`.

**`state.db`** (SQLite):

- `manifest_item(cache_key PK, peer_server_id, peer_item_id, name, kind, run_time_ticks,
  size_bytes, container, bitrate, payload_json, first_seen_at, last_seen_at)`
- `cache_entry(cache_key PK, state, part_path, final_path, bytes_present, total_bytes, verified_at,
  last_played_at, pinned)`
- `peer_state(server_id PK, last_sync_at, last_error, reachable, manifest_etag)`

`state` ∈ `absent | partial | complete | corrupt`. `last_seen_at` supports the stale-not-deleted rule.

## 9. Pairing runbook

Documented for users in [DEPLOYMENT.md](DEPLOYMENT.md). In brief: grant an existing library (or
create a dedicated one to share a subset), create a **non-admin** user named `peer-*` per peer,
apply a locked-down `UserPolicy` with **`EnableAllFolders = false`** (mandatory — the default is
`true`), exchange credentials out of band, then Sync. The peer's library appears in "My Media" named
after the peer.

Optionally the plugin can filter items *beyond* the library grant (e.g. "share only items tagged
`shareable`"). Treat this as a **convenience layer only** — it is enforced by plugin code, so a bug
is a disclosure. The library grant is enforced by Jellyfin regardless of plugin correctness.

## 10. Verification status

The design constraints above are static analysis of Jellyfin's source, re-verified for v12.4 in
[jellyfin-12.4-constraints.md](jellyfin-12.4-constraints.md). The plugin builds against the real 12.4 packages with
warnings-as-errors, the unit suite passes, and it has been exercised against the two-instance Docker
rig — where several bugs were found that static analysis had not predicted, and each is now covered
by a regression test.

What the runtime testing did **not** establish is production readiness: playback, import, and cache
behaviour are validated on the rig, not in a real deployment.
