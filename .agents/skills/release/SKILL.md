---
name: release
description: Use when cutting a GitHub release of the jellyfin-mesh / P2P Share Jellyfin plugin — building the per-architecture archives, publishing them as GitHub Release assets, and updating manifest.json and manifest-arm.json so Jellyfin's custom-repository install and update path keeps working. Covers the version bump, the anonymous verification that catches a silently broken repository route, and the architecture rules that Jellyfin's manifest format cannot express.
---

# Releasing P2P Share

A release is four steps that must all agree with each other: the version in the project file,
the two archive filenames, the two Git tags, and the two committed manifests. Any one of them
out of step produces a repository that looks fine to `gh` and is broken for every user.

Work in the repository root (`git rev-parse --show-toplevel`). `AGENTS.md` has the packaging
rationale; this skill is the procedure.

## Before you start

**Fetch first.** A stale checkout is the most common way to release the wrong thing — a release
cut from an unpushed `main` ships old binaries and no error appears anywhere.

```bash
git fetch origin && git pull --ff-only
git status --short --branch      # expect clean, and main...origin/main with no divergence
git log --oneline "$(git describe --tags --abbrev=0)"..HEAD   # what is actually shipping
```

Expect that log to be **non-empty even when nothing has changed**, because the tag is cut at
step 3 and the manifest commit lands at step 4 — so it always contains at least the previous
release's `Point both manifests at the ...` commit. Judge by the subjects, not by emptiness: if
every commit in the log is that manifest update, or documentation, license, and manifest changes
only, then no code has shipped and there is nothing to release.

**Read what changed and choose the bump.** The version lives at
`src/Jellyfin.Plugin.P2PShare/Jellyfin.Plugin.P2PShare.csproj` as `<Version>`. Four-part
`0.2.0.0`; Jellyfin compares it as a `Version`. Bump the minor for features, the third part for
fixes. Do not renumber an already-published version — see *Never reuse a version* below.

When no code has shipped, stop and confirm with the user rather than cutting a version. Rebuilding
produces byte-similar archives and pushes every installed user through a pointless download for a
documentation change. If the user expected code that is not on `main`, the checkout or branch is
wrong — resolve that instead of releasing.

## 1. Bump the version

Edit `<Version>` in the plugin `.csproj`. Nothing else records the version — `build.sh` reads it
back out with `sed` to name the archives, so this single edit drives the filenames.

## 2. Build, test, and package

```bash
./build.sh all
```

This is the only supported entry point; a bare `dotnet build` does not reproduce its environment.
It builds, runs the suite, then builds once per RID and packages
`dist/Jellyfin.Plugin.P2PShare_<version>_linux-x64.zip` and `..._linux-arm64.zip`.

It also `rm -f dist/Jellyfin.Plugin.P2PShare_*.zip` before packaging, so stale archives from a
previous version are cleared automatically.

Confirm, do not assume:

- **Tests all pass, and the count went up** if tests were added. A count that *dropped* is a
  regression worth chasing before shipping. `AGENTS.md` records the count at the time it was
  written; treat a mismatch as a question, not a failure.
- **Both zips exist**, each carrying **exactly one** native SQLite library, matching its name:
  `x86-64` under `linux-x64`, `ARM aarch64` under `linux-arm64`. `build.sh` already fails the
  build on a missing native, more than one native, or the wrong architecture, so reaching this
  point means these held. Spot-check the contents anyway:

```bash
python3 -c "
import zipfile
for r in ('linux-x64','linux-arm64'):
    z = zipfile.ZipFile(f'dist/Jellyfin.Plugin.P2PShare_<version>_{r}.zip')
    print(r, [i.filename for i in z.infolist()])
"
```

Expect exactly: the plugin assembly, `Microsoft.Data.Sqlite.dll`, the three
`SQLitePCLRaw.*.dll`, and one `libe_sqlite3.so`. Never ship Jellyfin's own assemblies
(`Jellyfin.Controller.dll`, `Jellyfin.Model.dll`) — the server provides them and duplicates cause
type-identity failures.

## 3. Tag and publish

```bash
git add src/Jellyfin.Plugin.P2PShare/Jellyfin.Plugin.P2PShare.csproj
git commit -m "Release <version>"
git tag -a v<version> -m "P2P Share <version>"
git push origin main
git push origin v<version>
```

The tag must be exactly `v<version>`: the manifest `sourceUrl` is built from that string, and a
tag named anything else makes every download 404.

Then create the release with **both** archives attached. A release with one asset leaves half the
users with a `sourceUrl` that 404s.

```bash
gh release create v<version> \
  --title "P2P Share <version>" \
  --notes-file <notes> \
  dist/Jellyfin.Plugin.P2PShare_<version>_linux-x64.zip \
  dist/Jellyfin.Plugin.P2PShare_<version>_linux-arm64.zip
```

Verify the assets landed before touching the manifests:

