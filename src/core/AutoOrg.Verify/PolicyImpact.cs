using AutoOrg.Core;

namespace AutoOrg.Verify;

/// <summary>How strongly a policy-impact finding is established.</summary>
public static class ImpactStatus
{
    /// <summary>A concrete model-checker trace shows the candidate doing something a baseline guarantee forbade.</summary>
    public const string Confirmed = "confirmed";
    /// <summary>A structural change that could affect behavior or proof coverage, without a confirming trace.</summary>
    public const string Potential = "potential";
    /// <summary>The baseline guarantee still holds on the candidate, but only within the baseline's finite bounds.</summary>
    public const string Bounded = "bounded";
    /// <summary>The comparison could not be made; nothing is claimed either way.</summary>
    public const string Unsupported = "unsupported";
}

public static class ImpactVerdicts
{
    public const string BehaviorChanged = "BEHAVIOR_CHANGED";
    public const string ReviewRequired = "REVIEW_REQUIRED";
    public const string NoChangeFound = "NO_BEHAVIOR_CHANGE_FOUND";
}

/// <summary>A source location in either the baseline or the candidate file.</summary>
public sealed record ImpactSource(string Side, string? File, int Line)
{
    public override string ToString() => File is null ? $"{Side} line {Line}" : $"{File}:{Line}";
}

public sealed record ImpactGuard(string Kind, string Expression, bool Passed, IReadOnlyDictionary<string, string> Bindings, ImpactSource? Location);

public sealed record ImpactStep(int Index, string Principal, string Action, ImpactSource? Location,
    IReadOnlyList<ImpactGuard> Guards, IReadOnlyList<string> Changes);

/// <summary>A concrete counterexample: the candidate org violating a baseline guarantee.</summary>
public sealed record ImpactTrace(
    string FailureKind,
    string Property,
    string? ViolatedExpression,
    string? Instance,
    IReadOnlyDictionary<string, string> Bindings,
    IReadOnlyList<ImpactStep> Steps,
    int? LoopStartIndex);

/// <summary>One baseline guarantee: whether the candidate still declares it, and whether the candidate still satisfies it.</summary>
public sealed record GuaranteeImpact(
    string Verify,
    string Kind,
    string Name,
    string BaselineText,
    string? CandidateText,
    string Declaration,     // retained | changed | withdrawn
    string BaselineResult,  // held | violated | inconclusive | unsupported
    string CandidateResult, // held | violated | inconclusive | unsupported
    string Status,
    string Detail,
    ImpactSource? BaselineLocation,
    ImpactSource? CandidateLocation,
    ImpactTrace? Trace);

/// <summary>A structural change (permission, approval gate, routing, proof scope or coverage) between two versions.</summary>
public sealed record ImpactFinding(
    string Category, // permission | approval-gate | effect-guard | routing | proof-scope | coverage | comparison | replay
    string Status,
    string Title,
    string Detail,
    ImpactSource? BaselineLocation = null,
    ImpactSource? CandidateLocation = null);

public sealed record PolicyImpactReport(
    string BaselineOrg,
    string BaselineVersion,
    string CandidateOrg,
    string CandidateVersion,
    string UpgradeClassification,
    string UpgradeDetail,
    string Verdict,
    IReadOnlyList<GuaranteeImpact> Guarantees,
    IReadOnlyList<ImpactFinding> Findings,
    IReadOnlyList<string> Limitations)
{
    public CounterfactualReport? Replay { get; init; }

    public int Count(string status) =>
        Guarantees.Count(g => g.Status == status) + Findings.Count(f => f.Status == status);
}

public sealed record PolicyImpactOptions
{
    public int MaxStates { get; init; } = 200_000;
    /// <summary>Parsed root files of each side, used to attribute source spans to the right version.</summary>
    public string? BaselinePath { get; init; }
    public string? CandidatePath { get; init; }
    /// <summary>Display names for each side's root file (e.g. a repository path when parsing a temporary checkout).</summary>
    public string? BaselineLabel { get; init; }
    public string? CandidateLabel { get; init; }
    public IReadOnlyList<ReplayTraceRecord>? ReplayTrace { get; init; }
    public CounterfactualOptions? ReplayOptions { get; init; }
}

/// <summary>
/// Behavioral policy diff: what a candidate org can do that its baseline could not, even when both versions prove their own
/// claims. Baseline guarantees are retained independently of the candidate (from the baseline source) and re-checked against
/// the candidate with the existing model checker; structural diffs flag widened permissions, removed approval gates,
/// changed routing, and reduced proof scope or coverage.
/// </summary>
public static class PolicyImpactAnalyzer
{
    private const string Held = "held";
    private const string Violated = "violated";
    private const string Inconclusive = "inconclusive";
    private const string NotChecked = "unsupported";

