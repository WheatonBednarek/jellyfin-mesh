using System;
using System.Collections.Generic;
using System.Globalization;
using Jellyfin.Plugin.P2PShare.Configuration;
using System.IO;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.P2PShare.Manifest;

namespace Jellyfin.Plugin.P2PShare.Import;

/// <summary>
/// The planned destination for an imported item, before anything touches disk.
/// </summary>
public class ImportPlan
{
    /// <summary>Gets or sets the cache key being imported.</summary>
    public string CacheKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the source file inside the cache.</summary>
    public string SourcePath { get; set; } = string.Empty;

    /// <summary>Gets or sets the destination file path.</summary>
    public string DestinationPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the destination folder.</summary>
    public string DestinationFolder { get; set; } = string.Empty;

    /// <summary>Gets or sets why this plan cannot proceed, if it cannot.</summary>
    public string? BlockingReason { get; set; }

    /// <summary>Gets or sets a value indicating whether the plan is actionable.</summary>
    public bool IsActionable => string.IsNullOrEmpty(BlockingReason);
}

/// <summary>
/// Decides where an item would land, without moving anything.
/// </summary>
/// <remarks>
/// design-decisions §5.3: naming is "the messy part". Correct scraping depends on Jellyfin's conventions
/// (<c>Some Film (1999)/Some Film (1999).mkv</c>; TV needs <c>Season 01/S01E02.ext</c>), so this
/// type produces a plan that a dry-run view can show <em>before</em> committing.
/// </remarks>
public sealed class ImportPlanner
{
    /// <summary>
    /// Characters that are unsafe in a path segment on at least one supported platform.
    /// </summary>
    private static readonly char[] InvalidChars = ['/', '\\', ':', '*', '?', '"', '<', '>', '|'];

    /// <summary>
    /// Builds an import plan for an item.
    /// </summary>
    /// <param name="item">The manifest item.</param>
    /// <param name="cacheKey">Its cache key.</param>
    /// <param name="sourcePath">The complete cache file.</param>
    /// <param name="configuration">Plugin configuration, supplying the per-type import folders.</param>
    /// <returns>The plan.</returns>
    /// <remarks>
    /// The destination root is chosen by the item's media kind. Jellyfin libraries are typed, so a
    /// film and an episode belong in different libraries and therefore different folders; filing
    /// both under one root puts one of them where nothing scans it correctly.
    /// </remarks>
    public ImportPlan Plan(
        ManifestItem item,
        string cacheKey,
        string sourcePath,
        PluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentException.ThrowIfNullOrEmpty(cacheKey);
        ArgumentException.ThrowIfNullOrEmpty(sourcePath);
        ArgumentNullException.ThrowIfNull(configuration);

        return Build(item, cacheKey, sourcePath, configuration);
    }

    // Manual saves need to show the final name before downloading anything.
    internal static ImportPlan Preview(StoredManifestItem row, string root)
        => Build(row.Item, row.CacheKey, string.Empty, new PluginConfiguration
        {
            ImportPaths = [new ImportPathEntry { Kind = row.Kind, Path = root }]
        });

    private static ImportPlan Build(ManifestItem item, string cacheKey, string sourcePath, PluginConfiguration configuration)
    {
        var plan = new ImportPlan
        {
            CacheKey = cacheKey,
            SourcePath = sourcePath
        };

        var importRoot = configuration.GetImportPath(item.Kind);
        if (importRoot is null)
        {
            // No folder configured for this kind. Blocking is the correct outcome: importing
            // somewhere arbitrary would place the file where no library scans it, which looks
            // like a lost download.
            plan.BlockingReason = string.Create(
                CultureInfo.InvariantCulture,
                $"No import folder is configured for '{item.Kind}' items.");
            return plan;
        }

        var extension = NormalizeExtension(item.Container);
        plan = new ImportPlan
        {
            CacheKey = cacheKey,
            SourcePath = sourcePath
        };

        if (sourcePath.Length > 0 && !File.Exists(sourcePath))
        {
            plan.BlockingReason = "The cached file is not present.";
            return plan;
        }

        var safeName = Sanitize(item.Name);
        if (string.IsNullOrWhiteSpace(safeName))
        {
            plan.BlockingReason = "The item has no usable name.";
            return plan;
        }

        string folder;
        string fileName;

        if (string.Equals(item.Kind, "Episode", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(item.SeriesName))
            {
                plan.BlockingReason = "An episode without a series name cannot be filed as TV.";
                return plan;
            }

            var series = Sanitize(item.SeriesName);
            if (!item.ParentIndexNumber.HasValue || !item.IndexNumber.HasValue)
            {
                plan.BlockingReason = "An episode without season and episode numbers cannot be named.";
                return plan;
            }

            folder = Path.Combine(
                importRoot,
                series,
                string.Create(CultureInfo.InvariantCulture, $"Season {item.ParentIndexNumber.Value:D2}"));

            fileName = string.Create(
                CultureInfo.InvariantCulture,
                $"{series} S{item.ParentIndexNumber.Value:D2}E{item.IndexNumber.Value:D2}{extension}");
        }
        else
        {
            // Movies: "Name (Year)/Name (Year).ext"
            var display = item.ProductionYear.HasValue
                ? string.Create(CultureInfo.InvariantCulture, $"{safeName} ({item.ProductionYear.Value})")
                : safeName;

            folder = Path.Combine(importRoot, display);
            fileName = display + extension;
        }

        plan.DestinationFolder = folder;
        plan.DestinationPath = Path.Combine(folder, fileName);

        // Defence in depth. Every component above is sanitised, but this asserts the COMPOSED
        // result is genuinely inside the import root rather than trusting that each step stayed
        // well behaved. A peer-influenced path escaping the library is the worst outcome this
        // component can produce, so it is verified here rather than assumed.
        if (!IsInside(plan.DestinationPath, importRoot))
        {
            plan.BlockingReason = "The generated path would fall outside the import folder.";
            plan.DestinationPath = string.Empty;
            return plan;
        }

        // A name that is absurdly long will fail on most filesystems.
        if (plan.DestinationPath.Length > 240)
        {
            plan.BlockingReason = "The generated path is too long for the filesystem.";
        }

        return plan;
    }

