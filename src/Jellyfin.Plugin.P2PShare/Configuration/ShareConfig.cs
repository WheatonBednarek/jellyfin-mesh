using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.P2PShare.Configuration;

/// <summary>
/// The subset of our own library we are willing to serve to peers.
/// </summary>
/// <remarks>
/// design-decisions §3.5 / §11: grant granularity stops at the library boundary. These ids go into the
/// peer's <c>UserPolicy.EnabledFolders</c>, which Jellyfin enforces server-side. Any filtering
/// the plugin does on top is a convenience layer only, never the security boundary.
/// </remarks>
public class ShareConfig
{
    /// <summary>
    /// Gets or sets a value indicating whether we serve anything at all.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Gets or sets the library (collection folder) ids we share.
    /// </summary>
    public List<Guid> LibraryIds { get; set; } = new();

    /// <summary>
    /// Gets or sets the maximum number of concurrent blob downloads we serve to peers.
    /// </summary>
    public int MaxConcurrentUploads { get; set; } = 4;

    /// <summary>Gets or sets the shared maximum upload rate in decimal Mbps; zero is unlimited.</summary>
    public int MaxUploadMbps { get; set; }

    /// <summary>Gets or sets the shared maximum rate for marked saves in decimal Mbps; zero is unlimited.</summary>
    public int MaxSaveMbps { get; set; }

    /// <summary>Gets or sets the shared maximum rate for metadata and artwork in decimal Mbps; zero is unlimited.</summary>
    public int MaxSyncMbps { get; set; }

    /// <summary>Gets or sets per-user upload policies.</summary>
    public List<PeerLimit> PeerLimits { get; set; } = new();

    /// <summary>
    /// Gets or sets a value indicating whether the content-hash is computed eagerly.
    /// </summary>
    /// <remarks>
    /// design-decisions §7 open question, resolved as "cheap identity proxy now, sha256 on download".
    /// When false (the default) the manifest carries a size+path+mtime signature and the real
    /// sha256 is computed lazily the first time a peer actually requests the bytes.
    /// </remarks>
    public bool ComputeHashEagerly { get; set; }
}

/// <summary>Upload policy for an authenticated peer user.</summary>
public class PeerLimit
{
    /// <summary>Gets or sets the Jellyfin user id.</summary>
    public Guid UserId { get; set; }

    /// <summary>Gets or sets the user's shared rate in decimal Mbps; zero is unlimited.</summary>
    public int MaxMbps { get; set; }

    /// <summary>Gets or sets a ceiling on this user's explicit saves, in Mbps.</summary>
    public int MaxSaveMbps { get; set; }

    /// <summary>Gets or sets a ceiling on this user's catalog and art traffic, in Mbps.</summary>
    public int MaxSyncMbps { get; set; }

    /// <summary>Gets or sets the user's maximum concurrent uploads; zero inherits the global limit.</summary>
    public int MaxConcurrentUploads { get; set; }

    /// <summary>Gets or sets a value indicating whether explicitly marked saves are allowed.</summary>
    public bool AllowSaves { get; set; } = true;
}
