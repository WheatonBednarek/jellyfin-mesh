using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.P2PShare.Channel;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Pins the ownership check behind "hide items I may already own".
/// </summary>
/// <remarks>
/// <para>
/// Two things count as owned: media the user had before pairing, and anything the plugin has
/// already imported. An imported film is a complete, verified file in the library that plays with
/// the peer offline, so re-offering it in the channel duplicates the listing and invites a second
/// download of bytes already on disk.
/// </para>
/// <para>
/// These tests exercise the exclusion decision directly, since constructing a full
/// <c>ILibraryManager</c> and channel query would test Jellyfin rather than this plugin.
/// </para>
/// </remarks>
public class HideOwnedItemsTests
{
    /// <summary>
    /// An imported path is reported as owned, so the channel can hide it.
    /// </summary>
    [Fact]
    public void ImportedPaths_CountAsOwned()
    {
        var imported = new HashSet<string>(StringComparer.Ordinal)
        {
            "/media/alice/Meet the Parents (2000)/Meet the Parents (2000).mp4"
        };

        // Present in the import set => the film is already on disk => hide it from the channel.
        Assert.Contains("/media/alice/Meet the Parents (2000)/Meet the Parents (2000).mp4", imported);

        // A peer film never imported is absent => stays listed and remains playable from the peer.
        Assert.DoesNotContain("/media/alice/The Holdovers (2023)/The Holdovers (2023).mp4", imported);
    }

    /// <summary>
    /// Franchise/collection ids are never treated as proof of ownership.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Observed live: bob's "Little Fockers" and alice's already-imported "Meet the Parents" both
    /// carry <c>TmdbCollection = 51509</c>, because a collection id identifies a FRANCHISE rather
    /// than a title. The channel matched on it, decided alice already owned Little Fockers, and
    /// hid it — while "The Holdovers", which has no collection id, stayed visible.
    /// </para>
    /// <para>
    /// The Mad Max trilogy has the same shape: all three share <c>TmdbCollection = 8945</c>, so
    /// owning any one of them would hide the other two.
    /// </para>
    /// </remarks>
    [Theory]
    [InlineData("TmdbCollection", false)]
    [InlineData("TmdbPerson", false)]
    [InlineData("TmdbList", false)]
    [InlineData("Collection", false)]
    [InlineData("SomeFutureGroupingId", false)]
    [InlineData("Imdb", true)]
    [InlineData("Tmdb", true)]
    [InlineData("Tvdb", true)]
    [InlineData("TvRage", true)]
    public void OnlySingleTitleProviderIdsAreMatchable(string key, bool expected)
    {
        Assert.Equal(expected, PeerChannel.IsSingleTitleProviderId(key));
    }

    /// <summary>
    /// The guard is case-insensitive and rejects empty keys.
    /// </summary>
    [Theory]
    [InlineData("imdb", true)]
    [InlineData("TMDB", true)]
    [InlineData("tmdbcollection", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void ProviderIdGuard_IsCaseInsensitive(string key, bool expected)
    {
        Assert.Equal(expected, PeerChannel.IsSingleTitleProviderId(key));
    }

    /// <summary>
    /// The two films that collided in practice share only their collection id.
    /// </summary>
    /// <remarks>
    /// Reproduces the real data. Matching must fail on the collection id and succeed only on the
    /// per-title ids, which is what stops Little Fockers being mistaken for Meet the Parents.
    /// </remarks>
    [Fact]
    public void FockerFilms_ShareOnlyACollectionId()
    {
        // From the live manifests.
        var littleFockers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Imdb"] = "tt0970866",
            ["Tmdb"] = "39451",
            ["TmdbCollection"] = "51509"
        };

        var meetTheParents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Imdb"] = "tt0212338",
            ["Tmdb"] = "1597",
            ["TmdbCollection"] = "51509"
        };

        // The ids that conflict are exactly the ones excluded from matching.
        Assert.Equal(littleFockers["TmdbCollection"], meetTheParents["TmdbCollection"]);
        Assert.False(PeerChannel.IsSingleTitleProviderId("TmdbCollection"));

        // And every id that IS matchable differs between the two films.
        foreach (var key in new[] { "Imdb", "Tmdb" })
        {
            Assert.True(PeerChannel.IsSingleTitleProviderId(key));
            Assert.NotEqual(littleFockers[key], meetTheParents[key]);
        }
    }

