using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoOrg.Verify;

/// <summary>State outside the actors, shared by two disposable certification workers.</summary>
public sealed class CrashSession
{
    public const string Source = """
        org CrashTest version "1.0.0"
        msg Work(id: Id)
        readonly tool Gate { inspect(id: Id) -> Str }
        irreversible tool Log { write(label: Str) -> Str }
        actor Desk[id: Id] {
          state { hits: Int = 0 }
          on w: Work from Client {
            hits = hits + 1
            let result = call Gate.inspect(w.id)
            call Log.write("A")
          }
        }
        """;

    public string DirectoryPath { get; }
    public string Point { get; }
    private string Barrier => Path.Combine(DirectoryPath, "barrier");
    private string Ledger => Path.Combine(DirectoryPath, "writes.jsonl");
    private readonly List<string> _events = [];
    private readonly List<string> _ids = [];
    private readonly HashSet<string> _applied = [];

    public CrashSession(JsonObject request)
    {
        var name = request["session"]!.GetValue<string>();
        if (!name.StartsWith("aorg-crash-", StringComparison.Ordinal) || Path.GetFileName(name) != name)
            throw new InvalidDataException("Invalid crash session.");
        DirectoryPath = Path.Combine(Path.GetTempPath(), name);
        if (!Directory.Exists(DirectoryPath)) throw new DirectoryNotFoundException(name);
        Point = request["point"]!.GetValue<string>();
        if (Point != "restart") return;
        if (File.Exists(Ledger))
            foreach (var line in File.ReadLines(Ledger)) ObserveWrite(JsonSerializer.Deserialize<string>(line)!);
        _events.Add("killed");
    }

    private void ObserveWrite(string id)
    {
        _events.Add("A");
        _ids.Add(id);
        _applied.Add(id);
    }

    public void Snapshot(object? hits, int seen, int pending, bool afterRecovery = false)
    {
        var snapshot = $"{hits ?? 0}:{seen}:{pending}:{_applied.Count}";
        // A duplicate submission can itself drain pending work. Check before submitting it.
        if (!afterRecovery) _events.Add(snapshot);
        else if (pending != 0 || seen != _applied.Count || $"{hits ?? 0}" != $"{seen}")
            _events.Add($"unrecovered={snapshot}");
    }

    public JsonObject Result() => new()
    {
        ["events"] = JsonSerializer.SerializeToNode(_events),
        ["ids"] = JsonSerializer.SerializeToNode(_ids)
    };

    public async Task<object?> InvokeAsync(string tool, string? id, CancellationToken ct)
    {
        if (tool == "Log")
        {
            if (string.IsNullOrWhiteSpace(id)) throw new InvalidDataException("Missing operation ID.");
            File.AppendAllText(Ledger, JsonSerializer.Serialize(id) + "\n");
            ObserveWrite(id);
            await PauseAsync("postapply", ct);
        }
        else await PauseAsync("precommit", ct);
        return "OK";
    }

    public async Task PauseAsync(string point, CancellationToken ct)
    {
        if (point != Point) return;
        // No state can advance past this barrier until the parent kills this worker.
        using (File.Open(Barrier, FileMode.CreateNew)) { }
        await Task.Delay(Timeout.Infinite, ct);
    }

    public async Task KillAtBarrierAsync(StdioRuntimeTckAdapter worker, JsonObject request, CancellationToken ct)
    {
        var pending = worker.InvokeAsync("run_model", request, ct);
        while (!pending.IsCompleted && !File.Exists(Barrier))
            await Task.WhenAny(pending, Task.Delay(10, ct));
        if (pending.IsCompleted || ct.IsCancellationRequested)
            throw new InvalidOperationException($"Worker did not reach {Point}: {(await pending).Describe()}");

        var diagnostics = await worker.StopAsync();
        try { await pending; }
        catch (InvalidOperationException ex) when (ex.Message.Contains("exited unexpectedly", StringComparison.Ordinal))
        {
            return;
        }
        throw new InvalidOperationException($"Worker returned across {Point} barrier. {diagnostics}");
    }
}
