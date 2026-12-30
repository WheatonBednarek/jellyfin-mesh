using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;
using Jellyfin.Plugin.P2PShare.Storage;

namespace Jellyfin.Plugin.P2PShare.Native;

/// <summary>Resolves managed Jellyfin entries against the current peer configuration.</summary>
/// <remarks>
/// The scanner only needs a video extension. A comment-only shortcut cannot be used to
/// fetch media, even if a user downloads the file. Playback mints a fresh scoped URL.
/// </remarks>
public sealed class NativeCatalog(PluginPaths paths, ManifestCache cache)
{
    internal const string Marker = "# P2PShare ";
    internal const string ParentMarker = ".p2pshare";
    internal string Root { get; } = Path.Combine(paths.DataFolder, "libraries");

    internal static string Hash(string value)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    internal bool Owns(string? path)
        => path is not null && path.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    internal static bool CanIndex(StoredManifestItem row)
        => CacheStore.IsWellFormedCacheKey(row.CacheKey) && !row.Item.IsAudio
            && (row.Kind == "Movie" || (row.Kind == "Episode"
                && !string.IsNullOrWhiteSpace(row.Item.SeriesName)
                && row.Item.ParentIndexNumber is >= 0 and <= 9999
                && row.Item.IndexNumber is >= 0 and <= 99999));

    internal StoredManifestItem? Resolve(string? path)
    {
        if (!Owns(path) || Plugin.Instance?.Configuration is not { EnableNativeLibraries: true } config)
        {
            return null;
        }

        var marker = path!.EndsWith(".strm", StringComparison.Ordinal) ? path : Path.Combine(path, ParentMarker);
        try
        {
            if (!File.Exists(marker) || new FileInfo(marker).Length > 256)
            {
                return null;
            }

            var text = File.ReadAllText(marker);
            if (!text.StartsWith(Marker, StringComparison.Ordinal)
                || text[Marker.Length..].Split(' ') is not [var peerHash, var key, _, _]
                || !CacheStore.IsWellFormedCacheKey(key))
            {
                return null;
            }

            var peer = config.Peers.FirstOrDefault(p => p.Enabled && Hash(p.ResolvePeerId()) == peerHash);
            return peer is null ? null : cache.GetItemForPeer(peer.ResolvePeerId(), key);
        }
        catch (IOException)
        {
            // A scan can race removal of the final item in a season.
            return null;
        }
    }
}
