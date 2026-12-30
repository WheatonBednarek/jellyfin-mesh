using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Storage;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Peers;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.IO;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Import;
using Jellyfin.Plugin.P2PShare.Manifest;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>Playing to completion and publishing a permanent copy are separate operations.</summary>
public class SingleLocationImportTests
{
    [Fact]
    public async Task VerificationDoesNotPublishToAnExistingLibraryPath()
    {
        var root = NewDir();
        try
        {
            var paths = TestPluginPaths.Create(root);
            using var state = new StateStore(paths);
            var resolver = new CachePathResolver(paths);
            var store = new CacheStore(paths, resolver, state, NullLogger<CacheStore>.Instance);
            var verifier = new CacheVerifier(store, resolver, NullLogger<CacheVerifier>.Instance);
            var key = new string('a', 64);
            var part = Path.Combine(root, key + ".part");
            var destination = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "movies")).FullName, "film.mkv");
            var token = TestContext.Current.CancellationToken;
            await File.WriteAllTextAsync(part, "data", token);
            await File.WriteAllTextAsync(destination, "original", token);
            await store.UpsertAsync(key, CacheEntryState.Partial, 4, 4, cancellationToken: token);
            var entry = new CacheEntryRecord { CacheKey = key, TotalBytes = 4, PartPath = part, FinalPath = destination };
            var result = await verifier.FinalizeAsync(entry, null, token);
            Assert.Equal(CacheEntryState.Complete, result.State);
            Assert.Equal(Path.Combine(root, key), result.FinalPath);
            Assert.Equal("original", await File.ReadAllTextAsync(destination, token));
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void AutomaticPublicationRequiresExplicitOptInAndOwnerPermission()
    {
        var peer = new PeerConfig();
        Assert.False(peer.AutoImport);
        Assert.True(PeerSavePolicy.Permitted(peer));
        peer.AutoImport = true;
        peer.OwnerAllowsSaves = false;
        Assert.False(PeerSavePolicy.Permitted(peer));
        peer.OwnerAllowsSaves = true;
        peer.Enabled = false;
        Assert.False(PeerSavePolicy.Permitted(peer));
    }

    [Fact]
    public void PlannerKeepsEveryDestinationInsideTheLibraryRoot()
    {
        var root = NewDir();
        var source = Path.Combine(Path.GetTempPath(), "src-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(source, new byte[16]);

        try
        {
            var planner = new ImportPlanner();
            var item = new ManifestItem
            {
                ItemId = new string('a', 32),
                IdentitySignature = new string('b', 64),
                Name = "A Film",
                Kind = "Movie",
                Container = "mkv"
            };

            var plan = planner.Plan(item, new string('b', 64), source, TestConfiguration.ForRoot(root));

            Assert.True(plan.IsActionable);
            Assert.StartsWith(Path.GetFullPath(root), Path.GetFullPath(plan.DestinationPath), StringComparison.Ordinal);
        }
        finally
        {
            Cleanup(root);
            if (File.Exists(source))
            {
                File.Delete(source);
            }
        }
    }

    private static string NewDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "single-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void Cleanup(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort.
        }
    }
}
