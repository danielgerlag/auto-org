using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AutoOrg.Core;
using AutoOrg.Verify.Induction;

namespace AutoOrg.Verify;

/// <summary>
/// Assurance levels of the assurance matrix, strongest first. <see cref="Violated"/> overrides every other level.
/// Mission Control mirrors these identifiers in <c>src/mission-control/assurance-matrix.js</c>.
/// </summary>
public static class AssuranceLevels
{
    /// <summary>Unbounded proof that counts toward `strict_formal` (inside the fuzz-validated fragment).</summary>
    public const string UnboundedValidated = "unbounded-validated";
    /// <summary>Unbounded proof that does not count toward `strict_formal` (outside the fragment, or conditional).</summary>
    public const string UnboundedNotCounted = "unbounded-not-counted";
    /// <summary>Holds in every state of the declared finite model (complete BFS).</summary>
    public const string BoundedExhaustive = "bounded-exhaustive";
    /// <summary>Complete BFS, but the property was never triggered.</summary>
    public const string Vacuous = "vacuous";
    /// <summary>Bounded exploration stopped before a verdict.</summary>
    public const string Inconclusive = "inconclusive";
    /// <summary>Induction ran without establishing the property and no bounded evidence was produced in this run.</summary>
    public const string Unproven = "unproven";
    /// <summary>Only bounded model checking can check this property, and it did not run.</summary>
    public const string BoundedOnly = "bounded-only";
    /// <summary>Induction does not support the property and no bounded evidence was produced in this run.</summary>
    public const string Unsupported = "unsupported";
    public const string NotChecked = "not-checked";
    public const string Violated = "violated";

    public static string Label(string level) => level switch
    {
        UnboundedValidated => "unbounded (validated)",
        UnboundedNotCounted => "unbounded (not counted)",
        _ => level
    };
}

/// <summary>
/// One row of the assurance matrix: the strongest evidence for a declared property, the engines that produced it, the
/// assumptions it rests on and, when it is not the strongest level, the most important reason and a generic fix.
/// </summary>
public sealed record AssuranceRow(string Property, string Kind, string Level, IReadOnlyList<string> Engines, IReadOnlyList<string> Assumptions)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }

    /// <summary>Stable identifier of <see cref="Reason"/> (for example <c>enum</c> or <c>state-field-type</c>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasonKind { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Fix { get; init; }

    /// <summary>Further reasons of the same weight, not shown (fragment reasons apply to the whole spec).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int OtherReasons { get; init; }

    /// <summary>Improvement that does not change the level, such as declaring solver-checked lemmas.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Hint { get; init; }
}

/// <summary>
/// Which engines ran to produce the results given to <see cref="AssuranceMatrix.Build"/>. <c>OutsideFragmentReasons</c>
/// is the union over all obligations (what certificates record); <c>PropertyFragmentReasons</c>, keyed by property,
/// holds the exact exclusions of each obligation's cone of influence when the caller can compute them.
/// </summary>
public sealed record AssuranceRun(bool Bounded, bool Induction, IReadOnlyList<string>? OutsideFragmentReasons = null)
{
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? PropertyFragmentReasons { get; init; }
}

/// <summary>Generic mapping from proof statuses and fuzz-fragment exclusions to one-line fixes. Never spec-specific.</summary>
public static class AssuranceAdvice
{
    public sealed record Advice(string Kind, string Fix);

    /// <summary>A local violation the prover could not reproduce end-to-end (named here so older verifiers need no enum member).</summary>
    public const string LocallyReachable = "LocallyReachable";

    private static readonly Regex SenderBound = new(
        @"If (?<sender>\S+) must never send it, guard its `emit (?<msg>\w+)` so every payload satisfies `(?<bound>[^`]+)`",
        RegexOptions.CultureInvariant);

