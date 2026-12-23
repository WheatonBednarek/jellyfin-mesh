using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Configuration;

namespace Jellyfin.Plugin.P2PShare.Peers;

/// <summary>
/// Enforces the configured ceiling on concurrent peer blob downloads.
/// </summary>
/// <remarks>
/// <para>
/// <c>Share.MaxConcurrentUploads</c> was advertised to peers through <c>/P2PShare/Info</c> but
/// never applied to anything: there was no semaphore, no rate limiter and no request-size cap
/// anywhere in the plugin. An authenticated peer could open unlimited parallel
/// <c>/P2PShare/Blob</c> requests, each streaming a real file from disk, and saturate the host's
/// IO and connection pool.
/// </para>
/// <para>
/// The limit is read per acquisition rather than captured, so changing it in the configuration
/// page takes effect immediately. Shrinking the limit does not retroactively cancel in-flight
/// downloads; it applies to new ones.
/// </para>
/// </remarks>
public sealed class PeerUploadLimiter
{
    private readonly SemaphoreSlim _gate;
    private readonly int _capacity;

    /// <summary>
    /// Initializes a new instance of the <see cref="PeerUploadLimiter"/> class.
    /// </summary>
    /// <param name="capacity">The maximum number of concurrent uploads.</param>
    public PeerUploadLimiter(int capacity)
    {
        _capacity = Math.Max(1, capacity);
        _gate = new SemaphoreSlim(_capacity, _capacity);
    }

    /// <summary>
    /// Gets the configured capacity.
    /// </summary>
    public int Capacity => _capacity;

    /// <summary>
    /// Waits for a slot to become free.
    /// </summary>
    /// <param name="configuration">Current plugin configuration.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A token that releases the slot.</returns>
    public async Task<IDisposable> AcquireAsync(PluginConfiguration configuration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        // If the operator raised the ceiling above the created capacity, allow the extra slots by
        // releasing the surplus rather than requiring a restart.
        var desired = PeerAccessValidator.GetMaxConcurrentUploads(configuration);
        if (desired > _capacity)
        {
            var extra = desired - _capacity;
            _gate.Release(extra);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Lease(_gate);
    }

    /// <summary>
    /// The token that hands a slot back.
    /// </summary>
    private sealed class Lease : IDisposable
    {
        private SemaphoreSlim? _gate;

        /// <summary>
        /// Initializes a new instance of the <see cref="Lease"/> class.
        /// </summary>
        /// <param name="gate">The acquired gate.</param>
        public Lease(SemaphoreSlim gate)
        {
            _gate = gate;
        }

        /// <inheritdoc />
        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }
}
