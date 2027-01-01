using AutoOrg.Runtime;
using AutoOrg.Runtime.Orleans;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Xunit;

namespace AutoOrg.Tests;

public sealed partial class OrleansOutboxParityTests
{
    [Theory]
    [InlineData("Desk")]
    [InlineData("Queue")]
    [InlineData("Relay")]
    public async Task ExternalDeliveryAwaitsSubscribersAndRetriesWithTheSameEnvelope(string target)
    {
        var bundle = TunableBundle("1.0.0", "0.8");
        var config = TunableConfig();
        await using var engine = TunableEngine(bundle, config);
        var clock = new Clock();
        using var silo = TunableSilo(engine, config, time: clock);
        var attempts = new List<ExternalOutputEvent>();
        engine.DeliverExternalOutput += async (output, _) =>
        {
            await Task.Yield();
            attempts.Add(output);
            if (attempts.Count == 1) throw new IOException("broker unavailable");
        };

        await silo.StartAsync();
        try
        {
            var grains = silo.Services.GetRequiredService<IGrainFactory>();
            var actor = bundle.Spec.Actors.Single(a => a.Name == target);
            var input = new OrleansEnvelopeDto
            {
                EnvelopeId = "score", CorrelationId = "corr", InboxRootEnvelopeId = "root",
                Sender = "Client", Target = target, MsgType = "Score",
                PayloadJson = new() { ["id"] = "\"K\"", ["risk"] = "0.7" }
            };
            if (actor.IsStateless)
            {
                Task<string> SendAsync() => OrleansOrgRouter.DeliverAsync(grains, actor, "K", input);
                await Assert.ThrowsAsync<IOException>(SendAsync);
                Assert.Empty(engine.GetExternalOutputs());
                Assert.Equal("Committed", await SendAsync());
            }
            else
            {
                var grain = OrleansOrgRouter.GetStatefulActor(grains, actor, "K");
                var commit = await grain.CommitEnvelopeAsync(input);
                Assert.True(commit.HasPendingWork);
                await Assert.ThrowsAsync<IOException>(grain.FlushPendingOutboxAsync);
                Assert.Empty(engine.GetExternalOutputs());
                clock.Elapsed += TimeSpan.FromSeconds(1);
                await grain.FlushPendingOutboxAsync();
                Assert.Empty((await grain.InspectStateAsync()).PendingOutbox);
            }

            var delivered = Assert.Single(engine.GetExternalOutputs());
            Assert.Equal("root", delivered.RootEnvelopeId);
            Assert.Equal("corr", delivered.CorrelationId);
            Assert.False(string.IsNullOrEmpty(delivered.EnvelopeId));
            Assert.Equal([delivered.EnvelopeId, delivered.EnvelopeId], attempts.Select(a => a.EnvelopeId));
        }
        finally { await silo.StopAsync(); }
    }
}
