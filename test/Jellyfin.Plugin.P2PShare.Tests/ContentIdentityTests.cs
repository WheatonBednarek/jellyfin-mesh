using System;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Import;
using Jellyfin.Plugin.P2PShare.Manifest;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Tests for the cheap content-identity signature.
/// </summary>
/// <remarks>
/// design-decisions §7: the manifest carries a size+path+mtime signature rather than a real sha256, to
/// avoid reading every shared file. It still has to be stable and collision-resistant enough to
/// key the manifest, so its properties are pinned here.
/// </remarks>
public class ContentIdentityTests
{
    private static readonly DateTime Stamp = new(2020, 5, 17, 12, 30, 45, DateTimeKind.Utc);

    [Fact]
    public void SameInputs_ProduceSameSignature()
    {
        var a = ContentIdentity.ComputeSignature("Movies/Film.mkv", 12345, Stamp);
        var b = ContentIdentity.ComputeSignature("Movies/Film.mkv", 12345, Stamp);

        Assert.Equal(a, b);
    }

    [Fact]
    public void SignatureIsLowercaseHexSha256()
    {
        var signature = ContentIdentity.ComputeSignature("a.mkv", 1, Stamp);

        Assert.Equal(64, signature.Length);
        Assert.Matches("^[0-9a-f]{64}$", signature);
    }

    [Fact]
    public void DifferentSize_ChangesSignature()
    {
        var a = ContentIdentity.ComputeSignature("Film.mkv", 100, Stamp);
        var b = ContentIdentity.ComputeSignature("Film.mkv", 101, Stamp);

        Assert.NotEqual(a, b);
    }

    [Fact]
    public void DifferentPath_ChangesSignature()
    {
        // Path is included so two identical-size files in different folders do not alias —
        // otherwise they would share a cache entry and one would serve the other's bytes.
        var a = ContentIdentity.ComputeSignature("Movies/Film.mkv", 100, Stamp);
        var b = ContentIdentity.ComputeSignature("TV/Film.mkv", 100, Stamp);

        Assert.NotEqual(a, b);
    }

    [Fact]
    public void DifferentModifiedTime_ChangesSignature()
    {
        var a = ContentIdentity.ComputeSignature("Film.mkv", 100, Stamp);
        var b = ContentIdentity.ComputeSignature("Film.mkv", 100, Stamp.AddSeconds(1));

        Assert.NotEqual(a, b);
    }

    [Fact]
    public void SubSecondTimeDifferences_DoNotChangeSignature()
    {
        // Filesystem mtime resolution varies; without truncation every pull would look changed.
        var a = ContentIdentity.ComputeSignature("Film.mkv", 100, Stamp);
        var b = ContentIdentity.ComputeSignature("Film.mkv", 100, Stamp.AddMilliseconds(700));

        Assert.Equal(a, b);
    }

    [Fact]
    public void PathSeparatorStyle_DoesNotChangeSignature()
    {
        // A library can report either separator depending on platform; the same file must not
        // gain two identities.
        var unix = ContentIdentity.ComputeSignature("Movies/Film.mkv", 100, Stamp);
        var windows = ContentIdentity.ComputeSignature(@"Movies\Film.mkv", 100, Stamp);

        Assert.Equal(unix, windows);
    }
}

/// <summary>
/// Tests for import path generation.
/// </summary>
/// <remarks>
/// design-decisions §5.3 calls naming "the messy part": correct scraping depends on Jellyfin's
/// conventions, so the generated shapes are asserted explicitly.
/// </remarks>
public class ImportPlannerTests
{
    private readonly ImportPlanner _planner = new();
    private readonly string _source;

    public ImportPlannerTests()
    {
        _source = Path.Combine(Path.GetTempPath(), "p2pshare-test-" + Guid.NewGuid().ToString("N") + ".mkv");
        File.WriteAllBytes(_source, new byte[16]);
    }

    [Fact]
    public void Movie_WithYear_UsesJellyfinFolderConvention()
    {
        var item = new ManifestItem { Name = "Some Film", ProductionYear = 1999, Container = "mkv", Kind = "Movie" };

        var plan = _planner.Plan(item, "key", _source, TestConfiguration.ForRoot("/media/shared"));

        Assert.True(plan.IsActionable, plan.BlockingReason);
        Assert.Equal("/media/shared/Some Film (1999)/Some Film (1999).mkv", plan.DestinationPath);
    }

    [Fact]
    public void Movie_WithoutYear_UsesBareName()
    {
        var item = new ManifestItem { Name = "Some Film", Container = "mp4", Kind = "Movie" };

        var plan = _planner.Plan(item, "key", _source, TestConfiguration.ForRoot("/media/shared"));

        Assert.True(plan.IsActionable, plan.BlockingReason);
        Assert.Equal("/media/shared/Some Film/Some Film.mp4", plan.DestinationPath);
    }

    [Fact]
    public void Episode_UsesSeasonFolderAndSxxExx()
    {
        var item = new ManifestItem
        {
            Name = "The One With The Thing",
            SeriesName = "A Show",
            ParentIndexNumber = 1,
            IndexNumber = 2,
            Container = "mkv",
            Kind = "Episode"
        };

        var plan = _planner.Plan(item, "key", _source, TestConfiguration.ForRoot("/media/tv"));

        Assert.True(plan.IsActionable, plan.BlockingReason);
        Assert.Equal("/media/tv/A Show/Season 01/A Show S01E02.mkv", plan.DestinationPath);
    }

