using System;
using System.Threading;

namespace Jellyfin.Plugin.P2PShare.Storage;

/// <summary>
/// Prevents the same scheduled task from running twice concurrently.
/// </summary>
/// <remarks>
/// <para>
/// Jellyfin lets an operator click "Run" on a scheduled task while its nightly trigger is still
/// in flight. For this plugin that is not harmless: two overlapping import sweeps both read
/// <c>imported = 0</c> for the same row, both decide to import it, and both write the destination
/// — which could publish a partially copied file into the media library. Two overlapping eviction
/// sweeps both measure the cache before the other has finished deleting, so the second can evict
/// past the configured ceiling.
/// </para>
/// <para>
/// The guard is deliberately a plain try-enter rather than a wait: a caller that finds the task
/// already running should report completion and return, not queue behind it.
/// </para>
/// </remarks>
public sealed class SingleRunGuard
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// Attempts to become the single running instance.
    /// </summary>
    /// <param name="scope">The scope to dispose when the run finishes; null when already running.</param>
    /// <returns>True when this caller owns the run.</returns>
    public bool TryEnter(out IDisposable? scope)
    {
        if (_gate.Wait(0))
        {
            scope = new RunScope(_gate);
            return true;
        }

        scope = null;
        return false;
    }

    /// <summary>
    /// The token that releases the guard.
    /// </summary>
    private sealed class RunScope : IDisposable
    {
        private SemaphoreSlim? _gate;

        /// <summary>
        /// Initializes a new instance of the <see cref="RunScope"/> class.
        /// </summary>
        /// <param name="gate">The acquired gate.</param>
        public RunScope(SemaphoreSlim gate)
        {
            _gate = gate;
        }

        /// <inheritdoc />
        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }
}
