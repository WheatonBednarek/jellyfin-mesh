# Jellyfin P2P Share

Watch a peer’s movies and shows using your existing Jellyfin account. With standard libraries
enabled, they appear in **Shared Movies** and **Shared Shows**, with Jellyfin search, season
navigation and local watch progress. Your apps only need access to your own Jellyfin server.

Sync transfers catalogue details and artwork. Video downloads start when you play or save a title.
Completed files can play from the verified cache while the peer is offline. Permanent import
is optional. No extra service or client extension is required.

- Plugin: `P2P Share` (`Jellyfin.Plugin.P2PShare`)
- Requires **Jellyfin 12.4.x** on **Linux x86-64 or ARM64**

## Requirements

- **Jellyfin 12.4.x.** The plugin targets `net10.0`, matching the 12.4 packages.
- **Linux**, x86-64 or ARM64.
- **Peers must be mutually reachable** — LAN, VPN, or a public hostname. There is no NAT
  traversal, hole punching, relay, or central directory.
- **.NET SDK 10**, only if you build from source.

## Install

### Custom repository (recommended)

This is the normal way, and it gives you update notifications.

In Jellyfin: **Dashboard → Plugins → Repositories → +**

| Field | Value |
|---|---|
| Name | Anything — `P2P Share` is fine |
| URL | `https://raw.githubusercontent.com/WheatonBednarek/jellyfin-mesh/main/manifest.json` |

Save, then install **P2P Share** from **Dashboard → Plugins → Catalog**. Restart Jellyfin when
prompted. The configuration page is under **Dashboard → Server → P2P Share**.

The URL has two requirements: it must be `https://`, and it must return JSON. A `github.com/...`
page URL returns HTML, which Jellyfin cannot parse — you get an empty catalogue and a log line
saying it cannot locate the plugin manifest.

**On ARM64**, use this URL instead:

```
https://raw.githubusercontent.com/WheatonBednarek/jellyfin-mesh/main/manifest-arm.json
```

Register only one of the two. Jellyfin's manifest format has no architecture field, so both files
describe the same plugin and Jellyfin merges them into a single catalogue entry — adding both does
not let it pick the right one for your machine.

### Manual

Download the archive for your architecture, extract it into `<config>/plugins/P2P Share/`, and
restart Jellyfin.

| `uname -m` | Archive |
|---|---|
| `x86_64` | `Jellyfin.Plugin.P2PShare_<version>_linux-x64.zip` |
| `aarch64` | `Jellyfin.Plugin.P2PShare_<version>_linux-arm64.zip` |

Both install methods use the same folder, so you can switch between them later without losing an
existing install.

## Pairing

Each owner grants access with a dedicated Jellyfin account. Sharing can be one-way.
Repeat the setup in the opposite direction only when both servers offer libraries.

1. Decide what to share. You can only grant **whole libraries** — share a library, or make a
   dedicated one for the subset you want to expose.
2. Create a **non-administrator** account named `peer-<something>`. The `peer-` prefix is required;
   the plugin rejects any other account name.
3. Restrict the account to the libraries you are sharing. If you leave Jellyfin's default library
   access in place, the peer account can reach your entire server.
4. Open **Dashboard → P2P Share → Sharing**, enable sharing and select those libraries.
   Set upload limits and save permission for this account, then **Apply sharing settings**.
5. Exchange the server URL and dedicated credentials privately. Include any base path,
   such as `https://alice.example/jellyfin`. The plugin detects the server ID on sign-in.
6. On the receiving server, open **Dashboard → P2P Share → Connections** and add the server.
   Select **Show Shared Movies and Shared Shows in Jellyfin** and **Save and sync**.
   Check the sync result, then allow the Jellyfin library scan to finish.

The full runbook, including the rest of the `UserPolicy` to apply, is in
[docs/DEPLOYMENT.md](docs/DEPLOYMENT.md).

## Where titles appear

- **Standard libraries** are opt-in. The plugin creates each library when it first has content.
  Accounts with all-library access can see both. Grant restricted users access through Jellyfin.
  Jellyfin indexes metadata before fetching posters and then secondary artwork. Images stay
  in Jellyfin's local metadata storage. Check indexed titles and cached primary images in
  **Connections**. An unchanged catalog can still retry missing posters.
  Source quality appears in the overview and media details, leaving the title available for search.
  Audio and episodes missing their show or numbering stay under **Shared**.
