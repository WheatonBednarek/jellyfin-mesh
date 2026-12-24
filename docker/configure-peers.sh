#!/usr/bin/env bash
# Configure both test instances: movies library, peer accounts, grants, and plugin peers.
#
# Usage: ./docker/configure-peers.sh
#
# Media layout: each instance mounts its own host folder (docker/media/alice and
# docker/media/bob). Alice takes the Mad Max trilogy, Bob takes the other three, and each grants
# only their own library to the peer. That asymmetry is the point: it proves each side sees
# exactly what it was granted and nothing more, which is the security property the whole design
# rests on (design-decisions §3.5, §11).
set -uo pipefail
cd "$(dirname "$0")/.."

ALICE=http://127.0.0.1:18096
BOB=http://127.0.0.1:18097
ADMIN_USER=admin
ADMIN_PASS=testpassword123
PEER_PASS=peerpassword123

# NOTE: Jellyfin keeps ONE token per (UserId, DeviceId) and logs out the previous session when
# the same device authenticates again. A device id shared with any other client — including a
# human poking at the API — silently invalidates this script's token mid-run, which shows up as
# a confusing 401 on an otherwise-correct request. Hence a dedicated, distinctive device id.
CLIENT='Client="p2p-setup", Device="p2p-setup", DeviceId="p2p-setup-script", Version="1.0.0"'

# auth <token>   -> prints a complete "Header: value" pair for curl -H.
# Include the header NAME: passing only the value makes curl send a header literally named
# "MediaBrowser Token=...", which Jellyfin ignores, producing a 401 on a correct-looking request.
auth() { echo "Authorization: MediaBrowser Token=\"$1\", $CLIENT"; }

login() {
    curl -sS -X POST "$1/Users/AuthenticateByName" \
        -H "Authorization: MediaBrowser $CLIENT" -H 'Content-Type: application/json' \
        -d "{\"Username\":\"$ADMIN_USER\",\"Pw\":\"$ADMIN_PASS\"}" \
        | python3 -c 'import json,sys
try: print(json.load(sys.stdin).get("AccessToken",""))
except Exception: print("")'
}

jq_get() { python3 -c "import json,sys; d=json.load(sys.stdin); print($1)" 2>/dev/null; }

echo "== logging in =="
AT=$(login "$ALICE"); BT=$(login "$BOB")
[ -z "$AT" ] && { echo "FATAL: alice login failed"; exit 1; }
[ -z "$BT" ] && { echo "FATAL: bob login failed"; exit 1; }
echo "  ok"

# ---------------------------------------------------------------------------------------------
# 1. Create a Movies library on each side, pointing at that side's subset of the media.
# ---------------------------------------------------------------------------------------------
urlenc() { python3 -c 'import urllib.parse,sys; print(urllib.parse.quote(sys.argv[1], safe=""))' "$1"; }

