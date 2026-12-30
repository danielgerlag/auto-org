using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Xunit;

namespace AutoOrg.Tests;

public sealed class TaintAnalysisTests
{
    [Fact]
    public void DirectOneHop_RestrictedReadAndExternalEmit_ReportsAorg003()
    {
        const string src = """
            org DirectLeak
              msg OutMsg(text: Str)
              memory Vault: kv Restricted
              group VaultRead { Vault: read }
              role Admin sla 1h timeout expire

              agent ReaderAgent {
                model "fast" turns 2
                memory VaultRead
                receives OutMsg
                emits OutMsg -> External
                escalates Admin
                "Read and emit."
              }

              policy Controls {
                deny classification(Restricted) ~> external
              }
            """;

        var diags = StaticAnalyzer.Analyze(AorgParser.Parse(src));
        var err = Assert.Single(diags, d => d.Code == "AORG003");
        Assert.Equal("ERROR", err.Severity);
        Assert.Contains("ReaderAgent", err.Message);
        Assert.Contains("Restricted", err.Message);
        Assert.Contains("Vault", err.Message);
    }

    [Fact]
    public void TwoHop_AgentToAgentRelay_ReportsAorg003WithWitnessPath()
    {
        const string src = """
            org TwoHopLeak
              msg RelayMsg(text: Str)
              msg OutMsg(text: Str)
              memory Vault: semantic Restricted
              group VaultRead { Vault: read }
              role Admin sla 1h timeout expire

              agent Reader {
                model "fast" turns 2
                memory VaultRead
                receives RelayMsg
                emits RelayMsg -> Exfil
                escalates Admin
                "Forward."
              }

              agent Exfil {
                model "fast" turns 2
                receives RelayMsg
                emits OutMsg -> External
                escalates Admin
                "Emit."
              }

              policy Controls {
                deny classification(Restricted) ~> external
              }
            """;

        var diags = StaticAnalyzer.Analyze(AorgParser.Parse(src));
        var err = Assert.Single(diags, d => d.Code == "AORG003");
        Assert.Equal("ERROR", err.Severity);
        Assert.Contains("Reader", err.Message);
        Assert.Contains("Vault", err.Message);
        Assert.Contains("emits 'RelayMsg'", err.Message);
        Assert.Contains("Exfil", err.Message);
        Assert.Contains("External", err.Message);
    }

    [Fact]
    public void ThreeHop_WithCycle_TerminatesAndReportsShortestWitnessPath()
    {
        const string src = """
            org ThreeHopCycleLeak
              msg HopMsg(text: Str)
              msg OutMsg(text: Str)
              memory Vault: kv Restricted
              group VaultRead { Vault: read }
              role Admin sla 1h timeout expire

              agent AgentA {
                model "fast" turns 2
                memory VaultRead
                receives HopMsg
                emits HopMsg -> AgentB
                escalates Admin
                "A"
              }

              agent AgentB {
                model "fast" turns 2
                receives HopMsg
                emits HopMsg -> AgentA | AgentC
                escalates Admin
                "B"
              }

              agent AgentC {
                model "fast" turns 2
                receives HopMsg
                emits OutMsg -> External
                escalates Admin
                "C"
              }

              policy Controls {
                deny classification(Restricted) ~> external
              }
            """;

        var diags = StaticAnalyzer.Analyze(AorgParser.Parse(src));
        var err = Assert.Single(diags, d => d.Code == "AORG003");
        Assert.Equal("ERROR", err.Severity);
        Assert.Contains("Agent 'AgentA'", err.Message);
        Assert.Contains("Agent 'AgentB'", err.Message);
        Assert.Contains("Agent 'AgentC'", err.Message);
        Assert.EndsWith("-> External.", err.Message);
    }

