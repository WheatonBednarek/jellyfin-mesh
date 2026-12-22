using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Import;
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
/// HANDOFF §6.3: this fires when the <em>user</em> stops, which is not necessarily when the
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
    private readonly ISessionManager _sessionManager;
    private readonly ImportService _importService;
    private readonly ILogger<PlaybackStopWatcher> _logger;

    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackStopWatcher"/> class.
    /// </summary>
    /// <param name="sessionManager">Session manager.</param>
    /// <param name="importService">Import service.</param>
    /// <param name="logger">Logger.</param>
    public PlaybackStopWatcher(
        ISessionManager sessionManager,
        ImportService importService,
        ILogger<PlaybackStopWatcher> logger)
    {
        _sessionManager = sessionManager;
        _importService = importService;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        _logger.LogDebug("P2P Share playback watcher started");
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        return Task.CompletedTask;
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        try
        {
            var configuration = Plugin.Instance?.Configuration;
            if (configuration is null || string.IsNullOrWhiteSpace(configuration.ImportPath))
            {
                return;
            }

            var path = e.Item?.Path;
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            // Extract the cache key from our own stream path: /P2PShare/Stream/{cacheKey}
            const string marker = "/P2PShare/Stream/";
            var index = path.IndexOf(marker, StringComparison.Ordinal);
            if (index < 0)
            {
                return;
            }

            var cacheKey = path[(index + marker.Length)..].Trim('/');
            if (string.IsNullOrEmpty(cacheKey))
            {
                return;
            }

            var grace = configuration.ImportGracePeriod;

            // Fire and forget on a background task: the download may still be finishing, and we
            // must not block the session's event dispatch.
            _ = Task.Run(
                async () =>
                {
                    try
                    {
                        if (grace > TimeSpan.Zero)
                        {
                            await Task.Delay(grace).ConfigureAwait(false);
                        }

                        await _importService.TryImportAsync(configuration, cacheKey, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Post-playback import check failed for {Key}", cacheKey);
                    }
                },
                CancellationToken.None);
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
