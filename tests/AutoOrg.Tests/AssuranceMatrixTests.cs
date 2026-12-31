using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Verify;
using AutoOrg.Verify.Induction;
using AutoOrg.Visualizer;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>Assurance matrix, `aorg prove --apply` and induction counterexample animation.</summary>
public sealed class AssuranceMatrixTests
{
    private const string Spec = """
        org Matrix version "1.0"
          msg Open(id: Id, amount: Int)
          actor Account[id: Id] {
            state { open: Bool = false balance: Int = 0 }
            on o: Open from Client {
              require !open
              open = true
              balance = o.amount
            }
          }
          verify V {
            input Client: Open -> Account
            invariant Positive: forall a in Account: a.balance >= 0
            invariant Closed: forall a in Account: !a.open implies a.balance == 0
            temporal Opens: eventually forall a in Account: a.open
          }
        """;

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AutoOrg.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate AutoOrg.slnx");
    }

    private static ProofPropertyResult Bfs(string name, string kind, string result) => new("V", name, kind, result, "bfs");

    private static ProofPropertyResult Induction(string name, string result, string status, bool? validated = null) =>
        new("V", name, "inductive_invariant", result, "induction", ProofScopes.Unbounded, validated) { InductionStatus = status, Detail = "Solver detail. More." };

    [Fact]
    public void Matrix_ranks_evidence_and_maps_reasons_to_generic_fixes()
    {
        var spec = AorgParser.Parse(Spec);
        var outside = new[] { "enums", "message field Tag.tier has type Tier", "state field Account.balance has type Hash" };
        var rows = AssuranceMatrix.Build(spec,
        [
            Bfs("Positive", "invariant", ProofPropertyResults.Proved),
            Induction("Positive", ProofPropertyResults.Proved, "ProvedWithLemmas", validated: false),
            Bfs("Closed", "invariant", ProofPropertyResults.Proved),
            Induction("Closed", ProofPropertyResults.Skipped, "NotInductive"),
            Bfs("Opens", "temporal", ProofPropertyResults.Vacuous),
        ], new AssuranceRun(Bounded: true, Induction: true, outside)).ToDictionary(r => r.Property);

        var positive = rows["V.Positive"];
        Assert.Equal(AssuranceLevels.UnboundedNotCounted, positive.Level);
        // The exclusion naming this property's actor outranks earlier, unrelated ones.
        Assert.Equal(("state field Account.balance has type Hash", "state-field-type", 2), (positive.Reason, positive.ReasonKind, positive.OtherReasons));
        Assert.Contains("--apply", positive.Hint);

        var closed = rows["V.Closed"];
        Assert.Equal((AssuranceLevels.BoundedExhaustive, "induction-status"), (closed.Level, closed.ReasonKind));
        Assert.Equal(AssuranceAdvice.ForStatus("NotInductive", "inductive_invariant"), closed.Fix);
        Assert.Equal(AssuranceLevels.Vacuous, rows["V.Opens"].Level);

        Assert.Equal("enum", AssuranceAdvice.ForFragmentReason("message field Tag.tier has type Tier", ["Tier"]).Kind);
        Assert.Equal("message-field-type", AssuranceAdvice.ForFragmentReason("message field Tag.doc has type File", ["Tier"]).Kind);
    }

    [Fact]
    public void Matrix_degrades_unknown_statuses_and_missing_engines_without_spec_knowledge()
    {
        var spec = AorgParser.Parse(Spec);
        var rows = AssuranceMatrix.Build(spec,
            [Induction("Positive", ProofPropertyResults.Skipped, "SomeFutureStatus"), Induction("Closed", ProofPropertyResults.Violated, "Violated")],
            new AssuranceRun(Bounded: false, Induction: true)).ToDictionary(r => r.Property);

        Assert.Equal(AssuranceLevels.Unproven, rows["V.Positive"].Level);
        Assert.Equal("induction: some future status (Solver detail)", rows["V.Positive"].Reason);
        Assert.EndsWith("Run `aorg verify` for bounded evidence.", rows["V.Positive"].Fix);
        Assert.Equal((AssuranceLevels.Violated, "violated"), (rows["V.Closed"].Level, rows["V.Closed"].ReasonKind));
        Assert.Equal(AssuranceLevels.BoundedOnly, rows["V.Opens"].Level);

        // A contract emit check is not a trace from the initial state, so it is not described as one.
        var guarantee = new ProofPropertyResult("V", "Closed", "guarantee", ProofPropertyResults.Violated, "induction", ProofScopes.Unbounded)
            { InductionStatus = "Violated" };
        var row = AssuranceMatrix.Build(spec, [guarantee], new AssuranceRun(false, true)).Single(r => r.Property == "V.Closed");
        Assert.Equal((AssuranceLevels.Violated, "violated-obligation"), (row.Level, row.ReasonKind));
        Assert.DoesNotContain("initial state that violates", row.Reason);
    }

    [Fact]
    public void Locally_reachable_points_at_the_suggested_sender_bound_and_exact_cone_reasons_win()
    {
        var spec = AorgParser.Parse(Spec);
        var local = Induction("Closed", ProofPropertyResults.Skipped, AssuranceAdvice.LocallyReachable) with
        {
            Detail = "Locally reachable: Account's own turns reach the violation in 1 step(s), but the trace is not reproduced end-to-end. " +
                     "No trace from world inputs makes Bank emit Open{amount: -5} within 3 step(s) per producer. If Bank must never send it, " +
                     "guard its `emit Open` so every payload satisfies `amount >= 0`; the inferred sender contract then rules this trace out."
        };
        var run = new AssuranceRun(Bounded: true, Induction: true, ["state field Account.balance has type Hash", "decision D uses `any`"])
        {
            PropertyFragmentReasons = new Dictionary<string, IReadOnlyList<string>> { ["V.Positive"] = ["decision D uses `any`"] }
        };
        var rows = AssuranceMatrix.Build(spec,
        [
            Bfs("Closed", "invariant", ProofPropertyResults.Proved), local,
            Induction("Positive", ProofPropertyResults.Proved, "Proved", validated: false),
        ], run).ToDictionary(r => r.Property);

        Assert.Equal(AssuranceLevels.BoundedExhaustive, rows["V.Closed"].Level);
        Assert.StartsWith("induction: locally reachable", rows["V.Closed"].Reason);
        Assert.Contains("Bank's `emit Open`", rows["V.Closed"].Fix);
        Assert.Contains("`amount >= 0`", rows["V.Closed"].Fix);
        // The obligation's own cone outranks the union's reason that merely names its actor.
        Assert.Equal(("decision D uses `any`", "decision-policy", 0), (rows["V.Positive"].Reason, rows["V.Positive"].ReasonKind, rows["V.Positive"].OtherReasons));
    }

    [Fact]
    public void Matrix_classifies_fuzz_validated_effects_and_reports_cone_reasons_when_unvalidated()
    {
        var spec = AorgParser.Parse("""
            org EffectMatrix version "1.0"
              msg Pay(id: Id, amount: Int)
              irreversible tool Bank { pay(id: Id, amount: Int) -> Str }
              actor Gate[id: Id] {
                state { paid: Bool = false total: Int = 0 }
                on p: Pay from Client {
                  require !paid && p.amount > 0
                  total = p.amount
                  paid = true
                  call Bank.pay(id, p.amount)
                }
              }
              verify V {
                input Client: Pay -> Gate
                effect Bank.pay from Gate {
                  invariant Matches: state.paid && amount == state.total
                  at_most_once Once by id
                }
              }
            """);
        var rows = AssuranceMatrix.Build(spec,
        [
            new("V", "Matches", "effect", ProofPropertyResults.Proved, "bfs", ProofScopes.Bounded),
            new("V", "Matches", "effect", ProofPropertyResults.Proved, "induction", ProofScopes.Unbounded, FuzzValidated: true) { InductionStatus = "Proved" },
            new("V", "Once", "effect", ProofPropertyResults.Proved, "bfs", ProofScopes.Bounded),
            new("V", "Once", "effect", ProofPropertyResults.Proved, "induction", ProofScopes.Unbounded, FuzzValidated: false) { InductionStatus = "Proved" },
        ], new AssuranceRun(Bounded: true, Induction: true, ["state field Gate.seen has type Set<Int>"])).ToDictionary(r => r.Property);

        Assert.Equal(AssuranceLevels.UnboundedValidated, rows["V.Matches"].Level);
        Assert.Null(rows["V.Matches"].ReasonKind);
        Assert.Equal((AssuranceLevels.UnboundedNotCounted, "state-field-type"), (rows["V.Once"].Level, rows["V.Once"].ReasonKind));
        Assert.Equal("effect-contract", AssuranceAdvice.ForFragmentReason("irreversible effect contracts").Kind);
        Assert.Equal("effect-hash", AssuranceAdvice.ForFragmentReason("effect_hash").Kind);
    }

    public static TheoryData<string> FixtureCases() =>
        [.. JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "tests", "fixtures", "assurance-matrix", "cases.json")))!
            .AsArray().Select(c => c!["name"]!.GetValue<string>())];

    // tests/mission/assurance-matrix.test.mjs checks the Mission Control port against the same expectations.
    [Theory]
    [MemberData(nameof(FixtureCases))]
    public void Certificate_matrix_matches_the_shared_parity_fixture(string name)
    {
        var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "tests", "fixtures", "assurance-matrix", "cases.json")))!
            .AsArray().Single(c => c!["name"]!.GetValue<string>() == name)!;
        var cert = fixture["certificate"].Deserialize<ProofCertificate>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var rows = AssuranceMatrix.FromCertificate(AorgParser.Parse(fixture["rawSource"]!.GetValue<string>()), cert);
        var expected = fixture["expected"]!.AsArray()
            .Select(e => (e!["property"]!.GetValue<string>(), e["level"]!.GetValue<string>(), e["reasonKind"]?.GetValue<string>()));
        Assert.Equal(expected.OrderBy(e => e.Item1), rows.Select(r => (r.Property, r.Level, r.ReasonKind)).OrderBy(e => e.Item1));
    }

    private static InductionReport LemmaReport(params string[] lemmas) => new("Matrix", true, "test",
        [new InductionObligation("invariant", "Account.Positive", InductionStatus.ProvedWithLemmas, "with lemmas",
            SuggestedLemmas: lemmas, Covers: ["V.Positive"])], [], [], 0, 0);

    [Fact]
    public void Apply_inserts_new_lemmas_after_the_last_invariant_and_skips_declared_ones()
    {
        var source = Spec.ReplaceLineEndings("\r\n");
        var path = Path.Combine(Path.GetTempPath(), $"matrix-{Guid.NewGuid():N}.aorg");
        File.WriteAllText(path, source);
        try
        {
            var spec = AorgParser.ParseFile(path);
            var plan = ProofApply.PlanEdits(spec, LemmaReport(
                "forall a in Account: !a.open implies a.balance == 0",
                "forall a in Account: a.balance <= 2147483647"), Path.GetFullPath(path));

            var edit = Assert.Single(plan.Edits);
            Assert.Equal("Positive_Lemma1", edit.Name);
            var patched = ProofApply.Apply(source, plan.Edits);
            Assert.Contains("\r\n    // Solver-checked lemmas for V.Positive (aorg prove --apply).\r\n" +
                "    invariant Positive_Lemma1: forall a in Account: a.balance <= 2147483647\r\n    temporal Opens:", patched);
            Assert.Empty(ProofApply.PlanEdits(AorgParser.Parse(patched), LemmaReport("forall a in Account: a.balance <= 2147483647"), Path.GetFullPath(path)).Edits);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Apply_keeps_lemmas_inside_a_compact_verify_block()
    {
        var source = Spec.Replace("""
          verify V {
            input Client: Open -> Account
            invariant Positive: forall a in Account: a.balance >= 0
            invariant Closed: forall a in Account: !a.open implies a.balance == 0
            temporal Opens: eventually forall a in Account: a.open
          }
        """, """
          verify V { input Client: Open -> Account invariant Positive: forall a in Account: a.balance >= 0 }
        """);
        var path = Path.Combine(Path.GetTempPath(), $"compact-{Guid.NewGuid():N}.aorg");
        File.WriteAllText(path, source);
        try
        {
            var plan = ProofApply.PlanEdits(AorgParser.ParseFile(path), LemmaReport("forall a in Account: !a.open implies a.balance == 0"), Path.GetFullPath(path));
            var patched = AorgParser.Parse(ProofApply.Apply(source, plan.Edits));
            Assert.Equal(["Positive", "Positive_Lemma1"], patched.Verifications.Single().Invariants.Select(i => i.Name));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [ExternalZ3Fact]
    public async Task Prove_apply_write_makes_the_proof_self_contained_and_is_idempotent()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hello-{Guid.NewGuid():N}.aorg");
        File.Copy(Path.Combine(RepoRoot(), "examples", "learning-curve", "01-hello-actor.aorg"), path);
        try
        {
            var dry = new StringWriter();
            Assert.Equal(0, await AorgCliRunner.RunAsync(["prove", path, "--apply"], dry, TextWriter.Null));
            Assert.Contains("+  invariant NeverAutoApproveOver50_Lemma1: forall self in ExpenseActor:", dry.ToString());
            Assert.DoesNotContain("_Lemma1", File.ReadAllText(path));

            Assert.Equal(0, await AorgCliRunner.RunAsync(["prove", path, "--apply", "--write"], TextWriter.Null, TextWriter.Null));
            var report = InductiveInvariantProver.Prove(AorgParser.ParseFile(path), new InductionOptions { Strengthen = false });
            Assert.All(report.Obligations, o => Assert.Equal(InductionStatus.Proved, o.Status));

            var again = new StringWriter();
            Assert.Equal(0, await AorgCliRunner.RunAsync(["prove", path, "--apply"], again, TextWriter.Null));
            Assert.Contains("Nothing to apply", again.ToString());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Induction_trace_becomes_a_player_payload_with_consumed_messages_and_diffs()
    {
        var spec = AorgParser.Parse(Spec);
        var obligation = new InductionObligation("invariant", "Account.Positive", InductionStatus.Violated, "Real bug.",
            Trace: [new CounterexampleStep("on o: Open from Client",
                [new("id", "\"k1\""), new("o.id", "\"k1\""), new("o.amount", "-5")], [], [new("open", "true"), new("balance", "-5")])],
            Covers: ["V.Positive"]);
        var report = new InductionReport("Matrix", true, "test", [obligation], [], [], 0, 0);
        Assert.Same(obligation, InductionCounterexample.Select(report));

        // An actor without state fields still has a (empty) initial-state witness.
        var initial = obligation with { Trace = null, InitialState = [] };
        Assert.Same(initial, InductionCounterexample.Select(report with { Obligations = [initial] }));
        Assert.NotNull(InductionCounterexample.BuildPayload(spec, initial));

        var payload = JsonSerializer.SerializeToNode(InductionCounterexample.BuildPayload(spec, obligation),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!;
        Assert.Equal(InductionCounterexample.ViolationKind, payload["report"]!["failureKind"]!.GetValue<string>());
        Assert.Equal("false", payload["initialState"]!["actors"]!["Account"]!["k1"]!["open"]!.GetValue<string>());
        var step = payload["report"]!["counterexampleTrace"]![0]!;
        Assert.Equal(("Client", "Open", "-5"), (step["consumed"]!["sender"]!.GetValue<string>(), step["consumed"]!["type"]!.GetValue<string>(),
            step["consumed"]!["payload"]!["amount"]!.GetValue<string>()));
        Assert.Contains(step["changes"]!.AsArray(), c => c!["path"]!.GetValue<string>() == "Account[k1].balance");
        Assert.Equal("Account", step["node"]!.GetValue<string>());
        Assert.Equal("a.balance >= 0", payload["violation"]!["expression"]!.GetValue<string>());

        var cti = obligation with { Status = InductionStatus.NotInductive, Trace = null,
            Cti = new CtiReport("on o: Open from Client", [new("open", "false"), new("balance", "3")], [new("o.amount", "-9"), new("o.id", "\"x\"")], [],
                [new("open", "true"), new("balance", "-9")]) { Actor = "Account", Key = "\"k\"" } };
        var ctiPayload = JsonSerializer.SerializeToNode(InductionCounterexample.BuildPayload(spec, cti),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!;
        Assert.Equal(InductionCounterexample.CtiKind, ctiPayload["report"]!["failureKind"]!.GetValue<string>());
        Assert.Equal("3", ctiPayload["initialState"]!["actors"]!["Account"]!["k"]!["balance"]!.GetValue<string>());

        // A violated guarantee only carries an emit-check CTI: animate that step rather than an empty trace from defaults.
        var emit = cti with { Kind = "guarantee", Subject = "Domain.G", Status = InductionStatus.Violated, Covers = null };
        var emitPayload = JsonSerializer.SerializeToNode(InductionCounterexample.BuildPayload(spec, emit),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!;
        Assert.Single(emitPayload["report"]!["counterexampleTrace"]!.AsArray());
        Assert.Equal("3", emitPayload["initialState"]!["actors"]!["Account"]!["k"]!["balance"]!.GetValue<string>());
    }
}
