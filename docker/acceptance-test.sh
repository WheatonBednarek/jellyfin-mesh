#!/usr/bin/env bash
# Runtime acceptance tests for the P2P Share plugin against two live Jellyfin instances.
#
# Usage: ./docker/acceptance-test.sh
#
# These exercise the claims in design-decisions §10 (definition of done) that can be checked without a
# GUI client: range correctness, seeks into undownloaded territory, concurrent readers, and
# the offline-peer behaviour.
set -uo pipefail
cd "$(dirname "$0")/.."

ALICE=http://127.0.0.1:18096
BOB=http://127.0.0.1:18097
AUTH='Authorization: MediaBrowser Client="acc", Device="acc", DeviceId="accdev", Version="1.0.0"'
PASS=0
FAIL=0

token() {
    curl -sS -X POST "$1/Users/AuthenticateByName" -H "$AUTH" -H 'Content-Type: application/json' \
        -d '{"Username":"admin","Pw":"testpassword123"}' \
        | python3 -c 'import json,sys
try: print(json.load(sys.stdin).get("AccessToken",""))
except Exception: print("")'
}

AT=$(token "$ALICE")
H="Authorization: MediaBrowser Token=\"$AT\", Client=\"acc\", Device=\"acc\", DeviceId=\"accdev\", Version=\"1.0.0\""

check() {
    local label=$1 actual=$2 expected=$3
    if [ "$actual" = "$expected" ]; then
        printf '  PASS  %-58s %s\n' "$label" "$actual"
        PASS=$((PASS + 1))
    else
        printf '  FAIL  %-58s got=%s want=%s\n' "$label" "$actual" "$expected"
        FAIL=$((FAIL + 1))
    fi
}