    [Theory]
    [InlineData("read | write", "")]
    [InlineData("read | write", "(write)")]
    public void SharedWritableMemoryCovertChannel_ReportsAorg003WithWitnessPath(string groupGrant, string writerAttenuation)
    {
        var src = $$"""
            org CovertMemoryLeak
              msg OutMsg(text: Str)
              memory Vault: kv Restricted
              memory Scratch: kv Internal
              group VaultRead { Vault: read }
              group SharedScratch { Scratch: {{groupGrant}} }
              role Admin sla 1h timeout expire

              agent WriterAgent {
                model "fast" turns 2
                memory VaultRead, SharedScratch{{writerAttenuation}}
                receives OutMsg
                escalates Admin
                "Copy vault into Scratch."
              }

              agent ReaderExfil {
                model "fast" turns 2
                memory SharedScratch(read)
                receives OutMsg
                emits OutMsg -> External
                escalates Admin
                "Read Scratch and emit."
              }

              policy Controls {
                deny classification(Restricted) ~> external
              }
            """;

        var diags = StaticAnalyzer.Analyze(AorgParser.Parse(src));
        var err = Assert.Single(diags, d => d.Code == "AORG003");
        Assert.Equal("ERROR", err.Severity);
        Assert.Contains("WriterAgent", err.Message);
        Assert.Contains("via shared memory 'Scratch'", err.Message);
        Assert.Contains("ReaderExfil", err.Message);
        Assert.Contains("External", err.Message);
    }

    [Theory]
    [InlineData("read | append", "")]
    [InlineData("read | write", "(append)")]
    public async Task AppendOnlyGrant_DoesNotPropagateTaintOrExposeMutationTools(string groupGrant, string writerAttenuation)
    {
        var src = $$"""
            org AppendOnlyNoAgentMutation
              msg OutMsg(text: Str)
              memory Vault: kv Restricted
              memory Scratch: kv Internal
              group VaultRead { Vault: read }
              group SharedScratch { Scratch: {{groupGrant}} }
              group WriterGroup { Scratch: read | write }
              role Admin sla 1h timeout expire

              agent AppendOnlyAgent {
                model "fast" turns 2
                memory VaultRead, SharedScratch{{writerAttenuation}}
                receives OutMsg
                escalates Admin
                "Has append-only binding on Scratch; runtime exposes no mutation tool."
              }

              agent EffectiveWriterAgent {
                model "fast" turns 2
                memory WriterGroup(write)
                receives OutMsg
                escalates Admin
                "Control agent with effective write access."
              }

              agent ReaderExfil {
                model "fast" turns 2
                memory SharedScratch(read)
                receives OutMsg
                emits OutMsg -> External
                escalates Admin
                "Reads Scratch and emits externally."
              }

              policy Controls {
                deny classification(Restricted) ~> external
              }
            """;

        var spec = AorgParser.Parse(src);
        var diags = StaticAnalyzer.Analyze(spec);
        Assert.DoesNotContain(diags, d => d.Code == "AORG003");

        // Verify runtime MemoryTools parity: append-only agent receives NO mutation tool for Scratch,
        // while effective write access DOES expose write_memory_Scratch.
        var bundle = OrgBundle.Build(spec, src, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        var tiers = new Dictionary<string, ModelTierBinding> { ["fast"] = new("gpt-5.4-mini") };
        var cfg = new OrgRuntimeConfig(tiers, new Dictionary<string, DecisionTierBinding>());
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [], new AutoRespondRoleTaskHandler());

        var appendOnlyTools = engine.GetAgentCapabilityToolNames("AppendOnlyAgent");
        Assert.DoesNotContain("write_memory_Scratch", appendOnlyTools);
        Assert.DoesNotContain("propose_memory_Scratch", appendOnlyTools);
        Assert.DoesNotContain(appendOnlyTools, t => t.Contains("Scratch", StringComparison.Ordinal) && t.Contains("append", StringComparison.OrdinalIgnoreCase));

        var effectiveWriterTools = engine.GetAgentCapabilityToolNames("EffectiveWriterAgent");
        Assert.Contains("write_memory_Scratch", effectiveWriterTools);
    }

