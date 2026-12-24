using System;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.P2PShare.Manifest;

/// <summary>
/// Builds content-identity keys for shared items.
/// </summary>
/// <remarks>
/// <para>
/// design-decisions §7 left the content-hash question open: Jellyfin stores no file hash on
/// <c>BaseItem</c> (only <c>ProviderIds</c>; the ETag is just <c>DateLastSaved</c>), so a real
/// sha256 means reading every shared file. Hashing a large library eagerly is an expensive,
/// IO-bound first run.
/// </para>
/// <para>
/// Resolved strategy: the manifest carries a <em>cheap identity proxy</em> —
/// size + relative path + mtime — which is enough to key the manifest, detect changes, and
/// dedupe identical files across peers without reading any content. A real sha256 is computed
/// lazily the first time bytes are actually downloaded, and from then on the cache is keyed by
/// the true content hash.
/// </para>
/// </remarks>
public static class ContentIdentity
{
    /// <summary>
    /// Computes the cheap identity proxy for a file.
    /// </summary>
    /// <param name="relativePath">Path relative to the library root, so moves do not alias.</param>
    /// <param name="sizeBytes">File size in bytes.</param>
    /// <param name="lastWriteUtc">Last write time, truncated to seconds.</param>
    /// <returns>A stable hex signature.</returns>
    public static string ComputeSignature(string relativePath, long sizeBytes, DateTime lastWriteUtc)
    {
        ArgumentNullException.ThrowIfNull(relativePath);

        // Truncate to seconds: filesystem mtime resolution varies, and sub-second noise
        // would make every manifest pull look like a change.
        var stamp = new DateTimeOffset(lastWriteUtc, TimeSpan.Zero).ToUnixTimeSeconds();
        var material = string.Concat(
            sizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "\n",
            relativePath.Replace('\\', '/'),
            "\n",
            stamp.ToString(System.Globalization.CultureInfo.InvariantCulture));

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return Convert.ToHexStringLower(bytes);
    }

    /// <summary>
    /// Computes the true sha256 of a file's contents.
    /// </summary>
    /// <param name="path">Absolute path to read.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Lowercase hex sha256.</returns>
    /// <remarks>
    /// Normally called only when bytes are genuinely needed (the first download), so a large
    /// library does not pay for hashing up front. The exception is an explicit opt-in: when
    /// <c>Share.ComputeHashEagerly</c> is set, the manifest build calls this per item, which is
    /// exactly the up-front cost the default avoids.
    /// </remarks>
    public static async System.Threading.Tasks.Task<string> ComputeSha256Async(
        string path,
        System.Threading.CancellationToken cancellationToken)
    {
        await using var stream = new System.IO.FileStream(
            path,
            System.IO.FileMode.Open,
            System.IO.FileAccess.Read,
            System.IO.FileShare.Read,
            bufferSize: 1024 * 1024,
            System.IO.FileOptions.Asynchronous | System.IO.FileOptions.SequentialScan);

        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }
}
