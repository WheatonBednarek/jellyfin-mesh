using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Configuration;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.P2PShare.Cache;

/// <summary>
/// Nightly task that keeps the cache under its configured ceiling.
/// </summary>
/// <remarks>
/// HANDOFF §6.2: LRU by last-played, never evicting a pinned item, an imported item, or anything
/// currently being read. This runs after the import sweep so that items which just became
/// imported are already exempt when eviction considers them.
/// </remarks>
public class CacheEvictionTask : IScheduledTask
{
    private readonly CacheEvictor _evictor;

    /// <summary>
    /// Initializes a new instance of the <see cref="CacheEvictionTask"/> class.
    /// </summary>
    /// <param name="evictor">The evictor.</param>
    public CacheEvictionTask(CacheEvictor evictor)
    {
        _evictor = evictor;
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

        var result = await _evictor.EvictToLimitAsync(configuration, cancellationToken).ConfigureAwait(false);

        if (result.EvictedKeys.Count > 0)
        {
            // Logged as an information line rather than a warning: trimming is routine.
            System.Diagnostics.Debug.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"P2P Share cache trimmed: {result.EvictedKeys.Count} item(s), {result.BytesReclaimed} bytes reclaimed."));
        }

        progress?.Report(100);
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
