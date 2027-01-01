using System.Globalization;
using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify;

/// <summary>A message sitting in (or moving through) the model-checker mailbox, with rendered payload values.</summary>
public sealed record MailboxEntry(string Sender, string Target, string Type, IReadOnlyDictionary<string, string> Payload)
{
    public override string ToString() =>
        $"{Sender} -> {Target}: {Type}({string.Join(", ", Payload.Select(kv => $"{kv.Key}={kv.Value}"))})";
}

/// <summary>
/// Backend-neutral structured snapshot of one model-checker state: actor instances (actor → key → field → rendered value),
/// in-flight mailbox messages, and global bookkeeping (approvals, escalations, timers, budgets...).
/// Produced from both the built-in BFS checker and parsed TLC error traces, so diffs/UIs work the same for both.
/// </summary>
public sealed record TraceState(
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>> Actors,
    IReadOnlyList<MailboxEntry> Mailbox,
    IReadOnlyDictionary<string, string> Globals);

/// <summary>One field-level difference between consecutive trace states (e.g. <c>PayActor[T1].paid: false → true</c>).</summary>
public sealed record StateChange(string Path, string? Before, string? After)
{
    public string Kind => Before is null ? "added" : After is null ? "removed" : "changed";

    public override string ToString() => Kind switch
    {
        "added" => $"+ {Path} = {After}",
        "removed" => $"- {Path} = {Before}",
        _ => $"~ {Path}: {Before} -> {After}"
    };
}

/// <summary>
/// A guard (<c>require</c>, <c>stash_until</c>, <c>if</c>) evaluated while executing a handler during a trace step:
/// the guard text, whether it held, the values of the identifiers it referenced, and its `.aorg` source location.
/// </summary>
public sealed record GuardEvaluation(
    string Kind,
    string Expression,
    bool Passed,
    IReadOnlyDictionary<string, string> Bindings,
    SourceSpan? Location)
{
    public override string ToString()
    {
        var verdict = Kind == "if" ? (Passed ? "took then-branch" : "took else-branch") : (Passed ? "passed" : "BLOCKED");
        var binds = Bindings.Count == 0 ? "" : $" [{string.Join(", ", Bindings.Select(kv => $"{kv.Key}={kv.Value}"))}]";
        var loc = Location is null ? "" : $" @ {Location}";
        return $"{Kind} {Expression} {verdict}{binds}{loc}";
    }
}

/// <summary>Where and why an invariant / temporal property was violated in the final state of a counterexample.</summary>
public sealed record ViolationExplanation(
    string Property,
    string Expression,
    SourceSpan? Location,
    string? Instance,
    IReadOnlyDictionary<string, string> Bindings);

/// <summary>Canonical, culture-invariant value rendering shared by BFS and TLC trace states.</summary>
public static class TraceValue
{
    public static string Format(object? v) => v switch
    {
        null => "null",
        bool b => b ? "true" : "false",
        string s => Quote(s),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        IReadOnlyDictionary<string, object?> dict => "{" + string.Join(", ", dict.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}: {Format(kv.Value)}")) + "}",
        IDictionary<string, object?> dict => "{" + string.Join(", ", dict.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}: {Format(kv.Value)}")) + "}",
        IEnumerable<string> set => "{" + string.Join(", ", set.OrderBy(x => x, StringComparer.Ordinal).Select(Format)) + "}",
        ISet<object?> set => "{" + string.Join(", ", set.Select(Format).Order(StringComparer.Ordinal)) + "}",
        IFormattable fmt => fmt.ToString(null, CultureInfo.InvariantCulture),
        System.Collections.IEnumerable seq => "<<" + string.Join(", ", seq.Cast<object?>().Select(Format)) + ">>",
        _ => v.ToString() ?? "null"
    };

    public static string Quote(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var ch in s)
        {
            if (ch is '"' or '\\') sb.Append('\\');
            sb.Append(ch);
        }
        return sb.Append('"').ToString();
    }
}

public static class TraceDiff
{
    /// <summary>Field-level diff of two trace states (actor fields, mailbox multiset, globals).</summary>
    public static IReadOnlyList<StateChange> Compute(TraceState? before, TraceState after)
    {
        var changes = new List<StateChange>();
        var empty = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>>();
        var bActors = before?.Actors ?? empty;

        foreach (var actor in bActors.Keys.Union(after.Actors.Keys).OrderBy(x => x, StringComparer.Ordinal))
        {
            bActors.TryGetValue(actor, out var bKeys);
            after.Actors.TryGetValue(actor, out var aKeys);
            var keys = (bKeys?.Keys ?? []).Union(aKeys?.Keys ?? []).OrderBy(x => x, StringComparer.Ordinal);
            foreach (var key in keys)
            {
                IReadOnlyDictionary<string, string>? bFields = null, aFields = null;
                bKeys?.TryGetValue(key, out bFields);
                aKeys?.TryGetValue(key, out aFields);
                var fieldNames = (bFields?.Keys ?? []).Union(aFields?.Keys ?? []).OrderBy(x => x, StringComparer.Ordinal);
                foreach (var f in fieldNames)
                {
                    string? bv = null, av = null;
                    bFields?.TryGetValue(f, out bv);
                    aFields?.TryGetValue(f, out av);
                    if (!string.Equals(bv, av, StringComparison.Ordinal))
                        changes.Add(new StateChange($"{actor}[{key}].{f}", bv, av));
                }
            }
        }

        var (consumed, sent) = MailboxDelta(before, after);
        foreach (var m in consumed) changes.Add(new StateChange("mailbox", m.ToString(), null));
        foreach (var m in sent) changes.Add(new StateChange("mailbox", null, m.ToString()));

        var bGlobals = before?.Globals ?? new Dictionary<string, string>();
        foreach (var g in bGlobals.Keys.Union(after.Globals.Keys).OrderBy(x => x, StringComparer.Ordinal))
        {
            bGlobals.TryGetValue(g, out var bv);
            after.Globals.TryGetValue(g, out var av);
            if (!string.Equals(bv, av, StringComparison.Ordinal))
                changes.Add(new StateChange(g, bv, av));
        }
        return changes;
    }

    /// <summary>Multiset difference of mailbox contents: messages removed (consumed) and added (sent).</summary>
    public static (IReadOnlyList<MailboxEntry> Consumed, IReadOnlyList<MailboxEntry> Sent) MailboxDelta(TraceState? before, TraceState after)
    {
        var remaining = (before?.Mailbox ?? []).Select(m => m.ToString()).ToList();
        var bByText = (before?.Mailbox ?? []).ToLookup(m => m.ToString());
        var sent = new List<MailboxEntry>();
        foreach (var m in after.Mailbox)
        {
            var text = m.ToString();
            int idx = remaining.IndexOf(text);
            if (idx >= 0) remaining.RemoveAt(idx);
            else sent.Add(m);
        }
        var consumed = remaining.Select(t => bByText[t].First()).ToList();
        return (consumed, sent);
    }
}