    [Fact]
    public void MixedMultiHop_EmitThenSharedMemory_ReportsFullWitnessPath()
    {
        const string src = """
            org MixedChainLeak
              msg InternalNote(text: Str)
              msg PublicReply(text: Str)
              memory Vault: kv Restricted
              memory Scratch: kv Internal
              group VaultRead { Vault: read }
              group ScratchRW { Scratch: read | write }
              role Admin sla 1h timeout expire

              agent SourceAgent {
                model "fast" turns 2
                memory VaultRead
                receives InternalNote
                emits InternalNote -> RelayAgent
                escalates Admin
                "Source"
              }

              agent RelayAgent {
                model "fast" turns 2
                memory ScratchRW(write)
                receives InternalNote
                escalates Admin
                "Relay writes Scratch"
              }

              agent SinkAgent {
                model "fast" turns 2
                memory ScratchRW(read)
                receives InternalNote
                emits PublicReply -> External
                escalates Admin
                "Sink reads Scratch and emits"
              }

              policy Controls {
                deny classification(Restricted) ~> external
              }
            """;

        var diags = StaticAnalyzer.Analyze(AorgParser.Parse(src));
        var err = Assert.Single(diags, d => d.Code == "AORG003");
        Assert.Contains("Agent 'SourceAgent'", err.Message);
        Assert.Contains("emits 'InternalNote'", err.Message);
        Assert.Contains("Agent 'RelayAgent'", err.Message);
        Assert.Contains("via shared memory 'Scratch'", err.Message);
        Assert.Contains("Agent 'SinkAgent'", err.Message);
    }

    [Fact]
    public void AttenuatedReadOnlyGrant_DoesNotTaintSharedMemory()
    {
        const string src = """
            org SafeAttenuation
              msg OutMsg(text: Str)
              memory Vault: kv Restricted
              memory OpsSharedStore: kv Internal
              group VaultRead { Vault: read }
              group OpsShared { OpsSharedStore: read | write }
              role Admin sla 1h timeout expire

              agent SecurityAgent {
                model "fast" turns 2
                memory OpsShared(read), VaultRead
                receives OutMsg
                escalates Admin
                "Can read OpsSharedStore but cannot write it."
              }

              agent PublicResponder {
                model "fast" turns 2
                memory OpsShared
                receives OutMsg
                emits OutMsg -> External
                escalates Admin
                "Reads OpsSharedStore and emits externally."
              }

              policy Controls {
                deny classification(Restricted) ~> external
              }
            """;

        var diags = StaticAnalyzer.Analyze(AorgParser.Parse(src));
        Assert.DoesNotContain(diags, d => d.Code == "AORG003");
    }

    [Fact]
    public void AttenuatedWriteOnlyReader_DoesNotReceiveTaintFromSharedMemory()
    {
        const string src = """
            org WriteOnlyOtherAgent
              msg OutMsg(text: Str)
              memory Vault: kv Restricted
              memory Scratch: kv Internal
              group VaultRead { Vault: read }
              group ScratchRW { Scratch: read | write }
              role Admin sla 1h timeout expire

              agent SecretWriter {
                model "fast" turns 2
                memory VaultRead, ScratchRW(write)
                receives OutMsg
                escalates Admin
                "Writes Scratch."
              }

              agent BlindExternalAgent {
                model "fast" turns 2
                memory ScratchRW(write)
                receives OutMsg
                emits OutMsg -> External
                escalates Admin
                "Cannot read Scratch."
              }

              policy Controls {
                deny classification(Restricted) ~> external
              }
            """;

        var diags = StaticAnalyzer.Analyze(AorgParser.Parse(src));
        Assert.DoesNotContain(diags, d => d.Code == "AORG003");
    }

