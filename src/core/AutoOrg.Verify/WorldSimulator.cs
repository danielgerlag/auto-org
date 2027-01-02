using System.Diagnostics;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public sealed record WorldSimulationReport(
    string OrgName,
    string WorldName,
    int Runs,
    int Seed,
    double LatencyP50Ms,
    double LatencyP95Ms,
    double LatencyP99Ms,
    int TotalRoleTasksAssigned,
    int SlaBreaches,
    double SlaBreachRate,
    IReadOnlyDictionary<string, int> EscalationsByRole,
    IReadOnlyDictionary<string, int> DecisionCounts,
    double MeanCostUsd,
    int BudgetBreaches,
    long ElapsedMs);

/// <summary>
/// Deterministic Monte Carlo World Simulator (`aorg simulate`):
/// Executes N stochastic arrival episodes directly through the pure Sans-I/O `OrgStepKernel`,
/// measuring p50/p95/p99 latency, SLA breach rates, role-task queue load, and cost curves
/// before deploying an autonomous organization.
/// </summary>
public static class WorldSimulator
{
    public static WorldSimulationReport Run(
        OrgSpec spec,
        WorldDecl? world = null,
        int? runsOverride = null,
        int? seedOverride = null,
        IReadOnlyDictionary<string, double>? tunables = null,
        IReadOnlyDictionary<string, double>? toolCosts = null)
    {
        var sw = Stopwatch.StartNew();
        var w = world ?? spec.Worlds.FirstOrDefault() ?? BuildDefaultWorld(spec);
        int runs = runsOverride ?? w.Arrivals;
        int seed = seedOverride ?? w.Seed;
        var rng = new Random(seed);

        var kernel = new OrgStepKernel(spec, tunables);
        var actors = spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        var msgs = spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        var roles = spec.Roles.ToDictionary(r => r.Name, StringComparer.Ordinal);
        var roleTasks = spec.RoleTaskDecls.ToDictionary(rt => rt.Name, StringComparer.Ordinal);

        var latenciesMs = new List<double>(runs);
        var escalationsByRole = new Dictionary<string, int>(StringComparer.Ordinal);
        var decisionCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        int totalRoleTasks = 0;
        int slaBreaches = 0;
        int budgetBreaches = 0;
        double totalCostUsd = 0.0;

        for (int i = 0; i < runs; i++)
        {
            var corrId = $"SIM-{i + 1:D5}";
            double corrLatencyMs = 0.0;
            double corrCostUsd = 0.0;
            var actorStates = new Dictionary<string, ActorInstanceState>(StringComparer.Ordinal);
            var queue = new Queue<OrgEnvelope>();

            var profile = w.Profiles.Count > 0 ? w.Profiles[i % w.Profiles.Count] : null;
            if (profile is not null && msgs.TryGetValue(profile.MsgType, out var mdecl))
            {
                var payload = SamplePayload(mdecl, profile, corrId, rng);
                queue.Enqueue(new OrgEnvelope($"sim-{i}-0", corrId, profile.ExternalName, profile.TargetActor, profile.MsgType, payload));
            }

            int safetySteps = 0;
            while (queue.Count > 0 && safetySteps++ < 25)
            {
                var env = queue.Dequeue();
                if (!actors.TryGetValue(env.Target, out var actor))
                {
                    // Simulate agent step latency/cost if targeting an agent
                    var agent = spec.Agents.FirstOrDefault(a => a.Name == env.Target);
                    if (agent is not null)
                    {
                        corrLatencyMs += Math.Max(50.0, SampleNormal(rng, 450.0, 120.0));
                        corrCostUsd += 0.015;
                    }
                    continue;
                }

                var key = OrgStepKernel.ResolveEntityKey(actor, env.Payload);
                var skey = $"{actor.Name}::{key}";
                if (!actorStates.TryGetValue(skey, out var st))
                    st = ActorInstanceState.CreateInitial(actor);

                OrgStepKernel.TurnSession sess;
                try { sess = kernel.BeginTurn(actor, key, st, env); }
                catch { continue; }

                var step = sess.Advance();
                while (step is NeedPreCommitEffect need)
                {
                    if (need.Effect is EvalJudgeEffect je)
                    {
                        corrLatencyMs += Math.Max(10.0, SampleNormal(rng, w.JudgeLatencyMeanMs, w.JudgeLatencyStdMs));
                        corrCostUsd += 0.0005;
                        var j = spec.Judges.FirstOrDefault(x => x.Name == je.JudgeName);
                        var jres = new Dictionary<string, object?>(StringComparer.Ordinal) { ["status"] = "Ok" };
                        if (j is not null)
                        {
                            foreach (var q in j.Questions)
                            {
                                jres[q.Name] = q switch
                                {
                                    NoulQuestion => Math.Round(rng.NextDouble(), 3),
                                    ChoiceQuestion cq => new Dictionary<string, object?>(StringComparer.Ordinal)
                                    {
                                        ["value"] = cq.Options.Count > 0
                                            ? cq.Options.Keys.ElementAt(rng.Next(cq.Options.Count))
                                            : "OptionA",
                                        ["confidence"] = Math.Round(0.75 + rng.NextDouble() * 0.25, 3)
                                    },
                                    ScoreQuestion sq => new Dictionary<string, object?>(StringComparer.Ordinal)
                                    {
                                        ["score"] = sq.Levels.Count > 0 ? (double)rng.Next(sq.Levels.Count) : 1.0,
                                        ["confidence"] = Math.Round(0.75 + rng.NextDouble() * 0.25, 3)
                                    },
                                    _ => rng.NextDouble() > 0.5
                                };
                            }
                        }
                        step = sess.Resume(need.ContinuationId, jres);
                    }
                    else
                    {
                        corrLatencyMs += 25.0;
                        step = sess.Resume(need.ContinuationId, sess.SamplePendingResult(0));
                    }
                }

                corrLatencyMs += 5.0; // actor step overhead
                if (step is Committed c)
                {
                    actorStates[skey] = c.NewState;
                    foreach (var d in c.DecisionsEvaluated)
                    {
                        var dk = $"{d.DecisionName}={d.ResultSummary}";
                        decisionCounts[dk] = decisionCounts.GetValueOrDefault(dk) + 1;
                    }
                    foreach (var ob in c.Outbox)
                    {
                        if (ob is InvokeIrreversibleToolOutbox irr)
                        {
                            corrLatencyMs += 40.0;
                            corrCostUsd += toolCosts is not null && toolCosts.TryGetValue(irr.ToolName, out var tc) ? tc : 0.002;
                        }
                        else if (ob is RoleTaskOutbox rt)
                        {
                            totalRoleTasks++;
                            var currentRole = rt.RoleName;
                            var visitedRoles = new HashSet<string>(StringComparer.Ordinal);
                            while (true)
                            {
                                visitedRoles.Add(currentRole);
                                escalationsByRole[currentRole] = escalationsByRole.GetValueOrDefault(currentRole) + 1;
                                double waitMin = SampleExponential(rng, w.RoleTaskLatencyMeanMin);
                                corrLatencyMs += waitMin * 60_000.0;
                                double slaMin = roles.TryGetValue(currentRole, out var rdecl) ? ParseSlaMinutes(rdecl.SlaDuration) : 60.0;
                                if (waitMin > slaMin)
                                {
                                    slaBreaches++;
                                    if (rdecl is { TimeoutAction: "escalate", EscalateTarget: { Length: > 0 } target } && !visitedRoles.Contains(target))
                                    {
                                        currentRole = target;
                                        continue;
                                    }
                                    var timeoutMsgType = OrgStepKernel.RoleTaskTimeoutMsgType(rt.TaskName);
                                    if (actor.Handlers.Any(h => h.HandlerKind == "role_task_timeout" && h.MsgType == timeoutMsgType))
                                    {
                                        var tp = RoleTaskCodec.MaterializeTimeoutPayload(actor, key, currentRole, rt.TaskName, rt.BoundHash);
                                        queue.Enqueue(new OrgEnvelope($"sim-{i}-rtto-{safetySteps}", corrId, OrgStepKernel.RoleTaskTimeoutSender, actor.Name, timeoutMsgType, tp));
                                    }
                                    break;
                                }
                                if (roleTasks.TryGetValue(rt.TaskName, out var taskDecl))
                                {
                                    double positiveProb = w.RoleTaskRates is not null && w.RoleTaskRates.TryGetValue(currentRole, out var p) ? p : 0.85;
                                    var preferAuth = rng.NextDouble() <= positiveProb;
                                    var resp = RoleTaskCodec.BuildDefaultResponse(spec, taskDecl, preferAuthorize: preferAuth);
                                    var respPayload = RoleTaskCodec.MaterializeResponsePayload(
                                        actor, key, currentRole, $"sim-{currentRole}@local", rt.BoundHash, resp);
                                    queue.Enqueue(new OrgEnvelope($"sim-{i}-rt-{safetySteps}", corrId, currentRole, actor.Name, rt.TaskName, respPayload));
                                }
                                break;
                            }
                        }
                        else if (ob is EscalateOutbox esc)
                        {
                            escalationsByRole[esc.RoleName] = escalationsByRole.GetValueOrDefault(esc.RoleName) + 1;
                        }
                        else if (ob is EmitMessageOutbox em && em.Target != "External")
                        {
                            queue.Enqueue(new OrgEnvelope($"sim-{i}-em-{safetySteps}", corrId, actor.Name, em.Target, em.MsgType, new Dictionary<string, object?>(em.Payload)));
                        }
                    }
                    foreach (var u in c.UnstashedToReplay)
                        queue.Enqueue(u);
                }
                else if (step is Stashed s)
                {
                    actorStates[skey] = s.UpdatedState;
                }
            }

            if (spec.Budgets.Any(b =>
                    (b.MaxUsdPerCorrelation is double mu && corrCostUsd > mu + 1e-9)
                    || (b.MaxLatencyMs is int ml && corrLatencyMs > ml)))
            {
                budgetBreaches++;
            }

            totalCostUsd += corrCostUsd;
            latenciesMs.Add(corrLatencyMs);
        }

        latenciesMs.Sort();
        double Percentile(double p) => latenciesMs.Count == 0 ? 0.0 : Math.Round(latenciesMs[Math.Min(latenciesMs.Count - 1, (int)Math.Floor(p * (latenciesMs.Count - 1)))], 2);

        sw.Stop();
        return new WorldSimulationReport(
            spec.Name,
            w.Name,
            runs,
            seed,
            Percentile(0.50),
            Percentile(0.95),
            Percentile(0.99),
            totalRoleTasks,
            slaBreaches,
            totalRoleTasks > 0 ? Math.Round((double)slaBreaches / totalRoleTasks, 4) : 0.0,
            escalationsByRole,
            decisionCounts,
            runs > 0 ? Math.Round(totalCostUsd / runs, 5) : 0.0,
            budgetBreaches,
            sw.ElapsedMilliseconds);
    }

