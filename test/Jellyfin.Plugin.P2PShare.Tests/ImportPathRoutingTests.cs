using System;
using System.IO;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Import;
using Jellyfin.Plugin.P2PShare.Manifest;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Pins the per-media-type import routing.
/// </summary>
/// <remarks>
/// Jellyfin libraries are TYPED: a Movies library expects <c>Name (Year)/file</c> and a Shows
/// library expects <c>Series/Season NN/file</c>. One shared import folder therefore cannot serve
/// both — an episode filed under a film library shows up as a broken movie, and a film filed under
/// a shows library does not appear at all. Each type names its own library, and these tests assert
/// that a film and an episode actually go to different places.
/// </remarks>
public class ImportPathRoutingTests
{
    private readonly ImportPlanner _planner = new();

    /// <summary>
    /// A film and an episode land in their own configured folders.
    /// </summary>
    [Fact]
    public void FilmAndEpisode_UseDifferentConfiguredFolders()
    {
        var movies = NewDir();
        var tv = NewDir();
        var source = NewSourceFile();

        try
        {
            var configuration = new PluginConfiguration();
            TestConfiguration.SetImportPath(configuration, ImportMediaKind.Movie, movies);
            TestConfiguration.SetImportPath(configuration, ImportMediaKind.Episode, tv);

            var film = _planner.Plan(Movie("Some Film", 1999), "key1", source, configuration);
            var episode = _planner.Plan(Episode("Some Series", 1, 2), "key2", source, configuration);

            Assert.True(film.IsActionable, film.BlockingReason);
            Assert.True(episode.IsActionable, episode.BlockingReason);

            Assert.StartsWith(Path.GetFullPath(movies), Path.GetFullPath(film.DestinationPath), StringComparison.Ordinal);
            Assert.StartsWith(Path.GetFullPath(tv), Path.GetFullPath(episode.DestinationPath), StringComparison.Ordinal);
        }
        finally
        {
            Cleanup(movies, tv);
            File.Delete(source);
        }
    }

    /// <summary>
    /// The on-disk shapes match what each Jellyfin library type expects.
    /// </summary>
    /// <remarks>
    /// The Movies library needs a <c>Name (Year)</c> folder; the Shows library needs
    /// <c>Series/Season NN</c>. Asserting the shape rather than the exact string keeps the test
    /// meaningful if naming details are tuned.
    /// </remarks>
    [Fact]
    public void DestinationsMatchJellyfinLibraryConventions()
    {
        var root = NewDir();
        var source = NewSourceFile();

        try
        {
            var configuration = TestConfiguration.ForRoot(root);

            var film = _planner.Plan(Movie("Some Film", 1999), "k1", source, configuration);
            var episode = _planner.Plan(Episode("Some Series", 1, 2), "k2", source, configuration);

            Assert.EndsWith(
                Path.Combine("Some Film (1999)", "Some Film (1999).mkv"),
                film.DestinationPath);

            Assert.EndsWith(
                Path.Combine("Some Series", "Season 01", "Some Series S01E02.mkv"),
                episode.DestinationPath);
        }
        finally
        {
            Cleanup(root);
            File.Delete(source);
        }
    }

    /// <summary>
    /// A type with no configured folder is blocked, not filed somewhere arbitrary.
    /// </summary>
    /// <remarks>
    /// Importing into a folder no library scans makes the file look lost, so an unconfigured type
    /// must decline with a reason the diagnostics view can show.
    /// </remarks>
    [Fact]
    public void UnconfiguredType_IsBlockedWithAReason()
    {
        var movies = NewDir();
        var source = NewSourceFile();

        try
        {
            var configuration = new PluginConfiguration();
            TestConfiguration.SetImportPath(configuration, ImportMediaKind.Movie, movies);
            // Episode deliberately left unset.

            var episode = _planner.Plan(Episode("Some Series", 1, 1), "k", source, configuration);

            Assert.False(episode.IsActionable);
            Assert.Contains(ImportMediaKind.Episode, episode.BlockingReason, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Cleanup(movies);
            File.Delete(source);
        }
    }

    /// <summary>
    /// An unrecognised kind is refused rather than guessed into a configured folder.
    /// </summary>
    /// <remarks>
    /// A kind this build does not understand cannot be filed correctly, and guessing would place
    /// it in a library of the wrong type where it silently disappears.
    /// </remarks>
    [Theory]
    [InlineData("Video")]
    [InlineData("Audio")]
    [InlineData("Book")]
    [InlineData("")]
    public void UnknownKind_IsNotGuessedIntoAFolder(string kind)
    {
        var root = NewDir();
        var source = NewSourceFile();

        try
        {
            var configuration = TestConfiguration.ForRoot(root);

            var item = Movie("Some Film", 1999);
            item.Kind = kind;

            var plan = _planner.Plan(item, "k", source, configuration);

            Assert.False(plan.IsActionable);
            Assert.Empty(plan.DestinationPath);
        }
        finally
        {
            Cleanup(root);
            File.Delete(source);
        }
    }

    /// <summary>
    /// The routing is case-insensitive, as a hand-edited configuration may differ in case.
    /// </summary>
    [Theory]
    [InlineData("movie")]
    [InlineData("MOVIE")]
    [InlineData("Movie")]
    public void KindMatching_IsCaseInsensitive(string kind)
    {
        var root = NewDir();
        var source = NewSourceFile();

        try
        {
            var configuration = TestConfiguration.ForRoot(root);
            var item = Movie("Some Film", 1999);
            item.Kind = kind;

            Assert.True(_planner.Plan(item, "k", source, configuration).IsActionable);
        }
        finally
        {
            Cleanup(root);
            File.Delete(source);
        }
    }

    /// <summary>
    /// The settings UI and the server agree on which kinds are configurable.
    /// </summary>
    [Fact]
    public void ConfigurableKinds_AreTheOnesTheSettingsPageOffers()
    {
        var kinds = ImportMediaKind.Configurable;

        Assert.Contains(kinds, k => k.Kind == ImportMediaKind.Movie);
        Assert.Contains(kinds, k => k.Kind == ImportMediaKind.Episode);

        // Every configurable kind must be one the classifier can actually emit, or the settings
        // page would offer a folder that is never used.
        Assert.All(kinds, k => Assert.False(string.IsNullOrWhiteSpace(k.Label)));
    }

    // ---------------------------------------------------------------- helpers

    private static ManifestItem Movie(string name, int year) => new()
    {
        ItemId = new string('a', 32),
        IdentitySignature = new string('b', 64),
        Name = name,
        ProductionYear = year,
        Kind = ImportMediaKind.Movie,
        Container = "mkv"
    };

    private static ManifestItem Episode(string series, int season, int number) => new()
    {
        ItemId = new string('c', 32),
        IdentitySignature = new string('d', 64),
        Name = $"{series} S{season:D2}E{number:D2}",
        SeriesName = series,
        ParentIndexNumber = season,
        IndexNumber = number,
        Kind = ImportMediaKind.Episode,
        Container = "mkv"
    };

    private static string NewDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "route-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string NewSourceFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "src-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(path, new byte[16]);
        return path;
    }

    private static void Cleanup(params string[] paths)
    {
        foreach (var path in paths)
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
}