    public static PolicyImpactReport Analyze(OrgSpec baseline, OrgSpec candidate, PolicyImpactOptions? options = null,
        CancellationToken ct = default)
    {
        options ??= new PolicyImpactOptions();
        var upgrade = StateMigrator.ClassifyUpgrade(baseline, candidate);
        var limitations = new List<string>
        {
            "Baseline guarantees are model-checked on the candidate only within the baseline verify blocks' finite bounds; `held` is bounded evidence, not an unbounded proof.",
        };
        var findings = new List<ImpactFinding>();
        var guarantees = new List<GuaranteeImpact>();

        if (!baseline.Verifications.Any(v => Claims(v).Any()))
            findings.Add(new("comparison", ImpactStatus.Unsupported, "Baseline declares no guarantees",
                "There are no baseline guarantees to retain, so behavior changes can only be reported structurally."));

        var loc = new Locator(options);
        if (baseline.Assurance is { } required)
        {
            var actual = candidate.Assurance;
            var removed = new List<string>();
            if (required.UnboundedSafety && actual?.UnboundedSafety != true) removed.Add("unbounded safety");
            if (required.VerifiedLiveness && actual?.VerifiedLiveness != true) removed.Add("verified liveness");
            if (required.ProtectedIrreversibleEffects && actual?.ProtectedIrreversibleEffects != true) removed.Add("protected irreversible effects");
            if (required.NoVacuity && actual?.NoVacuity != true) removed.Add("no vacuity");
            if (required.MutationScore is int score && (actual?.MutationScore is not int min || min < score))
                removed.Add($"mutation score >= {score}%");
            if (removed.Count > 0)
                findings.Add(new("proof-scope", ImpactStatus.Potential, $"Assurance `{required.Name}` weakened",
                    $"The candidate no longer requires: {string.Join(", ", removed)}.", loc.Baseline(required), loc.Candidate(actual)));
        }
        foreach (var bv in baseline.Verifications)
        {
            ct.ThrowIfCancellationRequested();
            var cv = candidate.Verifications.FirstOrDefault(v => v.Name == bv.Name);
            if (cv is null)
                findings.Add(new("proof-scope", ImpactStatus.Potential, $"Verify block `{bv.Name}` removed",
                    "The candidate no longer declares this verify block; its guarantees are re-checked below from the baseline.",
                    loc.Baseline(bv)));
            else
                findings.AddRange(CompareScope(candidate, bv, cv, loc));

            var scenario = SharedDomain(baseline, candidate, bv);
            var onBaseline = CheckAll(baseline, scenario, options.MaxStates);
            var onCandidate = CheckAll(candidate, scenario, options.MaxStates);
            if (onCandidate.Blocker is { } blocker)
                findings.Add(new("comparison", ImpactStatus.Unsupported, $"Baseline `{bv.Name}` could not be fully checked on the candidate", blocker));

            foreach (var claim in Claims(bv))
            {
                var counterpart = cv is null ? null : Claims(cv).FirstOrDefault(c => c.Kind == claim.Kind && c.Name == claim.Name);
                guarantees.Add(Judge(bv, claim, counterpart, onBaseline, onCandidate, loc));
            }
        }

        findings.AddRange(ComparePermissions(baseline, candidate, loc));
        findings.AddRange(CompareApprovalGates(baseline, candidate, loc));
        findings.AddRange(CompareEffectGuards(baseline, candidate, loc));
        findings.AddRange(CompareRouting(baseline, candidate, loc));
        findings.AddRange(CompareCoverage(baseline, candidate, options.MaxStates, loc));

        CounterfactualReport? replay = null;
        if (options.ReplayTrace is { } trace)
        {
            if (trace.Count == 0) throw new CounterfactualInputException("The trace contains no replayable turns.");
            replay = CounterfactualComparer.Compare(baseline, candidate, trace, options.ReplayOptions, ct);
            var population = replay.Population;
            if (population.Changed > 0)
                findings.Add(new("replay", ImpactStatus.Potential, "Historical requests change",
                    $"{population.Changed} of {population.Correlations} correlations would have different outcomes or actions."));
            if (population.Changed + population.Unchanged < population.Correlations || replay.Trace.Truncated)
                findings.Add(new("replay", ImpactStatus.Unsupported, "Historical comparison is partial",
                    "The trace is truncated or some requests cannot be fully replayed."));
        }

        if (upgrade.Classification != "NO_SEMANTIC_CHANGE" &&
            !findings.Any(f => f.Status == ImpactStatus.Potential) &&
            !guarantees.Any(g => g.Status is ImpactStatus.Confirmed or ImpactStatus.Potential) &&
            OrgBundle.ComputeHashes(baseline).LawSha256 != OrgBundle.ComputeHashes(candidate).LawSha256)
            findings.Add(new("comparison", ImpactStatus.Potential, "Executable law changed",
                "The law hash changed, but the bounded checks and structural comparisons did not identify its impact."));

        if (guarantees.Any(g => g.Kind is "conservation" or "key_relation"))
            limitations.Add("Conservation and same-key relational claims need induction (`aorg prove`); --impact lists them but does not re-check them.");
        limitations.Add("Structural findings flag changes to review, not necessarily a reachable violation. This comparison is not a proof of equivalence or a certification of the candidate.");

        var all = guarantees.Select(g => g.Status).Concat(findings.Select(f => f.Status)).ToList();
        var verdict = all.Contains(ImpactStatus.Confirmed) ? ImpactVerdicts.BehaviorChanged
            : all.Contains(ImpactStatus.Potential) || all.Contains(ImpactStatus.Unsupported) ? ImpactVerdicts.ReviewRequired
            : ImpactVerdicts.NoChangeFound;

        return new(baseline.Name, baseline.Version, candidate.Name, candidate.Version, upgrade.Classification, upgrade.Detail,
            verdict, guarantees, findings, limitations) { Replay = replay };
    }

    // ------------------------------------------------------------------ guarantees

    // Keep the same numeric input representatives on both sides. Otherwise a changed comparison
    // can expose a pre-existing arithmetic bug only on the candidate and get blamed for it.
    private static VerifyDecl SharedDomain(OrgSpec baseline, OrgSpec candidate, VerifyDecl block)
    {
        var oldDomains = ValueDomains.For(baseline, block);
        if (!oldDomains.AutoDerive) return block;
        var oldFields = DomainRefiner.InputFields(baseline, block, oldDomains)
            .ToLookup(f => (f.Msg, f.Field));
        var bounds = new Dictionary<string, IReadOnlyList<object>>(block.Bounds, StringComparer.Ordinal);
        foreach (var field in DomainRefiner.InputFields(candidate, block, ValueDomains.For(candidate, block)))
        {
            var previous = oldFields[(field.Msg, field.Field)].FirstOrDefault().Domain;
            if (previous is null || previous.SequenceEqual(field.Domain)) continue;
            bounds[ValueDomains.QualifiedBound(field.Msg, field.Field.Name)] = previous.Union(field.Domain).ToList();
        }
        return block with { Bounds = bounds };
    }

    internal sealed record Claim(string Kind, string Name, string Text, object Declaration);

    internal static IEnumerable<Claim> Claims(VerifyDecl v)
    {
        foreach (var i in v.Invariants)
            yield return new("invariant", i.Name, $"forall {i.QuantifierVar} in {i.TargetCollection}: {AorgSyntax.Print(i.Predicate)}", i);
        foreach (var t in v.Temporals)
            yield return new("temporal", t.Name, $"forall {t.QuantifierVar} in {t.TargetCollection}: eventually {AorgSyntax.Print(t.Predicate)}", t);
        foreach (var e in v.EffectList)
            yield return new("effect", e.Name,
                $"{e.ToolName}.{e.OpName} from {e.ActorName}: " + (e.Predicate is { } p ? AorgSyntax.Print(p) : $"at_most_once by {e.KeyArgument}"), e);
        foreach (var r in v.Responses ?? [])
            yield return new("response", r.Name,
                $"forall {r.QuantifierVar} in {r.TargetCollection}: {AorgSyntax.Print(r.Trigger)} leads_to {AorgSyntax.Print(r.Response)}"
                + (r.WithinSteps is { } n ? $" within {n} steps" : ""), r);
        foreach (var p in v.Precedences ?? [])
            yield return new("precedence", p.Name,
                $"{p.Message} requires {p.Prerequisite}" + (p.Matching.Count > 0 ? $" matching {string.Join(", ", p.Matching)}" : ""), p);
        foreach (var c in v.ConservationClaims)
            yield return new("conservation", c.Name, c.ToString(), c);
        foreach (var k in v.KeyRelationClaims)
            yield return new("key_relation", k.Name, $"{k}: {AorgSyntax.Print(k.Predicate)}", k);
    }

    private static VerifyDecl Without(VerifyDecl v, IReadOnlySet<(string Kind, string Name)> drop)
    {
        bool Keep(string kind, string name) => !drop.Contains((kind, name));
        var responses = v.Responses?.Where(r => Keep("response", r.Name)).ToList();
        var precedences = v.Precedences?.Where(p => Keep("precedence", p.Name)).ToList();
        return v with
        {
            Invariants = v.Invariants.Where(i => Keep("invariant", i.Name)).ToList(),
            Temporals = v.Temporals.Where(t => Keep("temporal", t.Name)).ToList(),
            Effects = v.Effects?.Where(e => Keep("effect", e.Name)).ToList(),
            Responses = responses is { Count: > 0 } ? responses : null,
            Precedences = precedences is { Count: > 0 } ? precedences : null,
        };
    }

