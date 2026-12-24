# AGENTS.md

Working guide for AI agents in the **jellyfin-mesh** repository. Read this before editing
anything. See [README.md](README.md) for what the project is and
[docs/DEPLOYMENT.md](docs/DEPLOYMENT.md) for the operational runbook.

## What this repo is

A Jellyfin plugin (`Jellyfin.Plugin.P2PShare`, UI name **P2P Share**) that lets independent
Jellyfin instances share media lazily: browse a peer's catalogue as a channel, play an item by
downloading-while-streaming, cache it, then import it into a real library.

Target: **Jellyfin 12.4.x / `net10.0`**. C# with nullable enabled, warnings-as-errors.

## Commands

```bash
./build.sh                 # build the plugin
./build.sh test            # build + run all tests
./build.sh all             # build, test, package dist/*.zip
TEST_FILTER=RangeParsing ./build.sh test   # one test

docker compose -f docker/docker-compose.yml up -d   # two-instance rig (alice 18096, bob 18097)
./docker/acceptance-test.sh                         # runtime acceptance tests
```

`build.sh` is the only supported entry point. It exports `DOTNET_CLI_HOME`, `NUGET_PACKAGES`, and
a local `DOTNET_ROOT` so that a plain `dotnet build` will **not** reproduce its environment and may
fail or pollute global state. Use the script.

Build takes ~1s, tests ~1s. There is no reason to skip them.

## Hard rules

**1. Do not un-prune the build output.** The `.csproj` deletes Jellyfin's own assemblies and
flattens native SQLite to the plugin root. Jellyfin loads the plugin into its own process, where
duplicate server assemblies cause type-identity failures, and `PluginManager` enumerates every
`*.dll` under the plugin folder with `AllDirectories` — the first Windows native library it reaches
throws `BadImageFormatException` and **disables the whole plugin**. Both targets in the `.csproj`
carry comments explaining this. Read them before touching `P2PShareTrimServerAssemblies` or
`P2PShareFlattenNativeSqlite`.

The same enumeration is why archives are built **one architecture at a time**. `P2PShareRid`
(default `linux-x64`, overridden per package by `build.sh`) selects which native is flattened;
shipping several RIDs in one archive is only safe while every one of them is a `.so`, and stops
being safe the moment a Windows native (`e_sqlite3.dll`) is included. Do not "simplify" this into a
single multi-RID archive.

**2. Never expose an in-progress cache file as `Protocol.File`.** Jellyfin computes ranges against
the file's *current on-disk length*, which shifts under the client for a growing file. Cache files
are served over HTTP by our own controller with correct Range semantics. See design-decisions §3.2.

**3. `MediaSourceInfo` fields are load-bearing.** `Protocol`, `IsRemote`, `Path`, `Bitrate`,
`MediaStreams`, `RunTimeTicks`, `Id`, `Container` — getting one wrong produces bugs that look like
player or network problems. design-decisions §3.1 lists the required values. `IsRemote` must be `false`.

**4. Peer endpoints must validate tokens explicitly.** Plugin controllers are **not**
`[Authorize]` by default. Every peer-facing route calls `PeerAccessValidator.IsAuthorizedPeer`
and rejects API keys and administrator accounts.

**5. `[AllowAnonymous]` on the stream and image routes is deliberate.** Overriding the class-level
`[Authorize]` is not an oversight: ffmpeg and the Jellyfin player fetch those URLs directly and
cannot satisfy `[Authorize]`, so playback fails with a fatal player error. Those actions carry a
narrow single-item `streamToken` and enforce their own authorization. Do not "fix" this by
removing `[AllowAnonymous]` or by widening the token.

**6. Config-file and media writes stay inside the workspace.** `docker/data/`, `docker/media/`,
`gift/`, `.tmp/`, `.scratch/`, `dist/`, `build/`, and `.nuget-packages/` are all gitignored —
media directories are tens of gigabytes. Do not commit them, and do not add tooling that does.
`docker/media/` is the rig's **only** media tree; `gift/` no longer exists (it was a duplicate),
so nothing may reintroduce a path dependency on it.

## Where things live

