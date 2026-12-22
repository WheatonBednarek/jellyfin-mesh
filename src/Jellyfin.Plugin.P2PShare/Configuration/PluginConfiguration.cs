using System;
using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.P2PShare.Configuration;

/// <summary>
/// Root plugin configuration, persisted as <c>peers.json</c>.
/// </summary>
/// <remarks>
/// HANDOFF §9: secrets live only here, so the file is permission-restricted on write.
/// </remarks>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets the absolute path of the media cache directory.
    /// </summary>
    public string CachePath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the cache size ceiling in bytes.
    /// </summary>
    public long CacheLimitBytes { get; set; } = 100L * 1024 * 1024 * 1024;

    /// <summary>
    /// Gets or sets the library that imported items are hardlinked into.
    /// </summary>
    /// <remarks>
    /// HANDOFF §6.3: defaults to a dedicated plugin-owned library named "Shared Imports" so
    /// curated libraries are not polluted. Users who want items merged into their Movies tile
    /// can enable Jellyfin's view grouping, which requires a real <c>ICollectionFolder</c>.
    /// </remarks>
    public Guid ImportLibraryId { get; set; } = Guid.Empty;

    /// <summary>
    /// Gets or sets the media folder imported files are written into.
    /// </summary>
    public string ImportPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the nightly import sweep runs.
    /// </summary>
    /// <remarks>HANDOFF §6.3: the sweep alone is correct; the stop event is a latency win.</remarks>
    public bool EnableNightlyImportSweep { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether a dry-run is enforced for all imports.
    /// </summary>
    /// <remarks>
    /// HANDOFF §6.3 risk mitigation: show generated paths before committing. When true nothing
    /// is hardlinked; the planned actions are recorded and surfaced in the diagnostics view.
    /// </remarks>
    public bool ImportDryRun { get; set; }

    /// <summary>
    /// Gets or sets the grace period after playback stops before an import is attempted.
    /// </summary>
    /// <remarks>
    /// HANDOFF §6.3: PlaybackStopped means "the user stopped", not "the download finished".
    /// </remarks>
    public TimeSpan ImportGracePeriod { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Gets or sets the configured peers.
    /// </summary>
    public List<PeerConfig> Peers { get; set; } = new();

    /// <summary>
    /// Gets or sets what we share with peers.
    /// </summary>
    public ShareConfig Share { get; set; } = new();
}
