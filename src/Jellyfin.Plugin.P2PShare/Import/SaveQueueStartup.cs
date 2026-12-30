using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Import;

internal sealed class SaveQueueStartup(ManualSave saves, IHostApplicationLifetime lifetime,
    ILogger<SaveQueueStartup> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        lifetime.ApplicationStarted.Register(() =>
        {
            // Damage to a plugin queue must never prevent Jellyfin from starting.
            try { saves.StartQueue(); }
            catch (Exception ex) { logger.LogError(ex, "Unable to restore the Mesh save queue"); }
        });
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
