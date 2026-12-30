using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;

namespace Jellyfin.Plugin.P2PShare.Peers;

/// <summary>Shares upload slots and bandwidth across all authenticated peer users.</summary>
public sealed class PeerUploadLimiter
{
    private const int Quantum = 8192;
    private readonly object _sync = new();
    private readonly Dictionary<Guid, int> _active = new();
    private readonly Dictionary<Guid, Account> _users = new();
    private readonly Dictionary<Guid, long> _bytes = new();
    private readonly Queue<Pending> _waiters = new();
    private bool _pumping;
    private readonly Bucket _global = new();
    private readonly Bucket _saves = new();
    private readonly Bucket _syncTraffic = new();
    private readonly Func<PluginConfiguration> _configuration;
    private readonly LinkedList<Guid> _slots = new();
    private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _activeTotal;
    private long _totalBytes;

    /// <summary>Initializes a limiter. The capacity argument is retained for compatibility.</summary>
    /// <param name="capacity">Initial advertised capacity.</param>
    public PeerUploadLimiter(int capacity)
        : this(capacity, () => Plugin.Instance?.Configuration ?? new PluginConfiguration())
    {
    }

    internal PeerUploadLimiter(int capacity, Func<PluginConfiguration> configuration)
    {
        Capacity = Math.Max(1, capacity);
        _configuration = configuration;
    }

    /// <summary>Gets the initial capacity. Current limits are read from configuration.</summary>
    public int Capacity { get; }

    /// <summary>Waits for an upload slot, using the current configuration.</summary>
    /// <param name="configuration">Configuration fallback for compatibility.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A lease for the response lifetime.</returns>
    public Task<IDisposable> AcquireAsync(PluginConfiguration configuration, CancellationToken cancellationToken)
        => AcquireAsync(Guid.Empty, () => configuration, cancellationToken);

    /// <summary>Waits for a global and per-user upload slot.</summary>
    /// <param name="userId">Authenticated peer user.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A lease for the response lifetime.</returns>
    public Task<IDisposable> AcquireAsync(Guid userId, CancellationToken cancellationToken)
        => AcquireAsync(userId, _configuration, cancellationToken);