```bash
gh release view v<version> --json assets --jq '[.assets[]|{name,size,state}]'
```

## 4. Update both manifests

Take the checksum from the file you just built. The manifest field is **MD5**, not SHA-256, and
Jellyfin rejects a mismatch — it surfaces to the user only as a failed install.

```bash
md5sum dist/Jellyfin.Plugin.P2PShare_<version>_*.zip
```

In **both** `manifest.json` (linux-x64) and `manifest-arm.json` (linux-arm64):

- Prepend a new entry to `versions` with the new `version`, `checksum`, and `sourceUrl`.
- Keep `guid` and `name` **exactly** `7f3a1c62-9d84-4b21-8e57-2c6d0f9a4b13` and `P2P Share`.
  These must equal `Plugin.Id` and the install folder name. Changing either silently forks the
  plugin into a second, separately-installed entry rather than upgrading in place.
- Keep `targetAbi` at `12.4.0.0`. It is a **minimum** version, not a maximum.
- Keep the previous version's entry below the new one so existing installs have an upgrade path.
- Use the architecture-matched zip in each file. `manifest.json` must never reference the
  arm64 asset, or x64 users install a foreign native and the plugin dies with
  `BadImageFormatException`.

Validate before committing:

```bash
python3 -c "
import json
for f in ('manifest.json','manifest-arm.json'):
    p = json.load(open(f))[0]
    assert p['guid'] == '7f3a1c62-9d84-4b21-8e57-2c6d0f9a4b13'
    assert p['name'] == 'P2P Share'
    for v in p['versions']: assert v['targetAbi'] == '12.4.0.0'
    print(f, [v['version'] for v in p['versions']])
"
```

```bash
git add manifest.json manifest-arm.json
git commit -m "Point both manifests at the <version> release"
git push origin main
```

## 5. Verify the way Jellyfin actually fetches

`gh` authenticates, so it succeeds even when the whole route is broken for users. **Every check
in this step must be unauthenticated.** This is the step that catches the failure modes that
otherwise reach users as an empty catalogue with no error.

```bash
# The manifests must serve JSON, not HTML.
curl -sS https://raw.githubusercontent.com/WheatonBednarek/jellyfin-mesh/main/manifest.json | python3 -m json.tool >/dev/null && echo "x64 manifest: JSON ok"

# Each asset must download anonymously and match its manifest checksum.
python3 -c "
import json, urllib.request, hashlib
for mf in ('manifest.json','manifest-arm.json'):
    v = json.load(urllib.request.urlopen(
        f'https://raw.githubusercontent.com/WheatonBednarek/jellyfin-mesh/main/{mf}'))[0]['versions'][0]
    body = urllib.request.urlopen(v['sourceUrl']).read()
    got, want = hashlib.md5(body).hexdigest(), v['checksum']
    print(mf, v['version'], len(body), 'checksum', 'MATCH' if got == want else f'MISMATCH {got} != {want}',
          'zip', 'ok' if body[:2] == b'PK' else 'NOT A ZIP')
"
```

All three properties matter: **JSON not HTML**, **checksum match**, and **`PK` magic** — an HTML
error page served with status 200 still hashes to something, and only the magic bytes reveal it.

If a download comes back empty, check for a missing `curl -L`. Release assets redirect to
`release-assets.githubusercontent.com`, and without `-L` curl writes the empty redirect body,
which looks exactly like a broken release but is a bug in the check.

Confirm the repository is still public — `raw.githubusercontent.com` serves no private content and
release assets are hidden from anonymous requests, so a private repo 404s every fetch:

```bash
gh repo view --json visibility --jq .visibility   # must be PUBLIC
```

## Rules this process depends on

**Never reuse a version.** Same `guid` with a different build under a version already published
is what `PluginManager.ProcessAlternative` treats as an older package to supersede; and because
the install target comes from `name` with the existing directory deleted before extraction,
installing can overwrite the other architecture in place. Cut a new version instead.

**Never merge the two manifests into one.** Jellyfin's manifest format has no architecture field:
a `versions` entry carries one `sourceUrl` and one `checksum`, and identity is `name` + `guid`.
Two entries differing only by architecture merge into a single offered package, and one
architecture's users get the other's native library. Users register exactly one repository.

**Never ship a multi-RID archive.** `PluginManager` enumerates every `*.dll` under the plugin
folder recursively, so a foreign-architecture Windows native disables the entire plugin. This is
why packaging is per-RID and why `build.sh` validates the architecture.

**Do not un-prune the build output.** `Microsoft.Data.Sqlite` and the `SQLitePCLRaw` assemblies
are genuine dependencies and must ship; Jellyfin's own assemblies must not.

## Reporting a release

State the version, the commit range released, the test count, the tag and a link to the release,
and the asset checksums. Note explicitly that the anonymous check passed — that is the evidence
the install path works, and it is not implied by a successful `gh release create`.
