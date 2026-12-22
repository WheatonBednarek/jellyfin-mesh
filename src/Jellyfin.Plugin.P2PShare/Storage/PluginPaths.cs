using System;
using System.IO;
using System.Runtime.InteropServices;
using MediaBrowser.Common.Configuration;

namespace Jellyfin.Plugin.P2PShare.Storage;

/// <summary>
/// Resolves the on-disk locations the plugin owns.
/// </summary>
public sealed class PluginPaths
{
    private const string PluginName = "P2PShare";

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginPaths"/> class.
    /// </summary>
    /// <param name="applicationPaths">Jellyfin's path provider.</param>
    public PluginPaths(IApplicationPaths applicationPaths)
    {
        ArgumentNullException.ThrowIfNull(applicationPaths);

        DataFolder = Path.Combine(applicationPaths.PluginConfigurationsPath, PluginName);
        Directory.CreateDirectory(DataFolder);

        // Bulk media goes under Jellyfin's cache volume, not the config folder. See
        // CacheStore.ResolveCacheDirectory for why.
        CacheFolder = applicationPaths.CachePath;

        // peers.json is the only place secrets are stored (HANDOFF §9).
        ConfigFilePath = Path.Combine(DataFolder, "peers.json");
        DatabasePath = Path.Combine(DataFolder, "state.db");
    }

    /// <summary>
    /// Gets the plugin data folder (configuration and small state only).
    /// </summary>
    public string DataFolder { get; }

    /// <summary>
    /// Gets Jellyfin's cache volume, where bulk media is stored.
    /// </summary>
    public string CacheFolder { get; }

    /// <summary>
    /// Gets the path of <c>peers.json</c>.
    /// </summary>
    public string ConfigFilePath { get; }

    /// <summary>
    /// Gets the path of <c>state.db</c>.
    /// </summary>
    public string DatabasePath { get; }

    /// <summary>
    /// Restricts a file's permissions to the owner where the platform supports it.
    /// </summary>
    /// <param name="path">The file to restrict.</param>
    /// <remarks>
    /// HANDOFF §9 requires that peer passwords are not world-readable. On Windows the
    /// Unix file mode is meaningless, so the call is skipped rather than throwing.
    /// </remarks>
    public static void RestrictToOwner(string path)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception)
        {
            // Best effort: an exotic filesystem must not stop the plugin from working.
        }
    }
}
