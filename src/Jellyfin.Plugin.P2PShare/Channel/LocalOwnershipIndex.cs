using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.P2PShare.Manifest;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;

namespace Jellyfin.Plugin.P2PShare.Channel;

// A fresh index for one folder request. It is never kept across library changes.
internal sealed class LocalOwnershipIndex
{
    private const int PageSize = 256;
    private static readonly BaseItemKind[] MediaTypes = { BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.Video };

    // Other supported providers can identify an entire show or season on an episode.
    private static readonly HashSet<string> EpisodeProviders = new(StringComparer.OrdinalIgnoreCase) { "Imdb", "Tmdb", "Tvdb" };
    private static readonly HashSet<string> TrackProviders = new(StringComparer.OrdinalIgnoreCase) { "MusicBrainzTrack", "MusicBrainzReleaseTrack" };
    private readonly Dictionary<string, List<BaseItem>> _matches = new(StringComparer.OrdinalIgnoreCase);

    internal LocalOwnershipIndex(
        IEnumerable<ManifestItem> remoteItems,
        Func<InternalItemsQuery, IReadOnlyList<BaseItem>> query,
        IEnumerable<string> importedPaths,
        Func<string, BaseItem?> findByPath,
        Func<string?, bool>? excluded = null)
    {
        var remotes = new List<ManifestItem>();
        foreach (var item in remoteItems)
        {
            var kind = Kind(item);
            var matchable = false;
            foreach (var (key, value) in TitleIds(item.ProviderIds, kind))
            {
                _matches.TryAdd(Id(kind, key, value), []);
                matchable = true;
            }

            if (TitleKey(item) is { } title)
            {
                _matches.TryAdd(title, []);
                matchable = true;
            }

            if (matchable)
            {
                remotes.Add(item);
            }
        }

        if (remotes.Count == 0)
        {
            return;
        }

        BaseItemKind[] types = remotes.Any(item => item.IsAudio) ? [.. MediaTypes, BaseItemKind.Audio] : MediaTypes;
        if (remotes.Count == 1)
        {
            // Try indexed provider lookups first. A local copy can lack IDs even when the
            // peer has them, so narrow the fallback query by year or episode numbers.
            var remote = remotes[0];
            foreach (var (key, value) in TitleIds(remote.ProviderIds, Kind(remote)))
            {
                Scan(q => q.HasAnyProviderId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [key] = value });
                if (Find(remote) is not null)
                {
                    return;
                }
            }

            if (TitleKey(remote) is not null)
            {
                if (IsEpisode(remote))
                {
                    Scan(q =>
                    {
                        q.ParentIndexNumber = remote.ParentIndexNumber;
                        q.IndexNumber = remote.IndexNumber;
                    });
                }
                else if (remote.ProductionYear is int year)
                {
                    Scan(q => q.Years = [year]);
                }
            }
        }
        else
        {
            Scan();
        }

        // A library lookup can omit an imported item that is not yet indexed. Resolve each
        // imported path at most once and only while a remote title remains unmatched.
        if (remotes.Any(item => Find(item) is null))
        {
            foreach (var path in importedPaths)
            {
                if (findByPath(path) is { } local)
                {
                    if (excluded?.Invoke(local.Path) != true)
                    {
                        Add(local);
                    }
                }
            }
        }

