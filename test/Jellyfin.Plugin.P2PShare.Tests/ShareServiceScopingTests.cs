using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;
using Jellyfin.Plugin.P2PShare.Peers;
using Jellyfin.Plugin.P2PShare.Storage;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Pins that a manifest is scoped to the requesting peer's own library grant, and that a normal
/// item carries its primary image tag.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ShareService"/> had no coverage at all before this file, which is how both defects
/// here survived review. The scoping bug is a disclosure: a peer account granted only library A
/// was handed manifest entries — names, paths, provider ids, artwork tags — for the server's other
/// shared libraries. File bytes were never at risk (the blob route re-checks the grant), so
/// nothing failed loudly; the manifest simply told that account what it should not know.
/// </para>
/// <para>
/// The image-tag bug is the mirror problem: an assignment that was nested one block too deep ran
/// for almost no item, so consumers reading the convenience mirror saw no artwork on anything that
/// already had a bitrate — which is nearly everything.
/// </para>
/// <para>
/// These tests drive the real <see cref="ShareService"/>, real entities and a real
/// <see cref="StateStore"/> rather than re-implementing its filtering. The Jellyfin interfaces it
/// depends on are faked by hand: no mocking library is referenced by this project, and the surface
/// actually used is small (two library-manager members, one media-source member, one image-tagger).
/// </para>
/// </remarks>
public class ShareServiceScopingTests : IDisposable
{
    private readonly string _root;

    public ShareServiceScopingTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ss-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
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

    // ------------------------------------------------------------------ fix 4: grant scoping

    /// <summary>
    /// A peer granted one of two shared libraries sees only that library's items.
    /// </summary>
    /// <remarks>
    /// The reported defect. The manifest was built from <c>Share.LibraryIds</c> alone, so B's
    /// items were disclosed to an account that was never granted B.
    /// </remarks>
    [Fact]
    public async Task Manifest_IsScopedToTheGrantedLibrary()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        var service = BuildService(new[]
        {
            Library(a, "A Film"),
            Library(b, "B Film")
        });

        var document = await service.BuildAsync(Configuration(a, b), new[] { a }, CancellationToken.None);

