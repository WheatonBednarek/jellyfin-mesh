# Jellyfin P2P Share

A Jellyfin plugin that lets independent Jellyfin instances **share** media with each other —
lazily, on demand, without mirroring or syncing.

Each instance publishes a daily **manifest** of what it is willing to serve. Remote items appear
in the other instance as a channel in "My Media", named after the peer ("Alice's Library"). When
a user presses play on a remote item, the plugin **downloads from the peer while streaming**;
the completed file is **cached** locally, so later watches are local and keep working with the
peer offline. Completed downloads can then be **imported** into a real Jellyfin library, where
they scrape and behave like any other library item.

The project's internal name is *jellyfin-mesh*; the plugin itself is `P2P Share`
(`Jellyfin.Plugin.P2PShare`).

## How it works

1. **Share** — you grant whole libraries to a dedicated non-admin account, one per peer.
2. **Manifest** — each side pulls the other's catalogue daily and at startup.
3. **Browse** — the peer's items render in a channel, with artwork proxied through the peer.
4. **Play** — the client requests a locally-served URL; the plugin fetches the missing byte
   ranges from the peer while relaying them to the client.
5. **Cache** — the file is written to a `.part` file, hash-verified on completion, then renamed.
6. **Import** — on playback stop or a nightly sweep, the finished file is published into a
   library so it becomes a normal library item.

**Auth** uses dedicated non-admin Jellyfin **user accounts**, one per peer, named `peer-*`.
API keys are unusable here because Jellyfin makes every API key an unconditional administrator,
so an API key cannot be scoped down to a single library.

## Requirements

- **Jellyfin 12.4.x** — the plugin targets `net10.0`, matching the 12.4 packages.
- **.NET SDK 10** to build (the repo pins a local SDK home and NuGet cache).
- Peers must be **mutually reachable** — LAN, VPN, or a public hostname.

There is no NAT traversal, no hole punching, no relay, and no central directory. That is a
deliberate non-goal, not a missing feature.

## Install

### Manual install (works today)

```bash
./build.sh all
```

That writes one archive **per architecture** into `dist/`:

```
dist/Jellyfin.Plugin.P2PShare_<version>_linux-x64.zip      # x86-64 (most Docker hosts, Intel/AMD)
dist/Jellyfin.Plugin.P2PShare_<version>_linux-arm64.zip    # 64-bit ARM (Raspberry Pi 4/5, Apple Silicon VMs, Ampere)
```

Pick the one matching the machine running Jellyfin (`uname -m`: `x86_64` → x64, `aarch64` →
arm64). There is no auto-detecting "universal" archive — see the packaging note below. Extract it
into the plugin folder; the archive contains the plugin, its managed SQLite dependencies, and the
native SQLite library for that architecture:

```
<config>/plugins/P2P Share/Jellyfin.Plugin.P2PShare.dll
<config>/plugins/P2P Share/Microsoft.Data.Sqlite.dll
<config>/plugins/P2P Share/SQLitePCLRaw.*.dll
<config>/plugins/P2P Share/libe_sqlite3.so
```

Then restart Jellyfin. The plugin appears under **Dashboard → Plugins**, and its configuration
page under **Dashboard → Server → P2P Share**.

Three packaging details are load-bearing and are handled by the `.csproj` and `build.sh`:

- Jellyfin's own assemblies are **pruned** from the output. Loading duplicate copies of them into
  the server process causes type-identity failures.
- The native SQLite library is **flattened** to the plugin root and the multi-RID `runtimes/`
  tree is removed. Jellyfin enumerates every `*.dll` under the plugin folder, tries to load each
  one, and disables the **entire plugin** on the first Windows native library it hits.
- Because of that same enumeration, the archives are built **one architecture at a time**: the
  Windows native is `e_sqlite3.dll`, so an archive containing more than one platform's native
  library would disable the plugin. `build.sh` packages each RID separately and fails the build
  if an archive holds the wrong or more than one native library.

### Plugin repository install (planned — not yet published)

Jellyfin's built-in installer can install and update plugins from a **custom repository**.
**Dashboard → Plugins → Repositories → +** takes a `Name` and a `Url`, and the catalogue then
offers the plugin with automatic update detection.

**The URL must point at a `manifest.json`, not at a git repository.** Jellyfin does exactly one
thing with it — `GET` the URL and deserialize the body as a JSON array
(`InstallationManager.GetPackages`) — so a `github.com/...` page URL returns HTML and fails as a
`JsonException`, and a `git://` URL fails scheme validation. Both are caught and logged as
"cannot locate the plugin manifest", which surfaces as a silently empty catalogue. GitHub is
therefore the *host*, and the URL you give Jellyfin is the **raw** file:

