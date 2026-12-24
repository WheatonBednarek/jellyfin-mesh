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