        void Scan(Action<InternalItemsQuery>? filter = null)
        {
            for (var start = 0; ; start += PageSize)
            {
                var request = new InternalItemsQuery
                {
                    IncludeItemTypes = types,
                    Recursive = true,
                    StartIndex = start,
                    Limit = PageSize
                };
                filter?.Invoke(request);
                var page = query(request);
                foreach (var local in page)
                {
                    if (excluded?.Invoke(local.Path) != true)
                    {
                        Add(local);
                    }
                }

                if (page.Count < PageSize || remotes.All(item => Find(item) is not null))
                {
                    break;
                }
            }
        }
    }

    internal BaseItem? Find(ManifestItem item)
    {
        var kind = Kind(item);
        var hasId = false;
        foreach (var (key, value) in TitleIds(item.ProviderIds, kind))
        {
            hasId = true;
            if (_matches.TryGetValue(Id(kind, key, value), out var candidates)
                && candidates.FirstOrDefault(local => Compatible(item, local)) is { } match)
            {
                return match;
            }
        }

        // Even identical titles and years cannot override two independently identified releases.
        if (TitleKey(item) is { } title && _matches.TryGetValue(title, out var titles))
        {
            return titles.FirstOrDefault(local => !hasId || !TitleIds(local.ProviderIds, kind).Any());
        }

        return null;
    }

    private void Add(BaseItem item)
    {
        if (item is not (Video or Audio) || item.ChannelId != Guid.Empty || item.IsVirtualItem || item is Video { IsPlaceHolder: true })
        {
            return;
        }

        var kind = item switch
        {
            Episode => BaseItemKind.Episode,
            Audio => BaseItemKind.Audio,
            _ => BaseItemKind.Movie
        };
        foreach (var (key, value) in TitleIds(item.ProviderIds, kind))
        {
            if (_matches.TryGetValue(Id(kind, key, value), out var matches))
            {
                matches.Add(item);
            }
        }

        var title = item switch
        {
            Episode episode => EpisodeKey(episode.SeriesName, episode.ParentIndexNumber, episode.IndexNumber),
            Movie movie => MovieKey(movie.Name, movie.ProductionYear),
            _ => null
        };
        if (title is not null && _matches.TryGetValue(title, out var titles))
        {
            titles.Add(item);
        }
    }

    private static bool Compatible(ManifestItem remote, BaseItem local)
    {
        // A reused show ID cannot override conflicting season or episode numbers.
        if (local is Episode
            && (Disagree(remote.ParentIndexNumber, local.ParentIndexNumber) || Disagree(remote.IndexNumber, local.IndexNumber)))
        {
            return false;
        }

        return TitleIds(remote.ProviderIds, Kind(remote)).All(pair =>
            !local.ProviderIds.TryGetValue(pair.Key, out var value)
            || string.IsNullOrWhiteSpace(value)
            || string.Equals(value, pair.Value, StringComparison.OrdinalIgnoreCase));

        static bool Disagree(int? a, int? b) => a.HasValue && b.HasValue && a != b;
    }

    private static IEnumerable<KeyValuePair<string, string>> TitleIds(Dictionary<string, string> ids, BaseItemKind kind)
        => ids.Where(pair => !string.IsNullOrWhiteSpace(pair.Value)
            && (kind switch
            {
                BaseItemKind.Episode => EpisodeProviders.Contains(pair.Key),
                BaseItemKind.Audio => TrackProviders.Contains(pair.Key),
                _ => PeerChannel.IsSingleTitleProviderId(pair.Key)
            }));

    private static BaseItemKind Kind(ManifestItem item)
        => item.IsAudio ? BaseItemKind.Audio : IsEpisode(item) ? BaseItemKind.Episode : BaseItemKind.Movie;

    private static bool IsEpisode(ManifestItem item)
        => string.Equals(item.Kind, "Episode", StringComparison.OrdinalIgnoreCase);

    private static string Id(BaseItemKind kind, string key, string value)
        => $"{kind}-id\0{key}\0{value}";

    private static string? TitleKey(ManifestItem item)
    {
        if (IsEpisode(item))
        {
            return EpisodeKey(item.SeriesName, item.ParentIndexNumber, item.IndexNumber);
        }

        return string.Equals(item.Kind, "Movie", StringComparison.OrdinalIgnoreCase)
            ? MovieKey(item.Name, item.ProductionYear)
            : null;
    }

    private static string? MovieKey(string? name, int? year)
        => !string.IsNullOrWhiteSpace(name) && year is > 0 ? $"movie\0{year}\0{name.Trim()}" : null;

    private static string? EpisodeKey(string? series, int? season, int? number)
        => !string.IsNullOrWhiteSpace(series) && season is >= 0 && number is > 0
            ? $"episode\0{season}\0{number}\0{series.Trim()}"
            : null;
}
