using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.P2PShare.Cache;

/// <summary>
/// A single HTTP response over a growing contiguous cache. A temporary end of the
/// part file is not EOF. Only expose flushed bytes, waiting for more at the frontier.
/// </summary>
internal sealed class ProgressiveReadStream : Stream
{
    private readonly Stream _file;
    private readonly long _end;
    private readonly Func<long> _extent;
    private readonly Func<long, CancellationToken, Task> _extend;

    internal ProgressiveReadStream(
        Stream file,
        long end,
        Func<long> extent,
        Func<long, CancellationToken, Task> extend)
    {
        _file = file;
        _end = end;
        _extent = extent;
        _extend = extend;
    }

    public override bool CanRead => _file.CanRead;

    // FileStreamResult must not seek or infer Content-Length from the growing file.
    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var position = _file.Position;
        if (buffer.IsEmpty || position >= _end)
        {
            return 0;
        }

        var available = Math.Min(_extent(), _end) - position;
        if (available <= 0)
        {
            await _extend(position, cancellationToken).ConfigureAwait(false);
            available = Math.Min(_extent(), _end) - position;
            if (available <= 0)
            {
                throw new EndOfStreamException("The peer ended before the requested range was complete.");
            }
        }

        var count = (int)Math.Min(available, buffer.Length);
        var read = await _file.ReadAsync(buffer[..count], cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            throw new EndOfStreamException("The cached file ended before its committed length.");
        }

        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override void Flush() { }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _file.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await _file.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }
}
