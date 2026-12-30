using Jellyfin.Plugin.P2PShare.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Peers;

internal static class PeerSavePolicy
{
    internal const string Header = "X-Mesh-Allow-Saves";
    internal static bool Permitted(PeerConfig peer) => peer.Enabled && peer.OwnerAllowsSaves;

    internal static void Observe(PeerConfig peer, HttpResponseMessage response, ILogger logger)
    {
        // Old servers predate this header. Denials survive outages and unchanged manifests.
        var allowed = (response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.NotModified)
            && (!response.Headers.TryGetValues(Header, out var values)
                || values.SequenceEqual(["true"], StringComparer.OrdinalIgnoreCase));
        if (allowed == peer.OwnerAllowsSaves) return;
        peer.OwnerAllowsSaves = allowed;
        logger.TryPersistPeerCredentials();
    }
}