| Area | Path | Notes |
|---|---|---|
| DI registration | `ServiceRegistrator.cs` | Every singleton is here; comments explain why `HttpClient` is configured explicitly |
| Plugin entry, config page | `Plugin.cs`, `Configuration/` | |
| Peer-facing API | `Api/PeerShareController.cs`, `Api/PeerBlobController.cs`, `Api/ImageProxyController.cs` | |
| Admin API | `Api/AdminController.cs` | `[Authorize(Policy = Policies.RequiresElevation)]` |
| Stream proxy | `Api/StreamProxyController.cs` | The route that can never require `[Authorize]` |
| Remote catalogue UI | `Channel/PeerChannel.cs` | Largest file (~1250 lines) |
| **Cache core** | `Cache/CacheStore.cs`, `Cache/StreamCoordinator.cs`, `Cache/CacheEntryHandle.cs` | **Highest-risk code in the repo** |
| Import | `Import/` | Planner, service, hardlink, sweep task, playback-stop watcher |
| State | `Storage/StateStore.cs` | SQLite |
| Tests | `test/Jellyfin.Plugin.P2PShare.Tests/` | xunit.v3, internals visible |

## The one thing to understand before changing cache code

Two independent consumers can hit the stream endpoint **at once** for the same `cacheKey`:
Jellyfin relaying a direct-play request, and **ffmpeg fetching the URL itself** as `-i`. ffmpeg
issues arbitrary, non-linear seeks. `StreamCoordinator` is the singleton that owns all per-key
locking and offset-aware writes, and the single-run guards exist because multiple servers or tasks
can race the same file.

This is design-decisions §7's top risk and the reason the project works or does not. Retrofitting
correctness here is painful. If you touch it, run the full suite and expect to add tests:

- **Only extend a single contiguous high-water mark from zero.** Sparse multi-range caching was
  considered and rejected — it needs a bitmap and adds failure modes with no benefit for linear
  playback.
- **Never evict an item that is open, imported, or pinned.** `CacheEvictor` takes the store's
  per-key gate; it must stay a singleton sharing the same instance the readers use.
- Partial files are `<sha256>.part`; completion is hash-verify then atomic `rename()`. Resumability
  is derived from the `.part` file's length — there is no separate index.

## Testing expectations

`./build.sh test` currently passes **241 tests**. Keep it green and add tests for behaviour
changes, not just bug fixes.

Several test files exist specifically as regressions for bugs only found at runtime against the
Docker rig (`ReviewRegressionTests.cs`, `HideOwnedItemsTests.cs`, `ShareServiceScopingTests.cs`,
`SingleLocationImportTests.cs`, and others). The pattern to follow: when the rig reveals something
the unit tests did not, add a test that fails without the fix.

Note `InternalsVisibleTo` is granted to the test project, so internal range semantics are
testable directly.

## Constraints that are not negotiable

design-decisions §3 lists constraints **read out of Jellyfin's 12.4 source**, not assumed. Several
contradict older Jellyfin docs and plugin examples — most notably, admin access is an ASP.NET
**role claim** now, not the legacy `IRequiresElevation` marker, which alone invalidates most
existing plugin examples online.

- **Re-verify §3 on any Jellyfin upgrade.** `docs/jellyfin-12.4-constraints.md` cites the exact
  Jellyfin source for each constraint; check them against the new version and update that file.
- **If a §3 constraint blocks you, do not work around it silently.** It is load-bearing. Raise it.
- **Do not re-litigate design-decisions §2.** Those decisions were each made deliberately. §1 lists
  non-goals — do not build NAT traversal, prefetch, peer racing, watch-state sync, cache
  encryption, or sidecar subtitle sharing.

## Package and dependency notes

- `Jellyfin.Controller` / `Jellyfin.Model` use `ExcludeAssets="runtime"` — the server provides them.
- `Microsoft.Data.Sqlite` is a genuine dependency and **must** ship.
- `SQLitePCLRaw.lib.e_sqlite3` is pinned above the transitively-resolved version to clear advisory
  `GHSA-2m69-gcr7-jv3q`. Do not let it float back down.
