using System;
using System.IO;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Storage;

namespace Jellyfin.Plugin.P2PShare.Cache;

/// <summary>
/// Resolves the cache directory, from one place.
/// </summary>
/// <remarks>
/// Deliberately the single implementation. The store, verifier, evictor and importer must all
/// agree on where cached bytes live; when two of them derived it independently, a completed
/// download was written to one root while finalize looked in another. The file stayed
/// <c>.part</c> forever and was never imported, and the only clue was a path in a warning line.
/// </remarks>
public sealed class CachePathResolver
{
    private readonly PluginPaths _paths;

    /// <summary>
    /// Initializes a new instance of the <see cref="CachePathResolver"/> class.
    /// </summary>
    /// <param name="paths">Plugin paths, which know Jellyfin's cache volume.</param>
    public CachePathResolver(PluginPaths paths)
    {
        _paths = paths;
    }

    /// <summary>
    /// Resolves the cache directory for a configuration.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <returns>The cache directory.</returns>
    public string Resolve(PluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        if (!string.IsNullOrWhiteSpace(configuration.CachePath))
        {
            return configuration.CachePath;
        }

        // Bulk media belongs under Jellyfin's cache volume, never the configuration folder: the
        // config area is small, is expected to be backed up, and holds the peer credentials.
        return !string.IsNullOrWhiteSpace(_paths.CacheFolder)
            ? Path.Combine(_paths.CacheFolder, "p2pshare")
            : Path.Combine(_paths.DataFolder, "cache");
    }

    /// <summary>
    /// Gets the .part path for a cache key.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="cacheKey">The cache key.</param>
    /// <returns>The part file path.</returns>
    public string GetPartPath(PluginConfiguration configuration, string cacheKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheKey);

        return Path.Combine(
            Resolve(configuration),
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{cacheKey}.part"));
    }
}
