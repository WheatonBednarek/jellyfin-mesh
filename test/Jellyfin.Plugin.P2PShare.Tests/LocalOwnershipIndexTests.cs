using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.P2PShare.Channel;
using Jellyfin.Plugin.P2PShare.Manifest;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

public class LocalOwnershipIndexTests
{
    [Fact]
    public void ManyTitlesUsePaginatedVideoQueriesAndExcludeChannelAndCollectionIds()
    {
        var first = Remote("Imdb", "tt1");
        var second = Remote("Tmdb", "42");
        var collectionOnly = Remote("TmdbCollection", "7");
        var channel = Local("Imdb", "tt1");
        channel.ChannelId = Guid.NewGuid();
        var owned = Local("Tmdb", "42");
        var pages = new List<InternalItemsQuery>();
        var filler = Enumerable.Range(0, 255).Select(i => (BaseItem)Local("Imdb", "other" + i)).ToList();
        filler.Insert(0, channel);
        var index = new LocalOwnershipIndex(
            new[] { first, second, collectionOnly },
            query =>
            {
                pages.Add(query);
                return query.StartIndex == 0 ? filler : new BaseItem[] { owned };
            },
            Array.Empty<string>(),
            _ => null);

        Assert.Equal(2, pages.Count);
        Assert.Equal(256, pages[1].StartIndex);
        Assert.All(pages, query =>
        {
            Assert.Equal(256, query.Limit);
            Assert.DoesNotContain(BaseItemKind.Photo, query.IncludeItemTypes);
            Assert.True(query.HasAnyProviderId is null || query.HasAnyProviderId.Count == 0);
        });
        Assert.Null(index.Find(first));
        Assert.Same(owned, index.Find(second));
        Assert.Null(index.Find(collectionOnly));
    }

    [Fact]
    public void SingleTitleUsesProviderLookupAndStopsAfterFindingIt()
    {
        var remote = Remote("Imdb", "tt123");
        remote.ProviderIds["Tmdb"] = "456";
        var local = Local("imdb", "TT123");
        var calls = 0;
        var index = new LocalOwnershipIndex(
            new[] { remote },
            query =>
            {
                calls++;
                Assert.NotNull(query.HasAnyProviderId);
                Assert.Single(query.HasAnyProviderId);
                return new BaseItem[] { local };
            },
            new[] { "/unused" },
            _ => throw new InvalidOperationException("A matching item should not resolve paths."));

        Assert.Equal(1, calls);
        Assert.Same(local, index.Find(remote));
    }

    [Fact]
    public void ImportedPathsAreResolvedOnceAndOnlyMatchingTitleIdsCount()
    {
        var first = Remote("Imdb", "tt1");
        var second = Remote("Imdb", "tt2");
        var imported = Local("Imdb", "tt2");
        var paths = new List<string>();
        var index = new LocalOwnershipIndex(
            new[] { first, second },
            _ => Array.Empty<BaseItem>(),
            new[] { "/first", "/second" },
            path =>
            {
                paths.Add(path);
                return path == "/second" ? imported : null;
            });

        Assert.Equal(new[] { "/first", "/second" }, paths);
        Assert.Null(index.Find(first));
        Assert.Same(imported, index.Find(second));
    }

    [Fact]
    public void CollectionOnlyTitlesDoNotQueryLibraryOrImportedPaths()
    {
        var remote = Remote("TmdbCollection", "7");
        var index = new LocalOwnershipIndex(
            new[] { remote },
            _ => throw new InvalidOperationException("No title IDs to query."),
            new[] { "/unused" },
            _ => throw new InvalidOperationException("No title IDs to match."));

        Assert.Null(index.Find(remote));
    }

    private static ManifestItem Remote(string key, string value)
        => new() { ProviderIds = new Dictionary<string, string> { [key] = value } };

    private static Movie Local(string key, string value)
        => new() { ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [key] = value } };
}
