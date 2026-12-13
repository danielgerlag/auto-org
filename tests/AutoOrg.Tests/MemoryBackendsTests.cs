using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

public class MemoryBackendsTests
{
    [Fact]
    public void ConcreteMemoryBackends_EnforcePrivateIsolation_Quarantine_HashChain_AndPersistence()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "aorg-mem-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            var demoDir = Path.Combine(repoRoot, "examples", "MemoryCompartments");
            var src = File.ReadAllText(Path.Combine(demoDir, "memory-demo.aorg"));
            var spec = AorgParser.Parse(src);

            // Verify memory-demo.aorg parses cleanly, passes static taint checks & formal verification
            Assert.DoesNotContain(StaticAnalyzer.Analyze(spec), d => d.Severity == "ERROR");
            var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
            Assert.True(proof.Passed);

            // Bind every memory to concrete backends inside `tmp`
            var toml = $"""
                [foundry]
                endpoint = "https://localhost.invalid"

                [memories.ServiceCatalog]
                backend = "json_kv"
                path = "{Path.Combine(tmp, "catalog.json").Replace("\\", "/")}"

                [memories.RunbookArtifacts]
                backend = "artifact_dir"
                path = "{Path.Combine(tmp, "runbooks").Replace("\\", "/")}"

                [memories.IncidentKnowledge]
                backend = "foundry_embeddings"
                path = "{Path.Combine(tmp, "knowledge.vectors.json").Replace("\\", "/")}"

                [memories.IncidentAuditLog]
                backend = "jsonl_hash_log"
                path = "{Path.Combine(tmp, "audit.jsonl").Replace("\\", "/")}"

                [memories."TriageAgent.triage_notes"]
                backend = "json_kv"
                path = "{Path.Combine(tmp, "private-triage.json").Replace("\\", "/")}"

                [memories."SecurityAgent.threat_scratch"]
                backend = "json_kv"
                path = "{Path.Combine(tmp, "private-sec.json").Replace("\\", "/")}"
                """;

            var bindings = OrgBindingsLoader.Parse(toml);
            var broker = new ScopedMemoryBroker(spec, bindings.MemoryBindings, tmp);

            // 1. Private memory isolation: TriageAgent writes -> persists to disk -> SecurityAgent DENIED!
            broker.WritePrivate("TriageAgent", "TriageAgent", "triage_notes", "INC-1", "Suspect bad deploy");
            Assert.True(File.Exists(Path.Combine(tmp, "private-triage.json")));
            Assert.Single(broker.ReadPrivate("TriageAgent", "TriageAgent", "triage_notes"));
            Assert.Throws<OrgSecurityViolationException>(() =>
                broker.ReadPrivate("SecurityAgent", "TriageAgent", "triage_notes"));

            // 2. Content-addressed SHA-256 artifact store
            broker.SeedCanonical("RunbookArtifacts", "RB-1: Restart edge proxy");
            Assert.True(File.Exists(Path.Combine(tmp, "runbooks", "index.json")));
            Assert.Contains("RB-1", broker.ReadCanonical("TriageAgent", [new MemoryGroupBinding("OpsShared", null)], "RunbookArtifacts")[0]);

            // 3. Semantic vector store + quarantined `propose` vs canonical search
            broker.SeedCanonical("IncidentKnowledge", "Redis pool exhaustion caused 502 errors on billing");
            broker.Propose("TriageAgent", [new MemoryGroupBinding("OpsShared", null)], "IncidentKnowledge", "Unverified draft lesson");
            Assert.DoesNotContain(broker.QueryCanonical("TriageAgent", [new MemoryGroupBinding("OpsShared", null)], "IncidentKnowledge", "Unverified"),
                x => x.Contains("Unverified"));
            Assert.Single(broker.PeekStaged("IncidentKnowledge"));
            Assert.Equal(1, broker.CurateStagedProposals("Curator", "IncidentKnowledge"));
            Assert.Contains(broker.QueryCanonical("TriageAgent", [new MemoryGroupBinding("OpsShared", null)], "IncidentKnowledge", "Unverified"),
                x => x.Contains("Unverified"));

            // 4. Restricted compartment ACL: TriageAgent CANNOT read ThreatIntelVault; SecurityAgent CAN
            Assert.Throws<OrgSecurityViolationException>(() =>
                broker.ReadCanonical("TriageAgent", [new MemoryGroupBinding("OpsShared", null)], "ThreatIntelVault"));
            broker.WriteCanonical("SecurityAgent", [new MemoryGroupBinding("SecurityCompartment", null)], "ThreatIntelVault", "ioc1", "Botnet signature");
            Assert.Single(broker.ReadCanonical("SecurityAgent", [new MemoryGroupBinding("SecurityCompartment", null)], "ThreatIntelVault"));

            // 5. SHA-256 hash-chained JSONL audit log verifies intact chain
            broker.AppendDirect("IncidentGateActor", ["AuditGroup"], "IncidentAuditLog", "INC-1 closed");
            broker.AppendDirect("IncidentGateActor", ["AuditGroup"], "IncidentAuditLog", "INC-2 closed");
            var logBackend = Assert.IsType<HashChainedJsonlLogBackend>(broker.GetSharedBackend("IncidentAuditLog"));
            Assert.True(logBackend.VerifyHashChain());
            Assert.Equal(2, File.ReadAllLines(Path.Combine(tmp, "audit.jsonl")).Length);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RememberingChatBot_SpecVerifies_AndPersistsMemoryAcrossFreshEngineRestarts()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "aorg-chat-persist-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            var src = File.ReadAllText(Path.Combine(repoRoot, "examples", "RememberingChatBot", "chatbot.aorg"));
            var spec = AorgParser.Parse(src);
            Assert.DoesNotContain(StaticAnalyzer.Analyze(spec), d => d.Severity == "ERROR");
            var proof = OrgModelChecker.Verify(spec, spec.Verifications[0]);
            Assert.True(proof.Passed);

            var bindings = new Dictionary<string, MemoryBindingEntry>
            {
                ["UserFacts"] = new("json_kv", Path.Combine(tmp, "facts.json")),
                ["EpisodicMemory"] = new("foundry_embeddings", Path.Combine(tmp, "episodic.json")),
                ["ChatTranscriptLog"] = new("jsonl_hash_log", Path.Combine(tmp, "log.jsonl")),
                ["ChatAgent.session_notes"] = new("json_kv", Path.Combine(tmp, "notes.json"))
            };

            // Session 1 writes facts & episodic memories to disk
            var session1Broker = new ScopedMemoryBroker(spec, bindings, tmp);
            var grp = new[] { new MemoryGroupBinding("AssistantMemory", null) };
            session1Broker.WriteCanonical("ChatAgent", grp, "UserFacts", "name", "Maya");
            session1Broker.WriteCanonical("ChatAgent", grp, "EpisodicMemory", null, "Builds distributed Rust systems in Seattle");
            session1Broker.WritePrivate("ChatAgent", "ChatAgent", "session_notes", "tone", "concise bullets");

            // Session 2 boots a brand-new ScopedMemoryBroker pointing at the same files -> recalls everything!
            var session2Broker = new ScopedMemoryBroker(spec, bindings, tmp);
            Assert.Contains(session2Broker.ReadCanonical("ChatAgent", grp, "UserFacts"), x => x.Contains("Maya"));
            Assert.Contains(session2Broker.QueryCanonical("ChatAgent", grp, "EpisodicMemory", "Rust Seattle"), x => x.Contains("Rust"));
            Assert.Contains(session2Broker.ReadPrivate("ChatAgent", "ChatAgent", "session_notes"), x => x.Contains("concise"));
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }
}
