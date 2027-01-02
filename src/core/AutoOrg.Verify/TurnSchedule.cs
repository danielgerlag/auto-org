namespace AutoOrg.Verify;

/// <summary>Drive two real reentrant turns through controlled external reads.</summary>
public sealed class TurnSchedule
{
    public const string Source = """
        org Interleaving version "1.0.0"
        msg Work(id: Id, delta: Int)
        msg Done(id: Id)
        readonly tool Gate { waitFor(id: Id) -> Str }
        reentrant actor Desk[id: Id] {
          state { hits: Int = 0 }
          on w: Work from Client {
            emit Done(w.id) -> External
            let result = call Gate.waitFor(w.id)
            hits = hits + w.delta
          }
        }
        """;

    private sealed class Barrier
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? Turn;
    }

    private readonly Dictionary<string, Barrier> _barriers = new()
    {
        ["left"] = new(), ["right"] = new()
    };
    private Barrier? _next;

    // Start one turn at a time and wait for entry before starting another.
    // Even identical copies therefore have separate, deterministic gates.
    public Task WaitAsync()
    {
        var gate = Interlocked.Exchange(ref _next, null) ?? throw new InvalidOperationException("Unexpected read");
        gate.Entered.SetResult();
        return gate.Resume.Task;
    }

    public async Task<string[]> DriveAsync(string[] actions, Func<string, int, Task> submit, Func<int> outputs,
        Func<Task<(string Hits, int Ids)>> snapshot, CancellationToken ct)
    {
        var events = new List<string>();
        var copies = actions[0] == "copies";
        try
        {
            foreach (var action in actions)
            {
                if (action is "left" or "right")
                {
                    var gate = _next = _barriers[action];
                    var id = copies ? "left" : action;
                    gate.Turn = submit(id, id == "left" ? 1 : 2);
                    await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                }
                else if (action.StartsWith("finish", StringComparison.Ordinal))
                {
                    var gate = _barriers[action["finish".Length..]];
                    gate.Resume.SetResult();
                    await gate.Turn!.WaitAsync(TimeSpan.FromSeconds(10), ct);
                    var (hits, ids) = await snapshot();
                    events.Add($"hits={hits}:ids={ids}:outputs={outputs()}");
                    continue;
                }
                else if (action is not ("copies" or "distinct")) throw new ArgumentException("Invalid schedule");
                events.Add($"outputs={outputs()}");
            }
            return events.ToArray();
        }
        finally
        {
            foreach (var gate in _barriers.Values) gate.Resume.TrySetResult();
            await Task.WhenAll(_barriers.Values.Select(b => b.Turn ?? Task.CompletedTask)).WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }
}