    // Rules are tried in order. Mirrored in src/mission-control/assurance-matrix.js; keep the kinds in sync.
    private static readonly (string Kind, Regex Pattern, string Fix)[] FragmentRules =
    [
        ("conservation", Rx("^conservation claims$"),
            "Conservation proofs never count, and their claims exclude the whole spec; keep them in a separate spec if other proofs must count."),
        ("no-actors", Rx("^0 actors"), "Declare at least one actor."),
        ("enum", Rx("^enums$"),
            "Model the value as Str constrained by `require x in {...}`, or accept bounded assurance for this spec."),
        ("effect-contract", Rx("^irreversible effect contracts$"),
            "An effect contract on an actor this proof depends on keeps it out of the fragment; keep effect contracts off the proof's cone of influence (or in a separate spec)."),
        ("effect-hash", Rx("^effect_hash$"), "Avoid effect_hash() in the actors, decisions and externs this proof depends on, or accept bounded assurance."),
        ("decision-policy", Rx(@"^decision \S+ uses "), "Use a first, unique, utility, collect or protocol hit policy."),
        ("message-field-type", Rx(@"^message field \S+ has type "),
            "Use a scalar field type (Id, Int, Float, Double, Decimal, Int64, Bool, Str or Hash), for example a Str reference instead of a file or list."),
        ("state-field-type", Rx(@"^state field \S+ has type "),
            "Use Int, Float, Double, Bool, Str, Set<Str> or Set<Role> state, for example Str for a hash."),
        ("overlapping-handlers", Rx("has overlapping handlers"), "Merge the handlers or give each a distinct `from` sender."),
        ("handler-kind", Rx(@"has a `\w+` handler"), "Use message, timer or reminder handlers."),
        ("wildcard-sender", Rx("accepts messages from"), "List explicit senders in the handler's `from` clause."),
        ("statement", Rx(@"uses `\w+` statements"),
            "Use the fuzzed statements (require, assignment, if, emit, decide, judge, extern, call, timers, reminders), or accept bounded assurance."),
    ];

    private const string OtherFix = "See the fuzz-validated fragment in docs/verification/unbounded-proofs.md.";

    private static Regex Rx(string pattern) => new(pattern, RegexOptions.CultureInvariant);

    public static IEnumerable<string> FragmentKinds => FragmentRules.Select(r => r.Kind).Append("fragment");

    /// <summary>Classifies one fuzz-fragment exclusion; a field typed with a declared enum counts as <c>enum</c>.</summary>
    public static Advice ForFragmentReason(string reason, IReadOnlyCollection<string>? enumNames = null)
    {
        if (enumNames is { Count: > 0 } && Regex.Match(reason, @"^(message|state) field \S+ has type (\S+)$") is { Success: true } m
            && enumNames.Contains(m.Groups[2].Value))
            return new("enum", FragmentRules.First(r => r.Kind == "enum").Fix);
        foreach (var (kind, pattern, fix) in FragmentRules)
            if (pattern.IsMatch(reason)) return new(kind, fix);
        return new("fragment", OtherFix);
    }

    /// <summary>Human label of an induction status name; unknown names are split into words.</summary>
    public static string StatusLabel(string? status) => status switch
    {
        null or "" => "no result",
        nameof(InductionStatus.NotInductive) => "not inductive",
        nameof(InductionStatus.ProvedWithLemmas) => "proved with lemmas",
        LocallyReachable => "locally reachable",
        _ => Regex.Replace(status, "(?<=[a-z])(?=[A-Z])", " ").ToLowerInvariant()
    };

    /// <summary>
    /// Next action for an induction status (by name, so statuses added later get a generic fix). With the obligation's
    /// <paramref name="detail"/>, a locally reachable violation points at the sender bound the prover suggested.
    /// </summary>
    public static string ForStatus(string? status, string kind, string? detail = null) => (status, kind) switch
    {
        (LocallyReachable, _) when detail is not null && SenderBound.Match(detail) is { Success: true } m =>
            $"Guard {m.Groups["sender"].Value}'s `emit {m.Groups["msg"].Value}` so every payload satisfies the suggested sender bound " +
            $"`{m.Groups["bound"].Value}`; the inferred sender contract then excludes this trace. If the sender can send it, fix the handler.",
        (LocallyReachable, _) => "Constrain the sender's emit (see the suggested sender contract) or confirm the producer trace with `aorg verify`.",
        (nameof(InductionStatus.Unsupported), "conservation") => "Use the supported conservation fragment; BFS cannot discharge this claim.",
        (nameof(InductionStatus.NotInductive), "conservation") => "Check fresh-key defaults, consumed amounts and committed outbox entries. This is not a reachable trace.",
        (nameof(InductionStatus.NotInductive), "key_invariant") => "Strengthen the relation (or add per-actor invariants) to rule out the pre-state. This is not a reachable trace.",
        (nameof(InductionStatus.Unsupported), "key_invariant") => "Use the supported same-key relation fragment; BFS cannot discharge this claim.",
        (nameof(InductionStatus.Unknown), "ranked_response") => "Check the solver and look for a world input that opens the response and queues the progress message.",
        (nameof(InductionStatus.NotInductive), "ranked_response") => "Check the local invariants, same-key delivery and rank on every pending path.",
        (nameof(InductionStatus.Unsupported), _) => "Use supported constructs for induction or rely only on the bounded check.",
        (nameof(InductionStatus.Unknown), _) => "Check solver diagnostics and retry `aorg prove` with a larger --timeout-ms.",
        (nameof(InductionStatus.NotInductive), _) => "Strengthen the invariant or increase --depth to search for a reachable violation.",
        (nameof(InductionStatus.Undischarged), _) => "Check the producing domains' guarantees and the assumptions they must establish.",
        (nameof(InductionStatus.Violated), _) => "Inspect the counterexample and correct the invariant or handler.",
        (nameof(InductionStatus.Unavailable), _) => "Configure AORG_SMT_SOLVER with Z3 or cvc5, then rerun `aorg prove`.",
        _ => "Run `aorg prove` for obligation diagnostics."
    };
}

