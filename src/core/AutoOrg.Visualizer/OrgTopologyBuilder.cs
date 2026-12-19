using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Visualizer;

public sealed record GraphNode(
    string Id,
    string Label,
    string Kind, // "external" | "judge" | "decision" | "actor" | "agent" | "tool" | "memory" | "role"
    string Subtitle,
    double X,
    double Y,
    IReadOnlyDictionary<string, object?> Metadata);

public sealed record GraphEdge(
    string Id,
    string Source,
    string Target,
    string Label,
    string Category); // "external" | "message" | "judge" | "decide" | "tool" | "memory" | "governance"

public sealed record VisualizerScenario(
    string Id,
    string Title,
    string Description,
    string ExternalSender,
    string TargetActor,
    string MsgType,
    IReadOnlyDictionary<string, object?> Payload);

public static class OrgTopologyBuilder
{
    public static object BuildBundleEvidence(OrgBundle bundle) => new
    {
        bundle.ContractSha256,
        bundle.LawSha256,
        attestation = bundle.Attestation is not { } claim ? null : new
        {
            claim.Tier,
            claim.Passed,
            claim.ExploredStates,
            claim.TransitionsExplored,
            claim.PropertiesProved,
            claim.VerifierVersion,
            envelopePresent = claim.Envelope is not null,
            assuranceMatrix = claim.Certificate is not { } matrixCert ? null : AssuranceMatrix.FromCertificate(bundle.Spec, matrixCert),
            certificate = claim.Certificate is not { } cert ? null : new
            {
                cert.Schema,
                cert.OrgName,
                cert.OrgVersion,
                cert.ContractSha256,
                cert.LawSha256,
                cert.IrSha256,
                cert.AbstractionSha256,
                cert.Tier,
                cert.Engine,
                cert.Exhaustive,
                cert.Passed,
                cert.Verifier,
                cert.IssuedAt,
                cert.Coverage,
                cert.Mutation,
                engines = cert.Engines?.OfType<ProofEngineRun>().Select(e => new
                {
                    e.Name, e.Required, e.Completed, e.Passed, e.Exhaustive,
                    e.StatesExplored, e.TransitionsExplored, e.DecisionsChecked, e.DecisionsSkipped,
                    e.FuzzValidatedFragment
                }),
                properties = cert.Properties?.OfType<ProofPropertyResult>().Select(p => new
                {
                    p.Verify, p.Name, p.Kind, p.Result, p.Engine, p.Scope, p.FuzzValidated
                })
            }
        }
    };

