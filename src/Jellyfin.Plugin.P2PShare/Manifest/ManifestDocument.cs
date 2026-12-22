using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.P2PShare.Manifest;

/// <summary>
/// The full manifest a peer publishes: one round trip describing everything it will serve.
/// </summary>
public class ManifestDocument
{
    /// <summary>
    /// Gets or sets the publishing server's id.
    /// </summary>
    public string ServerId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the generation timestamp (UTC).
    /// </summary>
    public DateTime GeneratedAtUtc { get; set; }

    /// <summary>
    /// Gets or sets the advertised items.
    /// </summary>
    public List<ManifestItem> Items { get; set; } = new();
}
