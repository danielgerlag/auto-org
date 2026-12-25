using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AutoOrg.Core;

namespace AutoOrg.Verify;

/// <summary>A TLC counterexample mapped back to `.aorg`-level trace steps (same shape as BFS traces).</summary>
public sealed record TlcCounterexample(
    string? ViolatedProperty,
    string? AorgProperty,
    string FailureKind, // "SafetyInvariant" | "MailboxLimitExceeded" | "ContractViolation" | "TemporalLiveness" | "Deadlock" | "ActionProperty" | "Unknown"
    TraceState? InitialState,
    IReadOnlyList<VerificationStep> Steps,
    int? LoopStartIndex);
// LoopStartIndex: for a TLC lasso ("Back to state N"), the index into Steps of the first step of the loop, as in
// VerificationReport.LoopStartIndex: the last step (the one TLC prints after "Back to state") returns to the state
// reached just before it. Null for safety traces and stuttering (deadlock-like) liveness witnesses.

/// <summary>Parsed TLA+ value as printed by TLC.</summary>
public abstract record TlaValue
{
    public sealed record Str(string Value) : TlaValue;
    public sealed record Num(long Value) : TlaValue;
    public sealed record Bool(bool Value) : TlaValue;
    public sealed record Atom(string Name) : TlaValue;
    public sealed record Rec(IReadOnlyList<KeyValuePair<string, TlaValue>> Fields) : TlaValue;
    public sealed record Set(IReadOnlyList<TlaValue> Items) : TlaValue;
    public sealed record Seq(IReadOnlyList<TlaValue> Items) : TlaValue;
    public sealed record Fn(IReadOnlyList<KeyValuePair<TlaValue, TlaValue>> Pairs) : TlaValue;

    public TlaValue? Field(string name) => this is Rec r ? r.Fields.FirstOrDefault(f => f.Key == name).Value : null;

    /// <summary>Raw text for keys/identifiers (strings unquoted).</summary>
    public string Raw() => this is Str s ? s.Value : Render();

    /// <summary>Canonical rendering matching <see cref="TraceValue.Format"/> (strings quoted, sets sorted, TRUE → true).</summary>
    public string Render() => this switch
    {
        Str s => TraceValue.Quote(s.Value),
        Num n => n.Value.ToString(CultureInfo.InvariantCulture),
        Bool b => b.Value ? "true" : "false",
        Atom a => a.Name == TlaEmitter.NullValue ? "null" : a.Name,
        Rec r => "{" + string.Join(", ", r.Fields.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => $"{f.Key}: {f.Value.Render()}")) + "}",
        Set s => "{" + string.Join(", ", s.Items.Select(i => i.Render()).OrderBy(x => x, StringComparer.Ordinal)) + "}",
        Seq q => "<<" + string.Join(", ", q.Items.Select(i => i.Render())) + ">>",
        Fn f => "{" + string.Join(", ", f.Pairs.Select(p => $"{p.Key.Raw()}: {p.Value.Render()}").OrderBy(x => x, StringComparer.Ordinal)) + "}",
        _ => "?"
    };

    /// <summary>Key/value view of a TLC function or record (TLC prints string-domain functions as <c>("k" :> v @@ ...)</c>).</summary>
    public IEnumerable<KeyValuePair<string, TlaValue>> Entries() => this switch
    {
        Fn f => f.Pairs.Select(p => new KeyValuePair<string, TlaValue>(p.Key.Raw(), p.Value)),
        Rec r => r.Fields,
        Seq q => q.Items.Select((v, i) => new KeyValuePair<string, TlaValue>((i + 1).ToString(CultureInfo.InvariantCulture), v)),
        _ => []
    };

    public IReadOnlyList<TlaValue> Elements() => this switch
    {
        Set s => s.Items,
        Seq q => q.Items,
        _ => []
    };
}

