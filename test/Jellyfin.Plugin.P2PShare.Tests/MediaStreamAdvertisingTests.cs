using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Jellyfin.Plugin.P2PShare.Manifest;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Pins how remote media streams are advertised to Jellyfin.
/// </summary>
/// <remarks>
/// A wrongly advertised stream does not degrade gracefully — it breaks playback outright, and the
/// failure surfaces to the user as a generic "fatal player error" with the real cause buried in
/// ffmpeg's stderr. These tests assert the properties that decide whether Jellyfin tries to
/// extract a subtitle that this plugin cannot provide.
/// </remarks>
public class MediaStreamAdvertisingTests
{
    /// <summary>
    /// An advertised subtitle must not look extractable.
    /// </summary>
    /// <remarks>
    /// Jellyfin burns in a subtitle by extracting it to a local <c>.srt</c>, and it decides
    /// whether that is possible from the codec (<c>IsTextSubtitleStream</c> is derived from
    /// <c>IsTextFormat(Codec)</c>). Extraction reads the media through the server's own subtitle
    /// pipeline, which knows nothing about this plugin's HTTP stream, so the file is never
    /// created. ffmpeg then dies on a filter graph naming a missing file:
    /// <c>Unable to open ".../2.srt"</c> → <c>Error initializing filters</c> → exit code 254.
    /// </remarks>
    [Theory]
    [InlineData("mov_text")]
    [InlineData("srt")]
    [InlineData("subrip")]
    [InlineData("ass")]
    [InlineData("ssa")]
    [InlineData("webvtt")]
    public void SubtitleStreams_AreNeverTextExtractable(string codec)
    {
        var stream = ToMediaStream(new ManifestStream
        {
            Index = 2,
            Type = "Subtitle",
            Codec = codec,
            Language = "eng"
        });

        Assert.Equal(MediaStreamType.Subtitle, stream.Type);
        Assert.False(
            stream.IsTextSubtitleStream,
            $"a '{codec}' subtitle must not be advertised as text-extractable");
        Assert.False(stream.IsExternal);
    }

    [Theory]
    [InlineData("DVDSUB", "DVDSUB")]
    [InlineData("dvd_subtitle", "dvdsub")]
    [InlineData("hdmv_pgs_subtitle", "pgssub")]
    [InlineData("pgssub", "pgssub")]
    public void EmbeddedBitmapSubtitlesKeepTheirCodecWithoutTextExtraction(string codec, string expected)
    {
        var stream = ToMediaStream(new ManifestStream { Type = "Subtitle", Codec = codec, Index = 2 });
        Assert.Equal(expected, stream.Codec);
        Assert.False(stream.IsTextSubtitleStream);
        Assert.False(stream.IsExternal);
        Assert.False(stream.SupportsExternalStream);
    }

    /// <summary>
    /// Video and audio streams keep their real codec.
    /// </summary>
    /// <remarks>
    /// The subtitle workaround must not leak into normal streams — the codec drives direct-play
    /// and transcode decisions, so losing it would force an unnecessary re-encode.
    /// </remarks>
    [Theory]
    [InlineData("Video", "h264")]
    [InlineData("Video", "hevc")]
    [InlineData("Audio", "aac")]
    [InlineData("Audio", "ac3")]
    public void AudioAndVideoStreams_KeepTheirCodec(string type, string codec)
    {
        var stream = ToMediaStream(new ManifestStream
        {
            Index = 0,
            Type = type,
            Codec = codec
        });

        Assert.Equal(codec, stream.Codec);
    }

    /// <summary>
    /// The stream index survives, so ffmpeg's <c>-map</c> still selects the right tracks.
    /// </summary>
    [Fact]
    public void StreamIndexIsPreserved()
    {
        var stream = ToMediaStream(new ManifestStream { Index = 7, Type = "Audio", Codec = "aac" });

        Assert.Equal(7, stream.Index);
    }

    [Fact]
    public void StreamMetadata_SurvivesWireAndReachesJellyfin()
    {
        var source = new ManifestStream
        {
            Index = 7,
            Type = "Video",
            Codec = "hevc",
            Profile = "Main 10",
            Level = 153,
            AverageFrameRate = 23.976f,
            RealFrameRate = 24f,
            BitDepth = 10,
            PixelFormat = "yuv420p10le",
            IsInterlaced = true,
            BitRate = 8000000
        };

        var json = JsonSerializer.Serialize(source);
        var stream = ToMediaStream(JsonSerializer.Deserialize<ManifestStream>(json)!);
        Assert.Equal(7, stream.Index);
        Assert.Equal("Main 10", stream.Profile);
        Assert.Equal(153, stream.Level);
        Assert.Equal(23.976f, stream.AverageFrameRate);
        Assert.Equal(24f, stream.RealFrameRate);
        Assert.Equal(10, stream.BitDepth);
        Assert.Equal("yuv420p10le", stream.PixelFormat);
        Assert.True(stream.IsInterlaced);
        Assert.Equal(8000000, stream.BitRate);
        var audio = ToMediaStream(JsonSerializer.Deserialize<ManifestStream>(
            JsonSerializer.Serialize(new ManifestStream { Index = 9, Type = "Audio", ChannelLayout = "5.1" }))!);
        Assert.Equal(9, audio.Index);
        Assert.Equal("5.1", audio.ChannelLayout);
    }

    [Fact]
    public void LegacyStream_MissingOptionalMetadataKeepsUnknownValues()
    {
        const string json = """{"Index":5,"Type":"Video","Codec":"h264"}""";
        var manifest = JsonSerializer.Deserialize<ManifestStream>(json)!;
        Assert.Null(manifest.IsInterlaced);
        var stream = ToMediaStream(manifest);
        Assert.Equal(5, stream.Index);
        Assert.Null(stream.Profile);
        Assert.Null(stream.Level);
        Assert.Null(stream.AverageFrameRate);
        Assert.Null(stream.RealFrameRate);
        Assert.Null(stream.BitDepth);
        Assert.Null(stream.PixelFormat);
        Assert.Null(stream.ChannelLayout);
        Assert.False(stream.IsInterlaced);
    }

    /// <summary>
    /// Invokes the plugin's private mapper for one stream.
    /// </summary>
    /// <remarks>
    /// Reflection is used because the mapper is an implementation detail of the channel; the
    /// property under test is the resulting <see cref="MediaStream"/>, which is what Jellyfin
    /// actually consumes.
    /// </remarks>
    private static MediaStream ToMediaStream(ManifestStream source)
    {
        var type = typeof(Jellyfin.Plugin.P2PShare.Channel.PeerChannel);
        var method = type.GetMethod("ToMediaStream", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("PeerChannel.ToMediaStream was not found; update this test with it.");

        return (MediaStream)method.Invoke(null, new object[] { source })!;
    }
}
