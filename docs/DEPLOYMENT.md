# P2P Share — deployment and pairing

This is the operational guide. The design rationale lives in
[design-decisions.md](design-decisions.md) and [jellyfin-p2p-share-design.html](jellyfin-p2p-share-design.html);
the source-level evidence for the constraints the plugin depends on is in
[jellyfin-12.4-constraints.md](jellyfin-12.4-constraints.md) and [api-contracts-12.4.md](api-contracts-12.4.md).

## Requirements

- **Jellyfin 12.4.x** (the plugin targets `net10.0`, matching the 12.4 packages)
- Peers must be mutually reachable: LAN, VPN, or a public hostname. **There is no NAT
  traversal, no relay, and no central directory** — this is a deliberate non-goal.

## Install

```bash
./build.sh all          # builds, tests, and writes one archive per architecture into dist/
```

That produces a separate archive for each supported architecture:

```
dist/Jellyfin.Plugin.P2PShare_<version>_linux-x64.zip      # x86-64
dist/Jellyfin.Plugin.P2PShare_<version>_linux-arm64.zip    # 64-bit ARM
```

Choose the one matching the Jellyfin host. Check with `uname -m`: `x86_64` → x64, `aarch64` →
arm64. **The two are not interchangeable** — each carries a native SQLite library compiled for
that CPU, and installing the wrong one makes the plugin fail when it first opens its database.

Extract the matching zip into your Jellyfin plugin folder so you end up with:

```
<config>/plugins/P2P Share/Jellyfin.Plugin.P2PShare.dll
<config>/plugins/P2P Share/Microsoft.Data.Sqlite.dll
<config>/plugins/P2P Share/SQLitePCLRaw.*.dll
<config>/plugins/P2P Share/libe_sqlite3.so
```

All five files must be present. Copying only the plugin DLL is a common mistake and produces a
plugin that loads but throws a missing-assembly error the first time it touches its state
database.

Then restart Jellyfin. The plugin appears under **Dashboard → Plugins**, and its configuration
page under **Dashboard → Server → P2P Share**.

## Pairing, step by step

Pairing is symmetric: each side does this once for the other.

### 1. Decide what to share

Grant whole libraries. Grant granularity **stops at the library boundary** — Jellyfin has no
"shared folder" concept. If you want to share only part of a library, create a dedicated library
containing that part and grant that one.

### 2. Create an account for the peer

Create a **non-administrator** user named `peer-<something>`:

- The `peer-` prefix is required. The plugin refuses any other account name on its endpoints, so a
  stray local user or an administrator token cannot read your shared content.
- **API keys will not work.** Jellyfin makes every API key an unconditional administrator, so an
  API key cannot be scoped down to one library. This is why pairing uses a user account.

### 3. Lock the account down

The defaults are permissive, and one default is actively dangerous: **`EnableAllFolders` defaults
to `true`**, which would expose every library. Apply:

```csharp
var policy = new UserPolicy {
    IsAdministrator            = false,
    EnableAllFolders           = false,              // CRITICAL — default is true
    EnabledFolders             = [ sharedLibraryId ],
    EnableRemoteAccess         = true,               // required if the peer is off-LAN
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

`EnableRemoteAccess = true` is required whenever the peer is not on your local network —
Jellyfin's default authorization handler fails any off-LAN request from a user without it.

### 4. Exchange credentials out of band

Give the peer the server URL and dedicated username and password privately.

### 5. Configure the peer

On the receiver, open **Connections** and add a server with the following fields.

| Field | Value |
|---|---|
| Name | A display name such as `Alice`. With multiple peers this labels a folder under Shared. |
| Base URL | `https://alice.example:8920` |
| Server ID | Optional. Jellyfin supplies it on first sign-in. |
| Username / Password | The `peer-*` account the peer created for you |
| Hide items already in my library | Optional. Hides local matches from this peer and skips seasons with no remaining episodes. |