# The Holdovers, owned by bob. Key comes from the manifest.
KEY=$(curl -sS "$ALICE/P2PShare/Import/Plan" -H "$H" >/dev/null 2>&1; echo "")
ITEM=$(curl -sS "$ALICE/Channels/a69f4a480f2dc988614be212559aa52e/Items" -H "$H" \
    | python3 -c 'import json,sys
try:
    for i in json.load(sys.stdin).get("Items", []):
        if i.get("Name") == "The Holdovers":
            print(i.get("Id")); break
except Exception: pass')

USERID=$(curl -sS "$ALICE/Users/Me" -H "$H" | python3 -c 'import json,sys; print(json.load(sys.stdin).get("Id"))')

KEY=$(curl -sS -X POST "$ALICE/Items/$ITEM/PlaybackInfo?UserId=$USERID" -H "$H" -H 'Content-Type: application/json' \
    -d '{"DeviceProfile":{"DirectPlayProfiles":[{"Container":"mp4","Type":"Video","VideoCodec":"h264","AudioCodec":"aac,ac3"}],"TranscodingProfiles":[],"CodecProfiles":[],"SubtitleProfiles":[]}}' \
    | python3 -c 'import json,sys
try:
    p = json.load(sys.stdin)["MediaSources"][0]["Path"]
    print(p.rsplit("/", 1)[-1])
except Exception: print("")')

STREAM="$ALICE/P2PShare/Stream/$KEY"
SIZE=2946463663

echo "== target =="
echo "  channel item : $ITEM"
echo "  cache key    : $KEY"
echo "  source size  : $SIZE bytes"
echo

echo "== 1. range semantics =="
hdr() { curl -sS -o /dev/null -D - "$STREAM" -H "$H" -H "Range: bytes=$1" --max-time 180; }

check "first byte" \
    "$(hdr '0-0' | grep -i '^content-range' | tr -d '\r' | awk '{print $2, $3}')" \
    "bytes 0-0/$SIZE"

check "1 KiB from zero" \
    "$(hdr '0-1023' | grep -i '^content-range' | tr -d '\r' | awk '{print $2, $3}')" \
    "bytes 0-1023/$SIZE"

check "1 KiB Content-Length matches the range" \
    "$(hdr '0-1023' | grep -i '^content-length' | tr -d '\r' | awk '{print $2}')" \
    "1024"

check "Accept-Ranges advertised" \
    "$(hdr '0-1023' | grep -i '^accept-ranges' | tr -d '\r' | awk '{print $2}')" \
    "bytes"

check "suffix range resolves against the end" \
    "$(hdr '-1024' | grep -i '^content-range' | tr -d '\r' | awk '{print $2, $3}')" \
    "bytes $((SIZE - 1024))-$((SIZE - 1))/$SIZE"

echo
echo "== 2. seek into UNDOWNLOADED territory =="
# 2 GiB into a 2.7 GiB file: nothing there has been fetched yet on a fresh cache.
SEEK_START=2147483648
SEEK_END=$((SEEK_START + 4095))

# The bytes served by the proxy are compared against this file directly, which is the only
# assertion that proves the range logic returns the RIGHT bytes rather than plausible ones.
#
# This points at the rig's own media tree (docker/media), NOT at a copy elsewhere on the host.
# The media used to live in a separate gift/ folder that this script read from; that folder was
# removed precisely because it duplicated these bytes. Reading it here would have silently
# produced an empty hash — `dd` on a missing file exits 0 with no output — and the two hash
# checks below would then "fail" with a mismatch that looks like a range bug. Hence the explicit
# existence check: fail loudly, and say why.
SRC_MEDIA="${SRC_MEDIA:-docker/media/bob/Movies/The Holdovers (2023).mp4}"
if [ ! -f "$SRC_MEDIA" ]; then
    echo "FATAL: source media not found: $SRC_MEDIA" >&2
    echo "       Set SRC_MEDIA=<path> to point at The Holdovers (2023).mp4." >&2
    exit 1
fi
check "seek deep into the file returns the right range" \
    "$(hdr "$SEEK_START-$SEEK_END" | grep -i '^content-range' | tr -d '\r' | awk '{print $2, $3}')" \
    "bytes $SEEK_START-$SEEK_END/$SIZE"

check "seek response length is exact" \
    "$(hdr "$SEEK_START-$SEEK_END" | grep -i '^content-length' | tr -d '\r' | awk '{print $2}')" \
    "4096"

echo
echo "== 3. the seeked bytes are correct =="
# Pull the same window from the source file directly and compare hashes. This is the only
# assertion that proves the range logic returns the RIGHT bytes, not merely plausible ones.
curl -sS -o /tmp/p2p-seek.bin "$STREAM" -H "$H" -H "Range: bytes=$SEEK_START-$SEEK_END" --max-time 300
SRC_HASH=$(dd if="$SRC_MEDIA" bs=1 skip="$SEEK_START" count=4096 2>/dev/null | sha256sum | awk '{print $1}')
GOT_HASH=$(sha256sum /tmp/p2p-seek.bin 2>/dev/null | awk '{print $1}')

check "seeked bytes match the source file" "$GOT_HASH" "$SRC_HASH"

echo
echo "== 4. concurrent readers on one cache key (design-decisions §7) =="
# Two independent randers at different offsets, simultaneously — the direct-play + ffmpeg case.
curl -sS -o /tmp/p2p-c1.bin "$STREAM" -H "$H" -H 'Range: bytes=0-65535' --max-time 300 &
P1=$!
curl -sS -o /tmp/p2p-c2.bin "$STREAM" -H "$H" -H 'Range: bytes=1048576-1114111' --max-time 300 &
P2=$!
wait $P1 $P2

C1=$(sha256sum /tmp/p2p-c1.bin 2>/dev/null | awk '{print $1}')
C1WANT=$(dd if="$SRC_MEDIA" bs=1 count=65536 2>/dev/null | sha256sum | awk '{print $1}')
C2=$(sha256sum /tmp/p2p-c2.bin 2>/dev/null | awk '{print $1}')
C2WANT=$(dd if="$SRC_MEDIA" bs=1 skip=1048576 count=65536 2>/dev/null | sha256sum | awk '{print $1}')

check "concurrent reader A bytes correct" "$C1" "$C1WANT"
check "concurrent reader B bytes correct" "$C2" "$C2WANT"

echo
echo "== 5. cached second read is local =="
# The file should now be partially cached; a repeat of a cached window must be served without
# touching the peer. Asserted by timing rather than instrumentation: a local read is far faster.
t0=$(date +%s%N)
curl -sS -o /dev/null "$STREAM" -H "$H" -H 'Range: bytes=0-1023' --max-time 60
t1=$(date +%s%N)
local_ms=$(( (t1 - t0) / 1000000 ))
if [ "$local_ms" -lt 2000 ]; then
    printf '  PASS  %-58s %s ms\n' "cached range served quickly" "$local_ms"
    PASS=$((PASS + 1))
else
    printf '  FAIL  %-58s %s ms (expected < 2000)\n' "cached range served quickly" "$local_ms"
    FAIL=$((FAIL + 1))
fi

echo
echo "== 6. peer going away fails fast, not hangs =="
# Use a DIFFERENT movie that has never been fetched. Reusing the same key would hit the cache and
# pass for the wrong reason — the first run of this test did exactly that, reporting a false
# failure because the earlier seek had downloaded the whole 2.7 GB file.
ITEM2=$(curl -sS "$ALICE/Channels/a69f4a480f2dc988614be212559aa52e/Items" -H "$H" \
    | python3 -c 'import json,sys
try:
    for i in json.load(sys.stdin).get("Items", []):
        if i.get("Name") == "Little Fockers":
            print(i.get("Id")); break
except Exception: pass')

KEY2=$(curl -sS -X POST "$ALICE/Items/$ITEM2/PlaybackInfo?UserId=$USERID" -H "$H" -H 'Content-Type: application/json' \
    -d '{"DeviceProfile":{"DirectPlayProfiles":[{"Container":"mp4","Type":"Video","VideoCodec":"h264","AudioCodec":"aac,ac3"}],"TranscodingProfiles":[],"CodecProfiles":[],"SubtitleProfiles":[]}}' \
    | python3 -c 'import json,sys
try: print(json.load(sys.stdin)["MediaSources"][0]["Path"].rsplit("/", 1)[-1])
except Exception: print("")')
STREAM2="$ALICE/P2PShare/Stream/$KEY2"

docker stop p2p-bob >/dev/null 2>&1
sleep 2

t0=$(date +%s%N)
CODE=$(curl -sS -o /dev/null -w '%{http_code}' "$STREAM2" -H "$H" -H 'Range: bytes=0-1023' --max-time 90)
t1=$(date +%s%N)
dead_ms=$(( (t1 - t0) / 1000000 ))
echo "  peer down, never-fetched item: HTTP $CODE after ${dead_ms} ms"

if [ "$CODE" != "200" ] && [ "$CODE" != "206" ]; then
    printf '  PASS  %-58s HTTP %s\n' "uncached item fails when the peer is gone" "$CODE"
    PASS=$((PASS + 1))
else
    printf '  FAIL  %-58s HTTP %s (should not succeed)\n' "uncached item fails when the peer is gone" "$CODE"
    FAIL=$((FAIL + 1))
fi

if [ "$dead_ms" -lt 60000 ]; then
    printf '  PASS  %-58s %s ms\n' "failure was fast (did not hang the player)" "$dead_ms"
    PASS=$((PASS + 1))
else
    printf '  FAIL  %-58s %s ms\n' "failure was fast (did not hang the player)" "$dead_ms"
    FAIL=$((FAIL + 1))
fi

# An already-complete item must still play with the peer down (design-decisions §5.2: stale, not deleted).
CODE2=$(curl -sS -o /dev/null -w '%{http_code}' "$STREAM" -H "$H" -H 'Range: bytes=0-1023' --max-time 60)
check "fully cached item still works with the peer offline" "$CODE2" "206"

echo
docker start p2p-bob >/dev/null 2>&1
echo "== summary =="
echo "  passed: $PASS"
echo "  failed: $FAIL"
[ "$FAIL" -eq 0 ] || exit 1