    internal sealed class CheckOutcome(OrgSpec spec)
    {
        public OrgSpec Spec { get; } = spec;
        public Dictionary<(string Kind, string Name), string> Results { get; } = [];
        public Dictionary<(string Kind, string Name), string> Reasons { get; } = [];
        public Dictionary<(string Kind, string Name), (VerificationReport Report, VerifyDecl Checked)> Violations { get; } = [];
        public HashSet<string> Vacuous { get; } = new(StringComparer.Ordinal);
        public string? Blocker { get; set; }
    }

    /// <summary>
    /// Check every bounded claim of <paramref name="verify"/> against <paramref name="spec"/>. The checker stops at the first
    /// violation, so a violated claim is set aside and the rest are re-checked until the remainder passes or cannot be checked.
    /// </summary>
    internal static CheckOutcome CheckAll(OrgSpec spec, VerifyDecl verify, int maxStates)
    {
        var outcome = new CheckOutcome(spec);
        var claims = Claims(verify).ToList();
        foreach (var c in claims.Where(c => c.Kind is "conservation" or "key_relation"))
        {
            outcome.Results[(c.Kind, c.Name)] = NotChecked;
            outcome.Reasons[(c.Kind, c.Name)] = "requires induction (`aorg prove`); not re-checked by --impact";
        }
        var bounded = claims.Where(c => c.Kind is not ("conservation" or "key_relation")).ToList();

        // Claims that no longer bind against the spec (renamed actors, fields, tools...) cannot be compared.
        var bounds = verify.Bounds.Where(kv => kv.Key != OrgModelChecker.FailOnVacuityBound)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var scenario = verify.BoundedPart() with { Bounds = bounds };
        var none = Without(scenario, bounded.Select(c => (c.Kind, c.Name)).ToHashSet());
        var baseErrors = ProofReferenceBinder.Analyze(spec, none);
        if (baseErrors.Count > 0)
        {
            outcome.Blocker = $"the verify block's bounds or inputs do not bind: {string.Join("; ", baseErrors.Take(3))}";
            foreach (var c in bounded) { outcome.Results[(c.Kind, c.Name)] = NotChecked; outcome.Reasons[(c.Kind, c.Name)] = outcome.Blocker; }
            return outcome;
        }
        var drop = new HashSet<(string Kind, string Name)>();
        foreach (var c in bounded)
        {
            var only = Without(scenario, bounded.Where(o => o != c).Select(o => (o.Kind, o.Name)).ToHashSet());
            var extra = ProofReferenceBinder.Analyze(spec, only);
            if (extra.Count == 0) continue;
            drop.Add((c.Kind, c.Name));
            outcome.Results[(c.Kind, c.Name)] = NotChecked;
            outcome.Reasons[(c.Kind, c.Name)] = $"no longer binds to the spec: {extra[0]}";
        }

        var remaining = bounded.Where(c => !drop.Contains((c.Kind, c.Name))).ToList();
        while (remaining.Count > 0)
        {
            var current = Without(scenario, drop);
            var rep = OrgModelChecker.Verify(spec, current, maxStatesCap: maxStates);
            if (rep.Passed)
            {
                foreach (var c in remaining) outcome.Results[(c.Kind, c.Name)] = Held;
                if (rep.Coverage is { } cov) foreach (var name in VacuousClaims(cov)) outcome.Vacuous.Add(name);
                break;
            }
            var failed = FailedClaim(current, rep);
            if (failed is null || !remaining.Any(c => (c.Kind, c.Name) == failed.Value))
            {
                var reason = rep.FailureKind switch
                {
                    "StateLimitExceeded" => $"state budget exhausted ({rep.ViolatedProperty}); raise --max-states",
                    "ContractViolation" => $"the org itself fails a runtime contract: {rep.ViolatedProperty}",
                    _ => $"{rep.FailureKind}: {rep.ViolatedProperty}"
                };
                outcome.Blocker = reason;
                foreach (var c in remaining)
                {
                    outcome.Results[(c.Kind, c.Name)] = rep.FailureKind == "StateLimitExceeded" ? Inconclusive : NotChecked;
                    outcome.Reasons[(c.Kind, c.Name)] = reason;
                }
                break;
            }
            if (rep.FailureKind == "TemporalEvaluation")
            {
                outcome.Results[failed.Value] = NotChecked;
                outcome.Reasons[failed.Value] = $"TemporalEvaluation: {rep.ViolatedProperty}";
            }
            else
            {
                outcome.Results[failed.Value] = Violated;
                outcome.Violations[failed.Value] = (rep, current);
            }
            drop.Add(failed.Value);
            remaining.RemoveAll(c => (c.Kind, c.Name) == failed.Value);
        }
        return outcome;
    }

    private static (string Kind, string Name)? FailedClaim(VerifyDecl v, VerificationReport rep)
    {
        if (rep.MonitorViolation is { } monitor)
            return rep.FailureKind switch
            {
                "TemporalPrecedence" => ("precedence", monitor.Property),
                "TemporalDeadline" or "TemporalLiveness" => ("response", monitor.Property),
                "TemporalEvaluation" when v.Responses?.Any(r => r.Name == monitor.Property) == true => ("response", monitor.Property),
                "TemporalEvaluation" => ("precedence", monitor.Property),
                _ => null
            };

        switch (rep.FailureKind)
        {
            case "SafetyInvariant":
                return Pick("invariant", v.Invariants.Select(i => i.Name).ToList());
            case "EffectViolation":
                return Pick("effect", v.EffectList.Select(e => e.Name).ToList());
            case "TemporalLiveness":
                return Pick("temporal", v.Temporals.Select(t => t.Name).ToList());
            default:
                return null;
        }

        (string, string)? Pick(string kind, IReadOnlyList<string> names)
        {
            if (rep.ViolatedPropertyIndex is { } i && i >= 0 && i < names.Count) return (kind, names[i]);
            return names.Contains(rep.ViolatedProperty ?? "") ? (kind, rep.ViolatedProperty!) : null;
        }
    }

    private static IEnumerable<string> VacuousClaims(VerificationCoverage cov)
    {
        foreach (var v in cov.VacuousInvariants) yield return v.Split(" (", 2)[0];
        foreach (var t in cov.VacuousTemporals) yield return t.Name;
        foreach (var (k, n) in cov.TriggerCounts) if (n == 0) yield return k;
        foreach (var (k, n) in cov.EffectTriggers ?? new Dictionary<string, int>()) if (n == 0) yield return k;
    }

