#!/bin/sh
# Entrypoint for the P2P Share test instances.
#
# Two jobs the stock Jellyfin entrypoint does not do:
#   1. Bind a specific HTTP port. Jellyfin reads its port from config/system.xml, not from an
#      environment variable, so the port has to be written before the server starts.
#   2. Install the plugin. Jellyfin loads plugins from <config>/plugins/<Name>/<Assembly>.dll.
set -eu

HTTP_PORT="${JELLYFIN_HTTP_PORT:-8096}"
HTTPS_PORT="${JELLYFIN_HTTPS_PORT:-8920}"
CONFIG_DIR="${JELLYFIN_CONFIG_DIR:-/config/config}"

echo "[p2p] preparing instance on HTTP port ${HTTP_PORT}"

mkdir -p "${CONFIG_DIR}" "${JELLYFIN_CACHE_DIR:-/cache}" "${JELLYFIN_LOG_DIR:-/config/log}"

# ---- 1. Pin the listening ports ------------------------------------------------------------
# Jellyfin 12.x keeps network settings in network.xml, NOT system.xml: the old
# <HttpServerPortNumber> element in system.xml is gone and is silently discarded (verified by
# starting an instance and observing that the element vanished from the rewritten file). The
# live property is InternalHttpPort in MediaBrowser.Common/Net/NetworkConfiguration.cs.
#
# With host networking, two instances on one host MUST get distinct ports, so this file is
# written before the server starts and re-asserted on every boot.
NETWORK_XML="${CONFIG_DIR}/network.xml"
if [ ! -f "${NETWORK_XML}" ]; then
    echo "[p2p] writing network.xml (HTTP ${HTTP_PORT}, HTTPS ${HTTPS_PORT})"
    cat > "${NETWORK_XML}" <<XMLEOF
<?xml version="1.0" encoding="utf-8"?>
<NetworkConfiguration xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
  <EnableUPnP>false</EnableUPnP>
  <EnableRemoteAccess>true</EnableRemoteAccess>
  <EnableIPv4>true</EnableIPv4>
  <EnableIPv6>false</EnableIPv6>
  <AutoDiscovery>false</AutoDiscovery>
  <RequireHttps>false</RequireHttps>
  <EnableHttps>false</EnableHttps>
  <InternalHttpPort>${HTTP_PORT}</InternalHttpPort>
  <PublicHttpPort>${HTTP_PORT}</PublicHttpPort>
  <InternalHttpsPort>${HTTPS_PORT}</InternalHttpsPort>
  <PublicHttpsPort>${HTTPS_PORT}</PublicHttpsPort>
</NetworkConfiguration>
XMLEOF
else
    # Jellyfin may rewrite the file, so re-assert the ports every boot.
    sed -i "s|<InternalHttpPort>[0-9]*</InternalHttpPort>|<InternalHttpPort>${HTTP_PORT}</InternalHttpPort>|" "${NETWORK_XML}"
    sed -i "s|<PublicHttpPort>[0-9]*</PublicHttpPort>|<PublicHttpPort>${HTTP_PORT}</PublicHttpPort>|" "${NETWORK_XML}"
fi

# ---- 2. Install the plugin -----------------------------------------------------------------
# Jellyfin expects <config>/plugins/<PluginFolder>/<Assembly>.dll, plus any third-party
# dependencies the server does not itself provide (here: the SQLite stack, including its
# native runtimes/ folder). The image ships no unzip and no python, so this copies the build
# output directly instead of extracting an archive. Rebuilding and restarting is enough to
# pick up a change, which keeps iteration fast.
PLUGIN_SRC_DIR="${P2P_PLUGIN_DIR:-/tmp/plugin}"
# Jellyfin scans <datadir>/plugins, which is a SIBLING of the config dir, not a child.
PLUGIN_DIR="${JELLYFIN_DATA_DIR:-/config}/plugins/P2P Share"

if [ -f "${PLUGIN_SRC_DIR}/Jellyfin.Plugin.P2PShare.dll" ]; then
    rm -rf "${PLUGIN_DIR}"
    mkdir -p "${PLUGIN_DIR}"
    cp -Rf "${PLUGIN_SRC_DIR}/." "${PLUGIN_DIR}/"
    echo "[p2p] installed plugin into ${PLUGIN_DIR}:"
    ls -la "${PLUGIN_DIR}"
else
    echo "[p2p] WARNING: plugin assembly not found in ${PLUGIN_SRC_DIR}; plugin will not load"
fi

echo "[p2p] starting jellyfin"
exec /jellyfin/jellyfin \
    --datadir "${JELLYFIN_DATA_DIR:-/config}" \
    --cachedir "${JELLYFIN_CACHE_DIR:-/cache}" \
    --configdir "${CONFIG_DIR}" \
    --logdir "${JELLYFIN_LOG_DIR:-/config/log}"
