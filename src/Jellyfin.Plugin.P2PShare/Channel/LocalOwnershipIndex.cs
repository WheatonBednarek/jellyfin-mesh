using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.P2PShare.Manifest;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.P2PShare.Channel;

// A fresh index for one folder request. It is never kept across library changes.
internal sealed class LocalOwnershipIndex
{
    private const int PageSize = 256;
    private static readonly BaseItemKind[] MediaTypes = { BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.Video };
    private readonly Dictionary<string, BaseItem> _matches = new(StringComparer.OrdinalIgnoreCase);

    internal LocalOwnershipIndex(
        IEnumerable<ManifestItem> remoteItems,
        Func<InternalItemsQuery, IReadOnlyList<BaseItem>> query,
        IEnumerable<string> importedPaths,
        Func<string, BaseItem?> findByPath)
    {
        var remotes = remoteItems.Where(HasMatchableId).ToList();
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in remotes)
        {
            foreach (var (key, value) in item.ProviderIds)
            {
                if (PeerChannel.IsSingleTitleProviderId(key) && !string.IsNullOrWhiteSpace(value))
                {
                    wanted.Add(Id(key, value));
                }
            }
        }

        if (wanted.Count == 0)
        {
            return;
        }

        if (remotes.Count == 1)
        {
            // A single item is cheaper as indexed provider lookups than as a library scan.
            foreach (var (key, value) in remotes[0].ProviderIds)
            {
                if (!PeerChannel.IsSingleTitleProviderId(key) || string.IsNullOrWhiteSpace(value) || Find(remotes[0]) is not null)
                {
                    continue;
                }

                for (var start = 0; ; start += PageSize)
                {
                    var page = query(new InternalItemsQuery
                    {
                        HasAnyProviderId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [key] = value },
                        IncludeItemTypes = MediaTypes,
                        Recursive = true,
                        StartIndex = start,
                        Limit = PageSize
                    });
                    foreach (var local in page)
                    {
                        Add(local, wanted);
                    }

                    if (page.Count < PageSize || Find(remotes[0]) is not null)
                    {
                        break;
                    }
                }
            }
        }
        else
        {
            for (var start = 0; ; start += PageSize)
            {
                var page = query(new InternalItemsQuery
                {
                    IncludeItemTypes = MediaTypes,
                    Recursive = true,
                    StartIndex = start,
                    Limit = PageSize
                });
                foreach (var local in page)
                {
                    Add(local, wanted);
                }

                if (page.Count < PageSize || remotes.All(item => Find(item) is not null))
                {
                    break;
                }
            }
        }

        // A library lookup can omit an imported item that is not yet indexed. Resolve each
        // imported path at most once and only while a remote title remains unmatched.
        if (remotes.Any(item => Find(item) is null))
        {
            foreach (var path in importedPaths)
            {
                var local = findByPath(path);
                if (local is not null)
                {
                    Add(local, wanted);
                }
            }
        }
    }

    internal BaseItem? Find(ManifestItem item)
    {
        foreach (var (key, value) in item.ProviderIds)
        {
            if (PeerChannel.IsSingleTitleProviderId(key)
                && !string.IsNullOrWhiteSpace(value)
                && _matches.TryGetValue(Id(key, value), out var local))
            {
                return local;
            }
        }

        return null;
    }

    private static bool HasMatchableId(ManifestItem item)
        => item.ProviderIds.Any(pair => PeerChannel.IsSingleTitleProviderId(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value));

    private void Add(BaseItem item, HashSet<string> wanted)
    {
        if (item.ChannelId != Guid.Empty)
        {
            return;
        }

        foreach (var (key, value) in item.ProviderIds)
        {
            if (PeerChannel.IsSingleTitleProviderId(key) && !string.IsNullOrWhiteSpace(value))
            {
                var id = Id(key, value);
                if (wanted.Contains(id))
                {
                    _matches.TryAdd(id, item);
                }
            }
        }
    }

    private static string Id(string key, string value) => string.Concat(key, "\0", value);
}
