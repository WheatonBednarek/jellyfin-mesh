using System.Xml.Linq;
using Jellyfin.Plugin.P2PShare.Manifest;
using Jellyfin.Plugin.P2PShare.Native;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

public class NativeNfoTests
{
    [Fact]
    public void MoviePreservesMetadataAndEscapesUntrustedText()
    {
        var item = new ManifestItem
        {
            Name = "A & <B>\u0001🎬",
            OriginalTitle = "Original",
            Tagline = "Tagline",
            Overview = "Plot & story",
            ProductionYear = 2024,
            PremiereDate = new DateTime(2024, 3, 5),
            RunTimeTicks = TimeSpan.FromSeconds(3721).Ticks,
            OfficialRating = "PG-13",
            CommunityRating = 8.5f,
            Genres = new() { "Drama", "Mystery" },
            Studios = new() { "Studio" },
            ProviderIds = new() { ["Imdb"] = "tt12345", ["Tmdb"] = "456", ["unsafe"] = "http://example.test/", ["Tvdb"] = "../5" },
            People = new() { new() { Name = "Actor", Type = "Actor", Role = "A & B", SortOrder = 2 }, new() { Name = "Director", Type = "Director" } },
            MediaStreams = new() { new() { Type = "Video", Codec = "h264", Width = 1920, Height = 1080 } }
        };
        var xml = NativeNfo.Movie(item);
        var root = XElement.Parse(xml);
        Assert.Equal("movie", root.Name.LocalName);
        Assert.Equal("A & <B>🎬", (string?)root.Element("title"));
        Assert.Equal("Original", (string?)root.Element("originaltitle"));
        Assert.Equal("Tagline", (string?)root.Element("tagline"));
        Assert.Contains("1920 × 1080", (string)root.Element("plot")!);
        Assert.Contains("Plot & story", (string)root.Element("plot")!);
        Assert.Equal("3721", (string?)root.Element("fileinfo")?.Element("streamdetails")?.Element("video")?.Element("durationinseconds"));
        Assert.Equal("2024-03-05", (string?)root.Element("premiered"));
        Assert.Equal("8.5", (string?)root.Element("communityrating"));
        Assert.Equal(2, root.Elements("genre").Count());
        Assert.Equal(2, root.Elements("uniqueid").Count());
        Assert.Equal("A & B", (string?)root.Elements("actor").First().Element("role"));
        Assert.Equal("Director", (string?)root.Elements("actor").Last().Element("type"));
        Assert.Equal(xml, NativeNfo.Movie(item));
        Assert.DoesNotContain("http://", xml);
    }

    [Fact]
    public void EpisodeIncludesBothNumbersAndOnlyExactRuntime()
    {
        var item = new ManifestItem { Name = "Episode", SeriesName = "Show", ParentIndexNumber = 1, IndexNumber = 2, IndexNumberEnd = 3, RunTimeTicks = TimeSpan.TicksPerSecond + 1 };
        var root = XElement.Parse(NativeNfo.Episode(item));
        Assert.Equal("episodedetails", root.Name.LocalName);
        Assert.Equal("1", (string?)root.Element("season"));
        Assert.Equal("2", (string?)root.Element("episode"));
        Assert.Equal("3", (string?)root.Element("episodenumberend"));
        Assert.Equal("Show", (string?)root.Element("showtitle"));
        Assert.Null(root.Element("fileinfo"));
    }

    [Fact]
    public void ParentsUseTheirOwnMetadataAndOldPeersHaveSafeFallbacks()
    {
        var item = new ManifestItem
        {
            Name = "Episode", SeriesName = "Series fallback", ParentIndexNumber = 4,
            SeriesMetadata = new ManifestParent { Name = "Series", Overview = "Series plot", ProviderIds = new() { ["Tvdb"] = "123" } },
            SeasonMetadata = new ManifestParent { Name = "Season Four", Overview = "Season plot" }
        };
        var series = XElement.Parse(NativeNfo.Series(item));
        var season = XElement.Parse(NativeNfo.Season(item));
        Assert.Equal("tvshow", series.Name.LocalName);
        Assert.Equal("Series", (string?)series.Element("title"));
        Assert.Equal("Series plot", (string?)series.Element("plot"));
        Assert.Equal("season", season.Name.LocalName);
        Assert.Equal("Season Four", (string?)season.Element("title"));
        Assert.Equal("4", (string?)season.Element("seasonnumber"));
        Assert.DoesNotContain("Source", series.ToString());
        Assert.DoesNotContain("Source", season.ToString());
        item.SeriesMetadata = null;
        item.SeasonMetadata = null;
        Assert.Equal("Series fallback", (string?)XElement.Parse(NativeNfo.Series(item)).Element("title"));
        Assert.Equal("4", (string?)XElement.Parse(NativeNfo.Season(item)).Element("seasonnumber"));
    }
}
