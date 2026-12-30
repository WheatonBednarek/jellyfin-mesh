using Jellyfin.Plugin.P2PShare.Cache;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.P2PShare.Channel;

// Web and some TV apps follow MediaSourceInfo.Path directly. The address Jellyfin
// chose for ffmpeg may be a container IP. Only rewrite outgoing signed sources,
// keeping internal media resolution independent of request headers.
internal sealed class ClientStreamFilter(StreamTokenService tokens) : IResultFilter
{
    private const string Route = "/P2PShare/Stream/";

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }

    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is not ObjectResult { Value: { } value })
        {
            return;
        }

        var request = context.HttpContext.Request;
        switch (value)
        {
            case PlaybackInfoResponse playback:
                Publish(request, playback.MediaSources);
                break;
            case BaseItemDto item:
                Publish(request, item.MediaSources);
                break;
            case QueryResult<BaseItemDto> page:
                foreach (var dto in page.Items) Publish(request, dto.MediaSources);
                break;
            case IReadOnlyList<BaseItemDto> items:
                foreach (var dto in items) Publish(request, dto.MediaSources);
                break;
        }
    }

    internal void Publish(HttpRequest request, IReadOnlyList<MediaSourceInfo>? sources)
    {
        if (sources is null || !request.Host.HasValue || request.Scheme is not ("http" or "https"))
        {
            return;
        }

        foreach (var source in sources)
        {
            if (source.Protocol != MediaProtocol.Http || source.Path?.Contains(Route, StringComparison.Ordinal) != true
                || !Uri.TryCreate(source.Path, UriKind.Absolute, out var url))
            {
                continue;
            }

            var index = url.AbsolutePath.LastIndexOf(Route, StringComparison.Ordinal);
            if (index < 0)
            {
                continue;
            }

            var key = url.AbsolutePath[(index + Route.Length)..];
            const string prefix = "?streamToken=";
            if (!CacheStore.IsWellFormedCacheKey(key) || !url.Query.StartsWith(prefix, StringComparison.Ordinal)
                || !tokens.Validate(key, url.Query[prefix.Length..], out _))
            {
                continue;
            }

            source.Path = UriHelper.BuildAbsolute(request.Scheme, request.Host, request.PathBase,
                new PathString(Route + key), new QueryString(url.Query));
        }
    }
}
