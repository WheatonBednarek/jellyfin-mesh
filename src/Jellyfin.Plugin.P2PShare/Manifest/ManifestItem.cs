using System;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.P2PShare.Manifest;

/// <summary>
/// One item a peer is willing to serve, as advertised in its daily manifest.
/// </summary>
/// <remarks>
/// design-decisions §4: the manifest is one of the two genuinely new endpoints. It exists because a
/// single round trip plus a stable schema beats paging <c>GET /Items</c>, and because
/// <c>/Items</c> does not expose a content identity.
/// </remarks>
public class ManifestItem
{
    /// <summary>
    /// Gets or sets the peer's item id. Echoed back when fetching bytes.
    /// </summary>
    public string ItemId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the display name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the original title.</summary>
    public string? OriginalTitle { get; set; }

    /// <summary>Gets or sets the tagline.</summary>
    public string? Tagline { get; set; }

    /// <summary>
    /// Gets or sets the production year, used for naming on import.
    /// </summary>
    public int? ProductionYear { get; set; }

    /// <summary>
    /// Gets or sets the run time in ticks. Drives the seek bar (design-decisions §3.1).
    /// </summary>
    public long? RunTimeTicks { get; set; }

    /// <summary>
    /// Gets or sets the container, e.g. <c>mkv</c>. Matched against the client profile
    /// (design-decisions §3.1).
    /// </summary>
    public string Container { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the total size in bytes.
    /// </summary>
    public long SizeBytes { get; set; }

    /// <summary>
    /// Gets or sets the overall bitrate. Must always be populated: Jellyfin substitutes
    /// 40 Mbps when absent, causing an unintended transcode (design-decisions §3.1).
    /// </summary>
    public long? Bitrate { get; set; }

    /// <summary>
    /// Gets or sets the media streams, so the local server can decide direct-play vs
    /// transcode without probing the peer (design-decisions §3.1).
    /// </summary>
    public System.Collections.Generic.List<ManifestStream> MediaStreams { get; set; } = new();

    /// <summary>
    /// Gets or sets the provider ids (TMDb/Imdb/Tvdb), used for the duplicate badge and
    /// for scraping on import.
    /// </summary>
    public System.Collections.Generic.Dictionary<string, string> ProviderIds { get; set; } = new();

    /// <summary>
    /// Gets or sets the item kind: <c>Movie</c>, <c>Episode</c>, <c>Audio</c>, or <c>Video</c>.
    /// </summary>
    public string Kind { get; set; } = "Video";

    // Older senders classified audio files as generic Video. Only treat those as audio
    // when the stream list contains sound and no video track.
    internal bool IsAudio => string.Equals(Kind, "Audio", StringComparison.OrdinalIgnoreCase)
        || (string.Equals(Kind, "Video", StringComparison.OrdinalIgnoreCase)
            && MediaStreams.Exists(s => s.Type == "Audio")
            && !MediaStreams.Exists(s => s.Type == "Video"));

    /// <summary>
    /// Gets or sets the series name for episodes.
    /// </summary>
    public string? SeriesName { get; set; }

    /// <summary>
    /// Gets or sets the season number for episodes.
    /// </summary>
    public int? ParentIndexNumber { get; set; }

    /// <summary>
    /// Gets or sets the episode number.
    /// </summary>
    public int? IndexNumber { get; set; }

    /// <summary>Gets or sets the last episode number in a multi-episode file.</summary>
    public int? IndexNumberEnd { get; set; }

    /// <summary>Gets or sets the resolved series metadata, when available.</summary>
    public ManifestParent? SeriesMetadata { get; set; }

    /// <summary>Gets or sets the resolved season metadata, when available.</summary>
    public ManifestParent? SeasonMetadata { get; set; }

    /// <summary>
    /// Gets or sets the content identity.
    /// </summary>
    /// <remarks>
    /// design-decisions §7: Jellyfin stores no file hash, so this is a cheap identity proxy
    /// (size + relative path + mtime) used to key the manifest and dedupe across peers.
    /// A real sha256 is computed only when bytes are actually downloaded, and replaces this
    /// value as the cache key at that point.
    /// </remarks>
    public string IdentitySignature { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the real sha256, when the owner has computed it eagerly.
    /// </summary>
    /// <remarks>Empty unless <c>ShareConfig.ComputeHashEagerly</c> is enabled.</remarks>
    public string? Sha256 { get; set; }

    /// <summary>
    /// Gets or sets the peer-relative image tag, used to build a stable artwork URL.
    /// </summary>
    public string? PrimaryImageTag { get; set; }

    /// <summary>
    /// Gets or sets the peer's id for the SERIES this episode belongs to.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Needed so the receiving side can ask the peer for the series' own artwork. Jellyfin keeps a
    /// show's poster on the Series entity, not on the episodes, so an episode's <see cref="ImageTags"/>
    /// is usually empty — without this there is nothing to point a folder image at, and the grouped
    /// series folder renders blank.
    /// </para>
    /// <para>
    /// Empty for anything that is not an episode.
    /// </para>
    /// </remarks>
    public string? SeriesId { get; set; }

    /// <summary>
    /// Gets or sets the peer's image tag for the series poster.
    /// </summary>
    /// <remarks>
    /// The tag is what makes a cached image URL change when the owner replaces their artwork, so it
    /// is forwarded to the peer unchanged and included in the URL the client sees.
    /// </remarks>
    public string? SeriesImageTag { get; set; }

    /// <summary>
    /// Gets or sets the peer's id for the SEASON this episode belongs to.
    /// </summary>
    /// <remarks>
    /// Same reasoning as <see cref="SeriesId"/>: season artwork lives on the Season entity, and a
    /// season folder is otherwise synthetic on the receiving side with no artwork of its own.
    /// </remarks>
    public string? SeasonId { get; set; }

    /// <summary>
    /// Gets or sets the peer's image tag for the season poster.
    /// </summary>
    /// <remarks>
    /// Forwards the owner's tag so a client's cached image is invalidated when they change it.
    /// </remarks>
    public string? SeasonImageTag { get; set; }

    /// <summary>
    /// Gets or sets the plot summary.
    /// </summary>
    /// <remarks>
    /// Metadata travels with the manifest rather than being re-fetched from a metadata provider
    /// on the receiving side. The owning instance already has it, and it is the only side that
    /// knows which provider matched, so re-scraping would duplicate work and could match a
    /// different release.
    /// </remarks>
    public string? Overview { get; set; }

    /// <summary>
    /// Gets or sets the genres.
    /// </summary>
    public System.Collections.Generic.List<string> Genres { get; set; } = new();

    /// <summary>
    /// Gets or sets the community (audience) rating.
    /// </summary>
    public float? CommunityRating { get; set; }

    /// <summary>
    /// Gets or sets the official (certification) rating, e.g. <c>PG-13</c>.
    /// </summary>
    public string? OfficialRating { get; set; }

    /// <summary>
    /// Gets or sets the original premiere date.
    /// </summary>
    public DateTime? PremiereDate { get; set; }

    /// <summary>
    /// Gets or sets the studios.
    /// </summary>
    public System.Collections.Generic.List<string> Studios { get; set; } = new();

    /// <summary>
    /// Gets or sets the people credited on the item, for the detail page.
    /// </summary>
    public System.Collections.Generic.List<ManifestPerson> People { get; set; } = new();

    /// <summary>
    /// Gets or sets the artwork tags available on the peer, keyed by image type
    /// (Primary, Backdrop, Thumb, Logo, Banner, Art, Disc).
    /// </summary>
    /// <remarks>
    /// The tag is opaque and only meaningful to the owning server, so it is relayed unchanged
    /// and used both to fetch the image and to cache-bust it. If the owner refreshes its
    /// artwork the tag changes, and the receiving side picks up the new image automatically.
    /// </remarks>
    public System.Collections.Generic.Dictionary<string, string> ImageTags { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Metadata for a resolved series or season.</summary>
public class ManifestParent
{
    /// <summary>Gets or sets the name.</summary>
    public string? Name { get; set; }
    /// <summary>Gets or sets the overview.</summary>
    public string? Overview { get; set; }
    /// <summary>Gets or sets the production year.</summary>
    public int? ProductionYear { get; set; }
    /// <summary>Gets or sets the premiere date.</summary>
    public DateTime? PremiereDate { get; set; }
    /// <summary>Gets or sets the genres.</summary>
    public System.Collections.Generic.List<string> Genres { get; set; } = new();
    /// <summary>Gets or sets the studios.</summary>
    public System.Collections.Generic.List<string> Studios { get; set; } = new();
    /// <summary>Gets or sets the official rating.</summary>
    public string? OfficialRating { get; set; }
    /// <summary>Gets or sets the community rating.</summary>
    public float? CommunityRating { get; set; }
    /// <summary>Gets or sets provider identifiers.</summary>
    public System.Collections.Generic.Dictionary<string, string> ProviderIds { get; set; } = new();
    /// <summary>Gets or sets artwork tags.</summary>
    public System.Collections.Generic.Dictionary<string, string> ImageTags { get; set; } = new();
    /// <summary>Gets or sets the leading credits.</summary>
    public System.Collections.Generic.List<ManifestPerson> People { get; set; } = new();
}

/// <summary>
/// A credited person, carried so the detail page has cast and crew.
/// </summary>
public class ManifestPerson
{
    /// <summary>
    /// Gets or sets the person's name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the role, e.g. <c>Actor</c>, <c>Director</c>.
    /// </summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the character played, for actors.
    /// </summary>
    public string? Role { get; set; }

    /// <summary>
    /// Gets or sets the sort order, which determines billing position.
    /// </summary>
    public int? SortOrder { get; set; }
}

/// <summary>
/// A single media stream, mirroring the fields Jellyfin needs for playback decisions.
/// </summary>
public class ManifestStream
{
    /// <summary>
    /// Gets or sets the stream index. Must be a real index: <c>-1</c> reads as "unprobed"
    /// and triggers a metadata refresh (design-decisions §3.1).
    /// </summary>
    public int Index { get; set; }

    /// <summary>
    /// Gets or sets the stream type: Video, Audio, Subtitle, EmbeddedImage.
    /// </summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the codec, e.g. <c>h264</c>.
    /// </summary>
    public string? Codec { get; set; }

    /// <summary>Gets or sets the codec profile, when known.</summary>
    public string? Profile { get; set; }

    /// <summary>Gets or sets the codec level, when known.</summary>
    public double? Level { get; set; }

    /// <summary>Gets or sets the average frame rate, when known.</summary>
    public float? AverageFrameRate { get; set; }

    /// <summary>Gets or sets the real frame rate, when known.</summary>
    public float? RealFrameRate { get; set; }

    /// <summary>Gets or sets the bit depth, when known.</summary>
    public int? BitDepth { get; set; }

    /// <summary>Gets or sets the pixel format, when known.</summary>
    public string? PixelFormat { get; set; }

    /// <summary>Gets or sets the color range.</summary>
    public string? ColorRange { get; set; }
    /// <summary>Gets or sets the color space.</summary>
    public string? ColorSpace { get; set; }
    /// <summary>Gets or sets the color transfer.</summary>
    public string? ColorTransfer { get; set; }
    /// <summary>Gets or sets the color primaries.</summary>
    public string? ColorPrimaries { get; set; }

    /// <summary>Gets or sets a value indicating whether the stream is interlaced, when known.</summary>
    public bool? IsInterlaced { get; set; }

    /// <summary>Gets or sets the audio channel layout, when known.</summary>
    public string? ChannelLayout { get; set; }

    /// <summary>
    /// Gets or sets the ISO 639-2 language code.
    /// </summary>
    public string? Language { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this is the default stream.
    /// </summary>
    public bool IsDefault { get; set; }

    /// <summary>Gets or sets a value indicating whether the stream is forced.</summary>
    public bool IsForced { get; set; }
    /// <summary>Gets or sets a value indicating whether the stream is hearing impaired.</summary>
    public bool IsHearingImpaired { get; set; }
    /// <summary>Gets or sets the stream title.</summary>
    public string? Title { get; set; }

    /// <summary>
    /// Gets or sets the width, for video streams.
    /// </summary>
    public int? Width { get; set; }

    /// <summary>
    /// Gets or sets the height, for video streams.
    /// </summary>
    public int? Height { get; set; }

    /// <summary>
    /// Gets or sets the bitrate.
    /// </summary>
    public int? BitRate { get; set; }

    /// <summary>
    /// Gets or sets the channel count, for audio streams.
    /// </summary>
    public int? Channels { get; set; }

    /// <summary>
    /// Gets or sets the sample rate, for audio streams.
    /// </summary>
    public int? SampleRate { get; set; }

    /// <summary>
    /// Gets or sets the display title.
    /// </summary>
    public string? DisplayTitle { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the subtitle stream is external.
    /// </summary>
    /// <remarks>
    /// design-decisions §5 / §2: embedded subtitles only. Sidecar streams are advertised as absent
    /// because the blob route deliberately does not serve separate subtitle files.
    /// </remarks>
    public bool IsExternal { get; set; }
}
