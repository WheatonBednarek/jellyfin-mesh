using Jellyfin.Plugin.P2PShare.Api;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Tests for HTTP Range parsing.
/// </summary>
/// <remarks>
/// design-decisions §3.2: Jellyfin's relay forwards the client's Range upstream and mirrors back the
/// status, Content-Range, Content-Length and Accept-Ranges. If the parsing or the resulting
/// headers are wrong, seeking breaks — so these cases are worth pinning down exactly.
/// <para>
/// The disposition matters as much as the numbers. Conflating "no Range header" with "a Range
/// header I chose not to honour" made a multi-range request look like a plain GET, so the
/// response advertised the whole entity while only a few megabytes had been fetched.
/// </para>
/// </remarks>
public class RangeParsingTests
{
    private const long Size = 1000;

    [Fact]
    public void NoHeader_ReturnsWholeFile()
    {
        var disposition = StreamProxyController.ParseRange(null, Size, out var offset, out var length);

        Assert.Equal(StreamProxyController.RangeDisposition.None, disposition);
        Assert.Equal(0, offset);
        Assert.Null(length);
    }

    [Fact]
    public void EmptyHeader_ReturnsWholeFile()
    {
        var disposition = StreamProxyController.ParseRange("   ", Size, out var offset, out var length);

        Assert.Equal(StreamProxyController.RangeDisposition.None, disposition);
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
        var disposition = StreamProxyController.ParseRange(header, Size, out var offset, out var length);

        Assert.Equal(StreamProxyController.RangeDisposition.Single, disposition);
        Assert.Equal(expectedOffset, offset);
        Assert.Equal(expectedLength, length);
    }

    [Fact]
    public void OpenEndedRange_ReturnsNullLength()
    {
        // "bytes=500-" means "from 500 to the end", which a growing file must express as
        // "unknown length" rather than a snapshot of the current size.
        var disposition = StreamProxyController.ParseRange("bytes=500-", Size, out var offset, out var length);

        Assert.Equal(StreamProxyController.RangeDisposition.Single, disposition);
        Assert.Equal(500, offset);
        Assert.Null(length);
    }

    [Theory]
    [InlineData("bytes=-100", 900, 100)]
    [InlineData("bytes=-1", 999, 1)]
    [InlineData("bytes=-1000", 0, 1000)]
    public void SuffixRange_ResolvesFromEnd(string header, long expectedOffset, long expectedLength)
    {
        var disposition = StreamProxyController.ParseRange(header, Size, out var offset, out var length);

        Assert.Equal(StreamProxyController.RangeDisposition.Single, disposition);
        Assert.Equal(expectedOffset, offset);
        Assert.Equal(expectedLength, length);
    }

    [Fact]
    public void SuffixRangeLargerThanFile_ClampsToStart()
    {
        var disposition = StreamProxyController.ParseRange("bytes=-5000", Size, out var offset, out var length);

        Assert.Equal(StreamProxyController.RangeDisposition.Single, disposition);
        Assert.Equal(0, offset);
        Assert.Equal(Size, length);
    }

    [Fact]
    public void MultiRange_IsReportedAsMultipleRanges()
    {
        // We deliberately do not implement multipart ranges; answering with the whole entity is
        // permitted, and neither Jellyfin's relay nor ffmpeg needs multi-range. What matters is
        // that the caller can tell this apart from "no Range header at all", because the fallback
        // must be a TRUTHFUL full response rather than a bare 200 over a partial file.
        var disposition = StreamProxyController.ParseRange("bytes=0-99,200-299", Size, out var offset, out var length);

        Assert.Equal(StreamProxyController.RangeDisposition.MultipleRanges, disposition);
        Assert.Equal(0, offset);
        Assert.Null(length);
    }

    [Fact]
    public void UnknownTotalSize_WithSuffixRange_ReturnsWholeFile()
    {
        // A suffix range is meaningless without a known size, so it must not silently
        // produce a bogus offset.
        var disposition = StreamProxyController.ParseRange("bytes=-100", -1, out var offset, out var length);

        Assert.Equal(StreamProxyController.RangeDisposition.None, disposition);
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
        var disposition = StreamProxyController.ParseRange(header, Size, out var offset, out var length);

        Assert.Equal(StreamProxyController.RangeDisposition.None, disposition);
        Assert.Equal(0, offset);
        Assert.Null(length);
    }

    [Fact]
    public void ReversedRange_ReturnsOpenEndedFromStart()
    {
        // "bytes=200-100" is unsatisfiable; falling back to "from 200 to end" keeps the response
        // well-formed instead of emitting a negative Content-Length.
        var disposition = StreamProxyController.ParseRange("bytes=200-100", Size, out var offset, out var length);

        Assert.Equal(StreamProxyController.RangeDisposition.Single, disposition);
        Assert.Equal(200, offset);
        Assert.Null(length);
    }

    [Fact]
    public void LargeOffsets_DoNotOverflow()
    {
        // Media files can exceed 2 GB, so the parse must be 64-bit throughout. A 32-bit
        // truncation here would corrupt every seek in a large file.
        const long big = 5L * 1024 * 1024 * 1024;
        var disposition = StreamProxyController.ParseRange("bytes=4294967296-4294967297", big, out var offset, out var length);

        Assert.Equal(StreamProxyController.RangeDisposition.Single, disposition);
        Assert.Equal(4294967296, offset);
        Assert.Equal(2, length);
    }

    [Fact]
    public void StartBeyondEnd_IsUnsatisfiable()
    {
        // RFC 9110 §14.2: a range whose first byte position is past the end is 416, not a silent
        // fallback to the whole entity. Returning a whole-file 200 here also handed the client a
        // Content-Length far larger than the resident bytes, which HTTP/2 answers with RST_STREAM.
        var disposition = StreamProxyController.ParseRange("bytes=5000-6000", Size, out _, out _);

        Assert.Equal(StreamProxyController.RangeDisposition.Unsatisfiable, disposition);
    }

    [Fact]
    public void ZeroLengthSuffix_IsUnsatisfiable()
    {
        // "bytes=-0" asks for the last zero bytes, which cannot be satisfied.
        var disposition = StreamProxyController.ParseRange("bytes=-0", Size, out _, out _);

        Assert.Equal(StreamProxyController.RangeDisposition.Unsatisfiable, disposition);
    }

    [Fact]
    public void MaxLongOpenEnded_DoesNotProduceNegativeLength()
    {
        // A 64-bit start offset must not overflow into a negative Content-Length downstream.
        // With a known size it is simply unsatisfiable; with an unknown size it must stay
        // non-negative and open-ended.
        var known = StreamProxyController.ParseRange("bytes=9223372036854775807-", Size, out _, out _);
        Assert.Equal(StreamProxyController.RangeDisposition.Unsatisfiable, known);

        var unknown = StreamProxyController.ParseRange(
            "bytes=9223372036854775807-",
            -1,
            out var offset,
            out var length);

        Assert.Equal(StreamProxyController.RangeDisposition.Single, unknown);
        Assert.Equal(long.MaxValue, offset);
        Assert.Null(length);
    }
}