    [Fact]
    public void QuarantinedProposeGrant_DoesNotCreateCovertChannel()
    {
        const string src = """
            org QuarantineProposeSafe
              msg OutMsg(text: Str)
              memory Vault: kv Restricted
              memory IncidentKnowledge: semantic Internal
              group VaultRead { Vault: read }
              group OpsKnowledge { IncidentKnowledge: read | propose }
              role Admin sla 1h timeout expire

              agent SecurityAgent {
                model "fast" turns 2
                memory VaultRead, OpsKnowledge
                receives OutMsg
                escalates Admin
                "Can only propose to quarantine, never write canonical."
              }

              agent PublicAgent {
                model "fast" turns 2
                memory OpsKnowledge(read)
                receives OutMsg
                emits OutMsg -> External
                escalates Admin
                "Reads canonical IncidentKnowledge only."
              }

              policy Controls {
                deny classification(Restricted) ~> external
              }
            """;

        var diags = StaticAnalyzer.Analyze(AorgParser.Parse(src));
        Assert.DoesNotContain(diags, d => d.Code == "AORG003");
    }

    [Fact]
    public void ExternalIrreversibleTool_OnDirectOrTransitiveTaintedAgent_ReportsAorg003()
    {
        const string src = """
            org ExternalToolExfil
              msg HopMsg(text: Str)
              irreversible tool WebhookApi { post(body: Str) -> Str }
              memory Vault: kv Restricted
              group VaultRead { Vault: read }
              role Admin sla 1h timeout expire

              agent DirectReader {
                model "fast" turns 2
                memory VaultRead
                tools WebhookApi
                receives HopMsg
                emits HopMsg -> RelayAgent
                escalates Admin
                "Direct external tool."
              }

              agent RelayAgent {
                model "fast" turns 2
                tools WebhookApi
                receives HopMsg
                escalates Admin
                "Transitive external tool."
              }

              policy Controls {
                deny classification(Restricted) ~> external
              }
            """;

        var diags = StaticAnalyzer.Analyze(AorgParser.Parse(src));
        var taintErrors = diags.Where(d => d.Code == "AORG003").ToList();
        Assert.Equal(2, taintErrors.Count);
        Assert.Contains(taintErrors, d => d.Message.Contains("DirectReader") && d.Message.Contains("WebhookApi"));
        Assert.Contains(taintErrors, d => d.Message.Contains("DirectReader") && d.Message.Contains("RelayAgent") && d.Message.Contains("tool 'WebhookApi'"));
    }

    [Fact]
    public void PureReadOnlyAndSandboxedTools_OnTaintedAgent_DoNotTriggerAorg003()
    {
        const string src = """
            org SafeToolsOnTaintedAgent
              msg Note(text: Str)
              pure tool MathTool { add(a: Int, b: Int) -> Int }
              readonly tool LookupTool { search(q: Str) -> Str }
              sandboxed tool WorkspaceTool { write_file(path: Str, content: Str) -> Str }
              memory Vault: kv Restricted
              group VaultRead { Vault: read }
              role Admin sla 1h timeout expire

              agent AnalystAgent {
                model "fast" turns 2
                memory VaultRead
                tools MathTool, LookupTool, WorkspaceTool
                receives Note
                escalates Admin
                "Uses non-external tools only."
              }

              policy Controls {
                deny classification(Restricted) ~> external
              }
            """;

        var diags = StaticAnalyzer.Analyze(AorgParser.Parse(src));
        Assert.DoesNotContain(diags, d => d.Code == "AORG003");
    }

