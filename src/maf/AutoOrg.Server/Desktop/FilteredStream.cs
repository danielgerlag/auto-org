using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace AutoOrg.Server;

/// <summary>
/// Changes certain text on its way out. The end of a write that could be the start of such text is held until the next one,
/// so it is found even when it is split.
/// </summary>
internal abstract class FilteredStream(Stream inner) : Stream
{
    private byte[] _held = [];

    /// <summary>Returns what to send for <paramref name="data"/>, and how much of its end to keep back.</summary>
    protected abstract (byte[] Data, int Hold) Filter(byte[] data);

    /// <summary>How much of the end of <paramref name="data"/> could be the start of <paramref name="pattern"/>.</summary>
    protected static int StartOf(ReadOnlySpan<byte> pattern, ReadOnlySpan<byte> data)
    {
        for (var n = Math.Min(pattern.Length - 1, data.Length); n > 0; n--)
            if (data[^n..].SequenceEqual(pattern[..n])) return n;
        return 0;
    }

    /// <summary>Runs the rest of a request with its answer going through a filter.</summary>
    public static async Task ApplyAsync(HttpContext ctx, Func<Stream, FilteredStream> filter, Func<Task> next)
    {
        var original = ctx.Features.Get<IHttpResponseBodyFeature>()!;
        await using var stream = filter(original.Stream);
        var body = new StreamResponseBodyFeature(stream, original);
        ctx.Features.Set<IHttpResponseBodyFeature>(body);
        try
        {
            await next();
            await body.CompleteAsync();
            await stream.FinishAsync();
        }
        finally { ctx.Features.Set(original); }
    }

    private (byte[] Data, int Length) Next(ReadOnlySpan<byte> chunk)
    {
        var (data, hold) = Filter([.. _held, .. chunk]);
        _held = data[^hold..];
        return (data, data.Length - hold);
    }

    public async ValueTask FinishAsync()
    {
        if (_held.Length > 0) await inner.WriteAsync(_held);
        _held = [];
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        var (data, length) = Next(buffer);
        inner.Write(data, 0, length);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var (data, length) = Next(buffer.Span);
        await inner.WriteAsync(data.AsMemory(0, length), cancellationToken);
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>Leaves out every occurrence of one text.</summary>
internal sealed class RemovingStream(byte[] text, Stream inner) : FilteredStream(inner)
{
    protected override (byte[] Data, int Hold) Filter(byte[] data)
    {
        var kept = 0;
        for (var at = 0; ;)
        {
            var found = data.AsSpan(at).IndexOf(text);
            var length = found < 0 ? data.Length - at : found;
            data.AsSpan(at, length).CopyTo(data.AsSpan(kept));
            kept += length;
            if (found < 0) break;
            at += found + text.Length;
        }
        return (data[..kept], StartOf(text, data.AsSpan(0, kept)));
    }
}