/// <summary>
/// Parses TLC's textual error trace (<c>Error: ... / State N: &lt;Action ...&gt; / /\ var = value</c>) and maps
/// the states and `TlaEmitter` action names (<c>World_i_Ext_Msg_Step</c>, <c>Actor_A_Hi_Msg_Step</c>,
/// <c>Actor_A_Hi_ResumeY_Step</c>, <c>Unhandled_A_Step</c>, <c>Agent_A_Step</c>, <c>Human_Approval_Step</c> /
/// <c>Human_Approval_Role_R</c>) back to `.aorg` principals/actions, structured <see cref="TraceState"/>s, diffs, and
/// source locations. <c>mailboxes</c> is a bag (<c>(msg :&gt; n @@ ...)</c>, empty <c>&lt;&lt; &gt;&gt;</c>); timer and
/// reminder ticks in it become the <c>timers</c>/<c>reminders</c> globals and in-progress agent activations
/// (payload field <c>_ao_turn</c>) are bookkeeping, as in the BFS checker's trace states.
/// </summary>
public static partial class TlcTraceParser
{
    [GeneratedRegex(@"^Error:\s+Invariant\s+(\S+)\s+is violated", RegexOptions.Multiline)]
    private static partial Regex InvariantRegex();

    [GeneratedRegex(@"^Error:\s+(Temporal properties were violated|Temporal property \S+ was violated|Deadlock reached|Action property (\S+) is violated)", RegexOptions.Multiline)]
    private static partial Regex OtherErrorRegex();

    [GeneratedRegex(@"^State\s+(\d+):\s*(.*)$")]
    private static partial Regex StateHeaderRegex();

    [GeneratedRegex(@"^<(\S+)(?:\s+line\s+\d+.*)?>$")]
    private static partial Regex ActionNameRegex();

    [GeneratedRegex(@"^Back to state:?\s*(\d+):?\s*(.*)$")]
    private static partial Regex BackToStateRegex();

    [GeneratedRegex(@"^Unhandled_(.+)_Step$")]
    private static partial Regex DropStepRegex();

    [GeneratedRegex(@"^Role_Task_(Step|Role_.+)$")]
    private static partial Regex RoleTaskStepRegex();

    [GeneratedRegex(@"^World_\d+_.+_Step$")]
    private static partial Regex WorldStepRegex();

    [GeneratedRegex(@"^Actor_(.+?)_H(\d+)_(.+)_Step$")]
    private static partial Regex ActorStepRegex();

    [GeneratedRegex(@"^Agent_(.+)_Step$")]
    private static partial Regex AgentStepRegex();

    private sealed record RawState(int Number, string Header, Dictionary<string, TlaValue> Vars);

