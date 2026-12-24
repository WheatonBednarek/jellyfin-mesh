#!/usr/bin/env bash
# Build/test the Jellyfin P2P Share plugin.
#
#   ./build.sh          -> build the plugin
#   ./build.sh test     -> build + run the test suite
#   ./build.sh all      -> build, test, and package a deployable zip
#
# Everything is kept inside the repo (NuGet cache, dotnet home, and a local ASP.NET
# runtime if the system one is missing) so nothing global is touched.
set -uo pipefail
cd "$(dirname "$0")"

export DOTNET_CLI_HOME="$PWD/.dotnet-home"
export NUGET_PACKAGES="$PWD/.nuget-packages"
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_NOLOGO=1
export DOTNET_CLI_TELEMETRY_OPTOUT=1
mkdir -p "$DOTNET_CLI_HOME" "$NUGET_PACKAGES"

PLUGIN=src/Jellyfin.Plugin.P2PShare/Jellyfin.Plugin.P2PShare.csproj
TESTS=test/Jellyfin.Plugin.P2PShare.Tests/Jellyfin.Plugin.P2PShare.Tests.csproj

# The plugin targets net10.0 (Jellyfin 12.4's TFM). Jellyfin.Common/Model declare a
# Microsoft.AspNetCore.App framework reference, so *running* anything that links them —
# including the test host — needs the ASP.NET Core 10 runtime. If the system lacks it,
# use the copy bootstrapped into .dotnet-runtime/.
if [ -d "$PWD/.dotnet-runtime/shared/Microsoft.AspNetCore.App" ]; then
  # Point the host at the local runtime set. Both Microsoft.NETCore.App and
  # Microsoft.AspNetCore.App live in .dotnet-runtime, so it is self-contained.
  export DOTNET_ROOT="$PWD/.dotnet-runtime"
  export DOTNET_ROOT_X64="$PWD/.dotnet-runtime"
fi

echo "== dotnet --version =="
dotnet --version || { echo "dotnet not found"; exit 1; }

echo
echo "== build plugin =="
dotnet build "$PLUGIN" -c Release --nologo -v minimal
build_rc=$?

if [ "${1:-}" = "test" ] || [ "${1:-}" = "all" ]; then
  echo
  echo "== test =="
  if [ -n "${TEST_FILTER:-}" ]; then
    dotnet test "$TESTS" -c Release --nologo -- --filter-method "$TEST_FILTER"
  else
    dotnet test "$TESTS" -c Release --nologo
  fi
  test_rc=$?
else
  test_rc=0
fi

if [ "${1:-}" = "all" ]; then
  echo
  echo "== package =="
  set -e
  version=$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' "$PLUGIN" | head -1)
  version="${version:-0.0.0.0}"
  rm -rf build/pkg
  mkdir -p dist

  # Drop archives from an older naming scheme or version. A stale zip left in dist/ looks like a
  # release artifact and can be uploaded by mistake; the previous single-arch name
  # (Jellyfin.Plugin.P2PShare_<version>.zip) is exactly that case.
  rm -f dist/Jellyfin.Plugin.P2PShare_*.zip

  # One archive per architecture.
  #
  # A single archive cannot serve both: the Windows native SQLite library is `e_sqlite3.dll`,
  # and Jellyfin's PluginManager loads every `*.dll` under the plugin folder recursively
  # (PluginManager.cs:895), so a foreign-architecture Windows native disables the entire plugin
  # with BadImageFormatException. Packaging per RID keeps exactly one native in each archive.
  #
  # The whole build output is packaged, not just the plugin DLL: Microsoft.Data.Sqlite and the
  # SQLitePCLRaw managed/provider assemblies are genuine dependencies the server does not
  # provide, and omitting them made every archive fail at first SQLite use.
  for rid in linux-x64 linux-arm64; do
    echo
    echo "-- packaging $rid --"
    dotnet build "$PLUGIN" -c Release --nologo -v minimal -p:P2PShareRid="$rid"

    outdir="src/Jellyfin.Plugin.P2PShare/bin/Release/net10.0"
    pkgdir="build/pkg/$rid"
    rm -rf "$pkgdir"
    mkdir -p "$pkgdir"

    # Everything except symbols and the build-time dependency manifest. The .pdb is
    # developer-only, and deps.json describes a RID-specific layout the prune target has
    # already flattened away.
    find "$outdir" -maxdepth 1 -type f \
      ! -name '*.pdb' ! -name '*.deps.json' -exec cp {} "$pkgdir/" \;

    # Guard the two failure modes that produce a silently broken release: a missing native
    # library (SQLite throws on first use) and an unpruned foreign native (plugin disabled).
    native_count=$(find "$pkgdir" -maxdepth 1 \( -name '*.so' -o -name '*.dll' \) \
      ! -name 'Jellyfin.Plugin.P2PShare.dll' ! -name 'Microsoft.Data.Sqlite.dll' \
      ! -name 'SQLitePCLRaw.*.dll' | wc -l)
    if [ ! -f "$pkgdir/Jellyfin.Plugin.P2PShare.dll" ]; then
      echo "ERROR: plugin assembly missing from $pkgdir" >&2; exit 1
    fi
    if [ "$native_count" -ne 1 ]; then
      echo "ERROR: expected exactly one native SQLite library in $pkgdir, found $native_count" >&2
      find "$pkgdir" -maxdepth 1 \( -name '*.so' -o -name '*.dll' \) >&2
      exit 1
    fi
    # The native must match the RID it is packaged for, or it loads and then faults at runtime.
    want="x86-64"; [ "$rid" = "linux-arm64" ] && want="ARM aarch64"
    got=$(file -b "$pkgdir"/*.so | head -1)
    case "$got" in
      *"$want"*) ;;
      *) echo "ERROR: $rid archive holds the wrong native architecture: $got" >&2; exit 1 ;;
    esac

    out="dist/Jellyfin.Plugin.P2PShare_${version}_${rid}.zip"
    rm -f "$out"
    # `zip` is not present on every machine, so build the archive with Python, which is.
    python3 - "$out" "$pkgdir" <<'PY'
import os, sys, zipfile
out, pkgdir = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as z:
    for name in sorted(os.listdir(pkgdir)):
        z.write(os.path.join(pkgdir, name), name)
print("wrote %s (%d bytes, %d files)" % (out, os.path.getsize(out), len(os.listdir(pkgdir))))
PY
  done
  set +e
fi

echo
echo "build exit code: $build_rc"
[ "$test_rc" -ne 0 ] && echo "test exit code: $test_rc"
exit $(( build_rc != 0 ? build_rc : test_rc ))
