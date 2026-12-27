using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.P2PShare.Manifest;
using MediaBrowser.Model.Dto;

namespace Jellyfin.Plugin.P2PShare.Channel;

// Labels describe the source file, independent of the client's playback settings.
internal readonly record struct SourceQuality(string Label, string Details)
{
    internal const string Prefix = "Source  ";
    internal const string OwnershipNotice = "You may already own this. ";

    internal static SourceQuality From(ManifestItem item)
    {
        var audio = item.IsAudio;
        var streams = item.MediaStreams.Where(s => s.Type == (audio ? "Audio" : "Video"));
        var stream = streams.FirstOrDefault(s => s.IsDefault) ?? streams.FirstOrDefault();
        var parts = new List<string>();
        var label = "Quality unknown";
        var codec = stream?.Codec?.ToLowerInvariant() switch
        {
            "h264" => "H.264",
            "hevc" or "h265" => "H.265",
            "mpeg2video" => "MPEG-2",
            "mpeg4" => "MPEG-4",
            "av1" or "vp9" or "vp8" or "aac" or "flac" or "alac" or "opus" or "mp3" or "vorbis"
                => stream.Codec.ToUpperInvariant(),
            _ => null
        };

        if (!audio && stream is { Width: > 0, Height: > 0 })
        {
            // A 720 pixel wide DVD rip is not 720p. Preserve both axes, including crops.
            label = FormattableString.Invariant($"{stream.Width}×{stream.Height}");
            parts.Add(FormattableString.Invariant($"{stream.Width} × {stream.Height}"));
        }
        else if (!audio)
        {
            parts.Add("Resolution unknown");
        }

        if (codec is not null)
        {
            parts.Add(codec);
        }

        if (audio)
        {
            label = codec ?? "Audio";
            if (stream?.BitDepth is > 0)
            {
                parts.Add(FormattableString.Invariant($"{stream.BitDepth}-bit"));
            }

            if (stream?.SampleRate is > 0)
            {
                var frequency = FormattableString.Invariant($"{stream.SampleRate / 1000d:0.##} kHz");
                parts.Add(frequency);
                label += " " + frequency;
            }
        }

        if (stream?.BitRate is > 0)
        {
            var rate = stream.BitRate.Value;
            var text = rate >= 1_000_000
                ? string.Create(CultureInfo.InvariantCulture, $"{rate / 1_000_000d:0.##} Mbps")
                : rate >= 1_000
                    ? string.Create(CultureInfo.InvariantCulture, $"{rate / 1_000d:0.##} kbps")
                    : string.Create(CultureInfo.InvariantCulture, $"{rate} bps");
            parts.Add(text);
            if (audio && stream.SampleRate is not > 0)
            {
                label += " " + text;
            }
        }

        if (parts.Count == 0)
        {
            parts.Add("Quality unknown");
            label = "Quality unknown";
        }

        if (stream is null && item.SizeBytes > 0)
        {
            parts.Add(item.SizeBytes >= 1L << 30
                ? FormattableString.Invariant($"{item.SizeBytes / 1073741824d:0.##} GiB")
                : FormattableString.Invariant($"{item.SizeBytes / 1048576d:0.##} MiB"));
        }

        return new SourceQuality(label, Prefix + string.Join("  ·  ", parts));
    }

    // Only the outgoing DTO is decorated. Jellyfin keeps its original IDs, titles,
    // sort keys and watch state, including items indexed before the plugin upgrade.
    internal void Apply(BaseItemDto dto, bool hideOwned)
    {
        var prefix = Label + " · ";
        if (!string.IsNullOrEmpty(dto.Name) && !dto.Name.StartsWith(prefix, StringComparison.Ordinal))
        {
            dto.Name = prefix + dto.Name;
        }

        // Respect field selection on list responses. Strip an old plugin line and
        // stale duplicate notice from previously materialized descriptions.
        if (dto.Overview is not { } text)
        {
            return;
        }

        var split = text.IndexOf("\n\n", StringComparison.Ordinal);
        if (split >= 0 && text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            text = text[(split + 2)..];
        }

        if (hideOwned && text.StartsWith(OwnershipNotice, StringComparison.Ordinal))
        {
            text = text[OwnershipNotice.Length..];
        }

        dto.Overview = Details + "\n\n" + text;
    }
}
