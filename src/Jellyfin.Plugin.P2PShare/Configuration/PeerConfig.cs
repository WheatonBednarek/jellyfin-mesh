using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.P2PShare.Configuration;

/// <summary>
/// A remote Jellyfin instance we share with, and the credentials used to reach it.
/// </summary>
/// <remarks>
/// Secrets live only in this file (see design-decisions §8). The file is written with restrictive
/// permissions by <see cref="Storage.PluginPaths"/>.
/// </remarks>
public class PeerConfig
{
    /// <summary>
    /// Gets or sets the peer's Jellyfin server id. Stable identity for this peer.
    /// </summary>
    public string ServerId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the display name shown in the UI (e.g. "Alice").
    /// </summary>
    /// <remarks>
    /// design-decisions §6: never surface the word "channel". This renders as "Alice's Library".
    /// </remarks>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the peer base URL, e.g. <c>https://alice.example:8920</c>.
    /// </summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the dedicated non-admin username granted to us by the peer.
    /// </summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the password for <see cref="Username"/>.
    /// </summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the stable, distinct device id used when authenticating.
    /// </summary>
    /// <remarks>
    /// design-decisions §3.5: one token per (UserId, DeviceId) — a shared constant makes peers evict
    /// each other's sessions. Derived from our own server id, not the peer's.
    /// </remarks>
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the cached access token. Tokens never expire (design-decisions §3.5).
    /// </summary>
    public string AccessToken { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether this peer is used at all.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets the last save policy advertised by the owner.</summary>
    public bool OwnerAllowsSaves { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether completed watches auto-import (design-decisions §5.3).
    /// </summary>
    public bool AutoImport { get; set; }

    /// <summary>
    /// Gets or sets the maximum number of bytes we will auto-import from this peer.
    /// </summary>
    /// <remarks>
    /// design-decisions §5.3: auto-import consumes permanent storage. Without a cap a 100 GB cache
    /// limit silently becomes a full disk.
    /// </remarks>
    public long AutoImportSizeCapBytes { get; set; } = 50L * 1024 * 1024 * 1024;

    /// <summary>
    /// Gets or sets a value indicating whether the "you may already own this" badge is shown.
    /// </summary>
    /// <remarks>design-decisions §5.4: the badge defaults on, but hiding never does.</remarks>
    public bool ShowDuplicateBadge { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether items we already own are hidden.
    /// </summary>
    /// <remarks>Existing settings are preserved. The dashboard preselects hiding for a new peer.</remarks>
    public bool HideOwnedItems { get; set; }

}