    private static WorldDecl BuildDefaultWorld(OrgSpec spec)
    {
        var profiles = new List<WorldProfileDecl>();
        var firstVerify = spec.Verifications.FirstOrDefault();
        if (firstVerify is not null)
        {
            foreach (var em in firstVerify.ExternalEmits)
                profiles.Add(new WorldProfileDecl(em.ExternalName, em.MsgType, em.TargetActor, []));
        }
        return new WorldDecl("DefaultWorld", 100, 42, profiles);
    }

    private static Dictionary<string, object?> SamplePayload(MsgDecl mdecl, WorldProfileDecl profile, string corrId, Random rng)
    {
        var dists = profile.Fields.ToDictionary(f => f.FieldName, StringComparer.Ordinal);
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var f in mdecl.Fields)
        {
            if (f.TypeName is "Id" or "Hash") { payload[f.Name] = corrId; continue; }
            if (dists.TryGetValue(f.Name, out var dist))
            {
                double val = dist.Kind switch
                {
                    "uniform" => dist.ParamA + rng.NextDouble() * (dist.ParamB - dist.ParamA),
                    "normal" => SampleNormal(rng, dist.ParamA, dist.ParamB),
                    "const" => dist.ParamA,
                    _ => 0.0
                };
                if (dist.Kind == "choice" && dist.Choices is { Count: > 0 })
                    payload[f.Name] = dist.Choices[rng.Next(dist.Choices.Count)];
                else if (f.TypeName == "Int")
                    payload[f.Name] = (int)Math.Round(val);
                else if (f.TypeName == "Float")
                    payload[f.Name] = Math.Round(val, 4);
                else if (f.TypeName == "Bool")
                    payload[f.Name] = val >= 0.5;
                else
                    payload[f.Name] = val.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            else
            {
                payload[f.Name] = f.TypeName switch
                {
                    "Int" => rng.Next(50, 1000),
                    "Float" => Math.Round(rng.NextDouble(), 3),
                    "Bool" => rng.NextDouble() >= 0.5,
                    _ => $"sim-{corrId}"
                };
            }
        }
        return payload;
    }

    private static double SampleNormal(Random rng, double mean, double std)
    {
        double u1 = Math.Max(1e-12, rng.NextDouble());
        double u2 = rng.NextDouble();
        double z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        return mean + std * z;
    }

    private static double SampleExponential(Random rng, double mean)
        => -mean * Math.Log(Math.Max(1e-12, 1.0 - rng.NextDouble()));

    private static double ParseSlaMinutes(string? sla)
    {
        if (string.IsNullOrWhiteSpace(sla) || sla.Length < 2) return 60.0;
        if (!double.TryParse(sla[..^1], System.Globalization.CultureInfo.InvariantCulture, out var n)) return 60.0;
        return sla[^1] switch { 's' => n / 60.0, 'm' => n, 'h' => n * 60.0, 'd' => n * 1440.0, _ => 60.0 };
    }
}