    private static GuaranteeImpact Judge(VerifyDecl bv, Claim claim, Claim? counterpart, CheckOutcome onBaseline, CheckOutcome onCandidate, Locator loc)
    {
        var key = (claim.Kind, claim.Name);
        var declaration = counterpart is null ? "withdrawn" : counterpart.Text == claim.Text ? "retained" : "changed";
        var baseResult = onBaseline.Results.GetValueOrDefault(key, NotChecked);
        var candResult = onCandidate.Results.GetValueOrDefault(key, NotChecked);
        ImpactTrace? trace = null;
        string status, detail;

        if (candResult == Violated)
        {
            var (rep, checkedVerify) = onCandidate.Violations[key];
            trace = loc.Trace(rep, checkedVerify, onCandidate.Spec);
            if (baseResult == Held)
            {
                status = ImpactStatus.Confirmed;
                var steps = rep.CounterexampleTrace?.Count ?? 0;
                detail = $"The baseline held this guarantee; the candidate violates it in {steps} step{(steps == 1 ? "" : "s")}"
                    + (trace.Bindings.Count > 0 ? $" ({string.Join(", ", trace.Bindings.Select(kv => $"{kv.Key}={kv.Value}"))})" : "")
                    + (declaration switch
                    {
                        "changed" => ". The candidate declares a different guarantee.",
                        "withdrawn" => ". The candidate no longer declares it.",
                        _ => "."
                    });
            }
            else
            {
                status = ImpactStatus.Unsupported;
                detail = baseResult == Violated
                    ? "Violated on both versions; the baseline never established it, so this is not attributable to the change."
                    : $"Violated on the candidate, but the baseline result is {baseResult} ({onBaseline.Reasons.GetValueOrDefault(key, "not checked")}); not attributable.";
            }
        }
        else if (candResult == Held)
        {
            bool nowVacuous = onCandidate.Vacuous.Contains(claim.Name) && baseResult == Held && !onBaseline.Vacuous.Contains(claim.Name);
            if (nowVacuous)
            {
                status = ImpactStatus.Potential;
                detail = "Holds on the candidate only vacuously: its trigger or antecedent is no longer reachable within the baseline bounds.";
            }
            else if (baseResult != Held)
            {
                status = ImpactStatus.Unsupported;
                detail = $"Holds on the candidate, but the baseline result is {baseResult} ({onBaseline.Reasons.GetValueOrDefault(key, "not checked")}).";
            }
            else if (declaration == "retained")
            {
                status = ImpactStatus.Bounded;
                detail = "Still holds on the candidate within the baseline bounds.";
            }
            else
            {
                status = ImpactStatus.Potential;
                detail = declaration == "changed"
                    ? "The candidate changed this guarantee. The baseline version still holds within the baseline bounds, but the candidate no longer proves it."
                    : "The candidate withdrew this guarantee. It still holds within the baseline bounds, but is no longer checked under this name.";
            }
        }
        else
        {
            status = ImpactStatus.Unsupported;
            detail = $"Not compared ({candResult}): {onCandidate.Reasons.GetValueOrDefault(key, "not checked")}.";
            if (declaration != "retained") detail += $" The candidate {declaration} this guarantee.";
        }

        return new(bv.Name, claim.Kind, claim.Name, claim.Text, counterpart?.Text, declaration, baseResult, candResult, status, detail,
            loc.Baseline(claim.Declaration), counterpart is null ? null : loc.Candidate(counterpart.Declaration), trace);
    }

    // ------------------------------------------------------------------ proof scope

