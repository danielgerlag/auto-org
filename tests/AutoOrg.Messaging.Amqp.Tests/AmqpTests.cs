using System.Security.Authentication;
using Amqp;
using Amqp.Framing;
using AutoOrg.Core;
using Xunit;

namespace AutoOrg.Messaging.Amqp.Tests;

public class AmqpTests
{
    private static IMessagingProviderFactory Factory =>
        MessagingProviders.Discover([typeof(AmqpProviderFactory).Assembly])["amqp"];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SilentPeerCannotBlockHandshakeOrShutdown(bool cancel)
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource();
        var address = new Address($"amqp://guest:guest@{listener.LocalEndpoint}");
        var pending = AmqpProviderFactory.ConnectAsync(address, TimeSpan.FromSeconds(cancel ? 30 : 2), stop.Token);
        using var peer = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        if (cancel) stop.Cancel();
        var error = await Record.ExceptionAsync(() => pending.WaitAsync(TimeSpan.FromSeconds(8)));
        if (cancel) Assert.IsAssignableFrom<OperationCanceledException>(error);
        else Assert.Contains("handshake timed out", Assert.IsType<TimeoutException>(error).Message);
    }

    [Fact]
    public void InvalidBrokerFailsBeforeOpeningConnection() =>
        Assert.Throws<OrgBindingsValidationException>(() => Factory.Create(new("bus", "amqp",
            new Dictionary<string, string> { ["url"] = "http://localhost" })));

    [Fact]
    public void ValidationChecksBothEndpointsAndCreditBeforeStartup()
    {
        var options = new Dictionary<string, string>();
        var connection = new MessagingConnection("bus", "amqp", options);
        Assert.Throws<OrgBindingsValidationException>(() => Factory.Validate(connection, [], []));
        options["url"] = "amqp://localhost";
        var endpoint = new Dictionary<string, string>();
        var input = new MessagingInput("in", "bus", "Event", "target", "sender", endpoint);
        var output = new MessagingOutput("out", "bus", "Event", endpoint);
        Assert.Throws<OrgBindingsValidationException>(() => Factory.Validate(connection, [input], []));
        Assert.Throws<OrgBindingsValidationException>(() => Factory.Validate(connection, [], [output]));
        endpoint["address"] = "queue";
        endpoint["credit"] = "0";
        Assert.Throws<OrgBindingsValidationException>(() => Factory.Validate(connection, [input], []));
        endpoint["credit"] = "16";
        Factory.Validate(connection, [input], [output]);
    }

    [Theory]
    [InlineData(false, "amqp:connection:forced")]
    [InlineData(true, "connection setup interrupted")]
    public async Task DisconnectRetriesButUnauthorizedAccessStopsConsumer(bool cancelledHandshake, string expected)
    {
        var warnings = new List<string>();
        var attempts = 0;
        await using var provider = new AmqpProvider(_ =>
        {
            if (++attempts == 1)
            {
                if (cancelledHandshake) throw new OperationCanceledException();
                throw new AmqpException("amqp:connection:forced", "maintenance");
            }
            throw new AmqpException("amqp:unauthorized-access", "denied");
        }, warnings.Add);
        var input = new MessagingInput("in", "bus", "Event", "target", "sender",
            new Dictionary<string, string> { ["address"] = "queue" });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var error = await Assert.ThrowsAsync<AmqpException>(() =>
            provider.RunAsync(input, (_, _) => throw new InvalidOperationException(), timeout.Token));
        Assert.Contains("denied", error.Message);
        Assert.Equal(2, attempts);
        Assert.Contains(expected, Assert.Single(warnings));
    }

    [Fact]
    public async Task UnclassifiedHandshakeCancellationsExhaustRetries()
    {
        var warnings = new List<string>();
        await using var provider = new AmqpProvider(_ => throw new OperationCanceledException(), warnings.Add);
        var input = new MessagingInput("in", "bus", "Event", "target", "sender",
            new Dictionary<string, string> { ["address"] = "queue" });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.RunAsync(input, (_, _) => throw new InvalidOperationException(), timeout.Token));
        Assert.Contains("TLS", error.Message);
        Assert.Equal(2, warnings.Count);
    }

    [Fact]
    public async Task WrappedTlsFailureIsReportedWithoutRetry()
    {
        var warnings = new List<string>();
        var tlsError = new AuthenticationException("TLS certificate mismatch");
        await using var provider = new AmqpProvider(_ => throw new OperationCanceledException(
            "handshake cancelled", new IOException("connection failed", tlsError)), warnings.Add);
        var input = new MessagingInput("in", "bus", "Event", "target", "sender",
            new Dictionary<string, string> { ["address"] = "queue" });
        var error = await Assert.ThrowsAsync<AuthenticationException>(() =>
            provider.RunAsync(input, (_, _) => throw new InvalidOperationException(), default));
        Assert.Same(tlsError, error);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task ShutdownDuringHandshakeDoesNotReconnect()
    {
        using var stop = new CancellationTokenSource();
        var warnings = new List<string>();
        await using var provider = new AmqpProvider(token =>
        {
            stop.Cancel();
            throw new OperationCanceledException(token);
        }, warnings.Add);
        var input = new MessagingInput("in", "bus", "Event", "target", "sender",
            new Dictionary<string, string> { ["address"] = "queue" });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.RunAsync(input, (_, _) => throw new InvalidOperationException(), stop.Token));
        Assert.Empty(warnings);
    }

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
    public async Task CleanCloseDuringAdmissionSurvivesInterruptedReconnectsAndConsumesRedelivery()
    {
        var options = new Dictionary<string, string> { ["address"] = "autoorg-dotnet" };
        var input = new MessagingInput("in", "bus", "Event", "target", "sender", options);
        var output = new MessagingOutput("out", "bus", "Event", options);
        var broker = new Address(Environment.GetEnvironmentVariable("AUTOORG_AMQP_URL")!);
        var warnings = new List<string>();
        var connections = new List<Connection>();
        var interruptions = 0;
        await using var provider = new AmqpProvider(async token =>
        {
            // Once the sender and first receiver have connected, simulate a broker restart.
            if (connections.Count == 2 && interruptions < 3)
            {
                interruptions++;
                throw new OperationCanceledException();
            }
            var connection = await new ConnectionFactory().CreateAsync(broker, token);
            connections.Add(connection);
            return connection;
        }, warnings.Add);
        var sent = new BrokerMessage(Guid.NewGuid().ToString(), [1],
            new Dictionary<string, string>(), new Dictionary<string, string>());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await provider.SendAsync(output, sent, stop.Token);
        var seen = new List<string>();
        await provider.RunAsync(input, async (incoming, _) =>
        {
            seen.Add(incoming.Id);
            // Complete a clean broker close handshake before settlement.
            if (seen.Count == 1) await connections[^1].CloseAsync();
            else stop.Cancel();
            return AdmissionDisposition.Accept;
        }, stop.Token);
        Assert.Equal([sent.Id, sent.Id], seen);
        Assert.Equal(3, interruptions);
        Assert.Equal(4, warnings.Count);
        Assert.Equal(3, connections.Count);
    }

    [ArtemisFact]
    public async Task ReleasedMessageReturnsButAcceptedMessageDoesNot()
    {
        var options = new Dictionary<string, string> { ["address"] = "autoorg-dotnet" };
        var input = new MessagingInput("in", "bus", "Event", "target", "sender", options);
        var output = new MessagingOutput("out", "bus", "Event", options);
        var broker = new Address(Environment.GetEnvironmentVariable("AUTOORG_AMQP_URL")!);
        var connections = new List<Connection>();
        await using var provider = new AmqpProvider(async token =>
        {
            var connection = await new ConnectionFactory().CreateAsync(broker, token);
            connections.Add(connection);
            return connection;
        }, Console.Error.WriteLine);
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
        // Two receiver runs share one long-lived output connection.
        Assert.Equal(3, connections.Count);
        Assert.False(connections[0].IsClosed);
        await provider.DisposeAsync();
        Assert.All(connections, connection => Assert.True(connection.IsClosed));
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
