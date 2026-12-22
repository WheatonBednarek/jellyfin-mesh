using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.P2PShare.Manifest;

/// <summary>
/// Daily task that pulls every peer's manifest.
/// </summary>
/// <remarks>
/// HANDOFF §1: each instance publishes a daily manifest of what it is willing to serve.
/// HANDOFF §12: unreachable peers must not fail the run.
/// </remarks>
public class ManifestSyncTask : IScheduledTask
{
    private readonly ManifestService _manifestService;

    /// <summary>
    /// Initializes a new instance of the <see cref="ManifestSyncTask"/> class.
    /// </summary>
    /// <param name="manifestService">Manifest service.</param>
    public ManifestSyncTask(ManifestService manifestService)
    {
        _manifestService = manifestService;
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
        await _manifestService.SyncAllAsync(configuration, progress, cancellationToken).ConfigureAwait(false);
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
