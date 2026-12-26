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

Give the peer the username, password, and your **Server ID** (Dashboard → Server ID). Do not send
them through the plugin.

### 5. Configure the peer

On each side, add a peer with:

| Field | Value |
|---|---|
| Name | A display name such as `Alice`. With multiple peers this labels a folder under Shared. |
| Base URL | `https://alice.example:8920` |
| Peer server ID | The peer's Server ID — used to keep your session distinct from other peers' |
| Username / Password | The `peer-*` account the peer created for you |

The **peer server ID matters**: Jellyfin permits only one token per (user, device), so a shared
device id would make two peers evict each other's sessions. The plugin derives a stable, distinct
device id per peer.

Save the configuration. To sync immediately, run **Sync shared item manifests from peers**
in Scheduled Tasks or use the admin endpoint `POST /P2PShare/Sync`. Check the result in
`GET /P2PShare/Peers/Status`, then open **My Media → Shared**. A single peer's titles
appear directly in Shared. With several peers, choose the relevant library folder.

The manifest includes individual episodes. The first page in Shared lists series and
season folders, so its total may differ. Verify a later page and open a season as well.
The first load of a large library can take several minutes while Jellyfin indexes it.

## Daily operation

- **Manifests refresh daily** (02:00) and once at startup. Unreachable peers are reported and
  skipped; they never fail the run.
- **First play** of a remote item downloads from the peer while streaming. Seeking into
  not-yet-downloaded regions triggers a targeted fetch for exactly that interval.
- **Later plays** are local and instant, and keep working if the peer goes offline.
- **Cache trimming** runs nightly (04:00). Least-recently-played items go first. Pinned items,
  imported items, and anything currently being watched are never removed.
- **Import** happens on watch-stop (after a short grace period) and in a nightly sweep (03:00).
  The sweep alone is sufficient; the stop event just makes it feel immediate.

## Import

Completed downloads can be hardlinked into a real library, so they become normal library items
that scrape and appear alongside your own media.

- **Hardlink, never move.** A move would break the cache proxy's URL for any in-flight stream.
  On the same filesystem a hardlink costs zero extra bytes.
- **Cross-device** is detected up front; the plugin copies and logs it clearly, and still never
  moves.
- **Naming** follows Jellyfin's conventions:
  - Movies → `ImportFolder/Some Film (1999)/Some Film (1999).mkv`
  - Episodes → `ImportFolder/A Show/Season 01/A Show S01E02.mkv`
- **Dry run first.** Turn on *Dry run* and use **GET `/P2PShare/Import/Plan`** to see the exact
  generated path for every item before anything is written.
- **Auto-import consumes permanent storage.** It is on by default per peer, with a per-peer size
  cap, and imported items are permanently exempt from eviction. Otherwise a cache ceiling silently
  becomes a full disk.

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
| Whole-file transcodes instead of direct play | The manifest's stream metadata did not match the client profile, or the source codec is unsupported. DirectStream (remux) is disabled server-wide in Jellyfin 12.x, so the fallback is a full transcode. |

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
