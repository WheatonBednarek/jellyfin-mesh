using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Channel;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;
using Jellyfin.Plugin.P2PShare.Native;
using Jellyfin.Plugin.P2PShare.Peers;
using Jellyfin.Plugin.P2PShare.Storage;
using MediaBrowser.Controller.Entities.Movies;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

public sealed class NativeLibraryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mesh-native-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void PosterAvailabilityUsesTheMatchingLevelAndOlderPeerFallback()
    {
        var item = new ManifestItem { PrimaryImageTag = "movie" };
        Assert.True(NativeMetadata.OffersPoster(item, new Movie()));
        Assert.False(NativeMetadata.OffersPoster(item, new MediaBrowser.Controller.Entities.TV.Series()));
        item.PrimaryImageTag = null;
        item.ImageTags["Backdrop"] = "landscape";
        Assert.False(NativeMetadata.OffersPoster(item, new Movie()));
        item.ImageTags["Primary"] = "poster";
        Assert.True(NativeMetadata.OffersPoster(item, new Movie()));
    }

    [Fact]
    public void TargetOnlyTheDedicatedLibraryWithAUsableId()
    {
        var id = Guid.NewGuid();
        var folder = new MediaBrowser.Model.Entities.VirtualFolderInfo
        {
            ItemId = id.ToString("N"),
            Locations = ["/mesh/movies"]
        };
        Assert.Equal(id, NativeLibraries.DedicatedFolder([folder], "/mesh/movies"));
        Assert.Null(NativeLibraries.DedicatedFolder([folder], "/mesh/shows"));
        folder.Locations = ["/mesh/movies", "/media/local"];
        Assert.Null(NativeLibraries.DedicatedFolder([folder], "/mesh/movies"));
        folder.Locations = ["/mesh/movies"];
        folder.ItemId = Guid.Empty.ToString();
        Assert.Null(NativeLibraries.DedicatedFolder([folder], "/mesh/movies"));
        folder.ItemId = "";
        Assert.Null(NativeLibraries.DedicatedFolder([folder], "/mesh/movies"));
    }

    [Fact]
    public void MetadataAndContentUpdatesKeepItemPathAndOnlyChangedArtworkIsRefetched()
    {
        var row = Row();
        var first = Sync(row, row);
        Assert.Equal(1, first.MovieCount);
        var path = Assert.Single(Files("*.strm"));
        var text = File.ReadAllText(path);
        Assert.StartsWith(NativeCatalog.Marker, text);
        Assert.DoesNotContain(row.PeerServerId, text);
        Assert.DoesNotContain("http", text);
        Assert.DoesNotContain("streamToken", text);
        Assert.False(Sync(row).Changed);

        row.Item.Name = "A renamed movie";
        row.CacheKey = new string('b', 64);
        var edit = Sync(row);
        Assert.Empty(edit.RefreshArtwork);
        Assert.Equal(path, Assert.Single(Files("*.strm")));
        Assert.Contains(row.CacheKey, File.ReadAllText(path));
        Assert.Contains(row.Item.Name, File.ReadAllText(Assert.Single(Files("*.nfo"))));

        row.Item.ImageTags["Primary"] = "new-tag";
        Assert.Equal(path, Assert.Single(Sync(row).RefreshArtwork));
        Assert.False(Sync(row).Changed);
    }

    [Fact]
    public void SameNameSeriesAreSeparatedAndSpecialsKeepTheirNumber()
    {
        var a = Row("Episode");
        var b = Row("Episode");
        b.PeerServerId = "second";
        b.CacheKey = new string('b', 64);
        var files = Sync(a, b);
        Assert.Equal(2, files.EpisodeCount);
        Assert.Equal(2, Files("tvshow.nfo").Count());
        Assert.All(Files("*.strm"), path =>
        {
            Assert.StartsWith("S00E01", Path.GetFileName(path));
            Assert.DoesNotContain("untrusted", path);
        });
        Assert.False(Sync(a, b).Changed);
        Sync(b);
        Assert.Single(Files("*.strm"));
        Assert.Single(Files("tvshow.nfo"));
    }

    [Fact]
    public void CleanupLeavesUnmanagedFilesAndAccessibleEmptyRoots()
    {
        Sync(Row(), Episode());
        var custom = Path.ChangeExtension(Files("*.strm").First(), ".txt");
        File.WriteAllText(custom, "preserve");
        var local = Path.ChangeExtension(custom, ".nfo");
        File.WriteAllText(local, "<movie>owned by user</movie>");
        Sync();
        Assert.Empty(Files("*.strm"));
        Assert.Equal("preserve", File.ReadAllText(custom));
        Assert.Equal("<movie>owned by user</movie>", File.ReadAllText(local));
        Assert.Equal(2, Files(".p2pshare-root").Count());
        Assert.False(Sync().Changed);
        Assert.Throws<IOException>(() => Sync(Row(), Episode()));

        static StoredManifestItem Episode()
        {
            var episode = Row("Episode");
            episode.CacheKey = new string('b', 64);
            return episode;
        }
    }

    [Fact]
    public void NeverWritesOrPrunesThroughDirectoryLinks()
    {
        if (OperatingSystem.IsWindows()) return;
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        var other = Path.Combine(outside, "file.strm");
        File.WriteAllText(other, NativeCatalog.Marker + "other");
        Directory.CreateSymbolicLink(Path.Combine(_root, NativeFiles.Movies), outside);
        Assert.Throws<IOException>(() => Sync(Row()));
        Sync();
        Assert.Equal(other, Assert.Single(Directory.GetFiles(outside)));
    }

    [Fact]
    public void UnnumberedEpisodesAndAudioStayInShared()
    {
        var episode = Row("Episode");
        episode.Item.IndexNumber = null;
        Assert.False(NativeCatalog.CanIndex(episode));
        Assert.False(NativeCatalog.CanIndex(Row("Audio")));
        Assert.False(Sync(episode, Row("Audio")).Changed);
    }

    [Fact]
    public void ManagedEntriesNeverHideThemselvesButRealCopiesDo()
    {
        var remote = Row().Item;
        var projected = new Movie { Name = remote.Name, ProductionYear = remote.ProductionYear, Path = "/mesh/a.strm" };
        var local = new Movie { Name = remote.Name, ProductionYear = remote.ProductionYear, Path = "/movies/a.mkv" };
        LocalOwnershipIndex Build(params Movie[] movies) => new([remote], _ => movies, [], _ => null,
            path => path?.StartsWith("/mesh/", StringComparison.Ordinal) == true);
        Assert.Null(Build(projected).Find(remote));
        Assert.Same(local, Build(projected, local).Find(remote));
    }

    [Fact]
    public async Task CurrentSnapshotExcludesWithdrawnTitlesAndKeepsOfflinePeers()
    {
        using var store = new StateStore(TestPluginPaths.Create(_root));
        var cache = new ManifestCache(store, NullLogger<ManifestCache>.Instance);
        var a = new PeerConfig { ServerId = "alice" };
        var b = new PeerConfig { ServerId = "bob" };
        var row = Row();
        var document = new ManifestDocument { Items = [row.Item] };
        var token = TestContext.Current.CancellationToken;
        await cache.ReplacePeerManifestAsync("alice", document, token);
        await cache.ReplacePeerManifestAsync("bob", document, token);
        Assert.Equal("bob", cache.GetPlaybackItem(row.CacheKey, [b, a])!.PeerServerId);
        await cache.MarkUnreachableAsync("bob", "timeout");
        Assert.Single(cache.GetCurrentItems("bob"));
        Assert.Equal("alice", cache.GetPlaybackItem(row.CacheKey, [b, a])!.PeerServerId);
        await cache.MarkReachableAsync("bob");
        Assert.Single(cache.GetCurrentItems("bob"));
        await cache.ReplacePeerManifestAsync("bob", new(), token);
        Assert.Empty(cache.GetCurrentItems("bob"));
        Assert.NotNull(cache.GetItemForPeer("bob", row.CacheKey));
        a.Enabled = false;
        Assert.Null(cache.GetPlaybackItem(row.CacheKey, [a, b]));
        Assert.Equal(0, cache.ChannelOnlyCount("alice"));
        row.Item.Kind = "Audio";
        await cache.ReplacePeerManifestAsync("alice", document, token);
        Assert.Equal(1, cache.ChannelOnlyCount("alice"));
    }

    [Fact]
    public void PlaybackUsesLocalHttpAndRealTrackIndexesWithoutExternalFiles()
    {
        var row = Row();
        row.Item.MediaStreams = [
            new() { Type = "Video", Index = 0, ColorTransfer = "smpte2084", ColorPrimaries = "bt2020" },
            new() { Type = "Subtitle", Index = 5, IsForced = true, IsHearingImpaired = true, Title = "English" },
            new() { Type = "Subtitle", Index = 9, IsExternal = true }
        ];
        var source = PeerChannel.BuildSource(row, "https://local.test/jellyfin", new StreamTokenService());
        Assert.False(source.IsRemote);
        Assert.StartsWith("https://local.test/jellyfin/P2PShare/Stream/", source.Path);
        Assert.Equal(2, source.MediaStreams.Count);
        Assert.Equal("smpte2084", source.MediaStreams[0].ColorTransfer);
        Assert.Equal(5, source.MediaStreams[1].Index);
        Assert.True(source.MediaStreams[1].IsForced);
        Assert.True(source.MediaStreams[1].IsHearingImpaired);
        Assert.Equal("English", source.MediaStreams[1].Title);
    }

    [Fact]
    public void DirectClientsUseTheRequestOriginAndBasePathForSignedSourcesOnly()
    {
        var tokens = new StreamTokenService();
        var filter = new ClientStreamFilter(tokens);
        var request = new DefaultHttpContext().Request;
        request.Scheme = "https";
        request.Host = new HostString("example.test", 8443);
        request.PathBase = "/media";
        var row = Row();
        var source = PeerChannel.BuildSource(row, "http://172.18.0.2:8096/media", tokens);
        var other = PeerChannel.BuildSource(row, "https://other.example", new StreamTokenService());
        var original = other.Path;
        filter.Publish(request, [source, other]);
        Assert.StartsWith("https://example.test:8443/media/P2PShare/Stream/", source.Path);
        Assert.True(tokens.Validate(row.CacheKey, source.Path.Split("streamToken=")[1], out _));
        Assert.Equal(original, other.Path);
    }

    [Theory]
    [InlineData("X-Forwarded-Proto", "https, http", "https")]
    [InlineData("CF-Visitor", "{\"scheme\":\"https\"}", "https")]
    [InlineData("CF-Visitor", "broken", "http")]
    [InlineData("Referer", "https://tv.example/web/", "https")]
    [InlineData("Origin", "https://other.example", "http")]
    [InlineData("X-Forwarded-Host", "other.example", "http")]
    public void ProxyHintsCanOnlyUpgradeTheScheme(string header, string value, string expected)
    {
        var request = new DefaultHttpContext().Request;
        request.Scheme = "http";
        request.Host = new HostString("tv.example");
        request.Headers["X-Forwarded-Proto"] = "http";
        request.Headers[header] = value;
        Assert.Equal(expected, ClientStreamFilter.ClientScheme(request));
        request.Scheme = "https";
        Assert.Equal("https", ClientStreamFilter.ClientScheme(request));
    }

    [Theory]
    [InlineData("https://example.test", "https://example.test/P2PShare/Manifest")]
    [InlineData("https://example.test/media/", "https://example.test/media/P2PShare/Manifest")]
    public void PeerRequestsPreserveServerBasePath(string url, string expected)
    {
        using var client = new PeerClient(new PeerConfig { BaseUrl = url }, new HttpClient());
        Assert.Equal(expected, client.BuildUri("/P2PShare/Manifest").AbsoluteUri);
        Assert.Equal("example.test", client.BuildUri("//other.test/").Host);
    }

    private NativeFiles Sync(params StoredManifestItem[] rows)
    {
        var files = new NativeFiles(_root);
        foreach (var row in rows) files.Add(row);
        files.Prune();
        return files;
    }

    private IEnumerable<string> Files(string pattern) => Directory.EnumerateFiles(_root, pattern, SearchOption.AllDirectories);

    private static StoredManifestItem Row(string kind = "Movie")
    {
        var item = new ManifestItem
        {
            Kind = kind, ItemId = new string('1', 32), IdentitySignature = new string('a', 64),
            Name = "../untrusted/title", ProductionYear = 2021, SeriesName = "../../untrusted/show",
            ParentIndexNumber = 0, IndexNumber = 1, Container = "mp4"
        };
        return new StoredManifestItem
        {
            Kind = kind, PeerServerId = "https://untrusted.test", PeerItemId = item.ItemId,
            CacheKey = item.IdentitySignature, Item = item
        };
    }
}
