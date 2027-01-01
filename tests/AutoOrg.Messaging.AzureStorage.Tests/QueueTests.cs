using AutoOrg.Core;
using Azure;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using Xunit;

namespace AutoOrg.Messaging.AzureStorage.Tests;

public class QueueTests
{
    private static readonly BrokerMessage Message = new("logical", """{"amount":42}"""u8.ToArray(),
        new Dictionary<string, string> { ["kind"] = "request" }, new Dictionary<string, string>(), "group");

    private static MessagingInput Input(Dictionary<string, string> options) =>
        new("in", "storage", "Request", "worker", "external", options);

    [Theory]
    [InlineData("visibilty_timeout_seconds", "5")]
    [InlineData("visibility_timeout_seconds", "0")]
    [InlineData("max_dequeue_count", "abc")]
    [InlineData("queue", "orders_backup")]
    [InlineData("queue", "ab")]
    [InlineData("queue", "-orders")]
    [InlineData("poison_queue", "Uppercase")]
    [InlineData("poison_queue", "orders--bad")]
    [InlineData("poison_queue", "orders-")]
    [InlineData("poison_queue", "source")]
    [InlineData("envelope", "yes")]
    public void InvalidInputNamesOptionAtStartup(string key, string value)
    {
        var connection = new MessagingConnection("storage", "azure-storage",
            new Dictionary<string, string> { ["connection_string"] = "UseDevelopmentStorage=true" });
        var input = Input(new() { ["queue"] = "source", [key] = value });
        var error = Assert.Throws<OrgBindingsValidationException>(() => new AzureStorageFactory().Validate(connection, [input], []));
        Assert.Contains(key, error.Message);
    }

    [Fact]
    public void ValidatesOutputAndDerivedPoisonQueueLengths()
    {
        var factory = new AzureStorageFactory();
        var connection = new MessagingConnection("storage", "azure-storage",
            new Dictionary<string, string> { ["connection_string"] = "UseDevelopmentStorage=true" });
        var options = new Dictionary<string, string> { ["queue"] = new string('a', 63) };
        var output = new MessagingOutput("out", "storage", "Request", options);
        factory.Validate(connection, [], [output]);
        Assert.Contains("poison_queue", Assert.Throws<OrgBindingsValidationException>(
            () => factory.Validate(connection, [Input(options)], [])).Message);
        options["queue"] += "a";
        Assert.Throws<OrgBindingsValidationException>(() => factory.Validate(connection, [], [output]));
    }

    [Fact]
    public void MalformedConnectionDoesNotExposeValue()
    {
        var connection = new MessagingConnection("storage", "azure-storage",
            new Dictionary<string, string> { ["connection_string"] = "secret" });
        var error = Assert.Throws<OrgBindingsValidationException>(() => new AzureStorageFactory().Create(connection));
        Assert.Contains("connection_string", error.Message);
        Assert.DoesNotContain("secret", error.Message);
    }

    [Fact]
    public async Task RawModeRefusesUnsupportedFieldsBeforeSending()
    {
        var service = new Service();
        await using var provider = new AzureStorageProvider(service);
        var output = new MessagingOutput("out", "storage", "Request", new Dictionary<string, string> { ["queue"] = "source" });
        foreach (var message in new[] { Message with { Key = null }, Message with { Headers = new Dictionary<string, string>() } })
            await Assert.ThrowsAsync<ArgumentException>(() => provider.SendAsync(output, message, default));
        Assert.Empty(service.Source.Sent);
    }