    /// <summary>
    /// Determines whether a path lies inside a directory, without prefix confusion.
    /// </summary>
    /// <param name="candidate">The candidate path.</param>
    /// <param name="root">The containing directory.</param>
    /// <returns>True when the candidate is the root or genuinely beneath it.</returns>
    private static bool IsInside(string candidate, string root)
    {
        try
        {
            var normalizedRoot = Path.GetFullPath(root)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var normalizedCandidate = Path.GetFullPath(candidate);

            if (normalizedRoot.Length == 0)
            {
                return false;
            }

            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            return normalizedCandidate.Equals(normalizedRoot, comparison)
                || normalizedCandidate.StartsWith(
                    normalizedRoot + Path.DirectorySeparatorChar,
                    comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            // An unparseable path is not a safe path.
            return false;
        }
    }

    /// <summary>
    /// Strips characters that break path handling, and normalises whitespace.
    /// </summary>
    /// <param name="name">Raw name.</param>
    /// <returns>A filesystem-safe name.</returns>
    public static string Sanitize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (char.IsControl(ch))
            {
                // Control characters are invisible; dropping them outright avoids turning
                // "Film" into "Fil m". They must never reach a filename.
                continue;
            }

            if (Array.IndexOf(InvalidChars, ch) >= 0)
            {
                // Filesystem-reserved characters do act as separators, so a space is right here.
                builder.Append(' ');
            }
            else
            {
                builder.Append(ch);
            }
        }

        var collapsed = new StringBuilder(builder.Length);
        var lastWasSpace = false;
        foreach (var ch in builder.ToString())
        {
            var isSpace = char.IsWhiteSpace(ch);
            if (isSpace && lastWasSpace)
            {
                continue;
            }

            collapsed.Append(isSpace ? ' ' : ch);
            lastWasSpace = isSpace;
        }

        // Trailing dots and spaces are illegal or dangerous on Windows.
        var result = collapsed.ToString().Trim().TrimEnd('.', ' ');
        return result.Length > 120 ? result[..120].TrimEnd('.', ' ') : result;
    }

    /// <summary>
    /// Containers this plugin will create files for.
    /// </summary>
    /// <remarks>
    /// An ALLOWLIST, not a passthrough. The container string comes from the peer's manifest, and
    /// the previous implementation merely lowercased it: a peer advertising
    /// <c>container = "mkv/../../../../tmp/pwned"</c> produced the extension
    /// <c>.mkv/../../../../tmp/pwned</c>, which <see cref="Path.Combine(string, string)"/> resolves
    /// to a path OUTSIDE the import folder. <c>Sanitize</c> already strips separators from the
    /// item NAME, so the extension was the one remaining peer-controlled path segment.
    /// </remarks>
    private static readonly HashSet<string> AllowedContainers = new(StringComparer.OrdinalIgnoreCase)
    {
        "mkv", "mp4", "m4v", "avi", "mov", "ts", "m2ts", "webm", "wmv", "flv", "mpg", "mpeg",
        "mp3", "flac", "m4a", "aac", "ogg", "opus", "wav", "wma"
    };

    /// <summary>
    /// Maps a peer-advertised container to a safe file extension.
    /// </summary>
    /// <param name="container">The container string from the manifest.</param>
    /// <returns>A dot-prefixed extension from the allowlist, or <c>.mkv</c>.</returns>
    private static string NormalizeExtension(string? container)
    {
        if (string.IsNullOrWhiteSpace(container))
        {
            return ".mkv";
        }

        var normalized = container.Trim().TrimStart('.').ToLowerInvariant();

        // Anything not on the list falls back to the default rather than being trusted. Untrusted
        // input must never become a path segment, and the default is also the safe content type
        // for Jellyfin to assume.
        return AllowedContainers.Contains(normalized) ? "." + normalized : ".mkv";
    }
}
