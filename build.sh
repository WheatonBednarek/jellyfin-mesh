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
  out="dist/Jellyfin.Plugin.P2PShare_${version:-0.0.0.0}.zip"
  rm -rf build/pkg
  mkdir -p dist build/pkg
  cp src/Jellyfin.Plugin.P2PShare/bin/Release/net10.0/Jellyfin.Plugin.P2PShare.dll build/pkg/

  # `zip` is not present on every machine, so build the archive with Python, which is.
  # Failing loudly matters here: a silently missing artifact looks like a successful release.
  python3 - "$out" <<'PY'
import os, sys, zipfile
out = sys.argv[1]
with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as z:
    for name in sorted(os.listdir("build/pkg")):
        z.write(os.path.join("build/pkg", name), name)
print("wrote %s (%d bytes)" % (out, os.path.getsize(out)))
PY
  set +e
fi

echo
echo "build exit code: $build_rc"
[ "$test_rc" -ne 0 ] && echo "test exit code: $test_rc"
exit $(( build_rc != 0 ? build_rc : test_rc ))
