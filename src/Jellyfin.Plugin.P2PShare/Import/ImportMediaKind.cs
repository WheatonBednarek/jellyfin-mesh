namespace Jellyfin.Plugin.P2PShare.Import;

/// <summary>
/// The media kinds this plugin can import, as they appear in a peer's manifest.
/// </summary>
/// <remarks>
/// <para>
/// These are the exact strings <c>ShareService.ClassifyKind</c> publishes, so a manifest from any
/// peer uses the same vocabulary. They double as the keys of the per-type import path map, which
/// means a typo would silently disable importing for that type rather than fail loudly — hence
/// constants rather than string literals at each use.
/// </para>
/// <para>
/// <c>Other</c> is the catch-all for anything this build does not understand. It has no import
/// path of its own and is never guessed into one: a kind we do not recognise cannot be filed
/// correctly, and putting the file somewhere arbitrary is worse than leaving it cached.
/// </para>
/// </remarks>
public static class ImportMediaKind
{
    /// <summary>A film.</summary>
    public const string Movie = "Movie";

    /// <summary>An episode of a series.</summary>
    public const string Episode = "Episode";

    /// <summary>Anything else the peer advertises, which this plugin does not file.</summary>
    public const string Other = "Video";

    /// <summary>
    /// Gets every kind the settings page offers a path for, in display order.
    /// </summary>
    /// <remarks>
    /// The single source of truth for the settings UI. A kind absent here is not configurable and
    /// so can never be imported.
    /// </remarks>
    public static IReadOnlyList<(string Kind, string Label)> Configurable { get; } = new[]
    {
        (Movie, "Movies"),
        (Episode, "TV shows")
    };
}
