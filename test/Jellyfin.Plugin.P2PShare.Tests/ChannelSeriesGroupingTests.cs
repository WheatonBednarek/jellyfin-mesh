using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.P2PShare.Channel;
using Jellyfin.Plugin.P2PShare.Manifest;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Model.Channels;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Pins how episodes are grouped into series and seasons in the channel.
/// </summary>
/// <remarks>
/// A flat episode list is unusable for a show with several seasons. Jellyfin has first-class
/// folder types for this, and ChannelManager maps them onto real Series and Season entities
/// (ChannelManager.cs:993-994), so the client gets genuine season navigation instead of a wall of
/// episode names.
/// </remarks>
public class ChannelSeriesGroupingTests
{
    /// <summary>
    /// Episodes are recognised by kind, case-insensitively.
    /// </summary>
    [Theory]
    [InlineData("Episode", true)]
    [InlineData("episode", true)]
    [InlineData("EPISODE", true)]
    [InlineData("Movie", false)]
    [InlineData("Video", false)]
    [InlineData("", false)]
    public void EpisodeDetection_IsCaseInsensitive(string kind, bool expected)
    {
        var item = new ManifestItem { Kind = kind };

        Assert.Equal(expected, Invoke<bool>("IsEpisode", item));
    }

    /// <summary>
    /// A series name is required for grouping; whitespace does not count.
    /// </summary>
    /// <remarks>
    /// An episode without a series name cannot be grouped, so it falls through to the flat list
    /// rather than disappearing.
    /// </remarks>
    [Theory]
    [InlineData("The Simpsons", "The Simpsons")]
    [InlineData("  The Simpsons  ", "The Simpsons")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void SeriesName_IsTrimmedOrNull(string? input, string? expected)
    {
        var item = new ManifestItem { SeriesName = input };

        Assert.Equal(expected, Invoke<string?>("SeriesNameOf", item));
    }

    /// <summary>
    /// Episodes group into one series folder per distinct series name.
    /// </summary>
    [Fact]
    public void Episodes_GroupIntoOneFolderPerSeries()
    {
        var folders = GroupedFolders(new Dictionary<string, List<StoredManifestItem>>
        {
            ["The Simpsons"] = new() { Entry("The Simpsons", 1, 1) },
            ["Futurama"] = new() { Entry("Futurama", 1, 1) }
        }).ToList();

        var series = folders.Where(f => f.FolderType == ChannelFolderType.Series).ToList();

        Assert.Equal(2, series.Count);
        Assert.DoesNotContain(folders, f => f.FolderType == ChannelFolderType.Season);
        Assert.Contains(series, s => s.Name == "The Simpsons");
        Assert.Contains(series, s => s.Name == "Futurama");
    }

    /// <summary>
    /// Each series gets one season folder per distinct season number, in order.
    /// </summary>
    [Fact]
    public void Series_GetsOneFolderPerSeason_InOrder()
    {
        var folders = SeasonFolders(new Dictionary<string, List<StoredManifestItem>>
        {
            ["The Simpsons"] = new()
            {
                Entry("The Simpsons", 2, 3),
                Entry("The Simpsons", 1, 1),
                Entry("The Simpsons", 1, 5)
            }
        }).ToList();

        var seasons = folders.Where(f => f.FolderType == ChannelFolderType.Season).ToList();

        Assert.Equal(2, seasons.Count);
        Assert.Equal(new[] { 1, 2 }, seasons.Select(s => s.IndexNumber!.Value).ToArray());
    }

    /// <summary>
    /// A series folder reports how many episodes it holds.
    /// </summary>
    [Fact]
    public void SeriesFolder_ReportsEpisodeCount()
    {
        var folders = GroupedFolders(new Dictionary<string, List<StoredManifestItem>>
        {
            ["The Simpsons"] = new()
            {
                Entry("The Simpsons", 1, 1),
                Entry("The Simpsons", 1, 3),
                Entry("The Simpsons", 2, 1)
            }
        }).ToList();

        var series = folders.Single(f => f.FolderType == ChannelFolderType.Series);

        Assert.Contains("3 episodes", series.Overview, StringComparison.Ordinal);
    }

    /// <summary>
    /// Folder ids are stable for the same input.
    /// </summary>
    /// <remarks>
    /// A drifting id would orphan the series on every sync and reset watch state on the episodes
    /// beneath it, so stability matters more than the exact format.
    /// </remarks>
    [Fact]
    public void FolderIds_AreStableAcrossCalls()
    {
        var input = new Dictionary<string, List<StoredManifestItem>>
        {
            ["The Simpsons"] = new() { Entry("The Simpsons", 1, 1) }
        };

        var first = GroupedFolders(input).Select(f => f.Id).ToList();
        var second = GroupedFolders(input).Select(f => f.Id).ToList();

        Assert.Equal(first, second);
    }

    /// <summary>
    /// The season id built while listing matches the one the drill-down parses.
    /// </summary>
    /// <remarks>
    /// If these disagree the season folder renders but 404s when opened, which is worse than not
    /// grouping at all.
    /// </remarks>
    [Fact]
    public void SeasonId_IsParseableByTheDrillDown()
    {
        var folders = SeasonFolders(new Dictionary<string, List<StoredManifestItem>>
        {
            ["The Simpsons"] = new() { Entry("The Simpsons", 3, 1) }
        }).ToList();

        var season = folders.Single(f => f.FolderType == ChannelFolderType.Season);

        // Mirrors the parsing in BuildSeasonContents: split from the right, season is numeric.
        var payload = season.Id["season:".Length..];
        var separator = payload.LastIndexOf(':');

        Assert.True(separator > 0, $"unparseable season id: {season.Id}");
        Assert.Equal("The Simpsons", payload[..separator]);
        Assert.Equal(3, int.Parse(payload[(separator + 1)..]));
    }

    /// <summary>
    /// A series name containing a colon still round-trips.
    /// </summary>
    [Fact]
    public void SeriesNameWithColon_StillParses()
    {
        var folders = SeasonFolders(new Dictionary<string, List<StoredManifestItem>>
        {
            ["Star Trek: TNG"] = new() { Entry("Star Trek: TNG", 2, 1) }
        }).ToList();

        var season = folders.Single(f => f.FolderType == ChannelFolderType.Season);
        var payload = season.Id["season:".Length..];
        var separator = payload.LastIndexOf(':');

        Assert.Equal("Star Trek: TNG", payload[..separator]);
        Assert.Equal(2, int.Parse(payload[(separator + 1)..]));
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// A series folder with no series artwork advertises no image.
    /// </summary>
    /// <remarks>
    /// The common case for an unscraped library. Returning null lets the client draw its own
    /// placeholder; an empty or broken URL renders as a failed image instead.
    /// </remarks>
    [Fact]
    public void SeriesFolder_WithoutArtwork_HasNoImageUrl()
    {
        var folders = GroupedFolders(new Dictionary<string, List<StoredManifestItem>>
        {
            ["The Simpsons"] = new() { Entry("The Simpsons", 1, 1) }
        }).ToList();

        var series = folders.Single(f => f.FolderType == ChannelFolderType.Series);

        Assert.Null(series.ImageUrl);
    }

    /// <summary>
    /// The manifest carries the series and season identity needed to fetch posters.
    /// </summary>
    /// <remarks>
    /// Series artwork lives on the Series entity and season artwork on the Season entity, so an
    /// episode's own tags are usually empty. Without these fields a grouped folder has nothing to
    /// point at and renders blank.
    /// </remarks>
    [Fact]
    public void ManifestItem_ExposesParentIdentityForArtwork()
    {
        var item = new ManifestItem
        {
            SeriesId = "series-id",
            SeriesImageTag = "series-tag",
            SeasonId = "season-id",
            SeasonImageTag = "season-tag"
        };

        Assert.Equal("series-id", item.SeriesId);
        Assert.Equal("series-tag", item.SeriesImageTag);
        Assert.Equal("season-id", item.SeasonId);
        Assert.Equal("season-tag", item.SeasonImageTag);
    }

    /// <summary>
    /// Parent identity survives a manifest round trip.
    /// </summary>
    /// <remarks>
    /// The fields are new, and a serialization gap would silently drop every poster on the wire
    /// while leaving the code looking correct.
    /// </remarks>
    [Fact]
    public void ParentIdentity_RoundTripsThroughJson()
    {
        var document = new ManifestDocument
        {
            ServerId = "peer",
            Items = new List<ManifestItem>
            {
                new()
                {
                    ItemId = new string('a', 32),
                    IdentitySignature = new string('b', 64),
                    Name = "The Simpsons S01E01",
                    Kind = "Episode",
                    SeriesName = "The Simpsons",
                    SeriesId = "abc123",
                    SeriesImageTag = "tag-series",
                    SeasonId = "def456",
                    SeasonImageTag = "tag-season"
                }
            }
        };

        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var json = System.Text.Json.JsonSerializer.Serialize(document, options);
        var back = System.Text.Json.JsonSerializer.Deserialize<ManifestDocument>(json, options)!;

        var item = back.Items.Single();
        Assert.Equal("abc123", item.SeriesId);
        Assert.Equal("tag-series", item.SeriesImageTag);
        Assert.Equal("def456", item.SeasonId);
        Assert.Equal("tag-season", item.SeasonImageTag);
    }

    /// <summary>
    /// Invokes the grouping on an uninitialised instance.
    /// </summary>
    /// <remarks>
    /// The grouping became an instance method when folder artwork was added, because building an
    /// image URL needs the server's local address and the token service. Those are only touched when
    /// an entry actually carries a parent image tag, and these fixtures carry none, so an
    /// uninitialised instance is sufficient and keeps the test focused on the grouping itself.
    /// </remarks>
    private static IEnumerable<ChannelItemInfo> GroupedFolders(
        Dictionary<string, List<StoredManifestItem>> bySeries)
    {
        var channel = (PeerChannel)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(PeerChannel));

        var method = typeof(PeerChannel).GetMethod(
            "BuildSeriesFolders",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("BuildSeriesFolders not found; update this test if it was renamed.");

        return (IEnumerable<ChannelItemInfo>)method.Invoke(channel, new object[] { bySeries })!;
    }

    private static IEnumerable<ChannelItemInfo> SeasonFolders(Dictionary<string, List<StoredManifestItem>> bySeries)
    {
        var channel = (PeerChannel)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(PeerChannel));
        var (name, episodes) = bySeries.Single();
        return channel.BuildSeasonFolders(name, episodes);
    }

    private static StoredManifestItem Entry(string series, int season, int episode) => new()
    {
        CacheKey = new string('a', 64),
        PeerServerId = "peer",
        PeerItemId = new string('b', 32),
        Name = $"{series} S{season:D2}E{episode:D2}",
        Kind = "Episode",
        SizeBytes = 1024,
        Item = new ManifestItem
        {
            ItemId = new string('b', 32),
            IdentitySignature = new string('a', 64),
            Name = $"{series} S{season:D2}E{episode:D2}",
            Kind = "Episode",
            SeriesName = series,
            ParentIndexNumber = season,
            IndexNumber = episode,
            Container = "mkv"
        }
    };

    private static T Invoke<T>(string methodName, params object[] args)
    {
        var method = typeof(PeerChannel).GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException($"{methodName} not found; update this test if it was renamed.");

        return (T)method.Invoke(null, args)!;
    }
}
