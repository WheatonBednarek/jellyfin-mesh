using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.P2PShare.Peers;

// Account for the native Jellyfin image responses used by Mesh as well as our
// catalogue. File results use the response stream's send-file fallback.
internal sealed class PeerTrafficFilter(PeerAccessValidator validator, PeerUploadLimiter limiter) : IAsyncResultFilter
{
    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        var http = context.HttpContext;
        if (!HttpMethods.IsGet(http.Request.Method)
            || context.ActionDescriptor is not ControllerActionDescriptor action
            || !(action is { ControllerName: "PeerShare", ActionName: "GetManifest" }
                || action.ControllerName == "Image" && action.ActionName.StartsWith("GetItemImage", StringComparison.Ordinal))
            || !validator.IsAuthorizedPeer(http.User, out _)
            || validator.ResolveUser(http.User) is not { } user)
        {
            await next().ConfigureAwait(false);
            return;
        }

        var original = http.Response.Body;
        http.Response.Body = new Output(original, limiter, user.Id, http.RequestAborted);
        try { await next().ConfigureAwait(false); }
        finally { http.Response.Body = original; }
    }

    private sealed class Output(Stream inner, PeerUploadLimiter limiter, Guid userId, CancellationToken aborted) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken token) => inner.FlushAsync(token);
        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count), aborted).AsTask().GetAwaiter().GetResult();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            while (!buffer.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                var count = Math.Min(32768, buffer.Length);
                await limiter.PaceAsync(userId, count, false, aborted, isSync: true).ConfigureAwait(false);
                await inner.WriteAsync(buffer[..count], token).ConfigureAwait(false);
                buffer = buffer[count..];
            }
        }
    }
}