/// <summary>
/// Classifies every declared property (verify-block clauses and domain contracts) by the strongest evidence in a set of
/// <see cref="ProofPropertyResult"/>s, the shape certificates record. Unknown induction statuses degrade to
/// <see cref="AssuranceLevels.Unproven"/> with a generic fix, so new prover statuses need no change here.
/// </summary>
public static class AssuranceMatrix
{
    private sealed record Declared(string Verify, string Name, string Kind, IReadOnlyList<string> Actors, bool Unbounded, string? BoundedOnly)
    {
        public string Property => Verify.Length == 0 ? Name : $"{Verify}.{Name}";
        public bool HasBoundedCheck => Kind is not ("conservation" or "key_invariant" or "guarantee" or "assumption");
    }

    public static IReadOnlyList<AssuranceRow> FromCertificate(OrgSpec spec, ProofCertificate cert)
    {
        var engines = cert.Engines ?? [];
        var induction = engines.FirstOrDefault(e => e?.Name == "induction");
        return Build(spec, cert.Properties ?? [], new AssuranceRun(
            Bounded: engines.Any(e => e is { Name: "bfs", Completed: true }),
            Induction: induction is { Completed: true },
            OutsideFragmentReasons: OutsideReasonsFromDetail(induction?.Detail)));
    }

    /// <param name="obligationReasons">Exclusions of one obligation's cone of influence; null when unknown.</param>
    public static IReadOnlyList<AssuranceRow> FromInduction(OrgSpec spec, InductionReport report,
        Func<InductionObligation, IReadOnlyList<string>?>? obligationReasons = null) =>
        Build(spec, InductionResults(report), new AssuranceRun(false, report.SolverAvailable, report.OutsideFragmentReasons)
        {
            PropertyFragmentReasons = PropertyReasons(report, obligationReasons)
        });

