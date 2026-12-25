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
    /// <summary>A renewed token replaces an old one that may still turn up for a while.</summary>
    private const int MaxValuesPerSource = 20;

    private sealed record Known(string[] Forms, byte[][] Patterns);

    private readonly Lock _gate = new();
    private readonly SecretRedactor? _all;
    private readonly IReadOnlySet<string>? _sources;
    private readonly List<(string Value, string Source)> _values = [];
    private volatile Known _known = new([], []);
    private Known? _seen;

    public SecretRedactor() { }

    private SecretRedactor(SecretRedactor all, IReadOnlySet<string> sources) => (_all, _sources) = (all, sources);

    /// <summary>
    /// Only the values from these sources. An AI app can store a secret no live organization uses; masking it in everyone's
    /// results would let that app edit what they say.
    /// </summary>
    public SecretRedactor For(IReadOnlySet<string> sources) => new(this, sources);

    /// <param name="source">The secret's name, or empty for a value that is used once.</param>
    public void Add(string? value, string source = "")
    {
        if (string.IsNullOrEmpty(value) || value.Length < SecretVault.MinLength) return;
        lock (_gate)
        {
            if (_values.Contains((value, source))) return;
            _values.Add((value, source));
            if (_values.Where(v => v.Source == source).ToList() is { Count: > MaxValuesPerSource } many) _values.Remove(many[0]);
            _known = Of(_values);
        }
    }

    private static Known Of(IEnumerable<(string Value, string Source)> values)
    {
        // Longest first, so a value inside another one doesn't leave the rest of it behind.
        var forms = values.SelectMany(v => Forms(v.Value)).Distinct(StringComparer.Ordinal).OrderByDescending(f => f.Length).ToArray();
        return new(forms, forms.Select(Encoding.UTF8.GetBytes).ToArray());
    }

    private Known Current()
    {
        if (_all is null) return _known;
        lock (_all._gate)
        {
            if (!ReferenceEquals(_seen, _all._known)) (_known, _seen) = (Of(_all._values.Where(v => _sources!.Contains(v.Source))), _all._known);
            return _known;
        }
    }

    private static IEnumerable<string> Forms(string value) =>
    [
        value, JsonEncodedText.Encode(value).ToString(), JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString(),
        Uri.EscapeDataString(value), Convert.ToBase64String(Encoding.UTF8.GetBytes(value))
    ];

    public string Redact(string text)
    {
        foreach (var form in Current().Forms)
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

    /// <summary>
    /// Applies to every answer with data in it, so a value that reached a log, a state store or an error can't leave through
    /// it. What the owner reads to decide, and the code of the pages, are exempt: an AI app could store part of either as a secret.
    /// </summary>
    public void UseOn(WebApplication app) => app.Use(async (ctx, next) =>
    {
        var path = ctx.Request.Path;
        if (!ctx.Request.Headers.ContainsKey("Authorization")
            && (path.StartsWithSegments("/owner") || path == "/desktop/connections" || (path.StartsWithSegments("/mission") && Path.HasExtension(path))))
        {
            await next(ctx);
            return;
        }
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
            foreach (var pattern in redactor.Current().Patterns)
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
