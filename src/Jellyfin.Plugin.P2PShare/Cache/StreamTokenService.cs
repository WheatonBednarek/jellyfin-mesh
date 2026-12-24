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
/// design-decisions §3.3: a transcode makes <b>ffmpeg</b> fetch the stream URL directly, as a separate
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
/// unacceptable because it is unconditionally an administrator (design-decisions §3.5), which would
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
    /// Long enough to cover a transcode of a large file, since ffmpeg re-reads the URL throughout
    /// the job, yet short enough that a leaked URL is not a lasting grant. Jellyfin re-requests
    /// media info at the start of every playback, so a fresh token is issued each time and a long
    /// window buys nothing.
    /// </remarks>
    public static TimeSpan TokenLifetime { get; } = TimeSpan.FromHours(2);

    /// <summary>
    /// Domain-separation tag for stream tokens.
    /// </summary>
    private const string StreamPurpose = "stream";

    /// <summary>
    /// Domain-separation tag for image tokens.
    /// </summary>
    private const string ImagePurpose = "image";

    /// <summary>
    /// Separator used inside the signed payload.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A field separator must satisfy two conflicting requirements, and getting this wrong broke
    /// playback once already:
    /// </para>
    /// <list type="number">
    /// <item>It must be impossible for a field to contain it, so no field can be shifted into its
    /// neighbour's position — the signing ambiguity a plain colon join invites.</item>
    /// <item>It must survive a URL query string. The first attempt used a unit separator
    /// (<c>U+001F</c>), which is a CONTROL character: it has to be percent-encoded to travel in a
    /// query, and the server's query parsing then yields a token whose body no longer matches the
    /// one that was signed. The transcoder received a flat <c>401</c> and ffmpeg exited with code
    /// 254 — playback failed for every item.</item>
    /// </list>
    /// <para>
    /// A tilde satisfies both: no cache key, item id, image type or tag can contain one, and it is
    /// an unreserved character in a query string, so it round-trips untouched.
    /// </para>
    /// </remarks>
    private const char FieldSeparator = '~';

    /// <summary>
    /// Issues a token granting read access to one cache key.
    /// </summary>
    /// <param name="cacheKey">The cache key the token is bound to.</param>
    /// <returns>An opaque token.</returns>
    public string Issue(string cacheKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheKey);

        return IssuePayload(string.Concat(StreamPurpose, FieldSeparator, cacheKey));
    }

    /// <summary>
    /// Issues a token granting read access to one peer image.
    /// </summary>
    /// <param name="peerServerId">The owning peer's server id.</param>
    /// <param name="itemId">The peer's item id.</param>
    /// <param name="imageType">The canonical image type.</param>
    /// <param name="tag">The image tag, when one was supplied.</param>
    /// <returns>An opaque token.</returns>
    /// <remarks>
    /// Bound to the exact resource the image route fetches. The previous design signed only a
    /// cache key that the caller supplied alongside the token, so the token constrained nothing:
    /// replaying a leaked URL with a different item id still succeeded.
    /// </remarks>
    public string IssueImage(string peerServerId, string itemId, string imageType, string? tag)
    {
        ArgumentException.ThrowIfNullOrEmpty(peerServerId);
        ArgumentException.ThrowIfNullOrEmpty(itemId);
        ArgumentException.ThrowIfNullOrEmpty(imageType);

        return IssuePayload(string.Concat(
            ImagePurpose,
            FieldSeparator,
            peerServerId,
            FieldSeparator,
            itemId,
            FieldSeparator,
            imageType,
            FieldSeparator,
            tag ?? string.Empty));
    }

    /// <summary>
    /// Issues a token over an already-composed, purpose-tagged payload body.
    /// </summary>
    /// <param name="body">The payload body, excluding the expiry.</param>
    /// <returns>The opaque token.</returns>
    private string IssuePayload(string body)
    {
        var expires = _timeProvider.GetUtcNow().Add(TokenLifetime).ToUnixTimeSeconds();
        var payload = string.Concat(
            body,
            FieldSeparator,
            expires.ToString(CultureInfo.InvariantCulture));

        var signature = Sign(payload);
        return string.Concat(payload, FieldSeparator, signature);
    }

    /// <summary>
    /// Validates a token for a specific cache key.
    /// </summary>
    /// <param name="cacheKey">The cache key being requested.</param>
    /// <param name="token">The presented token, if any.</param>
    /// <param name="reason">Why validation failed, when it did.</param>
    /// <returns>True when the token authorises this cache key.</returns>
    public bool Validate(string cacheKey, string? token, out string reason)
        => ValidatePayload(
            string.Concat(StreamPurpose, FieldSeparator, cacheKey),
            token,
            "Stream token was issued for a different item.",
            out reason);

    /// <summary>
    /// Validates a token for a specific peer image.
    /// </summary>
    /// <param name="peerServerId">The peer's server id.</param>
    /// <param name="itemId">The peer's item id.</param>
    /// <param name="imageType">The canonical image type.</param>
    /// <param name="tag">The image tag, when one was supplied.</param>
    /// <param name="token">The presented token, if any.</param>
    /// <param name="reason">Why validation failed, when it did.</param>
    /// <returns>True when the token authorises exactly this image.</returns>
    public bool ValidateImage(
        string peerServerId,
        string itemId,
        string imageType,
        string? tag,
        string? token,
        out string reason)
        => ValidatePayload(
            string.Concat(
                ImagePurpose,
                FieldSeparator,
                peerServerId,
                FieldSeparator,
                itemId,
                FieldSeparator,
                imageType,
                FieldSeparator,
                tag ?? string.Empty),
            token,
            "Image token was issued for a different image.",
            out reason);

    /// <summary>
    /// Validates a token against an expected, purpose-tagged payload body.
    /// </summary>
    /// <param name="expectedBody">The payload body this request should be authorised for.</param>
    /// <param name="token">The presented token.</param>
    /// <param name="mismatchReason">Reason text for a body mismatch.</param>
    /// <param name="reason">Why validation failed, when it did.</param>
    /// <returns>True when the token is valid for the expected body.</returns>
    private bool ValidatePayload(string expectedBody, string? token, string mismatchReason, out string reason)
    {
        reason = string.Empty;

        if (string.IsNullOrEmpty(token))
        {
            reason = "No stream token was supplied.";
            return false;
        }

        // Format is "<body><US><expiryUnix><US><signature>". Splitting from the right is
        // unambiguous because the separator cannot appear in a signature or an expiry.
        var lastSeparator = token.LastIndexOf(FieldSeparator);
        if (lastSeparator <= 0)
        {
            reason = "Malformed stream token.";
            return false;
        }

        var secondLastSeparator = token.LastIndexOf(FieldSeparator, lastSeparator - 1);
        if (secondLastSeparator <= 0)
        {
            reason = "Malformed stream token.";
            return false;
        }

        var tokenBody = token[..secondLastSeparator];
        var expiresText = token[(secondLastSeparator + 1)..lastSeparator];
        var signature = token[(lastSeparator + 1)..];

        // Bound to one exact resource: a token for one file or image cannot read another, and a
        // token minted for the stream route can never be replayed against the image route.
        if (!string.Equals(tokenBody, expectedBody, StringComparison.Ordinal))
        {
            reason = mismatchReason;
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

        var expected = Sign(string.Concat(tokenBody, FieldSeparator, expiresText));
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