    [Theory]
    [InlineData("{}", 1, AdmissionDisposition.Accept, true, false)]
    [InlineData("{}", 1, AdmissionDisposition.Retry, false, false)]
    [InlineData("{}", 1, AdmissionDisposition.Reject, true, true)]
    [InlineData("{}", 5, AdmissionDisposition.Retry, true, true)]
    [InlineData("bad JSON", 1, AdmissionDisposition.Accept, true, true)]
    [InlineData("{}", 6, AdmissionDisposition.Accept, true, true)]
    [InlineData("{}", 1, null, false, false)]
    public async Task Settlement(string text, int count, AdmissionDisposition? result, bool deleted, bool poisoned)
    {
        var service = new Service();
        using var stop = new CancellationTokenSource();
        service.Source.Next = QueuesModelFactory.QueueMessage("physical", "receipt", BinaryData.FromString(text), count);
        service.Source.Stop = stop;
        var warnings = new List<string>();
        await using var provider = new AzureStorageProvider(service, warnings.Add);
        int calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.RunAsync(
            Input(new() { ["queue"] = "source" }), (_, _) =>
            {
                calls++;
                return Task.FromResult(result ?? throw new IOException());
            }, stop.Token));
        Assert.Equal(text == "{}" && count <= 5 ? 1 : 0, calls);
        Assert.Equal(deleted, service.Source.Deleted);
        if (poisoned)
        {
            var warning = Assert.Single(warnings);
            Assert.Contains("physical", warning);
            Assert.Contains("from 'source' to poison queue 'source-poison'", warning);
            Assert.Contains(count >= 5 ? "max_dequeue_count" : text == "{}" ? "admission rejected" : "invalid JSON", warning);
        }
        else Assert.DoesNotContain(warnings, w => w.Contains("poison queue"));
        Assert.Equal(poisoned ? new[] { text } : Array.Empty<string>(), service.Poison.Sent);
    }

    [Fact]
    public async Task ConsumerReportsStatusAndCodeWithoutResponseContent()
    {
        var service = new Service();
        var failure = new RequestFailedException(404, "private response\nheaders", "QueueNotFound", null);
        service.Source.ReceiveError = failure;
        await using var provider = new AzureStorageProvider(service);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.RunAsync(
            Input(new() { ["queue"] = "source" }), (_, _) => throw new InvalidOperationException(), default));
        Assert.Contains("404", error.Message);
        Assert.Contains("QueueNotFound", error.Message);
        Assert.DoesNotContain("private", error.Message);
        Assert.DoesNotContain("headers", error.Message);
        Assert.Same(failure, error.InnerException);
    }

    [Fact]
    public async Task PoisonSendFailureLeavesSourceUnsettled()
    {
        var service = new Service();
        service.Source.Next = QueuesModelFactory.QueueMessage("physical", "receipt", BinaryData.FromString("{}"), 1);
        service.Poison.Fail = true;
        await using var provider = new AzureStorageProvider(service);
        await Assert.ThrowsAsync<IOException>(() => provider.RunAsync(Input(new() { ["queue"] = "source" }),
            (_, _) => Task.FromResult(AdmissionDisposition.Reject), default));
        Assert.False(service.Source.Deleted);
    }

    private sealed class Service : QueueServiceClient
    {
        public FakeQueue Source { get; } = new();
        public FakeQueue Poison { get; } = new();
        public override QueueClient GetQueueClient(string queueName) => queueName == "source" ? Source : Poison;
    }

    private sealed class FakeQueue : QueueClient
    {
        public RequestFailedException? ReceiveError;
        public QueueMessage? Next;
        public CancellationTokenSource? Stop;
        public bool Deleted;
        public bool Fail;
        public List<string> Sent { get; } = [];

        public override Task<Response<QueueMessage>> ReceiveMessageAsync(TimeSpan? visibilityTimeout, CancellationToken cancellationToken)
        {
            if (ReceiveError != null) throw ReceiveError;
            if (Next is null)
            {
                Stop!.Cancel();
                throw new OperationCanceledException(cancellationToken);
            }
            var message = Next;
            Next = null;
            return Task.FromResult(Response.FromValue(message, null!));
        }

        public override Task<Response<SendReceipt>> SendMessageAsync(string messageText, CancellationToken cancellationToken)
        {
            if (Fail) throw new IOException();
            Sent.Add(messageText);
            var receipt = QueuesModelFactory.SendReceipt("copy", default, default, "copy-receipt", default);
            return Task.FromResult(Response.FromValue(receipt, null!));
        }

        public override Task<Response> DeleteMessageAsync(string messageId, string popReceipt, CancellationToken cancellationToken)
        {
            Assert.Equal(("physical", "receipt"), (messageId, popReceipt));
            Deleted = true;
            return Task.FromResult<Response>(null!);
        }
    }

    private sealed class AzuriteTheoryAttribute : TheoryAttribute
    {
        public AzuriteTheoryAttribute()
        {
            if (Environment.GetEnvironmentVariable("AUTOORG_AZURITE") != "1") Skip = "Set AUTOORG_AZURITE=1 to use Azurite.";
        }
    }

    [AzuriteTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RedeliveryKeepsIdentityUntilAccept(bool envelope)
    {
        const string connection = "UseDevelopmentStorage=true";
        var factory = MessagingProviders.Discover([typeof(AzureStorageFactory).Assembly])["azure-storage"];
        await using var provider = factory.Create(new("storage", factory.Provider,
            new Dictionary<string, string> { ["connection_string"] = connection }));
        var queue = new QueueClient(connection, $"test-{Guid.NewGuid():N}");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await queue.CreateAsync(cancellationToken: stop.Token);
        try
        {
            var options = new Dictionary<string, string> { ["queue"] = queue.Name, ["envelope"] = envelope.ToString() };
            var sent = envelope ? Message : Message with { Headers = new Dictionary<string, string>(), Key = null };
            await provider.SendAsync(new("out", "storage", "Request", options), sent, stop.Token);
            options["visibility_timeout_seconds"] = "1";
            List<BrokerMessage> seen = [];
            var run = provider.RunAsync(Input(options), (message, _) =>
            {
                seen.Add(message);
                return Task.FromResult(seen.Count == 1 ? AdmissionDisposition.Retry : AdmissionDisposition.Accept);
            }, stop.Token);
            try
            {
                while (!run.IsCompleted && (await queue.GetPropertiesAsync(stop.Token)).Value.ApproximateMessagesCount != 0)
                    await Task.Delay(100, stop.Token);
            }
            finally
            {
                stop.Cancel();
                try { await run; }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
            Assert.Equal(0, (await queue.GetPropertiesAsync()).Value.ApproximateMessagesCount);
            Assert.Equal(2, seen.Count);
            Assert.Equal(seen[0].Id, seen[1].Id);
            Assert.Equal(envelope ? sent.Id : seen[1].Metadata["message_id"], seen[1].Id);
            Assert.Equal("2", seen[1].Metadata["dequeue_count"]);
            Assert.Equal(sent.Body, seen[1].Body);
            Assert.Equal(sent.Headers, seen[1].Headers);
            Assert.Equal(sent.Key, seen[1].Key);
        }
        finally { await queue.DeleteAsync(); }
    }
}
