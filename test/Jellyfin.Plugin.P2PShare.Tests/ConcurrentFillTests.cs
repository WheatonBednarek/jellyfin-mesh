using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Cache;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

public class ConcurrentFillTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task WaiterReturnsAsSoonAsItsBytesAreFlushed()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            await using var handle = new CacheEntryHandle("key", path);
            var started = Signal();
            var releaseFirst = Signal();
            var releaseRest = Signal();
            async Task<long> Fetch(long from, long want, CancellationToken ct)
            {
                started.TrySetResult(true);
                await releaseFirst.Task.WaitAsync(ct);
                await handle.WriteAtHighWaterMarkAsync(new byte[] { 1, 2 }, 2, ct);
                await releaseRest.Task.WaitAsync(ct);
                await handle.WriteAtHighWaterMarkAsync(new byte[] { 3, 4 }, 2, ct);
                return 4;
            }

            var owner = handle.EnsureExtentAsync(4, Fetch, CancellationToken.None);
            await started.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            var waiter = handle.EnsureExtentAsync(2, Fetch, CancellationToken.None);
            releaseFirst.TrySetResult(true);
            try
            {
                await waiter.WaitAsync(Timeout, TestContext.Current.CancellationToken);
                Assert.False(owner.IsCompleted);
                Assert.Equal(new byte[] { 1, 2 }, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
            }
            finally
            {
                releaseRest.TrySetResult(true);
                await owner.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task CancellingWaiterDoesNotCancelWriterOrOtherWaiter()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            await using var handle = new CacheEntryHandle("key", path);
            var started = Signal();
            var release = Signal();
            async Task<long> Fetch(long from, long want, CancellationToken ct)
            {
                started.TrySetResult(true);
                await release.Task.WaitAsync(ct);
                await handle.WriteAtHighWaterMarkAsync(new byte[] { 1, 2 }, 2, ct);
                return 2;
            }

            var owner = handle.EnsureExtentAsync(2, Fetch, CancellationToken.None);
            await started.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            using var cts = new CancellationTokenSource();
            var cancelled = handle.EnsureExtentAsync(2, Fetch, cts.Token);
            var survivor = handle.EnsureExtentAsync(2, Fetch, CancellationToken.None);
            cts.Cancel();
            try
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Timeout, TestContext.Current.CancellationToken));
                Assert.False(owner.IsCompleted);
            }
            finally
            {
                release.TrySetResult(true);
                await Task.WhenAll(owner, survivor).WaitAsync(Timeout, TestContext.Current.CancellationToken);
            }

            Assert.Equal(2, handle.TrackedExtent);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task SurvivingWaiterResumesAfterOwnerCancellation()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            await using var handle = new CacheEntryHandle("key", path);
            var partial = Signal();
            var active = 0;
            var calls = 0;
            async Task<long> Fetch(long from, long want, CancellationToken ct)
            {
                Assert.Equal(1, Interlocked.Increment(ref active));
                try
                {
                    var call = Interlocked.Increment(ref calls);
                    if (call == 1)
                    {
                        Assert.Equal(0, from);
                        await handle.WriteAtHighWaterMarkAsync(new byte[] { 1, 2 }, 2, ct);
                        partial.TrySetResult(true);
                        await Task.Delay(Timeout, ct);
                        throw new InvalidOperationException("Owner was not cancelled.");
                    }

                    Assert.Equal(2, from);
                    await handle.WriteAtHighWaterMarkAsync(new byte[] { 3, 4 }, 2, ct);
                    return 2;
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            }

            using var cts = new CancellationTokenSource();
            var owner = handle.EnsureExtentAsync(4, Fetch, cts.Token);
            await partial.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            var survivor = handle.EnsureExtentAsync(4, Fetch, CancellationToken.None);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => owner.WaitAsync(Timeout, TestContext.Current.CancellationToken));
            await survivor.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            Assert.Equal(2, calls);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task LongerWaiterContinuesAfterShorterFillCompletes()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            await using var handle = new CacheEntryHandle("key", path);
            var started = Signal();
            var release = Signal();
            async Task<long> Fetch(long from, long want, CancellationToken ct)
            {
                if (from == 0)
                {
                    started.TrySetResult(true);
                    await release.Task.WaitAsync(ct);
                }

                await handle.WriteAtHighWaterMarkAsync(new byte[] { 1, 2 }, 2, ct);
                return 2;
            }

            var owner = handle.EnsureExtentAsync(2, Fetch, CancellationToken.None);
            await started.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            var waiter = handle.EnsureExtentAsync(4, Fetch, CancellationToken.None);
            release.TrySetResult(true);
            await Task.WhenAll(owner, waiter).WaitAsync(Timeout, TestContext.Current.CancellationToken);
            Assert.Equal(4, handle.TrackedExtent);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ShortFillDoesNotSatisfyLongerWaiter()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            await using var handle = new CacheEntryHandle("key", path);
            async Task<long> Fetch(long from, long want, CancellationToken ct)
            {
                if (from != 0)
                {
                    return 0;
                }

                await handle.WriteAtHighWaterMarkAsync(new byte[] { 1, 2 }, 2, ct);
                return 2;
            }

            await Assert.ThrowsAsync<IOException>(() => handle.EnsureExtentAsync(4, Fetch, CancellationToken.None).WaitAsync(Timeout, TestContext.Current.CancellationToken));
            Assert.Equal(2, handle.TrackedExtent);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ShortOwnerFillDoesNotCauseLongerWaiterToRetryAsIfItSucceeded()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            await using var handle = new CacheEntryHandle("key", path);
            var started = Signal();
            var release = Signal();
            var calls = 0;
            async Task<long> Fetch(long from, long want, CancellationToken ct)
            {
                Interlocked.Increment(ref calls);
                if (from != 0)
                {
                    return 0;
                }

                started.TrySetResult(true);
                await release.Task.WaitAsync(ct);
                await handle.WriteAtHighWaterMarkAsync(new byte[] { 1, 2 }, 2, ct);
                return 2;
            }

            var owner = handle.EnsureExtentAsync(4, Fetch, CancellationToken.None);
            await started.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            var waiter = handle.EnsureExtentAsync(6, Fetch, CancellationToken.None);
            release.TrySetResult(true);
            await Assert.ThrowsAsync<IOException>(() => owner.WaitAsync(Timeout, TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<IOException>(() => waiter.WaitAsync(Timeout, TestContext.Current.CancellationToken));
            Assert.Equal(2, calls);
            Assert.Equal(2, handle.TrackedExtent);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task FailedReaderOpenDoesNotLeakReaderRegistration()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            await using var handle = new CacheEntryHandle("key", path);
            await handle.WriteAtHighWaterMarkAsync(new byte[] { 1 }, 1, TestContext.Current.CancellationToken);
            File.Delete(path);

            await Assert.ThrowsAsync<FileNotFoundException>(() => handle.OpenReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal(0, handle.ActiveReaders);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static TaskCompletionSource<bool> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