    /// <summary>Per-property fragment exclusions of a prover run's proved obligations, keyed like matrix rows.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>>? PropertyReasons(InductionReport report,
        Func<InductionObligation, IReadOnlyList<string>?>? obligationReasons)
    {
        if (obligationReasons is null) return null;
        var exact = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var o in report.Obligations.Where(o => o.Holds))
            if (obligationReasons(o) is { } reasons)
                foreach (var property in o.Covers is { Count: > 0 } covers ? covers : [o.Subject])
                    exact[property] = reasons;
        return exact;
    }

    /// <summary>Fragment exclusions recorded in the induction engine detail of a certificate.</summary>
    public static IReadOnlyList<string> OutsideReasonsFromDetail(string? detail)
    {
        const string marker = "outside the fuzz-validated fragment: ";
        int at = detail?.IndexOf(marker, StringComparison.Ordinal) ?? -1;
        return at < 0 ? [] : detail![(at + marker.Length)..].Split("; ", StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Unbounded property results of a prover run, recorded the same way certificates record them.</summary>
    public static IReadOnlyList<ProofPropertyResult> InductionResults(InductionReport report)
    {
        if (!report.SolverAvailable) return [];
        var results = new List<ProofPropertyResult>();
        foreach (var o in report.Obligations)
        {
            var result = o.Holds ? ProofPropertyResults.Proved
                : o.Status == InductionStatus.Violated ? ProofPropertyResults.Violated
                : ProofPropertyResults.Skipped;
            var kind = o.Kind == "invariant" ? "inductive_invariant" : o.Kind;
            var targets = o.Covers is { Count: > 0 } covers
                ? covers.Select(c => (Verify: c.Split('.', 2)[0], Name: c.Split('.', 2)[1]))
                : [(Verify: "", Name: o.Subject)];
            foreach (var (verify, name) in targets)
                results.Add(new ProofPropertyResult(verify, name, kind, result, "induction", ProofScopes.Unbounded, o.FuzzValidated)
                {
                    Ranking = o.Ranking,
                    InductionStatus = o.Status.ToString(),
                    Detail = o.Detail
                });
        }
        return results;
    }

    public static IReadOnlyList<AssuranceRow> Build(OrgSpec spec, IEnumerable<ProofPropertyResult> results, AssuranceRun run)
    {
        var all = results.Where(r => r is not null).ToList();
        var enums = spec.Enums.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        var rows = new List<AssuranceRow>();
        foreach (var d in Declare(spec))
        {
            var matched = all.Where(r => r.Verify == d.Verify && r.Name == d.Name || r.Verify.Length == 0 && r.Name == d.Property).ToList();
            rows.Add(Classify(spec, d, matched, run, enums));
        }
        return rows;
    }

    private static IEnumerable<Declared> Declare(OrgSpec spec)
    {
        foreach (var v in spec.Verifications)
        {
            foreach (var i in v.Invariants)
                yield return i.TargetCollection == "__global__"
                    ? new(v.Name, i.Name, "invariant", [], false, "correlation-scoped global invariant")
                    : new(v.Name, i.Name, "invariant", [i.TargetCollection], true, null);
            foreach (var t in v.Temporals)
                yield return new(v.Name, t.Name, "temporal", [t.TargetCollection], false, "liveness (`eventually`)");
            foreach (var e in v.EffectList)
                yield return new(v.Name, e.Name, "effect", [e.ActorName], true, null);
            foreach (var r in v.Responses ?? [])
                yield return r.Ranking is null
                    ? new(v.Name, r.Name, "response", [r.TargetCollection], false, "unranked response")
                    : new(v.Name, r.Name, "response", [r.TargetCollection], true, null);
            foreach (var p in v.Precedences ?? [])
                yield return new(v.Name, p.Name, "precedence", [], false, "message precedence");
            foreach (var c in v.ConservationClaims)
                yield return new(v.Name, c.Name, "conservation", c.Left.Concat(c.Right).Select(t => t.Owner).Distinct().ToList(), true, null);
            foreach (var r in v.KeyRelationClaims)
                yield return new(v.Name, r.Name, "key_invariant", r.Binders.Select(b => b.Actor).ToList(), true, null);
        }
        foreach (var domain in spec.Domains)
            foreach (var c in domain.ContractList)
                yield return new("", $"{domain.Name}.{c.Name}", c.Kind == DomainContract.GuaranteeKind ? "guarantee" : "assumption",
                    domain.Actors.Concat(domain.Agents).ToList(), true, null);
    }

    private static AssuranceRow Classify(OrgSpec spec, Declared d, List<ProofPropertyResult> matched, AssuranceRun run, HashSet<string> enums)
    {
        var engines = matched.Select(r => r.Engine).Distinct().ToList();
        var assumptions = Assumptions(spec, d, matched);
        AssuranceRow Row(string level, string? reason = null, string? kind = null, string? fix = null) =>
            new(d.Property, d.Kind, level, engines, assumptions) { Reason = reason, ReasonKind = kind, Fix = fix };

        if (matched.FirstOrDefault(r => r.Result == ProofPropertyResults.Violated) is { } violated)
            return violated is { IsUnbounded: true, Kind: "inductive_invariant" }
                ? Row(AssuranceLevels.Violated, "induction found a trace from the initial state that violates it", "violated",
                    "Inspect the trace (`aorg viz <spec> --prove` animates it), then fix the handler or the property.")
                : violated.IsUnbounded
                // Contract and effect checks start from any invariant-satisfying pre-state or an unconstrained emitter.
                ? Row(AssuranceLevels.Violated, "induction: a single turn can break it, but no trace from the initial state was shown", "violated-obligation",
                    "Inspect the obligation's counterexample in `aorg prove`, then constrain the emitter, strengthen its invariants or fix the contract.")
                : Row(AssuranceLevels.Violated, "bounded model checking found a counterexample", "violated",
                    "Inspect the counterexample (`aorg viz <spec>` animates it), then fix the handler or the property.");

        var unbounded = matched.Where(r => r.IsUnbounded).ToList();
        var bounded = matched.Where(r => !r.IsUnbounded).ToList();
        var proof = unbounded.Where(r => r.Result == ProofPropertyResults.Proved)
            .OrderByDescending(r => r.IsValidatedUnboundedProof).FirstOrDefault();
        if (proof is not null)
        {
            var hint = proof.InductionStatus == nameof(InductionStatus.ProvedWithLemmas)
                ? "Relies on solver-checked lemmas; `aorg prove --apply` declares them so the proof is self-contained."
                : null;
            if (proof.IsValidatedUnboundedProof) return Row(AssuranceLevels.UnboundedValidated) with { Hint = hint };
            var exact = run.PropertyFragmentReasons?.GetValueOrDefault(d.Property);
            var (reason, kind, fix, others) = NotCounted(spec, d, proof, exact ?? run.OutsideFragmentReasons ?? [], exact is null, enums);
            return Row(AssuranceLevels.UnboundedNotCounted, reason, kind, fix) with { OtherReasons = others, Hint = hint };
        }

        var attempt = unbounded.FirstOrDefault();
        var finite = bounded.FirstOrDefault();
        (string Reason, string Kind, string Fix)? Weakness()
        {
            if (attempt is not null)
                return (InductionReason(attempt), "induction-status", AssuranceAdvice.ForStatus(attempt.InductionStatus, attempt.Kind, attempt.Detail));
            if (d.BoundedOnly is { } why)
                return ($"{why} is checked by bounded model checking only", "bounded-kind", BoundedKindFix(d));
            if (d.Unbounded && !run.Induction)
                return ("no unbounded proof in this run", "not-run", "Run `aorg prove` (or `aorg verify --backend induction`) for an unbounded proof.");
            return null;
        }

        switch (finite?.Result)
        {
            case ProofPropertyResults.Proved:
            {
                var w = Weakness();
                return Row(AssuranceLevels.BoundedExhaustive, w?.Reason, w?.Kind, w?.Fix);
            }
            case ProofPropertyResults.Vacuous:
                return Row(AssuranceLevels.Vacuous, finite.Detail ?? "never triggered in the bounded model", "vacuous",
                    "Check the trigger, world inputs and bounds so the property is exercised.");
            case ProofPropertyResults.Skipped:
                return Row(AssuranceLevels.Inconclusive, finite.Detail ?? "bounded exploration stopped before a verdict", "inconclusive",
                    "Raise MaxStates or reduce the bounds, then rerun `aorg verify`.");
        }

        if (attempt is not null)
        {
            var level = attempt.InductionStatus == nameof(InductionStatus.Unsupported) ? AssuranceLevels.Unsupported : AssuranceLevels.Unproven;
            var fix = AssuranceAdvice.ForStatus(attempt.InductionStatus, attempt.Kind, attempt.Detail) + (run.Bounded || !d.HasBoundedCheck ? "" : " Run `aorg verify` for bounded evidence.");
            return Row(level, InductionReason(attempt), "induction-status", fix);
        }
        if (d.BoundedOnly is { } only && !run.Bounded)
            return Row(AssuranceLevels.BoundedOnly, $"{only} is checked by bounded model checking only", "bounded-kind",
                "Run `aorg verify` for its finite result. " + BoundedKindFix(d));
        var missing = new List<string>();
        if (!run.Bounded && d.HasBoundedCheck) missing.Add("`aorg verify`");
        if (!run.Induction && d.Unbounded) missing.Add("`aorg prove`");
        return Row(AssuranceLevels.NotChecked, "no result in this run", "not-run",
            missing.Count > 0 ? $"Run {string.Join(" or ", missing)}." : "Check the verifier diagnostics above.");
    }

    private static string InductionReason(ProofPropertyResult attempt)
    {
        var label = AssuranceAdvice.StatusLabel(attempt.InductionStatus);
        if (attempt.InductionStatus == nameof(InductionStatus.NotInductive)) return $"induction: {label} (counterexample to induction)";
        if (attempt.InductionStatus == AssuranceAdvice.LocallyReachable) return $"induction: {label} (the actor's own turns reach a violation; no sender trace reproduces it)";
        var detail = attempt.Detail?.Trim();
        if (string.IsNullOrEmpty(detail)) return $"induction: {label}";
        int stop = detail.IndexOf(". ", StringComparison.Ordinal);
        return $"induction: {label} ({(stop > 0 ? detail[..stop] : detail.TrimEnd('.'))})";
    }

    private static string BoundedKindFix(Declared d) => d.BoundedOnly switch
    {
        "unranked response" => "Add `decreases <field> under fair_delivery <Msg>` for an unbounded ranked-response proof.",
        "liveness (`eventually`)" => "Restate it as a ranked response (`whenever ... eventually ... decreases ...`) for an unbounded proof.",
        "correlation-scoped global invariant" => "Per-actor invariants (`forall x in Actor: ...`) can be proved unboundedly.",
        _ => "No unbounded engine supports this property kind."
    };

    private static (string Reason, string Kind, string Fix, int Others) NotCounted(OrgSpec spec, Declared d, ProofPropertyResult proof,
        IReadOnlyList<string> outside, bool union, HashSet<string> enums)
    {
        if (proof.Kind == "ranked_response")
            return ($"conditional on reliable per-key fair_delivery {proof.Ranking?.FairDelivery}", "conditional",
                "Ranked responses never count toward strict_formal; the bounded response check is the counted evidence.", 0);
        if (proof.Kind == "conservation")
            return ("conditional on fresh keys, enforced ingress and reliable logical delivery", "conditional",
                "Conservation proofs never count toward strict_formal; they hold under their stated delivery assumptions.", 0);
        if (proof.Kind == "key_invariant")
            return ("same-key relations have no bounded evidence and hold under reliable logical delivery", "conditional",
                "Same-key relations never count toward strict_formal; they hold under their stated delivery assumptions.", 0);
        if (proof.Kind == "effect")
            return ("effect obligations are outside the fuzz-validated fragment", "effect-contract",
                "Effect proofs never count toward strict_formal; the bounded effect check is the counted evidence.", 0);
        if (proof.FuzzValidated is null)
            return ("fuzz-fragment coverage not recorded", "fragment-unknown", "Rebuild the evidence with the current verifier.", 0);
        if (outside.Count == 0)
            return ("outside the fuzz-validated fragment", "fragment", AssuranceAdvice.ForFragmentReason("").Fix, 0);
        if (!union) return Top(outside, _ => 0, enums);
        var handled = spec.Actors.Where(a => d.Actors.Contains(a.Name)).SelectMany(a => a.Handlers.Select(h => h.MsgType)).ToHashSet(StringComparer.Ordinal);
        int Relevance(string reason) =>
            d.Actors.Any(a => Regex.IsMatch(reason, $@"\b{Regex.Escape(a)}\b")) ? 2
            : handled.Any(m => reason.Contains($" {m}.", StringComparison.Ordinal)) ? 1 : 0;
        // The union also lists exclusions of other obligations' cones; prefer one that names this property's actors.
        return Top(outside, Relevance, enums);
    }

    private static (string Reason, string Kind, string Fix, int Others) Top(IReadOnlyList<string> reasons, Func<string, int> relevance, HashSet<string> enums)
    {
        var top = reasons.Select((r, i) => (r, i)).OrderByDescending(x => relevance(x.r)).ThenByDescending(x => x.r.Contains('.'))
            .ThenBy(x => x.i).First().r;
        var advice = AssuranceAdvice.ForFragmentReason(top, enums);
        return (top, advice.Kind, advice.Fix, reasons.Count - 1);
    }

    private static IReadOnlyList<string> Assumptions(OrgSpec spec, Declared d, List<ProofPropertyResult> matched)
    {
        var list = new List<string>();
        if (matched.Any(r => !r.IsUnbounded)) list.Add($"declared bounds of verify {d.Verify}");
        foreach (var r in matched.Where(r => r.IsUnbounded))
            list.Add(r.Kind switch
            {
                "ranked_response" => $"reliable per-key fair_delivery {r.Ranking?.FairDelivery}",
                "conservation" => "fresh keys, enforced ingress, reliable logical delivery",
                "key_invariant" => "every key, typed payload, interleaving and pending-message count; reliable logical delivery",
                "assumption" => "peer domains' proven guarantees",
                _ => "every key, typed payload and interleaving"
            });
        if (matched.Any(r => r.IsUnbounded) && spec.ExternFunctions.Any(f => f.Ensures is not null))
            list.Add("extern results satisfy `ensures`");
        return list.Distinct(StringComparer.Ordinal).ToList();
    }
}
