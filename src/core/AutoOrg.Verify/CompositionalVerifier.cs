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
}

/// <summary>
/// Assume-Guarantee Compositional Verifier for multi-domain `.aorg` organizations:
/// Proves each domain in isolation (stubbing peer imports as bounded external stimuli to prevent
/// cross-domain state-space explosion), verifies that all `assume` contracts are discharged by
/// peer `guarantee` declarations, and rolls up a unified compositional proof certificate.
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

        // 2. Verify each domain independently against its local actors, agents, and stubbed imported messages
        var domainReports = new List<DomainProofResult>();
        var assignedActors = new HashSet<string>(StringComparer.Ordinal);
        var assignedAgents = new HashSet<string>(StringComparer.Ordinal);
        double totalWorstCaseCostUsd = 0.0;
        int totalWorstCaseTokens = 0;
        int totalWorstCaseAgentSteps = 0;

        foreach (var dom in spec.Domains)
        {
            var domActorSet = dom.Actors.ToHashSet(StringComparer.Ordinal);
            var domAgentSet = dom.Agents.ToHashSet(StringComparer.Ordinal);
            foreach (var a in domActorSet) assignedActors.Add(a);
            foreach (var ag in domAgentSet) assignedAgents.Add(ag);
            var domActors = spec.Actors.Where(a => domActorSet.Contains(a.Name)).ToList();
            var domAgents = spec.Agents.Where(a => domAgentSet.Contains(a.Name)).ToList();

            var localExtEmits = new List<ExternalEmitSpec>(
                verify.ExternalEmits.Where(e => domActorSet.Contains(e.TargetActor) || domAgentSet.Contains(e.TargetActor)));

            // Stub peer-imported messages as bounded stimuli targeting local actors/agents that handle them
            foreach (var impMsg in dom.ImportsMsgs)
            {
                foreach (var act in domActors)
                {
                    var handler = act.Handlers.FirstOrDefault(h => h.MsgType == impMsg);
                    if (handler is null) continue;
                    var src = handler.AllowedSources.FirstOrDefault(s => s != "*") ?? "PeerDomain";
                    if (!localExtEmits.Any(e => e.MsgType == impMsg && e.TargetActor == act.Name))
                        localExtEmits.Add(new ExternalEmitSpec(src, impMsg, act.Name));
                }
                foreach (var ag in domAgents)
                {
                    if (!ag.Receives.Contains(impMsg)) continue;
                    if (!localExtEmits.Any(e => e.MsgType == impMsg && e.TargetActor == ag.Name))
                        localExtEmits.Add(new ExternalEmitSpec("PeerDomain", impMsg, ag.Name));
                }
            }

            var localInvs = verify.Invariants
                .Where(inv => inv.TargetCollection == "__global__" || domActorSet.Contains(inv.TargetCollection))
                .ToList();
            var localTemps = verify.Temporals
                .Where(t => t.TargetCollection == "__global__" || domActorSet.Contains(t.TargetCollection))
                .ToList();

            var domVerify = new VerifyDecl($"{verify.Name}_{dom.Name}", verify.Bounds, localExtEmits, localInvs, localTemps);
            var domSpec = spec with
            {
                Actors = domActors,
                Agents = domAgents,
                Verifications = [domVerify]
            };

            var rep = OrgModelChecker.Verify(domSpec, domVerify, maxStatesPerDomain);
            totalWorstCaseCostUsd = Math.Round(totalWorstCaseCostUsd + rep.MaxObservedCostUsd, 6);
            totalWorstCaseTokens += rep.MaxObservedTokens;
            totalWorstCaseAgentSteps += rep.MaxObservedAgentSteps;
            domainReports.Add(DomainProofResult.FromReport(dom.Name, rep));
        }

        // 3. Residual check for any actors/agents NOT assigned to any domain (never silently skip invariants!)
        var unassignedActors = spec.Actors.Where(a => !assignedActors.Contains(a.Name)).ToList();
        var unassignedAgents = spec.Agents.Where(a => !assignedAgents.Contains(a.Name)).ToList();
        if (unassignedActors.Count > 0 || unassignedAgents.Count > 0)
        {
            var uaSet = unassignedActors.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
            var uagSet = unassignedAgents.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
            var uaEmits = verify.ExternalEmits
                .Where(e => uaSet.Contains(e.TargetActor) || uagSet.Contains(e.TargetActor))
                .ToList();
            var uaInvs = verify.Invariants
                .Where(inv => uaSet.Contains(inv.TargetCollection))
                .ToList();
            var uaTemps = verify.Temporals
                .Where(t => uaSet.Contains(t.TargetCollection))
                .ToList();
            if (uaInvs.Count > 0 || uaTemps.Count > 0 || uaEmits.Count > 0)
            {
                var uaVerify = new VerifyDecl($"{verify.Name}___unassigned__", verify.Bounds, uaEmits, uaInvs, uaTemps);
                var uaSpec = spec with { Actors = unassignedActors, Agents = unassignedAgents, Verifications = [uaVerify] };
                var uaRep = OrgModelChecker.Verify(uaSpec, uaVerify, maxStatesPerDomain);
                totalWorstCaseCostUsd = Math.Round(totalWorstCaseCostUsd + uaRep.MaxObservedCostUsd, 6);
                totalWorstCaseTokens += uaRep.MaxObservedTokens;
                totalWorstCaseAgentSteps += uaRep.MaxObservedAgentSteps;
                domainReports.Add(DomainProofResult.FromReport("__unassigned__", uaRep));
            }
        }

        // 4. Sound cross-domain global budget/cost composition: verify global invariants on the summed worst-case across domains!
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
                    unmatched.Add($"Cross-domain global invariant '{ginv.Name}' violated by summed domain bounds (cost=${totalWorstCaseCostUsd:F2}, tokens={totalWorstCaseTokens}, agent_steps={totalWorstCaseAgentSteps})");
                }
            }
        }

        sw.Stop();
        bool allPassed = unmatched.Count == 0 && domainReports.All(r => r.Passed);
        return new CompositionalVerificationReport(
            spec.Name,
            allPassed,
            domainReports,
            unmatched,
            domainReports.Sum(r => r.ExploredStates),
            sw.ElapsedMilliseconds);
    }
}