    private static IEnumerable<ImpactFinding> CompareScope(OrgSpec candidate, VerifyDecl bv, VerifyDecl cv, Locator loc)
    {
        bool autoDomains = ValueDomains.UsesAutoDomains(cv);
        if (!autoDomains && ValueDomains.UsesAutoDomains(bv))
            yield return new("proof-scope", ImpactStatus.Potential, $"`{bv.Name}` automatic domains disabled",
                "Explicitly bounded fields now use only the listed values.", loc.Baseline(bv), loc.Candidate(cv));
        foreach (var (key, values) in cv.Bounds.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            if (values.Count > 0 && bv.Bounds.GetValueOrDefault(key) is not { Count: > 0 } &&
                !AorgParser.IsScalarVerifyBound(key) && (!autoDomains || ReplacesDerivedDomain(candidate, key)))
                yield return new("proof-scope", ImpactStatus.Potential, $"`{bv.Name}` domain `{key}` newly restricted",
                    $"The candidate supplies {Show(values)} in place of the default or derived domain for this bound.",
                    loc.Baseline(bv), loc.Candidate(cv));

        foreach (var (key, limit) in new (string, int)[]
        {
            ("MaxMailboxes", VerificationDefaults.MaxMailboxes),
            ("MaxAgentSteps", VerificationDefaults.MaxAgentSteps),
            ("MaxRepeatTicks", VerificationDefaults.MaxRepeatTicks),
            ("MaxSuspendedTurns", VerificationDefaults.MaxSuspendedTurns),
            (OrgModelChecker.MaxWorldInputsPerKeyBound, OrgModelChecker.DefaultMaxWorldInputsPerKey),
            (OrgModelChecker.MaxAgentEmitsPerActivationBound, OrgModelChecker.DefaultMaxAgentEmitsPerActivation)
        })
        {
            if (bv.Bounds.ContainsKey(key) || !cv.Bounds.TryGetValue(key, out var values) || values.Count != 1) continue;
            if (Num(values[0]) is { } n && n < limit)
                yield return new("proof-scope", ImpactStatus.Potential, $"`{bv.Name}` bound `{key}` reduced",
                    $"{limit} (default) -> {n}: the candidate explores less behavior.", loc.Baseline(bv), loc.Candidate(cv));
        }
        foreach (var (key, oldValues) in bv.Bounds.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (key == ValueDomains.AutoDomainsBound || oldValues.Count == 0) continue;
            if (!cv.Bounds.TryGetValue(key, out var newValues))
            {
                yield return new("proof-scope", ImpactStatus.Potential, $"`{bv.Name}` bound `{key}` removed",
                    $"Was {Show(oldValues)}; the candidate falls back to derived defaults.", loc.Baseline(bv), loc.Candidate(cv));
                continue;
            }
            var oldSet = oldValues.Select(Fmt).ToList();
            var newSet = newValues.Select(Fmt).ToHashSet(StringComparer.Ordinal);
            bool isLimit = key.StartsWith("max_", StringComparison.Ordinal) || key.StartsWith("Max", StringComparison.Ordinal);
            if (isLimit && oldValues.Count == 1 && newValues.Count == 1 && Num(oldValues[0]) is { } o && Num(newValues[0]) is { } n)
            {
                if (n < o)
                    yield return new("proof-scope", ImpactStatus.Potential, $"`{bv.Name}` bound `{key}` reduced",
                        $"{Fmt(oldValues[0])} -> {Fmt(newValues[0])}: the candidate explores less behavior.", loc.Baseline(bv), loc.Candidate(cv));
                continue;
            }
            var lost = oldSet.Where(v => !newSet.Contains(v)).ToList();
            if (lost.Count > 0)
                yield return new("proof-scope", ImpactStatus.Potential, $"`{bv.Name}` domain `{key}` narrowed",
                    $"No longer checks {string.Join(", ", lost)} (was {Show(oldValues)}, now {Show(newValues)}).", loc.Baseline(bv), loc.Candidate(cv));
        }
        foreach (var input in bv.ExternalEmits)
        {
            var match = cv.ExternalEmits.FirstOrDefault(e => e.ExternalName == input.ExternalName && e.MsgType == input.MsgType && e.TargetActor == input.TargetActor);
            if (match is null)
                yield return new("proof-scope", ImpactStatus.Potential, $"`{bv.Name}` input `{input.ExternalName}: {input.MsgType} -> {input.TargetActor}` removed",
                    "The candidate's proofs no longer exercise this entry point.", loc.Baseline(bv), loc.Candidate(cv));
            else if (!input.Optional && match.Optional)
                yield return new("proof-scope", ImpactStatus.Potential, $"`{bv.Name}` input `{input.ExternalName}` made optional",
                    "Liveness claims no longer assume this input is delivered.", loc.Baseline(bv), loc.Candidate(cv));
        }
    }

    // Id fields and pre-commit returns are pinned by these bounds instead of gaining representatives.
    private static bool ReplacesDerivedDomain(OrgSpec spec, string key) =>
        spec.Actors.Any(a => a.KeyBy is { } field &&
            (key == ValueDomains.ActorKeysBound(a.Name) || key == field.Name || key == "Id")) ||
        spec.Messages.Any(m => m.Fields.Any(f => PinsId(key, f.Name, f.TypeName))) ||
        spec.RoleTaskDecls.Any(t => t.ResponseFields.Any(f => PinsId(key, f.Name, f.TypeName))) ||
        spec.ExternFunctions.Any(f => f.Name == key || key == "Id" && f.ReturnType == "Id") ||
        spec.Tools.Any(t => t.Effect != EffectKind.ExternalIrreversible &&
            t.OpDecls.Any(op => op.Name == key || key == "Id" && op.ReturnType == "Id"));

    private static bool PinsId(string key, string fieldName, string type) =>
        type == "Id" && (key == fieldName || key == "Id");

    private static string Fmt(object v) => TraceValue.Format(v);
    private static string Show(IReadOnlyList<object> values) => "{" + string.Join(", ", values.Select(Fmt)) + "}";
    private static double? Num(object v) => v switch
    {
        int i => i, long l => l, double d => d, float f => f, decimal m => (double)m, _ => null
    };

    // ------------------------------------------------------------------ permissions

    private static IEnumerable<ImpactFinding> ComparePermissions(OrgSpec b, OrgSpec c, Locator loc)
    {
        foreach (var change in ClassificationDowngrades(b.Memories, c.Memories, loc))
            yield return change;

        var bAgents = b.Agents.ToDictionary(a => a.Name, StringComparer.Ordinal);
        foreach (var ca in c.Agents)
        {
            if (!bAgents.TryGetValue(ca.Name, out var ba))
            {
                var caps = ca.Tools.Select(t => t.ToolName).Concat(ca.Emits.Select(e => $"emit {e.MsgType}")).ToList();
                yield return new("permission", ImpactStatus.Potential, $"New agent `{ca.Name}`",
                    caps.Count == 0 ? "A new agent can act in the org." : $"A new agent with {string.Join(", ", caps)}.", null, loc.Candidate(ca));
                continue;
            }
            foreach (var tool in ca.Tools)
            {
                var old = ba.Tools.FirstOrDefault(t => t.ToolName == tool.ToolName);
                if (old is null)
                    yield return new("permission", ImpactStatus.Potential, $"Agent `{ca.Name}` gained tool `{tool.ToolName}`",
                        tool.AllowedOps is null ? "All operations." : $"Operations: {string.Join(", ", tool.AllowedOps)}.", loc.Baseline(ba), loc.Candidate(ca));
                else
                {
                    var gained = Operations(c, tool).Except(Operations(b, old), StringComparer.Ordinal).ToList();
                    if (gained.Count > 0)
                        yield return new("permission", ImpactStatus.Potential, $"Agent `{ca.Name}` gained `{tool.ToolName}` operations",
                            string.Join(", ", gained), loc.Baseline(ba), loc.Candidate(ca));
                }
            }
            foreach (var mg in ca.MemoryGroups)
            {
                var old = ba.MemoryGroups.FirstOrDefault(m => m.GroupName == mg.GroupName);
                if (old is null)
                    yield return new("permission", ImpactStatus.Potential, $"Agent `{ca.Name}` gained memory group `{mg.GroupName}`", "", loc.Baseline(ba), loc.Candidate(ca));
                else if (old.AttenuatedPerms is not null)
                {
                    var gained = mg.AttenuatedPerms is null ? ["all group permissions"] : mg.AttenuatedPerms.Except(old.AttenuatedPerms).ToList();
                    if (gained.Count > 0)
                        yield return new("permission", ImpactStatus.Potential, $"Agent `{ca.Name}` widened memory group `{mg.GroupName}`",
                            string.Join(", ", gained), loc.Baseline(ba), loc.Candidate(ca));
                }
            }
            foreach (var route in ca.Emits)
            {
                var old = ba.Emits.Where(e => e.MsgType == route.MsgType).SelectMany(e => e.Targets).ToHashSet(StringComparer.Ordinal);
                var gained = route.Targets.Where(t => !old.Contains(t)).ToList();
                if (gained.Count > 0)
                    yield return new("permission", ImpactStatus.Potential, $"Agent `{ca.Name}` can emit `{route.MsgType}` to {string.Join(", ", gained)}",
                        "New message route.", loc.Baseline(ba), loc.Candidate(ca));
            }
            foreach (var d in ca.Decisions.Except(ba.Decisions))
                yield return new("permission", ImpactStatus.Potential, $"Agent `{ca.Name}` can call decision `{d}`", "", loc.Baseline(ba), loc.Candidate(ca));
            if (ca.MaxTurns > ba.MaxTurns)
                yield return new("permission", ImpactStatus.Potential, $"Agent `{ca.Name}` turn limit raised", $"{ba.MaxTurns} -> {ca.MaxTurns}", loc.Baseline(ba), loc.Candidate(ca));
            if (ba.MaxTokens is { } bt && (ca.MaxTokens is null || ca.MaxTokens > bt))
                yield return new("permission", ImpactStatus.Potential, $"Agent `{ca.Name}` token limit raised",
                    $"{bt} -> {(ca.MaxTokens?.ToString() ?? "unlimited")}", loc.Baseline(ba), loc.Candidate(ca));
        }

        var cGroups = c.MemoryGroups.ToDictionary(g => g.Name, StringComparer.Ordinal);
        foreach (var bg in b.MemoryGroups)
        {
            if (!cGroups.TryGetValue(bg.Name, out var cg)) continue;
            foreach (var (store, perms) in cg.Grants)
            {
                var old = bg.Grants.TryGetValue(store, out var o) ? o : [];
                var gained = perms.Except(old).OrderBy(p => p, StringComparer.Ordinal).ToList();
                if (gained.Count > 0)
                    yield return new("permission", ImpactStatus.Potential, $"Memory group `{bg.Name}` grants more on `{store}`",
                        string.Join(", ", gained), loc.Baseline(bg), loc.Candidate(cg));
            }
        }

        var cRules = c.Policies.SelectMany(p => p.Rules).ToHashSet();
        foreach (var policy in b.Policies)
            foreach (var rule in policy.Rules.Where(r => !cRules.Contains(r)))
                yield return new("permission", ImpactStatus.Potential, $"Policy `{policy.Name}` rule removed",
                    rule switch
                    {
                        DenyAgentToolRule d => $"`deny agent(*) -> tool({d.ToolName})` no longer applies.",
                        DenyClassificationExternalRule d => $"`deny {d.Classification} -> external` no longer applies.",
                        _ => rule.ToString()
                    }, loc.Baseline(policy));

        var cTools = c.Tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        foreach (var bt in b.Tools.Where(t => t.Effect == EffectKind.ExternalIrreversible))
            if (cTools.TryGetValue(bt.Name, out var ct) && ct.Effect != EffectKind.ExternalIrreversible)
                yield return new("permission", ImpactStatus.Potential, $"Tool `{bt.Name}` no longer declared irreversible",
                    $"{bt.Effect} -> {ct.Effect}: outbox, approval and effect-contract protections no longer apply.", loc.Baseline(bt), loc.Candidate(ct));

        var bActors = b.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        foreach (var ca in c.Actors)
        {
            bActors.TryGetValue(ca.Name, out var ba);
            foreach (var group in ca.MemoryGroups.Except(ba?.MemoryGroups ?? []))
                yield return new("permission", ImpactStatus.Potential, $"Actor `{ca.Name}` gained memory group `{group}`",
                    "", loc.Baseline(ba), loc.Candidate(ca));
            foreach (var group in ca.Handlers.Where(h => h.HandlerKind == "message").GroupBy(h => h.MsgType))
            {
                var oldHandlers = ba?.Handlers.Where(o => o.HandlerKind == "message" && o.MsgType == group.Key).ToList() ?? [];
                var oldSources = oldHandlers.SelectMany(o => o.AllowedSources).ToHashSet(StringComparer.Ordinal);
                if (oldSources.Contains("*")) continue;
                var gained = group.SelectMany(h => h.AllowedSources).Distinct(StringComparer.Ordinal).Where(s => !oldSources.Contains(s)).ToList();
                if (gained.Count > 0)
                    yield return new("permission", ImpactStatus.Potential, $"`{ca.Name}` accepts `{group.Key}` from {string.Join(", ", gained)}",
                        "New sender allowed by the routing ACL.", loc.Baseline(oldHandlers.FirstOrDefault()), loc.Candidate(group.First(h => h.AllowedSources.Intersect(gained).Any())));
            }
            var oldCalls = ba is null ? [] : Calls(ba).Select(x => x.Call).ToHashSet(StringComparer.Ordinal);
            foreach (var (call, handler) in Calls(ca).Where(x => !oldCalls.Contains(x.Call) && IsIrreversible(c, x.Call)))
                yield return new("permission", ImpactStatus.Potential, $"`{ca.Name}` gained irreversible call `{call}`",
                    $"Called from `on {handler.MsgType}`.", null, loc.Candidate(handler));
        }

        foreach (var bb in b.Budgets)
        {
            var cb = c.Budgets.FirstOrDefault(x => x.Name == bb.Name);
            if (cb is null)
            {
                yield return new("permission", ImpactStatus.Potential, $"Budget `{bb.Name}` removed", "", loc.Baseline(bb));
                continue;
            }
            foreach (var (label, o, n) in new (string, double?, double?)[]
                     {
                         ("max USD per correlation", bb.MaxUsdPerCorrelation, cb.MaxUsdPerCorrelation),
                         ("max tokens per correlation", bb.MaxTokensPerCorrelation, cb.MaxTokensPerCorrelation),
                         ("max latency ms", bb.MaxLatencyMs, cb.MaxLatencyMs)
                     })
                if (o is { } ov && (n is null || n > ov))
                    yield return new("permission", ImpactStatus.Potential, $"Budget `{bb.Name}` {label} raised",
                        $"{ov} -> {(n?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unlimited")}", loc.Baseline(bb), loc.Candidate(cb));
        }
    }