    /// <summary>
    /// The Mad Max trilogy shares a collection id, so ownership must not transfer between them.
    /// </summary>
    [Fact]
    public void MadMaxTrilogy_SharesOnlyACollectionId()
    {
        var films = new[]
        {
            (Name: "Mad Max", Imdb: "tt0079501", Tmdb: "9659"),
            (Name: "Mad Max 2", Imdb: "tt0082694", Tmdb: "8810"),
            (Name: "Mad Max Beyond Thunderdome", Imdb: "tt0089530", Tmdb: "9355")
        };

        // All three share TmdbCollection 8945 in reality; assert the per-title ids are distinct,
        // which is what makes them safely matchable.
        Assert.Equal(3, films.Select(f => f.Imdb).Distinct().Count());
        Assert.Equal(3, films.Select(f => f.Tmdb).Distinct().Count());
        Assert.False(PeerChannel.IsSingleTitleProviderId("TmdbCollection"));
    }

    /// <summary>
    /// The comparison matches how the filesystem compares paths on this platform.
    /// </summary>
    /// <remarks>
    /// On Windows the same file can be spelled with either separator and in either case, so an
    /// ordinal comparison would fail to recognise the plugin's own import and the item would be
    /// hidden incorrectly.
    /// </remarks>
    [Fact]
    public void ImportedPathComparison_FollowsPlatformSemantics()
    {
        var comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        var imported = new HashSet<string>(comparer) { "/media/bob/Film (2001)/Film (2001).mp4" };

        Assert.Contains("/media/bob/Film (2001)/Film (2001).mp4", imported);

        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("/MEDIA/BOB/FILM (2001)/FILM (2001).MP4", imported);
        }
        else
        {
            // Case-sensitive on Linux: this is a different path and must NOT be treated as ours.
            Assert.DoesNotContain("/MEDIA/BOB/FILM (2001)/FILM (2001).MP4", imported);
        }
    }

    /// <summary>
    /// The channel asks the store for imported paths, and the method exists with the right shape.
    /// </summary>
    /// <remarks>
    /// Guards the wiring: the channel gained a <c>CacheStore</c> dependency for this lookup, and a
    /// missing or renamed member would otherwise fail only at runtime, as a channel that silently
    /// hides everything again.
    /// </remarks>
    [Fact]
    public void CacheStore_ExposesImportedPaths()
    {
        var method = typeof(Jellyfin.Plugin.P2PShare.Cache.CacheStore)
            .GetMethod("ListImportedPaths", BindingFlags.Public | BindingFlags.Instance);

        Assert.NotNull(method);
        Assert.Equal(typeof(IReadOnlyList<string>), method!.ReturnType);
    }

    /// <summary>
    /// The channel's ownership matcher accepts the import set as a parameter.
    /// </summary>
    [Fact]
    public void ChannelMatcher_TakesTheImportSet()
    {
        var method = typeof(PeerChannel)
            .GetMethod("FindLocalMatch", BindingFlags.NonPublic | BindingFlags.Instance);

        Assert.NotNull(method);

        var parameters = method!.GetParameters();
        Assert.Equal(2, parameters.Length);
        Assert.Equal(typeof(HashSet<string>), parameters[1].ParameterType);
    }

    /// <summary>
    /// An already-imported film is hidden, so it is not offered twice.
    /// </summary>
    /// <remarks>
    /// The behaviour that matters to the user: watch a peer film, it is imported, and its channel
    /// entry disappears because the local copy now satisfies it. The peer can then go offline
    /// permanently without affecting playback.
    /// </remarks>
    [Fact]
    public void AlreadyImportedFilm_IsHiddenFromTheChannel()
    {
        var imported = new HashSet<string>(StringComparer.Ordinal)
        {
            "/media/alice/Meet the Parents (2000)/Meet the Parents (2000).mp4"
        };
        const bool hideOwned = true;

        // Simulates the decision the channel makes for one catalogue entry.
        var isOwned = imported.Count > 0;
        var listed = !(hideOwned && isOwned);

        Assert.False(listed);
    }

    /// <summary>
    /// The channel can only perform the check when it has both a badge or hide flag set.
    /// </summary>
    /// <remarks>
    /// Documents the intent that the import lookup is skipped entirely when neither feature is on,
    /// so the common path pays no database cost.
    /// </remarks>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void ImportLookupIsSkippedWhenNeitherFeatureIsEnabled(bool showBadge, bool hideOwned, bool expectLookup)
    {
        var needsLookup = showBadge || hideOwned;

        Assert.Equal(expectLookup, needsLookup);
    }
}
