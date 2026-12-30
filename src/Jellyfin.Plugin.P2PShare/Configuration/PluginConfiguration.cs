using System;
using System.Collections.Generic;
using Jellyfin.Plugin.P2PShare.Import;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.P2PShare.Configuration;

/// <summary>
/// Root plugin configuration, persisted as <c>peers.json</c>.
/// </summary>
/// <remarks>
/// design-decisions §8: secrets live only here, so the file is permission-restricted on write.
/// </remarks>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets whether to index shared movies and shows in dedicated Jellyfin libraries.</summary>
    public bool EnableNativeLibraries { get; set; }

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
    /// design-decisions §5.3: defaults to a dedicated plugin-owned library named "Shared Imports" so
    /// curated libraries are not polluted. Users who want items merged into their Movies tile
    /// can enable Jellyfin's view grouping, which requires a real <c>ICollectionFolder</c>.
    /// </remarks>
    public Guid ImportLibraryId { get; set; } = Guid.Empty;

    /// <summary>
    /// Gets or sets the media folder imported files are written into, keyed by media kind.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One path per media type, because Jellyfin libraries are typed: a "Movies" library expects
    /// <c>&lt;name&gt; (year)/file</c> and a "Shows" library expects <c>&lt;series&gt;/Season NN/file</c>.
    /// A single import folder cannot satisfy both — an imported episode landing in a Movies
    /// library shows up as a broken film, and an imported film landing in a Shows library shows up
    /// as nothing at all. Each type therefore names the library it belongs in.
    /// </para>
    /// <para>
    /// A LIST rather than a dictionary, because Jellyfin persists plugin configuration with
    /// <see cref="System.Xml.Serialization.XmlSerializer"/>, which cannot serialise anything
    /// implementing <c>IDictionary</c>. Attempting it made configuration loading throw
    /// <c>NotSupportedException</c> for the whole plugin, so the settings page and every scheduled
    /// task failed. See <see cref="GetImportPath"/> for the dictionary-like lookup callers use.
    /// </para>
    /// <para>
    /// A list rather than one property per type: adding music or books later is an entry here plus
    /// a row in the settings page, with no change to the planner or the save handler.
    /// </para>
    /// <para>
    /// A type with no path configured is simply not imported; the entry stays in the cache and the
    /// reason is logged. Guessing a destination would put files where nothing scans them.
    /// </para>
    /// </remarks>
    public List<ImportPathEntry> ImportPaths { get; set; } = new()
    {
        new ImportPathEntry { Kind = ImportMediaKind.Movie, Path = string.Empty },
        new ImportPathEntry { Kind = ImportMediaKind.Episode, Path = string.Empty }
    };

    /// <summary>
    /// Gets a value indicating whether any media type has an import folder configured.
    /// </summary>
    /// <remarks>
    /// Used as a cheap early-out before doing per-item work. It answers "is importing on at all",
    /// whereas the planner answers "where does THIS item go" — a type with no folder is skipped
    /// there, with a reason, rather than being reported as a global setting.
    /// </remarks>
    public bool HasAnyImportPath =>
        ImportPaths is not null && ImportPaths.Any(e => !string.IsNullOrWhiteSpace(e.Path));

    /// <summary>
    /// Gets the configured import folder for a media kind, if any.
    /// </summary>
    /// <param name="kind">The media kind, as published in a manifest.</param>
    /// <returns>The configured folder, or null.</returns>
    public string? GetImportPath(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind) || ImportPaths is null)
        {
            return null;
        }

        foreach (var entry in ImportPaths)
        {
            if (string.Equals(entry.Kind, kind, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(entry.Path))
            {
                return entry.Path;
            }
        }

        return null;
    }

    /// <summary>
    /// Gets or sets a value indicating whether the nightly import sweep runs.
    /// </summary>
    /// <remarks>design-decisions §5.3: the sweep alone is correct; the stop event is a latency win.</remarks>
    public bool EnableNightlyImportSweep { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether a dry-run is enforced for all imports.
    /// </summary>
    /// <remarks>
    /// design-decisions §5.3 risk mitigation: show generated paths before committing. When true nothing
    /// is hardlinked; the planned actions are recorded and surfaced in the diagnostics view.
    /// </remarks>
    public bool ImportDryRun { get; set; }

    /// <summary>
    /// Gets or sets the grace period after playback stops before an import is attempted.
    /// </summary>
    /// <remarks>
    /// design-decisions §5.3: PlaybackStopped means "the user stopped", not "the download finished".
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