    private async Task<IDisposable> AcquireAsync(Guid userId, Func<PluginConfiguration> configuration,
        CancellationToken cancellationToken)
    {
        LinkedListNode<Guid> node;
        lock (_sync) node = _slots.AddLast(userId);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Task changed;
                lock (_sync)
                {
                    var config = configuration();
                    bool Eligible(Guid id)
                    {
                        var max = FindLimit(config, id)?.MaxConcurrentUploads ?? 0;
                        return max <= 0 || _active.GetValueOrDefault(id) < max;
                    }
                    var first = _slots.First;
                    while (first is not null && !Eligible(first.Value)) first = first.Next;
                    if (node == first && _activeTotal < PeerAccessValidator.GetMaxConcurrentUploads(config))
                    {
                        _activeTotal++;
                        _active[userId] = _active.GetValueOrDefault(userId) + 1;
                        return new Lease(this, userId);
                    }

                    changed = _released.Task;
                }

                // Recheck limits even when no lease was released after a configuration change.
                try { await changed.WaitAsync(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false); }
                catch (TimeoutException) { }
            }
        }
        finally
        {
            lock (_sync)
            {
                _slots.Remove(node);
                WakeSlots();
            }
        }
    }

    private void WakeSlots()
    {
        _released.TrySetResult();
        _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Returns whether this peer may initiate an explicitly marked save.</summary>
    /// <param name="userId">Authenticated peer user.</param>
    /// <returns>False only when a configured override denies saves.</returns>
    public bool AllowsSave(Guid userId) => FindLimit(_configuration(), userId)?.AllowSaves ?? true;

    /// <summary>Waits until bytes fit all applicable shared bandwidth ceilings.</summary>
    /// <param name="userId">Authenticated peer user.</param>
    /// <param name="bytes">Number of bytes to send.</param>
    /// <param name="isSave">Whether the request explicitly identifies itself as a save.</param>
    /// <param name="token">Cancellation token.</param>
    /// <param name="isSync">Whether the bytes are metadata or artwork.</param>
    /// <returns>A task completed when the bytes may be sent.</returns>
    public async Task PaceAsync(Guid userId, int bytes, bool isSave, CancellationToken token, bool isSync = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        while (bytes > 0)
        {
            var amount = Math.Min(bytes, Quantum);
            token.ThrowIfCancellationRequested();
            Task? wait = null;
            lock (_sync)
            {
                if (_waiters.Count > 0) DrainWaiters();
                if (!TrySpend(userId, amount, isSave, isSync))
                {
                    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _waiters.Enqueue(new Pending(userId, amount, isSave, isSync, token, ready));
                    wait = ready.Task;
                    if (!_pumping)
                    {
                        _pumping = true;
                        _ = PumpAsync();
                    }
                }
            }

            if (wait is not null) await wait.ConfigureAwait(false);
            bytes -= amount;
        }
    }

    private sealed record Pending(Guid Id, int Amount, bool Save, bool Sync, CancellationToken Token, TaskCompletionSource Ready);

    private sealed class Account
    {
        public readonly Bucket Total = new();
        public readonly Bucket Saves = new();
        public readonly Bucket Sync = new();
    }

    // One timer services all blocked writers. Drain every eligible request per
    // tick, so a slow sync or a per-account ceiling never stalls other users.
    private async Task PumpAsync()
    {
        while (true)
        {
            await Task.Delay(3).ConfigureAwait(false);
            lock (_sync)
            {
                DrainWaiters();
                if (_waiters.Count == 0)
                {
                    _pumping = false;
                    return;
                }
            }
        }
    }

    private void DrainWaiters()
    {
        for (var n = _waiters.Count; n > 0; n--)
        {
            var next = _waiters.Dequeue();
            if (next.Token.IsCancellationRequested) next.Ready.TrySetCanceled(next.Token);
            else if (TrySpend(next.Id, next.Amount, next.Save, next.Sync)) next.Ready.TrySetResult();
            else _waiters.Enqueue(next);
        }
    }

    private bool TrySpend(Guid id, int amount, bool save, bool sync)
    {
        var config = _configuration();
        var limit = FindLimit(config, id);
        if (!_users.TryGetValue(id, out var user))
            _users[id] = user = new Account();

        var now = Stopwatch.GetTimestamp();
        _global.Refill(config.Share.MaxUploadMbps, now);
        user.Total.Refill(limit?.MaxMbps ?? 0, now);
        if (save)
        {
            _saves.Refill(config.Share.MaxSaveMbps, now);
            user.Saves.Refill(limit?.MaxSaveMbps ?? 0, now);
        }
        if (sync)
        {
            _syncTraffic.Refill(config.Share.MaxSyncMbps, now);
            user.Sync.Refill(limit?.MaxSyncMbps ?? 0, now);
        }

        if (!_global.CanTake(amount) || !user.Total.CanTake(amount)
            || (save && (!_saves.CanTake(amount) || !user.Saves.CanTake(amount)))
            || (sync && (!_syncTraffic.CanTake(amount) || !user.Sync.CanTake(amount)))) return false;

        _global.Take(amount);
        user.Total.Take(amount);
        if (save) { _saves.Take(amount); user.Saves.Take(amount); }
        if (sync) { _syncTraffic.Take(amount); user.Sync.Take(amount); }
        _totalBytes += amount;
        _bytes[id] = _bytes.GetValueOrDefault(id) + amount;
        return true;
    }

    /// <summary>Returns current upload counts and cumulative paced bytes since startup.</summary>
    /// <returns>A detached snapshot.</returns>
    public PeerUploadSnapshot Snapshot()
    {
        lock (_sync)
        {
            var peers = _active.Keys.Union(_bytes.Keys)
                .Select(id => new PeerUploadUserSnapshot(id, _active.GetValueOrDefault(id), _bytes.GetValueOrDefault(id)))
                .ToArray();
            return new PeerUploadSnapshot(_activeTotal, _totalBytes, peers);
        }
    }

    private static PeerLimit? FindLimit(PluginConfiguration config, Guid id)
        => config.Share.PeerLimits?.FirstOrDefault(x => x.UserId == id);

    private void Release(Guid id)
    {
        lock (_sync)
        {
            _activeTotal--;
            if (--_active[id] == 0) _active.Remove(id);
            WakeSlots();
        }
    }

    private sealed class Lease(PeerUploadLimiter owner, Guid userId) : IDisposable
    {
        private PeerUploadLimiter? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(userId);
    }

    private sealed class Bucket
    {
        private int _rate;
        private double _tokens;
        private long _last;

        public void Refill(int mbps, long now)
        {
            mbps = Math.Max(0, mbps);
            if (_rate != mbps || _last == 0)
            {
                _rate = mbps;
                _tokens = 0;
                _last = now;
                return;
            }

            if (_rate > 0)
            {
                var bytesPerSecond = _rate * 125000d;
                _tokens = Math.Min(Math.Max(Quantum, bytesPerSecond * 0.1), _tokens + ((now - _last) / (double)Stopwatch.Frequency * bytesPerSecond));
            }

            _last = now;
        }

        public bool CanTake(int bytes) => _rate == 0 || _tokens >= bytes;
        public void Take(int bytes) { if (_rate > 0) _tokens -= bytes; }
    }
}

/// <summary>Upload usage since the limiter was created.</summary>
/// <param name="ActiveUploads">Current blob uploads.</param>
/// <param name="TotalBytes">Cumulative bytes admitted for sending.</param>
/// <param name="Peers">Usage per authenticated user.</param>
public sealed record PeerUploadSnapshot(int ActiveUploads, long TotalBytes, IReadOnlyList<PeerUploadUserSnapshot> Peers);

/// <summary>Upload usage for one authenticated user.</summary>
/// <param name="UserId">Authenticated user id.</param>
/// <param name="ActiveUploads">Current blob uploads.</param>
/// <param name="TotalBytes">Cumulative bytes admitted for sending.</param>
public sealed record PeerUploadUserSnapshot(Guid UserId, int ActiveUploads, long TotalBytes);
