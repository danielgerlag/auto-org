using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Features;

namespace AutoOrg.Server;

/// <summary>
/// Blanks out known secret values wherever text could carry one outside: tool and model results and errors, the log, and
/// everything the host answers. An outside service can echo the credential it was sent, so not writing secrets isn't enough.
/// </summary>
internal sealed class SecretRedactor
{
    private const string Mask = "[secret]";
    private const int MaxValues = 300;

    private readonly object _gate = new();
    private readonly LinkedList<string> _known = [];
    private volatile string[] _forms = [];
    private volatile byte[][] _patterns = [];

    public void Add(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length < SecretVault.MinLength) return;
        lock (_gate)
        {
            var known = _known.Remove(value);
            _known.AddLast(value);
            if (known) return;
            if (_known.Count > MaxValues) _known.RemoveFirst();
            // Longest first, so a value inside another one doesn't leave the rest of it behind.
            _forms = _known.SelectMany(Forms).Distinct(StringComparer.Ordinal).OrderByDescending(f => f.Length).ToArray();
            _patterns = _forms.Select(Encoding.UTF8.GetBytes).ToArray();
        }
    }

    private static IEnumerable<string> Forms(string value) =>
    [
        value, JsonEncodedText.Encode(value).ToString(), JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString(),
        Uri.EscapeDataString(value), Convert.ToBase64String(Encoding.UTF8.GetBytes(value))
    ];

    public string Redact(string text)
    {
        foreach (var form in _forms)
            if (text.Contains(form, StringComparison.Ordinal)) text = text.Replace(form, Mask, StringComparison.Ordinal);
        return text;
    }

    public object? Redact(object? value) => value is string text ? Redact(text) : value;

    /// <summary>The same failure without the secret, keeping the HTTP status that decides whether it is retried.</summary>
    public Exception Redact(Exception ex)
    {
        var text = ex.ToString();
        if (Redact(text) == text) return ex;
        var message = Redact(ex.InnerException is { } inner ? $"{ex.Message} {inner.Message}" : ex.Message);
        return ex is HttpRequestException http ? new HttpRequestException(http.HttpRequestError, message, null, http.StatusCode) : new InvalidOperationException(message);
    }

    public TextWriter Wrap(TextWriter writer) => new Writer(this, writer);
    internal ResponseStream WrapResponse(Stream stream) => new(this, stream);

    /// <summary>Applies to every answer of the host, so a value that reached a log, a state store or an error can't leave through it.</summary>
    public void UseOn(WebApplication app) => app.Use(async (ctx, next) =>
    {
        var original = ctx.Features.Get<IHttpResponseBodyFeature>()!;
        await using var stream = WrapResponse(original.Stream);
        var body = new StreamResponseBodyFeature(stream, original);
        ctx.Features.Set<IHttpResponseBodyFeature>(body);
        try
        {
            await next(ctx);
            await body.CompleteAsync();
            await stream.FinishAsync();
        }
        finally { ctx.Features.Set(original); }
    });

    private sealed class Writer(SecretRedactor redactor, TextWriter inner) : TextWriter
    {
        public override Encoding Encoding => inner.Encoding;
        public override void Write(char value) => inner.Write(value);
        public override void Write(char[] buffer, int index, int count) => inner.Write(redactor.Redact(new string(buffer, index, count)));
        public override void Write(string? value) => inner.Write(value is null ? null : redactor.Redact(value));
        public override void WriteLine(string? value) => inner.WriteLine(value is null ? null : redactor.Redact(value));
        public override void Flush() => inner.Flush();
    }

    /// <summary>
    /// Overwrites secrets with asterisks of the same length, so a declared content length stays right. The end of a write that
    /// could be the start of a secret is held until the next one.
    /// </summary>
    internal sealed class ResponseStream(SecretRedactor redactor, Stream inner) : Stream
    {
        private byte[] _held = [];

        private (byte[] Data, int Length) Filter(ReadOnlySpan<byte> chunk)
        {
            var data = new byte[_held.Length + chunk.Length];
            _held.CopyTo(data, 0);
            chunk.CopyTo(data.AsSpan(_held.Length));
            var hold = 0;
            foreach (var pattern in redactor._patterns)
            {
                for (var at = 0; data.AsSpan(at).IndexOf(pattern) is >= 0 and var found; at += found + pattern.Length)
                    data.AsSpan(at + found, pattern.Length).Fill((byte)'*');
                for (var n = Math.Min(pattern.Length - 1, data.Length); n > hold; n--)
                    if (data.AsSpan(data.Length - n).SequenceEqual(pattern.AsSpan(0, n))) hold = n;
            }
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
            var (data, length) = Filter(buffer);
            inner.Write(data, 0, length);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var (data, length) = Filter(buffer.Span);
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
}

/// <summary>A live tool whose results and errors can't carry a secret into an organization's state, history or answers.</summary>
internal sealed class RedactedTool(IOrgToolAdapter inner, SecretRedactor redactor) : ISandboxAwareToolAdapter, IDisposable
{
    public string ToolName => inner.ToolName;

    public void AttachSandboxManager(AgentSandboxManager manager, OrgRuntimeConfig runtimeConfig)
        => (inner as ISandboxAwareToolAdapter)?.AttachSandboxManager(manager, runtimeConfig);

    public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
    {
        try { return redactor.Redact(await inner.InvokeAsync(opName, ctx, args, ct).ConfigureAwait(false)); }
        catch (Exception ex) when (redactor.Redact(ex) is var safe && !ReferenceEquals(safe, ex)) { throw safe; }
    }

    public void Dispose() => (inner as IDisposable)?.Dispose();
}

internal sealed class RedactedExterns(IOrgExternDispatcher inner, SecretRedactor redactor) : IOrgExternDispatcher, IDisposable
{
    public async Task<object?> InvokeAsync(string externName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
    {
        try { return redactor.Redact(await inner.InvokeAsync(externName, ctx, args, ct).ConfigureAwait(false)); }
        catch (Exception ex) when (redactor.Redact(ex) is var safe && !ReferenceEquals(safe, ex)) { throw safe; }
    }

    public void Dispose() => (inner as IDisposable)?.Dispose();
}
