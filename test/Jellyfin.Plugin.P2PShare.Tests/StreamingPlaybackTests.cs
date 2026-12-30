using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Import;
using Jellyfin.Plugin.P2PShare.Manifest;
using Jellyfin.Plugin.P2PShare.Peers;
using Jellyfin.Plugin.P2PShare.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

public class StreamingPlaybackTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task KnownLengthStartsAfterInitialWindowAndStreamsRemainingBytes()
    {
        using var rig = new Rig(gateAfterInitial: true);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        try
        {
            await using var range = await rig.Coordinator.OpenRangeAsync(
                rig.Configuration, rig.Peer, rig.Item, 0, null, cancellation.Token)
                .WaitAsync(Timeout, TestContext.Current.CancellationToken);
            Assert.Equal(StreamCoordinator.InitialChunkBytes, range.ResidentEnd);
            Assert.Equal(rig.Data.Length, range.TotalBytes);
            await rig.Handler.GateEntered.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);

            var prefix = new byte[(int)StreamCoordinator.InitialChunkBytes];
            await range.Stream.ReadExactlyAsync(prefix, TestContext.Current.CancellationToken)
                .AsTask().WaitAsync(Timeout, TestContext.Current.CancellationToken);
            Assert.Equal(rig.Data.AsSpan(0, prefix.Length).ToArray(), prefix);

            var remaining = new byte[rig.Data.Length - prefix.Length];
            var readRest = range.Stream.ReadExactlyAsync(remaining, cancellation.Token).AsTask();
            Assert.False(readRest.IsCompleted);
            rig.Handler.Release.TrySetResult(true);
            await readRest.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            Assert.Equal(rig.Data.AsSpan(prefix.Length).ToArray(), remaining);
            var end = new byte[1];
            Assert.Equal(0, await range.Stream.ReadAsync(end, TestContext.Current.CancellationToken)
                .AsTask().WaitAsync(Timeout, TestContext.Current.CancellationToken));
        }
        finally
        {
            rig.Handler.Release.TrySetResult(true);
            cancellation.Cancel();
        }
    }

    [Fact]
    public async Task SmallProbeAndOpenEndedSeekDoNotFetchTheGapOrOverwriteThePrefix()
    {
        using var rig = new Rig();
        var ct = TestContext.Current.CancellationToken;
        await using (var probe = await rig.Coordinator.OpenRangeAsync(rig.Configuration, rig.Peer, rig.Item, 0, 64, ct))
        {
            var bytes = new byte[128];
            Assert.Equal(64, await probe.Stream.ReadAsync(bytes, ct));
            Assert.Equal(0, await probe.Stream.ReadAsync(bytes, ct));
            Assert.Equal(rig.Data[..64], bytes[..64]);
        }

        var start = rig.Data.Length - 4096;
        await using var seek = await rig.Coordinator.OpenRangeAsync(rig.Configuration, rig.Peer, rig.Item, start, null, ct);
        using var output = new MemoryStream();
        await seek.Stream.CopyToAsync(output, ct);
        Assert.Equal(rig.Data[start..], output.ToArray());
        Assert.Equal(new[] { (0, 63), (start, rig.Data.Length - 1) }, rig.Handler.Requests.ToArray());
        var handle = rig.Store.GetLiveHandle(rig.Item.IdentitySignature)!;
        Assert.Equal(64, handle.TrackedExtent);
        Assert.Equal(rig.Data[..64], await File.ReadAllBytesAsync(handle.PartPath, ct));
        Assert.Equal(0, handle.ActiveReaders);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BoundedRequestStopsReadAheadAtItsEndEvenWithoutManifestSize(bool hasSize)
    {
        using var rig = new Rig();
        var ct = TestContext.Current.CancellationToken;
        if (!hasSize)
        {
            rig.Item.SizeBytes = 0;
        }

        var end = (int)StreamCoordinator.InitialChunkBytes + 173;
        await using var range = await rig.Coordinator.OpenRangeAsync(rig.Configuration, rig.Peer, rig.Item, 0, end, ct);
        Assert.Equal(rig.Data.Length, range.TotalBytes);
        Assert.Equal(end, range.Length);
        using var output = new MemoryStream();
        await range.Stream.CopyToAsync(output, ct).WaitAsync(Timeout, ct);
        Assert.Equal(rig.Data[..end], output.ToArray());
        var requests = rig.Handler.Requests.ToArray();
        if (!hasSize)
        {
            Assert.Equal((0, 0), requests[0]);
            requests = requests[1..];
        }

        Assert.Equal(0, requests[0].Start);
        Assert.Equal(end - 1, requests[^1].End);
        Assert.All(requests, request => Assert.True(request.End < end));
        Assert.Equal(end, rig.Store.GetLiveHandle(rig.Item.IdentitySignature)!.TrackedExtent);
    }

    [Fact]
    public async Task LateProgressCannotDemoteVerifiedCacheEntry()
    {
        using var rig = new Rig();
        var key = rig.Item.IdentitySignature;
        await rig.Store.UpsertAsync(key, CacheEntryState.Complete, 1024, 1024, finalPath: "complete", cancellationToken: TestContext.Current.CancellationToken);
        await rig.Store.UpsertAsync(key, CacheEntryState.Partial, 256, 1024, cancellationToken: TestContext.Current.CancellationToken);
        var record = await rig.Store.GetRecordAsync(key);
        Assert.NotNull(record);
        Assert.Equal(CacheEntryState.Complete, record.State);
        Assert.Equal(1024, record.BytesPresent);
        Assert.Equal("complete", record.FinalPath);
    }

    [Theory]
    [InlineData(600000, 50000)]
    [InlineData(1048000, 576)]
    public async Task FarRangeRelaysExactBytesWithoutFillingCacheGap(int offset, int length)
    {
        using var rig = new Rig();
        await using var range = await rig.Coordinator.OpenRangeAsync(
            rig.Configuration, rig.Peer, rig.Item, offset, length, TestContext.Current.CancellationToken)
            .WaitAsync(Timeout, TestContext.Current.CancellationToken);
        var received = new byte[length];
        await range.Stream.ReadExactlyAsync(received, TestContext.Current.CancellationToken)
            .AsTask().WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(rig.Data.AsSpan(offset, length).ToArray(), received);
        Assert.True(rig.Handler.Requests.TryDequeue(out var requested));
        Assert.Equal((offset, offset + length - 1), requested);
        Assert.Empty(rig.Handler.Requests);
        var handle = rig.Store.GetLiveHandle(rig.Item.IdentitySignature);
        Assert.NotNull(handle);
        Assert.Equal(0, handle.TrackedExtent);
        Assert.False(File.Exists(handle.PartPath));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(600000)]
    public async Task IncorrectPeerContentRangeIsRejectedWithoutWritingBytes(int offset)
    {
        using var rig = new Rig(badRange: true);
        await Assert.ThrowsAsync<IOException>(() => rig.Coordinator.OpenRangeAsync(
            rig.Configuration, rig.Peer, rig.Item, offset, 4096, TestContext.Current.CancellationToken)
            .WaitAsync(Timeout, TestContext.Current.CancellationToken));
        var handle = rig.Store.GetLiveHandle(rig.Item.IdentitySignature);
        Assert.NotNull(handle);
        Assert.Equal(0, handle.TrackedExtent);
    }

    [Fact]
    public async Task BackgroundSaveYieldsAndMarksEachRangeWithoutFillingPlaybackCache()
    {
        using var rig = new Rig();
        var token = TestContext.Current.CancellationToken;
        await using var save = new SaveRangeStream(rig.Coordinator, rig.Peer, rig.Item, rig.Data.Length);
        var actual = new byte[rig.Data.Length];
        await save.ReadExactlyAsync(actual, token);
        Assert.Equal(rig.Data, actual);
        Assert.Equal(2, rig.Handler.MarkedSaves);
        Assert.Equal(new[] { (0, 524287), (524288, 1048575) }, rig.Handler.Requests.ToArray());
        Assert.Null(await rig.Store.GetRecordAsync(rig.Item.IdentitySignature));
    }

    private sealed class Rig : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "mesh-stream-" + Guid.NewGuid().ToString("N"));
        private readonly StateStore _state;
        private readonly PeerClientFactory _factory;

        internal Rig(bool gateAfterInitial = false, bool badRange = false)
        {
            Data = new byte[1024 * 1024];
            for (var i = 0; i < Data.Length; i++)
            {
                Data[i] = (byte)((i * 31 + (i >> 8)) % 251);
            }

            Handler = new FakePeer(Data, gateAfterInitial, badRange);
            var paths = TestPluginPaths.Create(_root);
            var resolver = new CachePathResolver(paths);
            _state = new StateStore(paths);
            Store = new CacheStore(paths, resolver, _state, NullLogger<CacheStore>.Instance);
            var verifier = new CacheVerifier(Store, resolver, NullLogger<CacheVerifier>.Instance);
            _factory = new PeerClientFactory(new FakeClientFactory(Handler), NullLogger<PeerClientFactory>.Instance);
            Coordinator = new StreamCoordinator(Store, verifier, _factory, null!, NullLogger<StreamCoordinator>.Instance);
            Configuration = new PluginConfiguration();
            Peer = new PeerConfig { BaseUrl = "http://peer.invalid", ServerId = "peer" };
            Item = new ManifestItem { IdentitySignature = new string('a', 64), ItemId = "item", SizeBytes = Data.Length };
        }

        internal byte[] Data { get; }
        internal FakePeer Handler { get; }
        internal CacheStore Store { get; }
        internal StreamCoordinator Coordinator { get; }
        internal PluginConfiguration Configuration { get; }
        internal PeerConfig Peer { get; }
        internal ManifestItem Item { get; }

        public void Dispose()
        {
            Handler.Release.TrySetResult(true);
            _factory.Dispose();
            _state.Dispose();
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // A background fill may still be unwinding after cancellation.
            }
        }
    }

    private sealed class FakeClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        internal FakeClientFactory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private sealed class FakePeer : HttpMessageHandler
    {
        private readonly byte[] _data;
        private readonly bool _gateAfterInitial;
        private readonly bool _badRange;
        internal FakePeer(byte[] data, bool gateAfterInitial, bool badRange)
        {
            _data = data;
            _gateAfterInitial = gateAfterInitial;
            _badRange = badRange;
        }

        internal ConcurrentQueue<(int Start, int End)> Requests { get; } = new();
        internal TaskCompletionSource<bool> GateEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal int MarkedSaves { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.TryGetValues("X-Mesh-Action", out var values) && values.Single() == "save") MarkedSaves++;
            var requested = Assert.Single(request.Headers.Range!.Ranges);
            var start = checked((int)requested.From!.Value);
            var end = checked((int)requested.To!.Value);
            Requests.Enqueue((start, end));
            Stream body = new MemoryStream(_data, start, end - start + 1, writable: false);
            if (_gateAfterInitial && start >= StreamCoordinator.InitialChunkBytes)
            {
                body = new GatedStream(body, GateEntered, Release);
            }

            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(body) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                _badRange ? start + 1 : start, end, _data.Length);
            response.Content.Headers.ContentLength = end - start + 1;
            return Task.FromResult(response);
        }
    }

    private sealed class GatedStream : Stream
    {
        private readonly Stream _inner;
        private readonly TaskCompletionSource<bool> _entered;
        private readonly TaskCompletionSource<bool> _release;
        internal GatedStream(Stream inner, TaskCompletionSource<bool> entered, TaskCompletionSource<bool> release)
        {
            _inner = inner;
            _entered = entered;
            _release = release;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _entered.TrySetResult(true);
            await _release.Task.WaitAsync(cancellationToken);
            return await _inner.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
