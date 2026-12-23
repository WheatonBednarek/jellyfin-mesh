using System;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.P2PShare.Cache;

/// <summary>
/// Derives the identifiers Jellyfin requires for a cache entry.
/// </summary>
/// <remarks>
/// <para>
/// There are two distinct identities in play and conflating them breaks playback:
/// </para>
/// <list type="bullet">
/// <item>
/// The <b>cache key</b> is the content signature (a 64-character sha256). It keys the manifest,
/// the cache file, and the stream URL.
/// </item>
/// <item>
/// The <b>media source id</b> must be a <see cref="Guid"/>. Clients echo it back as
/// <c>MediaSourceId</c>, and Jellyfin parses it with <c>Guid.Parse</c> in at least two places:
/// <c>StreamingHelpers.cs:135</c> when resolving the source, and
/// <c>DynamicHlsHelper.cs:337</c> for trickplay. Supplying the raw cache key there throws
/// <c>FormatException: Guid should contain 32 digits with 4 dashes</c> and playback fails with
/// "fatal player error" — which is exactly what happened in testing.
/// </item>
/// </list>
/// <para>
/// The mapping is deterministic, so the same cache key always yields the same Guid across
/// restarts and across peers.
/// </para>
/// </remarks>
public static class MediaSourceIdentity
{
    /// <summary>
    /// Converts a cache key into a stable <see cref="Guid"/> suitable for
    /// <c>MediaSourceInfo.Id</c>.
    /// </summary>
    /// <param name="cacheKey">The content signature.</param>
    /// <returns>A deterministic Guid.</returns>
    /// <remarks>
    /// Uses the first 16 bytes of a domain-separated sha256. The cache key is already a sha256,
    /// but hashing again with a distinct prefix avoids any chance of the Guid being trivially
    /// reversible to the content hash, and keeps the derivation explicit rather than slicing
    /// the key directly.
    /// </remarks>
    public static Guid ToMediaSourceId(string cacheKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheKey);

        var material = Encoding.UTF8.GetBytes("P2PShare:MediaSourceId:" + cacheKey);
        var hash = SHA256.HashData(material);

        // RFC 4122 variant/version bits set so the value is a well-formed v4-style Guid rather
        // than an arbitrary 128-bit number; some client libraries validate this.
        hash[7] = (byte)((hash[7] & 0x0F) | 0x40);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);

        return new Guid(hash.AsSpan(0, 16));
    }

    /// <summary>
    /// Recovers a cache key from a value the client echoed back.
    /// </summary>
    /// <param name="identifier">Either the cache key itself or the derived media source id.</param>
    /// <param name="cacheKey">The resolved cache key when found.</param>
    /// <returns>True when the identifier was a usable cache key or a media source id.</returns>
    /// <remarks>
    /// The same route serves both forms because the client may send either, depending on whether
    /// it is using the value from PlaybackInfo (a Guid) or the stream path (the cache key).
    /// <para>
    /// A media source id is a one-way hash of the cache key, so it cannot be turned back into one
    /// by arithmetic. This therefore reports whether the value has the SHAPE of each form; a
    /// caller that needs the actual key must look the item up by the media source id instead.
    /// The previous implementation ignored the Guid case entirely and echoed its input, so the
    /// boolean was meaningless and an identifier was silently treated as a cache key.
    /// </para>
    /// </remarks>
    public static bool TryGetCacheKey(string identifier, out string cacheKey)
    {
        cacheKey = string.Empty;

        if (string.IsNullOrWhiteSpace(identifier))
        {
            return false;
        }

        // The documented cache-key form: 64 hex characters.
        if (CacheStore.IsWellFormedCacheKey(identifier))
        {
            cacheKey = identifier;
            return true;
        }

        // A derived media source id: a Guid in either the dashed or the 32-character "N" form.
        // It is not reversible, so no cache key can be produced — the caller must resolve it
        // against the catalogue by the media source id.
        return Guid.TryParse(identifier, out _);
    }
}
