using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.P2PShare.Channel;
using Jellyfin.Plugin.P2PShare.Manifest;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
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

    [Fact]
    public void AudioCannotMatchALocalVideoWithTheSameProviderId()
    {
        var movie = Remote("Tmdb", "42");
        var audio = Remote("Tmdb", "42");
        audio.Kind = "Audio";
        var local = Local("Tmdb", "42");
        var index = Index([movie, audio], local);
        Assert.Null(index.Find(audio));
        Assert.Same(local, index.Find(movie));
    }

    [Fact]
    public void SharedTracksRequireATrackIdAndExcludeAlbumsAndOtherChannels()
    {
        var remote = Remote("MusicBrainzTrack", "first");
        remote.Kind = "Audio";
        remote.ProviderIds["MusicBrainzAlbum"] = "album";
        var local = new MediaBrowser.Controller.Entities.Audio.Audio();
        local.ProviderIds["MusicBrainzAlbum"] = "album";
        Assert.Null(Index([remote], local).Find(remote));
        local.ProviderIds["MusicBrainzTrack"] = "first";
        Assert.Same(local, Index([remote], local).Find(remote));
        local.ChannelId = Guid.NewGuid();
        Assert.Null(Index([remote], local).Find(remote));
    }

    [Fact]
    public void SameProviderNumberIsScopedToMediaKindAndEpisodeNumber()
    {
        var movie = Remote("Tmdb", "42");
        movie.Kind = "Movie";
        var episode = RemoteEpisode(2, 1);
        var sibling = RemoteEpisode(2, 2);
        var otherSeason = RemoteEpisode(1, 1);
        var owned = new Episode { ParentIndexNumber = 2, IndexNumber = 1 };
        owned.ProviderIds["Tmdb"] = "42";
        var remotes = new[] { movie, episode, sibling, otherSeason };

        var index = Index(remotes, owned);
        Assert.Null(index.Find(movie));
        Assert.Same(owned, index.Find(episode));
        Assert.Null(index.Find(sibling));
        Assert.Null(index.Find(otherSeason));

        var film = Local("Tmdb", "42");
        index = Index(remotes, film);
        Assert.Same(film, index.Find(movie));
        Assert.Null(index.Find(episode));
    }

    [Theory]
    [InlineData("TmdbSeries")]
    [InlineData("TvdbSeason")]
    [InlineData("AniList")]
    [InlineData("MyAnimeList")]
    public void SeriesAndSeasonIdsAloneNeverIdentifyAnEpisode(string provider)
    {
        var remote = Remote(provider, "42");
        remote.Kind = "Episode";
        var local = new Episode();
        local.ProviderIds[provider] = "42";

        Assert.Null(Index([remote], local).Find(remote));
    }

    [Fact]
    public void ConflictingSecondIdDisqualifiesOnlyThatCandidate()
    {
        var remote = Remote("Imdb", "tt1");
        remote.ProviderIds["Tmdb"] = "42";
        var other = Local("Imdb", "tt1");
        other.ProviderIds["tmdb"] = "99";
        var owned = Local("Imdb", "tt1");

        Assert.Null(Index([remote], other).Find(remote));
        Assert.Same(owned, Index([remote], other, owned).Find(remote));
    }

    [Fact]
    public void OnlyLibraryVideosCountEvenWhenResolvingImports()
    {
        var remote = Remote("Imdb", "tt1");
        var channel = Local("Imdb", "tt1");
        channel.ChannelId = Guid.NewGuid();
        var placeholder = Local("Imdb", "tt1");
        placeholder.IsPlaceHolder = true;
        var missing = Local("Imdb", "tt1");
        missing.IsVirtualItem = true;
        var series = new Series();
        series.ProviderIds["Imdb"] = "tt1";
        var index = new LocalOwnershipIndex(
            [remote],
            _ => [placeholder, missing, series],
            ["/channel"],
            _ => channel);

        Assert.Null(index.Find(remote));
    }

    [Theory]
    [InlineData("  the thing ", 1982, true)]
    [InlineData("The Thing", 2011, false)]
    [InlineData("The Thing", null, false)]
    [InlineData("Thing", 1982, false)]
    [InlineData("The Thing!", 1982, false)]
    [InlineData(" ", 1982, false)]
    public void MovieWithoutIdsNeedsExactTitleAndYear(string name, int? year, bool expected)
    {
        var remote = new ManifestItem { Kind = "Movie", Name = name, ProductionYear = year };
        var movie = Local("Imdb", "tt0084787");
        movie.Name = "The Thing";
        movie.ProductionYear = 1982;

        Assert.Equal(expected, Index([remote], movie).Find(remote) is not null);
    }

    [Fact]
    public void MovieLookupChecksYearAfterProviderMissAndSkipsConflictingIds()
    {
        var remote = Remote("Imdb", "tt1");
        remote.Kind = "Movie";
        remote.Name = "Example";
        remote.ProductionYear = 2000;
        var other = Local("Imdb", "tt2");
        other.Name = remote.Name;
        other.ProductionYear = remote.ProductionYear;
        var owned = new Movie { Name = remote.Name, ProductionYear = remote.ProductionYear };
        var queries = new List<InternalItemsQuery>();
        var index = new LocalOwnershipIndex(
            [remote],
            query =>
            {
                queries.Add(query);
                return query.HasAnyProviderId?.Count > 0 ? [] : [other, owned];
            },
            [],
            _ => null);

        Assert.Equal(2, queries.Count);
        Assert.Equal(2000, Assert.Single(queries[1].Years));
        Assert.Same(owned, index.Find(remote));
        Assert.Null(Index([remote], other).Find(remote));
    }

    [Theory]
    [InlineData("  a show ", 0, 1, true)]
    [InlineData("A Show", 1, 1, false)]
    [InlineData("A Show", 0, 2, false)]
    [InlineData("A Show", null, 1, false)]
    [InlineData("A Show", 0, null, false)]
    [InlineData("Another Show", 0, 1, false)]
    public void EpisodeWithoutIdsNeedsExactSeriesSeasonAndNumber(string series, int? season, int? number, bool expected)
    {
        var remote = new ManifestItem { Kind = "Episode", SeriesName = series, ParentIndexNumber = season, IndexNumber = number };
        var local = new Episode { SeriesName = "A Show", ParentIndexNumber = 0, IndexNumber = 1 };

        Assert.Equal(expected, Index([remote], local).Find(remote) is not null);
    }

    [Fact]
    public void ImportedEpisodeCanMatchByMetadataUnlessProviderIdsConflict()
    {
        var remote = RemoteEpisode(1, 3);
        remote.SeriesName = "A Show";
        var local = new Episode { SeriesName = "A Show", ParentIndexNumber = 1, IndexNumber = 3 };
        var index = new LocalOwnershipIndex([remote], _ => [], ["/imported"], _ => local);
        Assert.Same(local, index.Find(remote));

        local.ProviderIds["Tmdb"] = "99";
        Assert.Null(Index([remote], local).Find(remote));
    }

    private static LocalOwnershipIndex Index(ManifestItem[] remotes, params BaseItem[] locals)
        => new(remotes, _ => locals, [], _ => null);

    private static ManifestItem RemoteEpisode(int season, int number)
    {
        var remote = Remote("Tmdb", "42");
        remote.Kind = "Episode";
        remote.ParentIndexNumber = season;
        remote.IndexNumber = number;
        return remote;
    }

    private static ManifestItem Remote(string key, string value)
        => new() { ProviderIds = new Dictionary<string, string> { [key] = value } };

    private static Movie Local(string key, string value)
        => new() { ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [key] = value } };
}