create_library() {
    local base=$1 token=$2 name=$3 path=$4

    # Idempotent: AddVirtualFolder happily creates Movies2, Movies3, ... on every run, so check
    # for an existing library of this name first. Left unchecked this quietly produced eight
    # duplicate libraries during development.
    local exists
    exists=$(curl -sS "$base/Library/VirtualFolders" -H "$(auth "$token")" | python3 -c '
import json, sys
want = sys.argv[1]
try:
    for f in json.load(sys.stdin):
        if f.get("Name") == want:
            print("yes"); break
except Exception:
    pass
' "$name")

    if [ "$exists" = "yes" ]; then
        echo "  library '$name' already exists"
        return 0
    fi

    echo "  creating library '$name' -> $path"
    # NOTE: do NOT use curl -G here. -G moves the -d body into the query string, which silently
    # produces a request Jellyfin accepts but does not act on. Build the query explicitly.
    local url="$base/Library/VirtualFolders?name=$(urlenc "$name")&collectionType=movies&refreshLibrary=true&paths=$(urlenc "$path")"
    local code
    code=$(curl -sS -o /dev/null -w '%{http_code}' -X POST "$url" \
        -H "$(auth "$token")" -H 'Content-Type: application/json' \
        -d '{"LibraryOptions":{"EnableRealtimeMonitor":true,"MetadataCountryCode":"US","PreferredMetadataLanguage":"en","PathInfos":[]}}')
    echo "    HTTP:$code (204 = created)"
}

echo
echo "== 1. libraries =="
# Alice owns the Mad Max trilogy; Bob owns the other three.
create_library "$ALICE" "$AT" "Movies" "/media/alice"
create_library "$BOB"   "$BT" "Movies" "/media/bob"

# ---------------------------------------------------------------------------------------------
# 2. Create the peer account on each side, exactly as design-decisions §9 prescribes.
# ---------------------------------------------------------------------------------------------
create_peer_user() {
    local base=$1 token=$2 username=$3

    # Idempotent: return the existing user if the name is already taken, so re-running this script
    # against a live instance does not fail (or create peer-bob2, peer-bob3, ...).
    local existing
    existing=$(curl -sS "$base/Users" -H "$(auth "$token")" \
        | python3 -c '
import json, sys
name = sys.argv[1]
try:
    for u in json.load(sys.stdin):
        if u.get("Name") == name:
            print(u.get("Id", ""))
            break
except Exception:
    pass
' "$username")

    if [ -n "$existing" ]; then
        echo "  user '$username' already exists ($existing)" >&2
        printf '%s' "$existing"
        return 0
    fi

    echo "  creating user '$username'" >&2

    # Print ONLY the id on stdout: anything else ends up captured as part of the id and then
    # produces an unparseable URL downstream.
    curl -sS -X POST "$base/Users/New" \
        -H "$(auth "$token")" -H 'Content-Type: application/json' \
        -d "{\"Name\":\"$username\"}" \
        | python3 -c 'import json,sys
try:
    print(json.load(sys.stdin).get("Id",""))
except Exception:
    print("")'
}

set_password() {
    local base=$1 token=$2 userid=$3 pass=$4

    # CRITICAL: the target user id is the [FromQuery] userId parameter, NOT a body field.
    # Verified in Jellyfin.Api/Controllers/UserController.cs:275-279 —
    #     UpdateUserPassword([FromQuery] Guid? userId, [FromBody] UpdateUserPassword request)
    #     var requestUserId = userId ?? User.GetUserId();   // <-- falls back to the CALLER
    # Putting "Id" in the body therefore targets the authenticated user, which silently resets
    # the ADMIN password and locks the operator out of their own server. That happened here.
    if [ -z "$userid" ]; then
        echo "    REFUSING to set a password: no user id was supplied" >&2
        return 1
    fi

    local code
    code=$(curl -sS -o /dev/null -w '%{http_code}' -X POST \
        "$base/Users/Password?userId=$userid" \
        -H "$(auth "$token")" -H 'Content-Type: application/json' \
        -d "{\"CurrentPw\":\"\",\"NewPw\":\"$pass\"}")
    echo "    password for $userid HTTP:$code"
}

echo
echo "== 2. peer accounts =="
# Bob needs an account ON ALICE to read Alice's library, and vice versa.
ALICE_PEER_USER=$(create_peer_user "$ALICE" "$AT" "peer-bob")
BOB_PEER_USER=$(create_peer_user "$BOB" "$BT" "peer-alice")

[ -z "$ALICE_PEER_USER" ] && { echo "FATAL: could not create peer-bob on alice"; exit 1; }
[ -z "$BOB_PEER_USER" ] && { echo "FATAL: could not create peer-alice on bob"; exit 1; }

set_password "$ALICE" "$AT" "$ALICE_PEER_USER" "$PEER_PASS"
set_password "$BOB"   "$BT" "$BOB_PEER_USER"   "$PEER_PASS"

# ---------------------------------------------------------------------------------------------
# 3. Lock the peer accounts down, and grant only the intended library.
# ---------------------------------------------------------------------------------------------
library_id() {
    local base=$1 token=$2
    # ItemId is the collection folder's id, which is what UserPolicy.EnabledFolders takes.
    curl -sS "$base/Library/VirtualFolders" -H "$(auth "$token")" \
        | python3 -c 'import json,sys
try:
    for f in json.load(sys.stdin):
        i=(f.get("ItemId") or "").replace("-","")
        if i:
            print(i); break
except Exception:
    pass'
}

apply_policy() {
    local base=$1 token=$2 userid=$3 folderid=$4 label=$5

    if [ -z "$userid" ] || [ -z "$folderid" ]; then
        echo "  [$label] REFUSING to apply policy: user id='$userid' folder id='$folderid'" >&2
        return 1
    fi

    # POST /Users/{id}/Policy takes a full UserPolicy and VALIDATES it, so a hand-written partial
    # object is rejected with 400 ("AuthenticationProviderId field is required" and friends).
    # The reliable approach is read-modify-write: fetch the user's current policy, override the
    # fields that matter, and post the whole thing back. That keeps every unrelated field intact
    # and survives Jellyfin adding new required ones.
    local policy
    policy=$(curl -sS "$base/Users/$userid" -H "$(auth "$token")" \
        | python3 -c '
import json, sys
d = json.load(sys.stdin)
p = d.get("Policy", {})
library = sys.argv[1]
p["IsAdministrator"]            = False
p["EnableAllFolders"]           = False          # CRITICAL: the default is True (design-decisions §3.5)
p["EnabledFolders"]             = [library]
p["EnableRemoteAccess"]         = True           # required for an off-LAN peer
p["EnableContentDownloading"]   = False
p["EnableContentDeletion"]      = False
p["EnableCollectionManagement"] = False
p["EnableSubtitleManagement"]   = False
p["EnableLiveTvAccess"]         = False
p["EnableSyncTranscoding"]      = False
p["EnableMediaConversion"]      = False
# NOTE: design-decisions §9 lists EnableAllDevices False with a specific EnabledDevices list.
# Taken literally on a fresh pairing that is a deadlock: the peer device id is only learned when
# it first authenticates, but the policy already refuses every device, so it never gets that far.
# Jellyfin reports "User is not allowed access from this device" AFTER the password is accepted,
# which reads like a credential problem. Allow all devices; the library grant is the real
# boundary per design-decisions §3.5.
p["EnableAllDevices"]           = True
p["EnabledDevices"]             = []
p["EnablePublicSharing"]        = False
print(json.dumps(p))
' "$folderid")

    if [ -z "$policy" ]; then
        echo "  [$label] could not read the current policy" >&2
        return 1
    fi

    local code
    code=$(curl -sS -o /dev/null -w '%{http_code}' -X POST \
        "$base/Users/$userid/Policy" \
        -H "$(auth "$token")" -H 'Content-Type: application/json' \
        -d "$policy")
    echo "  [$label] policy applied, EnableAllFolders=false, EnabledFolders=[$folderid] (HTTP:$code)"
}

echo
echo "== 3. grants (EnableAllFolders=false is mandatory) =="
ALICE_LIB=$(library_id "$ALICE" "$AT")
BOB_LIB=$(library_id "$BOB" "$BT")
echo "  alice library id: $ALICE_LIB"
echo "  bob   library id: $BOB_LIB"

if [ -z "$ALICE_LIB" ] || [ -z "$BOB_LIB" ]; then
    echo "FATAL: could not resolve a library id on one side; grants cannot be applied"
    exit 1
fi

apply_policy "$ALICE" "$AT" "$ALICE_PEER_USER" "$ALICE_LIB" "peer-bob@alice"
apply_policy "$BOB"   "$BT" "$BOB_PEER_USER"   "$BOB_LIB"   "peer-alice@bob"

# ---------------------------------------------------------------------------------------------
# 4. Write each side's plugin configuration (peers.json) pointing at the other.
# ---------------------------------------------------------------------------------------------
server_id() {
    curl -sS "$1/System/Info/Public" | jq_get 'd["Id"]'
}

ALICE_SID=$(server_id "$ALICE")
BOB_SID=$(server_id "$BOB")
configure_plugin() {
    local who=$1 base=$2 token=$3 peerName=$4 peerUrl=$5 peerSid=$6 localSid=$7 libId=$8

    # Jellyfin persists plugin configuration ITSELF, as XML at
    # <plugins>/configurations/Jellyfin.Plugin.P2PShare.xml, and reads it back through
    # GET/POST /Plugins/{id}/Configuration. A hand-written peers.json is simply ignored — the
    # plugin only ever sees what the platform loaded — so configuration must go through the API.
    #
    # This is a deliberate departure from design-decisions §8, which proposed a standalone peers.json.
    # Using the platform's own store is what actually works, and it keeps one source of truth.
    local payload
    payload=$(python3 - "$peerSid" "$peerName" "$peerUrl" "$who" "$localSid" "$libId" "$PEER_PASS" <<'PYEOF'
import json, sys
peer_sid, peer_name, peer_url, who, local_sid, lib_id, peer_pass = sys.argv[1:8]
print(json.dumps({
    "CachePath": "",
    "CacheLimitBytes": 21474836480,
    "ImportLibraryId": "00000000-0000-0000-0000-000000000000",
    "ImportPath": "/storage/imports",
    "EnableNightlyImportSweep": True,
    "ImportDryRun": True,
    "ImportGracePeriod": "00:02:00",
    "Peers": [{
        "ServerId": peer_sid,
        "Name": peer_name,
        "BaseUrl": peer_url,
        # The account the PEER created for us: on alice we authenticate as peer-alice, because
        # that is the account bob made. Naming is from the remote server's point of view.
        "Username": "peer-" + who,
        "Password": peer_pass,
        "DeviceId": "p2pshare-%s-%s" % (local_sid, peer_sid),
        "AccessToken": "",
        "Enabled": True,
        "AutoImport": True,
        "AutoImportSizeCapBytes": 5368709120,
        "ShowDuplicateBadge": True,
        "HideOwnedItems": False,
        "ManifestEtag": ""
    }],
    "Share": {
        "Enabled": True,
        "LibraryIds": [lib_id],
        "MaxConcurrentUploads": 4,
        "ComputeHashEagerly": False
    }
}))
PYEOF
)

    local code
    code=$(curl -sS -o /dev/null -w '%{http_code}' -X POST \
        "$base/Plugins/7f3a1c62-9d84-4b21-8e57-2c6d0f9a4b13/Configuration" \
        -H "$(auth "$token")" -H 'Content-Type: application/json' \
        -d "$payload")
    echo "  [$who] plugin configured -> peer '$peerName' at $peerUrl (HTTP:$code)"
}


echo
echo "== 4. plugin peer config =="
echo "  alice server id: $ALICE_SID"
echo "  bob   server id: $BOB_SID"

configure_plugin alice "$ALICE" "$AT" "Bob"   "$BOB"   "$BOB_SID"   "$ALICE_SID" "$ALICE_LIB"
configure_plugin bob   "$BOB"   "$BT" "Alice" "$ALICE" "$ALICE_SID" "$BOB_SID"   "$BOB_LIB"

# The plugin derives its own device id from the local server id + peer server id, but writing an
# explicit value keeps the two sides visibly distinct in the UI and is what the runbook tells
# operators to do. A shared constant would make the peers evict each other's sessions.
echo
echo "NOTE: the plugin reads its configuration at startup, so restart both containers next."