        var item = Assert.Single(document.Items);
        Assert.Equal("A Film", item.Name);
    }

    /// <summary>
    /// A peer granted both shared libraries sees both.
    /// </summary>
    /// <remarks>
    /// Guards the opposite failure: scoping must not silently drop libraries the account really
    /// was granted.
    /// </remarks>
    [Fact]
    public async Task Manifest_IncludesEveryLibraryGrantedAndShared()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        var service = BuildService(new[]
        {
            Library(a, "A Film"),
            Library(b, "B Film")
        });

        var document = await service.BuildAsync(Configuration(a, b), new[] { a, b }, CancellationToken.None);

        Assert.Equal(2, document.Items.Count);
        Assert.Contains(document.Items, i => i.Name == "A Film");
        Assert.Contains(document.Items, i => i.Name == "B Film");
    }

    /// <summary>
    /// A null grant keeps the historical account-agnostic behaviour.
    /// </summary>
    /// <remarks>
    /// The two-argument overload — and therefore every caller that predates the account-aware
    /// path — must be unchanged. Null means "no account was named", not "this account may see
    /// nothing".
    /// </remarks>
    [Fact]
    public async Task Manifest_WithNullGrant_ContainsEverySharedLibrary()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        var service = BuildService(new[]
        {
            Library(a, "A Film"),
            Library(b, "B Film")
        });

        var document = await service.BuildAsync(Configuration(a, b), CancellationToken.None);

        Assert.Equal(2, document.Items.Count);
    }

    /// <summary>
    /// A null grant via the account-aware overload also advertises everything shared.
    /// </summary>
    [Fact]
    public async Task Manifest_WithExplicitNullGrant_ContainsEverySharedLibrary()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        var service = BuildService(new[]
        {
            Library(a, "A Film"),
            Library(b, "B Film")
        });

        var document = await service.BuildAsync(Configuration(a, b), null, CancellationToken.None);

        Assert.Equal(2, document.Items.Count);
    }

    /// <summary>
    /// An account granted nothing receives an empty manifest, not everything.
    /// </summary>
    /// <remarks>
    /// The fail-closed case. An empty grant must never be treated as an absent one: doing so would
    /// hand the widest possible answer to the account with the narrowest possible rights.
    /// </remarks>
    [Fact]
    public async Task Manifest_WithEmptyGrant_IsEmpty()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        var service = BuildService(new[]
        {
            Library(a, "A Film"),
            Library(b, "B Film")
        });

        var document = await service.BuildAsync(Configuration(a, b), Array.Empty<Guid>(), CancellationToken.None);

        Assert.Empty(document.Items);
    }

    /// <summary>
    /// A granted library that this server does not share is never disclosed.
    /// </summary>
    /// <remarks>
    /// The intersection, not the grant, decides. Honouring C here would turn "an account lists an
    /// id" into "an unshared library becomes visible", which is the widening direction.
    /// </remarks>
    [Fact]
    public async Task Manifest_WithUnsharedGrantedLibrary_IsEmpty()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();

        var service = BuildService(new[]
        {
            Library(a, "A Film"),
            Library(b, "B Film"),
            Library(c, "C Film — not shared")
        });

        var document = await service.BuildAsync(Configuration(a, b), new[] { c }, CancellationToken.None);

        Assert.Empty(document.Items);
    }

    /// <summary>
    /// An extra unshared grant cannot widen the result beyond the shared set.
    /// </summary>
    /// <remarks>
    /// A mixed grant is where a union-shaped implementation would look almost right: A is
    /// legitimately shared, so the manifest is non-empty and the leak of C is easy to miss.
    /// </remarks>
    [Fact]
    public async Task Manifest_NeverWidensBeyondTheSharedSet()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();

        var service = BuildService(new[]
        {
            Library(a, "A Film"),
            Library(b, "B Film"),
            Library(c, "C Film — not shared")
        });

        var document = await service.BuildAsync(Configuration(a, b), new[] { a, c }, CancellationToken.None);

        var item = Assert.Single(document.Items);
        Assert.Equal("A Film", item.Name);
    }

    /// <summary>
    /// The intersection helper keeps the configured order and never grows the set.
    /// </summary>
    /// <remarks>
    /// Tested directly as well as through the manifest: the order of the shared list is the
    /// manifest's order, and a grant comes from an unordered Jellyfin preference, so returning
    /// the grant's order would make the manifest — and therefore its ETag — jitter between calls
    /// for the same account.
    /// </remarks>
    [Fact]
    public void ResolveSharedLibraries_IntersectsAndPreservesConfiguredOrder()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();

        var configuration = Configuration(b, a, c);

        var scoped = ShareService.ResolveSharedLibraries(configuration, new[] { c, a });

        Assert.Equal(new[] { a, c }, scoped);
    }

    /// <summary>
    /// A null grant resolves to exactly the configured shared libraries.
    /// </summary>
    [Fact]
    public void ResolveSharedLibraries_WithNullGrant_ReturnsTheSharedList()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        var configuration = Configuration(a, b);

        Assert.Equal(new[] { a, b }, ShareService.ResolveSharedLibraries(configuration, null));
    }

    // ------------------------------------------------------------- fix 1: primary image tag

    /// <summary>
    /// An item that already has a non-zero bitrate still gets its primary image tag.
    /// </summary>
    /// <remarks>
    /// The reported defect, and the exact shape that hid it: <c>TotalBitrate</c> is set, so the
    /// bitrate fallback block that (wrongly) contained the assignment never ran, and
    /// <c>PrimaryImageTag</c> stayed null even though <c>ImageTags["Primary"]</c> was populated.
    /// </remarks>
    [Fact]
    public async Task ManifestItem_WithPreexistingBitrate_StillGetsThePrimaryImageTag()
    {
        var a = Guid.NewGuid();
        var video = Item("A Film", Path.Combine(_root, "a", "A Film.mkv"));
        video.TotalBitrate = 8_000_000;
        video.ImageInfos = new[] { PrimaryImage() };

        var service = BuildService(new[] { Library(a, video, tag: "primary-tag-123") });

        var document = await service.BuildAsync(Configuration(a), null, CancellationToken.None);

        var item = Assert.Single(document.Items);

        // The bitrate was already present, which is what used to skip the assignment.
        Assert.Equal(8_000_000, item.Bitrate);
        Assert.Equal("primary-tag-123", item.ImageTags["Primary"]);
        Assert.Equal("primary-tag-123", item.PrimaryImageTag);
    }

    /// <summary>
    /// Moving the assignment must not change the bitrate logic it was extracted from.
    /// </summary>
    /// <remarks>
    /// An item with no bitrate anywhere still takes the size/duration fallback, and now also gets
    /// its image tag. Asserting both in one place pins that the extraction did not disturb the
    /// path it came out of.
    /// </remarks>
    [Fact]
    public async Task ManifestItem_WithoutBitrate_UsesTheFallbackAndStillGetsTheImageTag()
    {
        var a = Guid.NewGuid();
        var video = Item("A Film", Path.Combine(_root, "a", "A Film.mkv"));
        video.TotalBitrate = null;
        video.RunTimeTicks = TimeSpan.FromSeconds(10).Ticks;
        video.ImageInfos = new[] { PrimaryImage() };

        var service = BuildService(new[] { Library(a, video, tag: "primary-tag-456") });

        var document = await service.BuildAsync(Configuration(a), null, CancellationToken.None);

        var item = Assert.Single(document.Items);

        // 1 MB over 10 s => 800 kbps, derived rather than absent (never 40 Mbps by accident).
        Assert.Equal(800_000, item.Bitrate);
        Assert.Equal("primary-tag-456", item.PrimaryImageTag);
    }

    /// <summary>
    /// An item with no primary artwork gets no primary image tag.
    /// </summary>
    /// <remarks>
    /// The mirror of the fix: running unconditionally must not mean inventing a tag for an item
    /// that has no image.
    /// </remarks>
    [Fact]
    public async Task ManifestItem_WithoutPrimaryArtwork_HasNoImageTag()
    {
        var a = Guid.NewGuid();
        var video = Item("A Film", Path.Combine(_root, "a", "A Film.mkv"));
        video.TotalBitrate = 8_000_000;
        video.ImageInfos = Array.Empty<ItemImageInfo>();

        var service = BuildService(new[] { Library(a, video) });

        var document = await service.BuildAsync(Configuration(a), null, CancellationToken.None);

        var item = Assert.Single(document.Items);
        Assert.Empty(item.ImageTags);
        Assert.Null(item.PrimaryImageTag);
    }

    // ------------------------------------------------- grant resolution via PeerAccessValidator

    /// <summary>
    /// The grant a peer route passes on is the same one the validator authorizes against.
    /// </summary>
    /// <remarks>
    /// The controller resolves the account's folders through <see cref="PeerAccessValidator"/>
    /// rather than re-reading the preference itself. Reading it in one place is what keeps the
    /// authorization check and the manifest scope from drifting apart.
    /// </remarks>
    [Fact]
    public void GrantedLibraryIds_AreReadFromTheUserPreference()
    {
        var granted = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var user = new Jellyfin.Database.Implementations.Entities.User("peer-a", "auth", "reset");
        user.Id = Guid.NewGuid();
        user.SetPreference(Jellyfin.Database.Implementations.Enums.PreferenceKind.EnabledFolders, granted);

        var read = PeerAccessValidator.GetGrantedLibraryIds(user);

        Assert.Equal(granted, read);
    }

    /// <summary>
    /// An account with no folders granted reads back empty, not null.
    /// </summary>
    /// <remarks>
    /// The route turns this into an empty manifest. Returning null would invite a caller to
    /// coalesce it into the "all shared libraries" default.
    /// </remarks>
    [Fact]
    public void GrantedLibraryIds_ForUngrantedUser_AreEmpty()
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("peer-a", "auth", "reset");
        user.Id = Guid.NewGuid();

        Assert.Empty(PeerAccessValidator.GetGrantedLibraryIds(user));
    }

    /// <summary>Missing files must not shift names or sizes across batch boundaries.</summary>
    [Fact]
    public async Task Manifest_PreservesOrderAcrossFileBatchesAndSkipsMissingFiles()
    {
        var id = Guid.NewGuid();
        var fixture = Library(id, "Seed");
        var children = new List<BaseItem>();
        for (int i = 0; i < 135; i++)
        {
            var video = Item($"Video-{i}", Path.Combine(_root, $"{i}.mkv"));
            children.Add(video);
            if (i != 127)
            {
                File.WriteAllBytes(video.Path, new byte[i + 1]);
            }
        }

        typeof(Folder).GetProperty(nameof(Folder.Children))!.SetValue(fixture.Folder, children);
        var service = BuildService(new[] { fixture });
        var doc = await service.BuildAsync(Configuration(id), new[] { id }, CancellationToken.None);
        var expected = fixture.Folder.GetRecursiveChildren().Where(c => File.Exists(c.Path)).ToList();
        Assert.Equal(134, doc.Items.Count);
        Assert.Equal(expected.Select(c => c.Name), doc.Items.Select(i => i.Name));
        Assert.Equal(expected.Select(c => new FileInfo(c.Path).Length), doc.Items.Select(i => i.SizeBytes));
    }

    // ------------------------------------------------------------------------------ fixtures

    /// <summary>
    /// Builds a configuration sharing the given libraries.
    /// </summary>
    private static PluginConfiguration Configuration(params Guid[] sharedLibraryIds)
    {
        var configuration = new PluginConfiguration();
        configuration.Share.Enabled = true;
        configuration.Share.LibraryIds.AddRange(sharedLibraryIds);
        return configuration;
    }

    /// <summary>
    /// Creates a library folder holding one file-backed child, and writes the file.
    /// </summary>
    /// <param name="libraryId">The collection folder id.</param>
    /// <param name="name">The item name.</param>
    /// <param name="tag">An image tag to advertise, or null for no artwork.</param>
    /// <returns>The collection folder.</returns>
    /// <remarks>
    /// A real file is required: <c>ReadFileInfo</c> skips any item whose path does not exist,
    /// which is deliberate (the manifest only advertises bytes we can actually serve) and would
    /// otherwise make every scoping assertion below vacuous. The folder's <c>Children</c> is set
    /// directly because <c>AddChild</c> needs a wired-up library manager that a unit test has no
    /// reason to build.
    /// </remarks>
    private LibraryFixture Library(Guid libraryId, string name, string? tag = null)
        => Library(libraryId, Item(name, Path.Combine(_root, name + ".mkv")), tag);

    private LibraryFixture Library(Guid libraryId, Video video, string? tag = null)
    {
        var directory = Path.GetDirectoryName(video.Path)!;
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(video.Path, new byte[1_000_000]);

        var folder = new Folder
        {
            Id = libraryId,
            Name = "Library " + libraryId.ToString("N")[..8],
            Path = directory
        };

        typeof(Folder).GetProperty(nameof(Folder.Children))!.SetValue(folder, new List<BaseItem> { video });

        return new LibraryFixture(folder, tag);
    }

    private static Video Item(string name, string path) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Path = path
    };

    private static ItemImageInfo PrimaryImage() => new()
    {
        Type = ImageType.Primary,
        Path = "/art/primary.jpg",
        DateModified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    };

    private ShareService BuildService(IEnumerable<LibraryFixture> libraries)
    {
        var fixtures = libraries.ToList();
        var stateStore = new StateStore(TestPluginPaths.Create(_root));

        return new ShareService(
            new FakeLibraryManager(fixtures),
            new FakeMediaSourceManager(),
            new FakeImageProcessor(fixtures),
            NullLogger<ShareService>.Instance,
            stateStore);
    }

    /// <summary>
    /// A library folder and the image tag its items should report.
    /// </summary>
    private sealed record LibraryFixture(Folder Folder, string? Tag);

    private sealed class FakeLibraryManager : MediaBrowser.Controller.Library.ILibraryManager
    {
        private readonly System.Collections.Generic.Dictionary<Guid, Folder> _folders;

        /// <summary>
        /// Builds the fake over the libraries under test.
        /// </summary>
        /// <param name="libraries">The library folders to expose.</param>
        public FakeLibraryManager(System.Collections.Generic.IEnumerable<LibraryFixture> libraries)
            => _folders = libraries.ToDictionary(l => l.Folder.Id, l => l.Folder);

        /// <summary>
        /// Resolves a library folder, which is how the manifest walks the shared set.
        /// </summary>
        /// <param name="id">The library id.</param>
        /// <returns>The folder, or null when it is not one of ours.</returns>
        public BaseItem? GetItemById(Guid id)
            => _folders.TryGetValue(id, out var folder) ? folder : null;

        /// <summary>
        /// Reports no credits. Cast plays no part in scoping or image tags.
        /// </summary>
        /// <param name="item">The item.</param>
        /// <returns>An empty list.</returns>
        public System.Collections.Generic.IReadOnlyList<PersonInfo> GetPeople(BaseItem item)
            => Array.Empty<PersonInfo>();

        public void AddMediaPath(string virtualFolderName, MediaBrowser.Model.Configuration.MediaPathInfo mediaPath) => throw new System.NotSupportedException();
        public void AddParts(IEnumerable<MediaBrowser.Controller.Resolvers.IResolverIgnoreRule> rules, IEnumerable<MediaBrowser.Controller.Resolvers.IItemResolver> resolvers, IEnumerable<MediaBrowser.Controller.Library.IIntroProvider> introProviders, IEnumerable<MediaBrowser.Controller.Sorting.IBaseItemComparer> itemComparers, IEnumerable<MediaBrowser.Controller.Library.ILibraryPostScanTask> postScanTasks) => throw new System.NotSupportedException();
        public System.Threading.Tasks.Task AddVirtualFolder(string name, MediaBrowser.Model.Entities.CollectionTypeOptions? collectionType, MediaBrowser.Model.Configuration.LibraryOptions options, bool refreshLibrary) => throw new System.NotSupportedException();
        public void ClearIgnoreRuleCache() => throw new System.NotSupportedException();
        public void ConfigureUserAccess(MediaBrowser.Controller.Entities.InternalItemsQuery query, Jellyfin.Database.Implementations.Entities.User user) => throw new System.NotSupportedException();
        public Task<MediaBrowser.Controller.Entities.ItemImageInfo> ConvertImageToLocal(MediaBrowser.Controller.Entities.BaseItem item, MediaBrowser.Controller.Entities.ItemImageInfo image, int imageIndex, bool removeOnFailure) => throw new System.NotSupportedException();
        public void CreateItem(MediaBrowser.Controller.Entities.BaseItem item, MediaBrowser.Controller.Entities.BaseItem? parent) => throw new System.NotSupportedException();
        public void CreateItems(IReadOnlyList<MediaBrowser.Controller.Entities.BaseItem> items, MediaBrowser.Controller.Entities.BaseItem? parent, System.Threading.CancellationToken cancellationToken) => throw new System.NotSupportedException();
        public void CreateShortcut(string virtualFolderPath, MediaBrowser.Model.Configuration.MediaPathInfo pathInfo) => throw new System.NotSupportedException();
        public void DeleteItem(MediaBrowser.Controller.Entities.BaseItem item, MediaBrowser.Controller.Library.DeleteOptions options) => throw new System.NotSupportedException();
        public void DeleteItem(MediaBrowser.Controller.Entities.BaseItem item, MediaBrowser.Controller.Library.DeleteOptions options, bool notifyParentItem) => throw new System.NotSupportedException();
        public void DeleteItem(MediaBrowser.Controller.Entities.BaseItem item, MediaBrowser.Controller.Library.DeleteOptions options, MediaBrowser.Controller.Entities.BaseItem parent, bool notifyParentItem) => throw new System.NotSupportedException();
        public void DeleteItemsUnsafeFast(IReadOnlyCollection<MediaBrowser.Controller.Entities.BaseItem> items, bool deleteSourceFiles) => throw new System.NotSupportedException();
        public int DeleteOrphanedCredits() => throw new System.NotSupportedException();
        public bool FillMissingEpisodeNumbersFromPath(MediaBrowser.Controller.Entities.TV.Episode episode, bool forceRefresh) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.BaseItem? FindByPath(string path, bool? isFolder) => throw new System.NotSupportedException();
        public System.Collections.Generic.IEnumerable<MediaBrowser.Controller.Entities.BaseItem> FindExtras(MediaBrowser.Controller.Entities.BaseItem owner, IReadOnlyList<MediaBrowser.Model.IO.FileSystemMetadata> fileSystemChildren, MediaBrowser.Controller.Providers.IDirectoryService directoryService) => throw new System.NotSupportedException();
        public MediaBrowser.Model.Querying.QueryResult<(MediaBrowser.Controller.Entities.BaseItem Item, MediaBrowser.Model.Dto.ItemCounts ItemCounts)> GetAlbumArtists(MediaBrowser.Controller.Entities.InternalItemsQuery query) => throw new System.NotSupportedException();
        public MediaBrowser.Model.Querying.QueryResult<(MediaBrowser.Controller.Entities.BaseItem Item, MediaBrowser.Model.Dto.ItemCounts ItemCounts)> GetAllArtists(MediaBrowser.Controller.Entities.InternalItemsQuery query) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.Audio.MusicArtist GetArtist(string name) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.Audio.MusicArtist GetArtist(string name, MediaBrowser.Controller.Dto.DtoOptions options) => throw new System.NotSupportedException();
        public MediaBrowser.Model.Querying.QueryResult<(MediaBrowser.Controller.Entities.BaseItem Item, MediaBrowser.Model.Dto.ItemCounts ItemCounts)> GetArtists(MediaBrowser.Controller.Entities.InternalItemsQuery query) => throw new System.NotSupportedException();
        public System.Collections.Generic.IReadOnlyDictionary<string, MediaBrowser.Controller.Entities.Audio.MusicArtist[]> GetArtists(IReadOnlyList<string> names) => throw new System.NotSupportedException();
        public System.Collections.Generic.Dictionary<System.Guid, int> GetChildCountBatch(IReadOnlyList<System.Guid> parentIds, Jellyfin.Database.Implementations.Entities.User? user) => throw new System.NotSupportedException();
        public System.Collections.Generic.List<MediaBrowser.Controller.Entities.Folder> GetCollectionFolders(MediaBrowser.Controller.Entities.BaseItem item) => throw new System.NotSupportedException();
        public System.Collections.Generic.List<MediaBrowser.Controller.Entities.Folder> GetCollectionFolders(MediaBrowser.Controller.Entities.BaseItem item, IEnumerable<MediaBrowser.Controller.Entities.Folder> allUserRootChildren) => throw new System.NotSupportedException();
        public Jellyfin.Data.Enums.CollectionType? GetConfiguredContentType(MediaBrowser.Controller.Entities.BaseItem item) => throw new System.NotSupportedException();
        public Jellyfin.Data.Enums.CollectionType? GetConfiguredContentType(string path) => throw new System.NotSupportedException();
        public Jellyfin.Data.Enums.CollectionType? GetContentType(MediaBrowser.Controller.Entities.BaseItem item) => throw new System.NotSupportedException();
        public int GetCount(MediaBrowser.Controller.Entities.InternalItemsQuery query) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.Genre GetGenre(string name) => throw new System.NotSupportedException();
        public System.Guid GetGenreId(string name) => throw new System.NotSupportedException();
        public MediaBrowser.Model.Querying.QueryResult<(MediaBrowser.Controller.Entities.BaseItem Item, MediaBrowser.Model.Dto.ItemCounts ItemCounts)> GetGenres(MediaBrowser.Controller.Entities.InternalItemsQuery query) => throw new System.NotSupportedException();
        public Jellyfin.Data.Enums.CollectionType? GetInheritedContentType(MediaBrowser.Controller.Entities.BaseItem item) => throw new System.NotSupportedException();
        public Task<IEnumerable<MediaBrowser.Controller.Entities.Video>> GetIntros(MediaBrowser.Controller.Entities.BaseItem item, Jellyfin.Database.Implementations.Entities.User user) => throw new System.NotSupportedException();
        /// <summary>
        /// The parameterless generic lookup. The manifest resolves folders through the plain
        /// <see cref="BaseItem"/> overload; this exists only to satisfy the interface.
        /// </summary>
        /// <typeparam name="T">The expected item type.</typeparam>
        /// <param name="id">The item id.</param>
        /// <returns>Nothing; never used by the manifest.</returns>
        public T GetItemById<T>(System.Guid id) where T : MediaBrowser.Controller.Entities.BaseItem => throw new NotSupportedException();

        public T GetItemById<T>(System.Guid id, System.Guid userId) where T : MediaBrowser.Controller.Entities.BaseItem => throw new System.NotSupportedException();
        public T GetItemById<T>(System.Guid id, Jellyfin.Database.Implementations.Entities.User? user) where T : MediaBrowser.Controller.Entities.BaseItem => throw new System.NotSupportedException();
        public MediaBrowser.Model.Dto.ItemCounts GetItemCounts(MediaBrowser.Controller.Entities.InternalItemsQuery query) => throw new System.NotSupportedException();
        public MediaBrowser.Model.Dto.ItemCounts GetItemCountsForNameItem(Jellyfin.Data.Enums.BaseItemKind kind, System.Guid id, Jellyfin.Data.Enums.BaseItemKind[] relatedItemKinds, Jellyfin.Database.Implementations.Entities.User? user) => throw new System.NotSupportedException();
        public System.Collections.Generic.Dictionary<System.Guid, MediaBrowser.Model.Dto.ItemCounts> GetItemCountsForNameItems(Jellyfin.Data.Enums.BaseItemKind kind, IReadOnlyList<System.Guid> ids, Jellyfin.Data.Enums.BaseItemKind[] relatedItemKinds, Jellyfin.Database.Implementations.Entities.User? user) => throw new System.NotSupportedException();
        public System.Collections.Generic.IReadOnlyList<System.Guid> GetItemIds(MediaBrowser.Controller.Entities.InternalItemsQuery query) => throw new System.NotSupportedException();
        public System.Collections.Generic.IReadOnlySet<System.Guid> GetItemIdsWithAlternateVersions(IReadOnlyList<System.Guid> itemIds) => throw new System.NotSupportedException();
        public System.Collections.Generic.IReadOnlyList<MediaBrowser.Controller.Entities.BaseItem> GetItemList(MediaBrowser.Controller.Entities.InternalItemsQuery query) => throw new System.NotSupportedException();
        public System.Collections.Generic.IReadOnlyList<MediaBrowser.Controller.Entities.BaseItem> GetItemList(MediaBrowser.Controller.Entities.InternalItemsQuery query, bool allowExternalContent) => throw new System.NotSupportedException();
        public System.Collections.Generic.IReadOnlyList<MediaBrowser.Controller.Entities.BaseItem> GetItemList(MediaBrowser.Controller.Entities.InternalItemsQuery query, List<MediaBrowser.Controller.Entities.BaseItem> parents) => throw new System.NotSupportedException();
        public MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Controller.Entities.BaseItem> GetItemsResult(MediaBrowser.Controller.Entities.InternalItemsQuery query) => throw new System.NotSupportedException();
        public System.Collections.Generic.IReadOnlyList<MediaBrowser.Controller.Entities.BaseItem> GetLatestItemList(MediaBrowser.Controller.Entities.InternalItemsQuery query, IReadOnlyList<MediaBrowser.Controller.Entities.BaseItem> parents, Jellyfin.Data.Enums.CollectionType collectionType) => throw new System.NotSupportedException();
        public MediaBrowser.Model.Configuration.LibraryOptions GetLibraryOptions(MediaBrowser.Controller.Entities.BaseItem item) => throw new System.NotSupportedException();
        public System.Collections.Generic.IEnumerable<MediaBrowser.Controller.Entities.Video> GetLinkedAlternateVersions(MediaBrowser.Controller.Entities.Video video) => throw new System.NotSupportedException();
        public System.Collections.Generic.IEnumerable<System.Guid> GetLocalAlternateVersionIds(MediaBrowser.Controller.Entities.Video video) => throw new System.NotSupportedException();
        public System.Collections.Generic.IReadOnlyList<string> GetMediaStreamLanguages(MediaBrowser.Model.Entities.MediaStreamType mediaStreamType) => throw new System.NotSupportedException();
        public System.Collections.Generic.IReadOnlyList<string> GetMediaStreamLanguages(MediaBrowser.Model.Entities.MediaStreamType mediaStreamType, MediaBrowser.Controller.Entities.InternalItemsQuery query) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.Audio.MusicGenre GetMusicGenre(string name) => throw new System.NotSupportedException();
        public System.Guid GetMusicGenreId(string name) => throw new System.NotSupportedException();
        public MediaBrowser.Model.Querying.QueryResult<(MediaBrowser.Controller.Entities.BaseItem Item, MediaBrowser.Model.Dto.ItemCounts ItemCounts)> GetMusicGenres(MediaBrowser.Controller.Entities.InternalItemsQuery query) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.UserView GetNamedView(string name, Jellyfin.Data.Enums.CollectionType viewType, string sortName) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.UserView GetNamedView(Jellyfin.Database.Implementations.Entities.User user, string name, Jellyfin.Data.Enums.CollectionType? viewType, string sortName) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.UserView GetNamedView(Jellyfin.Database.Implementations.Entities.User user, string name, System.Guid parentId, Jellyfin.Data.Enums.CollectionType? viewType, string sortName) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.UserView GetNamedView(string name, System.Guid parentId, Jellyfin.Data.Enums.CollectionType? viewType, string sortName, string uniqueId) => throw new System.NotSupportedException();
        public System.Guid GetNamedViewId(Jellyfin.Database.Implementations.Entities.User user, System.Guid parentId, Jellyfin.Data.Enums.CollectionType? viewType) => throw new System.NotSupportedException();
        public System.Guid GetNewItemId(string key, System.Type type) => throw new System.NotSupportedException();
        public IReadOnlyDictionary<string, MediaBrowser.Controller.Persistence.NextUpEpisodeBatchResult> GetNextUpEpisodesBatch(MediaBrowser.Controller.Entities.InternalItemsQuery query, IReadOnlyList<string> seriesKeys, bool includeSpecials, bool includeWatchedForRewatching) => throw new System.NotSupportedException();
        public System.Collections.Generic.IReadOnlyList<string> GetNextUpSeriesKeys(MediaBrowser.Controller.Entities.InternalItemsQuery query, IReadOnlyCollection<MediaBrowser.Controller.Entities.BaseItem> parents, System.DateTime dateCutoff) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.Person GetOrCreatePerson(string name) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.BaseItem GetParentItem(System.Guid? parentId, System.Guid? userId) => throw new System.NotSupportedException();
        public string GetPathAfterNetworkSubstitution(string path, MediaBrowser.Controller.Entities.BaseItem? ownerItem) => throw new System.NotSupportedException();
        public System.Collections.Generic.IReadOnlyList<MediaBrowser.Controller.Entities.PersonInfo> GetPeople(MediaBrowser.Controller.Entities.InternalPeopleQuery query) => throw new System.NotSupportedException();
        public IReadOnlyDictionary<System.Guid, IReadOnlyList<MediaBrowser.Controller.Entities.PersonInfo>> GetPeopleByItems(IReadOnlyList<System.Guid> itemIds) => throw new System.NotSupportedException();
        public MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Controller.Entities.BaseItem> GetPeopleItems(MediaBrowser.Controller.Entities.InternalPeopleQuery query) => throw new System.NotSupportedException();
        public System.Collections.Generic.IReadOnlyList<string> GetPeopleNames(MediaBrowser.Controller.Entities.InternalPeopleQuery query) => throw new System.NotSupportedException();
        public IReadOnlyDictionary<System.Guid, IReadOnlyList<string>> GetPeopleNamesByItems(IReadOnlyList<System.Guid> itemIds, IReadOnlyList<string> personTypes) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.Person? GetPerson(string name) => throw new System.NotSupportedException();
        public System.Guid GetPersonId(string name) => throw new System.NotSupportedException();
        public System.Collections.Generic.Dictionary<System.Guid, ValueTuple<int, int>> GetPlayedAndTotalCountBatch(IReadOnlyList<System.Guid> folderIds, Jellyfin.Database.Implementations.Entities.User user) => throw new System.NotSupportedException();
        public MediaBrowser.Model.Querying.QueryFiltersLegacy GetQueryFiltersLegacy(MediaBrowser.Controller.Entities.InternalItemsQuery query) => throw new System.NotSupportedException();
        public int? GetSeasonNumberFromPath(string path, System.Guid? parentId) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.UserView GetShadowView(MediaBrowser.Controller.Entities.BaseItem parent, Jellyfin.Data.Enums.CollectionType? viewType, string sortName) => throw new System.NotSupportedException();
        public System.Guid GetShadowViewId(string name, System.Guid parentId, Jellyfin.Data.Enums.CollectionType? viewType) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.Studio GetStudio(string name) => throw new System.NotSupportedException();
        public System.Guid GetStudioId(string name) => throw new System.NotSupportedException();
        public MediaBrowser.Model.Querying.QueryResult<(MediaBrowser.Controller.Entities.BaseItem Item, MediaBrowser.Model.Dto.ItemCounts ItemCounts)> GetStudios(MediaBrowser.Controller.Entities.InternalItemsQuery query) => throw new System.NotSupportedException();
        public System.Collections.Generic.IReadOnlyList<string> GetTagNames(MediaBrowser.Controller.Entities.InternalItemsQuery query) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.Folder GetUserRootFolder() => throw new System.NotSupportedException();
        public System.Collections.Generic.List<MediaBrowser.Model.Entities.VirtualFolderInfo> GetVirtualFolders() => throw new System.NotSupportedException();
        public System.Collections.Generic.List<MediaBrowser.Model.Entities.VirtualFolderInfo> GetVirtualFolders(bool includeRefreshState) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.Year GetYear(int value) => throw new System.NotSupportedException();
        public bool IgnoreFile(MediaBrowser.Model.IO.FileSystemMetadata file, MediaBrowser.Controller.Entities.BaseItem parent) => throw new System.NotSupportedException();
        public System.Collections.Generic.List<MediaBrowser.Model.IO.FileSystemMetadata> NormalizeRootPathList(IEnumerable<MediaBrowser.Model.IO.FileSystemMetadata> paths) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Providers.ItemLookupInfo ParseName(string name) => throw new System.NotSupportedException();
        public MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Controller.Entities.BaseItem> QueryItems(MediaBrowser.Controller.Entities.InternalItemsQuery query) => throw new System.NotSupportedException();
        public void QueueLibraryScan() => throw new System.NotSupportedException();
        public System.Threading.Tasks.Task ReattachUserDataAsync(MediaBrowser.Controller.Entities.BaseItem item, System.Threading.CancellationToken cancellationToken) => throw new System.NotSupportedException();
        public void RegisterItem(MediaBrowser.Controller.Entities.BaseItem item) => throw new System.NotSupportedException();
        public void RemoveMediaPath(string virtualFolderName, string mediaPath) => throw new System.NotSupportedException();
        public System.Threading.Tasks.Task RemoveVirtualFolder(string name, bool refreshLibrary) => throw new System.NotSupportedException();
        public System.Threading.Tasks.Task RerouteLinkedChildReferencesAsync(System.Guid fromChildId, System.Guid toChildId) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.Video? ResolveAlternateVersion(string path, System.Type expectedVideoType, MediaBrowser.Controller.Entities.Folder? parent, Jellyfin.Data.Enums.CollectionType? collectionType) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.BaseItem? ResolvePath(MediaBrowser.Model.IO.FileSystemMetadata fileInfo, MediaBrowser.Controller.Entities.Folder? parent, MediaBrowser.Controller.Providers.IDirectoryService? directoryService, Jellyfin.Data.Enums.CollectionType? collectionType) => throw new System.NotSupportedException();
        public System.Collections.Generic.IEnumerable<MediaBrowser.Controller.Entities.BaseItem> ResolvePaths(IEnumerable<MediaBrowser.Model.IO.FileSystemMetadata> files, MediaBrowser.Controller.Providers.IDirectoryService directoryService, MediaBrowser.Controller.Entities.Folder parent, MediaBrowser.Model.Configuration.LibraryOptions libraryOptions, Jellyfin.Data.Enums.CollectionType? collectionType) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.BaseItem RetrieveItem(System.Guid id) => throw new System.NotSupportedException();
        public System.Threading.Tasks.Task RunMetadataSavers(MediaBrowser.Controller.Entities.BaseItem item, MediaBrowser.Controller.Library.ItemUpdateType updateReason) => throw new System.NotSupportedException();
        public System.Collections.Generic.IEnumerable<MediaBrowser.Controller.Entities.BaseItem> Sort(IEnumerable<MediaBrowser.Controller.Entities.BaseItem> items, Jellyfin.Database.Implementations.Entities.User? user, IEnumerable<ValueTuple<Jellyfin.Data.Enums.ItemSortBy, Jellyfin.Database.Implementations.Enums.SortOrder>> orderBy) => throw new System.NotSupportedException();
        public System.Collections.Generic.IEnumerable<MediaBrowser.Controller.Entities.BaseItem> Sort(IEnumerable<MediaBrowser.Controller.Entities.BaseItem> items, Jellyfin.Database.Implementations.Entities.User? user, IEnumerable<Jellyfin.Data.Enums.ItemSortBy> sortBy, Jellyfin.Database.Implementations.Enums.SortOrder sortOrder) => throw new System.NotSupportedException();
        public System.Threading.Tasks.Task UpdateImagesAsync(MediaBrowser.Controller.Entities.BaseItem item, bool forceUpdate) => throw new System.NotSupportedException();
        public System.Threading.Tasks.Task UpdateItemAsync(MediaBrowser.Controller.Entities.BaseItem item, MediaBrowser.Controller.Entities.BaseItem parent, MediaBrowser.Controller.Library.ItemUpdateType updateReason, System.Threading.CancellationToken cancellationToken) => throw new System.NotSupportedException();
        public System.Threading.Tasks.Task UpdateItemsAsync(IReadOnlyList<MediaBrowser.Controller.Entities.BaseItem> items, MediaBrowser.Controller.Entities.BaseItem parent, MediaBrowser.Controller.Library.ItemUpdateType updateReason, System.Threading.CancellationToken cancellationToken) => throw new System.NotSupportedException();
        public void UpdateMediaPath(string virtualFolderName, MediaBrowser.Model.Configuration.MediaPathInfo mediaPath) => throw new System.NotSupportedException();
        public void UpdatePeople(MediaBrowser.Controller.Entities.BaseItem item, List<MediaBrowser.Controller.Entities.PersonInfo> people) => throw new System.NotSupportedException();
        public System.Threading.Tasks.Task UpdatePeopleAsync(MediaBrowser.Controller.Entities.BaseItem item, IReadOnlyList<MediaBrowser.Controller.Entities.PersonInfo> people, System.Threading.CancellationToken cancellationToken) => throw new System.NotSupportedException();
        public void UpsertLinkedChild(System.Guid parentId, System.Guid childId, MediaBrowser.Controller.Entities.LinkedChildType childType) => throw new System.NotSupportedException();
        public System.Threading.Tasks.Task ValidateMediaLibrary(IProgress<double> progress, System.Threading.CancellationToken cancellationToken) => throw new System.NotSupportedException();
        public System.Threading.Tasks.Task ValidateTopLibraryFolders(System.Threading.CancellationToken cancellationToken, bool removeRoot) => throw new System.NotSupportedException();
        public bool IsScanRunning => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Entities.AggregateFolder RootFolder => throw new System.NotSupportedException();
        public event EventHandler<MediaBrowser.Controller.Library.ItemChangeEventArgs>? ItemAdded { add { } remove { } }
        public event EventHandler<MediaBrowser.Controller.Library.ItemChangeEventArgs>? ItemRemoved { add { } remove { } }
        public event EventHandler<MediaBrowser.Controller.Library.ItemChangeEventArgs>? ItemUpdated { add { } remove { } }
    }

    private sealed class FakeMediaSourceManager : MediaBrowser.Controller.Library.IMediaSourceManager
    {
        /// <summary>
        /// Reports no probed streams.
        /// </summary>
        /// <param name="item">The item.</param>
        /// <param name="enablePathSubstitution">Unused.</param>
        /// <param name="user">Unused.</param>
        /// <returns>An empty list.</returns>
        /// <remarks>
        /// Empty is the honest default here: stream metadata plays no part in scoping or image
        /// tags, and it exercises the documented "advertise file-level metadata only" path.
        /// </remarks>
        public System.Collections.Generic.IReadOnlyList<MediaBrowser.Model.Dto.MediaSourceInfo> GetStaticMediaSources(
            BaseItem item,
            bool enablePathSubstitution,
            Jellyfin.Database.Implementations.Entities.User? user)
            => Array.Empty<MediaBrowser.Model.Dto.MediaSourceInfo>();

        public System.Threading.Tasks.Task AddMediaInfoWithProbe(MediaBrowser.Model.Dto.MediaSourceInfo mediaSource, bool isAudio, string cacheKey, bool addProbeDelay, bool isLiveStream, System.Threading.CancellationToken cancellationToken) => throw new System.NotSupportedException();
        public void AddParts(IEnumerable<MediaBrowser.Controller.Library.IMediaSourceProvider> providers) => throw new System.NotSupportedException();
        public System.Threading.Tasks.Task CloseLiveStream(string id) => throw new System.NotSupportedException();
        public Task<MediaBrowser.Model.Dto.MediaSourceInfo> GetLiveStream(string id, System.Threading.CancellationToken cancellationToken) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Library.ILiveStream GetLiveStreamInfo(string id) => throw new System.NotSupportedException();
        public MediaBrowser.Controller.Library.ILiveStream GetLiveStreamInfoByUniqueId(string uniqueId) => throw new System.NotSupportedException();
        public Task<MediaBrowser.Model.Dto.MediaSourceInfo> GetLiveStreamMediaInfo(string id, System.Threading.CancellationToken cancellationToken) => throw new System.NotSupportedException();
        public Task<Tuple<MediaBrowser.Model.Dto.MediaSourceInfo, MediaBrowser.Controller.Library.IDirectStreamProvider>> GetLiveStreamWithDirectStreamProvider(string id, System.Threading.CancellationToken cancellationToken) => throw new System.NotSupportedException();
        public System.Collections.Generic.IReadOnlyList<MediaBrowser.Model.Entities.MediaAttachment> GetMediaAttachments(System.Guid itemId) => throw new System.NotSupportedException();
        public System.Collections.Generic.IReadOnlyList<MediaBrowser.Model.Entities.MediaAttachment> GetMediaAttachments(MediaBrowser.Controller.Persistence.MediaAttachmentQuery query) => throw new System.NotSupportedException();
        public Task<MediaBrowser.Model.Dto.MediaSourceInfo> GetMediaSource(MediaBrowser.Controller.Entities.BaseItem item, string mediaSourceId, string liveStreamId, bool enablePathSubstitution, System.Threading.CancellationToken cancellationToken) => throw new System.NotSupportedException();
        public System.Collections.Generic.IReadOnlyList<MediaBrowser.Model.Entities.MediaStream> GetMediaStreams(System.Guid itemId) => throw new System.NotSupportedException();
        public System.Collections.Generic.IReadOnlyList<MediaBrowser.Model.Entities.MediaStream> GetMediaStreams(MediaBrowser.Controller.Persistence.MediaStreamQuery query) => throw new System.NotSupportedException();
        public MediaBrowser.Model.MediaInfo.MediaProtocol GetPathProtocol(string path) => throw new System.NotSupportedException();
        public Task<IReadOnlyList<MediaBrowser.Model.Dto.MediaSourceInfo>> GetPlaybackMediaSources(MediaBrowser.Controller.Entities.BaseItem item, Jellyfin.Database.Implementations.Entities.User user, bool allowMediaProbe, bool enablePathSubstitution, System.Threading.CancellationToken cancellationToken) => throw new System.NotSupportedException();
        public Task<IReadOnlyList<MediaBrowser.Model.Dto.MediaSourceInfo>> GetRecordingStreamMediaSources(MediaBrowser.Controller.LiveTv.ActiveRecordingInfo info, System.Threading.CancellationToken cancellationToken) => throw new System.NotSupportedException();
        public Task<MediaBrowser.Model.MediaInfo.LiveStreamResponse> OpenLiveStream(MediaBrowser.Model.MediaInfo.LiveStreamRequest request, System.Threading.CancellationToken cancellationToken) => throw new System.NotSupportedException();
        public Task<Tuple<MediaBrowser.Model.MediaInfo.LiveStreamResponse, MediaBrowser.Controller.Library.IDirectStreamProvider>> OpenLiveStreamInternal(MediaBrowser.Model.MediaInfo.LiveStreamRequest request, System.Threading.CancellationToken cancellationToken) => throw new System.NotSupportedException();
        public void SetDefaultAudioAndSubtitleStreamIndices(MediaBrowser.Controller.Entities.BaseItem item, MediaBrowser.Model.Dto.MediaSourceInfo source, Jellyfin.Database.Implementations.Entities.User user) => throw new System.NotSupportedException();
        public bool SupportsDirectStream(string path, MediaBrowser.Model.MediaInfo.MediaProtocol protocol) => throw new System.NotSupportedException();
    }

    private sealed class FakeImageProcessor : MediaBrowser.Controller.Drawing.IImageProcessor
    {
        private readonly System.Collections.Generic.Dictionary<Guid, string> _tagByLibraryId;
        private readonly System.Collections.Generic.Dictionary<Guid, string> _pathByLibraryId;

        /// <summary>
        /// Builds the fake over the libraries under test.
        /// </summary>
        /// <param name="libraries">The libraries, each carrying the tag its items report.</param>
        public FakeImageProcessor(System.Collections.Generic.IEnumerable<LibraryFixture> libraries)
        {
            var fixtures = libraries.ToList();
            _tagByLibraryId = fixtures.ToDictionary(l => l.Folder.Id, l => l.Tag ?? string.Empty);
            _pathByLibraryId = fixtures.ToDictionary(l => l.Folder.Id, l => l.Folder.Path ?? string.Empty);
        }

        /// <summary>
        /// Reports the tag configured for the library containing the item's file.
        /// </summary>
        /// <param name="item">The item whose artwork is being tagged.</param>
        /// <param name="image">The image.</param>
        /// <returns>The configured tag, or null.</returns>
        /// <remarks>
        /// Real Jellyfin derives this from the image's path and modification date, and the value
        /// is opaque to consumers. A fixed string per library is therefore enough to prove which
        /// item's artwork reached the manifest, without reimplementing the hashing. Matching on
        /// the containing library path is what makes the per-library tag meaningful.
        /// </remarks>
        public string GetImageCacheTag(BaseItem item, ItemImageInfo image)
        {
            if (item.Path is not { Length: > 0 } itemPath)
            {
                return string.Empty;
            }

            foreach (var (libraryId, libraryPath) in _pathByLibraryId)
            {
                if (libraryPath.Length > 0
                    && itemPath.StartsWith(libraryPath, StringComparison.Ordinal))
                {
                    return _tagByLibraryId[libraryId];
                }
            }

            return string.Empty;
        }

        public void CreateImageCollage(MediaBrowser.Controller.Drawing.ImageCollageOptions options, string? libraryName) => throw new System.NotSupportedException();
        public string GetImageBlurHash(string path) => throw new System.NotSupportedException();
        public string GetImageBlurHash(string path, MediaBrowser.Model.Drawing.ImageDimensions imageDimensions) => throw new System.NotSupportedException();
        public string? GetImageCacheTag(Jellyfin.Database.Implementations.Entities.User user) => throw new System.NotSupportedException();
        public string? GetImageCacheTag(string baseItemPath, System.DateTime imageDateModified) => throw new System.NotSupportedException();
        public string? GetImageCacheTag(MediaBrowser.Model.Dto.BaseItemDto item, MediaBrowser.Model.Entities.ChapterInfo image) => throw new System.NotSupportedException();
        public string GetImageCacheTag(MediaBrowser.Model.Dto.BaseItemDto item, MediaBrowser.Controller.Entities.ItemImageInfo image) => throw new System.NotSupportedException();
        public string? GetImageCacheTag(MediaBrowser.Controller.Entities.BaseItem item, MediaBrowser.Model.Entities.ChapterInfo chapter) => throw new System.NotSupportedException();
        public MediaBrowser.Model.Drawing.ImageDimensions GetImageDimensions(string path) => throw new System.NotSupportedException();
        public MediaBrowser.Model.Drawing.ImageDimensions GetImageDimensions(MediaBrowser.Controller.Entities.BaseItem item, MediaBrowser.Controller.Entities.ItemImageInfo info) => throw new System.NotSupportedException();
        public System.Collections.Generic.IReadOnlyCollection<MediaBrowser.Model.Drawing.ImageFormat> GetSupportedImageOutputFormats() => throw new System.NotSupportedException();
        public Task<ValueTuple<string, string?, System.DateTime>> ProcessImage(MediaBrowser.Controller.Drawing.ImageProcessingOptions options) => throw new System.NotSupportedException();
        public System.Collections.Generic.IReadOnlyCollection<string> SupportedInputFormats => throw new System.NotSupportedException();
        public bool SupportsImageCollageCreation => throw new System.NotSupportedException();
    }
}
