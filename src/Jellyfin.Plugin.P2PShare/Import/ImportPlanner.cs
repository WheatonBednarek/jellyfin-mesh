using System;
using System.Collections.Generic;
using System.Globalization;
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
/// HANDOFF §6.3: naming is "the messy part". Correct scraping depends on Jellyfin's conventions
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
    /// <param name="importRoot">The target library folder.</param>
    /// <returns>The plan.</returns>
    public ImportPlan Plan(ManifestItem item, string cacheKey, string sourcePath, string importRoot)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentException.ThrowIfNullOrEmpty(cacheKey);
        ArgumentException.ThrowIfNullOrEmpty(sourcePath);
        ArgumentException.ThrowIfNullOrEmpty(importRoot);

        var extension = NormalizeExtension(item.Container);
        var plan = new ImportPlan
        {
            CacheKey = cacheKey,
            SourcePath = sourcePath
        };

        if (!File.Exists(sourcePath))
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

        // A name that is absurdly long will fail on most filesystems.
        if (plan.DestinationPath.Length > 240)
        {
            plan.BlockingReason = "The generated path is too long for the filesystem.";
        }

        return plan;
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

    private static string NormalizeExtension(string? container)
    {
        if (string.IsNullOrWhiteSpace(container))
        {
            return ".mkv";
        }

        var normalized = container.TrimStart('.').ToLowerInvariant();
        return "." + normalized;
    }
}
