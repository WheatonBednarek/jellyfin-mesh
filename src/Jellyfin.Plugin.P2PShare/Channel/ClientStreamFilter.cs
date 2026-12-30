using Jellyfin.Plugin.P2PShare.Native;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Providers;
using Jellyfin.Data.Enums;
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
internal sealed class ClientStreamFilter(StreamTokenService tokens, ILibraryManager? library = null, NativeCatalog? catalog = null) : IResultFilter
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
                if (item.Type is BaseItemKind.Movie or BaseItemKind.Episode && request.Host.HasValue
                    && catalog?.Owns(library?.GetItemById(item.Id)?.Path) == true)
                {
                    // A client download of the .strm would only contain an opaque marker.
                    item.CanDownload = false;
                    item.CanDelete = false;
                    if (context.HttpContext.User.IsInRole("Administrator"))
                    {
                        var web = UriHelper.BuildAbsolute(ClientScheme(request), request.Host, request.PathBase, new PathString("/web/"));
                        var link = new ExternalUrl
                        {
                            Name = "Save to my server",
                            Url = web + "#/configurationpage?name=P2PShare&itemId=" + item.Id.ToString("N")
                        };
                        item.ExternalUrls = [link, .. item.ExternalUrls ?? []];
                    }
                }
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

        var scheme = ClientScheme(request);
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

            source.Path = UriHelper.BuildAbsolute(scheme, request.Host, request.PathBase,
                new PathString(Route + key), new QueryString(url.Query));
        }
    }

    // A TLS terminator may sit in front of another HTTP proxy. Use these hints only
    // to upgrade the scheme in this response. Never select a host from a forwarded
    // header, change the request, or send an internal ffmpeg fetch to that address.
    internal static string ClientScheme(HttpRequest request)
    {
        if (request.IsHttps || string.Equals(request.Headers["X-Forwarded-Proto"].ToString()
            .Split(',', 2)[0].Trim(), "https", StringComparison.OrdinalIgnoreCase))
        {
            return "https";
        }

        // Cloudflare Tunnel preserves the visitor protocol even when the last
        // reverse proxy overwrites X-Forwarded-Proto with its own local scheme.
        if (request.Headers["CF-Visitor"] is { Count: 1 } visitor && visitor[0] is { Length: <= 256 } json)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("scheme", out var scheme)
                    && scheme.ValueKind == System.Text.Json.JsonValueKind.String && scheme.ValueEquals("https"))
                {
                    return "https";
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // Optional hints must not break playback.
            }
        }

        return IsSecureOrigin(request.Headers.Origin) || IsSecureOrigin(request.Headers.Referer)
            ? "https" : request.Scheme;

        bool IsSecureOrigin(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.Scheme == "https"
            && string.Equals(uri.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }
}
