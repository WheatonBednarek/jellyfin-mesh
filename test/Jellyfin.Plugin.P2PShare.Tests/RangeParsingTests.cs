using Jellyfin.Plugin.P2PShare.Api;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Tests for HTTP Range parsing.
/// </summary>
/// <remarks>
/// HANDOFF §4.2: Jellyfin's relay forwards the client's Range upstream and mirrors back the
/// status, Content-Range, Content-Length and Accept-Ranges. If the parsing or the resulting
/// headers are wrong, seeking breaks — so these cases are worth pinning down exactly.
/// </remarks>
public class RangeParsingTests
{
    private const long Size = 1000;

    [Fact]
    public void NoHeader_ReturnsWholeFile()
    {
        var (offset, length) = StreamProxyController.ParseRange(null, Size);

        Assert.Equal(0, offset);
        Assert.Null(length);
    }

    [Fact]
    public void EmptyHeader_ReturnsWholeFile()
    {
        var (offset, length) = StreamProxyController.ParseRange("   ", Size);

        Assert.Equal(0, offset);
        Assert.Null(length);
    }

    [Theory]
    [InlineData("bytes=0-99", 0, 100)]
    [InlineData("bytes=100-199", 100, 100)]
    [InlineData("bytes=500-999", 500, 500)]
    [InlineData("bytes=999-999", 999, 1)]
    public void ExplicitRange_ResolvesOffsetAndLength(string header, long expectedOffset, long expectedLength)
    {
        var (offset, length) = StreamProxyController.ParseRange(header, Size);

        Assert.Equal(expectedOffset, offset);
        Assert.Equal(expectedLength, length);
    }

    [Fact]
    public void OpenEndedRange_ReturnsNullLength()
    {
        // "bytes=500-" means "from 500 to the end", which a growing file must express as
        // "unknown length" rather than a snapshot of the current size.
        var (offset, length) = StreamProxyController.ParseRange("bytes=500-", Size);

        Assert.Equal(500, offset);
        Assert.Null(length);
    }

    [Theory]
    [InlineData("bytes=-100", 900, 100)]
    [InlineData("bytes=-1", 999, 1)]
    [InlineData("bytes=-1000", 0, 1000)]
    public void SuffixRange_ResolvesFromEnd(string header, long expectedOffset, long expectedLength)
    {
        var (offset, length) = StreamProxyController.ParseRange(header, Size);

        Assert.Equal(expectedOffset, offset);
        Assert.Equal(expectedLength, length);
    }

    [Fact]
    public void SuffixRangeLargerThanFile_ClampsToStart()
    {
        var (offset, length) = StreamProxyController.ParseRange("bytes=-5000", Size);

        Assert.Equal(0, offset);
        Assert.Equal(Size, length);
    }

    [Fact]
    public void MultiRange_ReturnsWholeFile()
    {
        // We deliberately do not implement multipart ranges; answering with the whole entity is
        // permitted, and neither Jellyfin's relay nor ffmpeg needs multi-range.
        var (offset, length) = StreamProxyController.ParseRange("bytes=0-99,200-299", Size);

        Assert.Equal(0, offset);
        Assert.Null(length);
    }

    [Fact]
    public void UnknownTotalSize_WithSuffixRange_ReturnsWholeFile()
    {
        // A suffix range is meaningless without a known size, so it must not silently
        // produce a bogus offset.
        var (offset, length) = StreamProxyController.ParseRange("bytes=-100", -1);

        Assert.Equal(0, offset);
        Assert.Null(length);
    }

    [Theory]
    [InlineData("items=0-99")]
    [InlineData("bytes=abc-def")]
    [InlineData("bytes=")]
    [InlineData("garbage")]
    public void MalformedHeader_ReturnsWholeFile(string header)
    {
        var (offset, length) = StreamProxyController.ParseRange(header, Size);

        Assert.Equal(0, offset);
        Assert.Null(length);
    }

    [Fact]
    public void ReversedRange_ReturnsOpenEndedFromStart()
    {
        // "bytes=200-100" is unsatisfiable; falling back to "from 200 to end" keeps the response
        // well-formed instead of emitting a negative Content-Length.
        var (offset, length) = StreamProxyController.ParseRange("bytes=200-100", Size);

        Assert.Equal(200, offset);
        Assert.Null(length);
    }

    [Fact]
    public void LargeOffsets_DoNotOverflow()
    {
        // Media files can exceed 2 GB, so the parse must be 64-bit throughout. A 32-bit
        // truncation here would corrupt every seek in a large file.
        const long big = 5L * 1024 * 1024 * 1024;
        var (offset, length) = StreamProxyController.ParseRange("bytes=4294967296-4294967297", big);

        Assert.Equal(4294967296, offset);
        Assert.Equal(2, length);
    }
}
