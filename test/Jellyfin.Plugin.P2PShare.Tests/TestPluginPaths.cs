using System;
using System.IO;
using Jellyfin.Plugin.P2PShare.Storage;
using MediaBrowser.Common.Configuration;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Builders for plugin configuration in tests.
/// </summary>
internal static class TestConfiguration
{
    /// <summary>
    /// Builds a configuration that imports every media kind into one folder.
    /// </summary>
    /// <param name="root">The folder to use for every media type.</param>
    /// <returns>A configuration with per-type paths pointing at <paramref name="root"/>.</returns>
    /// <remarks>
    /// Lets a test that only cares about naming or containment ignore the per-type routing and
    /// still exercise the real planner. A test that cares WHERE a type lands should set the
    /// individual entries instead, so it can tell the two folders apart.
    /// </remarks>
    /// <summary>
    /// Sets the import folder for one media kind.
    /// </summary>
    /// <param name="configuration">Configuration to modify.</param>
    /// <param name="kind">Media kind, e.g. <c>Movie</c>.</param>
    /// <param name="path">Folder to use.</param>
    public static void SetImportPath(
        Jellyfin.Plugin.P2PShare.Configuration.PluginConfiguration configuration,
        string kind,
        string path)
    {
        configuration.ImportPaths.RemoveAll(e => string.Equals(e.Kind, kind, StringComparison.OrdinalIgnoreCase));
        configuration.ImportPaths.Add(new Jellyfin.Plugin.P2PShare.Configuration.ImportPathEntry
        {
            Kind = kind,
            Path = path
        });
    }

    public static Jellyfin.Plugin.P2PShare.Configuration.PluginConfiguration ForRoot(string root)
    {
        var configuration = new Jellyfin.Plugin.P2PShare.Configuration.PluginConfiguration();

        foreach (var (kind, _) in Jellyfin.Plugin.P2PShare.Import.ImportMediaKind.Configurable)
        {
            SetImportPath(configuration, kind, root);
        }

        return configuration;
    }
}

/// <summary>
/// Builds a <see cref="PluginPaths"/> rooted in a throwaway directory.
/// </summary>
/// <remarks>
/// The plugin's own services take Jellyfin's <see cref="IApplicationPaths"/>, which a unit test
/// has no host to supply. This stand-in is the minimum needed to exercise the real
/// <see cref="StateStore"/> — including its schema migration — against a real SQLite file, rather
/// than re-declaring the schema in the test and thereby testing nothing.
/// </remarks>
internal static class TestPluginPaths
{
    /// <summary>
    /// Creates plugin paths under a temporary root.
    /// </summary>
    /// <param name="root">The directory to root everything in.</param>
    /// <returns>Resolved plugin paths.</returns>
    public static PluginPaths Create(string root)
    {
        var applicationPaths = new StubApplicationPaths(root);
        return new PluginPaths(applicationPaths);
    }

    /// <summary>
    /// The smallest <see cref="IApplicationPaths"/> that satisfies <see cref="PluginPaths"/>.
    /// </summary>
    private sealed class StubApplicationPaths : IApplicationPaths
    {
        public StubApplicationPaths(string root)
        {
            DataPath = Path.Combine(root, "data");
            PluginConfigurationsPath = Path.Combine(DataPath, "plugins", "configurations");
            CachePath = Path.Combine(root, "cache");
            ConfigurationDirectoryPath = Path.Combine(root, "config");
            TempDirectory = Path.Combine(root, "temp");
            LogDirectoryPath = Path.Combine(root, "log");
            ProgramDataPath = root;
            ProgramSystemPath = root;
            PluginsPath = Path.Combine(DataPath, "plugins");
            WebPath = Path.Combine(root, "web");
            ImageCachePath = Path.Combine(CachePath, "images");
            TrickplayPath = Path.Combine(CachePath, "trickplay");
            BackupPath = Path.Combine(root, "backup");
            SystemConfigurationFilePath = Path.Combine(ConfigurationDirectoryPath, "system.xml");
            VirtualDataPath = "%DataPath%";

            foreach (var directory in new[] { DataPath, PluginConfigurationsPath, CachePath, ConfigurationDirectoryPath, TempDirectory })
            {
                Directory.CreateDirectory(directory);
            }
        }

        public string ProgramDataPath { get; }

        public string WebPath { get; }

        public string ProgramSystemPath { get; }

        public string DataPath { get; }

        public string ImageCachePath { get; }

        public string PluginsPath { get; }

        public string PluginConfigurationsPath { get; }

        public string LogDirectoryPath { get; }

        public string ConfigurationDirectoryPath { get; }

        public string SystemConfigurationFilePath { get; }

        public string CachePath { get; }

        public string TempDirectory { get; }

        public string VirtualDataPath { get; }

        public string TrickplayPath { get; }

        public string BackupPath { get; }

        public void CreateAndCheckMarker(string path, string markerName, bool recursive = false)
        {
            // Not used by PluginPaths.
        }

        /// <summary>
        /// Jellyfin validates its own path layout at startup; the stub has nothing to check.
        /// </summary>
        public void MakeSanityCheckOrThrow()
        {
            // Not used by PluginPaths.
        }

        /// <summary>
        /// Gets the metadata path, present on newer Jellyfin versions.
        /// </summary>
        public string MetadataPath => DataPath;
    }
}
