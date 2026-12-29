using System.Text;
using System.Text.Json;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Server;

/// <summary>
/// Keeps an org's flight history across restarts: restores it into the engine, then appends each new event. The file is
/// rotated at <see cref="MaxBytes"/> and one previous file is kept. History is evidence, not state: a journal that can't
/// be written never fails a turn.
/// </summary>
internal sealed class FlightJournal : IDisposable
{
    public const long MaxBytes = 8 * 1024 * 1024;
    private const int RestoreLimit = 5_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly object _gate = new();
    private readonly string _path;
    private readonly OrgFabricEngine _engine;
    private readonly Func<string, string> _redact;
    private FileStream? _stream;

    private FlightJournal(string path, OrgFabricEngine engine, Func<string, string>? redact)
    {
        _path = path;
        _engine = engine;
        _redact = redact ?? (text => text);
    }

    private string PreviousPath => _path + ".1";

    public static FlightJournal Open(string path, OrgFabricEngine engine, Func<string, string>? redact = null)
    {
        var journal = new FlightJournal(path, engine, redact);
        engine.RestoreFlightLog(Read(path));
        engine.OnSignal += journal.Append;
        return journal;
    }

    /// <summary>The recorded events, oldest first.</summary>
    public static List<FlightEvent> Read(string path)
    {
        var events = new List<FlightEvent>();
        foreach (var file in new[] { path + ".1", path })
        {
            if (!File.Exists(file)) continue;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                // A kill can leave a partial last line.
                try
                {
                    if (JsonSerializer.Deserialize<FlightEvent>(line, Json) is { } ev) events.Add(ev);
                }
                catch (JsonException) { }
            }
        }
        return events.Count <= RestoreLimit ? events : events.GetRange(events.Count - RestoreLimit, RestoreLimit);
    }

    /// <summary>Masks the texts, not what they are written down as: a secret can look like part of that, and break it.</summary>
    internal static FlightEvent Masked(FlightEvent ev, Func<string, string> redact)
        => ev with { CorrelationId = redact(ev.CorrelationId), Principal = redact(ev.Principal), EventKind = redact(ev.EventKind), Detail = redact(ev.Detail) };

    private void Append(RealtimeOrgSignal signal)
    {
        if (signal.Data is not FlightEvent ev) return;
        var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Masked(ev, _redact), Json) + "\n");
        lock (_gate)
        {
            try
            {
                if (_stream is { } full && full.Length + line.Length > MaxBytes)
                {
                    full.Dispose();
                    _stream = null;
                    File.Move(_path, PreviousPath, overwrite: true);
                }
                if (_stream is null)
                {
                    _stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
                    // Start on a fresh line after a partial write.
                    if (_stream.Length > 0) _stream.Write("\n"u8);
                }
                _stream.Write(line);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"[aorg-server] could not record flight history: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        _engine.OnSignal -= Append;
        lock (_gate)
        {
            _stream?.Dispose();
            _stream = null;
        }
    }
}
