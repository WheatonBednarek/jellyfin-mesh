using System;
using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.P2PShare.Channel;
using Jellyfin.Plugin.P2PShare.Manifest;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Tests the channel item id scheme.
/// </summary>
/// <remarks>
/// The id has two jobs and they pull in opposite directions:
/// <list type="bullet">
/// <item>It must be STABLE for unchanged items, or every sync orphans the previous item and
/// resets the user's watch position.</item>
/// <item>It must CHANGE when metadata changes, because ChannelManager only writes
/// Genres/Overview/ProviderIds/Ratings inside `if (isNew)` (ChannelManager.cs:1028-1043) and
/// derives the item's Guid from this string (ChannelManager.cs:951). A stable id means an item
/// keeps whatever metadata it was first created with, forever.</item>
/// </list>
/// Both properties are asserted here.
/// </remarks>
public class ChannelItemIdTests
{
    private const string Key = "ccb8eca294f69b7e4ba5243236e9b95803d88c735363d2925017c00de92d19ce";

    private static string BuildId(string cacheKey, ManifestItem item, string? imageUrl = null)
    {
        var method = typeof(PeerChannel).GetMethod(
            "BuildMetadataAwareId",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        return (string)method!.Invoke(null, new object?[] { cacheKey, item, imageUrl })!;
    }

    private static ManifestItem SampleItem() => new()
    {
        Name = "The Holdovers",
        Overview = "A curmudgeonly instructor.",
        ProductionYear = 2023,
        RunTimeTicks = 80060420000,
        Genres = { "Drama", "Comedy" },
        ImageTags = { ["Primary"] = "abc" },
        ProviderIds = { ["Tmdb"] = "840430" }
    };

    [Fact]
    public void UnchangedItem_KeepsItsId()
    {
        var first = BuildId(Key, SampleItem());
        var second = BuildId(Key, SampleItem());

        Assert.Equal(first, second);
    }

    [Fact]
    public void RenewingArtworkAccessPreservesTheExistingChannelItem()
    {
        const string image = "https://example.invalid/P2PShare/Image/peer/42?type=Primary&tag=abc";
        var first = BuildId(Key, SampleItem(), image + "&streamToken=first");
        var renewed = BuildId(Key, SampleItem(), image + "&streamToken=renewed");
        Assert.Equal(first, renewed);
        Assert.NotEqual(first, BuildId(Key, SampleItem(), image.Replace("tag=abc", "tag=xyz") + "&streamToken=first"));
        Assert.NotEqual(first, BuildId(Key, SampleItem(), null));
    }

    [Fact]
    public void IdStartsWithTheCacheKey_SoLookupsCanRecoverIt()
    {
        var id = BuildId(Key, SampleItem());

        Assert.StartsWith(Key, id, StringComparison.Ordinal);
    }

    [Fact]
    public void IdIsUrlSafe()
    {
        var id = BuildId(Key, SampleItem());

        Assert.DoesNotContain("/", id, StringComparison.Ordinal);
        Assert.DoesNotContain("+", id, StringComparison.Ordinal);
        Assert.DoesNotContain("=", id, StringComparison.Ordinal);
        Assert.Equal(id, Uri.EscapeDataString(id));
    }

    [Theory]
    [InlineData("overview")]
    [InlineData("name")]
    [InlineData("year")]
    [InlineData("genres")]
    [InlineData("artwork")]
    [InlineData("providerids")]
    public void ChangedMetadata_ChangesTheId(string which)
    {
        // Each of these fields is written by ChannelManager only for a new item, so each must be
        // able to force one.
        var item = SampleItem();
        switch (which)
        {
            case "overview": item.Overview = "A different summary."; break;
            case "name": item.Name = "Renamed"; break;
            case "year": item.ProductionYear = 2024; break;
            case "genres": item.Genres.Add("History"); break;
            case "artwork": item.ImageTags["Primary"] = "newtag"; break;
            case "providerids": item.ProviderIds["Tmdb"] = "999"; break;
        }

        Assert.NotEqual(BuildId(Key, SampleItem()), BuildId(Key, item));
    }

    [Fact]
    public void ProviderIdOrderDoesNotChangeTheId()
    {
        // Dictionary order is not guaranteed, so a digest over raw pairs would flap.
        var a = SampleItem();
        a.ProviderIds = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Tmdb"] = "840430",
            ["Imdb"] = "tt14849194"
        };

        var b = SampleItem();
        b.ProviderIds = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Imdb"] = "tt14849194",
            ["Tmdb"] = "840430"
        };

        Assert.Equal(BuildId(Key, a), BuildId(Key, b));
    }

    [Fact]
    public void SuffixCanBeStrippedToRecoverTheCacheKey()
    {
        var strip = typeof(PeerChannel).GetMethod(
            "StripMetadataSuffix",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(strip);

        var id = BuildId(Key, SampleItem());
        var recovered = (string)strip!.Invoke(null, new object[] { id })!;

        Assert.Equal(Key, recovered);
    }

    [Fact]
    public void StrippingAnUnmodifiedKeyIsANoOp()
    {
        var strip = typeof(PeerChannel).GetMethod(
            "StripMetadataSuffix",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.Equal(Key, strip!.Invoke(null, new object[] { Key }));
    }
}
