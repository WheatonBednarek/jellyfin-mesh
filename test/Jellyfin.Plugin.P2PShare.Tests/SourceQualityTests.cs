using System;
using System.Reflection;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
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
        Assert.Equal("Source  Resolution unknown  ·  H.265\n\nPlot.", Map(item).Overview);
    }

    [Fact]
    public void AudioUsesAudioStreamAndMoviesNeverUsePosterDimensions()
    {
        var audio = new ManifestItem { Kind = "Audio", Overview = "Audio plot." };
        audio.MediaStreams.Add(new ManifestStream { Type = "Video", Width = 720, Height = 308 });
        audio.MediaStreams.Add(new ManifestStream { Type = "Audio", Codec = "flac", BitDepth = 24, SampleRate = 48000 });
        Assert.Equal("Source  FLAC  ·  24-bit  ·  48 kHz\n\nAudio plot.", Map(audio).Overview);
        Assert.Equal("FLAC 48 kHz", SourceQuality.From(audio).Label);
        var movie = new ManifestItem { Kind = "Movie", Overview = "Film plot.", SizeBytes = 1610612736 };
        movie.MediaStreams.Add(new ManifestStream { Type = "EmbeddedImage", Width = 720, Height = 308 });
        Assert.Equal("Source  Resolution unknown  ·  1.5 GiB\n\nFilm plot.", Map(movie).Overview);
        Assert.Equal("Quality unknown", SourceQuality.From(movie).Label);
    }

    [Fact]
    public void LegacyAudioOnlyFilesCarryTrackQualityAndIgnoreCoverArt()
    {
        var item = new ManifestItem { Kind = "Video" };
        item.MediaStreams.Add(new ManifestStream { Type = "EmbeddedImage", Width = 1000, Height = 1000 });
        item.MediaStreams.Add(new ManifestStream { Type = "Audio", Codec = "mp3", BitRate = 320000 });
        Assert.Equal("MP3 320 kbps", SourceQuality.From(item).Label);
        Assert.Equal("Audio", Map(item).MediaType.ToString());
        item.MediaStreams.Add(new ManifestStream { Type = "Video", Width = 1280, Height = 720 });
        Assert.Equal("1280×720", SourceQuality.From(item).Label);
    }

    [Fact]
    public void ProjectsTheCurrentResolutionWithoutChangingIdentityOrDuplicatingTheOldLine()
    {
        var item = new ManifestItem { Kind = "Episode" };
        item.MediaStreams.Add(new ManifestStream { Type = "Video", Width = 1920, Height = 804, Codec = "hevc" });
        var id = Guid.NewGuid();
        var dto = new BaseItemDto { Id = id, Name = "Example", Overview = "Source  old\n\nYou may already own this. Plot." };
        var quality = SourceQuality.From(item);
        quality.Apply(dto, true);
        quality.Apply(dto, true);
        Assert.Equal(id, dto.Id);
        Assert.Equal("1920×804 · Example", dto.Name);
        Assert.Equal("Source  1920 × 804  ·  H.265\n\nPlot.", dto.Overview);

        var card = new BaseItemDto { Name = "Example" };
        quality.Apply(card, false);
        Assert.Equal(dto.Name, card.Name);
        Assert.Null(card.Overview);
    }

    [Fact]
    public void HandlesDetailsListsAndPagesWithoutIncludingLocalFilesOrFolders()
    {
        var file = new BaseItemDto { Name = "Movie", ChannelId = Guid.NewGuid(), IsFolder = false };
        var folder = new BaseItemDto { Name = "Series", ChannelId = file.ChannelId, IsFolder = true };
        var local = new BaseItemDto { Name = "Movie" };
        BaseItemDto[] list = [local, folder, file];
        Assert.Same(file, Assert.Single(SharedQualityFilter.SelectMedia(file)));
        Assert.Same(file, Assert.Single(SharedQualityFilter.SelectMedia(list)));
        Assert.Same(file, Assert.Single(SharedQualityFilter.SelectMedia(new QueryResult<BaseItemDto> { Items = list })));
        Assert.Empty(SharedQualityFilter.SelectMedia(new object()));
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