    public static object BuildTopology(
        OrgSpec spec,
        OrgRuntimeConfig config,
        VerificationReport? verifyReport)
    {
        var nodes = new List<GraphNode>();
        var edges = new List<GraphEdge>();
        var edgeKeys = new HashSet<string>(StringComparer.Ordinal);

        void AddEdge(string src, string tgt, string label, string category)
        {
            var key = $"{src}->{tgt}:{category}:{label}";
            if (edgeKeys.Add(key))
                edges.Add(new GraphEdge($"e_{edges.Count + 1}", src, tgt, label, category));
        }

        // Group nodes into semantic lanes for clean initial layout (1320 x 780 viewport)
        var externals = spec.Verifications
            .SelectMany(v => v.ExternalEmits.Select(e => e.ExternalName))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        bool hasExternalOut = spec.Actors.SelectMany(a => a.Handlers).SelectMany(h => FlattenStmts(h.Body))
            .OfType<EmitStmt>().Any(e => e.Targets.Contains("External"))
            || spec.Agents.SelectMany(ag => ag.Emits).Any(e => e.Targets.Contains("External"));

        // Column X positions
        const double colWorldIn = 105;
        const double colJudgesDecisions = 335;
        const double colActors = 610;
        const double colAgents = 900;
        const double colResourcesAndGov = 1190;

        // 1. External World Inputs
        PlaceVertical(externals, colWorldIn, 120, 320, (ext, x, y) =>
            nodes.Add(new GraphNode(ext, ext, "external", "World Stimulus", x, y,
                new Dictionary<string, object?> { ["role"] = "External Source" })));

        // 2. Judges & Decisions
        var judgeAndDecisions = new List<(string Id, string Kind, string Sub, Dictionary<string, object?> Meta)>();
        foreach (var j in spec.Judges)
        {
            var dep = config.TryResolveDecisionTier(j.DecisionTier, out var dt) ? dt.Deployment : j.DecisionTier;
            judgeAndDecisions.Add((j.Name, "judge", $"System-1 · {dep}", new Dictionary<string, object?>
            {
                ["tier"] = j.DecisionTier,
                ["deployment"] = dep,
                ["questions"] = j.Questions.Select(q => $"{q.Name} ({q.GetType().Name.Replace("Question", "").ToLowerInvariant()})").ToList()
            }));
        }
        foreach (var d in spec.Decisions)
        {
            judgeAndDecisions.Add((d.Name, "decision", $"table({d.HitPolicy}) -> {d.ReturnType}", new Dictionary<string, object?>
            {
                ["hitPolicy"] = d.HitPolicy,
                ["returnType"] = d.ReturnType,
                ["rowCount"] = d.Rows.Count
            }));
        }
        PlaceVertical(judgeAndDecisions, colJudgesDecisions, 130, 650, (item, x, y) =>
            nodes.Add(new GraphNode(item.Id, item.Id, item.Kind, item.Sub, x, y, item.Meta)));

        // 3. Deterministic Actors
        PlaceVertical(spec.Actors, colActors, 120, 680, (a, x, y) =>
            nodes.Add(new GraphNode(a.Name, a.Name, "actor",
                a.KeyBy is not null ? $"[{a.KeyBy.Name}: {a.KeyBy.TypeName}]" : "singleton actor", x, y,
                new Dictionary<string, object?>
                {
                    ["keyBy"] = a.KeyBy?.Name,
                    ["stateFields"] = a.StateFields.Select(sf => $"{sf.Name}: {sf.TypeName}").ToList(),
                    ["handlers"] = a.Handlers.Select(h => $"on {h.MsgType} from {string.Join("|", h.AllowedSources)}").ToList()
                })));

        // 4. LLM Harness Agents
        PlaceVertical(spec.Agents, colAgents, 190, 560, (ag, x, y) =>
        {
            var dep = config.TryResolveModelTier(ag.ModelTier, out var mt) ? $"{mt.Deployment} ({mt.Protocol})" : ag.ModelTier;
            nodes.Add(new GraphNode(ag.Name, ag.Name, "agent", dep, x, y,
                new Dictionary<string, object?>
                {
                    ["tier"] = ag.ModelTier,
                    ["deployment"] = dep,
                    ["maxTurns"] = ag.MaxTurns,
                    ["escalatesTo"] = ag.EscalatesToRole,
                    ["directive"] = ag.Directive
                }));
        });

        // 5. Roles, Tools, Memories & External Sink
        var rightColumn = new List<(string Id, string Kind, string Sub, Dictionary<string, object?> Meta)>();
        foreach (var r in spec.Roles)
        {
            rightColumn.Add((r.Name, "role", $"Role · timeout->{r.TimeoutAction}", new Dictionary<string, object?>
            {
                ["timeoutAction"] = r.TimeoutAction,
                ["escalateTarget"] = r.EscalateTarget
            }));
        }
        foreach (var t in spec.Tools)
        {
            rightColumn.Add((t.Name, "tool", $"{t.Effect} ({t.Ops.Count} ops)", new Dictionary<string, object?>
            {
                ["effect"] = t.Effect.ToString(),
                ["ops"] = t.Ops
            }));
        }
        foreach (var m in spec.Memories)
        {
            rightColumn.Add((m.Name, "memory", $"{m.Kind.ToString().ToLowerInvariant()} · {m.Classification}", new Dictionary<string, object?>
            {
                ["kind"] = m.Kind.ToString(),
                ["classification"] = m.Classification
            }));
        }
        if (hasExternalOut)
        {
            rightColumn.Add(("External", "external", "World Output Sink", new Dictionary<string, object?>
            {
                ["role"] = "External Output"
            }));
        }
        PlaceVertical(rightColumn, colResourcesAndGov, 85, 725, (item, x, y) =>
            nodes.Add(new GraphNode(item.Id, item.Id, item.Kind, item.Sub, x, y, item.Meta)));

        // --- Extract All Directed Edges from Spec ---
        foreach (var v in spec.Verifications)
        {
            foreach (var ext in v.ExternalEmits)
                AddEdge(ext.ExternalName, ext.TargetActor, ext.MsgType, "external");
        }

        var memGroups = spec.MemoryGroups.ToDictionary(g => g.Name, StringComparer.Ordinal);
        var rolesSet = spec.Roles.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);

