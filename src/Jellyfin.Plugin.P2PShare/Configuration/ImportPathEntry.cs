namespace Jellyfin.Plugin.P2PShare.Configuration;

/// <summary>
/// One configured import folder, for one media kind.
/// </summary>
/// <remarks>
/// <para>
/// A flat, public-gettable-and-settable class is what
/// <see cref="System.Xml.Serialization.XmlSerializer"/> requires; it cannot serialise a
/// <c>Dictionary&lt;string, string&gt;</c> at all. Keeping this shape is what allows the settings
/// to persist without a custom converter.
/// </para>
/// <para>
/// <see cref="Kind"/> matches the values in <c>ImportMediaKind</c>, which are the strings a peer
/// publishes in its manifest. <see cref="Path"/> is the folder a Jellyfin library of the matching
/// type already scans.
/// </para>
/// </remarks>
public class ImportPathEntry
{
    /// <summary>
    /// Gets or sets the media kind this folder receives, e.g. <c>Movie</c> or <c>Episode</c>.
    /// </summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the folder imported files of this kind are written into.
    /// </summary>
    /// <remarks>
    /// Empty means this kind is not imported at all, which is a valid configuration: the plugin
    /// leaves the download in its cache and records why, rather than filing it somewhere no
    /// library scans.
    /// </remarks>
    public string Path { get; set; } = string.Empty;
}
