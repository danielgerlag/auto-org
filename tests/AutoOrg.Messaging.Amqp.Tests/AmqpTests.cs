using Amqp;
using Amqp.Framing;
using AutoOrg.Core;
using Xunit;

namespace AutoOrg.Messaging.Amqp.Tests;

public class AmqpTests
{
    private static IMessagingProviderFactory Factory =>
        MessagingProviders.Discover([typeof(AmqpProviderFactory).Assembly])["amqp"];

    [Fact]
    public void InvalidBrokerFailsBeforeOpeningConnection() =>
        Assert.Throws<ArgumentException>(() => Factory.Create(new("bus", "amqp",
            new Dictionary<string, string> { ["url"] = "http://localhost" })));

    [Fact]
    public async Task MissingIdIsRejectedWithoutAdmission()
    {
        using var delivery = new Message("body");
        var called = false;
        var result = await AmqpProvider.AdmitAsync(delivery, "queue", (_, _) =>
        {
            called = true;
            return Task.FromResult(AdmissionDisposition.Accept);
        }, default);
        Assert.False(called);
        Assert.Equal(AdmissionDisposition.Reject, result);
    }

    [Fact]
    public async Task BinaryIdSurvivesAdmissionFailure()
    {
        using var delivery = new Message("body") { Properties = new Properties() };
        delivery.Properties.SetMessageId(new byte[] { 0, 255 });
        BrokerMessage? seen = null;
        var result = await AmqpProvider.AdmitAsync(delivery, "queue", (message, _) =>
        {
            seen = message;
            throw new IOException();
        }, default);
        Assert.Equal(AdmissionDisposition.Retry, result);
        Assert.Equal("AP8=", seen?.Id);
        Assert.Equal("body"u8.ToArray(), seen?.Body);
    }

    private sealed class ArtemisFactAttribute : FactAttribute
    {
        public ArtemisFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AUTOORG_AMQP_URL")))
                Skip = "Set AUTOORG_AMQP_URL to run against Artemis.";
        }
    }

    [ArtemisFact]
    public async Task ReleasedMessageReturnsButAcceptedMessageDoesNot()
    {
        var options = new Dictionary<string, string> { ["address"] = "autoorg-dotnet" };
        var input = new MessagingInput("in", "bus", "Event", "target", "sender", options);
        var output = new MessagingOutput("out", "bus", "Event", options);
        await using var provider = Factory.Create(new("bus", "amqp", new Dictionary<string, string>
        {
            ["url"] = Environment.GetEnvironmentVariable("AUTOORG_AMQP_URL")!
        }));
        var sent = new BrokerMessage(Guid.NewGuid().ToString(), [0, 255],
            new Dictionary<string, string> { ["kind"] = "test" },
            new Dictionary<string, string> { ["correlation_id"] = "trace", ["subject"] = "event" }, "group");
        var seen = new List<BrokerMessage>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        foreach (var message in new[] { sent, sent with { Id = "marker" } })
        {
            await provider.SendAsync(output, message, timeout.Token);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            await provider.RunAsync(input, (incoming, _) =>
            {
                seen.Add(incoming);
                if (seen.Count == 1) return Task.FromResult(AdmissionDisposition.Retry);
                stop.Cancel();
                return Task.FromResult(AdmissionDisposition.Accept);
            }, stop.Token);
        }
        Assert.Equal([sent.Id, sent.Id, "marker"], seen.Select(m => m.Id));
        Assert.All(seen, m =>
        {
            Assert.Equal(sent.Body, m.Body);
            Assert.Equal(sent.Key, m.Key);
            Assert.Equal("test", m.Headers["kind"]);
            Assert.Equal("autoorg-dotnet", m.Metadata["address"]);
            Assert.Equal("trace", m.Metadata["correlation_id"]);
            Assert.Equal("event", m.Metadata["subject"]);
        });
    }
}