        foreach (var actor in spec.Actors)
        {
            foreach (var h in actor.Handlers)
            {
                foreach (var src in h.AllowedSources)
                {
                    if (rolesSet.Contains(src))
                        AddEdge(src, actor.Name, h.MsgType, "governance");
                }
                foreach (var stmt in FlattenStmts(h.Body))
                {
                    switch (stmt)
                    {
                        case LetJudgeStmt lj:
                            AddEdge(actor.Name, lj.JudgeName, "judge", "judge");
                            break;
                        case LetDecideStmt ld:
                            AddEdge(actor.Name, ld.DecisionName, "decide", "decide");
                            break;
                        case LetCallStmt lc:
                            AddEdge(actor.Name, lc.ToolName, lc.OpName, "tool");
                            break;
                        case AppendMemoryStmt am:
                            AddEdge(actor.Name, am.MemoryName, "append", "memory");
                            break;
                        case CurateMemoryStmt cm:
                            AddEdge(actor.Name, cm.MemoryName, "curate", "memory");
                            break;
                        case EmitStmt em:
                            foreach (var tgt in em.Targets)
                                AddEdge(actor.Name, tgt, em.MsgType, tgt == "External" ? "external" : "message");
                            break;
                        case AssignRoleTaskStmt rt:
                            foreach (var r in spec.Roles)
                                AddEdge(actor.Name, r.Name, $"assign {rt.TaskName}", "governance");
                            break;
                        case EscalateStmt esc:
                            AddEdge(actor.Name, esc.RoleName, "escalate", "governance");
                            break;
                    }
                }
            }
        }

        foreach (var ag in spec.Agents)
        {
            foreach (var route in ag.Emits)
                foreach (var tgt in route.Targets)
                    AddEdge(ag.Name, tgt, route.MsgType, "message");

            foreach (var tb in ag.Tools)
                AddEdge(ag.Name, tb.ToolName, tb.AllowedOps is not null ? string.Join(",", tb.AllowedOps) : "all_ops", "tool");

            foreach (var d in ag.Decisions)
                AddEdge(ag.Name, d, "sim_decide", "decide");

            foreach (var mgb in ag.MemoryGroups)
            {
                if (!memGroups.TryGetValue(mgb.GroupName, out var grp)) continue;
                foreach (var (store, perms) in grp.Grants)
                {
                    var effective = mgb.AttenuatedPerms is not null ? perms.Intersect(mgb.AttenuatedPerms).ToList() : perms.ToList();
                    if (effective.Contains("read"))
                        AddEdge(store, ag.Name, "read", "memory");
                    if (effective.Contains("propose"))
                        AddEdge(ag.Name, store, "propose", "memory");
                }
            }

            AddEdge(ag.Name, ag.EscalatesToRole, "max_turns_escalate", "governance");
        }

        return new
        {
            orgName = spec.Name,
            version = spec.Version,
            domains = spec.Domains.Select(d => new
            {
                name = d.Name,
                exports = d.ExportsMsgs,
                imports = d.ImportsMsgs,
                actors = d.Actors,
                agents = d.Agents,
                assumes = d.Assumes,
                guarantees = d.Guarantees
            }).ToList(),
            verification = verifyReport is null ? null : new
            {
                verifyReport.VerifyName,
                verifyReport.Passed,
                verifyReport.ExploredStates,
                verifyReport.TransitionsExplored,
                verifyReport.ElapsedMs,
                verifyReport.ViolatedProperty,
                verifyReport.FailureKind,
                coverage = verifyReport.Coverage is not { } c ? null : new
                {
                    c.HandlersTotal, c.HandlersCompleted, c.BranchesTotal, c.BranchesTaken,
                    c.DecisionRowsTotal, c.DecisionRowsHit, c.VacuousInvariants
                }
            },
            nodes,
            edges
        };
    }

    private static IEnumerable<ActorStmt> FlattenStmts(IEnumerable<ActorStmt> stmts)
    {
        foreach (var s in stmts)
        {
            yield return s;
            if (s is IfStmt ifs)
            {
                foreach (var t in FlattenStmts(ifs.ThenBranch)) yield return t;
                foreach (var f in FlattenStmts(ifs.ElseBranch)) yield return f;
            }
        }
    }

    private static void PlaceVertical<T>(IReadOnlyList<T> items, double x, double yMin, double yMax, Action<T, double, double> emit)
    {
        if (items.Count == 0) return;
        if (items.Count == 1) { emit(items[0], x, (yMin + yMax) / 2.0); return; }
        double step = (yMax - yMin) / (items.Count - 1);
        for (int i = 0; i < items.Count; i++)
            emit(items[i], x, Math.Round(yMin + i * step, 1));
    }
}
