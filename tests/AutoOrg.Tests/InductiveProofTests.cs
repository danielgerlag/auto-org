using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Verify.Induction;
using Xunit;

namespace AutoOrg.Tests;

public sealed class ExternalZ3TheoryAttribute : TheoryAttribute
{
    public ExternalZ3TheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("AUTOORG_RUN_Z3") != "1")
            Skip = "External Z3 checks require AUTOORG_RUN_Z3=1 and an SMT solver (z3/cvc5 on PATH or Python z3-solver).";
    }
}

public sealed class AletheFactAttribute : FactAttribute
{
    public AletheFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AUTOORG_RUN_ALETHE") != "1")
            Skip = "Set AUTOORG_RUN_ALETHE=1 with cvc5 and carcara on PATH.";
    }
}

/// <summary>
/// Unbounded inductive proofs (`aorg prove`): per-key actor invariants, CTIs + solver-checked strengthening,
/// symbolic BMC for real bugs, reentrancy, and assume/guarantee message contracts.
/// </summary>
public sealed class InductiveProofTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AutoOrg.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate AutoOrg.slnx");
    }

    private static InductionReport Prove(string source, InductionOptions? options = null)
        => InductiveInvariantProver.Prove(AorgParser.Parse(source), options);

    private static InductionObligation Single(InductionReport r, string subject)
        => Assert.Single(r.Obligations, o => o.Subject == subject);

    // Payment gate parameterised by the auto-pay threshold. The invariant demands approval above $50.
    private static string PayDesk(int autoPayLimit) => $$"""
        org PayDesk version "1.0.0" {
          msg Pay(id: Id, amount: Int)
          role_task ApprovePay(id: Id) { prompt: "Approve?" response { approved: Bool } authorizes when approved }
          role Manager { sla: 4h on_timeout -> expire }
          actor Gate keyed_by(id: Id) {
            state { paid: Bool = false amount: Int = 0 pending: Int = 0 approvals: Set<Role> = {} }
            on p: Pay from Customer {
              require !paid
              if p.amount <= {{autoPayLimit}} {
                paid = true
                amount = p.amount
              } else {
                pending = p.amount
                assign ApprovePay(id) -> {Manager} on_hash id
              }
            }
            on a: ApprovePay from Manager {
              require !paid && pending > 0 && a.approved
              approvals += a.role
              paid = true
              amount = pending
            }
          }
          verify V {
            world_emit Customer : Pay -> Gate
            invariant ApprovalAbove50: always forall g in Gate: (g.paid && g.amount > 50) implies (Manager in g.approvals)
          }
        }
        """;

    [ExternalZ3Fact]
    public void KeyedActorInvariant_IsProvenInductively_ForAllKeysAndPayloads()
    {
        var report = Prove(PayDesk(50));
        Assert.True(report.Passed, string.Join("\n", report.Obligations.Select(o => $"{o.Subject}: {o.Status} {o.Detail}")));
        var ob = Single(report, "Gate.ApprovalAbove50");
        Assert.Equal(InductionStatus.Proved, ob.Status);
        Assert.Null(ob.SuggestedLemmas);
    }

    [ExternalZ3Fact]
    public void SyntheticEscalationInvariant_IsReportedAsUnsupported()
    {
        var src = PayDesk(50).Replace("g.paid && g.amount > 50", "g.escalated && g.amount > 50");
        var ob = Single(Prove(src), "Gate.ApprovalAbove50");
        Assert.Equal(InductionStatus.Unsupported, ob.Status);
        Assert.Contains("bounded model checking", ob.Detail);
    }

    [ExternalZ3Fact]
    public void RealBug_IsFoundWithoutAnyBounds_AsAReachableTrace()
    {
        // Auto-pays up to $100 while the invariant requires approval above $50; the verify block has no `bounds`.
        var report = Prove(PayDesk(100));
        Assert.False(report.Passed);
        var ob = Single(report, "Gate.ApprovalAbove50");
        Assert.Equal(InductionStatus.Violated, ob.Status);
        var step = Assert.Single(ob.Trace!);
        var amount = decimal.Parse(step.Message.Single(b => b.Name == "p.amount").Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(amount, 50.000000001m, 100m);
        Assert.Contains(step.StateAfter, b => b.Name == "paid" && b.Value == "true");
    }

    private const string Machine = """
        org Phases version "1.0.0" {
          msg Go(id: Id)
          msg Fire(id: Id)
          msg Disarm(id: Id)
          actor Machine keyed_by(id: Id) {
            state { armed: Bool = false fired: Bool = false locked: Bool = false }
            on g: Go from Ext { require !armed  armed = true }
            on g: Fire from Ext { require armed && !fired  fired = true  locked = true }
            on g: Disarm from Ext { require !locked  armed = false }
          }
          verify V {
            invariant FiredOnlyWhenArmed: always forall m in Machine: m.fired implies m.armed
            __LEMMA__
          }
        }
        """;

    [ExternalZ3Fact]
    public void TrueButNonInductiveInvariant_YieldsCti_AndIsProvenAfterStrengthening()
    {
        var report = Prove(Machine.Replace("__LEMMA__", ""));
        var ob = Single(report, "Machine.FiredOnlyWhenArmed");
        Assert.Equal(InductionStatus.ProvedWithLemmas, ob.Status);

        // CTI: an invariant-satisfying pre-state (fired && armed && !locked) that Disarm breaks.
        Assert.NotNull(ob.Cti);
        Assert.Contains("Disarm", ob.Cti!.Handler);
        Assert.Contains(ob.Cti.PreState, b => b.Name == "locked" && b.Value == "false");
        Assert.Contains(ob.Cti.PostState, b => b.Name == "armed" && b.Value == "false");

        var lemma = Assert.Single(ob.SuggestedLemmas!);
        Assert.Equal("forall m in Machine: m.fired implies m.locked", lemma);

        // Adding the suggested lemma makes the invariant set inductive as stated.
        var strengthened = Prove(Machine.Replace("__LEMMA__", $"invariant Lemma: always {lemma}"), new InductionOptions { Strengthen = false });
        Assert.True(strengthened.Passed);
        Assert.All(strengthened.Obligations, o => Assert.Equal(InductionStatus.Proved, o.Status));

        // Without strengthening the same CTI is reported as not inductive (and not a reachable bug).
        var raw = Prove(Machine.Replace("__LEMMA__", ""), new InductionOptions { Strengthen = false });
        Assert.Equal(InductionStatus.NotInductive, Single(raw, "Machine.FiredOnlyWhenArmed").Status);
    }

    private const string BooleanTriples = """
        org Triples version "1.0.0" {
          msg Load(id: Id, x: Bool, y: Bool, z: Bool, extra: Bool)
          msg Check(id: Id)
          actor Register keyed_by(id: Id) {
            state { a: Bool = true b: Bool = false c: Bool = false noise: Bool = false failed: Bool = false }
            on m: Load from Ext {
              require !(m.x && m.y && m.z)
              a = m.x b = m.y c = m.z noise = m.extra
            }
            on m: Check from Ext { require a && b && c failed = true }
          }
          verify V { invariant Safe: always forall r in Register: !r.failed }
        }
        """;

    [SmtSolverFact]
    public void ClauseLearning_GeneralizesBeyondPairwiseTemplates_AndReplaysDirectly()
    {
        // Every valuation of every pair of a, b, c is reachable. No literal or binary implication suffices.
        Assert.Equal(InductionStatus.NotInductive, Single(Prove(BooleanTriples), "Register.Safe").Status);
        var report = Prove(BooleanTriples, new() { MaxBlockingQueries = 256 });
        var ob = Single(report, "Register.Safe");
        Assert.Equal(InductionStatus.ProvedWithLemmas, ob.Status);
        Assert.NotNull(ob.Cti);
        var clause = Assert.Single(ob.SuggestedLemmas!);
        Assert.Equal("forall r in Register: !r.a || !r.b || !r.c", clause);
        var direct = BooleanTriples.Replace("invariant Safe:", $"invariant Block: always {clause} invariant Safe:");
        Assert.All(Prove(direct, new() { Strengthen = false }).Obligations, o => Assert.Equal(InductionStatus.Proved, o.Status));

        var outside = BooleanTriples.Replace("msg Check(id: Id)", "msg Check(id: Id, tags: List<Str>)");
        var unvalidated = Single(Prove(outside, new() { MaxBlockingQueries = 256 }), "Register.Safe");
        Assert.Equal(InductionStatus.ProvedWithLemmas, unvalidated.Status);
        Assert.False(unvalidated.FuzzValidated);
    }

    [SmtSolverFact]
    public void ClauseLearning_BlocksPredecessors_ButNeverBlocksTheInitialState()
    {
        // 000 can reach 111, so simply excluding the first CTI cannot prove safety.
        const string chain = """
            org Chain version "1.0.0" {
              msg Load(id: Id, x: Bool, y: Bool, z: Bool)
              msg Check(id: Id)
              actor Register keyed_by(id: Id) {
                state { a: Bool = true b: Bool = false c: Bool = false failed: Bool = false }
                on m: Load from Ext {
                  require m.x || m.y || m.z
                  require !(m.x && m.y && m.z)
                  a = m.x b = m.y c = m.z
                }
                on m: Check from Ext {
                  if a && b && c { failed = true }
                  if !a && !b && !c { a = true b = true c = true }
                }
              }
              verify V { invariant Safe: always forall r in Register: !r.failed }
            }
            """;
        var ob = Single(Prove(chain, new() { MaxBlockingQueries = 256 }), "Register.Safe");
        Assert.Equal(InductionStatus.ProvedWithLemmas, ob.Status);
        Assert.Equal(2, ob.SuggestedLemmas!.Count);
        Assert.Contains("forall r in Register: r.a || r.b || r.c", ob.SuggestedLemmas);

        var reachable = chain.Replace("a: Bool = true", "a: Bool = false");
        var violation = Single(Prove(reachable, new() { MaxBlockingQueries = 256, BmcDepth = 2 }), "Register.Safe");
        Assert.Equal(InductionStatus.Violated, violation.Status);
        Assert.Equal(2, violation.Trace!.Count);
        Assert.Null(violation.SuggestedLemmas);
    }

    [SmtSolverFact]
    public void ClauseLearning_DiscardsPartialSearch_AndSkipsMixedState()
    {
        var baseline = Prove(BooleanTriples, new() { MaxCandidates = 0 });
        // The cube is generalized but the final predecessor check hasn't run yet.
        var limited = Prove(BooleanTriples, new() { MaxCandidates = 0, MaxBlockingQueries = 12 });
        Assert.Equal(InductionStatus.NotInductive, Single(limited, "Register.Safe").Status);
        Assert.Equal(baseline.SolverQueries + 12, limited.SolverQueries);
        Assert.Contains(limited.Notes, n => n.Contains("budget exhausted"));

        var mixed = BooleanTriples.Replace("state {", "state { count: Int = 0");
        var skipped = Prove(mixed, new() { MaxBlockingQueries = 256 });
        Assert.Equal(InductionStatus.NotInductive, Single(skipped, "Register.Safe").Status);
        Assert.Contains(skipped.Notes, n => n.Contains("Boolean state fields"));
    }

    [SmtSolverFact]
    public async Task ClauseLearning_CliOptIn_DoesNotOverrideDirectProofModes()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var spec = Path.Combine(temp.FullName, "triples.aorg");
            File.WriteAllText(spec, BooleanTriples);
            Task<int> Run(params string[] flags) =>
                AorgCliRunner.RunAsync(["prove", spec, "--learn-clauses", .. flags], TextWriter.Null, TextWriter.Null);
            Assert.Equal(0, await Run());
            Assert.Equal(1, await Run("--no-strengthen"));
            var dir = Path.Combine(temp.FullName, "proof");
            Assert.Equal(1, await Run("--emit-smt", dir));
            Assert.Equal(1, await Run("--emit-smt", dir, "--sat-witness"));
            Assert.False(Directory.Exists(dir));
            File.WriteAllText(spec, BooleanTriples.Replace("invariant Safe:",
                "invariant Block: always forall r in Register: !r.a || !r.b || !r.c invariant Safe:"));
            Assert.Equal(0, await Run("--emit-smt", dir, "--sat-witness"));
            Assert.Equal(0, await Run("--check-smt", dir, "--sat-witness"));
        }
        finally { temp.Delete(true); }
    }

    [ExternalZ3Fact]
    public void ExternalLemmaProposals_AreSolverChecked_NeverTrusted()
    {
        var proposals = new[] { "not valid ((", "!m.fired", "m.fired implies (m.locked && Typo == Typo)", "m.fired implies m.locked" };
        var report = Prove(Machine.Replace("__LEMMA__", ""), new InductionOptions
        {
            MaxCandidates = 0, // only the proposer's candidates
            CandidateProposer = req =>
            {
                Assert.Equal("Machine", req.Actor);
                Assert.Equal("m", req.QuantVar);
                Assert.NotNull(req.Cti);
                return proposals;
            }
        });
        var ob = Single(report, "Machine.FiredOnlyWhenArmed");
        Assert.Equal(InductionStatus.ProvedWithLemmas, ob.Status);
        Assert.Equal(["forall m in Machine: m.fired implies m.locked"], ob.SuggestedLemmas);
        Assert.Contains(report.Notes, n => n.Contains("not valid", StringComparison.Ordinal));
        Assert.Contains(report.Notes, n => n.Contains("AORG030") && n.Contains("Typo"));
    }

    private const string Reentrant = """
        org Reent version "1.0.0" {
          msg Ask(id: Id, amount: Int)
          extern fn quote(x: Int) -> Int ensures result >= 0
          __RE__ actor Q keyed_by(id: Id) {
            state { total: Int = 0 count: Int = 0 }
            on a: Ask from Ext {
              count = count + 1
              let q = extern quote(a.amount)
              total = total + 1
            }
          }
          verify V { invariant InSync: always forall x in Q: x.total == x.count }
        }
        """;

    [ExternalZ3Fact]
    public void ReentrantSuspension_IsRebasedSoundly_LostUpdateIsNotProven()
    {
        Assert.Equal(InductionStatus.Proved, Single(Prove(Reentrant.Replace("__RE__", "")), "Q.InSync").Status);

        var ob = Single(Prove(Reentrant.Replace("__RE__", "reentrant")), "Q.InSync");
        Assert.Equal(InductionStatus.NotInductive, ob.Status);
        Assert.Contains(ob.Cti!.Effects, b => b.Name.StartsWith("resumed-on", StringComparison.Ordinal));
    }

    private const string Shop = """
        org Shop version "1.0.0" {
          msg Req(id: Id, total: Int)
          msg Order(id: Id, total: Int)
          actor Intake keyed_by(id: Id) {
            state { sent: Bool = false }
            on r: Req from Customer {
              require !sent
              __REQ__
              sent = true
              emit Order(r.id, r.total) -> Billing
            }
          }
          actor Billing keyed_by(id: Id) {
            state { billed: Bool = false amount: Int = 0 }
            on o: Order from Intake {
              require !billed
              billed = true
              amount = o.total
            }
          }
          domain Front {
            actors: [Intake]
            exports: [Order]
            guarantee PositiveTotal: forall m in Order: __GUAR__
          }
          domain Back {
            actors: [Billing]
            imports: [Order]
            assume NeedPositive: forall m in Order: m.total > 0
          }
          verify V {
            invariant BilledPositive: always forall b in Billing: b.billed implies b.amount > 0
          }
        }
        """;

    [SmtSolverFact]
    public void Artifacts_ReplayEveryObligation_AndRequireConsistentAssumptionPremises()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var spec = AorgParser.Parse(Shop.Replace("__REQ__", "require r.total > 0").Replace("__GUAR__", "m.total > 0"));
            var dir = Path.Combine(temp.FullName, "proof");
            Assert.True(SmtProofArtifacts.Export(spec, dir, 30_000).Passed);
            Assert.True(SmtProofArtifacts.Check(spec, dir, 30_000).Passed);
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json")));
            var queries = manifest.RootElement.GetProperty("queries").EnumerateArray().ToArray();
            Assert.Equal(["Billing.BilledPositive", "Front.PositiveTotal", "Back.NeedPositive"],
                queries.Chunk(2).Select(pair => pair[0].GetProperty("subjects")[0].GetString()));
            foreach (var pair in queries.Chunk(2))
                Assert.Equal(["sat", "unsat"], pair.Select(q => q.GetProperty("expected").GetString()));

            // Unreachable emit: the guarantee holds, but its contradictory premise would entail anything.
            var vacuous = AorgParser.Parse(Shop.Replace("__REQ__", "require false").Replace("__GUAR__", "m.total != m.total"));
            var rejected = Path.Combine(temp.FullName, "vacuous");
            var ex = Assert.Throws<SmtSolverException>(() => SmtProofArtifacts.Export(vacuous, rejected, 30_000));
            Assert.Contains("expected sat, got 'unsat'", ex.Message);
            Assert.False(Directory.Exists(rejected));
        }
        finally { temp.Delete(true); }
    }

    private const string Latch = """
        org Latch version "1.0.0" {
          msg Close(id: Id, locked: Bool)
          actor Gate keyed_by(id: Id) {
            state { closed: Bool = true }
            on m: Close from Client { require m.locked closed = m.locked }
          }
          verify V {
            world_emit Client : Close -> Gate
            invariant Safe: always forall g in Gate: g.closed
          }
        }
        """;

    [SmtSolverFact]
    public async Task ArtifactCli_RejectsWrongDefinition_MissingChecks_AndRehashedSubstitutions()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var spec = Path.Combine(temp.FullName, "gate.aorg");
            var dir = Path.Combine(temp.FullName, "proof");
            var stderr = new StringWriter();
            Task<int> Run(params string[] flags) =>
                AorgCliRunner.RunAsync(["prove", spec, .. flags, "--json"], TextWriter.Null, stderr);
            File.WriteAllText(spec, Latch);
            Assert.Equal(1, await Run("--emit-smt"));
            Assert.Equal(1, await Run("--emit-smt", dir, "--check-smt", dir));
            Assert.Equal(1, await Run("--emit-smt", dir, "--propose-cmd", "unused"));
            Assert.Equal(1, await AorgCliRunner.RunAsync(["verify", spec, "--check-smt", dir], TextWriter.Null, stderr));
            Assert.Equal(1, await Run("--check-smt", dir));
            Assert.Equal(0, await Run("--emit-smt", dir));
            Assert.Equal(1, await Run("--emit-smt", dir));
            Assert.Equal(0, await Run("--check-smt", dir));
            Assert.Contains("solver replay only", stderr.ToString());
            var stdout = new StringWriter();
            stderr.GetStringBuilder().Clear();
            Assert.Equal(0, await AorgCliRunner.RunAsync(
                ["verify", spec, "--backend", "induction", "--check-smt", dir, "--depth", "2"], stdout, stderr));
            Assert.Contains("[PROPERTY]", stdout.ToString());
            Assert.Contains("counterexample search depth=2", stdout.ToString());
            Assert.Contains("Declarations: V.Safe", stdout.ToString());
            Assert.Contains("[SMT] Checked", stderr.ToString());
            File.WriteAllText(spec, Latch.Replace("1.0.0", "1.0.1"));
            Assert.Equal(1, await Run("--check-smt", dir));
            File.WriteAllText(spec, Latch);
            var manifest = Path.Combine(dir, "manifest.json");
            var original = File.ReadAllText(manifest);
            File.WriteAllText(manifest, original.Replace("aorg-smt-v1", "aorg-smt-v99"));
            Assert.Equal(1, await Run("--check-smt", dir));
            File.WriteAllText(manifest, original.Replace("\"expected\": \"sat\"", "\"expected\": \"unsat\""));
            Assert.Equal(1, await Run("--check-smt", dir));
            File.WriteAllText(manifest, original);
            var sat = Path.Combine(dir, "0000-sat.smt2");
            var bytes = File.ReadAllBytes(sat);
            File.Delete(sat);
            Assert.Equal(1, await Run("--check-smt", dir));
            File.WriteAllText(sat, "(assert true)\n(check-sat)\n");
            File.WriteAllText(manifest, original.Replace(Hash(bytes), Hash(File.ReadAllBytes(sat))));
            Assert.Equal(1, await Run("--check-smt", dir));
            Assert.Contains("0000-sat.smt2", stderr.ToString());
        }
        finally { temp.Delete(true); }
    }

    private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    [SmtSolverFact]
    public async Task SatWitnessCli_RequiresExplicitMatchingModeAndSupportedPremises()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var spec = Path.Combine(temp.FullName, "gate.aorg");
            var dir = Path.Combine(temp.FullName, "proof");
            var stderr = new StringWriter();
            Task<int> Run(params string[] flags) =>
                AorgCliRunner.RunAsync(["prove", spec, .. flags, "--json"], TextWriter.Null, stderr);
            File.WriteAllText(spec, Latch);
            Assert.Equal(1, await Run("--sat-witness"));
            Assert.Equal(1, await AorgCliRunner.RunAsync(["verify", spec, "--sat-witness"], TextWriter.Null, stderr));
            Assert.Equal(0, await Run("--emit-smt", dir, "--sat-witness"));
            Assert.Equal(1, await Run("--check-smt", dir));
            stderr.GetStringBuilder().Clear();
            Assert.Equal(0, await AorgCliRunner.RunAsync(
                ["verify", spec, "--backend", "induction", "--check-smt", dir, "--sat-witness"], TextWriter.Null, stderr));
            Assert.Contains("independently checked SAT witnesses; UNSAT solver replay only", stderr.ToString());

            var replay = Path.Combine(temp.FullName, "replay");
            Assert.Equal(0, await Run("--emit-smt", replay));
            Assert.Equal(1, await Run("--check-smt", replay, "--sat-witness"));
            // Even an unused declaration of an unsupported sort must not be silently skipped.
            File.WriteAllText(spec, Latch.Replace("locked: Bool", "locked: Bool, n: Int"));
            var rejected = Path.Combine(temp.FullName, "unsupported");
            Assert.Equal(1, await Run("--emit-smt", rejected, "--sat-witness"));
            Assert.Contains("SAT witnesses support only", stderr.ToString());
            Assert.False(Directory.Exists(rejected));
        }
        finally { temp.Delete(true); }
    }

    [SmtSolverFact]
    public void SatWitness_ChecksCompleteInterpretationNotModelIdentityOrManifestHash()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var dir = Path.Combine(temp.FullName, "proof");
            var spec = AorgParser.Parse(Latch);
            Assert.True(SmtProofArtifacts.Export(spec, dir, 30_000, satWitness: true).Passed);
            InductionReport Check() => SmtProofArtifacts.Check(spec, dir, 30_000, satWitness: true);
            Assert.True(Check().Passed);
            var manifest = Path.Combine(dir, "manifest.json");
            var original = File.ReadAllText(manifest);
            var proof = Path.Combine(dir, "0000-sat.witness.json");
            var bytes = File.ReadAllBytes(proof);
            var model = JsonNode.Parse(bytes)!;
            var bools = model["booleans"]!.AsObject();
            var indicator = bools.Single(p => p.Key.StartsWith("h_Safe!")).Key;
            var closed = bools.Single(p => p.Key.StartsWith("pre.closed!")).Key;
            var key = model["atoms"]!.AsObject().Single(p => p.Key.StartsWith("key!")).Key;
            void Supply(string text)
            {
                File.WriteAllText(proof, text);
                File.WriteAllText(manifest, original.Replace(Hash(bytes), Hash(File.ReadAllBytes(proof))));
            }
            void Reject(Action<JsonNode> edit, string reason)
            {
                var copy = model.DeepClone();
                edit(copy);
                Supply(copy.ToJsonString());
                Assert.Contains(reason, Assert.Throws<InvalidDataException>(Check).Message);
            }

            // The key is unconstrained. An independently chosen model is valid, even if replay chose another.
            model["atoms"]![key] = 42;
            Supply(model.ToJsonString());
            Assert.True(Check().Passed);
            Reject(m => m["booleans"]![closed] = false, "does not satisfy assertion");
            Reject(m => m["booleans"]![indicator] = false, "does not satisfy assertion");
            Reject(m => m["atoms"]!.AsObject().Remove(key), "missing or invalid");
            Reject(m => m["booleans"]![indicator] = 1, "malformed");
            Reject(m => m["booleans"]!["extra"] = true, "unexpected");
            Reject(m => m["sha256"] = "stale", "mismatched");
            Reject(m => m["ir_sha256"] = "stale", "mismatched");
            Reject(m => m["file"] = "0002-sat.smt2", "mismatched");
            Supply(model.ToJsonString().Replace($"\"{indicator}\":true", $"\"{indicator}\":false,\"{indicator}\":true"));
            Assert.Contains("malformed", Assert.Throws<InvalidDataException>(Check).Message);
            File.Delete(proof);
            Assert.Throws<FileNotFoundException>(Check);
        }
        finally { temp.Delete(true); }
    }

    [SmtSolverFact]
    public void SatWitness_ChecksEveryActorAndUninterpretedEquality()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var dir = Path.Combine(temp.FullName, "proof");
            var spec = AorgParser.Parse("""
                org Guards version "1.0.0" {
                  msg Set(id: Id, x: Bool, y: Bool)
                  actor Pair keyed_by(id: Id) {
                    state { x: Bool = true y: Bool = false }
                    on m: Set from Client { require m.x || m.y x = m.x y = m.y }
                  }
                  actor Name keyed_by(id: Id) {
                    state { label: Str = "a" }
                    on m: Set from Client { if m.x { label = "a" } else { label = "b" } }
                  }
                  verify V {
                    invariant Nonempty: always forall p in Pair: p.x || p.y
                    invariant Known: always forall n in Name: n.label == "a" || n.label == "b"
                  }
                }
                """);
            Assert.True(SmtProofArtifacts.Export(spec, dir, 30_000, satWitness: true).Passed);
            Assert.True(SmtProofArtifacts.Check(spec, dir, 30_000, satWitness: true).Passed);
            var proof = Path.Combine(dir, "0002-sat.witness.json");
            var bytes = File.ReadAllBytes(proof);
            var model = JsonNode.Parse(bytes)!;
            model["atoms"]!["str!1"] = model["atoms"]!["str!0"]!.GetValue<int>();
            File.WriteAllText(proof, model.ToJsonString());
            var manifest = Path.Combine(dir, "manifest.json");
            File.WriteAllText(manifest, File.ReadAllText(manifest).Replace(Hash(bytes), Hash(File.ReadAllBytes(proof))));
            var ex = Assert.Throws<InvalidDataException>(() => SmtProofArtifacts.Check(spec, dir, 30_000, satWitness: true));
            Assert.Contains("0002-sat.smt2: SAT witness does not satisfy assertion", ex.Message);
        }
        finally { temp.Delete(true); }
    }

    [AletheFact]
    public void Alethe_WithSatWitness_RequiresBothKindsOfEvidence()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var dir = Path.Combine(temp.FullName, "proof");
            var spec = AorgParser.Parse(Latch);
            Assert.True(SmtProofArtifacts.Export(spec, dir, 30_000, alethe: true, satWitness: true).Passed);
            InductionReport Check() => SmtProofArtifacts.Check(spec, dir, 30_000, alethe: true, satWitness: true);
            Assert.True(Check().Passed);
            Assert.Throws<InvalidDataException>(() => SmtProofArtifacts.Check(spec, dir, 30_000, alethe: true));
            var witness = Path.Combine(dir, "0000-sat.witness.json");
            var bytes = File.ReadAllBytes(witness);
            File.Delete(witness);
            Assert.Throws<FileNotFoundException>(Check);
            File.WriteAllBytes(witness, bytes);
            File.Delete(Path.Combine(dir, "0001-unsat.alethe"));
            Assert.Throws<FileNotFoundException>(Check);
        }
        finally { temp.Delete(true); }
    }

    [SmtSolverFact]
    public void Artifacts_DoNotPublishUnsupportedOrEmptyProofs()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var dir = Path.Combine(temp.FullName, "proof");
            var unsupported = AorgParser.Parse(Latch.Replace("g.closed", "g.escalated"));
            Assert.False(SmtProofArtifacts.Export(unsupported, dir, 30_000).Passed);
            var needsLemma = AorgParser.Parse(Machine.Replace("__LEMMA__", ""));
            Assert.False(SmtProofArtifacts.Export(needsLemma, dir, 30_000).Passed);
            var empty = AorgParser.Parse(Latch.Replace("invariant Safe: always forall g in Gate: g.closed", ""));
            Assert.Throws<NotSupportedException>(() => SmtProofArtifacts.Export(empty, dir, 30_000));
            Assert.False(Directory.Exists(dir));
        }
        finally { temp.Delete(true); }
    }

    [AletheFact]
    public void Alethe_RequiresActualProofEvenWhenManifestHashMatches()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var dir = Path.Combine(temp.FullName, "proof");
            var spec = AorgParser.Parse(Latch);
            Assert.True(SmtProofArtifacts.Export(spec, dir, 30_000, alethe: true).Passed);
            Assert.True(SmtProofArtifacts.Check(spec, dir, 30_000, alethe: true).Passed);
            Assert.Throws<InvalidDataException>(() => SmtProofArtifacts.Check(spec, dir, 30_000));
            var proof = Path.Combine(dir, "0001-unsat.alethe");
            var manifest = Path.Combine(dir, "manifest.json");
            void Reject(string replacement, string reason)
            {
                var before = Hash(File.ReadAllBytes(proof));
                File.WriteAllText(proof, replacement);
                File.WriteAllText(manifest, File.ReadAllText(manifest).Replace(before, Hash(File.ReadAllBytes(proof))));
                var ex = Assert.Throws<SmtSolverException>(() => SmtProofArtifacts.Check(spec, dir, 30_000, alethe: true));
                Assert.Contains(reason, ex.Message);
            }

            Reject("(step t0 (cl) :rule hole)\n", "holey");
            // Carcara 1.1.0 reports "valid" here, but the only root conclusion is a tautology.
            const string scoped = """
                (anchor :step discharge)
                (assume local false)
                (step neg (cl (not false)) :rule false)
                (step contradiction (cl) :rule resolution :premises (local neg) :args (false true))
                (step discharge (cl (not false) false) :rule subproof :discharge (local))
                """;
            Reject(scoped, "flat");
            Reject("(step first (cl (not false)) :rule false) " + scoped, "flat");
            Reject("(step neg (cl (not false)) :rule false)", "root");
            File.Delete(proof);
            Assert.Throws<FileNotFoundException>(() => SmtProofArtifacts.Check(spec, dir, 30_000, alethe: true));
        }
        finally { temp.Delete(true); }
    }

    [ExternalZ3Fact]
    public void AssumeGuarantee_ProducerGuaranteeIsProven_AndConstrainsConsumer()
    {
        var report = Prove(Shop.Replace("__REQ__", "require r.total > 0").Replace("__GUAR__", "m.total > 0"));
        Assert.True(report.Passed, string.Join("\n", report.Obligations.Select(o => $"{o.Subject}: {o.Status} {o.Detail}")));
        Assert.Equal(InductionStatus.Proved, Single(report, "Front.PositiveTotal").Status);
        Assert.Equal(InductionStatus.Proved, Single(report, "Back.NeedPositive").Status);
        Assert.Equal(InductionStatus.Proved, Single(report, "Billing.BilledPositive").Status);
    }

    [ExternalZ3Fact]
    public void AssumeGuarantee_GuaranteeViolationInProducer_IsReportedWithCti()
    {
        var report = Prove(Shop.Replace("__REQ__", "").Replace("__GUAR__", "m.total > 0"));
        Assert.False(report.Passed);
        var g = Single(report, "Front.PositiveTotal");
        Assert.Equal(InductionStatus.Violated, g.Status);
        Assert.Contains(g.Cti!.Effects, b => b.Name == "emit Order.total" && decimal.Parse(b.Value, System.Globalization.CultureInfo.InvariantCulture) <= 0);
        // Everything that relied on it is no longer reported as proven.
        Assert.Equal(InductionStatus.Undischarged, Single(report, "Back.NeedPositive").Status);
        Assert.Equal(InductionStatus.Undischarged, Single(report, "Billing.BilledPositive").Status);
    }

    [ExternalZ3Fact]
    public void AssumeGuarantee_ConsumerRelyingOnUndischargedAssumption_Fails()
    {
        // The producer only guarantees `>= 0`; the consumer's proof needs `> 0`.
        var report = Prove(Shop.Replace("__REQ__", "require r.total >= 0").Replace("__GUAR__", "m.total >= 0"));
        Assert.False(report.Passed);
        Assert.Equal(InductionStatus.Proved, Single(report, "Front.PositiveTotal").Status);
        var a = Single(report, "Back.NeedPositive");
        Assert.Equal(InductionStatus.Undischarged, a.Status);
        Assert.Contains("do not entail", a.Detail);
        var consumer = Single(report, "Billing.BilledPositive");
        Assert.Equal(InductionStatus.Undischarged, consumer.Status);
        Assert.Contains("Back.NeedPositive", consumer.Detail);
    }

    [ExternalZ3Fact]
    public void EnterpriseOrderFlowExample_ProvesItsPredicateContractsUnboundedly()
    {
        var spec = AorgParser.ParseFile(Path.Combine(RepoRoot(), "examples", "EnterpriseOrderFlow", "order-flow.aorg"));
        var report = InductiveInvariantProver.Prove(spec);
        Assert.True(report.Passed, string.Join("\n", report.Obligations.Select(o => $"{o.Subject}: {o.Status} {o.Detail}")));
        Assert.Contains(report.Obligations, o => o.Subject == "Intake.OrderValidated" && o.Status == InductionStatus.Proved);
        Assert.Contains(report.BoundedOnly, b => b.Contains("BoundedCorrelationCost", StringComparison.Ordinal));
    }

    // A producer domain whose single actor emits `Out` from an external `In`; `guarantee G` is checked at that emit.
    private static string Emitter(string outField, string decls, string body, string guarantee) => $$"""
        org T version "1.0.0" {
          msg In(id: Id, n: Int)
          msg Out(x: {{outField}})
          {{decls}}
          actor A keyed_by(id: Id) {
            state { done: Bool = false }
            on m: In from Ext {
              {{body}}
            }
          }
          domain D {
            actors: [A]
            exports: [Out]
            guarantee G: forall o in Out: {{guarantee}}
          }
        }
        """;

    [SmtSolverFact]
    public void Artifacts_SharedEmitterKeepsEachGuaranteesDeclaringDomain()
    {
        var spec = AorgParser.Parse(Emitter("Bool", "", "emit Out(true) -> External", "o.x")
            .Replace("domain D {", """
                domain D1 {
                  actors: [A]
                  exports: [Out]
                  guarantee G: forall o in Out: o.x
                }
                domain D2 {
                """));
        Assert.DoesNotContain(StaticAnalyzer.Analyze(spec), d => d.Severity == "ERROR");
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var dir = Path.Combine(temp.FullName, "proof");
            Assert.True(SmtProofArtifacts.Export(spec, dir, 30_000).Passed);
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json")));
            var queries = manifest.RootElement.GetProperty("queries").EnumerateArray();
            Assert.Equal(["D1.G", "D1.G", "D2.G", "D2.G"], queries.Select(q => q.GetProperty("subjects")[0].GetString()));
            Assert.True(SmtProofArtifacts.Check(spec, dir, 30_000).Passed);
        }
        finally { temp.Delete(true); }
    }

    // Regression cases for false proofs found in review: each guarantee is violated by the real runtime.
    [ExternalZ3Theory]
    [InlineData("Bool", "decision Partial(x: Int) -> Int by table(first) {\n when x > 0 => 1\n }",
        "let r = decide Partial(m.n)\n emit Out(!r) -> External", "!o.x")] // no row matches => null => !null == true
    [InlineData("Float", "", "emit Out((10000000000000000.0 + 1.0) - 10000000000000000.0) -> External", "o.x == 1")] // IEEE-754 rounding
    [InlineData("Bool", "judge J(t: Str) {\n questions { q: score [\"only\"] }\n }",
        "let j = judge J(m.id)\n emit Out(j.q != 0) -> External", "!o.x")] // score answers are {score, confidence} records
    [InlineData("Float", "decision D(x: Int) -> Float by table(first) {\n when true => tunable(2.0, 0.0..1.0)\n }",
        "let r = decide D(m.n)\n emit Out(r) -> External", "o.x <= 1")] // out-of-range default is used without overrides
    [InlineData("Int", "", "emit Out(m.n + 1) -> External", "o.x > m.n")] // `o.x > m.n`: m is not bound in the guarantee
    public void RuntimeBehaviours_TheModelCannotRuleOut_AreNeverReportedAsProved(string outField, string decls, string body, string guarantee)
    {
        var report = Prove(Emitter(outField, decls, body, guarantee));
        var g = Single(report, "D.G");
        Assert.False(g.Holds, $"{g.Status}: {g.Detail}");
        Assert.False(report.Passed);
    }

    [ExternalZ3Fact]
    public void Int32Overflow_AbortsTheTurn_SoGuaranteesHoldOnCommittedRuns()
    {
        // `checked` int addition throws on overflow and rolls the turn back; exact int arithmetic otherwise.
        var report = Prove(Emitter("Int", "", "require m.n > 0\n emit Out(m.n + 1) -> External", "o.x > 1"));
        Assert.Equal(InductionStatus.Proved, Single(report, "D.G").Status);
    }

    [ExternalZ3Fact]
    public void ScoreJudgeQuestion_ConfidenceAndScoreBranches_AreEncodedConsistently()
    {
        const string guarded = """
            org ScoreInductionGuarded version "1.0.0" {
              msg Sub(id: Id, txt: Str)
              msg Out(score: Float, conf: Float)
              judge SevJ(txt: Str) {
                model: decision_tier("fast")
                questions {
                  sev: score ["None", "Low", "Med", "High"]
                }
              }
              actor Gate keyed_by(id: Id) {
                state { ok: Bool = true }
                on s: Sub from Ext {
                  let j = judge SevJ(s.txt)
                  if j.sev.score >= 2 && j.sev.confidence >= 0.65 {
                    emit Out(j.sev.score, j.sev.confidence) -> External
                  }
                }
              }
              domain D {
                actors: [Gate]
                exports: [Out]
                guarantee HighConfidenceScore: forall o in Out: o.score >= 2 && o.conf >= 0.65
              }
            }
            """;
        var guardedReport = Prove(guarded);
        Assert.Equal(InductionStatus.Proved, Single(guardedReport, "D.HighConfidenceScore").Status);

        const string unguarded = """
            org ScoreInductionUnguarded version "1.0.0" {
              msg Sub(id: Id, txt: Str)
              msg Out(score: Float, conf: Float)
              judge SevJ(txt: Str) {
                model: decision_tier("fast")
                questions {
                  sev: score ["None", "Low", "Med", "High"]
                }
              }
              actor Gate keyed_by(id: Id) {
                state { ok: Bool = true }
                on s: Sub from Ext {
                  let j = judge SevJ(s.txt)
                  if j.sev.score >= 2 {
                    emit Out(j.sev.score, j.sev.confidence) -> External
                  }
                }
              }
              domain D {
                actors: [Gate]
                exports: [Out]
                guarantee HighConfidenceScore: forall o in Out: o.score >= 2 && o.conf >= 0.65
              }
            }
            """;
        var unguardedReport = Prove(unguarded);
        Assert.False(Single(unguardedReport, "D.HighConfidenceScore").Holds);
    }

    [ExternalZ3Fact]
    public void UndeclaredDomainMembers_NeverMakeExternalInputTrusted()
    {
        const string ghost = """
            org Ghost version "1.0.0" {
              msg Input(id: Id, n: Int)
              msg Out(n: Int)
              actor Sink keyed_by(id: Id) {
                state { done: Bool = false }
                on m: Input from Customer { emit Out(m.n) -> External }
              }
              domain Producer {
                actors: [Customer]
                exports: [Input]
                guarantee Positive: forall m in Input: m.n > 0
              }
              domain Consumer {
                actors: [Sink]
                imports: [Input]
                exports: [Out]
                assume NeedPositive: forall m in Input: m.n > 0
                guarantee Safe: forall m in Out: m.n > 0
              }
            }
            """;
        var report = Prove(ghost);
        Assert.False(report.Passed);
        Assert.False(Single(report, "Consumer.Safe").Holds);
    }

    [Fact]
    public void MissingSolver_IsReportedAsUnavailable_NeverAsPass()
    {
        var previous = Environment.GetEnvironmentVariable(SmtSolverLocator.EnvVar);
        try
        {
            Environment.SetEnvironmentVariable(SmtSolverLocator.EnvVar, "none");
            var report = Prove(PayDesk(50));
            Assert.False(report.SolverAvailable);
            Assert.False(report.Passed);
            Assert.Equal(InductionStatus.Unavailable, Assert.Single(report.Obligations).Status);
            var ex = Assert.Throws<SmtSolverException>(() => SmtProofArtifacts.Check(AorgParser.Parse(Latch), Path.GetTempPath(), 30_000));
            Assert.Contains("disables the SMT solver", ex.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SmtSolverLocator.EnvVar, previous);
        }
    }

    [Fact]
    public void PredicateContracts_Parse_Hash_And_SurviveBundleRoundTrip()
    {
        var src = Shop.Replace("__REQ__", "").Replace("__GUAR__", "m.total > 0");
        var spec = AorgParser.Parse(src);
        var front = spec.Domains.Single(d => d.Name == "Front");
        var g = Assert.Single(front.ContractList);
        Assert.Equal((DomainContract.GuaranteeKind, "PositiveTotal", "m", "Order"), (g.Kind, g.Name, g.QuantifierVar, g.MsgType));
        Assert.Contains("PositiveTotal", front.Guarantees);
        Assert.DoesNotContain(StaticAnalyzer.Analyze(spec), d => d.Severity == "ERROR");

        var weaker = AorgParser.Parse(Shop.Replace("__REQ__", "").Replace("__GUAR__", "m.total >= 0"));
        Assert.NotEqual(OrgBundle.ComputeHashes(spec).LawSha256, OrgBundle.ComputeHashes(weaker).LawSha256);

        var bundle = OrgBundle.Build(spec, src, new ProofAttestation("dev_bfs", true, 1, 1, [], "test"));
        var reloaded = OrgBundle.FromManifestJson(bundle.ToManifestJson(), ProofPolicy.DevBfs);
        Assert.Equal(AorgExprPrinter.Print(g.Predicate),
            AorgExprPrinter.Print(reloaded.Spec.Domains.Single(d => d.Name == "Front").ContractList.Single().Predicate));
        // Int literals must stay ints after a bundle round-trip (they used to come back as doubles).
        var lit = Assert.IsType<LiteralExpr>(((BinaryExpr)reloaded.Spec.Domains.Single(d => d.Name == "Front").ContractList.Single().Predicate).Right);
        Assert.IsType<int>(lit.Value);
    }

    [Fact]
    public void StaticAnalysis_Rejects_PredicateAssumptionWithoutPeerGuarantee()
    {
        var src = System.Text.RegularExpressions.Regex.Replace(Shop.Replace("__REQ__", ""), @"guarantee PositiveTotal:[^\r\n]*", "");
        var diags = StaticAnalyzer.Analyze(AorgParser.Parse(src));
        Assert.Contains(diags, d => d.Code == "AORG023" && d.Message.Contains("NeedPositive", StringComparison.Ordinal));
    }
}
