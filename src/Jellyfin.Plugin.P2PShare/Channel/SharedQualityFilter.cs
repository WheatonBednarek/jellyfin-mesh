using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Channel;

// Jellyfin 12.4 assigns Name and Overview only when a channel item is first created.
// Project current source information on the way out, without rewriting the library.
internal sealed class SharedQualityFilter : IResultFilter
{
    private readonly ILibraryManager _library;
    private readonly ManifestCache _manifest;
    private readonly ILogger<SharedQualityFilter> _logger;

    public SharedQualityFilter(ILibraryManager library, ManifestCache manifest, ILogger<SharedQualityFilter> logger)
    {
        _library = library;
        _manifest = manifest;
        _logger = logger;
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }

    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (!HttpMethods.IsGet(context.HttpContext.Request.Method)
            || context.Result is not ObjectResult { Value: { } value })
        {
            return;
        }

        try
        {
            var candidates = SelectMedia(value);
            if (candidates.Length == 0)
            {
                return;
            }

            var channel = _library.GetNewItemId("Channel " + PeerChannel.ChannelName, typeof(MediaBrowser.Controller.Channels.Channel));
            var peers = Plugin.Instance?.Configuration.Peers
                .Where(p => p.Enabled)
                .DistinctBy(p => p.ResolvePeerId(), StringComparer.Ordinal)
                .ToDictionary(p => p.ResolvePeerId(), StringComparer.Ordinal);
            if (peers is null || peers.Count == 0)
            {
                return;
            }

            foreach (var page in candidates.Where(x => x.ChannelId == channel).Chunk(256))
            {
                // A single batched library lookup yields the real external IDs. Avoid
                // hashing Jellyfin internals or loading each item's metadata separately.
                var items = _library.GetItemList(new InternalItemsQuery
                {
                    ItemIds = page.Select(x => x.Id).ToArray(),
                    ChannelIds = [channel],
                    GroupByPresentationUniqueKey = false
                });
                var keys = items.Where(i => i.ChannelId == channel && !string.IsNullOrEmpty(i.ExternalId))
                    .ToDictionary(i => i.Id, i => PeerChannel.StripMetadataSuffix(i.ExternalId));
                var byKey = _manifest.GetItemsByKeys(keys.Values.Where(CacheStore.IsWellFormedCacheKey), peers.Keys)
                    .GroupBy(i => i.CacheKey, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                foreach (var dto in page)
                {
                    if (keys.TryGetValue(dto.Id, out var key) && byKey.TryGetValue(key, out var row))
                    {
                        SourceQuality.From(row.Item).Apply(dto, peers[row.PeerServerId].HideOwnedItems);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // Decoration must never prevent an otherwise valid response reaching a client.
            _logger.LogWarning(ex, "Unable to display shared source quality");
        }
    }

    internal static BaseItemDto[] SelectMedia(object value)
    {
        IEnumerable<BaseItemDto> data = value switch
        {
            BaseItemDto item => [item],
            QueryResult<BaseItemDto> page => page.Items,
            IReadOnlyList<BaseItemDto> items => items,
            _ => []
        };
        return data.Where(item => item.ChannelId is { } id && id != Guid.Empty && item.IsFolder != true).ToArray();
    }
}
