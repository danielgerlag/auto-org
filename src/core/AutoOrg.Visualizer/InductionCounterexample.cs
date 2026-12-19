using System.Text.RegularExpressions;
using AutoOrg.Core;
using AutoOrg.Verify;
using AutoOrg.Verify.Induction;

namespace AutoOrg.Visualizer;

/// <summary>
/// Turns an `aorg prove` counterexample (a reachable trace or a counterexample to induction) into the bootstrap
/// <c>counterexample</c> payload the trace player already animates for BFS counterexamples. The prover reasons about one
/// actor instance, so every frame holds that instance alone; the consumed message is the step's mailbox delta.
/// </summary>
public static class InductionCounterexample
{
    public const string ViolationKind = "InductionViolation";
    public const string CtiKind = "InductionCti";
    public const string LocalKind = "InductionLocal";

    private static readonly Regex MessageHandler = new(@"^on (\w+): (\w+)(?: from (.+))?$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The obligation worth animating: a reachable violation, then a locally reachable one, then an unproved
    /// counterexample to induction, then the CTI that made a proof need lemmas.
    /// </summary>
    public static InductionObligation? Select(InductionReport report) =>
        report.Obligations.FirstOrDefault(o => o.Status == InductionStatus.Violated && o.Trace is { Count: > 0 })
        ?? report.Obligations.FirstOrDefault(o => IsLocal(o) && o.Trace is { Count: > 0 })
        ?? report.Obligations.FirstOrDefault(o => o.Status == InductionStatus.Violated && o.InitialState is not null)
        ?? report.Obligations.FirstOrDefault(o => !o.Holds && o.Cti is not null)
        ?? report.Obligations.FirstOrDefault(o => o.Cti is not null);

    public static object? BuildPayload(OrgSpec spec, InductionObligation o)
    {
        var handlers = (o.Trace?.Select(s => s.Handler) ?? []).Append(o.Cti?.Handler).OfType<string>().ToList();
        var actor = ResolveActor(spec, o, handlers);
        var name = actor?.Name ?? o.Subject.Split('.')[0];
        var keyName = actor?.KeyBy?.Name ?? "key";
        var traceKey = o.Trace?.SelectMany(s => s.Message).FirstOrDefault(b => b.Name == keyName)?.Value;
        var key = (o.Trace is { Count: > 0 } ? traceKey : o.Cti?.Key ?? traceKey)?.Trim('"') ?? "k";

        TraceState Frame(IEnumerable<ModelBinding> fields, MailboxEntry? pending = null) => new(
            new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>>
            {
                [name] = new Dictionary<string, IReadOnlyDictionary<string, string>> { [key] = fields.ToDictionary(b => b.Name, b => b.Value) }
            },
            pending is null ? [] : [pending],
            new Dictionary<string, string>());

        var steps = new List<VerificationStep>();
        TraceState initial;
        string kind;
        bool local = IsLocal(o) && o.Trace is { Count: > 0 };
        bool reachable = local || o.Status == InductionStatus.Violated && (o.Trace is { Count: > 0 } || o.InitialState is not null);
        if (!reachable && o.Cti is null) return null;
        if (reachable)
        {
            kind = local ? LocalKind : ViolationKind;
            var start = o.InitialState ?? Defaults(actor);
            initial = Frame(start);
            var previous = start;
            foreach (var s in o.Trace ?? [])
            {
                steps.Add(Step(actor, name, s.Handler, s.Message, s.Effects, previous, s.StateAfter, Frame));
                previous = s.StateAfter;
            }
        }
        else
        {
            // A violated guarantee is an emit check from an invariant-satisfying pre-state, not a trace from defaults.
            kind = o.Status == InductionStatus.Violated ? ViolationKind : CtiKind;
            var cti = o.Cti!;
            initial = Frame(cti.PreState);
            steps.Add(Step(actor, name, cti.Handler, cti.Message, cti.Effects, cti.PreState, cti.PostState, Frame));
        }

        var declared = o.Covers is [var cover, ..] ? cover.Split('.', 2) : null;
        var verify = declared is null ? null : spec.Verifications.FirstOrDefault(v => v.Name == declared[0]);
        var invariant = verify?.Invariants.FirstOrDefault(i => i.Name == declared![1]);
        var property = declared?[1] ?? o.Subject;
        var final = (o.Trace is { Count: > 0 } t ? t[^1].StateAfter : o.Cti?.PostState ?? o.InitialState ?? []).ToDictionary(b => b.Name, b => b.Value);
        var violation = new ViolationExplanation(property,
            invariant is null ? o.Detail : AorgExprPrinter.Print(invariant.Predicate),
            verify is null ? null : TraceLocator.LocateProperty(verify, property),
            $"{name}[{key}]", final);
        return new
        {
            report = new
            {
                passed = false,
                verifyName = verify?.Name ?? "",
                failureKind = kind,
                violatedProperty = property,
                exploredStates = (int?)null,
                loopStartIndex = (int?)null,
                counterexampleTrace = steps
            },
            initialState = initial,
            violation,
            note = local
                ? "Locally reachable: this actor's own turns reach the violation, but no sender trace reproduces these inputs end-to-end. `aorg prove` suggests a sender bound that rules it out."
                : !reachable && o.Status == InductionStatus.Violated
                ? "Emit check from `aorg prove`: from a pre-state that satisfies the proven invariants, this turn emits a message that violates the contract. The pre-state may be unreachable."
                : kind == CtiKind && o.Holds
                ? "Counterexample to induction for the invariant as stated. `aorg prove` proved it with solver-checked lemmas that exclude this pre-state; `aorg prove --apply` declares them."
                : kind == CtiKind
                ? "Counterexample to induction from `aorg prove`: the pre-state satisfies every proven invariant but may be unreachable. Rule it out with a lemma or fix the handler."
                : "Reachable violation found by `aorg prove` over unbounded payload values (one actor instance's turns; other actors are not modelled)."
        };
    }

    private static bool IsLocal(InductionObligation o) => o.Status.ToString() == AssuranceAdvice.LocallyReachable;

    private static VerificationStep Step(ActorDecl? actor, string name, string label, IReadOnlyList<ModelBinding> message,
        IReadOnlyList<ModelBinding> effects, IReadOnlyList<ModelBinding> before, IReadOnlyList<ModelBinding> after,
        Func<IEnumerable<ModelBinding>, MailboxEntry?, TraceState> frame)
    {
        var match = MessageHandler.Match(label);
        var sender = match.Success && match.Groups[3].Success ? match.Groups[3].Value.Split(',')[0].Trim() : name;
        MailboxEntry? consumed = null;
        if (match.Success)
        {
            var prefix = match.Groups[1].Value + ".";
            consumed = new MailboxEntry(sender, name, match.Groups[2].Value, message.Where(b => b.Name.StartsWith(prefix, StringComparison.Ordinal))
                .ToDictionary(b => b.Name[prefix.Length..], b => b.Value));
        }
        var handler = actor?.Handlers.FirstOrDefault(h => Label(h) == label);
        var action = effects.Count == 0 ? label : $"{label} [{string.Join(", ", effects.Select(e => $"{e.Name} = {e.Value}"))}]";
        return new VerificationStep(sender, action, string.Join(", ", after.Select(b => $"{b.Name}={b.Value}")))
        {
            PreviousState = frame(before, consumed),
            State = frame(after, null),
            Guards = [],
            Node = name,
            Location = AorgSourceMap.Get(handler)
        };
    }

    private static IReadOnlyList<ModelBinding> Defaults(ActorDecl? actor) => actor is null ? [] :
        ActorInstanceState.CreateInitial(actor).Fields.Select(kv => new ModelBinding(kv.Key, TraceValue.Format(kv.Value))).ToList();

    // Mirrors the prover's handler description, so a label identifies one handler including its sender clause.
    private static string Label(ActorHandler h) => h.HandlerKind == "message"
        ? $"on {h.ParamName}: {h.MsgType} from {string.Join(", ", h.AllowedSources)}"
        : $"on {h.HandlerKind} {h.MsgType}";

    private static ActorDecl? ResolveActor(OrgSpec spec, InductionObligation o, IReadOnlyList<string> handlers)
    {
        if (o.Cti?.Actor is { } recorded && spec.Actors.FirstOrDefault(a => a.Name == recorded) is { } emitter) return emitter;
        var head = o.Subject.Split('.')[0];
        if (spec.Actors.FirstOrDefault(a => a.Name == head) is { } direct) return direct;
        var effect = spec.Verifications.SelectMany(v => v.EffectList.Select(e => (Subject: $"{v.Name}.{e.Name}", e.ActorName)))
            .FirstOrDefault(e => e.Subject == o.Subject).ActorName;
        if (spec.Actors.FirstOrDefault(a => a.Name == effect) is { } owner) return owner;
        // Only an unambiguous match: guessing between actors with the same handlers would mislabel the trace.
        var candidates = spec.Actors.Where(a => handlers.Count > 0 && handlers.All(label => a.Handlers.Any(h => Label(h) == label))).Take(2).ToList();
        return candidates is [var only] ? only : null;
    }
}