Include the server base path in its URL. The plugin derives a stable device ID for each pairing.
Choose **Save and sync** to apply the connection settings and refresh saved peers.
Scheduled Tasks and `POST /P2PShare/Sync` also work. In `GET /P2PShare/Peers/Status`,
`LastSyncUtc` advances on each successful sync. `ItemCount` counts the latest accepted snapshot.

### 6. Choose the receiving view

For standard Jellyfin clients, enable **Show Shared Movies and Shared Shows in Jellyfin**.
The setting is `EnableNativeLibraries` in the plugin configuration. The peer can stay on 0.2.
Upgrading both ends adds parent metadata, HDR color information and subtitle flags.

- **Access.** Review accounts with access to all libraries before enabling. Grant restricted
  viewers access to Shared Movies and Shared Shows as needed. Keep peer accounts limited to
  the local libraries you intend to export.
- **Storage.** The plugin owns `P2PShare/libraries/` under Jellyfin's plugin configuration
  directory. Keep that directory writable and persistent. Use other paths for local media and
  imports. The generated shortcuts contain no playable URLs, passwords or tokens.
- **Refresh.** Jellyfin indexes changed entries after sync. Metadata and artwork edits preserve
  item paths while the peer's IDs stay stable. An unreachable peer keeps its last catalogue.
  An accepted replacement retires omitted entries, including the final item in a library.
  Hiding local matches is evaluated at sync. Old channel watch positions may remain separate.
- **Rollback.** Turn the option off and choose **Save and sync** before removing the plugin.
  Wait for the scan. Empty library definitions remain so their names and access settings
  survive re-enabling. Remove them in Jellyfin if you no longer want those tiles.
- **Reverse proxies.** Forward the public host and scheme correctly and configure Jellyfin's
  base URL to match the proxy. The browser may open the signed playback URL directly.
  A Docker-only hostname in a client response indicates a proxy or version mismatch.

For the original view, leave the option off. Open **My Media → Shared**. With multiple peers, select a library. The manifest counts
individual episodes, while Shared lists one folder per series. Open a series to see
its seasons, then open a season to check the episodes. Also verify a later page of films.
The first load of a large library can take several minutes while Jellyfin indexes it.
After a local import or a visibility change, reopen Shared to refresh the listing.
The source label uses the dimensions supplied by the peer. Open a file to see the
codec and bitrate, or its size when stream metadata is unavailable. Quality labels
are applied to outgoing responses so older items keep their IDs and watch state.

## Daily operation

- **Manifests refresh daily** (02:00) and once at startup. Unreachable peers are reported and
  skipped; they never fail the run.
- **First play** streams while caching from the beginning. A seek beyond the cached
  prefix relays just that range. The skipped bytes stay uncached.
- **Later plays** work offline for complete, verified files.
- **Cache trimming** runs nightly (04:00). Least-recently-played items go first. Pinned items,
  imported items, and anything currently being watched are never removed.
- **Import** happens on watch-stop (after a short grace period) and in a nightly sweep (03:00).
  The sweep alone is sufficient; the stop event just makes it feel immediate.

## Upload policy

In **Sharing**, select the owner’s libraries and inspect the grants for each dedicated
peer account. Set decimal Mbps for combined traffic, server saves, and catalog and artwork,
both globally and per peer. Zero leaves that rate unrestricted. The total includes traffic
from older peers, which identify all video requests as playback. Concurrent upload slots
apply to media responses. A background save releases its slot between ranges.

Use **Apply sharing settings** to change limits without syncing. Changes to save permission
reach the receiver on the next sync, including HTTP 304. New marked requests are checked at
the owner. Keep grants narrow because playback always exposes the video bytes.

## Import

Import keeps completed files permanently in local libraries. It is independent of the
metadata-only standard libraries. Leave import paths empty for cache-only use.

