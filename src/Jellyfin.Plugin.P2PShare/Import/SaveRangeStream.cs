using System.Diagnostics;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;

namespace Jellyfin.Plugin.P2PShare.Import;

// Yield the owner's upload slot between ranges so a background save cannot
// monopolize the last slot for the length of a whole movie. Aim for two seconds
// per request and reauthenticate each range against the owner's current grants.
internal sealed class SaveRangeStream(StreamCoordinator streams, PeerConfig peer, ManifestItem item, long size) : Stream
{
    private HttpResponseMessage? _response;
    private Stream? _body;
    private long _position;
    private long _remaining;
    private long _target = 512 * 1024;
    private long _started;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => size;
    public override long Position { get => _position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        if (buffer.IsEmpty || _position == size) return 0;
        if (_body is null)
        {
            _remaining = Math.Min(_target, size - _position);
            _started = Stopwatch.GetTimestamp();
            _response = await streams.OpenPeerRangeAsync(peer, item, _position, _remaining, size, token, isSave: true)
                .ConfigureAwait(false);
            _body = await _response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        }

        var count = await _body.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], token).ConfigureAwait(false);
        if (count == 0) throw new EndOfStreamException("Incomplete range from peer.");
        _remaining -= count;
        _position += count;
        if (_remaining == 0)
        {
            if (await _body.ReadAsync(buffer[..1], token).ConfigureAwait(false) != 0)
                throw new InvalidDataException("Peer sent more data than requested.");
            _response!.Dispose();
            _response = null;
            _body = null;
            var seconds = Math.Max(0.001, Stopwatch.GetElapsedTime(_started).TotalSeconds);
            _target = (long)Math.Clamp(_target * 2 / seconds, 128 * 1024, 8 * 1024 * 1024);
        }
        return count;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _response?.Dispose();
        base.Dispose(disposing);
    }
}
