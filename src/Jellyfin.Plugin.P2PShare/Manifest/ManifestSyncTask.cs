using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;
using Jellyfin.Plugin.P2PShare.Storage;
using Jellyfin.Plugin.P2PShare.Native;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Manifest;

/// <summary>
/// Daily task that pulls every peer's manifest.
/// </summary>
/// <remarks>
/// design-decisions §1: each instance publishes a daily manifest of what it is willing to serve.
/// design-decisions §10: unreachable peers must not fail the run.
/// </remarks>
public class ManifestSyncTask : IScheduledTask
{
    private readonly NativeLibraries _libraries;
    private readonly ManifestService _manifestService;
    private readonly ILogger<ManifestSyncTask> _logger;
    private readonly SingleRunGuard _runGuard = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="ManifestSyncTask"/> class.
    /// </summary>
    /// <param name="manifestService">Manifest service.</param>
    /// <param name="logger">Logger.</param>
    public ManifestSyncTask(NativeLibraries libraries, ManifestService manifestService, ILogger<ManifestSyncTask> logger)
    {
        _libraries = libraries;
        _manifestService = manifestService;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Sync shared item manifests from peers";

    /// <inheritdoc />
    public string Key => "P2PShareManifestSync";

    /// <inheritdoc />
    public string Description =>
        "Pulls the list of items each configured peer is willing to share. Peers that are "
        + "unreachable are reported but do not fail the run.";

    /// <inheritdoc />
    public string Category => "P2P Share";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();

        // Overlapping syncs write the same peer's catalogue rows from two transactions, and the
        // startup trigger fires close enough to a manual "Run" for this to happen in practice.
        if (!_runGuard.TryEnter(out var scope))
        {
            _logger.LogInformation("A manifest sync is already running; skipping this invocation");
            progress?.Report(100);
            return;
        }

        using (scope)
        {
            await _manifestService.SyncAllAsync(configuration, progress, cancellationToken).ConfigureAwait(false);
            await _libraries.SyncAsync(configuration, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(2).Ticks
        },

        // Also once at startup, so a fresh install is useful without waiting a day.
        new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.StartupTrigger
        }
    };
}