- Verification always finishes in the cache. Automatic imports try a hardlink and fall back
  to a staged copy on another volume. A copy needs extra space.
- Administrator saves from a title, Transfers or the private playlist are explicit and
  independent of automatic import settings. A waiting job survives restart. Retry an interrupted
  transfer in Transfers. Dismiss only clears its history.
- **Naming** follows Jellyfin's conventions:
  - Movies → `ImportFolder/Some Film (1999)/Some Film (1999).mkv`
  - Episodes → `ImportFolder/A Show/Season 01/A Show S01E02.mkv`
- **Dry run first.** Turn on *Dry run* and use **GET `/P2PShare/Import/Plan`** to see the exact
  generated path for every item before anything is written.
- **Auto-import consumes permanent storage.** New peers default to off. Each peer has a size
  cap. Imported items are exempt from eviction.

## Security notes

- **The library grant is the security boundary**, enforced by Jellyfin server-side. Plugin-level
  filtering is a convenience layer only; a bug there is a disclosure, a bug in the library grant
  is not. Prefer the library boundary for anything that matters.
- **Peer endpoints reject API keys and administrator accounts.** Only `peer-*` accounts may read
  shared bytes.
- **Tokens never expire.** There is a token per (user, device) and no per-token revoke endpoint.
  To revoke access: change the `peer-*` account's password, or disable/delete the user.
- **Embedded subtitles only.** Sidecar `.srt`/`.ass` files are deliberately not shared, because
  the blob route serves one original file and will not serve separate sidecars. **Mux subtitles
  into the container** if you want them shared.
- **No cache encryption.** Cached media sits in the clear; use full-disk encryption. This was
  considered and rejected deliberately — it fights range serving and the key would have to live on
  the same box anyway.
- `peers.json` holds peer passwords and is written with owner-only permissions. It is the only
  place secrets are stored.

## Troubleshooting

| Symptom | Likely cause |
|---|---|
| Peer's library missing from "My Media" | Peer account is not named `peer-*`, or sharing is disabled on their side. |
| `403` on `/P2PShare/Manifest` | Sharing is off, no library is granted, or the account is not a `peer-*` account. |
| Peer sees libraries you did not grant | `EnableAllFolders` is still `true` on their account. It defaults to true — set it false. |
| Playback fails immediately | Peer unreachable. Cached items still work; uncached ones fail fast by design rather than hanging. |
| Import lands nothing | Check `/P2PShare/Import/Plan`; a missing series name or season/episode number blocks TV naming by design. |
| Blurry picture | Compare the source dimensions and video bitrate in the playback source with the output in Playback Info. A width of 720 pixels alone does not mean 720p. If the peer supplies no dimensions, the listing shows **Quality unknown**. |
| Unexpected transcode | Check the transcode reason and selected subtitle. A client that cannot display embedded bitmap subtitles may need to burn them into the picture. Compare playback with subtitles off. |

## Verification status

Everything in `docs/` about Jellyfin's internals was read out of the **v12.4 source**, not assumed;
[jellyfin-12.4-constraints.md](jellyfin-12.4-constraints.md) records the file-by-file evidence. The
plugin builds against the real 12.4 packages with warnings-as-errors, and 241 unit tests cover
range parsing, the concurrent-reader cache coordinator, content identity, import naming and
routing, hardlinking, manifest round-tripping, and channel series grouping.

**Exercised at runtime:** the plugin has been run against the two-instance Docker rig in `docker/`
(two real Jellyfin 12.4 servers sharing media with each other), which is also what
`docker/acceptance-test.sh` automates. That testing found several bugs which static analysis had
not predicted — all fixed, each now covered by a regression test.

**Not yet established:** production readiness. Playback, import, and cache behaviour are validated
on the rig, not in a real deployment, and the definition of done in
[design-decisions.md](design-decisions.md) §10 has not been signed off item by item. Treat this as
working software that needs a careful trial, not as battle-tested.
