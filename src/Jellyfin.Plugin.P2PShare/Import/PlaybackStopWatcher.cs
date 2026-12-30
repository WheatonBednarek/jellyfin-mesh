using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Native;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Channel;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Import;

/// <summary>
/// Watches for playback stopping and schedules an import check for that item.
/// </summary>
/// <remarks>
/// <para>
/// design-decisions §5.3: this fires when the <em>user</em> stops, which is not necessarily when the
/// download finished, so it is treated as "check now", not "move now" — hence the grace period.
/// It is a latency optimisation only; the nightly sweep is what guarantees correctness.
/// </para>
/// <para>
/// Registered via <c>AddHostedService</c> from the plugin's own <c>IPluginServiceRegistrator</c>,
/// which is verified to work (ApplicationHost.cs:490-492).
/// </para>
/// </remarks>
public class PlaybackStopWatcher : IHostedService, IDisposable
{
    private readonly NativeCatalog _catalog;
    private readonly ISessionManager _sessionManager;
    private readonly ImportService _importService;
    private readonly ILogger<PlaybackStopWatcher> _logger;

    // Scheduled post-playback import checks, keyed by cache key so repeats coalesce.
    private readonly ConcurrentDictionary<string, Task> _pending = new(StringComparer.Ordinal);

    private CancellationTokenSource? _shutdown;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackStopWatcher"/> class.
    /// </summary>
    /// <param name="sessionManager">Session manager.</param>
    /// <param name="importService">Import service.</param>
    /// <param name="logger">Logger.</param>
    public PlaybackStopWatcher(
        NativeCatalog catalog,
        ISessionManager sessionManager,
        ImportService importService,
        ILogger<PlaybackStopWatcher> logger)
    {
        _catalog = catalog;
        _sessionManager = sessionManager;
        _importService = importService;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _shutdown = new CancellationTokenSource();
        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        _logger.LogDebug("P2P Share playback watcher started");
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;

        // Cancel the delayed imports still waiting out their grace period, then wait briefly for
        // them to observe it. Without this, a restart left tasks sleeping for the full grace
        // period and then running against a container that was already being torn down.
        var shutdown = Interlocked.Exchange(ref _shutdown, null);
        if (shutdown is not null)
        {
            await shutdown.CancelAsync().ConfigureAwait(false);

            var pending = _pending.Values.ToArray();
            if (pending.Length > 0)
            {
                try
                {
                    await Task.WhenAll(pending)
                        .WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
                {
                    // Shutting down anyway; the sweep is the backstop.
                }
            }

            shutdown.Dispose();
        }
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        try
        {
            var configuration = Plugin.Instance?.Configuration;
            if (configuration is null || !configuration.HasAnyImportPath)
            {
                return;
            }

            var path = e.Item?.Path;
            var cacheKey = _catalog.Resolve(path)?.CacheKey;
            if (cacheKey is null && e.Item?.ChannelId != Guid.Empty && e.Item?.ExternalId is { } externalId)
            {
                cacheKey = PeerChannel.StripMetadataSuffix(externalId);
            }

            const string marker = "/P2PShare/Stream/";
            if (cacheKey is null && path?.IndexOf(marker, StringComparison.Ordinal) is >= 0 and var index)
            {
                cacheKey = path[(index + marker.Length)..].Split('?', 2)[0].Trim('/');
            }

            if (cacheKey is null || !CacheStore.IsWellFormedCacheKey(cacheKey))
            {
                return;
            }

            var grace = configuration.ImportGracePeriod;

            // Fire and forget on a background task: the download may still be finishing, and we
            // must not block the session's event dispatch.
            //
            // The tasks are tracked and cancellable rather than truly detached. Previously nothing
            // held them, nothing cancelled the two-minute grace delay on shutdown, and every
            // repeated stop for the same item started another one — so N stops meant N sleeping
            // tasks, each still firing after the host began tearing down.
            var token = _shutdown?.Token ?? CancellationToken.None;

            var task = Task.Run(
                async () =>
                {
                    try
                    {
                        if (grace > TimeSpan.Zero)
                        {
                            await Task.Delay(grace, token).ConfigureAwait(false);
                        }

                        await _importService.TryImportAsync(configuration, cacheKey, token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Shutting down: the nightly sweep will pick this up.
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Post-playback import check failed for {Key}", cacheKey);
                    }
                    finally
                    {
                        _pending.TryRemove(cacheKey, out _);
                    }
                },
                CancellationToken.None);

            // One pending import per key: a user stopping and restarting the same item repeatedly
            // must not stack up duplicate work.
            if (_pending.TryAdd(cacheKey, task))
            {
                _ = task;
            }
        }
        catch (Exception ex)
        {
            // Never let this handler throw into Jellyfin's event dispatch.
            _logger.LogDebug(ex, "PlaybackStopped handler failed");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        _disposed = true;
        GC.SuppressFinalize(this);
    }
}