- The tests reference `Jellyfin.*` packages **without** `ExcludeAssets` because the test host must
  actually load them to reflect over controllers and build a DI container. This asymmetry with the
  plugin project is intentional. `ServiceRegistrationTests.cs` guards it.

## Packaging and release

`./build.sh all` produces one archive per architecture —
`dist/Jellyfin.Plugin.P2PShare_<version>_linux-x64.zip` and `..._linux-arm64.zip`. `dist/` is
gitignored, so a release means uploading those zips as **GitHub Release assets**. The packaging
step rebuilds the plugin once per RID and fails if an archive is missing its native library,
carries more than one, or carries the wrong architecture for its name.

Jellyfin's one-click install path is a **custom plugin repository** — a manifest served over
HTTP(S) and added under Dashboard → Plugins → Repositories. Two are committed at the repo root:
`manifest.json` (linux-x64) and `manifest-arm.json` (linux-arm64), both served from
`raw.githubusercontent.com/WheatonBednarek/jellyfin-mesh/main/`. The field-level rules and the
install steps are in the README's *Custom repository* section. Before touching that flow, know the
ways it fails silently:

- The repository URL must serve **JSON**, not HTML. A git repo or `github.com/...` page URL returns
  HTML and is logged as "cannot locate the plugin manifest" with an empty catalogue. Use the
  `raw.githubusercontent.com` URL.
- A **private repository silently breaks the whole route.** `raw.githubusercontent.com` serves no
  private content, and release assets are hidden from anonymous requests, so every fetch 404s and
  Jellyfin reports an empty catalogue with no error shown to the user. This repo must stay public,
  and `gh release download` will not reveal the problem because it authenticates. Test with a plain
  unauthenticated `curl`.
- `targetAbi` is a **minimum** server version (`if (ApplicationVersion >= targetAbi) keep; else
  remove`), not a maximum. For this plugin it must be `12.4.0.0`.
- `checksum` is **MD5**, not SHA-256. `name` is used verbatim as the install folder name and
  `guid` must equal `Plugin.Id`.

**Jellyfin's manifest format has no architecture field, so the two manifests cannot coexist on one
server.** A `versions` entry carries one `sourceUrl` and one `checksum`. Identity is `name` + `guid`
(`InstallationManager.GetAvailablePackages`), both of which must be identical to `Plugin.Id` and the
install folder, so Jellyfin merges the two entries into one rather than offering a choice. Do not
try to separate them by version: same `guid` with a different version is exactly what
`PluginManager.ProcessAlternative` treats as an older version to supersede, and the install target
comes from `name` (`Path.Combine(PluginsPath, package.Name)`) with the existing directory deleted
before extraction — so installing the "newer" build overwrites the other architecture in place.
Users register exactly one repository; ARM users take `manifest-arm.json` instead.

A release means bumping `<Version>`, running `./build.sh all`, uploading both zips as GitHub Release
assets, and updating the `sourceUrl`/`checksum` in **both** manifests.

## Style

Match the surrounding code: 4-space indent, file-scoped namespaces, XML doc comments on public
members, `TreatWarningsAsErrors` is on so any new warning breaks the build.

Comments here explain **why**, typically citing an exact Jellyfin source path (`ApplicationHost.cs:490`)
or the observed failure that motivated the code. Preserve that convention and keep it accurate —
many comments exist solely to stop a future reader from "simplifying" something load-bearing. If you
change the code, update the comment in the same edit.

## Documentation map

| Document | Role |
|---|---|
| [design-decisions.md](docs/design-decisions.md) | The settled design. §1 non-goals, §2 decisions, §3 constraints, §7 risks. **Authoritative.** |
| [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md) | Operational runbook for admins |
| [docs/jellyfin-12.4-constraints.md](docs/jellyfin-12.4-constraints.md) | Source-level evidence for each §3 constraint |
| [docs/api-contracts-12.4.md](docs/api-contracts-12.4.md) | Jellyfin API contracts the plugin relies on |
| [docs/jellyfin-p2p-share-design.html](docs/jellyfin-p2p-share-design.html) | Full rationale, diagrams, evidence trail |

The HTML design doc is large — read design-decisions.md first and go to the HTML only when a constraint seems
surprising and you want the evidence.
