using System.Reflection;
using Jellyfin.Plugin.P2PShare.Channel;
using Jellyfin.Plugin.P2PShare.Manifest;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Model.Channels;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

public class ChannelCatalogueTests
{
    [Fact]
    public void SparseMetadataCanBeMaterializedByChannelManager()
    {
        var entry = new StoredManifestItem
        {
            CacheKey = new string('a', 64),
            Item = new ManifestItem { Name = "Sample", Kind = "Movie" }
        };
        var channel = new PeerChannel(null!, null!, null!, null!, null!, null!);
        var map = typeof(PeerChannel).GetMethod("ToChannelItem", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var mapped = Assert.IsType<ChannelItemInfo>(map.Invoke(channel, new object?[] { entry, null, false }));

        // Jellyfin 12.4 enumerates both collections while creating each channel entity.
        Assert.Empty(mapped.Genres);
        Assert.Empty(mapped.Studios);
        Assert.Empty(mapped.ProviderIds);
    }

    [Theory]
    [InlineData(null, null, 235, "000")]
    [InlineData(100, null, 135, "100")]
    [InlineData(100, 25, 25, "100")]
    [InlineData(230, 25, 5, "230")]
    public void ChannelReturnsTheEntireFolderUnlessExplicitlyPaged(int? start, int? limit, int expected, string first)
    {
        var items = Enumerable.Range(0, 235).Reverse().Select(i => new ChannelItemInfo { Name = i.ToString("D3") }).ToList();
        var query = new InternalChannelItemQuery { StartIndex = start, Limit = limit };
        var page = typeof(PeerChannel).GetMethod("ApplyPaging", BindingFlags.Static | BindingFlags.NonPublic)!;
        var result = Assert.IsAssignableFrom<IReadOnlyList<ChannelItemInfo>>(page.Invoke(null, new object[] { items, query }));

        Assert.Equal(expected, result.Count);
        Assert.Equal(first, result[0].Name);
    }
}
