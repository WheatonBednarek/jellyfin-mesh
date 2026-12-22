using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Cache;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Tests that a fill asks the peer for large ranges rather than many small ones.
/// </summary>
/// <remarks>
/// The fill loop originally clamped each upstream request to a 256 KiB buffer, so a 64 MiB
/// read-ahead became 256 separate HTTP requests. Measured at runtime: 9,397 upstream calls and
/// 2.46 GB transferred to satisfy one 100 MiB request, taking 91 seconds, which the user
/// experienced as playback spinning indefinitely. Nothing about the code looks wrong in
/// isolation, so the property is asserted here instead: one requirement, few requests.
/// </remarks>
public class FetchSizingTests : IDisposable
{
    private readonly string _dir;
    private readonly string _partPath;

    public FetchSizingTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "p2pshare-fetch-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public async Task LargeRequirement_IsRequestedInFewCalls()
    {
        const int total = 64 * 1024 * 1024;
        await using var handle = new CacheEntryHandle("k", _partPath);
        handle.SetTotalBytes(total);

        var calls = new List<(long From, long Want)>();
        var gate = new SemaphoreSlim(1, 1);

        Func<long, long, CancellationToken, Task<long>> fetch = async (from, want, ct) =>
        {
            lock (calls)
            {
                calls.Add((from, want));
            }

            var actual = handle.BytesPresent;
            if (actual >= total)
            {
                return 0;
            }

            // Deliberately service at most 8 MiB per call, so the test measures how the loop
            // SIZES its requests, not how the fake peer chooses to answer them.
            var count = (int)Math.Min(Math.Min(want, total - actual), 8 * 1024 * 1024);

            await gate.WaitAsync(ct);
            try
            {
                var underLock = handle.BytesPresent;
                if (underLock >= total)
                {
                    return 0;
                }

                count = (int)Math.Min(count, total - underLock);
                var payload = new byte[count];
                await handle.WriteAtHighWaterMarkAsync(payload, count, ct);
                return count;
            }
            finally
            {
                gate.Release();
            }
        };

        await handle.EnsureExtentAsync(total, fetch, TestContext.Current.CancellationToken);

        Assert.Equal(total, handle.BytesPresent);

        // 64 MiB at 8 MiB per call is 8 calls. The broken version requested one 256 KiB slice at
        // a time and would land in the hundreds.
        Assert.True(
            calls.Count <= 16,
            $"Expected a handful of upstream calls but saw {calls.Count}. "
            + $"First few wants: {string.Join(", ", calls.Take(5).Select(c => c.Want))}");

        // And each request should be substantial, not a sliver.
        var largest = calls.Max(c => c.Want);
        Assert.True(
            largest >= 8 * 1024 * 1024,
            $"Largest single request was only {largest} bytes; the loop is still slicing small.");
    }

    [Fact]
    public async Task SmallRequirement_DoesNotOverFetch()
    {
        const int total = 1024 * 1024;
        await using var handle = new CacheEntryHandle("k", _partPath);
        handle.SetTotalBytes(total);

        var calls = new List<(long From, long Want)>();
        var gate = new SemaphoreSlim(1, 1);

        Func<long, long, CancellationToken, Task<long>> fetch = async (from, want, ct) =>
        {
            lock (calls)
            {
                calls.Add((from, want));
            }

            await gate.WaitAsync(ct);
            try
            {
                var underLock = handle.BytesPresent;
                if (underLock >= total)
                {
                    return 0;
                }

                var count = (int)Math.Min(Math.Min(want, total - underLock), 64 * 1024);
                var payload = new byte[count];
                await handle.WriteAtHighWaterMarkAsync(payload, count, ct);
                return count;
            }
            finally
            {
                gate.Release();
            }
        };

        // Ask for far less than the file.
        await handle.EnsureExtentAsync(4096, fetch, TestContext.Current.CancellationToken);

        Assert.True(handle.BytesPresent >= 4096);

        // A small request must not be inflated into a whole-file fetch.
        var requested = calls.Sum(c => c.Want);
        Assert.True(
            requested <= 2 * 1024 * 1024,
            $"A 4 KiB requirement asked the peer for {requested} bytes in total.");
    }
}
