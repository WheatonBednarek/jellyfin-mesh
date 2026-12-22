using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.P2PShare.Cache;

/// <summary>
/// Issues and validates short-lived tokens that let a transcoder read the stream endpoint.
/// </summary>
/// <remarks>
/// <para>
/// HANDOFF §4.3: a transcode makes <b>ffmpeg</b> fetch the stream URL directly, as a separate
/// process with no session of its own. The endpoint is therefore reached with no credentials,
/// and Jellyfin reports the result as:
/// </para>
/// <code>
/// [in#0] Error opening input: Server returned 401 Unauthorized (authorization failed)
/// FFmpeg exited with code 8
/// </code>
/// <para>
/// Which surfaces to the user as "Playback failed due to a fatal player error".
/// </para>
/// <para>
/// Jellyfin's own solution for the same problem is to embed the user's token in the URL
/// (DynamicHlsHelper.cs:694 builds subtitles.m3u8 with <c>&amp;ApiKey={user.GetToken()}</c>).
/// That is not usable here: a query-string token is only honoured when
/// <c>EnableLegacyAuthorization</c> is on (AuthorizationContext.cs:104-110), and an API key is
/// unacceptable because it is unconditionally an administrator (HANDOFF §4.6), which would
/// destroy the peer boundary this plugin exists to enforce.
/// </para>
/// <para>
/// So the stream route accepts a purpose-built token instead: bound to one cache key, expiring,
/// and derived from a per-install secret. It grants read access to a single already-shared file
/// and nothing else, so leaking one is far less damaging than leaking a session or an API key.
/// </para>
/// </remarks>
public sealed class StreamTokenService
{
    private readonly byte[] _secret;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamTokenService"/> class.
    /// </summary>
    /// <param name="timeProvider">Time source, injectable for tests.</param>
    public StreamTokenService(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;

        // A per-install secret. Regenerated on restart, which invalidates outstanding tokens —
        // harmless, because a token only ever lives for the duration of one transcoding job.
        _secret = RandomNumberGenerator.GetBytes(32);
    }

    /// <summary>
    /// Gets the lifetime of an issued token.
    /// </summary>
    /// <remarks>
    /// Generous enough to cover a long transcode of a large file, since ffmpeg re-reads the URL
    /// throughout the job, yet short enough that a leaked URL is not a lasting grant.
    /// </remarks>
    public static TimeSpan TokenLifetime { get; } = TimeSpan.FromHours(12);

    /// <summary>
    /// Issues a token granting read access to one cache key.
    /// </summary>
    /// <param name="cacheKey">The cache key the token is bound to.</param>
    /// <returns>An opaque token.</returns>
    public string Issue(string cacheKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheKey);

        var expires = _timeProvider.GetUtcNow().Add(TokenLifetime).ToUnixTimeSeconds();
        var payload = string.Create(
            CultureInfo.InvariantCulture,
            $"{cacheKey}:{expires}");

        var signature = Sign(payload);
        return string.Concat(payload, ":", signature);
    }

    /// <summary>
    /// Validates a token for a specific cache key.
    /// </summary>
    /// <param name="cacheKey">The cache key being requested.</param>
    /// <param name="token">The presented token, if any.</param>
    /// <param name="reason">Why validation failed, when it did.</param>
    /// <returns>True when the token authorises this cache key.</returns>
    public bool Validate(string cacheKey, string? token, out string reason)
    {
        reason = string.Empty;

        if (string.IsNullOrEmpty(token))
        {
            reason = "No stream token was supplied.";
            return false;
        }

        // Format is "<cacheKey>:<expiryUnix>:<signature>". The cache key itself is hex, so
        // splitting from the right is unambiguous.
        var lastColon = token.LastIndexOf(':');
        if (lastColon <= 0)
        {
            reason = "Malformed stream token.";
            return false;
        }

        var secondLastColon = token.LastIndexOf(':', lastColon - 1);
        if (secondLastColon <= 0)
        {
            reason = "Malformed stream token.";
            return false;
        }

        var tokenKey = token[..secondLastColon];
        var expiresText = token[(secondLastColon + 1)..lastColon];
        var signature = token[(lastColon + 1)..];

        // Bound to a single cache key: a token for one shared file cannot read another.
        if (!string.Equals(tokenKey, cacheKey, StringComparison.Ordinal))
        {
            reason = "Stream token was issued for a different item.";
            return false;
        }

        if (!long.TryParse(expiresText, NumberStyles.None, CultureInfo.InvariantCulture, out var expires))
        {
            reason = "Malformed stream token expiry.";
            return false;
        }

        if (_timeProvider.GetUtcNow().ToUnixTimeSeconds() > expires)
        {
            reason = "Stream token has expired.";
            return false;
        }

        var expected = Sign(string.Concat(tokenKey, ":", expiresText));
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(signature),
                Encoding.UTF8.GetBytes(expected)))
        {
            reason = "Stream token signature is invalid.";
            return false;
        }

        return true;
    }

    private string Sign(string payload)
    {
        using var hmac = new HMACSHA256(_secret);
        var mac = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexStringLower(mac);
    }
}
