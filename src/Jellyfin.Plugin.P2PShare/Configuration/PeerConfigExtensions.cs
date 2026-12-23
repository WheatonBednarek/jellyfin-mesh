using System;
using Jellyfin.Plugin.P2PShare.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Configuration;

/// <summary>
/// Helpers for identifying a configured peer.
/// </summary>
public static class PeerConfigExtensions
{
    /// <summary>
    /// Gets the stable identity of a peer.
    /// </summary>
    /// <param name="peer">The peer configuration.</param>
    /// <returns>The peer's server id, falling back to its base URL.</returns>
    /// <remarks>
    /// One implementation, deliberately. This expression was copy-pasted into four classes, and a
    /// single divergent copy would silently break the mapping between a stored manifest row's
    /// <c>peer_server_id</c> and the configuration entry that can actually reach it — every item
    /// from that peer would report "the peer that owns this item is no longer configured".
    /// </remarks>
    public static string ResolvePeerId(this PeerConfig peer)
    {
        ArgumentNullException.ThrowIfNull(peer);

        return string.IsNullOrWhiteSpace(peer.ServerId) ? peer.BaseUrl : peer.ServerId;
    }

    /// <summary>
    /// Persists the plugin configuration after a peer's credentials change.
    /// </summary>
    /// <param name="logger">Logger for a best-effort failure.</param>
    /// <remarks>
    /// <para>
    /// A derived device id and a freshly issued access token are both written onto the live
    /// <see cref="PeerConfig"/> object. Neither used to survive a restart, because nothing ever
    /// called a save: the class documentation claimed tokens were "cached in peers.json and reused
    /// indefinitely", but no code path wrote the file. Every restart therefore discarded the token
    /// and re-authenticated against every peer, and a derived device id was recomputed each time.
    /// </para>
    /// <para>
    /// Best effort on purpose. Failing to persist must never fail a sync: the worst outcome is
    /// that the next restart authenticates again, which is exactly the old behaviour.
    /// </para>
    /// </remarks>
    public static void TryPersistPeerCredentials(this ILogger logger)
    {
        try
        {
            // SaveConfiguration() writes the LIVE configuration object. Calling the overload that
            // takes a configuration would REPLACE the instance (BasePluginOfT.UpdateConfiguration),
            // discarding the very changes being saved.
            Plugin.Instance?.SaveConfiguration();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or NotSupportedException)
        {
            logger.LogWarning(ex, "Could not persist peer credentials; the next restart will re-authenticate");
        }
    }
}
