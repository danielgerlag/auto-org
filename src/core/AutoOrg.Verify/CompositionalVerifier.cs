using System.Diagnostics;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public sealed record DepartmentProofResult(
    string DepartmentName,
    bool Passed,
    int ExploredStates,
    int TransitionsExplored,
    long ElapsedMs,
    string? ViolatedProperty = null);

public sealed record CompositionalVerificationReport(
    string OrgName,
    bool Passed,
    IReadOnlyList<DepartmentProofResult> Departments,
    IReadOnlyList<string> UnmatchedAssumptions,
    int TotalExploredStates,
    long ElapsedMs);

/// <summary>
/// Assume-Guarantee Compositional Verifier for multi-department `.aorg` organizations:
/// Proves each department in isolation (stubbing peer imports as bounded external stimuli to prevent
/// cross-department state-space explosion), verifies that all `assume` contracts are discharged by
/// peer `guarantee` declarations, and rolls up a unified compositional proof certificate.
/// </summary>
public static class CompositionalVerifier
{
    public static CompositionalVerificationReport Verify(OrgSpec spec, VerifyDecl verify, int maxStatesPerDept = 15_000)
    {
        var sw = Stopwatch.StartNew();
        if (spec.Departments.Count == 0)
        {
            var single = OrgModelChecker.Verify(spec, verify, maxStatesPerDept);
            sw.Stop();
            return new CompositionalVerificationReport(
                spec.Name,
                single.Passed,
                [new DepartmentProofResult(spec.Name, single.Passed, single.ExploredStates, single.TransitionsExplored, single.ElapsedMs, single.ViolatedProperty)],
                [],
                single.ExploredStates,
                sw.ElapsedMilliseconds);
        }

        // 1. Check Assume-Guarantee contract discharge across departments
        var unmatched = new List<string>();
        foreach (var d in spec.Departments)
        {
            var peerGuarantees = spec.Departments.Where(p => p.Name != d.Name).SelectMany(p => p.Guarantees).ToHashSet(StringComparer.Ordinal);
            foreach (var assump in d.Assumes)
                if (!peerGuarantees.Contains(assump))
                    unmatched.Add($"{d.Name} assumes '{assump}' (not guaranteed by any peer department)");
        }

        // 2. Verify each department independently against its local actors, agents, and stubbed imported messages
        var deptReports = new List<DepartmentProofResult>();
        foreach (var dept in spec.Departments)
        {
            var deptActorSet = dept.Actors.ToHashSet(StringComparer.Ordinal);
            var deptAgentSet = dept.Agents.ToHashSet(StringComparer.Ordinal);
            var deptActors = spec.Actors.Where(a => deptActorSet.Contains(a.Name)).ToList();
            var deptAgents = spec.Agents.Where(a => deptAgentSet.Contains(a.Name)).ToList();

            var localExtEmits = new List<ExternalEmitSpec>(
                verify.ExternalEmits.Where(e => deptActorSet.Contains(e.TargetActor)));

            // Stub peer-imported messages as bounded stimuli targeting local actors that handle them
            foreach (var impMsg in dept.ImportsMsgs)
            {
                foreach (var act in deptActors)
                {
                    var handler = act.Handlers.FirstOrDefault(h => h.MsgType == impMsg);
                    if (handler is null) continue;
                    var src = handler.AllowedSources.FirstOrDefault(s => s != "*") ?? "PeerDept";
                    if (!localExtEmits.Any(e => e.MsgType == impMsg && e.TargetActor == act.Name))
                        localExtEmits.Add(new ExternalEmitSpec(src, impMsg, act.Name));
                }
            }

            var localInvs = verify.Invariants
                .Where(inv => inv.TargetCollection == "__global__" || deptActorSet.Contains(inv.TargetCollection))
                .ToList();
            var localTemps = verify.Temporals
                .Where(t => deptActorSet.Contains(t.TargetCollection))
                .ToList();

            var deptVerify = new VerifyDecl($"{verify.Name}_{dept.Name}", verify.Bounds, localExtEmits, localInvs, localTemps);
            var deptSpec = spec with
            {
                Actors = deptActors,
                Agents = deptAgents,
                Verifications = [deptVerify]
            };

            var rep = OrgModelChecker.Verify(deptSpec, deptVerify, maxStatesPerDept);
            deptReports.Add(new DepartmentProofResult(
                dept.Name, rep.Passed, rep.ExploredStates, rep.TransitionsExplored, rep.ElapsedMs, rep.ViolatedProperty));
        }

        sw.Stop();
        bool allPassed = unmatched.Count == 0 && deptReports.All(r => r.Passed);
        return new CompositionalVerificationReport(
            spec.Name,
            allPassed,
            deptReports,
            unmatched,
            deptReports.Sum(r => r.ExploredStates),
            sw.ElapsedMilliseconds);
    }
}
