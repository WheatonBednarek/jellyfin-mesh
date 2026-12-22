using System;
using Jellyfin.Plugin.P2PShare.Cache;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Tests for the single-item stream token.
/// </summary>
/// <remarks>
/// This token is what lets a transcoder (ffmpeg) read the stream endpoint when it has no session
/// of its own. It is the one place where the stream route accepts an unauthenticated request, so
/// its binding and lifetime properties are asserted explicitly rather than assumed.
/// </remarks>
public class StreamTokenServiceTests
{
    private const string KeyA = "aaaa1111bbbb2222cccc3333dddd4444eeee5555ffff6666aaaa7777bbbb8888";
    private const string KeyB = "9999888877776666555544443333222211110000aaaabbbbccccddddeeeeffff";

    [Fact]
    public void ValidTokenForItsOwnKeyIsAccepted()
    {
        var service = new StreamTokenService();
        var token = service.Issue(KeyA);

        Assert.True(service.Validate(KeyA, token, out var reason), reason);
    }

    [Fact]
    public void TokenIsRejectedForADifferentItem()
    {
        // The critical property: a token for one shared file must not unlock another.
        var service = new StreamTokenService();
        var token = service.Issue(KeyA);

        Assert.False(service.Validate(KeyB, token, out var reason));
        Assert.Contains("different item", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MissingTokenIsRejected()
    {
        var service = new StreamTokenService();

        Assert.False(service.Validate(KeyA, null, out _));
        Assert.False(service.Validate(KeyA, string.Empty, out _));
    }

    [Fact]
    public void TamperedSignatureIsRejected()
    {
        var service = new StreamTokenService();
        var token = service.Issue(KeyA);

        // Flip the final character of the signature.
        var last = token[^1];
        var tampered = token[..^1] + (last == 'a' ? 'b' : 'a');

        Assert.False(service.Validate(KeyA, tampered, out var reason));
        Assert.Contains("signature", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TamperedItemBindingIsRejected()
    {
        // An attacker who swaps the key prefix must not gain access, because the signature
        // covers the key as well as the expiry.
        var service = new StreamTokenService();
        var token = service.Issue(KeyA);
        var forged = KeyB + token[KeyA.Length..];

        Assert.False(service.Validate(KeyB, forged, out _));
    }

    [Fact]
    public void ExpiredTokenIsRejected()
    {
        // Drive time forward past the lifetime without sleeping.
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(start);
        var service = new StreamTokenService(clock);

        var token = service.Issue(KeyA);
        Assert.True(service.Validate(KeyA, token, out _));

        clock.Advance(StreamTokenService.TokenLifetime + TimeSpan.FromSeconds(1));
        Assert.False(service.Validate(KeyA, token, out var reason));
        Assert.Contains("expired", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TokenFromAnotherInstanceIsRejected()
    {
        // Secrets are per-install, so a token minted elsewhere must not be honoured.
        var mine = new StreamTokenService();
        var theirs = new StreamTokenService();

        Assert.False(mine.Validate(KeyA, theirs.Issue(KeyA), out var reason));
        Assert.Contains("signature", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MalformedTokensAreRejectedWithoutThrowing()
    {
        var service = new StreamTokenService();

        foreach (var bad in new[] { "garbage", ":", "a:", ":b", "a:b", ":::", KeyA + ":notanumber:deadbeef" })
        {
            Assert.False(service.Validate(KeyA, bad, out _));
        }
    }

    [Fact]
    public void EmptyKeyCannotBeIssued()
    {
        var service = new StreamTokenService();

        Assert.Throws<ArgumentException>(() => service.Issue(string.Empty));
    }

    /// <summary>
    /// A controllable clock so expiry can be tested without waiting.
    /// </summary>
    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;

        public FakeTimeProvider(DateTimeOffset start) => _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now = _now.Add(by);
    }
}