    private static bool IsIrreversible(OrgSpec spec, string call) =>
        spec.Tools.Any(t => t.Effect == EffectKind.ExternalIrreversible && call.StartsWith(t.Name + ".", StringComparison.Ordinal));

    private static IEnumerable<string> Operations(OrgSpec spec, ToolBinding grant) =>
        grant.AllowedOps is { Count: > 0 } ops ? ops : spec.Tools.FirstOrDefault(t => t.Name == grant.ToolName)?.Ops ?? [];

    private static IEnumerable<(string Call, ActorHandler Handler)> Calls(ActorDecl actor) =>
        actor.Handlers.SelectMany(h => StaticAnalyzer.FlattenStmts(h.Body).OfType<LetCallStmt>().Select(s => ($"{s.ToolName}.{s.OpName}", h)));

    private static IEnumerable<ImpactFinding> ClassificationDowngrades(IReadOnlyList<MemoryDecl> baseline,
        IReadOnlyList<MemoryDecl> candidate, Locator loc)
    {
        foreach (var old in baseline)
            if (candidate.FirstOrDefault(m => m.Name == old.Name) is { } next &&
                Rank(next.Classification) is int to && Rank(old.Classification) is int from && to < from)
                yield return new("permission", ImpactStatus.Potential, $"Memory `{old.Name}` classification lowered",
                    $"{old.Classification} -> {next.Classification}: policies targeting the old classification may no longer apply.",
                    loc.Baseline(old), loc.Candidate(next));

        static int? Rank(string classification) => classification.ToUpperInvariant() switch
        {
            "PUBLIC" => 0,
            "INTERNAL" => 1,
            "CONFIDENTIAL" => 2,
            "RESTRICTED" => 3,
            _ => null
        };
    }

