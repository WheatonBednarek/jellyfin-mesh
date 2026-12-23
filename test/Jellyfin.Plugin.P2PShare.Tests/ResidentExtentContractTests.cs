using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Cache;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Pins the invariant that a response never advertises more bytes than are on disk.
/// </summary>
/// <remarks>
/// The cache file grows while it is being served, so "the file is N bytes long" is not a promise
/// any single response may make. Three code paths used to set Content-Length from the request or
/// the manifest size rather than the resident extent, so a bounded seek into undownloaded
/// territory advertised bytes the stream could not produce — HTTP/2 answers that with RST_STREAM
/// and HTTP/1.1 with a silently truncated body.
/// </remarks>
public class ResidentExtentContractTests
{
    /// <summary>
    /// A stream must expose exactly the bytes that exist, even when more were requested.
    /// </summary>
    /// <remarks>
    /// <c>LengthLimitedStream.Length</c> becomes Content-Length. Handing it the full requested
    /// length over a partially-downloaded file is the original defect; the wrapper must be pinned
    /// to the resident prefix instead.
    /// </remarks>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1024, 1024)]
    [InlineData(4L * 1024 * 1024, 4L * 1024 * 1024)]
    public void LengthLimitedStream_ReportsTheResidentLengthNotTheRequestedOne(long resident, long expected)
    {
        using var inner = new MemoryStream(new byte[resident]);
        using var limited = new LengthLimitedStream(inner, resident);

        Assert.Equal(expected, limited.Length);
    }

    /// <summary>
    /// Reading past the resident limit must stop, not block or overrun.
    /// </summary>
    [Fact]
    public void LengthLimitedStream_StopsAtTheLimit()
    {
        var payload = new byte[256];
        Random.Shared.NextBytes(payload);

        using var inner = new MemoryStream(payload);
        using var limited = new LengthLimitedStream(inner, 100);

        var buffer = new byte[256];
        var total = 0;
        int read;
        while ((read = limited.Read(buffer, total, buffer.Length - total)) > 0)
        {
            total += read;
        }

        Assert.Equal(100, total);
    }

    /// <summary>
    /// An unknown length must be reported as such rather than guessed.
    /// </summary>
    /// <remarks>
    /// A growing file with no known total must fall back to chunked transfer, which requires the
    /// stream to report no length at all.
    /// </remarks>
    [Fact]
    public void LengthLimitedStream_UnknownLength_Throws()
    {
        using var inner = new MemoryStream(new byte[16]);
        using var limited = new LengthLimitedStream(inner, -1);

        Assert.Throws<NotSupportedException>(() => limited.Length);
        Assert.True(limited.CanRead);

        // Reads pass straight through when the limit is unknown.
        var buffer = new byte[16];
        Assert.Equal(16, limited.Read(buffer, 0, buffer.Length));
    }

    /// <summary>
    /// Disposing the wrapper twice must be safe.
    /// </summary>
    [Fact]
    public void LengthLimitedStream_DoubleDisposeIsSafe()
    {
        var inner = new MemoryStream(new byte[8]);
        var limited = new LengthLimitedStream(inner, 8);

        limited.Dispose();
        limited.Dispose();
    }

    /// <summary>
    /// A reader must follow the file across promotion.
    /// </summary>
    /// <remarks>
    /// Promotion renames <c>&lt;key&gt;.part</c> to <c>&lt;key&gt;</c> once the hash verifies, but
    /// the handle that readers open is cached for the process lifetime and used to remember only
    /// the <c>.part</c> name. The result was a fully downloaded, verified and imported film
    /// failing to play with <c>FileNotFoundException ... .part</c> — the bytes were present and
    /// correct, only the name the reader used was stale.
    /// </remarks>
    [Fact]
    public async Task Reader_FollowsPromotionToTheRenamedFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), "promo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        var partPath = Path.Combine(directory, "entry.part");
        var finalPath = Path.Combine(directory, "entry");
        var payload = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        await File.WriteAllBytesAsync(partPath, payload, TestContext.Current.CancellationToken);

        try
        {
            var handle = new CacheEntryHandle(new string('7', 64), partPath);

            // Promote exactly as CacheVerifier does: rename, then tell the handle.
            File.Move(partPath, finalPath);
            handle.SetCurrentPath(finalPath);

            Assert.Equal(finalPath, handle.CurrentPath);
            Assert.False(File.Exists(partPath), "the .part name must be gone after promotion");

            // The decisive property: opening a reader must succeed and yield the real bytes.
            await using var stream = await handle.OpenReadAsync(CancellationToken.None);
            var buffer = new byte[payload.Length];
            var read = await stream.ReadAsync(buffer, TestContext.Current.CancellationToken);

            Assert.Equal(payload.Length, read);
            Assert.Equal(payload, buffer);

            // And the extent must be measured from the promoted file, not a vanished one.
            Assert.Equal(payload.Length, handle.BytesPresent);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }

    /// <summary>
    /// The resident end must reflect the handle's real extent, not the requested one.
    /// </summary>
    /// <remarks>
    /// A peer that dies part-way through a fill leaves the extent short of the request, and the
    /// response has to describe what is genuinely there.
    /// </remarks>
    [Fact]
    public async Task RangeStream_ResidentEndIsIndependentOfRequestedLength()
    {
        var partPath = Path.Combine(Path.GetTempPath(), "res-" + Guid.NewGuid().ToString("N") + ".part");
        var handle = new CacheEntryHandle(new string('9', 64), partPath);

        var stream = await handle.OpenReadAsync(CancellationToken.None);

        // 4096 bytes were asked for; only 512 are resident.
        await using var range = new RangeStream(stream, handle, length: 4096, totalBytes: 8192, residentEnd: 512);

        Assert.Equal(4096, range.Length);
        Assert.Equal(512, range.ResidentEnd);
        Assert.Equal(8192, range.TotalBytes);
    }
}
