using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Jellyfin.Plugin.P2PShare.Channel;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;
using MediaBrowser.Controller.Entities.TV;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

public class SharedVisibilityTests
{
    [Fact]
    public void BrowseVersionTracksMembershipAndVisibilityButIgnoresCredentials()
    {
        var peer = new PeerConfig { ServerId = "peer", ShowDuplicateBadge = false };
        using var channel = new PeerChannel(null!, null!, null!, null!, null!, null!);
        var original = channel.BrowseVersion([peer], 0, "data");
        peer.AccessToken = "rotated";
        Assert.Equal(original, channel.BrowseVersion([peer], 1, "data"));
        peer.HideOwnedItems = true;
        var hidden = channel.BrowseVersion([peer], 1, "data");
        Assert.NotEqual(original, hidden);
        Assert.NotEqual(hidden, channel.BrowseVersion([peer], 2, "data"));
        peer.Enabled = false;
        Assert.NotEqual(hidden, channel.BrowseVersion([peer], 1, "data"));
    }

    [Fact]
    public void TogglingBackCannotReuseAnOlderFolderOverTheCurrentDatabase()
    {
        using var channel = new PeerChannel(null!, null!, null!, null!, null!, null!);
        var peer = new PeerConfig { ServerId = "peer", HideOwnedItems = true };
        var first = channel.BrowseVersion([peer], 0, "data");
        peer.HideOwnedItems = false;
        var shown = channel.BrowseVersion([peer], 0, "data");
        peer.HideOwnedItems = true;
        var hidden = channel.BrowseVersion([peer], 0, "data");
        Assert.NotEqual(first, shown);
        Assert.NotEqual(shown, hidden);
        Assert.NotEqual(first, hidden);
        Assert.Equal(hidden, channel.BrowseVersion([peer], 0, "data"));
        Assert.NotEqual(hidden, channel.BrowseVersion([peer], 0, "changed"));
    }

    [Fact]
    public void OnlyVisibleEpisodesContributeToTheSeasonFoldersAndCounts()
    {
        var hide = new PeerConfig { HideOwnedItems = true };
        var show = new PeerConfig { HideOwnedItems = false };
        var episodes = new[] { Entry(1, 1), Entry(2, 1), Entry(2, 2) };
        var index = new LocalOwnershipIndex(
            episodes.Select(e => e.Item),
            _ => [Local(1, 1), Local(2, 2)],
            [],
            _ => null);
        var visible = PeerChannel.VisibleEpisodes(episodes.Select(e => (e, hide)), index).ToArray();
        Assert.Same(episodes[1], Assert.Single(visible));
        var channel = (PeerChannel)RuntimeHelpers.GetUninitializedObject(typeof(PeerChannel));
        var season = Assert.Single(channel.BuildSeasonFolders("Show", visible));
        Assert.Equal(2, season.IndexNumber);
        Assert.Equal("1 episode", season.Overview);
        Assert.Single(PeerChannel.VisibleEpisodes([(episodes[0], hide), (episodes[0], show)], index));
        Assert.Empty(PeerChannel.VisibleEpisodes([(episodes[0], hide)], index));
    }

    private static StoredManifestItem Entry(int season, int episode) => new()
    {
        Item = new ManifestItem
        {
            Kind = "Episode", SeriesName = "Show", ParentIndexNumber = season, IndexNumber = episode
        }
    };

    private static Episode Local(int season, int episode) => new()
    {
        SeriesName = "Show", ParentIndexNumber = season, IndexNumber = episode
    };
}
