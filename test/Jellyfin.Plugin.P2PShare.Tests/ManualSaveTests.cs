using Jellyfin.Plugin.P2PShare.Import;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

public sealed class ManualSaveTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mesh-save-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(2, null)]
    [InlineData(4, null)]
    [InlineData(3, "bad checksum")]
    public async Task RejectsInvalidTransfer(long size, string? hash)
    {
        var path = Path.Combine(_root, "Movie", "Movie.mp4");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ManualSave.PublishAsync(new MemoryStream([1, 2, 3]), _root, path, size, hash, _ => { }, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task CancellationLeavesNoPartialFile()
    {
        using var cancel = new CancellationTokenSource();
        var path = Path.Combine(_root, "Movie", "Movie.mp4");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ManualSave.PublishAsync(new MemoryStream([1]), _root, path, 1, null, _ => cancel.Cancel(), cancel.Token));
        Assert.Empty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task NeverOverwritesExistingCopy()
    {
        var path = Path.Combine(_root, "Movie", "Movie.mp4");
        await ManualSave.PublishAsync(new MemoryStream([1]), _root, path, 1, null, _ => { }, CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(() =>
            ManualSave.PublishAsync(new MemoryStream([2]), _root, path, 1, null, _ => { }, CancellationToken.None));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task RejectsLinkedDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var link = Path.Combine(_root, "Movie");
        Directory.CreateSymbolicLink(link, _root);
        await Assert.ThrowsAsync<IOException>(() =>
            ManualSave.PublishAsync(new MemoryStream([1]), _root, Path.Combine(link, "Movie.mp4"),
                1, null, _ => { }, CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(_root, "Movie.mp4")));
    }
}