    [Fact]
    public void Episode_WithDoubleDigitSeason_PadsCorrectly()
    {
        var item = new ManifestItem
        {
            Name = "Ep",
            SeriesName = "Show",
            ParentIndexNumber = 12,
            IndexNumber = 7,
            Container = "mkv",
            Kind = "Episode"
        };

        var plan = _planner.Plan(item, "key", _source, TestConfiguration.ForRoot("/media/tv"));

        Assert.Equal("/media/tv/Show/Season 12/Show S12E07.mkv", plan.DestinationPath);
    }

    [Fact]
    public void Episode_WithoutSeriesName_IsBlocked()
    {
        // Better to refuse than to file a TV episode as a movie and scrape it wrongly.
        var item = new ManifestItem { Name = "Ep", IndexNumber = 1, ParentIndexNumber = 1, Kind = "Episode" };

        var plan = _planner.Plan(item, "key", _source, TestConfiguration.ForRoot("/media/tv"));

        Assert.False(plan.IsActionable);
        Assert.Contains("series name", plan.BlockingReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Episode_WithoutNumbers_IsBlocked()
    {
        var item = new ManifestItem { Name = "Ep", SeriesName = "Show", Kind = "Episode" };

        var plan = _planner.Plan(item, "key", _source, TestConfiguration.ForRoot("/media/tv"));

        Assert.False(plan.IsActionable);
    }

    [Fact]
    public void MissingSourceFile_IsBlocked()
    {
        var item = new ManifestItem { Name = "Film", Container = "mkv" };

        var plan = _planner.Plan(item, "key", "/nonexistent/file.mkv", TestConfiguration.ForRoot("/media"));

        Assert.False(plan.IsActionable);
    }

    [Theory]
    [InlineData("Film: The Sequel", "Film The Sequel")]
    [InlineData("A/B", "A B")]
    [InlineData("What?", "What")]
    [InlineData("He said \"hi\"", "He said hi")]
    [InlineData("Star | Wars", "Star Wars")]
    public void SpecialCharacters_AreSanitised(string raw, string expected)
    {
        Assert.Equal(expected, ImportPlanner.Sanitize(raw));
    }

    [Fact]
    public void TrailingDotsAndSpaces_AreStripped()
    {
        // Illegal on Windows and confusing everywhere else.
        Assert.Equal("Film", ImportPlanner.Sanitize("Film... "));
    }

    [Fact]
    public void ControlCharacters_AreRemoved()
    {
        Assert.Equal("Film", ImportPlanner.Sanitize("Fil\u0001m"));
    }

    [Fact]
    public void VeryLongNames_AreTruncated()
    {
        var name = new string('x', 400);
        var sanitized = ImportPlanner.Sanitize(name);

        Assert.True(sanitized.Length <= 120, $"Expected <=120 chars but got {sanitized.Length}");
    }

    [Fact]
    public void EmptyName_IsBlocked()
    {
        var item = new ManifestItem { Name = "   ", Container = "mkv" };

        var plan = _planner.Plan(item, "key", _source, TestConfiguration.ForRoot("/media"));

        Assert.False(plan.IsActionable);
    }
}

/// <summary>
/// Tests for the media source identity mapping.
/// </summary>
/// <remarks>
/// Clients echo <c>MediaSourceInfo.Id</c> back as <c>MediaSourceId</c>, and Jellyfin parses that
/// value with <c>Guid.Parse</c> in two places
/// (Jellyfin.Api/Helpers/StreamingHelpers.cs:135 and DynamicHlsHelper.cs:337). Supplying the raw
/// 64-character cache key there threw "Guid should contain 32 digits with 4 dashes" and playback
/// failed with a fatal player error on the HLS path. These tests pin the requirement that the id
/// is always a parseable Guid, and that it is stable.
/// </remarks>
public class MediaSourceIdentityTests
{
    private const string SampleKey = "ccb8eca294f69b7e4ba5243236e9b95803d88c735363d2925017c00de92d19ce";

    [Fact]
    public void ProducesAParseableGuid()
    {
        var id = MediaSourceIdentity.ToMediaSourceId(SampleKey);

        // The exact requirement Jellyfin imposes when a client echoes the id back.
        Assert.True(Guid.TryParse(id.ToString("N"), out _));
        Assert.True(Guid.TryParse(id.ToString("D"), out _));
        Assert.NotEqual(Guid.Empty, id);
    }

    [Fact]
    public void IsDeterministic()
    {
        // Must survive a restart, and must match on every peer, or a resumed stream would resolve
        // a different source than the one PlaybackInfo advertised.
        Assert.Equal(
            MediaSourceIdentity.ToMediaSourceId(SampleKey),
            MediaSourceIdentity.ToMediaSourceId(SampleKey));
    }

    [Fact]
    public void DifferentKeysProduceDifferentIds()
    {
        var other = new string('a', 64);

        Assert.NotEqual(
            MediaSourceIdentity.ToMediaSourceId(SampleKey),
            MediaSourceIdentity.ToMediaSourceId(other));
    }

    [Fact]
    public void RawCacheKeyIsNotAValidGuid()
    {
        // Documents WHY the mapping exists: this is the value that used to be handed to Jellyfin.
        Assert.False(Guid.TryParse(SampleKey, out _));
    }

    [Fact]
    public void EmptyKeyIsRejected()
    {
        Assert.Throws<ArgumentException>(() => MediaSourceIdentity.ToMediaSourceId(string.Empty));
    }
}
