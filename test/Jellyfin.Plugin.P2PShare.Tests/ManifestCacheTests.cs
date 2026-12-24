using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Manifest;
using Jellyfin.Plugin.P2PShare.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Tests for the persisted peer catalogue.
/// </summary>
/// <remarks>
/// This class previously had no coverage at all, which is where the most severe defect in the
/// plugin lived: keying on the content signature alone meant two peers offering the same file
/// overwrote each other's row. These tests exercise the real store, the real schema and the real
/// SQL rather than a re-declared copy of them.
/// </remarks>
public class ManifestCacheTests : IDisposable
{
    private readonly string _root;
    private readonly StateStore _stateStore;
    private readonly ManifestCache _cache;

    public ManifestCacheTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "mc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _stateStore = new StateStore(TestPluginPaths.Create(_root));
        _cache = new ManifestCache(_stateStore, NullLogger<ManifestCache>.Instance);
    }

    public void Dispose()
    {
        _stateStore.Dispose();
        SqliteConnection.ClearAllPools();

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    /// <summary>
    /// Two peers publishing identical content keep independent rows.
    /// </summary>
    /// <remarks>
    /// The regression this file exists for. The key was the content signature with no peer
    /// identity, so peer B's sync reassigned peer A's row — A's channel then showed zero items and
    /// A's items were fetched from B's server.
    /// </remarks>
    [Fact]
    public async Task TwoPeersSharingContent_KeepSeparateRows()
    {
        var signature = Sig('a');

        await Store("peer-alice", ("itemA", "Alpha Film", signature));
        await Store("peer-bob", ("itemB", "Beta Film", signature));

        var alice = _cache.GetItemsForPeer("peer-alice");
        var bob = _cache.GetItemsForPeer("peer-bob");

        Assert.Single(alice);
        Assert.Single(bob);
        Assert.Equal("Alpha Film", alice[0].Name);
        Assert.Equal("Beta Film", bob[0].Name);
        Assert.Equal("peer-alice", alice[0].PeerServerId);
        Assert.Equal("peer-bob", bob[0].PeerServerId);
    }

    /// <summary>
    /// Re-syncing one peer does not disturb another peer's row.
    /// </summary>
    [Fact]
    public async Task Resync_UpdatesOnlyTheOwningPeer()
    {
        var signature = Sig('b');

        await Store("peer-alice", ("itemA", "Alpha", signature));
        await Store("peer-bob", ("itemB", "Beta", signature));
        await Store("peer-alice", ("itemA2", "Alpha Renamed", signature));

        Assert.Equal("Alpha Renamed", _cache.GetItemsForPeer("peer-alice").Single().Name);
        Assert.Equal("Beta", _cache.GetItemsForPeer("peer-bob").Single().Name);
        Assert.Equal(2, _cache.GetAllItems().Count);
    }

    /// <summary>
    /// A single-key lookup resolves consistently when two peers hold the same signature.
    /// </summary>
    /// <remarks>
    /// The owner decides which server bytes and artwork are fetched from, so the answer must be
    /// deterministic rather than depending on insertion order or SQLite row order.
    /// </remarks>
    [Fact]
    public async Task GetItem_IsDeterministicWhenTwoPeersShareASignature()
    {
        var signature = Sig('c');

        await Store("peer-zulu", ("itemZ", "Zulu Film", signature));
        await Store("peer-alpha", ("itemA", "Alpha Film", signature));

        var first = _cache.GetItem(signature);
        var second = _cache.GetItem(signature);

        Assert.NotNull(first);
        Assert.Equal(first!.PeerServerId, second!.PeerServerId);

        // Deterministic total ordering: the lexicographically first peer wins.
        Assert.Equal("peer-alpha", first.PeerServerId);
    }

    /// <summary>
    /// A peer-scoped lookup returns that peer's item even when another peer shares the signature.
    /// </summary>
    [Fact]
    public async Task GetItemForPeer_DisambiguatesSharedSignatures()
    {
        var signature = Sig('d');

        await Store("peer-alice", ("itemA", "Alpha", signature));
        await Store("peer-bob", ("itemB", "Beta", signature));

        Assert.Equal("Alpha", _cache.GetItemForPeer("peer-alice", signature)!.Name);
        Assert.Equal("Beta", _cache.GetItemForPeer("peer-bob", signature)!.Name);
        Assert.Null(_cache.GetItemForPeer("peer-carol", signature));
    }

    /// <summary>
    /// An item with a malformed id is rejected rather than stored.
    /// </summary>
    /// <remarks>
    /// The id is concatenated into a URL this server fetches with its own stored token, so a
    /// hostile peer must not be able to choose the requested path.
    /// </remarks>
    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("not-a-guid")]
    [InlineData("")]
    public async Task MalformedItemId_IsSkipped(string itemId)
    {
        var document = new ManifestDocument
        {
            ServerId = "peer-alice",
            Items = new List<ManifestItem>
            {
                Item(itemId, "Bad Film", Sig('e')),
                Item(WellFormedItemId, "Good Film", Sig('f'))
            }
        };

        var stored = await _cache.ReplacePeerManifestAsync("peer-alice", document, TestContext.Current.CancellationToken);

        Assert.Equal(1, stored);
        Assert.Single(_cache.GetItemsForPeer("peer-alice"));
        Assert.Equal("Good Film", _cache.GetItemsForPeer("peer-alice")[0].Name);
    }

    /// <summary>
    /// An item with no identity signature is rejected.
    /// </summary>
    /// <remarks>
    /// The signature keys the cache file and the stream URL, so an empty one cannot be stored.
    /// </remarks>
    [Fact]
    public async Task MissingIdentitySignature_IsSkipped()
    {
        var document = new ManifestDocument
        {
            ServerId = "peer-alice",
            Items = new List<ManifestItem> { Item(WellFormedItemId, "No Signature", string.Empty) }
        };

        Assert.Equal(0, await _cache.ReplacePeerManifestAsync("peer-alice", document, TestContext.Current.CancellationToken));
        Assert.Empty(_cache.GetItemsForPeer("peer-alice"));
    }

    /// <summary>
    /// The stored payload round-trips, including metadata Jellyfin needs.
    /// </summary>
    [Fact]
    public async Task StoredPayload_RoundTrips()
    {
        var item = Item(WellFormedItemId, "Round Trip", Sig('1'));
        item.ProductionYear = 1999;
        item.Overview = "A description";
        item.RunTimeTicks = 12345678;
        item.Container = "mp4";
        item.SeriesName = "A Series";
        item.ParentIndexNumber = 2;
        item.IndexNumber = 7;
        item.ProviderIds["Imdb"] = "tt1234567";

        await _cache.ReplacePeerManifestAsync(
            "peer-alice",
            new ManifestDocument { ServerId = "peer-alice", Items = new List<ManifestItem> { item } },
            TestContext.Current.CancellationToken);

        var loaded = _cache.GetItemForPeer("peer-alice", Sig('1'))!.Item;

        Assert.Equal(1999, loaded.ProductionYear);
        Assert.Equal("A description", loaded.Overview);
        Assert.Equal(12345678, loaded.RunTimeTicks);
        Assert.Equal("mp4", loaded.Container);
        Assert.Equal("A Series", loaded.SeriesName);
        Assert.Equal(2, loaded.ParentIndexNumber);
        Assert.Equal(7, loaded.IndexNumber);
        Assert.Equal("tt1234567", loaded.ProviderIds["Imdb"]);
    }

    /// <summary>
    /// The catalogue version changes when the catalogue changes, and is stable when it does not.
    /// </summary>
    /// <remarks>
    /// This backs the channel's <c>DataVersion</c>. A constant value makes Jellyfin serve a stale
    /// item list forever, because ChannelManager hashes it into its on-disk channel cache name.
    /// </remarks>
    [Fact]
    public async Task CatalogueVersion_TracksContent()
    {
        var empty = _cache.GetCatalogueVersion();

        await Store("peer-alice", ("itemA", "Alpha", Sig('2')));
        var afterFirst = _cache.GetCatalogueVersion();
        Assert.NotEqual(empty, afterFirst);

        // Same data, same version: it must not churn on every read.
        Assert.Equal(afterFirst, _cache.GetCatalogueVersion());

        await Store("peer-bob", ("itemB", "Beta", Sig('3')));
        Assert.NotEqual(afterFirst, _cache.GetCatalogueVersion());
    }

    /// <summary>
    /// A stored etag is retrievable, which is what drives 304 change detection.
    /// </summary>
    [Fact]
    public async Task StoredEtag_IsRetrievable()
    {
        Assert.Null(_cache.GetStoredEtag("peer-alice"));

        await Store("peer-alice", ("itemA", "Alpha", Sig('4')));

        Assert.False(string.IsNullOrEmpty(_cache.GetStoredEtag("peer-alice")));
    }

    /// <summary>
    /// An item that disappears from the manifest is retained, not deleted.
    /// </summary>
    /// <remarks>
    /// design-decisions §5.2: a vanished item is stale, not gone, so a completed cache file keeps working
    /// even if the peer never returns.
    /// </remarks>
    [Fact]
    public async Task VanishedItem_IsRetainedAsStale()
    {
        await Store("peer-alice", ("itemA", "Alpha", Sig('5')));
        await Store("peer-alice", ("itemB", "Beta", Sig('6')));

        // Re-sync with only one of the two items.
        await Store("peer-alice", ("itemA", "Alpha", Sig('5')));

        var items = _cache.GetItemsForPeer("peer-alice");
        Assert.Equal(2, items.Count);
        Assert.Contains(items, i => i.CacheKey == Sig('6'));
    }

    private async Task Store(string peerServerId, params (string ItemId, string Name, string Signature)[] entries)
    {
        var document = new ManifestDocument
        {
            ServerId = peerServerId,
            Items = entries
                .Select(e => Item(WellFormedItemId, e.Name, e.Signature))
                .ToList()
        };

        await _cache.ReplacePeerManifestAsync(peerServerId, document, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Builds a manifest item. <paramref name="itemId"/> is the PEER's item id, which is the value
    /// the plugin validates and later interpolates into an upstream URL.
    /// </summary>
    private static ManifestItem Item(string itemId, string name, string signature) => new()
    {
        ItemId = itemId,
        IdentitySignature = signature,
        Name = name,
        Kind = "Movie",
        SizeBytes = 1024
    };

    /// <summary>
    /// A well-formed 32-character hex item id.
    /// </summary>
    private const string WellFormedItemId = "0123456789abcdef0123456789abcdef";

    private static string Sig(char c) => new(c, 64);
}