```
https://raw.githubusercontent.com/<owner>/jellyfin-mesh/main/manifest.json
```

The manifest is a self-contained index — no relative paths are resolved, so every `sourceUrl` must
be absolute:

```json
[
  {
    "guid": "7f3a1c62-9d84-4b21-8e57-2c6d0f9a4b13",
    "name": "P2P Share",
    "description": "Share media between independent Jellyfin instances.",
    "overview": "Lazy peer-to-peer media sharing between Jellyfin servers",
    "owner": "your-github-username",
    "category": "General",
    "versions": [
      {
        "version": "0.1.0.0",
        "changelog": "Initial release.",
        "targetAbi": "12.4.0.0",
        "sourceUrl": "https://github.com/<owner>/jellyfin-mesh/releases/download/v0.1.0.0/Jellyfin.Plugin.P2PShare_0.1.0.0_linux-x64.zip",
        "checksum": "<md5 of that zip>",
        "timestamp": "2026-12-23T00:00:00Z"
      }
    ]
  }
]
```

Four fields are load-bearing, and each fails quietly if wrong:

| Field | Must be | Why |
|---|---|---|
| `guid` | `7f3a1c62-9d84-4b21-8e57-2c6d0f9a4b13` | Must match `Plugin.Id`. It is how Jellyfin recognises an installed copy and offers updates. |
| `name` | `P2P Share` | Used verbatim as the install **folder** (`Path.Combine(PluginsPath, package.Name)`), so it must match where the plugin is installed. |
| `targetAbi` | `12.4.0.0` | **A minimum, not a maximum.** The check is `if (ApplicationVersion >= targetAbi) keep; else remove` — a server *older* than this hides the version. |
| `checksum` | MD5 of the zip | Verified as `MD5` (case-insensitive). Not SHA-256. |

`targetAbi` is the sharp edge: it is the plugin's `net10.0` / Jellyfin 12.4 requirement, and
getting it wrong makes the version disappear from the catalogue with no error shown anywhere.

**This route is not live.** Publishing it still needs, per release:

1. A GitHub Release carrying the per-architecture archives (`./build.sh all` already builds them —
   but `dist/` is gitignored, so they must be uploaded as release assets).
2. The **MD5** of that exact zip written into the manifest.
3. `manifest.json` committed to the repository, with `<owner>` replaced by the real account. This
   repository has **no git remote configured yet**, so the host is not yet determined.
4. A version bump in `Jellyfin.Plugin.P2PShare.csproj` (currently pinned at `0.1.0.0`), since
   Jellyfin keys updates off the `version` field and will not reinstall an identical one.

**Open question for this route:** Jellyfin's repository manifest has no architecture selector —
a `versions` entry carries one `sourceUrl` and one `checksum`. So a repository install can only
ever offer one architecture; the others stay manual downloads from the GitHub Release. Publishing
the repository would mean choosing which architecture it serves (x64, as the common case) and
documenting that ARM users must install manually. This is unresolved because the route is not yet
live.

Until then, use the manual install above. The two are not exclusive: a repository install still
lands in the same `plugins/P2P Share/` folder, so moving between them later does not orphan an
existing install.

## Build and test

Everything is kept inside the repository — the NuGet cache, the dotnet home, and a local ASP.NET
runtime if the system one is missing — so nothing global is touched.

```bash
./build.sh          # build the plugin
./build.sh test     # build + run the test suite
./build.sh all      # build, test, and package dist/Jellyfin.Plugin.P2PShare_<version>.zip
```

To run a single test:

```bash
TEST_FILTER=RangeParsing ./build.sh test
```

The build is warnings-as-errors, and a packaged release **fails loudly** if the plugin assembly or
the native SQLite library is missing from the output — a silently incomplete artifact would look
like a successful release.

## Pairing

Pairing is symmetric: each side does this once for the other. The full operational runbook,
including the locked-down `UserPolicy` you must apply, is in
[docs/DEPLOYMENT.md](docs/DEPLOYMENT.md).

In short:

1. Decide what to share. Grant granularity **stops at the library boundary** — share a whole
   library, or make a dedicated library for the subset you want to share.
2. Create a **non-administrator** account named `peer-<something>`. The `peer-` prefix is
   required; the plugin refuses any other account name on its endpoints.
3. Lock the account down. **`EnableAllFolders = false` is mandatory** — it defaults to `true`,
   which would expose every library.
4. Exchange the username, password, and your Server ID out of band.
5. Enter those on the configuration page and press **Sync**.

