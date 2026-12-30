using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Jellyfin.Plugin.P2PShare.Channel;
using Jellyfin.Plugin.P2PShare.Manifest;

namespace Jellyfin.Plugin.P2PShare.Native;

// The element names follow MediaBrowser.XbmcMetadata's Jellyfin 12.4 parsers.
internal static class NativeNfo
{
    internal static string Movie(ManifestItem item) => Video(item, false);

    internal static string Episode(ManifestItem item) => Video(item, true);

    internal static string Series(ManifestItem item) => Parent(item, item.SeriesMetadata, true);

    internal static string Season(ManifestItem item) => Parent(item, item.SeasonMetadata, false);

    private static string Video(ManifestItem item, bool episode)
    {
        var root = new XElement(episode ? "episodedetails" : "movie");
        var qualityItem = item.MediaStreams is null || item.MediaStreams.Any(s => s is null)
            ? new ManifestItem { Kind = item.Kind, SizeBytes = item.SizeBytes, MediaStreams = item.MediaStreams?.Where(s => s is not null).ToList() ?? new() }
            : item;
        var quality = SourceQuality.From(qualityItem).Details;
        var overview = Clean(item.Overview);
        Common(root, item.Name, string.IsNullOrWhiteSpace(overview) ? quality : quality + "\n\n" + overview,
            item.ProductionYear, item.PremiereDate, item.Genres, item.Studios, item.OfficialRating,
            item.CommunityRating, item.ProviderIds, item.People);
        Add(root, "originaltitle", item.OriginalTitle);
        Add(root, "tagline", item.Tagline);
        if (episode)
        {
            AddNumber(root, "season", item.ParentIndexNumber);
            AddNumber(root, "episode", item.IndexNumber);
            AddNumber(root, "episodenumberend", item.IndexNumberEnd);
            Add(root, "showtitle", item.SeriesName);
        }

        // The parser accepts whole seconds only. Never invent subsecond precision.
        if (item.RunTimeTicks is > 0 && item.RunTimeTicks.Value % TimeSpan.TicksPerSecond == 0
            && item.RunTimeTicks.Value / TimeSpan.TicksPerSecond <= int.MaxValue)
        {
            root.Add(new XElement("fileinfo", new XElement("streamdetails", new XElement("video",
                new XElement("durationinseconds", (item.RunTimeTicks.Value / TimeSpan.TicksPerSecond).ToString(CultureInfo.InvariantCulture))))));
        }

        return root.ToString(SaveOptions.DisableFormatting);
    }

    private static string Parent(ManifestItem item, ManifestParent? parent, bool series)
    {
        var root = new XElement(series ? "tvshow" : "season");
        Common(root, parent?.Name ?? (series ? item.SeriesName : null), parent?.Overview,
            parent?.ProductionYear, parent?.PremiereDate, parent?.Genres, parent?.Studios,
            parent?.OfficialRating, parent?.CommunityRating, parent?.ProviderIds, parent?.People);
        if (!series)
        {
            AddNumber(root, "seasonnumber", item.ParentIndexNumber);
        }

        return root.ToString(SaveOptions.DisableFormatting);
    }

    private static void Common(XElement root, string? name, string? overview, int? year, DateTime? date,
        IEnumerable<string>? genres, IEnumerable<string>? studios, string? officialRating, float? rating,
        IDictionary<string, string>? ids, IEnumerable<ManifestPerson>? people)
    {
        Add(root, "title", name);
        Add(root, "plot", overview);
        if (year is > 1850 and <= 9999)
        {
            AddNumber(root, "year", year);
        }

        if (date.HasValue)
        {
            Add(root, "premiered", date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        Add(root, "mpaa", officialRating);
        if (rating is >= 0 and <= 10 && float.IsFinite(rating.Value))
        {
            Add(root, "communityrating", rating.Value.ToString("R", CultureInfo.InvariantCulture));
        }

        foreach (var genre in genres ?? Enumerable.Empty<string>()) Add(root, "genre", genre);
        foreach (var studio in studios ?? Enumerable.Empty<string>()) Add(root, "studio", studio);

        // Whitelist title providers and validate their values; never import arbitrary peer keys or paths.
        foreach (var id in (ids ?? new Dictionary<string, string>()).OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Key, StringComparer.Ordinal))
        {
            var key = id.Key?.ToLowerInvariant();
            var value = id.Value;
            if (value is null) continue;
            var valid = key switch
            {
                "imdb" => value.Length > 2 && value.StartsWith("tt", StringComparison.Ordinal) && value.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0,
                "tmdb" or "tvdb" => value.Length > 0 && value.AsSpan().IndexOfAnyExceptInRange('0', '9') < 0,
                _ => false
            };
            if (valid) root.Add(new XElement("uniqueid", new XAttribute("type", key!), value));
        }

        foreach (var person in people ?? Enumerable.Empty<ManifestPerson>())
        {
            if (person is null || string.IsNullOrWhiteSpace(Clean(person.Name))) continue;
            var kind = person.Type?.ToLowerInvariant() switch
            {
                "actor" => "Actor",
                "gueststar" => "GuestStar",
                "director" => "Director",
                "writer" => "Writer",
                "producer" => "Producer",
                _ => null
            };
            if (kind is null) continue;
            var credit = new XElement("actor");
            Add(credit, "name", person.Name);
            Add(credit, "type", kind);
            Add(credit, "role", person.Role);
            AddNumber(credit, "sortorder", person.SortOrder);
            root.Add(credit);
        }
    }

    private static void AddNumber(XElement root, string name, int? value)
    {
        if (value.HasValue) Add(root, name, value.Value.ToString(CultureInfo.InvariantCulture));
    }

    private static void Add(XElement root, string name, string? value)
    {
        var clean = Clean(value);
        if (!string.IsNullOrWhiteSpace(clean)) root.Add(new XElement(name, clean));
    }

    private static string Clean(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var result = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                result.Append(c).Append(value[++i]);
            }
            else if (XmlConvert.IsXmlChar(c))
            {
                result.Append(c);
            }
        }

        return result.ToString();
    }
}
