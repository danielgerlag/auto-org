using System.Diagnostics;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public sealed record DomainProofResult(
    string DomainName,
    bool Passed,
    int ExploredStates,
    int TransitionsExplored,
    long ElapsedMs,
    string? ViolatedProperty = null)
{
    public string? FailureKind { get; init; }

    internal static DomainProofResult FromReport(string name, VerificationReport report) =>
        new(name, report.Passed, report.ExploredStates, report.TransitionsExplored, report.ElapsedMs, report.ViolatedProperty)
        { FailureKind = report.FailureKind };
}

public sealed record CompositionalVerificationReport(
    string OrgName,
    bool Passed,
    IReadOnlyList<DomainProofResult> Domains,
    IReadOnlyList<string> UnmatchedAssumptions,
    int TotalExploredStates,
    long ElapsedMs)
{
    public string? UnsupportedReason { get; init; }

    /// <summary>Domain or summed-budget failures that only the whole-org model check can confirm or refute.</summary>
    public IReadOnlyList<string> InconclusiveReasons { get; init; } = [];

    /// <summary>Non-fatal composition diagnostics, such as a cross-domain message missing from `imports`.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>The composition failed only on over-approximated domain models; run the whole-org check to decide.</summary>
    public bool Inconclusive => !Passed && UnsupportedReason is null && UnmatchedAssumptions.Count == 0 && InconclusiveReasons.Count > 0;

    public string FailureSummary => UnsupportedReason
        ?? string.Join("; ", UnmatchedAssumptions.Concat(InconclusiveReasons).DefaultIfEmpty(
            Domains.FirstOrDefault(d => !d.Passed) is { } failed
                ? $"domain {failed.DomainName} failed {failed.ViolatedProperty ?? failed.FailureKind ?? "verification"}"
                : "composition failed"));
}

/// <summary>
/// Assume-Guarantee Compositional Verifier for multi-domain `.aorg` organizations:
/// Checks each domain in isolation (stubbing messages routed in from other domains as bounded external stimuli),
/// verifies that all `assume` contracts are discharged by peer `guarantee` declarations, and rolls up the result.
/// Contract errors are fatal; domain and summed-budget failures are <see cref="CompositionalVerificationReport.Inconclusive"/>
/// because a projection over-approximates the org, so callers must let the whole-org check decide.
/// </summary>
public static class CompositionalVerifier
{
    public static CompositionalVerificationReport Verify(OrgSpec spec, VerifyDecl verify, int maxStatesPerDomain = 100_000)
    {
        var sw = Stopwatch.StartNew();
        if (spec.Domains.Count == 0)
        {
            var single = OrgModelChecker.Verify(spec, verify, maxStatesPerDomain);
            sw.Stop();
            return new CompositionalVerificationReport(
                spec.Name,
                single.Passed,
                [DomainProofResult.FromReport(spec.Name, single)],
                [],
                single.ExploredStates,
                sw.ElapsedMilliseconds);
        }

        // Bind before projection: a misspelled target belongs to no domain, not even the residual one.
        var errors = ProofReferenceBinder.Analyze(spec, verify);
        if (errors.Count > 0)
            return new(spec.Name, false, [], errors.Select(e => e.ToString()).ToList(), 0, sw.ElapsedMilliseconds);
        if (verify.ConservationClaims.Count > 0)
            return new(spec.Name, false, [], [], 0, sw.ElapsedMilliseconds) { UnsupportedReason = ConservationDecl.RequiresInduction };
        if (verify.KeyRelationClaims.Count > 0)
            return new(spec.Name, false, [], [], 0, sw.ElapsedMilliseconds) { UnsupportedReason = KeyRelationDecl.RequiresInduction };
        if (verify.EffectList.Count > 0 || spec.Verifications.Any(v => v.EffectList.Count > 0))
            return new(spec.Name, false, [], [], 0, sw.ElapsedMilliseconds)
            {
                UnsupportedReason = "Domain projection cannot preserve committed effect contracts. Use whole-org BFS."
            };
        if (verify.HasMonitors)
            return new(spec.Name, false, [], [], 0, sw.ElapsedMilliseconds)
            {
                UnsupportedReason = "Recurring response and message precedence require whole-model BFS; domain composition is unsupported."
            };

        // 1. Check Assume-Guarantee contract discharge AND detect circular assume-guarantee dependencies!
        var unmatched = new List<string>();
        var guaranteeOwner = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var d in spec.Domains)
        {
            foreach (var g in d.Guarantees)
            {
                if (!guaranteeOwner.TryGetValue(g, out var owners))
                {
                    owners = [];
                    guaranteeOwner[g] = owners;
                }
                owners.Add(d.Name);
            }
        }

