using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Storage;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Import;

/// <summary>
/// Nightly sweep that imports completed cache files into the real library.
/// </summary>
/// <remarks>
/// design-decisions §5.3: this alone is correct. It catches everything the stop event misses —
/// abandoned downloads, completes after the user left, and server restarts.
/// </remarks>
public class ImportSweepTask : IScheduledTask
{
    private readonly ImportService _importService;
    private readonly ILogger<ImportSweepTask> _logger;
    private readonly SingleRunGuard _runGuard = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="ImportSweepTask"/> class.
    /// </summary>
    /// <param name="importService">Import service.</param>
    /// <param name="logger">Logger.</param>
    public ImportSweepTask(ImportService importService, ILogger<ImportSweepTask> logger)
    {
        _importService = importService;
        _logger = logger;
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

        // An overlapping sweep is not benign: two runs both read imported = 0 for the same row and
        // both import it, and the loser can publish a partially written file. Skip rather than
        // queue, and say so, because silence here looks like a task that did nothing.
        if (!_runGuard.TryEnter(out var scope))
        {
            _logger.LogInformation("An import sweep is already running; skipping this invocation");
            progress?.Report(100);
            return;
        }

        using (scope)
        {
            await _importService.SweepAsync(configuration, cancellationToken).ConfigureAwait(false);
            progress?.Report(100);
        }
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
