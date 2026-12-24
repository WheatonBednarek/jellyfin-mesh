using System;
using System.IO;
using Jellyfin.Plugin.P2PShare.Import;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Tests the hardlink helper.
/// </summary>
/// <remarks>
/// design-decisions §5.3: import works by hardlinking, never moving, because moving breaks the cache
/// proxy's URL for any in-flight stream. These tests exercise the real syscalls, since the
/// whole mechanism depends on them behaving as expected on this filesystem.
/// </remarks>
public class HardLinkTests : IDisposable
{
    private readonly string _dir;

    public HardLinkTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "p2pshare-link-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void TryCreate_ProducesASecondNameForTheSameBytes()
    {
        var source = Path.Combine(_dir, "source.mkv");
        var link = Path.Combine(_dir, "link.mkv");
        File.WriteAllText(source, "hello");

        Assert.True(HardLink.TryCreate(link, source));

        Assert.True(File.Exists(link));
        Assert.Equal("hello", File.ReadAllText(link));

        // The decisive property: writing through one name is visible via the other, because
        // they are the same inode. That is what makes import free and non-destructive.
        File.AppendAllText(link, " world");
        Assert.Equal("hello world", File.ReadAllText(source));
    }

    [Fact]
    public void TryCreate_DoesNotRemoveTheOriginal()
    {
        // A move would break an in-flight stream holding the cache path (design-decisions §5.3).
        var source = Path.Combine(_dir, "source.mkv");
        var link = Path.Combine(_dir, "link.mkv");
        File.WriteAllText(source, "data");

        Assert.True(HardLink.TryCreate(link, source));
        Assert.True(File.Exists(source));
    }

    [Fact]
    public void TryCreate_ReturnsFalseForMissingSource()
    {
        var link = Path.Combine(_dir, "link.mkv");

        Assert.False(HardLink.TryCreate(link, Path.Combine(_dir, "nope.mkv")));
        Assert.False(File.Exists(link));
    }

    [Fact]
    public void CanLinkInto_IsTrueWithinOneDirectory()
    {
        var source = Path.Combine(_dir, "source.mkv");
        File.WriteAllText(source, "data");

        Assert.True(HardLink.CanLinkInto(source, _dir));
    }

    [Fact]
    public void CanLinkInto_CleansUpItsProbeFile()
    {
        // The probe must not leave litter in the user's media folder.
        var source = Path.Combine(_dir, "source.mkv");
        File.WriteAllText(source, "data");

        HardLink.CanLinkInto(source, _dir);

        var leftovers = Directory.GetFiles(_dir, ".p2pshare-linkprobe-*");
        Assert.Empty(leftovers);
    }

    [Fact]
    public void CanLinkInto_IsFalseForMissingSource()
    {
        Assert.False(HardLink.CanLinkInto(Path.Combine(_dir, "nope.mkv"), _dir));
    }

    [Fact]
    public void CanLinkInto_IsFalseForMissingDirectory()
    {
        var source = Path.Combine(_dir, "source.mkv");
        File.WriteAllText(source, "data");

        Assert.False(HardLink.CanLinkInto(source, Path.Combine(_dir, "does-not-exist")));
    }
}
