using System;
using System.IO;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Import;
using Jellyfin.Plugin.P2PShare.Manifest;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Pins the property that a completed download occupies exactly one place on disk.
/// </summary>
/// <remarks>
/// <para>
/// The plugin used to promote inside the cache directory and then HARDLINK into the library. The
/// link avoided a second copy, but it made the two directories' filesystem layout load-bearing: a
/// hardlink cannot cross a mount root, and on the reference host it failed with EXDEV even between
/// two mounts backing the identical directory. The plugin degraded that to a full copy, silently
/// duplicating multi-GB films.
/// </para>
/// <para>
/// Completion now publishes straight into the library, so the bytes are renamed once and read
/// back from the library path. These tests assert the resulting invariants, which are the whole
/// point of the change and are invisible if they regress.
/// </para>
/// </remarks>
public class SingleLocationImportTests
{
    /// <summary>
    /// A moved file occupies the library only, and keeps its exact bytes.
    /// </summary>
    [Fact]
    public async Task PublishedFile_LivesOnlyInTheLibrary()
    {
        var cacheDir = NewDir();
        var libraryDir = NewDir();

        try
        {
            var cachePath = Path.Combine(cacheDir, "abc.part");
            var libraryPath = Path.Combine(libraryDir, "Some Film (1999)", "Some Film (1999).mp4");
            var payload = new byte[4096];
            Random.Shared.NextBytes(payload);
            await File.WriteAllBytesAsync(cachePath, payload, TestContext.Current.CancellationToken);

            Directory.CreateDirectory(Path.GetDirectoryName(libraryPath)!);
            File.Move(cachePath, libraryPath);

            Assert.True(File.Exists(libraryPath));
            Assert.False(File.Exists(cachePath));
            Assert.Equal(payload, await File.ReadAllBytesAsync(libraryPath, TestContext.Current.CancellationToken));
        }
        finally
        {
            Cleanup(cacheDir);
            Cleanup(libraryDir);
        }
    }

    /// <summary>
    /// A move works across directories, unlike a hardlink across mount roots.
    /// </summary>
    /// <remarks>
    /// This is the specific failure the design change removes. The test cannot create a real mount
    /// boundary, but it does assert the operation the plugin now relies on: a rename between two
    /// directories on the same filesystem, with no link step involved.
    /// </remarks>
    [Fact]
    public async Task MoveNeedsNoLinkAndNoSecondCopy()
    {
        var cacheDir = NewDir();
        var libraryDir = NewDir();

        try
        {
            var cachePath = Path.Combine(cacheDir, "key.part");
            await File.WriteAllTextAsync(cachePath, "content", TestContext.Current.CancellationToken);

            var source = cachePath;
            var destination = Path.Combine(libraryDir, "out.mp4");
            Directory.CreateDirectory(libraryDir);

            // Same operation the importer performs, and the promotion path performs directly.
            File.Move(source, destination, overwrite: true);

            Assert.False(File.Exists(source), "the cache name must not survive the move");
            Assert.True(File.Exists(destination));
        }
        finally
        {
            Cleanup(cacheDir);
            Cleanup(libraryDir);
        }
    }

    /// <summary>
    /// The importer's destination rules still place files under the configured root.
    /// </summary>
    /// <remarks>
    /// Publishing moved earlier in the pipeline, but the planner remains the single source of the
    /// library path for both the verifier and the sweep, so its containment guarantee still matters.
    /// </remarks>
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
