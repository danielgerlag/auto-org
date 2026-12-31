using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Orleans;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>Shared workspaces when the actors are grains and the agents run in the silo's engine.</summary>
public sealed partial class OrleansOutboxParityTests
{
    private static OrgRuntimeConfig WorkspaceConfig(string root, OrgBundle bundle, string tool = "repo", string other = "repo", string builder = "repo", string reviewer = "repo")
        => OrgRuntimeConfig.FromParsed(OrgBindingsLoader.Parse(SharedWorkspaceLockTests.BindingsToml(
            root, new() { ["Builder"] = builder, ["Reviewer"] = reviewer }, tool, otherWorkspace: other)), bundle.Spec, null);

    [Fact]
    public async Task GrainToolWaitsForTheAgentThatHoldsItsWorkspace()
    {
        var root = Directory.CreateTempSubdirectory("aorg-ws-").FullName;
        var bundle = SharedWorkspaceLockTests.Bundle;
        var config = WorkspaceConfig(root, bundle);
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        await using (var engine = SharedWorkspaceLockTests.CreateEngine(config, bundle, async _ => { entered.SetResult(); await release.Task; }, threads: null))
        {
            using var silo = TunableSilo(engine, config);
            await silo.StartAsync();
            try
            {
                var building = SharedWorkspaceLockTests.Submit(engine, "Builder", "Build");
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var gate = bundle.Spec.Actors.Single(a => a.Name == "Gate");
                var check = OrleansOrgRouter.DeliverAsync(silo.Services.GetRequiredService<IGrainFactory>(), gate, "k", new OrleansEnvelopeDto
                {
                    EnvelopeId = "e2", CorrelationId = "other", Sender = "Client", Target = "Gate", MsgType = "Check", PayloadJson = new() { ["id"] = "\"k\"" }
                });
                var finishedWhileHeld = await Task.WhenAny(check, Task.Delay(500)) == check;
                release.SetResult();
                await building.WaitAsync(TimeSpan.FromSeconds(10));

                Assert.Equal("Committed", await check.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.False(finishedWhileHeld);
            }
            finally
            {
                release.TrySetResult();
                await silo.StopAsync();
            }
        }
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task GrainRefusesABundleWhoseAgentsCouldDeadlockWithTheRunningOnes()
    {
        var root = Directory.CreateTempSubdirectory("aorg-ws-").FullName;
        // Each bundle is fine alone, but Builder locks left then right, and the next bundle's Reviewer right then left.
        var running = SharedWorkspaceLockTests.WithTools(("Builder", "Shell"));
        var next = SharedWorkspaceLockTests.WithTools(("Reviewer", "Other"));
        var config = WorkspaceConfig(root, running, "right", "left", "left", "right");
        await using (var engine = SharedWorkspaceLockTests.CreateEngine(config, running, _ => Task.CompletedTask, threads: null))
        {
            using var silo = TunableSilo(engine, config);
            await silo.StartAsync();
            try
            {
                var grain = silo.Services.GetRequiredService<IGrainFactory>().GetGrain<IOrgActorGrain>("Gate::k");
                var refused = await Assert.ThrowsAsync<OrgBindingsValidationException>(() => grain.MigrateStateAsync(next.ToManifestJson()));
                Assert.Contains("left -> right -> left", refused.Message);
                Assert.True(string.IsNullOrEmpty((await grain.InspectStateAsync()).ActiveBundleJson));
            }
            finally { await silo.StopAsync(); }
        }
        Directory.Delete(root, recursive: true);
    }
}
