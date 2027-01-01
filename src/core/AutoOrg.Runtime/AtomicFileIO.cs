using System.Diagnostics;
using System.Text;

namespace AutoOrg.Runtime;

/// <summary>Another program had a file open for longer than a store waits. Nothing was written.</summary>
internal sealed class FileInUseException(string path, Exception inner)
    : IOException($"{path} is in use by another program. Close it there, or try again.", inner)
{
    public string FileName { get; } = Path.GetFileName(path);
}

/// <summary>
/// Reads and atomically replaces the files that stores keep. On Windows, a file another program has open can't be replaced, or
/// even read when it was opened exclusively. Backups, virus scanners and editors do that for moments, so every operation here
/// tries again for up to a second. An operation that succeeds at once costs nothing extra.
/// </summary>
/// <remarks>The methods that aren't async block the thread while they wait, for callers that hold a lock.</remarks>
internal static class AtomicFileIO
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(10);

    /// <summary>How long to try again after an "access denied" that nothing explains: the other program may have just let go.</summary>
    private static readonly TimeSpan UnexplainedLimit = TimeSpan.FromMilliseconds(100);

    /// <summary>Writes the whole file or nothing.</summary>
    /// <param name="flush">Also survive a power cut, which costs a disk flush.</param>
    public static void WriteAllText(string path, string content, bool flush = true)
        => WriteBytes(path, Encoding.UTF8.GetBytes(content), flush);

    public static void WriteBytes(string path, ReadOnlySpan<byte> content, bool flush = true)
    {
        var (full, tmp) = Prepare(path);
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: flush);
            }
            Replace(tmp, full);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    /// <summary>Writes the whole file, or nothing when it fails or is cancelled.</summary>
    public static async Task WriteAllTextAsync(string path, string content, CancellationToken ct)
    {
        var (full, tmp) = Prepare(path);
        try
        {
            WriteNew(tmp, content, flush: true);
            await ReplaceAsync(tmp, full, ct).ConfigureAwait(false);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    private static (string Full, string Partial) Prepare(string path)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        return (full, Path.Combine(dir, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp"));
    }

    private static void WriteNew(string path, string content, bool flush)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(new UTF8Encoding(false).GetBytes(content));
        stream.Flush(flushToDisk: flush);
    }

    /// <summary>Moves the finished file <paramref name="source"/> over <paramref name="path"/>. The caller deletes it on failure.</summary>
    public static void Replace(string source, string path) => WhileInUse(() => { File.Move(source, path, overwrite: true); return true; }, path, source);

    /// <inheritdoc cref="Replace"/>
    public static Task ReplaceAsync(string source, string path, CancellationToken ct)
        => WhileInUseAsync(() => { File.Move(source, path, overwrite: true); return Task.FromResult(true); }, path, source, ct);

    public static bool Matches(string path, ReadOnlyMemory<byte> expected) => WhileInUse(() =>
    {
        using var stream = OpenRead(path, FileOptions.SequentialScan);
        if (stream.Length != expected.Length) return false;
        Span<byte> buffer = stackalloc byte[8192];
        var remaining = expected.Span;
        while (!remaining.IsEmpty)
        {
            var length = stream.Read(buffer);
            if (length == 0 || !remaining.StartsWith(buffer[..length])) return false;
            remaining = remaining[length..];
        }
        return true;
    }, path);

    public static string ReadAllText(string path) => WhileInUse(() =>
    {
        using var reader = new StreamReader(OpenRead(path, FileOptions.None));
        return reader.ReadToEnd();
    }, path);

    /// <summary>The last lines that aren't empty, without keeping the rest in memory.</summary>
    public static List<string> ReadLastLines(string path, int count) => WhileInUse(() =>
    {
        using var reader = new StreamReader(OpenRead(path, FileOptions.None));
        var last = new Queue<string>();
        while (count > 0 && reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            if (last.Count == count) last.Dequeue();
            last.Enqueue(line);
        }
        return last.ToList();
    }, path);

    public static Task<string> ReadAllTextAsync(string path, CancellationToken ct) => WhileInUseAsync(async () =>
    {
        using var reader = new StreamReader(OpenRead(path, FileOptions.Asynchronous));
        return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }, path, null, ct);

    public static Task<FileStream> OpenReadAsync(string path, CancellationToken ct)
        => WhileInUseAsync(() => Task.FromResult(OpenRead(path, FileOptions.Asynchronous)), path, null, ct);

    public static void AppendAllText(string path, string content)
    {
        // Only opening is tried again: a write that failed can have written a part, which a second one would repeat.
        using var stream = WhileInUse(() => new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, bufferSize: 0), path);
        stream.Write(new UTF8Encoding(false).GetBytes(content));
    }

    /// <summary>Deletes the file, if there is one.</summary>
    public static void Delete(string path) => WhileInUse(() => { File.Delete(path); return true; }, path);

    /// <inheritdoc cref="Delete"/>
    public static Task DeleteAsync(string path, CancellationToken ct)
        => WhileInUseAsync(() => { File.Delete(path); return Task.FromResult(true); }, path, null, ct);

    /// <summary>Deletes a file that is only in the way. Never hides the error that made it so.</summary>
    public static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Not while someone writes to it: an editor that saves in place would leave half a file to read.
    private static FileStream OpenRead(string path, FileOptions options)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, options);

    private static T WhileInUse<T>(Func<T> action, string path, string? source = null)
    {
        Wait? wait = null;
        while (true)
        {
            try { return action(); }
            catch (Exception ex) when (MayBeInUse(ex)) { (wait ??= new(path, source)).ThrowIfOver(ex); }
            Thread.Sleep(Pause);
        }
    }

    private static async Task<T> WhileInUseAsync<T>(Func<Task<T>> action, string path, string? source, CancellationToken ct)
    {
        Wait? wait = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return await action().ConfigureAwait(false); }
            catch (Exception ex) when (MayBeInUse(ex)) { (wait ??= new(path, source)).ThrowIfOver(ex); }
            await Task.Delay(Pause, ct).ConfigureAwait(false);
        }
    }

    private static bool MayBeInUse(Exception ex)
        => OperatingSystem.IsWindows() && (ex is UnauthorizedAccessException || IsSharingViolation(ex));

    /// <summary>ERROR_SHARING_VIOLATION, or ERROR_LOCK_VIOLATION for a part of the file.</summary>
    private static bool IsSharingViolation(Exception ex) => ex is IOException { HResult: unchecked((int)0x80070020) or unchecked((int)0x80070021) };

    private sealed class Wait(string path, string? source)
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        private long _lastInUse = Stopwatch.GetTimestamp();

        public void ThrowIfOver(Exception ex)
        {
            // Windows also says "access denied" when it can't replace an open file, so ask whether someone has it.
            if (IsSharingViolation(ex) || IsOpen(path) || source is not null && IsOpen(source))
            {
                if (Stopwatch.GetElapsedTime(_started) >= Limit) throw new FileInUseException(path, ex);
                _lastInUse = Stopwatch.GetTimestamp();
            }
            else if (Stopwatch.GetElapsedTime(_lastInUse) >= UnexplainedLimit || Stopwatch.GetElapsedTime(_started) >= Limit)
                throw new UnauthorizedAccessException($"Access to {path} is denied.", ex);
        }

        private static bool IsOpen(string path)
        {
            try
            {
                using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, bufferSize: 0);
                return false;
            }
            catch (IOException ex) { return IsSharingViolation(ex); }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}
