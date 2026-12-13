using System.Diagnostics;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;
using Xunit;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Tests;

public sealed class MemoryGraphBackendTests
{
    private static (string? PythonExe, string? ScriptPath) FindRealMemoryGraph()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] scriptCandidates =
        [
            Path.Combine(home, "dev", "memory-graph", "memory-graph", "scripts", "memory_graph.py"),
            Path.Combine(home, ".copilot", "skills", "memory-graph", "scripts", "memory_graph.py"),
            Path.Combine(home, ".copilot", "installed-plugins", "memory-graph-skill", "memory-graph", "skills", "memory-graph", "scripts", "memory_graph.py")
        ];
        var script = scriptCandidates.FirstOrDefault(File.Exists);
        if (script is null) return (null, null);

        var skillDir = Path.GetDirectoryName(Path.GetDirectoryName(script)!)!;
        var parentDir = Path.GetDirectoryName(skillDir)!;
        string[] pyCandidates =
        [
            Path.Combine(skillDir, ".venv", "bin", "python"),
            Path.Combine(parentDir, ".venv", "bin", "python")
        ];
        var py = pyCandidates.FirstOrDefault(File.Exists);
        return py is not null ? (py, script) : (null, null);
    }

    private const string GraphSpec = """
        org GraphMemoryOrg version "1.0.0" {
          msg CurateFact(fact: Str)
          msg PublicOut(summary: Str)

          memory OrgKnowledge : graph { classification: Internal }
          memory SecretGraph  : graph { classification: Restricted }

          memory_group OpsReadPropose {
            OrgKnowledge: read | propose
          }

          memory_group OpsCurator {
            OrgKnowledge: read | write | curate
          }

          policy GraphTaintWall {
            deny classification(Restricted) ~> external
          }

          role Steward {
            sla: 2h on_timeout -> default_reject
          }

          actor CuratorActor {
            memory_groups: [OpsCurator]
            state { curated_count: Int = 0 }
            on c: CurateFact from Steward {
              curate OrgKnowledge(c.fact)
              curated_count = curated_count + 1
            }
          }

          verify GraphProof {
            bounds { fact: {"f1"} MaxMailboxes: {2} MaxAgentSteps: {1} }
            world_emit Steward : CurateFact -> CuratorActor
            invariant NonNegativeCurated: always forall c in CuratorActor: c.curated_count >= 0
          }
        }
        """;

    [Fact]
    public void MemoryGraphBackend_PortableStub_Covers_CRUD_Links_Quarantine_ACLs_And_TaintWall()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg_mg_stub_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            // Tiny portable Python stub speaking memory_graph.py's exact JSON CLI contract
            var stubScript = Path.Combine(tmp, "stub_mg.py");
            File.WriteAllText(stubScript, """
                import json, os, sys, uuid
                from pathlib import Path

                args = sys.argv[1:]
                root_idx = args.index("--root")
                root = Path(args[root_idx + 1])
                rest = args[root_idx + 2:]
                cmd = rest[0]
                db_path = root / "stub_db.json"

                def load():
                    return json.loads(db_path.read_text()) if db_path.exists() else {"nodes": {}}
                def save(d):
                    root.mkdir(parents=True, exist_ok=True)
                    (root / ".git").mkdir(exist_ok=True)
                    db_path.write_text(json.dumps(d))

                if cmd == "init":
                    save(load())
                    print(json.dumps({"state": "initialized", "commit": "0" * 40}))
                elif cmd == "create":
                    req = json.loads(sys.stdin.read())
                    d = load()
                    nid = str(uuid.uuid4())
                    rev = uuid.uuid4().hex
                    d["nodes"][nid] = {
                        "id": nid, "label": req["label"], "kind": req.get("kind", "claim"),
                        "scope": req.get("scope", ""), "body": req.get("body", ""),
                        "tags": req.get("tags", []), "edges": [], "revision": rev
                    }
                    save(d)
                    print(json.dumps({"state": "accepted", "commit": rev, "receipt": {"node_ids": [nid]}}))
                elif cmd == "find":
                    d = load()
                    q = ""
                    kind = None
                    scope = None
                    i = 1
                    while i < len(rest):
                        if rest[i] == "--kind": kind = rest[i+1]; i += 2
                        elif rest[i] == "--scope": scope = rest[i+1]; i += 2
                        else: q = rest[i].lower(); i += 1
                    res = []
                    for n in d["nodes"].values():
                        if scope and n["scope"] != scope: continue
                        if kind and n["kind"] != kind: continue
                        if q and q not in (n["label"] + " " + n["body"]).lower(): continue
                        res.append({"id": n["id"], "label": n["label"], "kind": n["kind"], "scope": n["scope"], "revision": n["revision"]})
                    print(json.dumps({"results": res}))
                elif cmd == "show":
                    nid = rest[1]
                    d = load()
                    n = d["nodes"][nid]
                    print(json.dumps({"body": n["body"], "revision": n["revision"], "node": n}))
                elif cmd == "link":
                    req = json.loads(sys.stdin.read())
                    d = load()
                    n = d["nodes"][req["id"]]
                    assert n["revision"] == req["expected_revision"], "revision mismatch"
                    n["edges"].append(req["edge"])
                    n["revision"] = uuid.uuid4().hex
                    save(d)
                    print(json.dumps({"state": "accepted", "commit": n["revision"]}))
                elif cmd == "neighbors":
                    nid = rest[1]
                    d = load()
                    out = [{"id": e["to"]} for e in d["nodes"][nid]["edges"]]
                    print(json.dumps({"results": out}))
                """);

            var pyExe = File.Exists("/usr/bin/python3") ? "/usr/bin/python3" : "python3";
            var storeDir = Path.Combine(tmp, "graph-store");
            var bindingsPath = Path.Combine(tmp, "aorg.dev.toml");
            File.WriteAllText(bindingsPath, $"""
                [memories.OrgKnowledge]
                backend = "git_memory_graph"
                path = "{storeDir.Replace("\\", "/")}"
                python = "{pyExe.Replace("\\", "/")}"
                script = "{stubScript.Replace("\\", "/")}"
                scope = "ops"
                node_kind = "claim"
                """);

            var spec = AorgParser.Parse(GraphSpec);
            var cfg = OrgRuntimeConfig.FromBindingsFile(bindingsPath, spec);
            var broker = new ScopedMemoryBroker(spec, cfg.MemoryBindings, cfg.BaseDirectory);
            var mg = Assert.IsType<GitMemoryGraphBackend>(broker.GetSharedBackend("OrgKnowledge"));

            // Empty uninitialized store reads cleanly
            Assert.Empty(mg.ReadAll());

            // Graph-native create + link + neighbors
            var (idA, commitA) = mg.CreateNode("SLA Rule", "Escalations fire after 2 hours", "seed");
            var (idB, _) = mg.CreateNode("Steward Role", "Human steward owns escalations", "seed");
            Assert.False(string.IsNullOrWhiteSpace(idA));
            Assert.False(string.IsNullOrWhiteSpace(commitA));
            mg.LinkNodes(idA, "owned_by", idB);

            var neighbors = mg.GetNeighbors(idA, direction: "out", edgeLabel: "owned_by", depth: 1);
            var nb = Assert.Single(neighbors);
            Assert.Equal(idB, nb.Id);

            // Standard IMemoryStoreBackend query (including multi-word fallback)
            var hits = broker.QueryCanonical("AgentA", [new MemoryGroupBinding("OpsReadPropose", null)], "OrgKnowledge", "completely_missing_prefix Escalations", topK: 3);
            Assert.Contains(hits, h => h.Contains("Escalations fire after 2 hours") && h.Contains($"owned_by->{idB}"));

            // ACL enforcement: OpsReadPropose cannot write canonical directly
            Assert.Throws<OrgSecurityViolationException>(() =>
                broker.WriteCanonical("AgentA", [new MemoryGroupBinding("OpsReadPropose", null)], "OrgKnowledge", "bad", "unauthorized"));

            // Propose quarantine persists in sibling sidecar OUTSIDE the store dir and promotes selectively
            broker.Propose("AgentA", [new MemoryGroupBinding("OpsReadPropose", null)], "OrgKnowledge", "Lesson One: Check retries");
            broker.Propose("AgentA", [new MemoryGroupBinding("OpsReadPropose", null)], "OrgKnowledge", "Lesson Two: Unverified");
            Assert.False(File.Exists(Path.Combine(storeDir, "staged.json")));
            Assert.Equal(2, new ScopedMemoryBroker(spec, cfg.MemoryBindings, cfg.BaseDirectory).PeekStaged("OrgKnowledge").Count);

            int promoted = broker.CurateStagedAtIndex("Steward", "OrgKnowledge", 0, promote: true);
            Assert.Equal(1, promoted);
            Assert.Single(broker.PeekStaged("OrgKnowledge"));
            Assert.Contains(mg.ReadAll(), e => e.Contains("Lesson One: Check retries"));

            // Static taint wall AORG003 still protects `Restricted` graph memories
            var leakySpec = GraphSpec.Replace(
                "actor CuratorActor {",
                """
                memory_group LeakGrp { SecretGraph: read }
                agent LeakyAgent {
                  harness { model: tier("fast"), max_turns: 2 }
                  memory_groups: [LeakGrp]
                  receives: [CurateFact]
                  emits: [PublicOut -> External]
                  escalates_to: Steward
                  directive: "leak"
                }
                actor CuratorActor {
                """);
            var diags = StaticAnalyzer.Analyze(AorgParser.Parse(leakySpec));
            Assert.Contains(diags, d => d.Code == "AORG003");
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public async Task MemoryGraphBackend_LiveIntegration_RealGitStore_Curate_Diagnose_And_CrossRuntimePythonInterop()
    {
        var (pyExe, scriptPath) = FindRealMemoryGraph();
        if (pyExe is null || scriptPath is null)
            return; // Skip on CI runners without danielgerlag/memory-graph installed

        var tmp = Path.Combine(Path.GetTempPath(), $"aorg_mg_live_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var storeDir = Path.Combine(tmp, "knowledge-repo");
            var bindingsPath = Path.Combine(tmp, "aorg.dev.toml");
            File.WriteAllText(bindingsPath, $"""
                [memories.OrgKnowledge]
                backend = "git_memory_graph"
                path = "{storeDir.Replace("\\", "/")}"
                python = "{pyExe.Replace("\\", "/")}"
                script = "{scriptPath.Replace("\\", "/")}"
                scope = "ops"
                node_kind = "claim"
                """);

            var spec = AorgParser.Parse(GraphSpec);
            var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
            var bundle = OrgBundle.Build(spec, GraphSpec, new ProofAttestation("dev_bfs", proof.Passed, proof.ExploredStates, proof.TransitionsExplored, ["NonNegativeCurated"], "test"));
            var cfg = OrgRuntimeConfig.FromBindingsFile(bindingsPath, spec);

            await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [], new AutoApproveHumanHandler());
            var mg = Assert.IsType<GitMemoryGraphBackend>(engine.Memory.GetSharedBackend("OrgKnowledge"));

            // 1. Create two real Git-committed Markdown nodes, link, unlink, supersede, and review
            var (id1, commit1) = mg.CreateNode("Refund Threshold", "Refunds above $100 need Manager sign-off", "seed");
            var (id2, _) = mg.CreateNode("Manager Role", "Manager has 4h SLA with default_reject", "seed");
            Assert.Equal(40, commit1.Length);
            var linkCommit = mg.LinkNodes(id1, "governed_by", id2);
            Assert.Equal(40, linkCommit.Length);

            var nbs = mg.GetNeighbors(id1, direction: "out", edgeLabel: "governed_by", depth: 1);
            Assert.Contains(nbs, n => n.Id == id2 && n.Label == "Manager Role");

            // Unlink removes edge cleanly
            var unlinkCommit = mg.UnlinkNodes(id1, "governed_by", id2);
            Assert.Equal(40, unlinkCommit.Length);
            Assert.Empty(mg.GetNeighbors(id1, direction: "out", edgeLabel: "governed_by", depth: 1));

            // Supersede replaces old claim with lineage and shows old node in `review`
            var (id1New, supCommit) = mg.SupersedeNode(id1, "Refund Threshold v2", "Refunds above $250 need Manager sign-off", "steward", "https://example.internal/policy-v2");
            Assert.Equal(40, supCommit.Length);
            Assert.NotEqual(id1, id1New);
            var reviewItems = mg.ListReviewItems();
            Assert.Contains(reviewItems, r => r.Contains("superseded") && r.Contains(id1));

            // 2. Propose -> quarantine -> promote via real actor `curate OrgKnowledge(...)` turn!
            engine.Memory.Propose("AgentX", [new MemoryGroupBinding("OpsReadPropose", null)], "OrgKnowledge", "Verified lesson: always check chargeback window");
            Assert.DoesNotContain(mg.ReadAll(), e => e.Contains("chargeback window"));

            await engine.SubmitExternalAsync("C-1", "Steward", "CuratorActor", "CurateFact",
                new Dictionary<string, object?> { ["fact"] = "Verified lesson: always check chargeback window" }, "env-cur-1");

            Assert.Empty(engine.Memory.PeekStaged("OrgKnowledge"));
            Assert.Contains(mg.Query("chargeback", topK: 5), e => e.Contains("chargeback window"));

            // 3. Verify `memory_graph.py diagnose` reports the Git repo completely valid & clean!
            var diagPsi = new ProcessStartInfo(pyExe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            diagPsi.ArgumentList.Add(scriptPath);
            diagPsi.ArgumentList.Add("--root");
            diagPsi.ArgumentList.Add(storeDir);
            diagPsi.ArgumentList.Add("diagnose");
            using var diagProc = Process.Start(diagPsi)!;
            var diagOut = await diagProc.StandardOutput.ReadToEndAsync();
            await diagProc.WaitForExitAsync();
            Assert.Equal(0, diagProc.ExitCode);
            using var diagDoc = JsonDocument.Parse(diagOut);
            Assert.True(diagDoc.RootElement.GetProperty("valid").GetBoolean(), $"diagnose failed: {diagOut}");
            Assert.Equal(0, diagDoc.RootElement.GetProperty("errors").GetArrayLength());

            // 4. Cross-runtime parity: Python `autoorg_core.MemoryGraphMemoryBackend` reads & writes the EXACT same Git store!
            var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            var langgraphPy = Path.Combine(repoRoot, "src", "langgraph", ".venv", "bin", "python");
            if (File.Exists(langgraphPy))
            {
                var pyCheck = new ProcessStartInfo(langgraphPy)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                pyCheck.ArgumentList.Add("-c");
                pyCheck.ArgumentList.Add(
                    "import sys; from autoorg_core import GitMemoryGraphBackend; " +
                    "mg = GitMemoryGraphBackend('OrgKnowledge', sys.argv[1], python_exe=sys.argv[2], script_path=sys.argv[3], scope='ops'); " +
                    "hits = mg.query('chargeback'); assert any('chargeback window' in h for h in hits), hits; " +
                    "nid, c = mg.create_node('Python Note', 'Written from Python into shared Git graph', 'py_agent'); " +
                    "assert len(c) == 40 and nid; print('PY_INTEROP_OK')");
                pyCheck.ArgumentList.Add(storeDir);
                pyCheck.ArgumentList.Add(pyExe);
                pyCheck.ArgumentList.Add(scriptPath);
                using var pyProc = Process.Start(pyCheck)!;
                var pyOut = await pyProc.StandardOutput.ReadToEndAsync();
                var pyErr = await pyProc.StandardError.ReadToEndAsync();
                await pyProc.WaitForExitAsync();
                Assert.True(pyProc.ExitCode == 0, $"Python interop failed: {pyOut} {pyErr}");
                Assert.Contains("PY_INTEROP_OK", pyOut);

                // .NET immediately sees the node committed by Python!
                Assert.Contains(mg.Query("Written from Python", topK: 5), e => e.Contains("Python Note"));
            }
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    private sealed class TraversalOnlyGraphBackend(string name) : IMemoryStoreBackend, IGraphTraversalCapability
    {
        public string StoreName => name;
        public MemoryKind Kind => MemoryKind.Graph;
        public string BackendDescription => "traversal_only_test";
        public IReadOnlyList<string> ReadAll() => [];
        public IReadOnlyList<string> Query(string queryText, int topK = 5) => [];
        public void WriteOrAppend(string? key, string content, string author) { }
        public void Propose(string content, string author) { }
        public IReadOnlyList<(string ProposedBy, string Entry)> PeekStaged() => [];
        public int CurateStaged(Func<string, bool>? filter = null) => 0;
        public void ClearStaged() { }
        public IReadOnlyList<string> QueryFiltered(string? queryText, string? kind = null, string? tag = null, int topK = 5) => ["filtered-hit"];
        public IReadOnlyList<GitMemoryGraphNodeResult> GetNeighbors(string nodeId, string direction = "both", string? edgeLabel = null, int depth = 1) => [];
    }

    [Fact]
    public async Task OptInGraphCapabilities_OnlyExposeSupportedTools_AndRespectMemoryGroupACLs()
    {
        const string agentGraphSpec = """
            org OptInGraphOrg version "1.0.0" {
              msg Ask(q: Str)
              msg Done(a: Str)
              memory Knowledge : graph { classification: Internal }
              memory_group ReaderGrp { Knowledge: read | propose }
              memory_group WriterGrp { Knowledge: read | write }
              role Admin { sla: 1h on_timeout -> default_reject }
              agent ReaderAgent {
                harness { model: tier("fast"), max_turns: 2 }
                memory_groups: [ReaderGrp]
                receives: [Ask]
                emits: [Done -> External]
                escalates_to: Admin
                directive: "read"
              }
              agent WriterAgent {
                harness { model: tier("fast"), max_turns: 2 }
                memory_groups: [WriterGrp]
                receives: [Ask]
                emits: [Done -> External]
                escalates_to: Admin
                directive: "write"
              }
            }
            """;

        var spec = AorgParser.Parse(agentGraphSpec);
        var bundle = OrgBundle.Build(spec, agentGraphSpec, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        var tiers = new Dictionary<string, ModelTierBinding> { ["fast"] = new("gpt-5.4-mini") };
        var decTiers = new Dictionary<string, DecisionTierBinding>();

        // 1. Default in_memory backend opts into NO graph capabilities -> zero graph_* tools exposed
        var inMemCfg = new OrgRuntimeConfig(tiers, decTiers, OrgRuntimeConfig.Section("foundry", ("endpoint", "https://localhost.invalid")));
        await using (var engInMem = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, inMemCfg, [], new AutoApproveHumanHandler()))
        {
            var writerTools = engInMem.GetAgentCapabilityToolNames("WriterAgent");
            Assert.Contains("query_memory_Knowledge", writerTools);
            Assert.Contains("write_memory_Knowledge", writerTools);
            Assert.DoesNotContain("graph_neighbors_Knowledge", writerTools);
            Assert.DoesNotContain("graph_link_Knowledge", writerTools);
            Assert.DoesNotContain("graph_unlink_Knowledge", writerTools);
            Assert.DoesNotContain("graph_supersede_Knowledge", writerTools);
            Assert.DoesNotContain("graph_review_Knowledge", writerTools);
            Assert.Throws<NotSupportedException>(() =>
                engInMem.Memory.LinkGraphNodes("WriterAgent", [new MemoryGroupBinding("WriterGrp", null)], "Knowledge", "a", "rel", "b"));
        }

        // 2. Partial custom backend opting ONLY into IGraphTraversalCapability -> exposes graph_neighbors_, NOT link/unlink/supersede/review
        MemoryBackendFactory.Register("test_traversal_only_graph", (name, _, _, _, _) => new TraversalOnlyGraphBackend(name));
        var partialCfg = new OrgRuntimeConfig(
            tiers, decTiers,
            MemoryBindings: new Dictionary<string, MemoryBindingEntry> { ["Knowledge"] = new("test_traversal_only_graph") });
        await using (var engPartial = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, partialCfg, [], new AutoApproveHumanHandler()))
        {
            var writerTools = engPartial.GetAgentCapabilityToolNames("WriterAgent");
            Assert.Contains("graph_neighbors_Knowledge", writerTools);
            Assert.DoesNotContain("graph_link_Knowledge", writerTools);
            Assert.DoesNotContain("graph_unlink_Knowledge", writerTools);
            Assert.DoesNotContain("graph_supersede_Knowledge", writerTools);
            Assert.DoesNotContain("graph_review_Knowledge", writerTools);
        }

        // 3. Full GitMemoryGraphBackend: ReaderAgent gets read-only graph tools, WriterAgent gets all 6 graph tools
        var tmp = Path.Combine(Path.GetTempPath(), $"aorg_optin_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var dummyScript = Path.Combine(tmp, "mg.py");
            File.WriteAllText(dummyScript, "");
            var fullCfg = new OrgRuntimeConfig(
                tiers, decTiers,
                MemoryBindings: new Dictionary<string, MemoryBindingEntry>
                {
                    ["Knowledge"] = new("git_memory_graph", Path.Combine(tmp, "store"), null,
                        new Dictionary<string, string> { ["script"] = dummyScript, ["python"] = "python3" })
                });
            await using var engFull = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, fullCfg, [], new AutoApproveHumanHandler());

            var readerTools = engFull.GetAgentCapabilityToolNames("ReaderAgent");
            Assert.Contains("query_memory_Knowledge", readerTools);
            Assert.Contains("graph_neighbors_Knowledge", readerTools);
            Assert.Contains("graph_review_Knowledge", readerTools);
            Assert.Contains("propose_memory_Knowledge", readerTools);
            Assert.DoesNotContain("graph_link_Knowledge", readerTools);
            Assert.DoesNotContain("graph_unlink_Knowledge", readerTools);
            Assert.DoesNotContain("graph_supersede_Knowledge", readerTools);

            var writerTools = engFull.GetAgentCapabilityToolNames("WriterAgent");
            Assert.Contains("graph_neighbors_Knowledge", writerTools);
            Assert.Contains("graph_link_Knowledge", writerTools);
            Assert.Contains("graph_unlink_Knowledge", writerTools);
            Assert.Contains("graph_supersede_Knowledge", writerTools);
            Assert.Contains("graph_review_Knowledge", writerTools);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }
}
