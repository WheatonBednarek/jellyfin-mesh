using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Peers;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

public class PeerUploadLimiterTests
{
    [Fact]
    public async Task GlobalAndUserSlotsTrackLiveConfiguration()
    {
        var config = new PluginConfiguration();
        config.Share.MaxConcurrentUploads = 2;
        var user = Guid.NewGuid();
        config.Share.PeerLimits.Add(new PeerLimit { UserId = user, MaxConcurrentUploads = 1 });
        var limiter = new PeerUploadLimiter(2, () => config);
        using var first = await limiter.AcquireAsync(user, CancellationToken.None);
        using var other = await limiter.AcquireAsync(Guid.NewGuid(), CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var waiting = limiter.AcquireAsync(user, cts.Token);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted);
        config.Share.MaxConcurrentUploads = 3;
        config.Share.PeerLimits[0].MaxConcurrentUploads = 2;
        using var third = await waiting.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal(3, limiter.Snapshot().ActiveUploads);
    }

    [Fact]
    public async Task ParallelRequestsShareTheGlobalRateAndRespondToLiveChanges()
    {
        var config = new PluginConfiguration();
        config.Share.MaxUploadMbps = 1;
        var limiter = new PeerUploadLimiter(4, () => config);
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(
            limiter.PaceAsync(Guid.NewGuid(), 8192, false, CancellationToken.None),
            limiter.PaceAsync(Guid.NewGuid(), 8192, false, CancellationToken.None));
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(100), $"Elapsed: {clock.Elapsed}");
        Assert.Equal(16384, limiter.Snapshot().TotalBytes);
        config.Share.MaxUploadMbps = 0;
        await limiter.PaceAsync(Guid.NewGuid(), 16384, false, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.Equal(32768, limiter.Snapshot().TotalBytes);
    }

    [Fact]
    public async Task UserRateAppliesAcrossRequestsAndCancellationRemovesWaiter()
    {
        var user = Guid.NewGuid();
        var config = new PluginConfiguration();
        config.Share.PeerLimits.Add(new PeerLimit { UserId = user, MaxMbps = 1, AllowSaves = false });
        var limiter = new PeerUploadLimiter(4, () => config);
        Assert.False(limiter.AllowsSave(user));
        Assert.True(limiter.AllowsSave(Guid.NewGuid()));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => limiter.PaceAsync(user, 8192, false, cts.Token));
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(limiter.PaceAsync(user, 8192, false, CancellationToken.None), limiter.PaceAsync(user, 8192, false, CancellationToken.None));
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(100), $"Elapsed: {clock.Elapsed}");
    }

    [Fact]
    public async Task SaveAndSyncBudgetsDoNotConstrainOrdinaryTraffic()
    {
        var config = new PluginConfiguration();
        config.Share.MaxSaveMbps = 1;
        config.Share.MaxSyncMbps = 1;
        var limiter = new PeerUploadLimiter(4, () => config);
        var user = Guid.NewGuid();
        await limiter.PaceAsync(user, 8192, false, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(limiter.PaceAsync(user, 8192, true, CancellationToken.None), limiter.PaceAsync(user, 8192, false, CancellationToken.None, isSync: true));
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(40), $"Elapsed: {clock.Elapsed}");
    }

    [Fact]
    public async Task SlowAccountActionsDoNotBlockPlaybackOrOtherAccounts()
    {
        var user = Guid.NewGuid();
        var config = new PluginConfiguration();
        config.Share.PeerLimits.Add(new PeerLimit { UserId = user, MaxSaveMbps = 1, MaxSyncMbps = 1 });
        var limiter = new PeerUploadLimiter(2, () => config);
        var token = TestContext.Current.CancellationToken;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var save = limiter.PaceAsync(user, 1_000_000, true, cts.Token);
        var sync = limiter.PaceAsync(user, 1_000_000, false, cts.Token, isSync: true);
        await limiter.PaceAsync(user, 32768, false, token);
        await limiter.PaceAsync(Guid.NewGuid(), 32768, true, token);
        Assert.False(save.IsCompleted);
        Assert.False(sync.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => save);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sync);
    }

    [Fact]
    public async Task NextRangeCannotJumpAheadOfAWaitingPlayer()
    {
        var config = new PluginConfiguration();
        config.Share.MaxConcurrentUploads = 1;
        var limiter = new PeerUploadLimiter(1, () => config);
        var user = Guid.NewGuid();
        var token = TestContext.Current.CancellationToken;
        var active = await limiter.AcquireAsync(user, token);
        var player = limiter.AcquireAsync(user, token);
        active.Dispose();
        var save = limiter.AcquireAsync(user, token);
        var slot = await player.WaitAsync(TimeSpan.FromSeconds(2), token);
        Assert.False(save.IsCompleted);
        slot.Dispose();
        using var next = await save.WaitAsync(TimeSpan.FromSeconds(2), token);
    }
}
