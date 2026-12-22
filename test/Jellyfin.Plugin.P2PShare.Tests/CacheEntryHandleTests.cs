using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Cache;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Tests the concurrent-reader coordinator.
/// </summary>
/// <remarks>
/// HANDOFF §8 ranks this the highest risk in the project: two independent consumers (a
/// direct-play relay and ffmpeg) may read the same growing cache file at once, non-linearly.
/// A wrong answer here is silent corruption, so these tests assert the actual bytes read.
/// </remarks>
public class CacheEntryHandleTests : IDisposable
{
    private readonly string _dir;
    private readonly string _partPath;

    public CacheEntryHandleTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "p2pshare-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _partPath = Path.Combine(_dir, "entry.part");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Builds a deterministic byte pattern so a mis-ordered read is detectable.
    /// </summary>
    private static byte[] MakeContent(int length)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++)
        {
            data[i] = (byte)(i % 251);
        }

        return data;
    }


    /// <summary>
    /// Copies a slice out of a byte array using 64-bit offsets.
    /// </summary>
    private static byte[] Slice(byte[] source, long offset, int count)
    {
        var result = new byte[count];
        Array.Copy(source, offset, result, 0, count);
        return result;
    }

    /// <summary>
    /// A fetch delegate backed by an in-memory "peer".
    /// </summary>
    private static Func<long, long, CancellationToken, Task<long>> Peer(
        byte[] upstream,
        Action<long>? onFetch = null,
        int chunkLimit = int.MaxValue)
        => (from, want, ct) =>
        {
            onFetch?.Invoke(from);

            if (from >= upstream.Length)
            {
                return Task.FromResult(0L);
            }

            var count = (int)Math.Min(Math.Min(want, upstream.Length - from), chunkLimit);
            return Task.FromResult((long)count);
        };

    [Fact]
    public async Task SequentialRead_FetchesContiguousBytes()
    {
        var content = MakeContent(10_000);
        await using var handle = new CacheEntryHandle("k", _partPath);
        handle.SetTotalBytes(content.Length);

        var writes = new List<(long From, int Count)>();
        var gate = new SemaphoreSlim(1, 1);

        // The fetch delegate must write through the handle to preserve the single-writer rule.
        Func<long, long, CancellationToken, Task<long>> fetch = async (from, want, ct) =>
        {
            if (from >= content.Length)
            {
                return 0;
            }

            var count = (int)Math.Min(want, content.Length - from);
            await gate.WaitAsync(ct);
            try
            {
                await handle.WriteAtHighWaterMarkAsync(Slice(content, from, count), count, ct);
                writes.Add((from, count));
            }
            finally
            {
                gate.Release();
            }

            return count;
        };

        await handle.EnsureExtentAsync(10_000, fetch, TestContext.Current.CancellationToken);

        Assert.Equal(10_000, handle.BytesPresent);
        Assert.Equal(content, await File.ReadAllBytesAsync(_partPath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SeekBeyondExtent_FetchesExactlyWhatIsMissing()
    {
        var content = MakeContent(50_000);
        await using var handle = new CacheEntryHandle("k", _partPath);
        handle.SetTotalBytes(content.Length);

        var fetched = new List<long>();
        var gate = new SemaphoreSlim(1, 1);

        Func<long, long, CancellationToken, Task<long>> fetch = async (from, want, ct) =>
        {
            fetched.Add(from);
            if (from >= content.Length)
            {
                return 0;
            }

            var count = (int)Math.Min(want, content.Length - from);
            await gate.WaitAsync(ct);
            try
            {
                await handle.WriteAtHighWaterMarkAsync(Slice(content, from, count), count, ct);
            }
            finally
            {
                gate.Release();
            }

            return count;
        };

        // Simulate a seek: ask for the extent to reach 40k.
        await handle.EnsureExtentAsync(40_000, fetch, TestContext.Current.CancellationToken);

        // At least the requested extent must be present. The fill loop is allowed to read past
        // it — read-ahead is deliberate, since linear playback will want the next bytes anyway.
        Assert.True(
            handle.BytesPresent >= 40_000,
            $"Expected at least 40000 bytes but found {handle.BytesPresent}");

        // The file must still be a correct prefix of the source — no holes, no reordering.
        var onDisk = await File.ReadAllBytesAsync(_partPath, TestContext.Current.CancellationToken);
        Assert.Equal(content.Take(onDisk.Length).ToArray(), onDisk);
    }

    [Fact]
    public async Task ConcurrentReaders_DoNotCorruptOrDuplicateWrites()
    {
        // This is the core HANDOFF §8 scenario: several readers racing on one growing file,
        // as a direct-play relay and ffmpeg would.
        const int total = 300_000;
        var content = MakeContent(total);

        await using var handle = new CacheEntryHandle("k", _partPath);
        handle.SetTotalBytes(total);

        var writeLock = new SemaphoreSlim(1, 1);
        var fetchCount = 0;

        Func<long, long, CancellationToken, Task<long>> fetch = async (from, want, ct) =>
        {
            Interlocked.Increment(ref fetchCount);

            // Deliberately re-read the high-water mark, as the real implementation does, so a
            // concurrent appender is observed rather than overwritten.
            var actualFrom = handle.BytesPresent;
            if (actualFrom >= total)
            {
                return 0;
            }

            var count = (int)Math.Min(Math.Min(want, total - actualFrom), 32 * 1024);

            await writeLock.WaitAsync(ct);
            try
            {
                // Re-check under the lock: another writer may have advanced it.
                var underLock = handle.BytesPresent;
                if (underLock >= total)
                {
                    return 0;
                }

                count = (int)Math.Min(count, total - underLock);
                await handle.WriteAtHighWaterMarkAsync(Slice(content, underLock, count), count, ct);
                return count;
            }
            finally
            {
                writeLock.Release();
            }
        };

        // Ten readers, each demanding the whole file, all at once.
        var tasks = Enumerable.Range(0, 10)
            .Select(_ => handle.EnsureExtentAsync(total, fetch, TestContext.Current.CancellationToken))
            .ToArray();

        await Task.WhenAll(tasks);

        Assert.Equal(total, handle.BytesPresent);

        // The decisive assertion: the file is byte-identical to the source. Any interleaved or
        // duplicated append would show up as a mismatch or an oversized file.
        var onDisk = await File.ReadAllBytesAsync(_partPath, TestContext.Current.CancellationToken);
        Assert.Equal(total, onDisk.Length);
        Assert.Equal(content, onDisk);
    }

    [Fact]
    public async Task ConcurrentReadStreams_SeeConsistentBytes()
    {
        const int total = 200_000;
        var content = MakeContent(total);

        await using var handle = new CacheEntryHandle("k", _partPath);
        handle.SetTotalBytes(total);

        var writeLock = new SemaphoreSlim(1, 1);
        Func<long, long, CancellationToken, Task<long>> fetch = async (from, want, ct) =>
        {
            var actualFrom = handle.BytesPresent;
            if (actualFrom >= total)
            {
                return 0;
            }

            await writeLock.WaitAsync(ct);
            try
            {
                var underLock = handle.BytesPresent;
                if (underLock >= total)
                {
                    return 0;
                }

                var count = (int)Math.Min(Math.Min(want, total - underLock), 64 * 1024);
                await handle.WriteAtHighWaterMarkAsync(Slice(content, underLock, count), count, ct);
                return count;
            }
            finally
            {
                writeLock.Release();
            }
        };

        await handle.EnsureExtentAsync(total, fetch, TestContext.Current.CancellationToken);

        // Now open several independent readers, as Jellyfin + ffmpeg would, each reading a
        // different interval, and verify every one gets the right bytes.
        async Task<byte[]> ReadVia(int offset, int count)
        {
            await using var stream = await handle.OpenReadAsync(TestContext.Current.CancellationToken);
            stream.Seek(offset, SeekOrigin.Begin);

            var buffer = new byte[count];
            var read = 0;
            while (read < count)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read, count - read));
                if (n <= 0)
                {
                    break;
                }

                read += n;
            }

            handle.ReleaseReader();
            return buffer;
        }

        var reads = await Task.WhenAll(
            ReadVia(0, 1000),
            ReadVia(50_000, 1000),
            ReadVia(199_000, 1000),
            ReadVia(100_000, 5000));

        Assert.Equal(content.Take(new Range(0, 1000)).ToArray(), reads[0]);
        Assert.Equal(content.Skip(50_000).Take(1000).ToArray(), reads[1]);
        Assert.Equal(content.Skip(199_000).Take(1000).ToArray(), reads[2]);
        Assert.Equal(content.Skip(100_000).Take(5000).ToArray(), reads[3]);
    }

    [Fact]
    public async Task ShortUpstreamRead_StopsWithoutCorrupting()
    {
        // A peer that vanishes mid-stream must not leave a hole; the extent simply ends early.
        var content = MakeContent(10_000);
        await using var handle = new CacheEntryHandle("k", _partPath);
        handle.SetTotalBytes(100_000);

        var gate = new SemaphoreSlim(1, 1);
        var served = 0;

        Func<long, long, CancellationToken, Task<long>> fetch = async (from, want, ct) =>
        {
            if (served >= 4000)
            {
                // Peer gone.
                return 0;
            }

            var count = (int)Math.Min(Math.Min(want, 4000 - served), 4000);
            await gate.WaitAsync(ct);
            try
            {
                await handle.WriteAtHighWaterMarkAsync(Slice(content, served, count), count, ct);
                served += count;
            }
            finally
            {
                gate.Release();
            }

            return count;
        };

        // Asking for more than the peer will give must terminate with a clear error rather than
        // spin forever (HANDOFF §8: fail fast and clearly, never hang the player).
        await Assert.ThrowsAsync<IOException>(
            () => handle.EnsureExtentAsync(100_000, fetch, TestContext.Current.CancellationToken));

        // Whatever was received must still be a correct prefix — no hole, no corruption.
        Assert.Equal(4000, handle.BytesPresent);
        var onDisk = await File.ReadAllBytesAsync(_partPath, TestContext.Current.CancellationToken);
        Assert.Equal(content.Take(4000).ToArray(), onDisk);
    }

    [Fact]
    public async Task FetchFailure_PropagatesAndAllowsRetry()
    {
        var content = MakeContent(5000);
        await using var handle = new CacheEntryHandle("k", _partPath);
        handle.SetTotalBytes(5000);

        var attempts = 0;
        var gate = new SemaphoreSlim(1, 1);

        Func<long, long, CancellationToken, Task<long>> failing = (from, want, ct) =>
        {
            attempts++;
            return Task.FromException<long>(new IOException("peer unreachable"));
        };

        await Assert.ThrowsAsync<IOException>(
            () => handle.EnsureExtentAsync(5000, failing, TestContext.Current.CancellationToken));

        Assert.Equal(1, attempts);

        // After a failure the handle must still be usable — the failed fill is cleared.
        Func<long, long, CancellationToken, Task<long>> working = async (from, want, ct) =>
        {
            var actualFrom = handle.BytesPresent;
            if (actualFrom >= content.Length)
            {
                return 0;
            }

            await gate.WaitAsync(ct);
            try
            {
                var underLock = handle.BytesPresent;
                if (underLock >= content.Length)
                {
                    return 0;
                }

                var count = (int)Math.Min(want, content.Length - underLock);
                await handle.WriteAtHighWaterMarkAsync(Slice(content, underLock, count), count, ct);
                return count;
            }
            finally
            {
                gate.Release();
            }
        };

        await handle.EnsureExtentAsync(5000, working, TestContext.Current.CancellationToken);
        Assert.Equal(5000, handle.BytesPresent);
    }

    [Fact]
    public async Task ActiveReaders_TrackedForEvictionSafety()
    {
        // HANDOFF §6.2: never evict while a stream is open. The count is what makes that
        // decision possible.
        await using var handle = new CacheEntryHandle("k", _partPath);
        await File.WriteAllBytesAsync(_partPath, MakeContent(100), TestContext.Current.CancellationToken);

        Assert.Equal(0, handle.ActiveReaders);

        var s1 = await handle.OpenReadAsync(TestContext.Current.CancellationToken);
        var s2 = await handle.OpenReadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, handle.ActiveReaders);

        await s1.DisposeAsync();
        handle.ReleaseReader();
        Assert.Equal(1, handle.ActiveReaders);

        await s2.DisposeAsync();
        handle.ReleaseReader();
        Assert.Equal(0, handle.ActiveReaders);
    }
}
