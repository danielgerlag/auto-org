using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

[Collection(nameof(SerialTimingCollection))]
[Trait("Category", "CertificationFault")]
public sealed class RuntimeEventCertificationFaultTests
{
    [Theory]
    [InlineData("unpriced", "10.1")]
    [InlineData("unlimited-tokens", "10.1")]
    [InlineData("extra-hop", "15.8,15.13")]
    [InlineData("wrong-role", "15.1")]
    [InlineData("bad-latency", "15.6")]
    public async Task Maf_engine_faults_fail_the_affected_checks(string fault, string ids)
    {
        await using var adapter = new FaultyLimitsAdapter(fault);
        await CheckAsync(adapter, ids, fault);
    }

    [PythonLangGraphVenvFact]
    public async Task LangGraph_requires_budget_enforcement_escalations_and_flight_records()
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "tck_event_fault.py"));
        foreach (var (fault, ids) in new[] { ("budget", "10.1"), ("escalation", "15.1,15.3,15.4,15.10"), ("recorder", "15.5") })
        {
            await using var adapter = new StdioRuntimeTckAdapter($"\"{PythonLangGraphVenvFactAttribute.PythonPath}\" \"{script}\" {fault}");
            await CheckAsync(adapter, ids, fault);
        }
    }

    private static async Task CheckAsync(IRuntimeTckAdapter adapter, string ids, string fault)
    {
        var report = await RuntimeCertificationHarness.RunAsync(adapter, ids.Split('.')[0]);
        Assert.Equal(0, report.NotRunChecks);
        var failures = Assert.Single(report.Suites).Checks.Where(c => !c.Passed).ToList();
        Assert.Equal(ids.Split(','), failures.Select(c => c.Id));
        Assert.All(failures, c => Assert.Contains(fault switch
        {
            "unlimited-tokens" => "model calls=4",
            "recorder" => "missing: ACTOR_DEDUP",
            "bad-latency" => "\"latencyMs\":-1",
            "extra-hop" => "DELIVERY_MAX_HOPS_EXCEEDED",
            "wrong-role" => "Deputy:EV:ModelError:",
            "escalation" => "escalations=[]",
            _ => "\"id\":\"B\""
        }, c.Detail));
    }

    private sealed class FaultyLimitsAdapter(string fault) : DotNetRuntimeTckAdapter
    {
        protected override OrgFabricEngine CreateEventsEngine(OrgBundle bundle, OrgRuntimeConfig cfg, IEnumerable<IOrgToolAdapter> tools)
        {
            if (fault == "unpriced")
                cfg = cfg with { ToolBindings = null };
            if (fault == "extra-hop" && cfg.DeliveryBinding is { MaxHops: 2 } delivery)
                cfg = cfg with { DeliveryBinding = delivery with { MaxHops = 3 } };
            if (fault == "wrong-role" && cfg.ModelTiers["worker"].Deployment == "tck-reject")
            {
                var source = bundle.RawSource.Replace("role Lead sla", "role Deputy sla 1h timeout expire\nrole Lead sla")
                    .Replace("escalates Lead", "escalates Deputy");
                bundle = OrgBundle.Build(AorgParser.Parse(source), source, bundle.Attestation);
            }
            var engine = base.CreateEventsEngine(bundle, cfg, tools);
            if (fault == "unlimited-tokens")
                engine.Budgets.UpdateRules(bundle.Spec.Budgets.Select(b => b with { MaxTokensPerCorrelation = null }).ToList());
            if (fault == "bad-latency")
                engine.OnSignal += signal =>
                {
                    if (signal.Data is FlightEvent { EventKind: "EXTERNAL_IN" } flight)
                        engine.AddFlights([flight with { LatencyMs = -1 }]);
                };
            return engine;
        }
    }
}
