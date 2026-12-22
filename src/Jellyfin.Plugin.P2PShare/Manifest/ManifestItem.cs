using System;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.P2PShare.Manifest;

/// <summary>
/// One item a peer is willing to serve, as advertised in its daily manifest.
/// </summary>
/// <remarks>
/// HANDOFF §5: the manifest is one of the two genuinely new endpoints. It exists because a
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

    /// <summary>
    /// Gets or sets the production year, used for naming on import.
    /// </summary>
    public int? ProductionYear { get; set; }

    /// <summary>
    /// Gets or sets the run time in ticks. Drives the seek bar (HANDOFF §4.1).
    /// </summary>
    public long? RunTimeTicks { get; set; }

    /// <summary>
    /// Gets or sets the container, e.g. <c>mkv</c>. Matched against the client profile
    /// (HANDOFF §4.1).
    /// </summary>
    public string Container { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the total size in bytes.
    /// </summary>
    public long SizeBytes { get; set; }

    /// <summary>
    /// Gets or sets the overall bitrate. Must always be populated: Jellyfin substitutes
    /// 40 Mbps when absent, causing an unintended transcode (HANDOFF §4.1).
    /// </summary>
    public long? Bitrate { get; set; }

    /// <summary>
    /// Gets or sets the media streams, so the local server can decide direct-play vs
    /// transcode without probing the peer (HANDOFF §4.1).
    /// </summary>
    public System.Collections.Generic.List<ManifestStream> MediaStreams { get; set; } = new();

    /// <summary>
    /// Gets or sets the provider ids (TMDb/Imdb/Tvdb), used for the duplicate badge and
    /// for scraping on import.
    /// </summary>
    public System.Collections.Generic.Dictionary<string, string> ProviderIds { get; set; } = new();

    /// <summary>
    /// Gets or sets the item kind: <c>Movie</c>, <c>Episode</c>, or <c>Video</c>.
    /// </summary>
    public string Kind { get; set; } = "Video";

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

    /// <summary>
    /// Gets or sets the content identity.
    /// </summary>
    /// <remarks>
    /// HANDOFF §8: Jellyfin stores no file hash, so this is a cheap identity proxy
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
}

/// <summary>
/// A single media stream, mirroring the fields Jellyfin needs for playback decisions.
/// </summary>
public class ManifestStream
{
    /// <summary>
    /// Gets or sets the stream index. Must be a real index: <c>-1</c> reads as "unprobed"
    /// and triggers a metadata refresh (HANDOFF §4.1).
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

    /// <summary>
    /// Gets or sets the ISO 639-2 language code.
    /// </summary>
    public string? Language { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this is the default stream.
    /// </summary>
    public bool IsDefault { get; set; }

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
    /// HANDOFF §6 / §2: embedded subtitles only. Sidecar streams are advertised as absent
    /// because the blob route deliberately does not serve separate subtitle files.
    /// </remarks>
    public bool IsExternal { get; set; }
}
