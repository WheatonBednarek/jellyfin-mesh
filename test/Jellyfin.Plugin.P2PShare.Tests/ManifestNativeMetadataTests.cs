using System;
using System.Text.Json;
using Jellyfin.Plugin.P2PShare.Manifest;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

public class ManifestNativeMetadataTests
{
    [Fact]
    public void ParentAndStreamMetadataRoundTripAndLegacyPayloadsRemainReadable()
    {
        var item = new ManifestItem
        {
            OriginalTitle = "Original", Tagline = "Tagline", IndexNumberEnd = 4,
            SeriesMetadata = new ManifestParent
            {
                Name = "Series", Overview = "Overview", ProductionYear = 2020,
                PremiereDate = new DateTime(2020, 1, 1), OfficialRating = "PG", CommunityRating = 8,
                Genres = { "Drama" }, Studios = { "Studio" }, ProviderIds = { ["Tvdb"] = "12" },
                ImageTags = { ["Primary"] = "tag" }, People = { new ManifestPerson { Name = "Actor" } }
            },
            SeasonMetadata = new ManifestParent { Name = "Season" },
            MediaStreams = { new ManifestStream { IsForced = true, IsHearingImpaired = true, Title = "English",
                ColorRange = "tv", ColorSpace = "bt2020nc", ColorTransfer = "smpte2084", ColorPrimaries = "bt2020" } }
        };
        var result = JsonSerializer.Deserialize<ManifestItem>(JsonSerializer.Serialize(item))!;
        Assert.Equal("Original", result.OriginalTitle);
        Assert.Equal("Tagline", result.Tagline);
        Assert.Equal(4, result.IndexNumberEnd);
        Assert.Equal("Series", result.SeriesMetadata!.Name);
        Assert.Equal("12", result.SeriesMetadata.ProviderIds["Tvdb"]);
        Assert.Equal("tag", result.SeriesMetadata.ImageTags["Primary"]);
        Assert.Single(result.SeriesMetadata.People);
        Assert.Equal("Season", result.SeasonMetadata!.Name);
        var stream = Assert.Single(result.MediaStreams);
        Assert.True(stream.IsForced);
        Assert.True(stream.IsHearingImpaired);
        Assert.Equal("English", stream.Title);
        Assert.Equal("tv", stream.ColorRange);
        Assert.Equal("bt2020nc", stream.ColorSpace);
        Assert.Equal("smpte2084", stream.ColorTransfer);
        Assert.Equal("bt2020", stream.ColorPrimaries);
        var legacy = JsonSerializer.Deserialize<ManifestItem>("{\"Name\":\"Old\"}")!;
        Assert.Null(legacy.SeriesMetadata);
        Assert.Null(legacy.SeasonMetadata);
        Assert.Null(legacy.IndexNumberEnd);
    }

    [Theory]
    [InlineData("/media/file.strm", false)]
    [InlineData("/media/file.STRM", false)]
    [InlineData("/media/file.mkv", true)]
    public void StreamFilesAreNotReshared(string path, bool expected)
        => Assert.Equal(expected, ShareService.IsShareablePath(path));
}
