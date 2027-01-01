using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Server;
using AutoOrg.Verify;
using Microsoft.Extensions.AI;
using Orleans;
using Orleans.Runtime;
using Orleans.Storage;

namespace AutoOrg.Tests;

[Collection(nameof(SerialTimingCollection))]
[Trait("Category", "CertificationFault")]
public sealed class OrleansCertificationFaultTests
{
    [Theory]
    [InlineData("recovery", "forget", "O1.1", "Committed")]
    [InlineData("recovery", "wrong-key", "O1.2", "replacement")]
    [InlineData("recovery", "reorder", "O1.3", "\"second\",\"first\"")]
    [InlineData("upgrade", "stale-law", "O2.1 O2.2", "\"current\":\"2\"")]
    [InlineData("upgrade", "stale-grants", "O2.2", "\"before\",\"after\"")]
    [InlineData("policy", "trust-unsigned", "O3.1 O3.2 O3.3", "accepted")]
    [InlineData("decisions", "unbound", "O4.1 O4.2", "Desk:Auto")]
    [InlineData("decisions", "live-shadow", "O4.2", "shadow-call")]
    [InlineData("decisions", "no-recorder", "O4.3", "missing recording")]
    [InlineData("limits", "uncapped", "O5.1", "\"waiting\":[]")]
    [InlineData("hops", "extra-hop", "O6.1 O6.2", "hop 4")]
    [InlineData("agents", "share-tool", "O7.1", "\"first\":[\"k: Two\"]")]
    [InlineData("agents", "swallow-error", "O7.2", "\"errors\":0")]
    [InlineData("budget", "free-tools", "O8.1", "\"A\",\"B\",\"C\"")]
    [InlineData("retry", "long-window", "O9.1 O9.2 O9.4", "\"late\",\"late\"")]
    public async Task Detects_a_broken_silo(string suite, string fault, string ids, string symptom)
    {
        await using var adapter = new BrokenSilo(fault);
        var report = await OrleansCertificationHarness.RunAsync(adapter, CancellationToken.None, suite);
        var failed = Assert.Single(report.Suites).Checks.Where(c => !c.Passed).ToArray();
        Assert.Equal(0, report.NotRunChecks);
        Assert.False(report.Passed);
        Assert.Equal(ids, string.Join(" ", failed.Select(c => c.Id)));
        var actual = failed[0].Detail.Split(", got ", 2).Last();
        Assert.True(actual.Contains(symptom, StringComparison.Ordinal), actual);
    }

    // Change dependencies before the grain runs. Neither the adapter response nor the harness is intercepted.
    private sealed class BrokenSilo(string fault) : OrleansCertificationAdapter
    {
        protected override OrgRuntimeConfig Bindings(OrgRuntimeConfig config) => fault switch
        {
            "free-tools" => config with { ToolBindings = null },
            "unbound" => config with { TunableOverrides = null },
            "no-recorder" => config with { TelemetryBinding = null },
            "uncapped" => config with { DeliveryBinding = null },
            "extra-hop" => config with { DeliveryBinding = new(MaxHops: 3) },
            "long-window" => config with { DeliveryBinding = new(FailureWindowHours: 24) },
            _ => config
        };

        protected override OrleansActorSettings Settings(OrgBundle bundle, OrgRuntimeConfig config, ProofPolicy policy, ProofTrustOptions trust, TimeProvider time)
            => base.Settings(bundle, config, fault == "trust-unsigned" ? ProofPolicy.UnsafeUnverified : policy, trust, time);

        protected override IGrainStorage Storage() => new BrokenStore(fault);

        private sealed class BrokenStore(string fault) : SnapshotStore
        {
            public override async Task ReadStateAsync<T>(string name, GrainId id, IGrainState<T> state)
            {
                await base.ReadStateAsync(name, id, state);
                if (!state.RecordExists || state.State is not OrleansActorRecord record) return;
                switch (fault)
                {
                    case "forget": record.ProcessedEnvelopeIds.Clear(); break;
                    case "wrong-key" when record.PendingOutbox.Count > 0: record.PendingOutbox[0].IdempotencyKey = "replacement"; break;
                    case "reorder": record.PendingOutbox.Reverse(); break;
                    case "stale-law": record.ActiveBundleJson = null; break;
                    case "stale-grants":
                        var bundle = OrgBundle.FromManifestJson(record.ActiveBundleJson!, ProofPolicy.UnsafeUnverified);
                        var source = bundle.RawSource.Replace("Trail: read", "Trail: append | read");
                        record.ActiveBundleJson = OrgBundle.Build(AorgParser.Parse(source), source).ToManifestJson();
                        break;
                }
            }
        }

        protected override void ConfigureEngine(OrgFabricEngine engine)
        {
            if (fault != "live-shadow") return;
            engine.OnSignal += signal =>
            {
                if (signal.Data is FlightEvent { EventKind: "SHADOW_DIVERGED" } e)
                    engine.ExecutePreCommitEffectAsync(e.CorrelationId, "Desk", "Desk",
                        new InvokePreCommitToolEffect("Lookup", "peek", new Dictionary<string, object?> { ["id"] = "shadow-call" }))
                        .GetAwaiter().GetResult();
            };
        }

        private IList<AITool>? _firstTools;

        protected override IChatClient Model(string agent, IList<AITool> tools)
        {
            if (fault == "share-tool")
            {
                if (agent == "One") _firstTools = tools;
                if (agent == "Two") tools = _firstTools!;
            }
            var model = base.Model(agent, tools);
            return fault == "swallow-error" && agent == "Worker" ? new SwallowError(model) : model;
        }

        private sealed class SwallowError(IChatClient inner) : DelegatingChatClient(inner)
        {
            public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            {
                try { return await base.GetResponseAsync(messages, options, cancellationToken); }
                catch (HttpRequestException) { return new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")); }
            }
        }
    }
}
