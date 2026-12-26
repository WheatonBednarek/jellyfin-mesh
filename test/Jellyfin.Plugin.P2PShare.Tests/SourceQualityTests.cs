using System.Reflection;
using Jellyfin.Plugin.P2PShare.Channel;
using Jellyfin.Plugin.P2PShare.Manifest;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Channels;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

public class SourceQualityTests
{
    private static ChannelItemInfo Map(ManifestItem item, bool duplicate = false)
    {
        var entry = new StoredManifestItem { CacheKey = new string('a', 64), Item = item };
        var channel = new PeerChannel(null!, null!, null!, null!, null!, null!);
        var method = typeof(PeerChannel).GetMethod("ToChannelItem", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (ChannelItemInfo)method.Invoke(channel, new object?[] { entry, duplicate ? new Movie() : null, duplicate })!;
    }

    [Fact]
    public void DetailsUseDefaultVideoAndKeepOverviewAndBadge()
    {
        var item = new ManifestItem { Kind = "Movie", Name = "Example", Overview = "Original plot." };
        item.MediaStreams.Add(new ManifestStream { Type = "EmbeddedImage", Width = 4000, Height = 4000, Codec = "h264" });
        item.MediaStreams.Add(new ManifestStream { Type = "Video", Width = 1920, Height = 1080 });
        item.MediaStreams.Add(new ManifestStream { Type = "Video", IsDefault = true, Width = 720, Height = 308, Codec = "h264", BitRate = 1_590_000 });

        var mapped = Map(item, duplicate: true);

        Assert.Equal("Source  720 × 308  ·  H.264  ·  1.59 Mbps\n\nYou may already own this. Original plot.", mapped.Overview);
        Assert.Equal("Example", mapped.Name);
    }

    [Fact]
    public void MissingValuesAreOmittedAndItemBitrateIsNotSubstituted()
    {
        var item = new ManifestItem { Kind = "Movie", Overview = "Plot.", Bitrate = 3_000_000 };
        item.MediaStreams.Add(new ManifestStream { Type = "Video", Width = 1920, Height = 0, Codec = "hevc" });
        Assert.Equal("Source  H.265\n\nPlot.", Map(item).Overview);
    }

    [Fact]
    public void AudioAndMissingVideoDoNotGetAQualityLine()
    {
        var audio = new ManifestItem { Kind = "Audio", Overview = "Audio plot." };
        audio.MediaStreams.Add(new ManifestStream { Type = "Video", Width = 720, Height = 308 });
        Assert.Equal("Audio plot.", Map(audio).Overview);
        var movie = new ManifestItem { Kind = "Movie", Overview = "Film plot." };
        movie.MediaStreams.Add(new ManifestStream { Type = "EmbeddedImage", Width = 720, Height = 308 });
        Assert.Equal("Film plot.", Map(movie).Overview);
    }

    [Fact]
    public void QualityChangesDoNotChangeItemIdentity()
    {
        var item = new ManifestItem { Kind = "Movie", Overview = "Plot." };
        var before = Map(item);
        item.MediaStreams.Add(new ManifestStream { Type = "Video", Width = 720, Height = 308, Codec = "h264" });
        var after = Map(item);
        Assert.NotEqual(before.Overview, after.Overview);
        Assert.Equal(before.Id, after.Id);
    }
}