## Operating it

| Task | Schedule | What it does |
|---|---|---|
| Manifest sync | Daily 02:00 + startup | Pulls every enabled peer's catalogue. Unreachable peers are reported and skipped; they never fail the run. |
| Cache eviction | Daily 04:00 | Trims the cache to its ceiling, least-recently-played first. Never removes pinned, imported, or currently-watched items. |
| Import sweep | Daily 03:00 | Imports completed downloads that the stop event missed. The sweep alone is sufficient; the stop event is a latency optimisation. |

Useful admin endpoints (all require elevation):

| Endpoint | Purpose |
|---|---|
| `GET /P2PShare/Status` | Overall plugin and cache status |
| `POST /P2PShare/Sync` | Force a manifest sync |
| `GET /P2PShare/Peers/Status` | Per-peer reachability and last error |
| `GET /P2PShare/Import/Plan` | **Dry run** — the exact path each item would be written to |
| `POST /P2PShare/Import/Run` | Run the import now |
| `GET /P2PShare/Diagnostics/Fetches` | In-flight peer fetches |

The peer-facing surface is deliberately small — only two endpoints are genuinely new:

| Endpoint | Auth | Purpose |
|---|---|---|
| `GET /P2PShare/Manifest` | `peer-*` account | The shared catalogue |
| `GET /P2PShare/Info` | `peer-*` account | Handshake / capabilities |
| `GET\|HEAD /P2PShare/Blob/{itemId}` | `peer-*` account | Original file bytes, Range-aware |
| `GET\|HEAD /P2PShare/Stream/{cacheKey}` | stream token | Local Range-aware cache proxy |
| `GET /P2PShare/Image/...` | stream token | Artwork, proxied and cached |

## Using it

- **First play** downloads from the peer while streaming. Seeking into not-yet-downloaded regions
  triggers a targeted fetch for exactly that interval.
- **Later plays** are local and instant, and keep working if the peer is offline.
- **Import** turns a completed download into a real library item. Turn on **Dry run** and check
  `/P2PShare/Import/Plan` to see the generated paths before anything is written.
- **Auto-import consumes permanent storage.** It is on by default per peer, with a per-peer size
  cap, and imported items are permanently exempt from eviction. Otherwise a cache ceiling
  silently becomes a full disk.

Movies import as `Some Film (1999)/Some Film (1999).mkv`; episodes as
`A Show/Season 01/A Show S01E02.mkv`. A series name or season/episode number that cannot be
determined blocks TV naming by design, rather than guessing.

## Deliberate non-goals

Do not expect these, and do not add them without reading the design doc first:

- Two-way library synchronisation, or watch-progress/watched-state sync
- NAT traversal, hole punching, relays, DHT, or any central directory
- Pre-seeding, background mirroring, or prefetch of any kind
- Multi-peer racing, load balancing, or mid-stream failover — one peer serves a whole item
- Cache encryption at rest (rejected: it fights range serving, and the key would have to live on
  the same box anyway — use full-disk encryption)
- Subtitle **sidecars**. Embedded subtitles only; **mux subtitles into the container** to share them.
- Hiding duplicates. Local and remote copies are separate entries; there is an optional
  "you may already own this" badge, but items are never auto-hidden or auto-merged.

## Repository layout

```
src/Jellyfin.Plugin.P2PShare/
  Plugin.cs, ServiceRegistrator.cs   Entry points; all DI registration
  Api/                               Controllers: peer-facing, stream proxy, admin
  Channel/                           PeerChannel — remote items in "My Media"
  Manifest/                          Catalogue build, sync task, share config, identity
  Cache/                             The core risk area: store, reader coordinator, eviction
  Import/                            Import planner, service, hardlink, playback-stop watcher
  Peers/                             Peer HTTP client, auth, access validation, upload limiter
  Storage/                           Paths, SQLite state store, single-run guard
  Configuration/                     Config model + the embedded config page
test/Jellyfin.Plugin.P2PShare.Tests/ xunit.v3 suite
docker/                              Two-instance Jellyfin 12.4 test rig (alice + bob)
docs/                                Deployment runbook and design evidence
```

## Tests

The suite runs on xunit.v3 via Microsoft.Testing.Platform. It covers range parsing, the
concurrent-reader cache coordinator, content identity, import naming and routing, hardlinking,
manifest round-tripping, channel series grouping, stream tokens, and DI registration — plus
regression tests for bugs found at runtime.

Several tests exist specifically because a bug was found by exercising the plugin against two
live Jellyfin instances, which is why `docker/` matters as much as `test/`.