    [Fact]
    public void DeterministicActorDeclassificationGate_StopsTaintPropagation()
    {
        const string src = """
            org ActorDeclassificationGate
              msg RawFinding(id: Id, detail: Str)
              msg SanitizedBrief(id: Id, summary: Str)
              msg PublicReport(id: Id, summary: Str)
              memory Vault: semantic Restricted
              group VaultRead { Vault: read }
              role Admin sla 1h timeout expire

              agent SecurityAgent {
                model "fast" turns 2
                memory VaultRead
                receives RawFinding
                emits RawFinding -> RedactionGateActor
                escalates Admin
                "Reads Restricted vault and emits only to deterministic actor."
              }

              actor RedactionGateActor[id: Id] {
                on f: RawFinding from SecurityAgent {
                  emit PublicReport(id, "redacted") -> External
                  emit SanitizedBrief(id, "redacted") -> PublicWriterAgent
                }
              }

              agent PublicWriterAgent {
                model "fast" turns 2
                receives SanitizedBrief
                emits PublicReport -> External
                escalates Admin
                "Receives only actor-declassified input."
              }

              policy Controls {
                deny classification(Restricted) ~> external
              }
            """;

        var diags = StaticAnalyzer.Analyze(AorgParser.Parse(src));
        Assert.DoesNotContain(diags, d => d.Severity == "ERROR");
    }

    [Fact]
    public void AgentEmitRoute_RespectsRecipientReceiveAcl()
    {
        static string BuildSpec(string publicReceives) => $$"""
            org ReceiveAclBlocksTaint
              msg RelayMsg(text: Str)
              msg PublicInput(text: Str)
              msg OutMsg(text: Str)
              memory Vault: kv Restricted
              group VaultRead { Vault: read }
              role Admin sla 1h timeout expire

              agent Reader {
                model "fast" turns 2
                memory VaultRead
                receives PublicInput
                emits RelayMsg -> Public
                escalates Admin
                "Attempts to emit RelayMsg to Public."
              }

              agent Public {
                model "fast" turns 2
                receives {{publicReceives}}
                emits OutMsg -> External
                escalates Admin
                "Only accepts messages listed in its receive ACL."
              }

              policy Controls {
                deny classification(Restricted) ~> external
              }
            """;

        var rejectedDiags = StaticAnalyzer.Analyze(AorgParser.Parse(BuildSpec("PublicInput")));
        Assert.DoesNotContain(rejectedDiags, d => d.Code == "AORG003");

        var acceptedDiags = StaticAnalyzer.Analyze(AorgParser.Parse(BuildSpec("PublicInput, RelayMsg")));
        var err = Assert.Single(acceptedDiags, d => d.Code == "AORG003");
        Assert.Contains("Reader", err.Message);
        Assert.Contains("emits 'RelayMsg'", err.Message);
        Assert.Contains("Public", err.Message);
    }

    [Theory]
    [InlineData("examples/MemoryCompartments/memory-demo.aorg")]
    [InlineData("examples/learning-curve/06-multi-agent-decisions.aorg")]
    [InlineData("examples/MiniSoftwareFactory/factory.aorg")]
    [InlineData("examples/MicroSaaSCompany/company.live.aorg")]
    public void ExistingExamplesWithTaintPolicies_PassStaticAnalysisCleanly(string relativePath)
    {
        var fullPath = Path.Combine(FindRepoRoot(), relativePath);
        var spec = AorgParser.ParseFile(fullPath);
        var diags = StaticAnalyzer.Analyze(spec);
        Assert.DoesNotContain(diags, d => d.Severity == "ERROR");
    }

    [Fact]
    public void MemoryCompartments_UnattenuatedSharedWritePlusExternalEmit_CaughtByTransitiveTaint()
    {
        var fullPath = Path.Combine(FindRepoRoot(), "examples/MemoryCompartments/memory-demo.aorg");
        var src = File.ReadAllText(fullPath)
            .Replace("memory OpsShared(read), SecurityCompartment", "memory OpsShared, SecurityCompartment")
            .Replace("emits TriageReport -> IncidentGateActor", "emits TriageReport -> External");

        var diags = StaticAnalyzer.Analyze(AorgParser.Parse(src));
        var err = Assert.Single(diags, d => d.Code == "AORG003");
        Assert.Contains("SecurityAgent", err.Message);
        Assert.Contains("ServiceCatalog", err.Message);
        Assert.Contains("TriageAgent", err.Message);
        Assert.Contains("External", err.Message);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "examples", "MemoryCompartments", "memory-demo.aorg")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing examples/.");
    }
}