- **Shared** remains the default on upgrade. Leave the checkbox off for the original browsing
  experience. Switching views gives entries a different Jellyfin identity. Previous channel
  history may stay with the old entry. Progress stays on the receiving server.
- **[Seerr](https://docs.seerr.dev/)** is optional for discovery and requests. Include the two
  libraries in its scan if shared titles should count as available. Exclude them if requests
  should still be possible for a permanent local copy. Playback always goes through Jellyfin.

## Owner controls

**Sharing** shows upload slots in use and bytes sent since startup. Give each peer its own
account. A limit applies to the account across all simultaneous connections and range requests.
Limits can change while Jellyfin runs.

| Setting | Scope |
|---|---|
| Total Mbps | Playback, marked saves and authenticated catalog and artwork requests combined |
| Server saves Mbps | Additional ceiling for background transfers that identify themselves as saves |
| Catalog and art Mbps | Additional ceiling for authenticated manifest and item image requests |
| Simultaneous uploads | Original-file responses, including byte ranges |
| Allow saves | Explicit Mesh saves and cooperating receivers' automatic imports |

Set each rate on the whole server or on a specific peer. The lowest applicable positive limit
wins. Zero adds no restriction. For example, on a 40 Mbps uplink, setting a total of 30, saves
to 8 and artwork to 2 leaves headroom for playback and other traffic. These are ceilings,
not reserved rates. The sender must run this version for the limits to work.

A receiver may retain any video it can play. Older versions do not mark saves. Owner controls
apply to Mesh traffic, leaving ordinary Jellyfin clients and anonymous image requests outside
the budget. Keep dedicated peer accounts restricted as described in the deployment guide.

## Using it

- **Source quality** prefixes file names in the original Shared view. A movie might read
  `1920×804 · Example`. Details and the playback source show the codec and bitrate
  when available. Audio lists its codec and sample rate. Files with missing metadata
  show **Quality unknown**. Labels apply to existing entries and leave local titles alone.
- **Hide items already in my library** is a per-peer option. Enable it
  to remove local matches from Shared and keep seasons with missing episodes visible.
  The plugin checks provider IDs first. If one side lacks IDs, it requires the same movie
  title and year or the same series, season and episode number. Audio matches require
  a MusicBrainz track ID.
- **First play** starts after at most 256 KiB of new data for a sequential request.
  Seeking past the downloaded portion fetches the requested interval directly.
- **Later plays** work offline once the entire file has been cached and verified.
  Seeking straight to the end does not fill the skipped portion.
- **Save to my server** appears in a shared movie or episode's links for admins in
  Jellyfin Web. Choose the destination to start a permanent save. **Dashboard → P2P Share
  → Transfers** also lets you search by title or episode number such as `S01E02`.
- **TV and phone shortcut.** Enable a private playlist in **Transfers**. As that administrator,
  add one shared movie or episode to **Save to my server** using the app's playlist menu.
  If multiple folders fit, open Transfers to choose one. Sharing the playlist disables the
  shortcut. Removing playlist entries leaves downloads and files alone.
- **Downloads** run one at a time and continue after closing the page. A restart restores
  waiting jobs and marks an interrupted download for retry from the beginning. Cancel removes
  partial data. Dismiss removes only the history entry. Mesh checks the advertised length
  and checksum when available, uses verified cached originals when possible, and refuses to
  replace an existing file. Jellyfin indexes the finished file. A local match disappears from
  shared libraries on the next sync when hiding is enabled. Explicit saves write permanent
  files even when automatic import is off or in dry run.
- **Import** turns a finished download into a library item. Turn on dry run and check
  `/P2PShare/Import/Plan` to see the paths before anything is written.
- **Auto-import uses permanent storage.** New connections default to off. Existing settings are preserved. Set a size cap per peer. Automatically
  imported items are exempt from cache eviction.

Movies import as `Some Film (1999)/Some Film (1999).mkv`; episodes as
`A Show/Season 01/A Show S01E02.mkv`. If the series name or episode number cannot be determined,
TV naming is skipped rather than guessed.

## How it works

1. **Share** — grant whole libraries to a dedicated non-admin account, one per peer.
2. **Sync** — the receiver pulls each enabled catalog daily and at startup.
3. **Browse** — Jellyfin indexes managed entries or displays the original Shared view.
4. **Play** — the client requests a locally-served URL; the plugin fetches missing byte ranges from
   the peer while relaying them to the client.
5. **Cache** — the file is written to a `.part` file, hash-verified on completion, then renamed.
6. **Import** — when enabled, a playback stop or nightly sweep can publish the finished file.

Auth uses dedicated non-admin accounts, one per peer, named `peer-*`. API keys cannot be used:
Jellyfin makes every API key an unconditional administrator, so it cannot be scoped to one library.

## Daily operation

| Task | Schedule | What it does |
|---|---|---|
| Manifest sync | Daily 02:00 + startup | Pulls every enabled peer's catalogue. Unreachable peers are reported and skipped. |
| Import sweep | Daily 03:00 | Imports completed downloads the stop event missed. |
| Cache eviction | Daily 04:00 | Trims the cache to its ceiling, least-recently-played first. Never removes pinned, imported, or in-use items. |

Admin endpoints, all requiring elevation:

| Endpoint | Purpose |
|---|---|
| `GET /P2PShare/Status` | Plugin and cache status |
| `POST /P2PShare/Sync` | Force a manifest sync |
| `GET /P2PShare/Peers/Status` | Saved peer status, item count and last successful sync |
| `GET /P2PShare/Save/Search?query=...` | Preview up to 50 matching files and library destinations |
| `POST /P2PShare/Save/{id}` | Save the selected original to the previewed destination |
| `GET /P2PShare/Save/Status` | Read progress and the latest result |
| `POST /P2PShare/Save/{id}/Cancel` | Cancel an active save |
| `GET /P2PShare/Import/Plan` | Dry run — the path each item would be written to |
| `POST /P2PShare/Import/Run` | Run the import now |
| `GET /P2PShare/Diagnostics/Fetches` | Peer fetch and read-ahead counters |

Peer-facing endpoints:

| Endpoint | Auth | Purpose |
|---|---|---|
| `GET /P2PShare/Manifest` | `peer-*` account | The shared catalogue |
| `GET /P2PShare/Info` | `peer-*` account | Handshake and capabilities |
| `GET\|HEAD /P2PShare/Blob/{itemId}` | `peer-*` account | Original file bytes, Range-aware |
| `GET\|HEAD /P2PShare/Stream/{cacheKey}` | stream token | Local Range-aware cache proxy |
| `GET /P2PShare/Image/...` | stream token | Artwork, proxied and cached |

## Security notes

- **The library grant is the security boundary**, enforced by Jellyfin. Plugin-level filtering is a
  convenience layer: a bug there is a disclosure, but a bug in the grant is not. Use the library
  boundary for anything that matters.
- **Peer endpoints reject API keys and administrator accounts.** Only `peer-*` accounts may read
  shared bytes, and every peer-facing endpoint validates the token explicitly.
- **Tokens never expire**, and there is no per-token revoke endpoint. To revoke access, change the
  account's password, or disable the user.
- The **stream and image routes are `[AllowAnonymous]`**, overriding the class-level `[Authorize]`.
  Jellyfin's player and ffmpeg cannot satisfy `[Authorize]` on those URLs, so they carry a
  single-item, short-lived `streamToken` and enforce their own authorization.

## Non-goals

Do not expect these, and read [design-decisions.md](docs/design-decisions.md) before adding them:

- Two-way library sync, or watch-state sync
- NAT traversal, hole punching, relays, DHT, or a central directory
- Pre-seeding, background mirroring, or prefetch
- Multi-peer racing, load balancing, or mid-stream failover — one peer serves a whole item
- Cache encryption at rest (it fights range serving, and the key would live on the same box — use
  full-disk encryption)
- Subtitle sidecars. Embedded subtitles only; mux subtitles into the container to share them.
- Merging local and remote items. You can hide local matches or show an ownership
  badge while keeping the entries separate.

## Building from source

Everything is kept inside the repository — the NuGet cache, the dotnet home, and a local ASP.NET
runtime if the system one is missing — so nothing global is touched.

```bash
./build.sh          # build
./build.sh test     # build + run the test suite
./build.sh all      # build, test, and package
TEST_FILTER=RangeParsing ./build.sh test    # one test
```

`./build.sh all` writes one archive per architecture into `dist/`. Archives are built one RID at a
time: the Windows native is `e_sqlite3.dll`, and Jellyfin enumerates every `*.dll` under the plugin
folder and disables the whole plugin on the first one it cannot load. Each archive therefore
carries exactly one architecture's native SQLite library, and packaging fails if that is not the
case.

The build is warnings-as-errors.

## Docker test rig

Run `python3 docker/native-smoke.py` after building for the Docker host architecture.
It uses ffmpeg to generate a short movie and two episodes, creates two disposable 12.4
servers on loopback ports, and checks pairing, search, artwork, episode navigation, direct
play, HLS transcoding, resume and removal. Files stay in `.scratch/native-rig/`.
Use `--keep` to inspect the servers and `--reuse` to rerun after rebuilding.

### Existing media rig

Two independent Jellyfin 12.4 instances with the plugin installed, each with its own config, cache,
and media, sharing media with each other.

```bash
docker compose -f docker/docker-compose.yml up -d
docker compose -f docker/docker-compose.yml logs -f alice
docker compose -f docker/docker-compose.yml down -v
./docker/acceptance-test.sh
```

- alice → `http://127.0.0.1:18096`
- bob → `http://127.0.0.1:18097`

Ports 18096/18097 are used instead of Jellyfin's default `8096`, which is taken on the authoring
host. The rig uses host networking with distinct ports, so testing exercises real sockets.

The rig reads test media from `docker/media/`, which is gitignored — tens of gigabytes of real
video would permanently bloat the repository. No script creates it, so a fresh clone starts with
empty libraries. Add files under `docker/media/alice/` and `docker/media/bob/` (each with `Movies/`
and `TV/` subfolders), or point `SRC_MEDIA` at a file of your own.

## Repository layout

```
src/Jellyfin.Plugin.P2PShare/
  Plugin.cs, ServiceRegistrator.cs   Entry points; all DI registration
  Api/                               Controllers: peer-facing, stream proxy, admin
  Channel/                           PeerChannel — remote items in "My Media"
  Manifest/                          Catalogue build, sync task, share config, identity
  Native/                            Managed libraries, metadata and playback resolution
  Cache/                             Store, reader coordinator, eviction
  Import/                            Import planner, service, hardlink, playback-stop watcher
  Peers/                             Peer HTTP client, auth, access validation, upload limiter
  Storage/                           Paths, SQLite state store, single-run guard
  Configuration/                     Config model + the embedded config page
test/Jellyfin.Plugin.P2PShare.Tests/ xunit.v3 suite
docker/                              Two-instance Jellyfin 12.4 test rig (alice + bob)
docs/                                Deployment runbook and design evidence
```

The suite runs on xunit.v3 via Microsoft.Testing.Platform, covering range parsing, the
concurrent-reader cache coordinator, content identity, import naming and routing, hardlinking,
manifest round-tripping, channel series grouping, stream tokens, and DI registration. Several tests
exist because a bug was only found by running the plugin against two live Jellyfin instances, which
is why `docker/` matters as much as `test/`.

## Contributing

Read [design-decisions.md](docs/design-decisions.md) before changing anything load-bearing:

- §1 lists non-goals; §2 lists settled decisions — do not re-litigate them.
- §3 lists constraints read out of Jellyfin's source. Ignoring one produces bugs that look like
  player or network problems. **Re-verify them on any Jellyfin upgrade.**
- §7 ranks the risks. The concurrent-reader cache coordinator is the highest.

If a §3 constraint blocks you, raise it rather than working around it.

Match the surrounding style: 4-space indent, file-scoped namespaces, XML doc comments on public
members. `TreatWarningsAsErrors` is on, so any new warning breaks the build.

Comments explain **why**, usually citing a Jellyfin source path or the failure that motivated the
code. Several exist solely to stop someone "simplifying" something load-bearing.

## Status

The plugin builds against the real Jellyfin 12.4 packages with warnings-as-errors, and the test
suite passes. It has been exercised at runtime against the two-instance Docker rig, where several
bugs were found and fixed.

Not yet production-proven: the definition of done in
[design-decisions.md](docs/design-decisions.md) §10 is not fully signed off. Playback, import, and
cache behaviour are validated on the rig only.

## Documentation

| Document | Contents |
|---|---|
| [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md) | Install, pairing runbook, daily operation, troubleshooting |
| [design-decisions.md](docs/design-decisions.md) | Settled design: decisions, constraints, risks |
| [docs/jellyfin-12.4-constraints.md](docs/jellyfin-12.4-constraints.md) | Source evidence for each load-bearing constraint |
| [docs/api-contracts-12.4.md](docs/api-contracts-12.4.md) | Jellyfin API contracts the plugin relies on |
| [docs/jellyfin-p2p-share-design.html](docs/jellyfin-p2p-share-design.html) | Full rationale, diagrams, and evidence trail |

## License

Copyright (C) 2026 Wheaton Bednarek.

GPL-3.0-or-later — see [LICENSE](LICENSE). If you distribute a modified version, you must release
your source under the same terms.
