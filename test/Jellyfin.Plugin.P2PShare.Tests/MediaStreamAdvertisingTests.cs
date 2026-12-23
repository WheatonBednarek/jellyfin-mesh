using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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
