using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.P2PShare.Cache;

/// <summary>
/// Presents exactly a requested number of bytes from an underlying stream.
/// </summary>
/// <remarks>
/// <para>
/// design-decisions §3.2: the headers this plugin emits are relayed verbatim by Jellyfin, so a lying
/// Content-Length or Content-Range breaks seeking for the peer's user.
/// </para>
/// <para>
/// The cache file behind a request is usually longer than the range asked for — the coordinator
/// deliberately reads ahead, and the file keeps growing. Handing that raw stream to ASP.NET
/// makes it derive Content-Length from the stream's own length rather than from the range that
/// was requested, so a "bytes=0-1023" request advertised over a megabyte. This wrapper makes the
/// exposed length match the requested range exactly, which keeps every header truthful.
/// </para>
/// </remarks>
public sealed class LengthLimitedStream : Stream
{
    private readonly Stream _inner;
    private readonly long _limit;
    private long _consumed;

    /// <summary>
    /// Initializes a new instance of the <see cref="LengthLimitedStream"/> class.
    /// </summary>
    /// <param name="inner">The stream to wrap.</param>
    /// <param name="limit">How many bytes to expose, or -1 to pass reads through unchanged.</param>
    public LengthLimitedStream(Stream inner, long limit)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _limit = limit;
    }

    /// <inheritdoc />
    public override bool CanRead => _inner.CanRead;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    /// <remarks>
    /// Reports the exposed length, not the file's. This is what ASP.NET uses to populate
    /// Content-Length, so it must describe the range, not the file.
    /// </remarks>
    public override long Length => _limit >= 0
        ? _limit
        : throw new NotSupportedException("Length is unknown for an open-ended range.");

    /// <inheritdoc />
    public override long Position
    {
        get => _consumed;
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count)
    {
        var allowed = Allowed(count);
        if (allowed == 0)
        {
            return 0;
        }

        var read = _inner.Read(buffer, offset, allowed);
        _consumed += read;
        return read;
    }

    /// <inheritdoc />
    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        var allowed = Allowed(count);
        if (allowed == 0)
        {
            return 0;
        }

        var read = await _inner.ReadAsync(buffer, offset, allowed, cancellationToken).ConfigureAwait(false);
        _consumed += read;
        return read;
    }

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var allowed = Allowed(buffer.Length);
        if (allowed == 0)
        {
            return 0;
        }

        var read = await _inner.ReadAsync(buffer[..allowed], cancellationToken).ConfigureAwait(false);
        _consumed += read;
        return read;
    }

    /// <inheritdoc />
    public override void Flush()
    {
        // Read-only wrapper.
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        await _inner.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    private int Allowed(int requested)
    {
        if (_limit < 0)
        {
            return requested;
        }

        var remaining = _limit - _consumed;
        if (remaining <= 0)
        {
            return 0;
        }

        return (int)Math.Min(requested, remaining);
    }
}
