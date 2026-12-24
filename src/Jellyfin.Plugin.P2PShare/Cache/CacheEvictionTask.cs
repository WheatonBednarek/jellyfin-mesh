using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Storage;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Cache;

/// <summary>
/// Nightly task that keeps the cache under its configured ceiling.
/// </summary>
/// <remarks>
/// design-decisions §5.2: LRU by last-played, never evicting a pinned item, an imported item, or anything
/// currently being read. This runs after the import sweep so that items which just became
/// imported are already exempt when eviction considers them.
/// </remarks>
public class CacheEvictionTask : IScheduledTask
{
    private readonly CacheEvictor _evictor;
    private readonly ILogger<CacheEvictionTask> _logger;
    private readonly SingleRunGuard _runGuard = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="CacheEvictionTask"/> class.
    /// </summary>
    /// <param name="evictor">The evictor.</param>
    /// <param name="logger">Logger.</param>
    public CacheEvictionTask(CacheEvictor evictor, ILogger<CacheEvictionTask> logger)
    {
        _evictor = evictor;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Trim the shared media cache";

    /// <inheritdoc />
    public string Key => "P2PShareCacheEviction";

    /// <inheritdoc />
    public string Description =>
        "Removes least-recently-played cached items to keep the cache within its size limit. "
        + "Pinned items, imported items, and anything currently being watched are never removed.";

    /// <inheritdoc />
    public string Category => "P2P Share";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();

        // Two overlapping eviction passes each measure the cache before the other has finished
        // deleting, so the second can reclaim well past the configured ceiling.
        if (!_runGuard.TryEnter(out var scope))
        {
            _logger.LogInformation("A cache eviction pass is already running; skipping this invocation");
            progress?.Report(100);
            return;
        }

        using (scope)
        {
            var result = await _evictor.EvictToLimitAsync(configuration, cancellationToken).ConfigureAwait(false);

            if (result.EvictedKeys.Count > 0)
            {
                // Logged through ILogger, not Debug.WriteLine: the previous version wrote to the
                // debugger, which does not exist in a Release server, so the summary was invisible
                // in exactly the deployment where an operator needs it.
                _logger.LogInformation(
                    "Cache trimmed: {Count} item(s), {Bytes} bytes reclaimed",
                    result.EvictedKeys.Count,
                    result.BytesReclaimed);
            }

            progress?.Report(100);
        }
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        // After the 03:00 import sweep, so newly imported items are already exempt.
        new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(4).Ticks
        }
    };
}