    /// <summary>Like <see cref="Parse"/> but never throws (returns null on unrecognized output).</summary>
    public static TlcCounterexample? TryParse(string tlcOutput, OrgSpec? spec = null, VerifyDecl? verify = null)
    {
        try { return Parse(tlcOutput, spec, verify); }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException or InvalidOperationException) { return null; }
    }

    /// <summary>
    /// Parses a TLC run's output. Returns null when the output contains no error trace.
    /// Pass <paramref name="spec"/>/<paramref name="verify"/> to resolve handler message types and `.aorg` source spans.
    /// </summary>
    public static TlcCounterexample? Parse(string tlcOutput, OrgSpec? spec = null, VerifyDecl? verify = null)
    {
        var text = string.Join('\n', tlcOutput.Replace("\r\n", "\n").Split('\n').Where(l => !l.StartsWith("@!@!@", StringComparison.Ordinal)));

        string? violated = null;
        string kind = "Unknown";
        var inv = InvariantRegex().Match(text);
        if (inv.Success)
        {
            violated = inv.Groups[1].Value;
            kind = violated switch
            {
                "Inv_MailboxLimitExceeded" => "MailboxLimitExceeded",
                "Inv_ContractViolation" => "ContractViolation",
                _ => "SafetyInvariant"
            };
        }
        else
        {
            var other = OtherErrorRegex().Match(text);
            if (other.Success)
            {
                if (other.Groups[1].Value.StartsWith("Temporal", StringComparison.Ordinal)) kind = "TemporalLiveness";
                else if (other.Groups[1].Value.StartsWith("Deadlock", StringComparison.Ordinal)) kind = "Deadlock";
                else { kind = "ActionProperty"; violated = other.Groups[2].Value; }
            }
        }

        var states = ParseStates(text, out var loopBack, out var loopBackHeader, out bool stuttering);
        if (states.Count == 0) return null;

        string? aorgProperty = ResolveAorgProperty(violated, kind, verify);
        // The emitter records the kernel outcome code (e.g. ENSURES_UNSATISFIED) in the failure state.
        if (kind == "ContractViolation" && states[^1].Vars.TryGetValue("contractViolation", out var code))
            aorgProperty = code.Raw();
        var traceStates = states.Select(s => ToTraceState(s, spec)).ToList();
        var steps = new List<VerificationStep>();
        for (int i = 1; i < states.Count; i++)
        {
            var step = MapStep(states[i - 1], states[i], traceStates[i - 1], traceStates[i], spec);
            if (spec is not null && verify is not null)
                step = step with { Location = TraceLocator.Locate(spec, verify, step) };
            steps.Add(step);
        }

        int? loopStart = null;
        if (loopBack is int target && target >= 1 && target <= states.Count)
        {
            // TLC prints the step that closes the lasso after "Back to state N": it leads from the last state back to state N.
            loopStart = target - 1;
            var closing = states[target - 1] with { Header = loopBackHeader ?? "" };
            var step = MapStep(states[^1], closing, traceStates[^1], traceStates[target - 1], spec);
            if (string.IsNullOrEmpty(loopBackHeader))
                step = step with { Principal = "TLC", Action = $"cycle: returns to the state before step {target}" };
            else if (spec is not null && verify is not null)
                step = step with { Location = TraceLocator.Locate(spec, verify, step) };
            steps.Add(step);
        }
        else if (stuttering)
        {
            var last = traceStates[^1];
            steps.Add(new VerificationStep("TLC", "stuttering: no further step is ever taken", Summarize(last))
            {
                PreviousState = last,
                State = last
            });
        }

        return new TlcCounterexample(violated, aorgProperty, kind, traceStates[0], steps, loopStart);
    }

    private static string? ResolveAorgProperty(string? violated, string kind, VerifyDecl? verify)
    {
        if (verify is null)
        {
            if (violated is null) return null;
            return violated.StartsWith("Inv_", StringComparison.Ordinal) ? violated[4..]
                : violated.StartsWith("Prop_", StringComparison.Ordinal) ? violated[5..] : violated;
        }
        if (kind == "TemporalLiveness")
            return verify.Temporals.Count == 1 ? verify.Temporals[0].Name : null;
        if (violated is null) return null;
        // The emitter's built-in mailbox bound check; a user invariant with that name is emitted as Inv_u_...
        if (violated is "Inv_MailboxLimitExceeded" or "Inv_ContractViolation") return null;
        var props = verify.Invariants.Concat(verify.Temporals).ToList();
        // Exact names first (TlaEmitter prefixes identifiers that collide with reserved names with `u_`), so a property
        // whose name is a suffix of another's is never reported for it.
        var match = props.FirstOrDefault(p => violated == $"Inv_{TlaEmitter.SafeId(p.Name)}" || violated == $"Prop_{TlaEmitter.SafeId(p.Name)}")
                    ?? props.FirstOrDefault(p => violated == $"Inv_{p.Name}" || violated == $"Prop_{p.Name}"
                        || violated == $"Inv_u_{p.Name}" || violated == $"Prop_u_{p.Name}" || violated == p.Name)
                    ?? props.FirstOrDefault(p => violated.EndsWith("_" + p.Name, StringComparison.Ordinal));
        return match?.Name ?? violated;
    }

    private static List<RawState> ParseStates(string text, out int? loopBack, out string? loopBackHeader, out bool stuttering)
    {
        loopBack = null;
        loopBackHeader = null;
        stuttering = false;
        var states = new List<RawState>();
        var lines = text.Split('\n');
        int i = 0;
        while (i < lines.Length)
        {
            var line = lines[i].TrimEnd();
            // TLC 2.19 prints the lasso closure on its own line ("Back to state 5: <Action ...>"); older versions as a state header.
            var standaloneBack = BackToStateRegex().Match(line);
            if (standaloneBack.Success)
            {
                loopBack = int.Parse(standaloneBack.Groups[1].Value, CultureInfo.InvariantCulture);
                loopBackHeader = standaloneBack.Groups[2].Value.Trim();
                i++;
                continue;
            }
            var hm = StateHeaderRegex().Match(line);
            if (!hm.Success) { i++; continue; }
            int number = int.Parse(hm.Groups[1].Value, CultureInfo.InvariantCulture);
            var header = hm.Groups[2].Value.Trim();
            i++;

            var back = BackToStateRegex().Match(header);
            if (back.Success)
            {
                loopBack = int.Parse(back.Groups[1].Value, CultureInfo.InvariantCulture);
                loopBackHeader = back.Groups[2].Value.Trim();
                continue;
            }
            if (header.StartsWith("Stuttering", StringComparison.Ordinal))
            {
                stuttering = true;
                continue;
            }

            var body = new List<string>();
            while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]) && !StateHeaderRegex().IsMatch(lines[i].TrimEnd()))
            {
                body.Add(lines[i].TrimEnd());
                i++;
            }
            states.Add(new RawState(number, header, ParseAssignments(body)));
        }
        return states;
    }

    private static Dictionary<string, TlaValue> ParseAssignments(List<string> body)
    {
        var vars = new Dictionary<string, TlaValue>(StringComparer.Ordinal);
        var chunks = new List<StringBuilder>();
        foreach (var line in body)
        {
            if (line.StartsWith("/\\ ", StringComparison.Ordinal) || chunks.Count == 0)
                chunks.Add(new StringBuilder(line.StartsWith("/\\ ", StringComparison.Ordinal) ? line[3..] : line));
            else
                chunks[^1].Append(' ').Append(line.Trim());
        }
        foreach (var chunk in chunks)
        {
            var s = chunk.ToString();
            int eq = s.IndexOf(" = ", StringComparison.Ordinal);
            if (eq <= 0) continue;
            var name = s[..eq].Trim();
            try { vars[name] = new ValueParser(s[(eq + 3)..]).ParseTop(); }
            catch (FormatException) { vars[name] = new TlaValue.Atom(s[(eq + 3)..].Trim()); }
        }
        return vars;
    }

    /// <summary>
    /// `TlaEmitter` renames identifiers (a <c>u_</c> prefix for TLA+ keywords, escapes for other characters, and a
    /// type suffix on payload fields whose type differs between messages, listed in <paramref name="mangled"/>); undo
    /// that for declared names.
    /// </summary>
    private static string Unmangle(string name, IEnumerable<string>? declared, IReadOnlyDictionary<string, string>? mangled = null)
    {
        if (declared is null) return name;
        var list = declared as IReadOnlyCollection<string> ?? declared.ToList();
        // Generated names never equal a declared payload field, so mapping them first is unambiguous.
        if (mangled is not null && mangled.TryGetValue(name, out var id))
            name = id;
        // SafeId is injective, so its match wins over a declared name that merely looks like another's encoding.
        foreach (var d in list)
            if (TlaEmitter.SafeId(d) == name) return d;
        if (list.Contains(name, StringComparer.Ordinal)) return name;
        foreach (var d in list)
            if (name == "u_" + d) return d;
        return name;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<OrgSpec, IReadOnlyDictionary<string, string>> MangledNames = new();

    /// <summary>The payload fields of a role-task response or timeout message, which have no `msg` declaration.</summary>
    private static List<string>? RoleTaskPayloadFields(OrgSpec spec, string type, string? dst)
    {
        var key = spec.Actors.FirstOrDefault(a => a.Name == dst)?.KeyBy?.Name ?? "task_id";
        if (spec.RoleTaskDecls.FirstOrDefault(t => t.Name == type) is { } task)
            return [key, "role", "principal", "hash", .. task.ResponseFields.Select(f => f.Name)];
        if (spec.RoleTaskDecls.Any(t => OrgStepKernel.RoleTaskTimeoutMsgType(t.Name) == type))
            return [key, "role", "task", "hash"];
        return null;
    }

    private static TraceState ToTraceState(RawState raw, OrgSpec? spec)
    {
        var actors = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>>(StringComparer.Ordinal);
        var mailbox = new List<MailboxEntry>();
        var globals = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (name, value) in raw.Vars.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (name.StartsWith("actor_", StringComparison.Ordinal))
            {
                var actorName = name["actor_".Length..];
                var declared = spec?.Actors.FirstOrDefault(a => a.Name == actorName)?.StateFields.Select(f => f.Name).ToList();
                var byKey = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
                foreach (var (key, inst) in value.Entries())
                {
                    byKey[key] = inst.Entries()
                        .Where(f => f.Key != "_dummy")
                        .ToDictionary(f => Unmangle(f.Key, declared), f => f.Value.Render(), StringComparer.Ordinal);
                }
                actors[actorName] = byKey;
            }
            else if (name == "mailboxes")
            {
                var timers = new List<string>();
                var reminders = new List<string>();
                foreach (var m in BagElements(value))
                {
                    if (IsActivationBookkeeping(m)) continue;
                    var src = m.Field("src")?.Raw();
                    if (src is OrgStepKernel.TimerSender or OrgStepKernel.ReminderSender)
                    {
                        var type = m.Field("type")?.Raw() ?? "";
                        var tickName = type.StartsWith(src + ":", StringComparison.Ordinal) ? type[(src.Length + 1)..] : type;
                        var repeating = m.Field("payload")?.Field("rep") is TlaValue.Bool { Value: true };
                        (src == OrgStepKernel.TimerSender ? timers : reminders)
                            .Add($"{m.Field("dst")?.Raw()}[{m.Field("key")?.Raw()}].{tickName}{(repeating ? "*" : "")}");
                        continue;
                    }
                    mailbox.Add(ToMessage(m, spec));
                }
                globals["timers"] = "{" + string.Join(", ", timers.OrderBy(x => x, StringComparer.Ordinal)) + "}";
                globals["reminders"] = "{" + string.Join(", ", reminders.OrderBy(x => x, StringComparer.Ordinal)) + "}";
            }
            else if (name == "roleTasks")
            {
                globals["roleTasks"] = "{" + string.Join(", ", BagElements(value)
                    .Select(a => $"{a.Field("role")?.Raw()}@{a.Field("actor")?.Raw()}[{a.Field("key")?.Raw()}].{a.Field("task")?.Raw()}#{a.Field("hash")?.Raw()}")
                    .OrderBy(x => x, StringComparer.Ordinal)) + "}";
            }
            else if (name is "worldFired" or "stepParity" or "pendingCount")
            {
                // TLC/Apalache bookkeeping with no `.aorg`-level meaning
            }
            else
            {
                var key = name switch
                {
                    "correlationTokens" => "tokens",
                    "correlationCostCents" => "costCents",
                    _ => name
                };
                globals[key] = value is TlaValue.Set set
                    ? "{" + string.Join(", ", set.Items.Select(x => x.Raw()).OrderBy(x => x, StringComparer.Ordinal)) + "}"
                    // Per-correlation tallies print as functions (empty: `<< >>`); report the largest, like BFS traces.
                    : name is "agentSteps" or "correlationTokens" or "correlationCostCents" && value is TlaValue.Fn or TlaValue.Seq
                        ? value.Entries().Select(e => e.Value is TlaValue.Num n ? n.Value : 0).DefaultIfEmpty(0).Max().ToString(CultureInfo.InvariantCulture)
                        : value.Render();
            }
        }
        return new TraceState(actors, mailbox, globals);
    }

    private static MailboxEntry ToMessage(TlaValue m, OrgSpec? spec)
    {
        var type = m.Field("type")?.Raw() ?? "?";
        var declared = spec?.Messages.FirstOrDefault(d => d.Name == type)?.Fields.Select(f => f.Name).ToList()
            ?? (spec is null ? null : RoleTaskPayloadFields(spec, type, m.Field("dst")?.Raw()));
        var payload = (m.Field("payload")?.Entries() ?? [])
            .Where(p => p.Key is not ("_empty" or "_ao_turn"))
            .ToDictionary(p => Unmangle(p.Key, declared, spec is null ? null : MangledNames.GetValue(spec, TlaEmitter.MangledPayloadNames)), p => p.Value.Render(), StringComparer.Ordinal);
        return new MailboxEntry(m.Field("src")?.Raw() ?? "?", m.Field("dst")?.Raw() ?? "?", type, payload);
    }

    /// <summary>
    /// Elements of a set, sequence, bag (<c>Bags</c> values print as functions from element to count, the empty bag
    /// as <c>&lt;&lt; &gt;&gt;</c>), or a Snowcat-typed per-channel mailbox record (<c>[c_msg_... |-&gt; bag, ...]</c>);
    /// bag elements repeat once per copy.
    /// </summary>
    private static IEnumerable<TlaValue> BagElements(TlaValue v) => v switch
    {
        TlaValue.Rec rec => rec.Fields.SelectMany(f => BagElements(f.Value)),
        TlaValue.Fn fn => fn.Pairs.SelectMany(p => Enumerable.Repeat(p.Key, p.Value is TlaValue.Num n ? (int)Math.Max(0, n.Value) : 1)),
        _ => v.Elements()
    };

    /// <summary>
    /// An agent activation that is still emitting (top-level <c>turn &gt; 0</c> in Snowcat-typed modules, or
    /// <c>_ao_turn</c> in the payload in untyped modules) is not a pending message.
    /// </summary>
    private static bool IsActivationBookkeeping(TlaValue msg) =>
        msg.Field("turn") is TlaValue.Num { Value: > 0 }
        || msg.Field("payload")?.Entries().Any(p => p.Key == "_ao_turn") == true;

    private static (List<TlaValue> Removed, List<TlaValue> Added) SetDelta(RawState before, RawState after, string var)
    {
        IEnumerable<TlaValue> Items(RawState st) => st.Vars.TryGetValue(var, out var v)
            ? (var == "mailboxes" ? BagElements(v).Where(m => !IsActivationBookkeeping(m)) : BagElements(v))
            : [];
        var b = Items(before).ToList();
        var a = Items(after).ToList();
        var bRendered = b.Select(x => x.Render()).ToList();
        var added = new List<TlaValue>();
        foreach (var x in a)
        {
            int idx = bRendered.IndexOf(x.Render());
            if (idx >= 0) { bRendered.RemoveAt(idx); b.RemoveAt(idx); }
            else added.Add(x);
        }
        return (b, added);
    }

    private static string Payload(TlaValue msg) =>
        string.Join(", ", (msg.Field("payload")?.Entries() ?? []).Where(p => p.Key is not ("_empty" or "_ao_turn")).Select(p => $"{p.Key}={p.Value.Raw()}"));

    private static VerificationStep MapStep(RawState before, RawState after, TraceState prevState, TraceState state, OrgSpec? spec)
    {
        var actionName = ActionNameRegex().Match(after.Header) is { Success: true } am ? am.Groups[1].Value : after.Header.Trim('<', '>');
        var (consumedMsgs, sentMsgs) = SetDelta(before, after, "mailboxes");
        var consumed = consumedMsgs.FirstOrDefault();
        actionName = InferActionName(actionName, consumed, before, after, spec);
        string Sends() => sentMsgs.Count == 0 ? "" : " => " + string.Join("; ", sentMsgs.Select(s => $"emit {s.Field("type")?.Raw()}({Payload(s)}) -> {s.Field("dst")?.Raw()}"));

        string principal, action;
        var dropMatch = DropStepRegex().Match(actionName);
        var actorMatch = dropMatch.Success ? Match.Empty : ActorStepRegex().Match(actionName);
        var agentMatch = AgentStepRegex().Match(actionName);
        var summary = Summarize(state);

        if (WorldStepRegex().IsMatch(actionName) || (consumed is null && sentMsgs.Count == 1 && IsWorldSender(sentMsgs[0], spec)))
        {
            var sent = sentMsgs.FirstOrDefault();
            principal = $"World:{sent?.Field("src")?.Raw() ?? actionName}";
            action = sent is null ? actionName : $"emit {sent.Field("type")?.Raw()}({Payload(sent)}) -> {sent.Field("dst")?.Raw()}";
        }
        else if (dropMatch.Success)
        {
            // The runtime's routing ACL rejects a message the actor has no handler for (same wording as the BFS checker).
            principal = dropMatch.Groups[1].Value;
            action = $"drop unhandled {consumed?.Field("type")?.Raw() ?? "message"}";
        }
        else if (actorMatch.Success)
        {
            var actorName = actorMatch.Groups[1].Value;
            var rest = actorMatch.Groups[3].Value;
            int handlerIdx = int.Parse(actorMatch.Groups[2].Value, CultureInfo.InvariantCulture);
            var handler = spec?.Actors.FirstOrDefault(a => a.Name == actorName)?.Handlers.ElementAtOrDefault(handlerIdx);
            if (rest.StartsWith("Resume", StringComparison.Ordinal))
            {
                principal = actorName;
                action = $"resume reentrant {handler?.MsgType ?? rest}";
            }
            else
            {
                var key = consumed?.Field("key")?.Raw();
                principal = key is null ? actorName : $"{actorName}[{key}]";
                var msgType = consumed?.Field("type")?.Raw() ?? handler?.MsgType ?? rest;
                var src = consumed?.Field("src")?.Raw();
                action = src is OrgStepKernel.TimerSender or OrgStepKernel.ReminderSender && msgType.StartsWith(src + ":", StringComparison.Ordinal)
                    ? $"on {(src == OrgStepKernel.TimerSender ? "timer" : "reminder")} {msgType[(src.Length + 1)..]}"
                    : $"on {msgType} from {src ?? "?"}";
            }
            bool actorChanged = !SameActorState(prevState, state, actorName);
            if (!actorChanged && sentMsgs.Count == 0 && prevState.Globals.SequenceEqual(state.Globals))
                action += " [no effect: guard-blocked or no-op]";
            action += Sends();
        }
        else if (agentMatch.Success)
        {
            principal = $"Agent:{agentMatch.Groups[1].Value}";
            action = sentMsgs.Count > 0
                ? string.Join("; ", sentMsgs.Select(s => $"nondet emit {s.Field("type")?.Raw()}({Payload(s)}) -> {s.Field("dst")?.Raw()}"))
                : !string.Equals(prevState.Globals.GetValueOrDefault("escalated"), state.Globals.GetValueOrDefault("escalated"), StringComparison.Ordinal)
                    ? "escalate"
                    : "consume message (no emit)";
        }
        else if (RoleTaskStepRegex().IsMatch(actionName))
        {
            var (removed, added) = SetDelta(before, after, "roleTasks");
            var pending = removed.FirstOrDefault();
            principal = $"Role:{pending?.Field("role")?.Raw() ?? "?"}";
            var key = pending?.Field("key")?.Raw();
            var taskName = pending?.Field("task")?.Raw() ?? "";
            if (sentMsgs.FirstOrDefault(s => s.Field("type")?.Raw() == taskName) is { } respMsg)
                action = $"respond {taskName}({Payload(respMsg)})[{key}]";
            else if (added.FirstOrDefault() is { } reassigned)
                action = $"sla_timeout -> escalate({reassigned.Field("role")?.Raw()})";
            else
                action = $"sla_expire({taskName}, {key})";
        }
        else
        {
            principal = actionName;
            action = consumed is null ? actionName : $"{actionName}: consume {consumed.Field("type")?.Raw()}";
            action += Sends();
        }

        return new VerificationStep(principal, action, summary)
        {
            PreviousState = prevState,
            State = state
        };
    }

    /// <summary>
    /// Older TLC versions (or hand-written modules) label every step with the enclosing operator (e.g. <c>Next</c>);
    /// recover the `TlaEmitter` step kind from what changed.
    /// </summary>
    private static string InferActionName(string actionName, TlaValue? consumed, RawState before, RawState after, OrgSpec? spec)
    {
        if (WorldStepRegex().IsMatch(actionName) || ActorStepRegex().IsMatch(actionName) || DropStepRegex().IsMatch(actionName)
            || AgentStepRegex().IsMatch(actionName) || RoleTaskStepRegex().IsMatch(actionName) || spec is null)
            return actionName;
        var dst = consumed?.Field("dst")?.Raw();
        var type = consumed?.Field("type")?.Raw();
        var actor = dst is null ? null : spec.Actors.FirstOrDefault(a => a.Name == dst);
        if (actor is not null)
        {
            var src = consumed?.Field("src")?.Raw();
            int hi = actor.Handlers.ToList().FindIndex(h => h.MsgType == type && (h.AllowedSources.Contains(src ?? "") || h.AllowedSources.Contains("*")));
            return hi < 0 ? $"Unhandled_{actor.Name}_Step" : $"Actor_{actor.Name}_H{hi}_{type}_Step";
        }
        if (dst is not null && spec.Agents.Any(a => a.Name == dst))
            return $"Agent_{dst}_Step";
        var (removedTasks, _) = SetDelta(before, after, "roleTasks");
        if (removedTasks.Count > 0)
            return "Role_Task_Step";
        return actionName;
    }

    private static bool IsWorldSender(TlaValue sent, OrgSpec? spec)
    {
        var src = sent.Field("src")?.Raw();
        if (src is null) return false;
        if (spec is null) return false;
        return spec.Verifications.Any(v => v.ExternalEmits.Any(e => e.ExternalName == src));
    }

    private static bool SameActorState(TraceState a, TraceState b, string actor)
    {
        a.Actors.TryGetValue(actor, out var x);
        b.Actors.TryGetValue(actor, out var y);
        if (x is null || y is null) return x is null && y is null;
        if (x.Count != y.Count) return false;
        foreach (var (k, fields) in x)
        {
            if (!y.TryGetValue(k, out var other) || fields.Count != other.Count) return false;
            foreach (var (f, v) in fields)
                if (!other.TryGetValue(f, out var ov) || ov != v) return false;
        }
        return true;
    }

    private static string Summarize(TraceState s) => string.Join(" | ",
        s.Actors.SelectMany(a => a.Value.Select(k => $"{a.Key}[{k.Key}]({string.Join(", ", k.Value.Select(f => $"{f.Key}={f.Value}"))})")));

    /// <summary>Recursive-descent parser for TLC-printed values.</summary>
    private sealed class ValueParser(string src)
    {
        private int _i;

        public TlaValue ParseTop()
        {
            var v = ParseValue();
            Skip();
            if (_i < src.Length) throw new FormatException($"Unexpected trailing input at {_i}: '{src[_i..]}'");
            return v;
        }

        private void Skip() { while (_i < src.Length && char.IsWhiteSpace(src[_i])) _i++; }

        private bool Try(string tok)
        {
            Skip();
            if (string.CompareOrdinal(src, _i, tok, 0, tok.Length) == 0) { _i += tok.Length; return true; }
            return false;
        }

        private void Expect(string tok)
        {
            if (!Try(tok)) throw new FormatException($"Expected '{tok}' at {_i} in TLC value '{src}'");
        }

        // value := mapping ( '@@' mapping )*  ;  mapping := primary ( ':>' value-without-@@ )?
        private TlaValue ParseValue()
        {
            var first = ParseMapping();
            if (first is not TlaValue.Fn fn) return first;
            var pairs = fn.Pairs.ToList();
            while (Try("@@"))
            {
                var next = ParseMapping();
                if (next is TlaValue.Fn nf) pairs.AddRange(nf.Pairs);
                else throw new FormatException($"Expected 'k :> v' after '@@' at {_i}");
            }
            return new TlaValue.Fn(pairs);
        }

        private TlaValue ParseMapping()
        {
            var key = ParsePrimary();
            if (Try(":>"))
            {
                var val = ParseMapping();
                return new TlaValue.Fn([new KeyValuePair<TlaValue, TlaValue>(key, val)]);
            }
            return key;
        }

        private TlaValue ParsePrimary()
        {
            Skip();
            if (_i >= src.Length) throw new FormatException("Unexpected end of TLC value");
            char c = src[_i];
            if (c == '"')
            {
                _i++;
                var sb = new StringBuilder();
                while (_i < src.Length && src[_i] != '"')
                {
                    if (src[_i] == '\\' && _i + 1 < src.Length) _i++;
                    sb.Append(src[_i++]);
                }
                _i++;
                return new TlaValue.Str(sb.ToString());
            }
            if (c == '-' || char.IsDigit(c))
            {
                int start = _i++;
                while (_i < src.Length && char.IsDigit(src[_i])) _i++;
                return new TlaValue.Num(long.Parse(src[start.._i], CultureInfo.InvariantCulture));
            }
            if (Try("<<"))
            {
                var items = new List<TlaValue>();
                if (!Try(">>"))
                {
                    do items.Add(ParseValue()); while (Try(","));
                    Expect(">>");
                }
                return new TlaValue.Seq(items);
            }
            if (c == '{')
            {
                _i++;
                var items = new List<TlaValue>();
                if (!Try("}"))
                {
                    do items.Add(ParseValue()); while (Try(","));
                    Expect("}");
                }
                return new TlaValue.Set(items);
            }
            if (c == '[')
            {
                _i++;
                var fields = new List<KeyValuePair<string, TlaValue>>();
                if (!Try("]"))
                {
                    do
                    {
                        Skip();
                        int start = _i;
                        while (_i < src.Length && (char.IsLetterOrDigit(src[_i]) || src[_i] == '_')) _i++;
                        var name = src[start.._i];
                        Expect("|->");
                        fields.Add(new KeyValuePair<string, TlaValue>(name, ParseValue()));
                    } while (Try(","));
                    Expect("]");
                }
                return new TlaValue.Rec(fields);
            }
            if (c == '(')
            {
                _i++;
                var inner = ParseValue();
                Expect(")");
                return inner;
            }
            if (char.IsLetter(c) || c == '_')
            {
                int start = _i;
                while (_i < src.Length && (char.IsLetterOrDigit(src[_i]) || src[_i] == '_')) _i++;
                var word = src[start.._i];
                return word switch
                {
                    "TRUE" => new TlaValue.Bool(true),
                    "FALSE" => new TlaValue.Bool(false),
                    _ => new TlaValue.Atom(word)
                };
            }
            throw new FormatException($"Unexpected character '{c}' at {_i} in TLC value '{src}'");
        }
    }
}
