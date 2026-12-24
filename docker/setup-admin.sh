#!/usr/bin/env bash
# Bring the two test Jellyfin instances through first-run setup.
#
# Usage: ./docker/setup-admin.sh
#
# WHY THE ORDER MATTERS (learned the hard way):
#   StartupController carries [Authorize(Policy = FirstTimeSetupOrElevated)], so its endpoints
#   are callable WITHOUT a token ONLY while IsStartupWizardCompleted is false. Calling
#   POST /Startup/Complete first therefore locks the remaining calls behind administrator
#   auth — and there is no administrator yet, so everything after it 401s. The correct order is:
#
#       POST /Startup/User   (sets the first user's name and password; 404 if no user exists)
#       POST /Startup/RemoteAccess
#       POST /Startup/Complete   (last)
set -uo pipefail

AUTH='MediaBrowser Client="p2p-test", Device="p2p-test", DeviceId="p2p-setup", Version="1.0.0"'
ADMIN_USER=${ADMIN_USER:-admin}
ADMIN_PASS=${ADMIN_PASS:-testpassword123}

setup_one() {
    local name=$1 base=$2

    echo "  [$name] $base"

    local completed
    completed=$(curl -sS "$base/System/Info/Public" \
        | python3 -c 'import json,sys; print(json.load(sys.stdin).get("StartupWizardCompleted"))' 2>/dev/null)

    if [ "$completed" = "True" ]; then
        echo "  [$name] wizard already complete; skipping"
        return 0
    fi

    # 0. Force user initialization. UserManager.InitializeAsync() is what CREATES the default
    #    first user, and the only unauthenticated trigger for it is GET /Startup/User (which
    #    calls it before reading). Without this, POST /Startup/User 404s with "No user exists
    #    after initialization" — verified against StartupController.GetFirstUser and
    #    Jellyfin.Server.Implementations/Users/UserManager.cs:764.
    local init_code
    init_code=$(curl -sS -o /tmp/p2p-init.out -w '%{http_code}' "$base/Startup/User" \
        -H "Authorization: $AUTH")
    echo "  [$name] GET /Startup/User (initialise) -> HTTP $init_code"

    # 1. Set the first user's credentials. This must happen while the wizard is still open.
    local code
    code=$(curl -sS -o /tmp/p2p-user.out -w '%{http_code}' -X POST "$base/Startup/User" \
        -H "Authorization: $AUTH" -H 'Content-Type: application/json' \
        -d "{\"Name\":\"$ADMIN_USER\",\"Password\":\"$ADMIN_PASS\"}")
    echo "  [$name] POST /Startup/User -> HTTP $code"
    if [ "$code" != "204" ] && [ "$code" != "200" ]; then
        echo "  [$name] WARNING: unexpected status; response was: $(head -c 200 /tmp/p2p-user.out)"
    fi

    # 2. Allow remote access, which an off-LAN peer requires (design-decisions §3.5).
    code=$(curl -sS -o /dev/null -w '%{http_code}' -X POST "$base/Startup/RemoteAccess" \
        -H "Authorization: $AUTH" -H 'Content-Type: application/json' \
        -d '{"EnableRemoteAccess":true,"EnableAutomaticPortMapping":false}')
    echo "  [$name] POST /Startup/RemoteAccess -> HTTP $code"

    # 3. Finish the wizard, which closes the unauthenticated window.
    code=$(curl -sS -o /dev/null -w '%{http_code}' -X POST "$base/Startup/Complete" \
        -H "Authorization: $AUTH")
    echo "  [$name] POST /Startup/Complete -> HTTP $code"
}

login() {
    local base=$1
    curl -sS -X POST "$base/Users/AuthenticateByName" \
        -H "Authorization: $AUTH" -H 'Content-Type: application/json' \
        -d "{\"Username\":\"$ADMIN_USER\",\"Pw\":\"$ADMIN_PASS\"}" \
        | python3 -c 'import json,sys
try:
    print(json.load(sys.stdin).get("AccessToken",""))
except Exception:
    print("")'
}

echo "== first-run setup =="
setup_one alice http://127.0.0.1:18096
setup_one bob   http://127.0.0.1:18097

echo
echo "== admin login =="
ALICE_TOKEN=$(login http://127.0.0.1:18096)
BOB_TOKEN=$(login http://127.0.0.1:18097)

if [ -z "$ALICE_TOKEN" ] || [ -z "$BOB_TOKEN" ]; then
    echo "FATAL: admin login failed (alice='${ALICE_TOKEN:0:6}' bob='${BOB_TOKEN:0:6}')"
    exit 1
fi

echo "  alice: ${#ALICE_TOKEN} char token"
echo "  bob:   ${#BOB_TOKEN} char token"

umask 077
cat > docker/p2p-tokens.env <<EOF
ALICE_TOKEN=$ALICE_TOKEN
BOB_TOKEN=$BOB_TOKEN
ALICE=http://127.0.0.1:18096
BOB=http://127.0.0.1:18097
EOF
echo "  tokens -> docker/p2p-tokens.env"
