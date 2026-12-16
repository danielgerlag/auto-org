using System.Text.Json;
using System.Text.Json.Nodes;
using System.Net.Http.Json;
using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Server;
using AutoOrg.Verify;
using AutoOrg.Verify.Induction;

namespace AutoOrg.Tests;

public sealed class ConservationProofTests
{
    private static readonly string Example = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "..", "..", "..", "..", "..", "examples", "Conservation", "transfer.aorg"));
    private static string Source => File.ReadAllText(Example);
    private const string Send = "emit Credit(d.destination, d.amount) -> Receiver";
    private const string Retry = "emit Credit(id, c.amount) -> Receiver";
    private const string Fits = "c.amount > 0 && credited <= 2147483647 - c.amount";

    private static InductionObligation Prove(string source)
    {
        var report = InductiveInvariantProver.Prove(AorgParser.Parse(source), new() { Solver = SmtSolverFactAttribute.Info });
        return Assert.Single(report.Obligations, o => o.Kind == "conservation");
    }

    [Fact]
    public async Task AssuranceCannotOmitConservationOrDowngradeToDevelopmentTrust()
    {
        var source = Source.Replace("verify Ledger", "assurance P { require no_vacuity } verify Ledger")
            .Replace("conservation Balanced:", "invariant Nonnegative: always forall s in Sender: s.debited >= 0 conservation Balanced:");
        var spec = AorgParser.Parse(source);
        Assert.Contains("conservation claims", InductionFuzzFragment.OutsideReasons(spec));
        var plain = spec with { Verifications = [spec.Verifications.Single().BoundedPart()] };
        Assert.Empty(InductionFuzzFragment.OutsideReasons(plain));
        var baseline = ProofCertifier.Certify(plain);
        Assert.True(baseline.Passed, string.Join("; ", baseline.Failures));
        var bundle = OrgBundle.Build(spec, source);
        var omitted = baseline.Certificate! with
        {
            ContractSha256 = bundle.ContractSha256, LawSha256 = bundle.LawSha256,
            IrSha256 = OrgBundle.ComputeIrSha256(spec), AbstractionSha256 = OrgBundle.ComputeAbstractionSha256(spec)
        };
        Assert.Empty(omitted.StrictFormalBlockers());
        Assert.Contains(AssurancePolicy.ConservationUnsupported, AssurancePolicy.Blockers(spec, omitted));
        Assert.Throws<OrgBundleIntegrityException>(() => ProofCertifier.Seal(spec, source, omitted));
        var candidate = bundle with { Attestation = ProofAttestation.FromCertificate(omitted) };
        foreach (var policy in Enum.GetValues<ProofPolicy>())
        {
            var error = Assert.Throws<OrgBundleIntegrityException>(() =>
                candidate.VerifyIntegrity(policy, ProofTrustOptions.None with { Reverifier = _ => omitted }));
            Assert.Contains(AssurancePolicy.ConservationUnsupported, error.Message);
        }
        var temp = Directory.CreateTempSubdirectory("aorg-assured-conservation-");
        try
        {
            var path = Path.Combine(temp.FullName, "transfer.aorg");
            await File.WriteAllTextAsync(path, source);
            foreach (var backend in new[] { "bfs", "induction" })
            foreach (var command in new[] { "verify", "build" })
            {
                var error = new StringWriter();
                Assert.Equal(1, await AorgCliRunner.RunAsync([command, path, "--backend", backend], TextWriter.Null, error));
                Assert.Contains(AssurancePolicy.ConservationUnsupported, error.ToString());
            }
            Assert.False(File.Exists(Path.ChangeExtension(path, ".orgir.json")));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void BindingAndGrammarRejectUnknownOrAmbiguousClaims()
    {
        foreach (var bad in new[] { "sum(Missing.debited)", "sum(Sender.none)", "in_transit(Credit.id)", "in_transit(NoMsg.n)" })
        {
            var spec = AorgParser.Parse(Source.Replace("sum(Sender.debited)", "\n    " + bad));
            var error = Assert.Single(StaticAnalyzer.Analyze(spec), d => d.Code == "AORG030" && d.Message.Contains(bad));
            Assert.Equal(5, error.Location?.Column);
            var report = InductiveInvariantProver.Prove(spec);
            Assert.Equal(0, report.SolverQueries);
            Assert.Contains(report.Obligations, o => o.Kind == "binding" && o.Subject == "Ledger.Balanced" && o.Detail.Contains(bad));
            var v = spec.Verifications.Single();
            Assert.Equal("InvalidProofReference", OrgModelChecker.Verify(spec, v).FailureKind);
            Assert.Contains("AORG030", Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlaModule(spec, v)).Message);
            Assert.Contains(ProofCertifier.Certify(spec, "induction").Failures, f => f.Contains(error.Message));
        }
        var duplicate = Source.Replace("conservation Balanced:", "invariant Balanced: always true conservation Balanced:");
        Assert.Contains(StaticAnalyzer.Analyze(AorgParser.Parse(duplicate)), d => d.Code == "AORG030");
        Assert.Throws<FormatException>(() => AorgParser.Parse(Source.Replace("in_transit(Credit.amount)", "count(Credit)")));
        Assert.Throws<FormatException>(() => AorgParser.Parse(Source.Replace("sum(Sender.debited)", "sum(Sender.debited) - 1")));
        Assert.Throws<FormatException>(() => AorgParser.Parse("""org Root { domain Sub from "./transfer.aorg" }""", Path.GetDirectoryName(Example)));
    }

    [Fact]
    public void DottedProgrammaticNamesCannotAliasAnotherClaimsEvidence()
    {
        var spec = AorgParser.Parse(Source);
        var block = spec.Verifications.Single();
        var claim = block.ConservationClaims.Single();
        var ambiguous = spec with
        {
            Verifications = [
                block with { Name = "Ledger.All" },
                block with { Conservations = [claim with { Name = "All.Balanced", Right = [claim.Right[0]] }] }
            ]
        };
        var result = ProofCertifier.Certify(ambiguous, "induction");
        Assert.Null(result.Certificate);
        Assert.Equal(2, result.Failures.Count(f => f.Contains("AORG030")));
    }

    [Fact]
    public void DuplicateUntrackedMessageCannotReachTheProverIndex()
    {
        var spec = AorgParser.Parse(Source);
        var duplicate = spec.Messages.Single(m => m.Name == "Debit");
        var report = InductiveInvariantProver.Prove(spec with { Messages = [.. spec.Messages, duplicate] });
        Assert.False(report.Passed);
        Assert.Equal(0, report.SolverQueries);
        Assert.Contains(report.Obligations, o => o.Kind == "binding" && o.Detail.Contains("duplicate message") && o.Detail.Contains("Debit"));
    }

    [Fact]
    public async Task TraceGuidanceDoesNotSendConservationSpecsToAnUnsupportedPlayer()
    {
        var temp = Directory.CreateTempSubdirectory("conservation-trace-");
        try
        {
            var path = Path.Combine(temp.FullName, "bad.aorg");
            var trace = Path.Combine(temp.FullName, "trace.json");
            await File.WriteAllTextAsync(path, Source.Replace("conservation Balanced:", """
                invariant NoDebits: always forall s in Sender: s.debited == 0
                conservation Balanced:
                """));
            var error = new StringWriter();
            Assert.Equal(1, await AorgCliRunner.RunAsync(["verify", path, "--backend", "induction", "--trace-json", trace],
                TextWriter.Null, error));
            Assert.True(File.Exists(trace));
            Assert.Contains("inspect the bounded trace in JSON", error.ToString());
            error.GetStringBuilder().Clear();
            Assert.Equal(1, await AorgCliRunner.RunAsync(["viz", Example], TextWriter.Null, error));
            Assert.Contains("aorg-server --bundle", error.ToString());
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void ConservationDoesNotShiftBoundedDeclarationIndices()
    {
        var spec = AorgParser.Parse(Source.Replace("conservation Balanced:", """
            temporal Goal: eventually agent_steps == 0
            temporal Goal: eventually agent_steps > 0
            conservation Balanced:
            """));
        var result = ProofCertifier.Certify(spec, "induction");
        var (verify, report) = result.FailedModel!.Value;
        Assert.Equal(1, report.ViolatedPropertyIndex);
        Assert.Collection(ProofCertifier.BoundedResults(verify, report),
            first => Assert.Equal(ProofPropertyResults.Vacuous, first.Result),
            second => Assert.Equal(ProofPropertyResults.Violated, second.Result));
    }

    [Fact]
    public void MalformedConservationEntriesAreIntegrityErrorsBeforeHashing()
    {
        var manifest = OrgBundle.Build(AorgParser.Parse(Source), Source).ToManifestJson();
        foreach (var part in new[] { "claim", "left", "right", "term" })
        {
            var node = JsonNode.Parse(manifest)!;
            var claims = node["ir"]!["verifications"]![0]!["conservations"]!;
            if (part == "claim") claims[0] = null;
            else if (part == "term") claims[0]!["left"]![0] = null;
            else claims[0]![part] = null;
            var error = Assert.Throws<OrgBundleIntegrityException>(() =>
                OrgBundle.FromManifestJson(node.ToJsonString(), ProofPolicy.UnsafeUnverified));
            Assert.Contains("conservation claim", error.Message);
        }
    }

    [SmtSolverFact]
    public void BoxedLongCannotReuseProofOfCheckedIntegerRollback()
    {
        const string source = """
            org Arithmetic {
              msg Step(id: Id)
              actor Store keyed_by(id: Id) {
                state { x: Int = 0 y: Int = 0 }
                on m: Step from Client { if 2147483647 + 1 > 0 { x = 1 } }
              }
              verify V { conservation Balance: sum(Store.x) == sum(Store.y) }
            }
            """;
        var spec = AorgParser.Parse(source);
        var cert = Assert.IsType<ProofCertificate>(ProofCertifier.Certify(spec, "induction").Certificate);
        var bundle = ProofCertifier.Seal(spec, source, cert);
        bundle.VerifyIntegrity(ProofPolicy.DevBfs);
        var actor = spec.Actors.Single();
        var handler = actor.Handlers.Single();
        var condition = Assert.IsType<IfStmt>(handler.Body.Single());
        var comparison = Assert.IsType<BinaryExpr>(condition.Condition);
        var sum = Assert.IsType<BinaryExpr>(comparison.Left);
        var changed = condition with { Condition = comparison with { Left = sum with { Right = new LiteralExpr(1L) } } };
        var altered = spec with { Actors = [actor with { Handlers = [handler with { Body = [changed] }] }] };
        StepOutcome Run(OrgSpec program) => new OrgStepKernel(program).BeginTurn(program.Actors.Single(), "a",
            ActorInstanceState.CreateInitial(actor), new OrgEnvelope("e", "c", "Client", "Store", "Step",
                new Dictionary<string, object?> { ["id"] = "a" })).Advance();
        Assert.IsType<ContractViolation>(Run(spec));
        Assert.Equal(1, Assert.IsType<Committed>(Run(altered)).NewState.Fields["x"]);
        var error = Assert.Throws<OrgBundleIntegrityException>(() => (bundle with { Spec = altered }).VerifyIntegrity(ProofPolicy.DevBfs));
        Assert.Contains("Int64", error.Message);
    }

    [SmtSolverFact]
    public async Task ControlPlaneDoesNotReuseAnotherProofsPersistedBalances()
    {
        var temp = Directory.CreateTempSubdirectory("conservation-api-");
        try
        {
            var bindings = Path.Combine(temp.FullName, "bindings.toml");
            await File.WriteAllTextAsync(bindings, $"""
                [actors]
                backend = "json_dir"
                path = "{Path.Combine(temp.FullName, "state").Replace('\\', '/')}"
                [ingress]
                inbox = "on"
                accept_while_paused = true
                """);
            using var registry = new JsonDirOrgRegistryStore(Path.Combine(temp.FullName, "registry"));
            var inbox = new InMemoryInboxStore();
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                Mode = "api", BindingsPath = bindings, ProofPolicyOverride = ProofPolicy.DevBfs, BindHost = "127.0.0.1",
                RegistryStoreOverride = registry, InboxStoreOverride = inbox, ClusterMode = "none"
            });
            server.App.Urls.Clear();
            server.App.Urls.Add("http://127.0.0.1:0");
            await server.App.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri(server.App.Urls.Single() + "/v1/orgs/ledger/") };
            static string Build(string source)
            {
                var spec = AorgParser.Parse(source);
                var cert = ProofCertifier.Certify(spec, "induction").Certificate!;
                return ProofCertifier.Seal(spec, source, cert).ToManifestJson();
            }
            var bundleJson = Build(Source);
            using var badBindings = await http.PostAsJsonAsync("deploy", new { bundleJson, bindingsToml = "[actors]\nbackend = \"azure_table\"" });
            Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, badBindings.StatusCode);
            Assert.Contains("connection_string", await badBindings.Content.ReadAsStringAsync());
            Assert.Null(await registry.GetAsync("ledger"));
            foreach (var invalid in new[]
            {
                "[externs.unused]\nbackend = \"unsupported\"",
                "[shadow]\nbundle = \"missing.orgir.json\""
            })
            {
                using var rejected = await http.PostAsJsonAsync("deploy", new { bundleJson, bindingsToml = invalid });
                Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
                Assert.Null(await registry.GetAsync("ledger"));
            }
            (await http.PostAsJsonAsync("deploy", new { bundleJson })).EnsureSuccessStatusCode();
            var original = (await registry.GetAsync("ledger"))!.InboxScope;
            using var receipt = await http.PostAsJsonAsync("ingress/Sender/Debit", new
            {
                sender = "Client", envelopeId = "first", payload = new { id = "a", destination = "b", amount = 7 }
            });
            receipt.EnsureSuccessStatusCode();
            const string state = "state/Sender/a";
            using var before = JsonDocument.Parse(await http.GetStringAsync(state));
            Assert.Equal(7, before.RootElement.GetProperty("fields").GetProperty("debited").GetInt32());
            (await http.PostAsync("pause", null)).EnsureSuccessStatusCode();
            (await http.PostAsync("resume", null)).EnsureSuccessStatusCode();
            Assert.Equal(original, (await registry.GetAsync("ledger"))!.InboxScope);
            (await http.PostAsync("pause", null)).EnsureSuccessStatusCode();
            (await http.PostAsJsonAsync("ingress/Sender/Debit", new
            {
                sender = "Client", envelopeId = "queued", payload = new { id = "a", destination = "b", amount = 9 }
            })).EnsureSuccessStatusCode();
            Assert.Equal(InboxStatus.Queued, (await inbox.GetAsync(original, "queued"))!.Status);
            var paused = (await registry.GetAsync("ledger"))!;
            var replacement = new { bundleJson = Build(Source.Replace("1.0.0", "2.0.0")) };
            var moved = new { bundleJson, bindingsToml = "[actors]\nbackend = \"json_dir\"\npath = \"different\"" };
            var remount = new
            {
                bundleJson,
                bindingsToml = $"[actors]\nbackend = \"json_dir\"\npath = \"{Path.Combine(temp.FullName, "state").Replace('\\', '/')}\""
            };
            foreach (var change in new[] { "deploy", "upgrade" })
            {
                Assert.Equal(System.Net.HttpStatusCode.Conflict, (await http.PostAsJsonAsync(change, replacement)).StatusCode);
                Assert.Equal(System.Net.HttpStatusCode.Conflict, (await http.PostAsJsonAsync(change, moved)).StatusCode);
                Assert.Equal(System.Net.HttpStatusCode.Conflict, (await http.PostAsJsonAsync(change, remount)).StatusCode);
            }
            Assert.Equal(paused, await registry.GetAsync("ledger"));
            Assert.Equal(InboxStatus.Queued, (await inbox.GetAsync(original, "queued"))!.Status);
            using var retained = JsonDocument.Parse(await http.GetStringAsync(state));
            Assert.Equal(7, retained.RootElement.GetProperty("fields").GetProperty("debited").GetInt32());

            (await http.PostAsJsonAsync("/v1/orgs/next/deploy", replacement)).EnsureSuccessStatusCode();
            var current = (await registry.GetAsync("next"))!.InboxScope;
            Assert.NotEqual(original, current);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await http.GetAsync("/v1/orgs/next/" + state)).StatusCode);

            (await http.DeleteAsync("/v1/orgs/ledger")).EnsureSuccessStatusCode();
            Assert.Null(await registry.GetAsync("ledger"));
            var archive = new NamespacedActorStateStore(original, new JsonDirActorStateStore(Path.Combine(temp.FullName, "state")));
            var actors = AorgParser.Parse(Source).Actors.ToDictionary(a => a.Name);
            var retired = await archive.LoadAllAsync(actors);
            Assert.Equal(7, Assert.Single(retired, e => e.ActorName == "Sender").State.Fields["debited"]);
            Assert.Empty(await new NamespacedActorStateStore(current, new JsonDirActorStateStore(Path.Combine(temp.FullName, "state")))
                .LoadAllAsync(actors));
            await server.App.StopAsync();
        }
        finally { temp.Delete(true); }
    }

    [SmtSolverFact]
    public async Task ReplacedActorDirectoryLeavesOnlyTheAffectedDeploymentUnavailable()
    {
        var temp = Directory.CreateTempSubdirectory("conservation-restart-");
        try
        {
            var store = Path.Combine(temp.FullName, "actors");
            var registry = Path.Combine(temp.FullName, "registry");
            var inbox = new InMemoryInboxStore();
            var spec = AorgParser.Parse(Source);
            var bundleJson = ProofCertifier.Seal(spec, Source, ProofCertifier.Certify(spec, "induction").Certificate!).ToManifestJson();
            var bindingsToml = $"[actors]\nbackend = \"json_dir\"\npath = \"{store.Replace('\\', '/')}\"";
            async Task<BuiltApplianceServer> Start(IInboxStore? configured)
            {
                var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
                {
                    Mode = "api", RegistryDir = registry, ProofPolicyOverride = ProofPolicy.DevBfs, BindHost = "127.0.0.1",
                    ClusterMode = "none", IngressInboxOverride = "on", InboxStoreOverride = configured
                });
                server.App.Urls.Clear();
                server.App.Urls.Add("http://127.0.0.1:0");
                await server.App.StartAsync();
                return server;
            }

            await using (var initial = await Start(inbox))
            {
                using var http = new HttpClient { BaseAddress = new Uri(initial.App.Urls.Single()) };
                (await http.PostAsJsonAsync("/v1/orgs/a/deploy", new { bundleJson, bindingsToml })).EnsureSuccessStatusCode();
                (await http.PostAsJsonAsync("/v1/orgs/b/deploy", new { aorgSource = "org Healthy {}" })).EnsureSuccessStatusCode();
                await using var peer = await Start(inbox);
                using var second = new HttpClient { BaseAddress = new Uri(peer.App.Urls.Single()) };
                (await second.GetAsync("/v1/orgs/b/state")).EnsureSuccessStatusCode();
                Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, (await second.GetAsync("/v1/orgs/a/state")).StatusCode);
                Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, (await second.DeleteAsync("/v1/orgs/a")).StatusCode);
                (await http.GetAsync("/v1/orgs/a/state")).EnsureSuccessStatusCode();
                await peer.App.StopAsync();
                await initial.App.StopAsync();
            }
            var original = Path.Combine(temp.FullName, "original");
            Directory.Move(store, original);
            Directory.CreateDirectory(store);
            await using (var restarted = await Start(inbox))
            {
                using var http = new HttpClient { BaseAddress = new Uri(restarted.App.Urls.Single()) };
                Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, (await http.GetAsync("/v1/orgs/a/state")).StatusCode);
                (await http.GetAsync("/v1/orgs/b/state")).EnsureSuccessStatusCode();
                var health = await http.GetFromJsonAsync<JsonElement>("/healthz");
                Assert.Equal(1, health.GetProperty("mountedOrgs").GetInt32());
                Assert.Empty(Directory.GetFileSystemEntries(store));
                Directory.Delete(store);
                Directory.Move(original, store);
                (await http.GetAsync("/v1/orgs/a/state")).EnsureSuccessStatusCode();
                await restarted.App.StopAsync();
            }
            using var records = new JsonDirOrgRegistryStore(registry);
            var scope = (await records.GetAsync("a"))!.InboxScope;
            var secret = await inbox.GetScopeSecretAsync(scope);
            var other = (await records.GetAsync("b"))!.InboxScope;
            var otherSecret = await inbox.GetScopeSecretAsync(other);
            foreach (var configured in new IInboxStore?[] { null, new InMemoryInboxStore() })
            {
                await using var changed = await Start(configured);
                using var http = new HttpClient { BaseAddress = new Uri(changed.App.Urls.Single()) };
                Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, (await http.DeleteAsync("/v1/orgs/a")).StatusCode);
                Assert.Equal(scope, (await records.GetAsync("a"))!.InboxScope);
                Assert.Equal(secret, await inbox.GetScopeSecretAsync(scope));
                await changed.App.StopAsync();
            }
            File.Delete(Path.Combine(store, ".autoorg-conservation-id"));
            await using (var unavailable = await Start(inbox))
            {
                using var http = new HttpClient { BaseAddress = new Uri(unavailable.App.Urls.Single()) };
                Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, (await http.GetAsync("/v1/orgs/a/state")).StatusCode);
                (await http.DeleteAsync("/v1/orgs/a")).EnsureSuccessStatusCode();
                Assert.Null(await records.GetAsync("a"));
                Assert.False(File.Exists(Path.Combine(store, ".autoorg-conservation-id")));
                Assert.NotEqual(secret, await inbox.GetScopeSecretAsync(scope));
                Assert.Equal(otherSecret, await inbox.GetScopeSecretAsync(other));
                await unavailable.App.StopAsync();
            }
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("entries")]
    [InlineData("secrets")]
    public async Task RetiredConservationInboxWaitsForThePinnedJsonDirectory(string? obstruct)
    {
        var temp = Directory.CreateTempSubdirectory("retired-inbox-");
        try
        {
            var store = Path.Combine(temp.FullName, "actors");
            var registry = Path.Combine(temp.FullName, "registry");
            var original = Path.Combine(temp.FullName, "original");
            var bindings = Path.Combine(temp.FullName, "host.toml");
            await File.WriteAllTextAsync(bindings, "[actors]\nbackend = \"json_dir\"\npath = \"actors\"");
            var options = new AutoOrgServerOptions
            {
                Mode = "api", RegistryDir = registry, BindingsPath = bindings, ProofPolicyOverride = ProofPolicy.UnsafeUnverified,
                BindHost = "127.0.0.1", ClusterMode = "none", IngressInboxOverride = "on"
            };
            async Task<BuiltApplianceServer> Start()
            {
                var server = await ApplianceHostBuilder.BuildAsync(options);
                server.App.Urls.Clear();
                server.App.Urls.Add("http://127.0.0.1:0");
                await server.App.StartAsync();
                return server;
            }
            using var records = new JsonDirOrgRegistryStore(registry);
            await using (var first = await Start())
            {
                using var http = new HttpClient { BaseAddress = new Uri(first.App.Urls.Single()) };
                var bundleJson = OrgBundle.Build(AorgParser.Parse(Source), Source).ToManifestJson();
                (await http.PostAsJsonAsync("/v1/orgs/a/deploy", new { bundleJson })).EnsureSuccessStatusCode();
                await first.App.StopAsync();
            }
            var record = (await records.GetAsync("a"))!;
            await records.SaveAsync(record with { Status = "paused" }, "pause");
            var scope = record.InboxScope;
            var inboxPath = Path.Combine(store, "_inbox");
            var saved = new JsonDirInboxStore(inboxPath);
            var secret = await saved.GetScopeSecretAsync(scope);
            await saved.TryAdmitAsync(InboxStoreContract.Entry(scope, "pending", "L"), new InboxLimits(10, 10));
            if (obstruct is null)
            {
                Directory.Move(store, original);
                Directory.CreateDirectory(store);
                await File.WriteAllTextAsync(bindings, "[actors]\nbackend = \"json_dir\"\npath = \"other\"");
            }
            await using var restarted = await Start();
            using var admin = new HttpClient { BaseAddress = new Uri(restarted.App.Urls.Single()) };
            string? blocked = null;
            if (obstruct is not null)
            {
                blocked = Assert.Single(Directory.GetFiles(Path.Combine(inboxPath, obstruct)));
                File.Move(blocked, original);
                Directory.CreateDirectory(blocked);
            }
            using var response = await admin.DeleteAsync("/v1/orgs/a");
            Assert.Equal(System.Net.HttpStatusCode.Accepted, response.StatusCode);
            Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("inboxPurgePending").GetBoolean());
            Assert.Null(await records.GetAsync("a"));
            if (blocked is null)
            {
                Assert.Empty(Directory.GetFileSystemEntries(store));
                Assert.False(Directory.Exists(Path.Combine(temp.FullName, "other", "_inbox")));
                Directory.Delete(store);
                Directory.Move(original, store);
            }
            else
            {
                Directory.Delete(blocked);
                File.Move(original, blocked);
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (Directory.EnumerateFiles(Path.Combine(inboxPath, "secrets")).Any())
                await Task.Delay(50, timeout.Token);
            var restored = new JsonDirInboxStore(inboxPath);
            Assert.Null(await restored.GetAsync(scope, "pending"));
            Assert.NotEqual(secret, await restored.GetScopeSecretAsync(scope));
            await restarted.App.StopAsync();
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task ConservationActorPluginWithoutInboxRetiresWithoutSchedulingCleanup()
    {
        const string backend = "test_actor_only_conservation";
        ActorStateStoreFactory.Register(backend, (_, _) => new InMemoryActorStateStore());
        using var registry = new InMemoryOrgRegistryStore();
        await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            Mode = "api", ClusterMode = "none", RegistryStoreOverride = registry, BindHost = "127.0.0.1",
            ProofPolicyOverride = ProofPolicy.UnsafeUnverified, IngressInboxOverride = "auto"
        });
        server.App.Urls.Clear();
        server.App.Urls.Add("http://127.0.0.1:0");
        await server.App.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(server.App.Urls.Single()) };
        var bundleJson = OrgBundle.Build(AorgParser.Parse(Source), Source).ToManifestJson();
        var bindingsToml = $"[actors]\nbackend = \"{backend}\"";
        (await http.PostAsJsonAsync("/v1/orgs/test/deploy", new { bundleJson, bindingsToml })).EnsureSuccessStatusCode();
        Assert.Equal("none", (await registry.GetAsync("test"))!.ConservationInboxLocator);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await http.DeleteAsync("/v1/orgs/test")).StatusCode);
        await server.App.StopAsync();
    }

    [Theory]
    [InlineData("azure_table")]
    [InlineData("cosmos")]
    public void SingleWriterStoresPinBindingsOutsideTheActorsSection(string backend)
    {
        var actorStore = new ActorStoreBindingEntry(backend);
        var bindings = $"[actors]\nbackend = \"{backend}\"";
        var original = ControlPlaneHostBuilder.ConservationStoreId(actorStore, bindings, null);
        var edited = ControlPlaneHostBuilder.ConservationStoreId(actorStore, bindings + "\n[server]\napprovals = \"auto\"", null);
        Assert.NotEqual(original, edited);
    }

    [SmtSolverFact]
    public async Task RendezvousRejectsSingleWriterConservationBeforeDeployment()
    {
        using var registry = new InMemoryOrgRegistryStore();
        await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            Mode = "api", ClusterMode = "rendezvous", BindHost = "127.0.0.1", RegistryStoreOverride = registry,
            PodIp = "127.0.0.1", StaticPeers = [new ClusterPeer("127.0.0.1", "http://127.0.0.1")]
        });
        server.App.Urls.Clear();
        server.App.Urls.Add("http://127.0.0.1:0");
        await server.App.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(server.App.Urls.Single()) };
        var spec = AorgParser.Parse(Source);
        var bundleJson = ProofCertifier.Seal(spec, Source, ProofCertifier.Certify(spec, "induction").Certificate!).ToManifestJson();
        foreach (var backend in new[] { "in_memory", "json_dir", "azure_table", "cosmos" })
        {
            var bindingsToml = $"[actors]\nbackend = \"{backend}\"";
            using var rejected = await http.PostAsJsonAsync("/v1/orgs/example/deploy", new { bundleJson, bindingsToml });
            Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
            Assert.Contains("distributed turn locking", await rejected.Content.ReadAsStringAsync());
            Assert.Null(await registry.GetAsync("example"));
        }
        using var localRegistry = await http.PostAsJsonAsync("/v1/orgs/example/deploy", new
        {
            bundleJson, bindingsToml = "[actors]\nbackend = \"postgres\""
        });
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, localRegistry.StatusCode);
        Assert.Contains("shared PostgreSQL registry", await localRegistry.Content.ReadAsStringAsync());
        Assert.Null(await registry.GetAsync("example"));
        (await http.PostAsJsonAsync("/v1/orgs/example/deploy", new { aorgSource = "org Ordinary {}" })).EnsureSuccessStatusCode();
        await server.App.StopAsync();
    }

    [SmtSolverFact]
    public async Task CertifiedBundleCanOpenServerUiWithoutPretendingToEmitTla()
    {
        var spec = AorgParser.Parse(Source);
        var cert = ProofCertifier.Certify(spec, "induction").Certificate!;
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, ProofCertifier.Seal(spec, Source, cert).ToManifestJson());
            foreach (var mode in new[] { "rendezvous", "orleans" })
            {
                var refused = await Assert.ThrowsAsync<NotSupportedException>(() => ApplianceHostBuilder.BuildAsync(
                    new AutoOrgServerOptions { BundlePath = path, ProofPolicyOverride = ProofPolicy.DevBfs, ClusterMode = mode }));
                Assert.Contains("Standalone clusters", refused.Message);
            }
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                BundlePath = path, ProofPolicyOverride = ProofPolicy.DevBfs, EnableUi = true,
                BindHost = "127.0.0.1"
            });
            server.App.Urls.Clear();
            server.App.Urls.Add("http://127.0.0.1:0");
            await server.App.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri(server.App.Urls.Single()) };
            using var bootstrap = JsonDocument.Parse(await http.GetStringAsync("/api/bootstrap"));
            Assert.Contains("No TLA+ module", bootstrap.RootElement.GetProperty("tlaSource").GetString());
            await server.App.StopAsync();
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task OtherEnginesNeverReportSuccessByOmission()
    {
        var spec = AorgParser.Parse(Source);
        var v = Assert.Single(spec.Verifications);
        Assert.Equal("Unsupported", OrgModelChecker.Verify(spec, v).FailureKind);
        Assert.False(CompositionalVerifier.Verify(spec, v).Passed);
        Assert.False(SymbolicBackends.RunZ3Symbolic(spec, v).Passed);
        Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlaModule(spec, v));
        Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlcConfig(spec, v));
        Assert.False(ProofCertifier.Certify(spec).Passed);
        var stderr = new StringWriter();
        Assert.NotEqual(0, await AorgCliRunner.RunAsync(["verify", Example], TextWriter.Null, stderr));
        Assert.Contains("--backend induction", stderr.ToString());
    }

    [SmtSolverFact]
    public async Task EffectProofDoesNotMaskUnsupportedConservationOrPublishPartialEvidence()
    {
        var source = Source.Replace("actor Sender", """
            tool Audit {
              effect: external_irreversible
              op record(id: Id, amount: Int) -> Str
            }
            actor Sender
            """)
            .Replace(Send, $"call Audit.record(id, d.amount) {Send}")
            .Replace("conservation Balanced:", """
                effect Positive: always on Audit.record(id, amount) from Sender: amount > 0
                conservation Balanced:
                """);
        var spec = AorgParser.Parse(source);
        var block = spec.Verifications.Single();
        Assert.Single(block.EffectList);
        Assert.Single(block.ConservationClaims);
        var bounded = OrgModelChecker.Verify(spec, block.BoundedPart());
        Assert.True(bounded.Passed, bounded.ViolatedProperty);
        Assert.True(bounded.Coverage!.EffectTriggers!["Positive"] > 0);
        Assert.Contains(StaticAnalyzer.Analyze(AorgParser.Parse(source.Replace("Positive:", "Balanced:"))),
            d => d.Code == "AORG030" && d.Message.Contains("ambiguous"));
        var result = ProofCertifier.Certify(spec, "induction");
        Assert.Null(result.Certificate);
        var report = Assert.IsType<InductionReport>(result.FailedInduction);
        Assert.Contains(report.Obligations, o => o is { Kind: "effect", Subject: "Ledger.Positive", Holds: true, FuzzValidated: false });
        Assert.Contains(report.Obligations, o => o is { Kind: "conservation", Status: InductionStatus.Unsupported } &&
            o.Detail.Contains("committed effect"));
        Assert.Throws<OrgBundleIntegrityException>(() => OrgBundle.Build(spec, source).VerifyIntegrity(ProofPolicy.DevBfs));

        var temp = Directory.CreateTempSubdirectory("aorg-conservation-effects-");
        try
        {
            var path = Path.Combine(temp.FullName, "mixed.aorg");
            var package = Path.Combine(temp.FullName, "queries");
            await File.WriteAllTextAsync(path, source);
            var output = new StringWriter();
            Assert.Equal(1, await AorgCliRunner.RunAsync(["prove", path, "--emit-smt", package, "--no-color"], output, output));
            Assert.Contains("[EFFECT] Ledger.Positive: PROVED", output.ToString());
            Assert.Contains("[CONSERVE] Ledger.Balanced: UNSUPPORTED", output.ToString());
            Assert.False(Directory.Exists(package));
        }
        finally { temp.Delete(true); }
    }

    [SmtSolverFact]
    public async Task RankedAndConservationProofsKeepSeparateAssumptionsAndReplayQueries()
    {
        const string source = """
            org Work {
              msg Start(id: Id)
              msg Tick(id: Id)
              actor Job keyed_by(id: Id) {
                state { remaining: Int = 0 reserved: Int = 0 }
                on s: Start from Client {
                  if remaining == 0 && reserved == 0 {
                    remaining = 3 reserved = 3 emit Tick(id) -> Job
                  }
                }
                on t: Tick from Job {
                  if remaining > 0 && reserved > 0 {
                    remaining = remaining - 1 reserved = reserved - 1
                    if remaining > 0 { emit Tick(id) -> Job }
                  }
                }
              }
              verify Jobs {
                bounds { Id: {"A"} MaxWorldInputsPerKey: {1} }
                world_emit Client : Start -> Job
                invariant Paired: always forall j in Job: j.remaining == j.reserved
                conservation Balanced: sum(Job.remaining) == sum(Job.reserved)
                temporal Drains: forall j in Job: whenever j.remaining > 0 eventually j.remaining == 0
                  decreases j.remaining under fair_delivery Tick
              }
            }
            """;
        var spec = AorgParser.Parse(source);
        var result = ProofCertifier.Certify(spec, "induction");
        Assert.True(result.Passed, string.Join("; ", result.Failures));
        var cert = result.Certificate!;
        var rank = Assert.Single(cert.Properties, p => p.Kind == "ranked_response");
        var balance = Assert.Single(cert.Properties, p => p.Kind == "conservation");
        Assert.True(rank is { Result: "proved", FuzzValidated: false, Ranking.FairDelivery: "Tick" });
        Assert.True(balance is { Result: "proved", FuzzValidated: false, Ranking: null });
        Assert.False((balance with { FuzzValidated = true }).IsValidatedUnboundedProof);
        Assert.Contains(cert.Properties, p => p is { Kind: "response", Engine: "bfs", TriggerCount: 1 });
        ProofCertifier.Seal(spec, source, cert).VerifyIntegrity(ProofPolicy.DevBfs);
        var altered = cert with { Properties = cert.Properties.Where(p => p != rank).ToArray() };
        Assert.Throws<OrgBundleIntegrityException>(() => ProofCertifier.Seal(spec, source, altered).VerifyIntegrity(ProofPolicy.DevBfs));
        foreach (var bad in new[] { rank with { Engine = "bfs" }, rank with { Scope = ProofScopes.Bounded },
            rank with { Result = ProofPropertyResults.Violated }, rank with { InductionStatus = "Unknown" },
            rank with { Result = ProofPropertyResults.Skipped, FuzzValidated = null }, rank with { FuzzValidated = true } })
        {
            var invalid = cert with { Properties = cert.Properties.Select(p => p == rank ? bad : p).ToArray() };
            Assert.Throws<OrgBundleIntegrityException>(() => ProofCertifier.Seal(spec, source, invalid).VerifyIntegrity(ProofPolicy.DevBfs));
        }

        var temp = Directory.CreateTempSubdirectory("aorg-mixed-");
        try
        {
            var path = Path.Combine(temp.FullName, "work.aorg");
            var dir = Path.Combine(temp.FullName, "proof");
            await File.WriteAllTextAsync(path, source);
            var output = new StringWriter();
            Assert.Equal(0, await AorgCliRunner.RunAsync(["prove", path, "--emit-smt", dir, "--no-color"], output, output));
            Assert.Contains("[ASSUME] Conservation:", output.ToString());
            Assert.Contains("[ASSUME] Jobs.Drains ranking only:", output.ToString());
            Assert.Contains("[CONSERVE] Jobs.Balanced: PROVED", output.ToString());
            Assert.Contains("[RANK]   Jobs.Drains: PROVED", output.ToString());
            Assert.True(SmtProofArtifacts.Check(spec, dir, 30_000).Passed);
            using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(dir, "manifest.json")));
            var queries = manifest.RootElement.GetProperty("queries").EnumerateArray().ToList();
            Assert.Equal(2, queries.Count(q => q.GetProperty("kind").GetString() == "ranked_response"));
            Assert.Equal(4, queries.Count(q => q.GetProperty("kind").GetString() == "conservation"));

            var guardedSource = source.Replace("remaining = 3", "require true remaining = 3");
            var guarded = AorgParser.Parse(guardedSource);
            var report = InductiveInvariantProver.Prove(guarded);
            Assert.False(report.Passed);
            Assert.Contains(report.Obligations, o => o.Kind == "ranked_response" && o.Status == InductionStatus.Unsupported);
            Assert.Contains(report.Obligations, o => o.Kind == "conservation" && o.Holds);
            var skipped = Assert.IsType<ProofCertificate>(ProofCertifier.Certify(guarded, "induction").Certificate);
            Assert.Contains(skipped.Properties, p => p is { Kind: "ranked_response", Result: "skipped", InductionStatus: "Unsupported" });
            ProofCertifier.Seal(guarded, guardedSource, skipped).VerifyIntegrity(ProofPolicy.DevBfs);
            var rejected = Path.Combine(temp.FullName, "rejected");
            Assert.False(SmtProofArtifacts.Export(guarded, rejected, 30_000).Passed);
            Assert.False(Directory.Exists(rejected));
        }
        finally { temp.Delete(true); }
    }

    [SmtSolverFact]
    public void MixedMonitorsKeepBfsEvidenceSeparateFromConservation()
    {
        var source = Source.Replace("msg Credit", "msg Settled(id: Id, amount: Int) msg Credit")
            .Replace("credited = credited + c.amount", "credited = credited + c.amount emit Settled(id, c.amount) -> External")
            .Replace("conservation Balanced:", """
                temporal Recorded: forall r in Receiver: whenever r.credited > 0 eventually r.credited >= 1 within 0 steps
                temporal Ordered: Settled must_be_preceded_by Credit matching id, amount
                conservation Balanced:
                """);
        var spec = AorgParser.Parse(source);
        var block = spec.Verifications.Single();
        Assert.False(ProofCertifier.Certify(spec, "bfs").Passed);
        var scenario = Assert.Single(InvariantDiscovery.Discover(spec).Scenarios);
        Assert.False(scenario.Complete);
        Assert.Contains(ConservationDecl.RequiresInduction, scenario.Failure);
        Assert.Empty(scenario.Monitors);
        Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlaModule(spec, block));
        Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlcConfig(spec, block.BoundedPart()));
        var result = ProofCertifier.Certify(spec, "induction");
        Assert.True(result.Passed, string.Join("; ", result.Failures));
        var cert = result.Certificate!;
        Assert.Equal(2, cert.Coverage.PropertiesChecked);
        Assert.Collection(cert.Properties,
            p => Assert.True(p is { Kind: "response", TriggerCount: > 0, Result: "proved", Engine: "bfs", IsUnbounded: false }),
            p => Assert.True(p is { Kind: "precedence", TriggerCount: > 0, Result: "proved", Engine: "bfs", IsUnbounded: false }),
            p => Assert.True(p is { Kind: "conservation", FuzzValidated: false, Result: "proved", IsUnbounded: true }));
        Assert.Equal(2, cert.Engines.Single(e => e.Name == "induction").BoundedOnly!.Count);
        var loaded = OrgBundle.FromManifestJson(ProofCertifier.Seal(spec, source, cert).ToManifestJson(), ProofPolicy.DevBfs);
        Assert.True(loaded.Spec.Verifications.Single().HasMonitors);
        Assert.Single(loaded.Spec.Verifications.Single().ConservationClaims);
        foreach (var kind in new[] { "response", "precedence", "conservation" })
        {
            var incomplete = cert with { Properties = cert.Properties.Where(p => p.Kind != kind).ToList() };
            Assert.Throws<OrgBundleIntegrityException>(() => ProofCertifier.Seal(spec, source, incomplete).VerifyIntegrity(ProofPolicy.DevBfs));
        }
        foreach (var bad in new[] { cert.Properties[0] with { Result = ProofPropertyResults.Violated },
            cert.Properties[0] with { Result = ProofPropertyResults.Skipped }, cert.Properties[0] with { Engine = "induction" } })
        {
            var inconsistent = cert with { Properties = [bad, .. cert.Properties.Skip(1)] };
            Assert.Throws<OrgBundleIntegrityException>(() => ProofCertifier.Seal(spec, source, inconsistent).VerifyIntegrity(ProofPolicy.DevBfs));
        }
        foreach (var incomplete in new[]
        {
            cert with { Exhaustive = false },
            cert with { Coverage = cert.Coverage with { Truncated = true } },
            cert with { Coverage = cert.Coverage with { PropertiesChecked = 1 } },
            cert with { Coverage = cert.Coverage with { ExploredStates = cert.Coverage.ExploredStates + 1 } }
        })
            Assert.Throws<OrgBundleIntegrityException>(() => ProofCertifier.Seal(spec, source, incomplete).VerifyIntegrity(ProofPolicy.DevBfs));
        foreach (var name in new[] { "Ordered", "Recorded" })
            Assert.Contains(StaticAnalyzer.Analyze(AorgParser.Parse(source.Replace("Balanced:", $"{name}:"))), d => d.Code == "AORG030");
        var failed = ProofCertifier.Certify(AorgParser.Parse(source.Replace("r.credited >= 1", "r.credited < 0")), "induction");
        Assert.Equal("TemporalDeadline", failed.FailedModel!.Value.Report.FailureKind);
        Assert.Null(failed.Certificate);
    }

    [SmtSolverFact]
    public async Task CliAndBundleBindTheUnboundedClaimWithoutStrictCredit()
    {
        var output = new StringWriter();
        Assert.Equal(0, await AorgCliRunner.RunAsync(["prove", Example, "--json"], output, TextWriter.Null));
        using var json = JsonDocument.Parse(output.ToString());
        Assert.True(json.RootElement.GetProperty("SolverQueries").GetInt32() >= 2);
        Assert.Equal("Proved", json.RootElement.GetProperty("Obligations")[0].GetProperty("Status").GetString());
        Assert.False(json.RootElement.GetProperty("Obligations")[0].GetProperty("FuzzValidated").GetBoolean());

        var spec = AorgParser.Parse(Source);
        var result = ProofCertifier.Certify(spec, "induction");
        Assert.True(result.Passed, string.Join("; ", result.Failures));
        var cert = result.Certificate!;
        var proof = Assert.Single(cert.Properties, p => p.Kind == "conservation");
        Assert.Equal("Ledger.Balanced", $"{proof.Verify}.{proof.Name}");
        Assert.True(proof.IsUnbounded);
        Assert.False(proof.FuzzValidated);
        Assert.Equal("Proved", proof.InductionStatus);
        Assert.Contains("in_transit(Credit.amount)", proof.Detail);
        var induction = Assert.Single(cert.Engines, e => e.Name == "induction");
        Assert.False(induction.FuzzValidatedFragment);
        foreach (var extra in new[] { induction, induction with { Passed = false }, induction with { Completed = false } })
        {
            var conflicting = cert with { Engines = [.. cert.Engines, extra] };
            Assert.Throws<OrgBundleIntegrityException>(() => ProofCertifier.Seal(spec, Source, conflicting).VerifyIntegrity(ProofPolicy.DevBfs));
        }
        Assert.Contains(cert.StrictFormalBlockers(), b => b.Contains("conservation"));
        var bundle = ProofCertifier.Seal(spec, Source, cert);
        var manifest = bundle.ToManifestJson();
        var loaded = OrgBundle.FromManifestJson(manifest, ProofPolicy.DevBfs);
        Assert.Equal("Balanced", Assert.Single(loaded.Spec.Verifications[0].ConservationClaims).Name);
        Assert.Throws<OrgBundleIntegrityException>(() => loaded.VerifyIntegrity(ProofPolicy.StrictFormal));
        Assert.Throws<OrgBundleIntegrityException>(() => ProofCertifier.Seal(spec, Source, cert with { Properties = [] })
            .VerifyIntegrity(ProofPolicy.DevBfs));
        foreach (var extra in new[] { proof, proof with { Result = "violated" }, proof with { Result = "skipped" },
                     proof with { Name = "Unexpected" } })
        {
            var duplicate = cert with { Properties = [.. cert.Properties, extra] };
            Assert.Throws<OrgBundleIntegrityException>(() => ProofCertifier.Seal(spec, Source, duplicate).VerifyIntegrity(ProofPolicy.DevBfs));
        }
        var contradictory = cert with { Properties = [proof with { InductionStatus = "NotInductive" }] };
        Assert.Throws<OrgBundleIntegrityException>(() => ProofCertifier.Seal(spec, Source, contradictory).VerifyIntegrity(ProofPolicy.DevBfs));
        foreach (var field in new[] { "engines", "properties" })
        {
            var malformed = JsonNode.Parse(manifest)!;
            var entries = malformed["attestation"]!["certificate"]![field]!.AsArray();
            entries.Add((JsonNode?)null);
            Assert.Throws<OrgBundleIntegrityException>(() => OrgBundle.FromManifestJson(malformed.ToJsonString(), ProofPolicy.DevBfs));
            var candidate = OrgBundle.FromManifestJson(malformed.ToJsonString(), ProofPolicy.UnsafeUnverified);
            Assert.False(candidate.CanHotSwapFrom(loaded, ProofPolicy.DevBfs, out _));
        }

        var altered = AorgParser.Parse(Source.Replace("in_transit(Credit.amount)", "in_transit(Debit.amount)"));
        Assert.NotEqual(cert.LawSha256, OrgBundle.ComputeHashes(altered).LawSha256);
        Assert.NotEqual(cert.AbstractionSha256, OrgBundle.ComputeAbstractionSha256(altered));
        Assert.NotEqual(cert.IrSha256, OrgBundle.ComputeIrSha256(altered));
        Assert.Equal("REDEPLOY_REQUIRED", StateMigrator.ClassifyUpgrade(spec, altered).Classification);
        var old = spec with { Verifications = [spec.Verifications[0] with { Conservations = null }] };
        Assert.NotEqual(cert.ContractSha256, OrgBundle.ComputeHashes(old).ContractSha256);
        Assert.DoesNotContain("\"conservations\"", OrgBundle.Build(old, "").ToManifestJson());
    }

    [SmtSolverFact]
    public async Task ArtifactsReplayEachHandlerAndRejectMissingOrUnprovedConservation()
    {
        var temp = Directory.CreateTempSubdirectory("conservation-smt-");
        try
        {
            var dir = Path.Combine(temp.FullName, "proof");
            var output = new StringWriter();
            Assert.Equal(0, await AorgCliRunner.RunAsync(["prove", Example, "--emit-smt", dir], output, output));
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json")));
            var queries = manifest.RootElement.GetProperty("queries").EnumerateArray().ToList();
            Assert.Equal(["Sender/handler0", "Sender/handler0", "Receiver/handler0", "Receiver/handler0"],
                queries.Select(q => q.GetProperty("site").GetString()));
            Assert.Equal(["sat", "unsat", "sat", "unsat"], queries.Select(q => q.GetProperty("expected").GetString()));
            Assert.All(queries, q =>
            {
                Assert.Equal("conservation", q.GetProperty("kind").GetString());
                Assert.Equal("Ledger.Balanced", q.GetProperty("subjects")[0].GetString());
            });
            Assert.Equal(0, await AorgCliRunner.RunAsync(
                ["verify", Example, "--backend", "induction", "--check-smt", dir], output, output));
            Assert.Contains("[SMT] Checked", output.ToString());
            File.Delete(Path.Combine(dir, queries.Last().GetProperty("file").GetString()!));
            Assert.Throws<InvalidDataException>(() => SmtProofArtifacts.Check(AorgParser.Parse(Source), dir, 30_000));

            var rejected = Path.Combine(temp.FullName, "rejected");
            Assert.False(SmtProofArtifacts.Export(AorgParser.Parse(Source.Replace(Retry, "")), rejected, 30_000).Passed);
            var empty = AorgParser.Parse("""
                org Empty {
                  actor Store { state { x: Int = 0 y: Int = 0 } }
                  verify V { conservation Equal: sum(Store.x) == sum(Store.y) }
                }
                """);
            Assert.Throws<NotSupportedException>(() => SmtProofArtifacts.Export(empty, rejected, 30_000));
            Assert.False(Directory.Exists(rejected));
        }
        finally { temp.Delete(true); }
    }

    [SmtSolverFact]
    public void AnyUnbalancedLocalDeltaFailsEvenBeyondTheBfsBounds()
    {
        foreach (var (from, to) in new[]
        {
            (Send, ""), (Send, Send + ", Receiver"), (Send, Send + " " + Send),
            (Send, "emit Credit(d.destination, d.amount - 1) -> Receiver"),
            (Retry, ""), (Retry, "require false"), (Retry, Retry + " require false"),
            (Fits, "true"), (Fits, "c.amount > 0"),
            ("credited = credited + c.amount", "credited = credited + 1"),
            ("debited: Int = 0", "debited: Int = 1")
        })
        {
            var ob = Prove(Source.Replace(from, to));
            Assert.True(ob.Status == InductionStatus.NotInductive, $"{from} -> {to}: {ob}");
            if (from == Fits || to.Contains("require false")) Assert.Contains("rollback", ob.Detail);
        }
        var lost = AorgParser.Parse(Source.Replace(Retry, ""));
        var failed = ProofCertifier.Certify(lost, "induction");
        Assert.Contains(failed.Failures, f => f.Contains("CONSERVATION FAIL"));
        Assert.Equal(InductionStatus.NotInductive, Assert.Single(failed.FailedInduction!.Obligations).Status);
    }

    [SmtSolverFact]
    public void RejectsOpenTransitAndUnmodeledSteps()
    {
        foreach (var (from, to) in new[]
        {
            ("from Sender | Receiver", "from Sender | Receiver | Client"),
            ("from Sender | Receiver", "from Receiver"),
            ("world_emit Client: Debit -> Sender", "world_emit Client: Credit -> Receiver"),
            (Send, "emit Credit(d.destination, d.amount) -> External"),
            ("require d.amount > 0", ""), (Send, "emit Credit(d.destination) -> Receiver"),
            (Retry, "stash_until false"), ("actor Receiver", "reentrant actor Receiver"),
            ("conservation Balanced:", "invariant Cap: always forall r in Receiver: r.credited < 42 conservation Balanced:"),
            ("debited: Int = 0", "debited: Int = 0.0")
        })
        {
            var ob = Prove(Source.Replace(from, to));
            Assert.True(ob.Status == InductionStatus.Unsupported, $"{from} -> {to}: {ob}");
        }
    }

    [SmtSolverFact]
    public void AFullInt32ModulusOfExtraEmissionsIsNotZero()
    {
        var source = Source.Replace(Send, """
            emit Credit(d.destination, 2147483647) -> Receiver, Receiver
            emit Credit(d.destination, 2) -> Receiver
            """).Replace("debited = debited + d.amount", "");
        var spec = AorgParser.Parse(source);
        var sender = spec.Actors.Single(a => a.Name == "Sender");
        var envelope = new OrgEnvelope("1", "c", "Client", "Sender", "Debit",
            new Dictionary<string, object?> { ["id"] = "a", ["destination"] = "x", ["amount"] = 1 });
        var result = Assert.IsType<Committed>(new OrgStepKernel(spec)
            .BeginTurn(sender, "a", ActorInstanceState.CreateInitial(sender), envelope).Advance());
        Assert.Equal(1L << 32, result.Outbox.OfType<EmitMessageOutbox>().Sum(e => (long)(int)e.Payload["amount"]!));
        Assert.Equal(InductionStatus.NotInductive, Prove(source).Status);
    }

    [SmtSolverFact]
    public void SupportsMultipleStagesAndSignedNonzeroDefaultsWithoutAssumingKeysCoincide()
    {
        var source = Source.Replace("msg Credit", "msg Hop(id: Id, n: Int) msg Credit")
            .Replace(Send, "emit Hop(d.destination, d.amount) -> Relay")
            .Replace("actor Receiver", """
                actor Relay keyed_by(id: Id) {
                  state { a: Int = 5 b: Int = 5 }
                  on h: Hop from Sender { emit Credit(id, h.n) -> Receiver }
                }
                actor Receiver
                """)
            .Replace("from Sender | Receiver", "from Relay | Receiver")
            .Replace("sum(Sender.debited)", "sum(Sender.debited) + sum(Relay.a)")
            .Replace("sum(Receiver.credited)", "sum(Receiver.credited) + sum(Relay.b) + in_transit(Hop.n)");
        Assert.Equal(InductionStatus.Proved, Prove(source).Status);
        Assert.Equal(InductionStatus.NotInductive, Prove(source.Replace("id, h.n", "id, -h.n")).Status);
    }

    [SmtSolverFact]
    public void ExactGhostTotalsMatchKernelAcrossKeysOverflowRollbackAndReplay()
    {
        // Remove the producer's overflow guard: checked overflow after staging an emit discards both.
        var source = Source.Replace(Send, "").Replace("require debited <= 2147483647 - d.amount", Send);
        Assert.Equal(InductionStatus.Proved, Prove(source).Status);
        var spec = AorgParser.Parse(source);
        var kernel = new OrgStepKernel(spec);
        var states = new Dictionary<(string Actor, string Key), ActorInstanceState>();
        var pending = new List<OrgEnvelope>();
        int seq = 0;

        StepOutcome Deliver(OrgEnvelope env)
        {
            var actor = spec.Actors.Single(a => a.Name == env.Target);
            var msg = spec.Messages.Single(m => m.Name == env.MsgType);
            env = env with { Payload = OrgValueTypes.CoercePayload(env.Payload, msg) };
            var key = OrgStepKernel.ResolveEntityKey(actor, env.Payload);
            var state = states.GetValueOrDefault((actor.Name, key)) ?? ActorInstanceState.CreateInitial(actor);
            var outcome = kernel.BeginTurn(actor, key, state, env).Advance();
            if (outcome is Committed commit)
            {
                states[(actor.Name, key)] = commit.NewState;
                foreach (var e in commit.Outbox.OfType<EmitMessageOutbox>())
                    pending.Add(new OrgEnvelope((++seq).ToString(), "c", actor.Name, e.Target, e.MsgType, e.Payload));
            }
            long Total(string name, string field) => states.Where(s => s.Key.Actor == name).Sum(s => (long)(int)s.Value.Fields[field]!);
            Assert.Equal(Total("Sender", "debited"), Total("Receiver", "credited") + pending.Sum(e => (long)(int)e.Payload["amount"]!));
            return outcome;
        }

        StepOutcome Submit(string id, string to, object? amount) => Deliver(new OrgEnvelope((++seq).ToString(), "c",
            "Client", "Sender", "Debit", new Dictionary<string, object?> { ["id"] = id, ["destination"] = to, ["amount"] = amount }));
        OrgEnvelope Take(int i)
        {
            var e = pending[i];
            pending.RemoveAt(i);
            return e;
        }

        Assert.IsType<Committed>(Submit("a", "x", int.MaxValue));
        Assert.IsType<ContractViolation>(Submit("a", "x", 1));
        Assert.IsType<GuardBlocked>(Submit("b", "x", int.MinValue));
        Assert.IsType<ContractViolation>(Submit("b", "x", null));
        Assert.Throws<OrgValueTypeException>(() => Submit("b", "x", 1L + int.MaxValue));
        Assert.IsType<Committed>(Submit("b", "x", 2));
        Assert.IsType<Committed>(Submit("c", "y", 7));
        var first = Take(2);
        Assert.IsType<Committed>(Deliver(first));
        Assert.IsType<DuplicateEnvelopeIgnored>(Deliver(first));
        Assert.IsType<Committed>(Deliver(Take(0)));
        Assert.IsType<Committed>(Deliver(Take(0)));
        Assert.Equal("Receiver", Assert.Single(pending).Sender);
        Assert.Equal(2, pending[0].Payload["amount"]);
    }
}
