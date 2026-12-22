using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.P2PShare.Import;

/// <summary>
/// Nightly sweep that imports completed cache files into the real library.
/// </summary>
/// <remarks>
/// HANDOFF §6.3: this alone is correct. It catches everything the stop event misses —
/// abandoned downloads, completes after the user left, and server restarts.
/// </remarks>
public class ImportSweepTask : IScheduledTask
{
    private readonly ImportService _importService;

    /// <summary>
    /// Initializes a new instance of the <see cref="ImportSweepTask"/> class.
    /// </summary>
    /// <param name="importService">Import service.</param>
    public ImportSweepTask(ImportService importService)
    {
        _importService = importService;
    }

    /// <inheritdoc />
    public string Name => "Import shared items into the library";

    /// <inheritdoc />
    public string Key => "P2PShareImportSweep";

    /// <inheritdoc />
    public string Description =>
        "Hardlinks completed shared downloads into the configured library so they become normal "
        + "library items.";

    /// <inheritdoc />
    public string Category => "P2P Share";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();

        if (!configuration.EnableNightlyImportSweep)
        {
            progress?.Report(100);
            return;
        }

        await _importService.SweepAsync(configuration, cancellationToken).ConfigureAwait(false);
        progress?.Report(100);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        // Nightly, off-peak.
        new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(3).Ticks
        }
    };
}
