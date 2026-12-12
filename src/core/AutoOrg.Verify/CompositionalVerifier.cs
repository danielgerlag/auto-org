using System.Diagnostics;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public sealed record DomainProofResult(
    string DomainName,
    bool Passed,
    int ExploredStates,
    int TransitionsExplored,
    long ElapsedMs,
    string? ViolatedProperty = null);

public sealed record CompositionalVerificationReport(
    string OrgName,
    bool Passed,
    IReadOnlyList<DomainProofResult> Domains,
    IReadOnlyList<string> UnmatchedAssumptions,
    int TotalExploredStates,
    long ElapsedMs);

/// <summary>
/// Assume-Guarantee Compositional Verifier for multi-domain `.aorg` organizations:
/// Proves each domain in isolation (stubbing peer imports as bounded external stimuli to prevent
/// cross-domain state-space explosion), verifies that all `assume` contracts are discharged by
/// peer `guarantee` declarations, and rolls up a unified compositional proof certificate.
/// </summary>
public static class CompositionalVerifier
{
    public static CompositionalVerificationReport Verify(OrgSpec spec, VerifyDecl verify, int maxStatesPerDomain = 15_000)
    {
        var sw = Stopwatch.StartNew();
        if (spec.Domains.Count == 0)
        {
            var single = OrgModelChecker.Verify(spec, verify, maxStatesPerDomain);
            sw.Stop();
            return new CompositionalVerificationReport(
                spec.Name,
                single.Passed,
                [new DomainProofResult(spec.Name, single.Passed, single.ExploredStates, single.TransitionsExplored, single.ElapsedMs, single.ViolatedProperty)],
                [],
                single.ExploredStates,
                sw.ElapsedMilliseconds);
        }

        // 1. Check Assume-Guarantee contract discharge across domains
        var unmatched = new List<string>();
        foreach (var d in spec.Domains)
        {
            var peerGuarantees = spec.Domains.Where(p => p.Name != d.Name).SelectMany(p => p.Guarantees).ToHashSet(StringComparer.Ordinal);
            foreach (var assump in d.Assumes)
                if (!peerGuarantees.Contains(assump))
                    unmatched.Add($"{d.Name} assumes '{assump}' (not guaranteed by any peer domain)");
        }

        // 2. Verify each domain independently against its local actors, agents, and stubbed imported messages
        var domainReports = new List<DomainProofResult>();
        foreach (var dom in spec.Domains)
        {
            var domActorSet = dom.Actors.ToHashSet(StringComparer.Ordinal);
            var domAgentSet = dom.Agents.ToHashSet(StringComparer.Ordinal);
            var domActors = spec.Actors.Where(a => domActorSet.Contains(a.Name)).ToList();
            var domAgents = spec.Agents.Where(a => domAgentSet.Contains(a.Name)).ToList();

            var localExtEmits = new List<ExternalEmitSpec>(
                verify.ExternalEmits.Where(e => domActorSet.Contains(e.TargetActor)));

            // Stub peer-imported messages as bounded stimuli targeting local actors that handle them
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
            }

            var localInvs = verify.Invariants
                .Where(inv => inv.TargetCollection == "__global__" || domActorSet.Contains(inv.TargetCollection))
                .ToList();
            var localTemps = verify.Temporals
                .Where(t => domActorSet.Contains(t.TargetCollection))
                .ToList();

            var domVerify = new VerifyDecl($"{verify.Name}_{dom.Name}", verify.Bounds, localExtEmits, localInvs, localTemps);
            var domSpec = spec with
            {
                Actors = domActors,
                Agents = domAgents,
                Verifications = [domVerify]
            };

            var rep = OrgModelChecker.Verify(domSpec, domVerify, maxStatesPerDomain);
            domainReports.Add(new DomainProofResult(
                dom.Name, rep.Passed, rep.ExploredStates, rep.TransitionsExplored, rep.ElapsedMs, rep.ViolatedProperty));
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
