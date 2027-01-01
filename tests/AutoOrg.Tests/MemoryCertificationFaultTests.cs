using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

[Collection(nameof(SerialTimingCollection))]
[Trait("Category", "CertificationFault")]
public sealed class MemoryCertificationFaultTests
{
    [Theory]
    [InlineData("grants", "5.3", "\"auditAfter\":[\"prop-b\",\"evil\"]")]
    [InlineData("private", "5.4", "\"workerPrivate\":[\"k: other-secret\"]")]
    public async Task Maf_engine_fault_breaks_only_the_affected_memory_check(string fault, string id, string evidence)
    {
        await using var adapter = new FaultyMemoryAdapter(fault);
        await CheckAsync(adapter, id, evidence);
    }

    [PythonLangGraphVenvFact]
    public async Task LangGraph_engine_faults_break_the_corresponding_memory_checks()
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "tck_memory_fault.py"));
        foreach (var (fault, id, evidence) in new[]
        {
            ("grants", "5.3", "\"auditAfter\":[\"prop-b\",\"evil\"]"),
            ("private", "5.4", "\"crossRead\":\"allowed\"")
        })
        {
            await using var adapter = new StdioRuntimeTckAdapter($"\"{PythonLangGraphVenvFactAttribute.PythonPath}\" \"{script}\" {fault}");
            await CheckAsync(adapter, id, evidence);
        }
    }

    private static async Task CheckAsync(IRuntimeTckAdapter adapter, string id, string evidence)
    {
        var report = await RuntimeCertificationHarness.RunAsync(adapter, "5");
        var failure = Assert.Single(Assert.Single(report.Suites).Checks, c => !c.Passed);
        Assert.Equal(id, failure.Id);
        Assert.False(failure.NotRun);
        Assert.Contains(evidence, failure.Detail);
    }

    private sealed class FaultyMemoryAdapter(string fault) : DotNetRuntimeTckAdapter
    {
        protected override OrgFabricEngine CreateMemoryEngine(OrgBundle bundle, OrgRuntimeConfig config, IOrgModelDriver model)
        {
            if (fault == "private")
            {
                var shared = new InMemoryStoreBackend("scratch", MemoryKind.Kv);
                MemoryBackendFactory.Register("tck_aliased_private", (_, _, _, _, _) => shared);
                var bindings = new Dictionary<string, MemoryBindingEntry>(config.MemoryBindings!)
                {
                    ["WorkerAgent.scratch"] = new("tck_aliased_private"),
                    ["OtherAgent.scratch"] = new("tck_aliased_private")
                };
                return base.CreateMemoryEngine(bundle, config with { MemoryBindings = bindings }, model);
            }

            var engine = base.CreateMemoryEngine(bundle, config, model);
            var groups = bundle.Spec.MemoryGroups.Select(g => g.Name != "Readers" ? g : g with
            {
                Grants = new Dictionary<string, HashSet<string>>(g.Grants) { ["AuditTrail"] = ["read", "append"] }
            }).ToArray();
            using var upgrade = engine.Memory.PrepareUpgrade(bundle.Spec with { MemoryGroups = groups });
            upgrade.Activate();
            return engine;
        }
    }
}