        var depAdj = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var d in spec.Domains)
        {
            depAdj[d.Name] = new HashSet<string>(StringComparer.Ordinal);
            var peerGuarantees = spec.Domains.Where(p => p.Name != d.Name).SelectMany(p => p.Guarantees).ToHashSet(StringComparer.Ordinal);
            foreach (var assump in d.Assumes)
            {
                if (!peerGuarantees.Contains(assump))
                {
                    unmatched.Add($"{d.Name} assumes '{assump}' (not guaranteed by any peer domain)");
                }
                else if (guaranteeOwner.TryGetValue(assump, out var providers))
                {
                    foreach (var p in providers)
                        if (p != d.Name) depAdj[d.Name].Add(p);
                }
            }
        }

        // Predicate assumptions (`assume X: forall m in Msg: P`) are discharged semantically by entailment from peer
        // predicate guarantees in `aorg prove`; here we only require such a guarantor to exist. They add no cycle edges:
        // per-message safety contracts compose soundly by induction over message causality.
        foreach (var d in spec.Domains)
        {
            foreach (var c in d.ContractList.Where(c => c.Kind == DomainContract.AssumeKind))
            {
                bool guarantor = spec.Domains.Any(p => p.Name != d.Name && p.ExportsMsgs.Contains(c.MsgType)
                    && p.ContractList.Any(g => g.Kind == DomainContract.GuaranteeKind && g.MsgType == c.MsgType));
                if (!guarantor)
                    unmatched.Add($"{d.Name} assumes '{c.Name}' over {c.MsgType} (no peer domain exporting it declares a predicate guarantee)");
            }
        }

        // Reject circular assume-guarantee chains (e.g. D1 assumes G2 / guarantees G1, D2 assumes G1 / guarantees G2)
        var visitState = new Dictionary<string, int>(StringComparer.Ordinal); // 0=unvisited, 1=visiting, 2=done
        bool HasCycle(string node, List<string> path)
        {
            visitState[node] = 1;
            path.Add(node);
            foreach (var next in depAdj[node])
            {
                int st = visitState.GetValueOrDefault(next);
                if (st == 1)
                {
                    int ci = path.IndexOf(next);
                    var cycleStr = string.Join(" -> ", path.Skip(ci).Append(next));
                    unmatched.Add($"Circular assume-guarantee dependency: {cycleStr}");
                    return true;
                }
                if (st == 0 && HasCycle(next, path)) return true;
            }
            path.RemoveAt(path.Count - 1);
            visitState[node] = 2;
            return false;
        }
        foreach (var d in spec.Domains)
        {
            if (visitState.GetValueOrDefault(d.Name) == 0)
                HasCycle(d.Name, []);
        }

        // 2. Verify each domain against its local actors and agents. A projection over-approximates the whole org (peer
        // inputs are free stubs), so a domain failure or summed-cost failure is inconclusive: callers must let the
        // whole-org model check decide the verdict.
        var domainReports = new List<DomainProofResult>();
        var inconclusive = new List<string>();
        var warnings = new List<string>();
        var assignedActors = new HashSet<string>(StringComparer.Ordinal);
        var assignedAgents = new HashSet<string>(StringComparer.Ordinal);
        double totalWorstCaseCostUsd = 0.0;
        int totalWorstCaseTokens = 0;
        int totalWorstCaseAgentSteps = 0;
        var routes = EmitRoutes(spec);

        void Record(string name, VerificationReport rep, IReadOnlyList<string> assumed)
        {
            totalWorstCaseCostUsd = Math.Round(totalWorstCaseCostUsd + rep.MaxObservedCostUsd, 6);
            totalWorstCaseTokens += rep.MaxObservedTokens;
            totalWorstCaseAgentSteps += rep.MaxObservedAgentSteps;
            var result = DomainProofResult.FromReport(name, rep);
            domainReports.Add(result);
            if (!result.Passed)
                inconclusive.Add($"domain {name} failed {result.ViolatedProperty ?? result.FailureKind ?? "verification"}");
            else if (assumed.Count > 0)
                // Neither this check nor the static checks prove a peer guarantee entails these assumptions, so a pass
                // under them is not a proof: only the whole-org check may decide.
                inconclusive.Add($"domain {name} passed only under unproven assumption(s) {string.Join(", ", assumed)}");
        }

        foreach (var dom in spec.Domains)
        {
            var domActorSet = dom.Actors.ToHashSet(StringComparer.Ordinal);
            var domAgentSet = dom.Agents.ToHashSet(StringComparer.Ordinal);
            foreach (var a in domActorSet) assignedActors.Add(a);
            foreach (var ag in domAgentSet) assignedAgents.Add(ag);

            var localInvs = verify.Invariants
                .Where(inv => inv.TargetCollection == "__global__" || domActorSet.Contains(inv.TargetCollection))
                .ToList();
            var localTemps = verify.Temporals
                .Where(t => t.TargetCollection == "__global__" || domActorSet.Contains(t.TargetCollection))
                .ToList();
            var (domSpec, domVerify, domAssumed) = Project(spec, verify, routes, dom.Name, domActorSet, domAgentSet, dom, localInvs, localTemps, warnings);
            Record(dom.Name, OrgModelChecker.Verify(domSpec, domVerify, maxStatesPerDomain), domAssumed);
        }

        // 3. Residual check for any actors/agents NOT assigned to any domain (never silently skip invariants!)
        var uaSet = spec.Actors.Where(a => !assignedActors.Contains(a.Name)).Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
        var uagSet = spec.Agents.Where(a => !assignedAgents.Contains(a.Name)).Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
        if (uaSet.Count > 0 || uagSet.Count > 0)
        {
            var uaInvs = verify.Invariants.Where(inv => uaSet.Contains(inv.TargetCollection)).ToList();
            var uaTemps = verify.Temporals.Where(t => uaSet.Contains(t.TargetCollection)).ToList();
            var (uaSpec, uaVerify, uaAssumed) = Project(spec, verify, routes, "__unassigned__", uaSet, uagSet, null, uaInvs, uaTemps, warnings);
            if (uaInvs.Count > 0 || uaTemps.Count > 0 || uaVerify.ExternalEmits.Count > 0)
                Record("__unassigned__", OrgModelChecker.Verify(uaSpec, uaVerify, maxStatesPerDomain), uaAssumed);
        }

        // 4. Cross-domain global budgets: each domain may reach its own maximum on a different path, so a summed bound
        // that breaks a global invariant does not prove a violation. Only the whole-org check can decide it.
        var globalInvs = verify.Invariants.Where(i => i.TargetCollection == "__global__").ToList();
        if (globalInvs.Count > 0 && domainReports.Count > 1)
        {
            var sumEnv = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["correlation_cost"] = totalWorstCaseCostUsd,
                ["correlation_tokens"] = totalWorstCaseTokens,
                ["agent_steps"] = totalWorstCaseAgentSteps
            };
            foreach (var ginv in globalInvs)
            {
                if (!ExprEvaluator.ToBool(ExprEvaluator.Evaluate(ginv.Predicate, sumEnv)))
                {
                    inconclusive.Add($"global invariant '{ginv.Name}' is not established by summed domain bounds (cost=${totalWorstCaseCostUsd:F2}, tokens={totalWorstCaseTokens}, agent_steps={totalWorstCaseAgentSteps})");
                }
            }
        }

        sw.Stop();
        bool allPassed = unmatched.Count == 0 && inconclusive.Count == 0;
        return new CompositionalVerificationReport(
            spec.Name,
            allPassed,
            domainReports,
            unmatched,
            domainReports.Sum(r => r.ExploredStates),
            sw.ElapsedMilliseconds)
        {
            InconclusiveReasons = inconclusive,
            Warnings = warnings
        };
    }

    private sealed record EmitRoute(string Emitter, string MsgType, string Target);

    private static List<EmitRoute> EmitRoutes(OrgSpec spec)
    {
        var routes = new List<EmitRoute>();
        foreach (var actor in spec.Actors)
            foreach (var handler in actor.Handlers)
                foreach (var em in Emits(handler.Body))
                    routes.AddRange(em.Targets.Select(t => new EmitRoute(actor.Name, em.MsgType, t)));
        foreach (var agent in spec.Agents)
            foreach (var route in agent.Emits)
                routes.AddRange(route.Targets.Select(t => new EmitRoute(agent.Name, route.MsgType, t)));
        return routes;
    }

    private static IEnumerable<EmitStmt> Emits(IReadOnlyList<ActorStmt> stmts)
    {
        foreach (var s in stmts)
        {
            if (s is EmitStmt em) yield return em;
            else if (s is IfStmt ifs)
                foreach (var nested in Emits(ifs.ThenBranch).Concat(Emits(ifs.ElseBranch)))
                    yield return nested;
        }
    }

    /// <summary>
    /// Projects the org onto one domain: keeps only its actors and agents, redirects messages addressed to members outside
    /// it to `External` (their arguments are still evaluated, but they are never delivered so cannot fill mailboxes), stubs every message that an outside member actually
    /// routes to a local member (one stub per sender, message and target), and restricts peer-stub payloads by the domain's
    /// predicate assumptions. Returns the assumptions that restricted a handler: composition does not prove them, so a
    /// domain that passes under them only proves the projection, not the org.
    /// </summary>
    private static (OrgSpec Spec, VerifyDecl Verify, IReadOnlyList<string> Assumed) Project(
        OrgSpec spec, VerifyDecl verify, List<EmitRoute> routes, string name,
        HashSet<string> actorSet, HashSet<string> agentSet, DomainDecl? dom,
        List<NamedAssertion> invariants, List<NamedAssertion> temporals, List<string> warnings)
    {
        var outside = spec.Actors.Select(a => a.Name).Concat(spec.Agents.Select(a => a.Name))
            .Where(n => !actorSet.Contains(n) && !agentSet.Contains(n))
            .ToHashSet(StringComparer.Ordinal);
        var localEmitted = routes.Where(r => actorSet.Contains(r.Emitter) || agentSet.Contains(r.Emitter))
            .Select(r => r.MsgType).ToHashSet(StringComparer.Ordinal);

        // Predicate assumptions whose message no local member produces and that a peer exporter guarantees.
        var filters = dom is null ? [] : dom.ContractList
            .Where(c => c.Kind == DomainContract.AssumeKind && !localEmitted.Contains(c.MsgType)
                && spec.Domains.Any(p => p.Name != dom.Name && p.ExportsMsgs.Contains(c.MsgType)
                    && p.ContractList.Any(g => g.Kind == DomainContract.GuaranteeKind && g.MsgType == c.MsgType)))
            .ToList();

        var actors = spec.Actors.Where(a => actorSet.Contains(a.Name)).Select(a => a with
        {
            Handlers = a.Handlers.Select(h => h with { Body = DropOutside(h.Body, outside) }).ToList()
        }).ToList();
        var agents = spec.Agents.Where(a => agentSet.Contains(a.Name)).Select(a => a with
        {
            Emits = a.Emits.Select(r => r with
            {
                Targets = r.Targets.Select(t => outside.Contains(t) ? "External" : t).Distinct(StringComparer.Ordinal).ToList()
            }).ToList()
        }).ToList();

        var worldInputs = verify.ExternalEmits.Where(e => actorSet.Contains(e.TargetActor) || agentSet.Contains(e.TargetActor)).ToList();
        var emits = worldInputs.ToList();
        var peerStubs = new List<ExternalEmitSpec>();
        void Stub(string source, string msg, string target)
        {
            // Handler selection depends on the sender, so a stub is distinct per sender, message and target.
            if (emits.Any(e => e.ExternalName == source && e.MsgType == msg && e.TargetActor == target)) return;
            // A peer may never produce this message, so the stub is not a fair input: liveness must not depend on it.
            var stub = new ExternalEmitSpec(source, msg, target) { Optional = true };
            emits.Add(stub);
            peerStubs.Add(stub);
        }

        // Declared imports keep their historical stubs, even without a matching emit route.
        foreach (var impMsg in dom?.ImportsMsgs ?? [])
        {
            foreach (var act in actors)
            {
                var handler = act.Handlers.FirstOrDefault(h => h.MsgType == impMsg);
                if (handler is not null)
                    Stub(handler.AllowedSources.FirstOrDefault(s => s != "*") ?? "PeerDomain", impMsg, act.Name);
            }
            foreach (var ag in agents.Where(ag => ag.Receives.Contains(impMsg)))
                Stub("PeerDomain", impMsg, ag.Name);
        }

        // Every message an outside member routes to a local member arrives as a stub, whether or not it is imported.
        foreach (var route in routes.Where(r => outside.Contains(r.Emitter)))
        {
            bool accepted = actors.FirstOrDefault(a => a.Name == route.Target) is { } act
                ? act.Handlers.Any(h => h.HandlerKind == "message" && h.MsgType == route.MsgType
                    && h.AllowedSources.Any(s => s == "*" || s == route.Emitter))
                : agents.FirstOrDefault(a => a.Name == route.Target) is { } ag && ag.Receives.Contains(route.MsgType);
            if (!accepted) continue;
            Stub(route.Emitter, route.MsgType, route.Target);
            if (dom is not null && !dom.ImportsMsgs.Contains(route.MsgType)
                && spec.Domains.FirstOrDefault(d => d.Actors.Contains(route.Emitter) || d.Agents.Contains(route.Emitter)) is { } peer)
            {
                var warning = $"Domain {name} receives {route.MsgType} from {route.Emitter} (domain {peer.Name}) but does not list it in `imports`.";
                if (!warnings.Contains(warning)) warnings.Add(warning);
            }
        }

        // Assumptions constrain only peer-origin deliveries: a handler is split so that peer senders get the guarded body
        // and declared world inputs (or a peer sender that is also a world sender) keep the unconstrained one.
        var assumed = new List<string>();
        if (filters.Count > 0)
        {
            for (int ai = 0; ai < actors.Count; ai++)
            {
                var act = actors[ai];
                var handlers = new List<ActorHandler>();
                foreach (var h in act.Handlers)
                {
                    var guards = h.HandlerKind == "message" ? filters.Where(c => c.MsgType == h.MsgType).ToList() : [];
                    var peerSenders = guards.Count == 0 ? [] : peerStubs
                        .Where(s => s.TargetActor == act.Name && s.MsgType == h.MsgType
                            && (h.AllowedSources.Contains(s.ExternalName) || h.AllowedSources.Contains("*"))
                            && !worldInputs.Any(w => w.TargetActor == act.Name && w.MsgType == h.MsgType && w.ExternalName == s.ExternalName))
                        .Select(s => s.ExternalName).Distinct(StringComparer.Ordinal).ToList();
                    if (peerSenders.Count == 0)
                    {
                        handlers.Add(h);
                        continue;
                    }
                    var body = h.Body;
                    foreach (var c in guards)
                    {
                        body = [new IfStmt(Rename(c.Predicate, c.QuantifierVar, h.ParamName), body, [])];
                        if (!assumed.Contains(c.Name)) assumed.Add(c.Name);
                    }
                    handlers.Add(h with { AllowedSources = peerSenders, Body = body });
                    var rest = h.AllowedSources.Where(s => !peerSenders.Contains(s)).ToList();
                    if (rest.Count > 0) handlers.Add(h with { AllowedSources = rest });
                }
                actors[ai] = act with { Handlers = handlers };
            }
        }

        var domVerify = new VerifyDecl($"{verify.Name}_{name}", verify.Bounds, emits, invariants, temporals);
        return (spec with { Actors = actors, Agents = agents, Verifications = [domVerify] }, domVerify, assumed);
    }
    private static IReadOnlyList<ActorStmt> DropOutside(IReadOnlyList<ActorStmt> stmts, HashSet<string> outside)
    {
        var result = new List<ActorStmt>(stmts.Count);
        foreach (var s in stmts)
        {
            switch (s)
            {
                case EmitStmt em when em.Targets.Any(outside.Contains):
                    // Redirect rather than drop: the arguments must still be evaluated (EVAL_ERROR, payload contracts).
                    result.Add(em with { Targets = em.Targets.Select(t => outside.Contains(t) ? "External" : t).Distinct(StringComparer.Ordinal).ToList() });
                    break;
                case IfStmt ifs:
                    result.Add(ifs with { ThenBranch = DropOutside(ifs.ThenBranch, outside), ElseBranch = DropOutside(ifs.ElseBranch, outside) });
                    break;
                default:
                    result.Add(s);
                    break;
            }
        }
        return result;
    }

    private static Expr Rename(Expr e, string from, string to) => from == to ? e : e switch
    {
        IdentExpr id when id.Name == from => new IdentExpr(to),
        MemberExpr m => m with { Target = Rename(m.Target, from, to) },
        SetLiteralExpr s => s with { Elements = s.Elements.Select(x => Rename(x, from, to)).ToList() },
        UnaryExpr u => u with { Operand = Rename(u.Operand, from, to) },
        BinaryExpr b => b with { Left = Rename(b.Left, from, to), Right = Rename(b.Right, from, to) },
        CallExpr c => c with { Args = c.Args.Select(x => Rename(x, from, to)).ToList() },
        _ => e
    };
}