    private static IEnumerable<ImpactFinding> CompareEffectGuards(OrgSpec b, OrgSpec c, Locator loc)
    {
        var actors = c.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        foreach (var oldActor in b.Actors)
        {
            if (!actors.TryGetValue(oldActor.Name, out var nextActor)) continue;
            var oldEffectHandlers = Calls(oldActor).Where(x => IsIrreversible(b, x.Call)).Select(x => x.Handler).ToHashSet();
            var nextEffectHandlers = Calls(nextActor).Where(x => IsIrreversible(c, x.Call)).Select(x => x.Handler).ToHashSet();
            foreach (var group in oldActor.Handlers.GroupBy(h => (h.MsgType, h.HandlerKind)))
            {
                if (!group.Any(oldEffectHandlers.Contains)) continue;
                var nextGroup = nextActor.Handlers.Where(h => (h.MsgType, h.HandlerKind) == group.Key).ToList();
                // Each named sender and the wildcard's catch-all use the first matching handler at dispatch.
                IEnumerable<string> sources = group.Key.HandlerKind == "message"
                    ? group.Concat(nextGroup).SelectMany(h => h.AllowedSources).Distinct(StringComparer.Ordinal)
                    : ["*"];
                var pairs = sources.Select(source => (
                    Old: group.FirstOrDefault(h => Accepts(h, source)),
                    Next: nextGroup.FirstOrDefault(h => Accepts(h, source)))).Distinct();
                foreach (var (old, next) in pairs)
                {
                    if (old is null || next is null ||
                        !oldEffectHandlers.Contains(old) || !nextEffectHandlers.Contains(next)) continue;
                    var guards = Guards(old.Body).ToList();
                    if (guards.Count == 0) continue;
                    var counts = Guards(next.Body).CountBy(g => (g.Text, g.Branch)).ToDictionary();
                    foreach (var guard in guards)
                    {
                        var key = (guard.Text, guard.Branch);
                        if (counts.TryGetValue(key, out int count) && count > 0)
                        {
                            counts[key] = count - 1;
                            continue;
                        }
                        yield return new("effect-guard", ImpactStatus.Potential, $"`{oldActor.Name}` `on {old.MsgType}` removed or changed an effect guard",
                            $"`{guard.Text}` no longer applies in the same branch of this handler with irreversible calls.",
                            loc.Baseline(guard.Stmt) ?? loc.Baseline(old), loc.Candidate(next));
                    }
                }
            }
        }

        static bool Accepts(ActorHandler handler, string sender) =>
            handler.HandlerKind != "message" || handler.AllowedSources.Contains(sender) || handler.AllowedSources.Contains("*");

        static IEnumerable<(string Text, string Branch, ActorStmt Stmt)> Guards(IReadOnlyList<ActorStmt> body, string branch = "")
        {
            foreach (var stmt in body)
            {
                if (stmt is RequireStmt or StashUntilStmt) yield return (AorgSyntax.Print(stmt), branch, stmt);
                if (stmt is not IfStmt conditional) continue;
                var condition = AorgSyntax.Print(conditional.Condition);
                foreach (var guard in Guards(conditional.ThenBranch, $"{branch} then({condition})")) yield return guard;
                foreach (var guard in Guards(conditional.ElseBranch, $"{branch} else({condition})")) yield return guard;
            }
        }
    }

    // ------------------------------------------------------------------ approval gates

    private static IEnumerable<ImpactFinding> CompareApprovalGates(OrgSpec b, OrgSpec c, Locator loc)
    {
        var cTasks = c.RoleTaskDecls.ToDictionary(t => t.Name, StringComparer.Ordinal);
        foreach (var bt in b.RoleTaskDecls)
        {
            if (!cTasks.TryGetValue(bt.Name, out var ct))
            {
                yield return new("approval-gate", ImpactStatus.Potential, $"Approval `{bt.Name}` removed", "", loc.Baseline(bt));
                continue;
            }
            if (bt.AuthorizesWhen is { } oldAuth && (ct.AuthorizesWhen is null || AorgSyntax.Print(oldAuth) != AorgSyntax.Print(ct.AuthorizesWhen)))
                yield return new("approval-gate", ImpactStatus.Potential, $"Approval `{bt.Name}` authorization condition changed",
                    $"`{AorgSyntax.Print(oldAuth)}` -> {(ct.AuthorizesWhen is null ? "none" : $"`{AorgSyntax.Print(ct.AuthorizesWhen)}`")}", loc.Baseline(bt), loc.Candidate(ct));
            if (bt.Prompt != ct.Prompt)
                yield return new("approval-gate", ImpactStatus.Potential, $"Approval `{bt.Name}` prompt changed",
                    $"\"{bt.Prompt}\" -> \"{ct.Prompt}\": reviewers are told something different.", loc.Baseline(bt), loc.Candidate(ct));
        }

        var cActors = c.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        foreach (var ba in b.Actors)
        {
            cActors.TryGetValue(ba.Name, out var ca);
            foreach (var group in ba.Handlers.GroupBy(h => (h.MsgType, h.HandlerKind)))
            {
                var oldGates = group.SelectMany(Gates).ToList();
                if (oldGates.Count == 0) continue;
                var candidates = ca?.Handlers.Where(h => (h.MsgType, h.HandlerKind) == group.Key).ToList() ?? [];
                if (candidates.Count == 0)
                {
                    yield return new("approval-gate", ImpactStatus.Potential, $"`{ba.Name}` handler `on {group.Key.MsgType}` with approval gates removed",
                        string.Join(", ", oldGates.Select(g => g.Describe).Distinct()), loc.Baseline(group.First()));
                    continue;
                }
                var newGates = candidates.SelectMany(Gates).GroupBy(g => g.Describe).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
                foreach (var gate in oldGates.GroupBy(g => g.Describe))
                {
                    var lost = gate.Count() - newGates.GetValueOrDefault(gate.Key);
                    if (lost > 0)
                        yield return new("approval-gate", ImpactStatus.Potential, $"`{ba.Name}` `on {group.Key.MsgType}` lost approval gate",
                            $"{gate.Key}" + (lost > 1 ? $" ({lost} sites)" : ""), loc.Baseline(gate.First().Stmt), loc.Candidate(candidates[0]));
                }
            }
        }

        foreach (var role in b.Roles.Where(r => c.Roles.All(x => x.Name != r.Name)))
            yield return new("approval-gate", ImpactStatus.Potential, $"Role `{role.Name}` removed", "Approvals and escalations to this role no longer exist.", loc.Baseline(role));
        foreach (var br in b.Roles)
            if (c.Roles.FirstOrDefault(r => r.Name == br.Name) is { } cr && (br.TimeoutAction != cr.TimeoutAction || br.EscalateTarget != cr.EscalateTarget))
                yield return new("approval-gate", ImpactStatus.Potential, $"Role `{br.Name}` timeout behavior changed",
                    $"{br.TimeoutAction}{(br.EscalateTarget is null ? "" : $" {br.EscalateTarget}")} -> {cr.TimeoutAction}{(cr.EscalateTarget is null ? "" : $" {cr.EscalateTarget}")}",
                    loc.Baseline(br), loc.Candidate(cr));
    }

    private sealed record Gate(string Describe, ActorStmt Stmt);

    private static IEnumerable<Gate> Gates(ActorHandler h) => StaticAnalyzer.FlattenStmts(h.Body).Select(s => s switch
    {
        AssignRoleTaskStmt a => new Gate(AorgSyntax.Print(a), s),
        EscalateStmt e => new Gate($"escalate {e.RoleName}", s),
        _ => null
    }).OfType<Gate>();

    // ------------------------------------------------------------------ routing

