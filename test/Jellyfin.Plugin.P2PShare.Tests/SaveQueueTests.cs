using System.Text.Json;
using Jellyfin.Plugin.P2PShare.Import;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

public sealed class SaveQueueTests
{
    [Fact]
    public void RecoveryRemovesInterruptedStagingAndPersistsRetryAndCancellation()
    {
        var root = Directory.CreateTempSubdirectory("mesh-queue-").FullName;
        try
        {
            var paths = TestPluginPaths.Create(root);
            var mediaRoot = Path.Combine(root, "media");
            var folder = Path.Combine(mediaRoot, "Movie");
            Directory.CreateDirectory(folder);
            var id = new string('a', 32);
            var part = Path.Combine(folder, $".mesh-{id}.part");
            File.WriteAllText(part, "partial");
            var destination = Path.Combine(folder, "Movie.mkv");
            var queuePath = Path.Combine(paths.DataFolder, "save-queue.json");
            File.WriteAllText(queuePath, JsonSerializer.Serialize(new
            {
                Version = 1,
                Jobs = new[] { new { Id = id, Title = "Movie", Bytes = 7L, Total = 100L,
                    Running = true, Message = "Saving", State = "Saving", Library = "Movies", Destination = destination, Root = mediaRoot } }
            }));
            var lifetime = new StoppedLifetime();
            ManualSave Create() => new(null!, null!, null!, null!, null!, lifetime,
                NullLogger<ManualSave>.Instance, paths, null!);

            var first = Create();
            first.StartQueue();
            Assert.False(File.Exists(part));
            Assert.Equal("Failed", Assert.Single(first.Queue).State);
            Assert.Equal("Queued", first.Retry(id).State);
            Assert.Equal("Cancelled", first.Cancel(id).State);
            var restarted = Create();
            restarted.StartQueue();
            Assert.Equal("Cancelled", Assert.Single(restarted.Queue).State);
            Assert.Equal("Queued", restarted.Retry(id).State);
            Assert.Equal("Queued", restarted.Retry(id).State);
            Assert.Single(restarted.Queue);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private sealed class StoppedLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => new(canceled: true);
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
