using System;
using System.IO;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Guards the meaning of the Complete cache state.
/// </summary>
/// <remarks>
/// A row was marked Complete purely because the byte count reached the total, before the hash was
/// verified and the file renamed off <c>.part</c>. Because the finalize path skips work for a
/// record that already says Complete, the two then disagreed permanently: a fully downloaded
/// 1.5 GB film sat as <c>.part</c> forever, never promoted and never imported, while the database
/// reported it as done. Nothing about either half looks wrong in isolation.
///
/// These tests assert the split of responsibility at the source level, because the failure is an
/// ordering property rather than a return value.
/// </remarks>
public class PromotionStateTests
{
    [Fact]
    public void ProgressRecordingNeverClaimsComplete()
    {
        var source = ReadCoordinator();

        var start = source.IndexOf("private async Task PersistProgressAsync", StringComparison.Ordinal);
        Assert.True(start >= 0, "PersistProgressAsync not found");

        var end = source.IndexOf("\n    private", start + 10, StringComparison.Ordinal);
        var body = end > start ? source[start..end] : source[start..];

        // Recording progress must not be able to assert the terminal state.
        Assert.DoesNotContain("CacheEntryState.Complete", body, StringComparison.Ordinal);
        Assert.Contains("CacheEntryState.Partial", body, StringComparison.Ordinal);
    }

    [Fact]
    public void FinalizeDoesNotTrustACompleteFlagWithoutAPromotedFile()
    {
        var source = ReadCoordinator();

        // The early return must require an existing final path, not just the Complete state.
        Assert.Contains("alreadyPromoted", source, StringComparison.Ordinal);
        Assert.Contains("File.Exists(record.FinalPath)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void BackgroundReadAheadAlsoFinalizes()
    {
        var source = ReadCoordinator();

        var start = source.IndexOf("private void QueueReadAhead", StringComparison.Ordinal);
        Assert.True(start >= 0);

        var end = source.IndexOf("\n    private ", start + 10, StringComparison.Ordinal);
        var body = end > start ? source[start..end] : source[start..];

        // A download is normally completed by the prefetch, not by the request the user made, so
        // the prefetch must finalize or files stay .part forever.
        Assert.Contains("TryFinalizeAsync", body, StringComparison.Ordinal);
    }

    private static string ReadCoordinator()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir is not null)
        {
            var candidate = Path.Combine(
                dir.FullName, "src", "Jellyfin.Plugin.P2PShare", "Cache", "StreamCoordinator.cs");

            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException("StreamCoordinator.cs not found from " + AppContext.BaseDirectory);
    }
}