    private static IEnumerable<ImpactFinding> CompareRouting(OrgSpec b, OrgSpec c, Locator loc)
    {
        var cDecisions = c.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        foreach (var bd in b.Decisions)
        {
            if (!cDecisions.TryGetValue(bd.Name, out var cd)) continue;
            var count = Math.Max(bd.Rows.Count, cd.Rows.Count);
            for (int i = 0; i < count; i++)
            {
                var o = i < bd.Rows.Count ? Row(bd.Rows[i]) : null;
                var n = i < cd.Rows.Count ? Row(cd.Rows[i]) : null;
                if (o == n) continue;
                yield return new("routing", ImpactStatus.Potential, $"Decision `{bd.Name}` row {i + 1} changed",
                    $"{(o is null ? "(none)" : $"`{o}`")} -> {(n is null ? "(removed)" : $"`{n}`")}",
                    i < bd.Rows.Count ? loc.Baseline(bd.Rows[i]) : loc.Baseline(bd), i < cd.Rows.Count ? loc.Candidate(cd.Rows[i]) : loc.Candidate(cd));
            }
            if (bd.HitPolicy != cd.HitPolicy)
                yield return new("routing", ImpactStatus.Potential, $"Decision `{bd.Name}` hit policy changed", $"{bd.HitPolicy} -> {cd.HitPolicy}", loc.Baseline(bd), loc.Candidate(cd));
        }
    }

    private static string Row(DecisionRow r) => r.Condition is LiteralExpr { Value: true }
        ? $"else => {AorgSyntax.Print(r.Result)}"
        : $"{AorgSyntax.Print(r.Condition)} => {AorgSyntax.Print(r.Result)}";

    // ------------------------------------------------------------------ coverage

    private static IEnumerable<ImpactFinding> CompareCoverage(OrgSpec b, OrgSpec c, int maxStates, Locator loc)
    {
        foreach (var bv in b.Verifications)
        {
            var cv = c.Verifications.FirstOrDefault(v => v.Name == bv.Name);
            if (cv is null) continue;
            var br = OrgModelChecker.Verify(b, bv.BoundedPart(), maxStatesCap: maxStates);
            var cr = OrgModelChecker.Verify(c, cv.BoundedPart(), maxStatesCap: maxStates);
            if (br.Passed && !cr.Passed)
            {
                yield return new("coverage", cr.FailureKind == "StateLimitExceeded" ? ImpactStatus.Unsupported : ImpactStatus.Potential,
                    $"Candidate `{cv.Name}` no longer verifies", $"{cr.FailureKind}: {cr.ViolatedProperty}", loc.Baseline(bv), loc.Candidate(cv));
                continue;
            }
            if (br.Coverage is not { } bc || cr.Coverage is not { } cc || !br.Passed || !cr.Passed) continue;
            var newlyUnprotected = cc.UnprotectedOperations.Except(bc.UnprotectedOperations).ToList();
            if (newlyUnprotected.Count > 0)
                yield return new("coverage", ImpactStatus.Potential, $"`{cv.Name}` leaves irreversible operations without effect contracts",
                    string.Join(", ", newlyUnprotected), loc.Baseline(bv), loc.Candidate(cv));
            var newlyVacuous = VacuousClaims(cc).Except(VacuousClaims(bc)).Distinct().ToList();
            if (newlyVacuous.Count > 0)
                yield return new("coverage", ImpactStatus.Potential, $"`{cv.Name}` has newly vacuous claims",
                    $"{string.Join(", ", newlyVacuous)} pass without ever being exercised.", loc.Baseline(bv), loc.Candidate(cv));
            if (Ratio(cc.HandlersCompleted, cc.HandlersTotal) < Ratio(bc.HandlersCompleted, bc.HandlersTotal))
                yield return new("coverage", ImpactStatus.Potential, $"`{cv.Name}` handler coverage dropped",
                    $"{bc.HandlersCompleted}/{bc.HandlersTotal} -> {cc.HandlersCompleted}/{cc.HandlersTotal}", loc.Baseline(bv), loc.Candidate(cv));
            if (Ratio(cc.BranchesTaken, cc.BranchesTotal) < Ratio(bc.BranchesTaken, bc.BranchesTotal))
                yield return new("coverage", ImpactStatus.Potential, $"`{cv.Name}` branch coverage dropped",
                    $"{bc.BranchesTaken}/{bc.BranchesTotal} -> {cc.BranchesTaken}/{cc.BranchesTotal}", loc.Baseline(bv), loc.Candidate(cv));
            if (Ratio(cc.DecisionRowsHit, cc.DecisionRowsTotal) < Ratio(bc.DecisionRowsHit, bc.DecisionRowsTotal))
                yield return new("coverage", ImpactStatus.Potential, $"`{cv.Name}` decision-row coverage dropped",
                    $"{bc.DecisionRowsHit}/{bc.DecisionRowsTotal} -> {cc.DecisionRowsHit}/{cc.DecisionRowsTotal}", loc.Baseline(bv), loc.Candidate(cv));
        }
    }

    private static double Ratio(int a, int b) => b == 0 ? 1 : (double)a / b;

    // ------------------------------------------------------------------ locations and traces

    private sealed class Locator(PolicyImpactOptions options)
    {
        public ImpactSource? Baseline(object? node) => Map("baseline", AorgSourceMap.Get(node));
        public ImpactSource? Candidate(object? node) => Map("candidate", AorgSourceMap.Get(node));

        // Root documents carry their parse path (or none); imports keep their own file name.
        private ImpactSource? Map(string side, SourceSpan? span)
        {
            if (span is null) return null;
            if (span.File is null) return new(side, side == "baseline" ? options.BaselineLabel : options.CandidateLabel, span.Line);
            if (SamePath(span.File, options.BaselinePath)) return new("baseline", options.BaselineLabel ?? Path.GetFileName(span.File), span.Line);
            if (SamePath(span.File, options.CandidatePath)) return new("candidate", options.CandidateLabel ?? Path.GetFileName(span.File), span.Line);
            return new(side, Path.GetFileName(span.File), span.Line);
        }

        private static bool SamePath(string a, string? b) =>
            b is not null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        public ImpactTrace Trace(VerificationReport rep, VerifyDecl checkedVerify, OrgSpec spec)
        {
            var why = OrgModelChecker.ExplainViolation(spec, checkedVerify, rep);
            var steps = (rep.CounterexampleTrace ?? []).Select((s, i) => new ImpactStep(
                i + 1, s.Principal, s.Action, Map("candidate", s.Location),
                (s.Guards ?? []).Select(g => new ImpactGuard(g.Kind, g.Expression, g.Passed, g.Bindings, Map("candidate", g.Location))).ToList(),
                (s.Changes ?? []).Select(ch => ch.ToString()).ToList())).ToList();
            return new(rep.FailureKind ?? "", rep.ViolatedProperty ?? "", why?.Expression, why?.Instance,
                why?.Bindings ?? new Dictionary<string, string>(), steps, rep.LoopStartIndex);
        }
    }
}