## Docker test rig

Two independent Jellyfin 12.4 instances with the plugin installed, each with its own config,
cache, and media. They share media with each other.

```bash
docker compose -f docker/docker-compose.yml up -d
docker compose -f docker/docker-compose.yml logs -f alice
docker compose -f docker/docker-compose.yml down -v
./docker/acceptance-test.sh
```

- alice → `http://127.0.0.1:18096`
- bob → `http://127.0.0.1:18097`

Ports 18096/18097 are used deliberately instead of Jellyfin's default `8096`, which is taken on
the authoring host. The rig uses host networking with distinct ports: peers are required to be
mutually reachable, so testing over real sockets exercises what production does.

The rig reads its test media from `docker/media/`, which is gitignored — it is tens of gigabytes
of real video and would permanently bloat the repository. It is **not** created by any script
here, so a fresh clone has no test media and the rig will start with empty libraries; add your own
files under `docker/media/alice/` and `docker/media/bob/` (each with `Movies/` and `TV/`
subfolders), or point `SRC_MEDIA` at a file of your own when running the acceptance tests.

## Security notes

- **The library grant is the security boundary**, enforced by Jellyfin server-side. Plugin-level
  filtering is a convenience layer only: a bug there is a disclosure, whereas a bug in the library
  grant is not. Use the library boundary for anything that matters.
- **Peer endpoints reject API keys and administrator accounts.** Only `peer-*` accounts may read
  shared bytes, and every peer-facing endpoint validates the token explicitly.
- **Tokens never expire**, and there is no per-token revoke endpoint. To revoke access, change the
  `peer-*` account's password, or disable/delete the user.
- The **stream and image routes are `[AllowAnonymous]`** by design, overriding the class-level
  `[Authorize]`. Jellyfin's player and ffmpeg cannot satisfy `[Authorize]` on those URLs, so they
  carry a single-item, short-lived `streamToken` instead and enforce their own authorization.

## Documentation

| Document | Contents |
|---|---|
| [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md) | Operational guide: install, pairing runbook, daily operation, troubleshooting |
| [design-decisions.md](docs/design-decisions.md) | The settled design: decisions, verified constraints, risks, build order |
| [docs/jellyfin-p2p-share-design.html](docs/jellyfin-p2p-share-design.html) | Full rationale, diagrams, and source-level evidence |
| [docs/jellyfin-12.4-constraints.md](docs/jellyfin-12.4-constraints.md) | Re-verification of every load-bearing constraint against Jellyfin 12.4 |
| [docs/api-contracts-12.4.md](docs/api-contracts-12.4.md) | The Jellyfin API contracts the plugin depends on |

## Status

The plugin builds against the real Jellyfin 12.4 packages with warnings-as-errors, and the test
suite passes. It has also been exercised at runtime against the two-instance Docker rig, with
several bugs found and fixed only at that stage.

**Still unproven:** the definition of done in [design-decisions.md](docs/design-decisions.md) §10 has not been fully
signed off. Treat end-to-end playback, import, and cache behaviour as validated on the rig but
not yet in production.

## Contributing

Read [design-decisions.md](docs/design-decisions.md) before changing anything load-bearing. In particular:

- §1 lists non-goals. §2 lists settled decisions — do not re-litigate them without a good reason.
- §3 lists constraints read out of Jellyfin's source. Ignoring any of them produces bugs that look
  like player or network problems. **Re-verify them on any Jellyfin upgrade.**
- §7 ranks the risks. The concurrent-reader cache coordinator is the highest one; it is the reason
  the project either works or does not.

If a constraint in §3 blocks you, do not work around it silently — it is load-bearing. Raise it.

Match the surrounding style: 4-space indent, file-scoped namespaces, and XML doc comments on
public members (a missing doc comment is currently a warning, not a build failure, but the
codebase is consistent about it). `TreatWarningsAsErrors` is on, so any new warning breaks the
build.

Comments in this codebase explain **why**, usually citing the specific Jellyfin source path or
the observed failure that motivated the code. Keep that up — several comments exist solely to stop
someone from "simplifying" something that is load-bearing.

## License

Copyright (C) 2026 Wheaton Bednarek.

Licensed under the **GNU General Public License, version 3 or later** (GPL-3.0-or-later). The full
text is in [LICENSE](LICENSE).

This is a strong copyleft licence: if you distribute a modified version, you must release your
source under the same terms. Note the "or later" — the licence text in `LICENSE` is GPL-3.0
verbatim, which is the unmodified document published by the FSF; the "or later" option is granted
by the notice above, not by editing that file. Do not edit `LICENSE`.
