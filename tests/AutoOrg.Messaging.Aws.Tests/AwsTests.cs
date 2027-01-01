using System.Text.Json;
using Amazon.Runtime;
using Amazon.SimpleNotificationService;
using Amazon.SQS;
using Amazon.SQS.Model;
using AutoOrg.Core;
using Xunit;
using Sns = Amazon.SimpleNotificationService.Model;

namespace AutoOrg.Messaging.Aws.Tests;

public class AwsTests
{
    private const string Local = "http://127.0.0.1:5019";
    private static readonly BasicAWSCredentials Credentials = new("test", "test");
    private static AmazonSQSConfig Config() => new() { ServiceURL = Local, AuthenticationRegion = "us-east-1" };
    private static AmazonSimpleNotificationServiceClient TopicClient() =>
        new(Credentials, new AmazonSimpleNotificationServiceConfig { ServiceURL = Local, AuthenticationRegion = "us-east-1" });
    private static MessagingInput Source(string name) =>
        new("in", "cloud", "Event", "Actor", "External", new Dictionary<string, string> { ["queue"] = name });
    private static readonly BrokerMessage Outbound = new("logical", """{"value":42}"""u8.ToArray(),
        new Dictionary<string, string> { ["trace"] = "abc" }, new Dictionary<string, string>(), "group");

    private sealed class Stub(CancellationTokenSource stop) : AmazonSQSClient(Credentials, Config())
    {
        public string? Deleted;
        public bool NoRedrive;
        public bool ConfirmTransfer;
        public bool Expired;
        public int Polls;
        public int? BatchSize;
        public int Lookups;
        public TaskCompletionSource<GetQueueUrlResponse>? SlowQueue;
        public AmazonSQSException? SendError;
        public SendMessageRequest? Sent;
        public override Task<GetQueueUrlResponse> GetQueueUrlAsync(string queueName, CancellationToken token)
        {
            Interlocked.Increment(ref Lookups);
            if (queueName == "slow" && SlowQueue != null) return SlowQueue.Task.WaitAsync(token);
            return Task.FromResult(new GetQueueUrlResponse { QueueUrl = Local + "/" + queueName });
        }
        public override Task<GetQueueAttributesResponse> GetQueueAttributesAsync(string url, List<string> names, CancellationToken token) =>
            Task.FromResult(new GetQueueAttributesResponse { Attributes = NoRedrive ? null : new()
            {
                ["RedrivePolicy"] = """{"deadLetterTargetArn":"arn:aws:sqs:us-east-1:123456789012:dead"}"""
            } });
        public override Task<GetQueueUrlResponse> GetQueueUrlAsync(GetQueueUrlRequest request, CancellationToken token) =>
            Task.FromResult(new GetQueueUrlResponse { QueueUrl = Local + "/" + request.QueueName });
        public override Task<ReceiveMessageResponse> ReceiveMessageAsync(ReceiveMessageRequest request, CancellationToken token)
        {
            BatchSize = request.MaxNumberOfMessages;
            if (++Polls > 1)
            {
                stop.Cancel();
                return Task.FromResult(new ReceiveMessageResponse());
            }
            return Task.FromResult(new ReceiveMessageResponse
            {
                Messages = [new Message { MessageId = "external", Body = "{}", ReceiptHandle = "attempt" }]
            });
        }
        public override Task<DeleteMessageResponse> DeleteMessageAsync(string url, string receipt, CancellationToken token)
        {
            Deleted = receipt;
            if (Expired) throw new ReceiptHandleIsInvalidException("expired");
            return Task.FromResult(new DeleteMessageResponse());
        }
        public override Task<SendMessageResponse> SendMessageAsync(SendMessageRequest request, CancellationToken token)
        {
            if (SendError != null) throw SendError;
            Sent = request;
            return Task.FromResult(new SendMessageResponse { MessageId = ConfirmTransfer ? "confirmed" : null });
        }
    }

    [Theory]
    [InlineData(AdmissionDisposition.Retry, false, false)]
    [InlineData(AdmissionDisposition.Accept, false, true)]
    [InlineData(AdmissionDisposition.Reject, true, false)]
    [InlineData(AdmissionDisposition.Reject, false, false)]
    public async Task OnlyAcceptOrConfirmedTransferDeletes(AdmissionDisposition result, bool confirm, bool expired)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sqs = new Stub(stop) { ConfirmTransfer = confirm, Expired = expired };
        await using var provider = new AwsProvider(sqs, TopicClient());
        BrokerMessage? seen = null;
        await provider.RunAsync(Source("queue"), (item, _) =>
        {
            seen = item;
            return Task.FromResult(result);
        }, stop.Token);
        Assert.Equal("external", seen?.Id);
        Assert.Equal(2, sqs.Polls);
        Assert.Equal(result == AdmissionDisposition.Accept || confirm ? "attempt" : null, sqs.Deleted);
        if (result == AdmissionDisposition.Reject)
        {
            Assert.Equal(Local + "/dead", sqs.Sent?.QueueUrl);
            Assert.Equal("external", sqs.Sent?.MessageAttributes["autoorg-id"].StringValue);
        }
        else Assert.Null(sqs.Sent);
    }

    [Fact]
    public async Task DiscoveryFifoAndConfirmation()
    {
        var factories = MessagingProviders.Discover([typeof(AwsMessagingProviderFactory).Assembly]);
        Assert.IsType<AwsMessagingProviderFactory>(factories["aws"]);
        using var stop = new CancellationTokenSource();
        var sqs = new Stub(stop);
        await using var provider = new AwsProvider(sqs, TopicClient());
        var output = new MessagingOutput("out", "cloud", "Event", new Dictionary<string, string> { ["queue"] = "q.fifo" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.SendAsync(output, Outbound, stop.Token));
        Assert.Equal("group", sqs.Sent?.MessageGroupId);
        Assert.Equal("ac7f39a1e0b7bcd03a4d2c83b773ae28ba3befa34bbfd0341e3fef15dfdfad84", sqs.Sent?.MessageDeduplicationId);
        Assert.Equal("logical", sqs.Sent?.MessageAttributes["autoorg-id"].StringValue);
        Assert.Equal("abc", sqs.Sent?.MessageAttributes["trace"].StringValue);
    }

    private sealed class TopicStub() : AmazonSimpleNotificationServiceClient(Credentials,
        new AmazonSimpleNotificationServiceConfig { ServiceURL = Local, AuthenticationRegion = "us-east-1" })
    {
        public Sns.PublishRequest? Sent;
        public override Task<Sns.PublishResponse> PublishAsync(Sns.PublishRequest request, CancellationToken token)
        {
            Sent = request;
            return Task.FromResult(new Sns.PublishResponse { MessageId = "published" });
        }
    }

    private static MessagingOutput Destination(string name, string type = "queue") =>
        new("out", "cloud", "Event", new Dictionary<string, string> { [type] = name });

    [Fact]
    public async Task EmptyAttributesAreOmittedForQueuesAndTopics()
    {
        using var stop = new CancellationTokenSource();
        var sqs = new Stub(stop) { ConfirmTransfer = true };
        var sns = new TopicStub();
        await using var provider = new AwsProvider(sqs, sns);
        var message = Outbound with
        {
            Headers = new Dictionary<string, string> { ["empty"] = "", ["valid"] = "abc" }, Key = ""
        };
        await provider.SendAsync(Destination("q"), message, stop.Token);
        await provider.SendAsync(Destination("topic", "topic_arn"), message, stop.Token);
        Assert.Equal(2, sqs.Sent!.MessageAttributes.Count);
        Assert.Equal(2, sns.Sent!.MessageAttributes.Count);
        Assert.Equal("abc", sqs.Sent.MessageAttributes["valid"].StringValue);
        Assert.Equal("abc", sns.Sent.MessageAttributes["valid"].StringValue);
        Assert.Equal("logical", sqs.Sent.MessageAttributes["autoorg-id"].StringValue);
        Assert.Equal("logical", sns.Sent.MessageAttributes["autoorg-id"].StringValue);
        await Assert.ThrowsAsync<ArgumentException>(() => provider.SendAsync(Destination("q.fifo"), message, stop.Token));
    }

    [Fact]
    public async Task OutputUrlIsCachedUntilQueueDisappears()
    {
        using var stop = new CancellationTokenSource();
        var sqs = new Stub(stop) { ConfirmTransfer = true };
        await using var provider = new AwsProvider(sqs, TopicClient());
        Task Send(string name) => provider.SendAsync(Destination(name), Outbound, stop.Token);
        await Send("a");
        await Send("b");
        await Send("a");
        Assert.Equal(Local + "/a", sqs.Sent!.QueueUrl);
        Assert.Equal(2, sqs.Lookups);
        sqs.SendError = new QueueDoesNotExistException("queue disappeared", ErrorType.Sender,
            "AWS.SimpleQueueService.NonExistentQueue", "request-id", System.Net.HttpStatusCode.BadRequest);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Send("a"));
        Assert.Same(sqs.SendError, failure.InnerException);
        Assert.Contains("QueueDoesNotExistException", failure.Message);
        Assert.Contains("AWS.SimpleQueueService.NonExistentQueue", failure.Message);
        Assert.Contains("HTTP 400", failure.Message);
        Assert.Contains("queue disappeared", failure.Message);
        sqs.SendError = null;
        await Send("b");
        Assert.Equal(2, sqs.Lookups);
        await Send("a");
        Assert.Equal(3, sqs.Lookups);
    }

    [Theory]
    [InlineData("in", null, 1)]
    [InlineData("in", "10", 10)]
    [InlineData("in", "4", 4)]
    [InlineData("in.fifo", null, 1)]
    public async Task PollSizeRespectsQueueTypeAndConfiguration(string queue, string? size, int expected)
    {
        using var stop = new CancellationTokenSource();
        var sqs = new Stub(stop);
        await using var provider = new AwsProvider(sqs, TopicClient());
        var options = new Dictionary<string, string> { ["queue"] = queue };
        if (size != null) options["max_messages"] = size;
        await provider.RunAsync(Source(queue) with { Options = options },
            (_, _) => Task.FromResult(AdmissionDisposition.Accept), stop.Token);
        Assert.Equal(expected, sqs.BatchSize);
    }

    [Fact]
    public void BadBindingsFailBeforeOpeningClients()
    {
        var factory = new AwsMessagingProviderFactory();
        var connection = new MessagingConnection("cloud", "aws", new Dictionary<string, string> { ["region"] = "us-east-1" });
        Assert.Throws<OrgBindingsValidationException>(() =>
            factory.Validate(connection with { Options = new Dictionary<string, string>() }, [], []));
        foreach (var type in new[] { "queue", "topic_arn" })
        {
            var fifo = Destination("out.fifo", type);
            Assert.Throws<OrgBindingsValidationException>(() => factory.Validate(connection, [], [fifo]));
            factory.Validate(connection, [], [fifo with { Key = new MessageValue("payload.id") }]);
        }
        var input = Source("in") with { Options = new Dictionary<string, string> { ["queue"] = "in", ["max_messages"] = "11" } };
        Assert.Throws<OrgBindingsValidationException>(() => factory.Validate(connection, [input], []));
    }

    [Theory]
    [InlineData(false, 9)]
    [InlineData(true, 8)]
    public void CustomHeaderLimitIncludesIdAndOptionalKey(bool keyed, int maximum)
    {
        var factory = new AwsMessagingProviderFactory();
        var connection = new MessagingConnection("cloud", "aws", new Dictionary<string, string> { ["region"] = "us-east-1" });
        var headers = Enumerable.Range(0, maximum).ToDictionary(i => $"h{i}", _ => new MessageValue(null, "v"));
        var output = Destination("out") with { Headers = headers, Key = keyed ? new MessageValue("payload.id") : null };
        factory.Validate(connection, [], [output]);
        headers.Add("extra", new MessageValue(null, "v"));
        Assert.Throws<OrgBindingsValidationException>(() => factory.Validate(connection, [], [output]));
    }

    [Fact]
    public async Task FatalConsumerFailureIdentifiesInputQueueAndRegion()
    {
        using var stop = new CancellationTokenSource();
        await using var provider = new AwsProvider(new Stub(stop) { NoRedrive = true }, TopicClient());
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.RunAsync(
            Source("orders") with { Name = "incoming" }, (_, _) => Task.FromResult(AdmissionDisposition.Accept), stop.Token));
        Assert.Contains("incoming", failure.Message);
        Assert.Contains("orders", failure.Message);
        Assert.Contains("us-east-1", failure.Message);
        Assert.Contains("redrive policy", failure.Message);
        Assert.IsType<InvalidOperationException>(failure.InnerException);
    }

    [Theory]
    [InlineData("queue")]
    [InlineData("topic_arn")]
    public async Task FifoGroupLimitsApplyToLiteralAndMappedKeys(string type)
    {
        using var stop = new CancellationTokenSource();
        var sqs = new Stub(stop) { ConfirmTransfer = true };
        var sns = new TopicStub();
        await using var provider = new AwsProvider(sqs, sns);
        var factory = new AwsMessagingProviderFactory();
        var connection = new MessagingConnection("cloud", "aws", new Dictionary<string, string> { ["region"] = "us-east-1" });
        var output = Destination("result.fifo", type);
        foreach (var invalid in new[] { "", "has space", "é", new string('a', 129) })
        {
            Assert.Throws<OrgBindingsValidationException>(() =>
                factory.Validate(connection, [], [output with { Key = new MessageValue(null, invalid) }]));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                provider.SendAsync(output, Outbound with { Key = invalid }, stop.Token));
        }
        Assert.Equal(0, sqs.Lookups);
        Assert.Null(sns.Sent);
        var valid = new string('a', 126) + "!~";
        factory.Validate(connection, [], [output with { Key = new MessageValue(null, valid) }]);
        await provider.SendAsync(output, Outbound with { Key = valid }, stop.Token);
        Assert.Equal(valid, sqs.Sent?.MessageGroupId ?? sns.Sent?.MessageGroupId);
    }

    [Fact]
    public async Task OnlySendsToTheSameQueueWaitForItsLookup()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sqs = new Stub(stop) { ConfirmTransfer = true, SlowQueue = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var provider = new AwsProvider(sqs, TopicClient());
        Task Send(string queue) => provider.SendAsync(Destination(queue), Outbound, stop.Token);
        var first = Send("slow");
        var second = Send("slow");
        await Send("fast");
        Assert.Equal(Local + "/fast", sqs.Sent!.QueueUrl);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        sqs.SlowQueue.SetResult(new GetQueueUrlResponse { QueueUrl = Local + "/slow" });
        await Task.WhenAll(first, second);
        Assert.Equal(2, sqs.Lookups);
    }

    [Theory]
    [InlineData("queue")]
    [InlineData("topic_arn")]
    public async Task ValidateAwsAttributeNamesAtStartupAndBeforePublishing(string type)
    {
        using var stop = new CancellationTokenSource();
        var sqs = new Stub(stop) { ConfirmTransfer = true };
        var sns = new TopicStub();
        await using var provider = new AwsProvider(sqs, sns);
        var factory = new AwsMessagingProviderFactory();
        var connection = new MessagingConnection("cloud", "aws", new Dictionary<string, string> { ["region"] = "us-east-1" });
        var output = Destination("result", type);
        void Validate(string name) => factory.Validate(connection, [], [output with
        {
            Headers = new Dictionary<string, MessageValue> { [name] = new(null, "value") }
        }]);
        foreach (var name in new[] { "", "autoorg-id", "autoorg-key", "aws.trace", "AmAzOn.id", "résumé",
            "tr ace", ".trace", "trace.", "tr..ace", new string('a', 257) })
        {
            Assert.Throws<OrgBindingsValidationException>(() => Validate(name));
            var message = Outbound with { Headers = new Dictionary<string, string> { [name] = "value" } };
            await Assert.ThrowsAsync<ArgumentException>(() => provider.SendAsync(output, message, stop.Token));
        }
        Assert.Equal(0, sqs.Lookups);
        Assert.Null(sns.Sent);
        Validate("aws-trace.id_1");
        Validate(new string('a', 256));
    }

    private sealed class MotoFactAttribute : FactAttribute
    {
        public MotoFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("AUTOORG_TEST_MOTO") != "1") Skip = "Requires local Moto";
        }
    }

    private sealed class LocalQueue(CancellationTokenSource polling) : AmazonSQSClient(Credentials, Config())
    {
        public CancellationTokenSource Polling { get; set; } = polling;

        public override async Task<DeleteMessageResponse> DeleteMessageAsync(string url, string receipt, CancellationToken token)
        {
            var response = await base.DeleteMessageAsync(url, receipt, token);
            Polling.Cancel();
            return response;
        }
    }

    [MotoFact]
    public async Task LocalSnsSqsRetryAndDelete()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var polling = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var sqs = new LocalQueue(polling);
        var sns = TopicClient();
        await using var provider = new AwsProvider(sqs, sns);
        var name = $"test{Guid.NewGuid():N}";
        string? dlq = null, url = null, topic = null;
        async Task<string> Arn(string queue) =>
            (await sqs.GetQueueAttributesAsync(queue, ["QueueArn"], stop.Token)).Attributes["QueueArn"];
        try
        {
            dlq = (await sqs.CreateQueueAsync(name + "-dlq", stop.Token)).QueueUrl;
            url = (await sqs.CreateQueueAsync(new CreateQueueRequest
            {
                QueueName = name,
                Attributes = new()
                {
                    ["VisibilityTimeout"] = "1",
                    ["RedrivePolicy"] = JsonSerializer.Serialize(new { deadLetterTargetArn = await Arn(dlq), maxReceiveCount = 4 })
                }
            }, stop.Token)).QueueUrl;
            topic = (await sns.CreateTopicAsync(name, stop.Token)).TopicArn;
            await sns.SubscribeAsync(new Sns.SubscribeRequest
            {
                TopicArn = topic, Protocol = "sqs", Endpoint = await Arn(url),
                Attributes = new() { ["RawMessageDelivery"] = "true" }
            }, stop.Token);
            var output = new MessagingOutput("out", "cloud", "Event", new Dictionary<string, string> { ["topic_arn"] = topic });
            await provider.SendAsync(output, Outbound, stop.Token);
            var seen = new List<BrokerMessage>();
            await provider.RunAsync(Source(name), (item, _) =>
            {
                seen.Add(item);
                return Task.FromResult(seen.Count == 1 ? AdmissionDisposition.Retry : AdmissionDisposition.Accept);
            }, polling.Token);
            Assert.Equal(2, seen.Count);
            Assert.Equal(seen[0].Metadata["MessageId"], seen[1].Metadata["MessageId"]);
            Assert.All(seen, item =>
            {
                Assert.Equal(Outbound.Id, item.Id);
                Assert.Equal(Outbound.Body, item.Body);
                Assert.Equal("abc", item.Headers["trace"]);
                Assert.Equal(Outbound.Key, item.Key);
            });
            var remaining = await sqs.ReceiveMessageAsync(new ReceiveMessageRequest { QueueUrl = url, WaitTimeSeconds = 2 }, stop.Token);
            Assert.Empty(remaining.Messages ?? []);
            var direct = new MessagingOutput("direct", "cloud", "Event", new Dictionary<string, string> { ["queue"] = name });
            await provider.SendAsync(direct, Outbound, stop.Token);
            var admissions = 0;
            using var rejecting = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            sqs.Polling = rejecting;
            await provider.RunAsync(Source(name), (_, _) =>
            {
                admissions++;
                return Task.FromResult(AdmissionDisposition.Reject);
            }, rejecting.Token);
            Assert.Equal(1, admissions);
            remaining = await sqs.ReceiveMessageAsync(new ReceiveMessageRequest { QueueUrl = url, WaitTimeSeconds = 2 }, stop.Token);
            Assert.Empty(remaining.Messages ?? []);
            var dead = await sqs.ReceiveMessageAsync(new ReceiveMessageRequest
            {
                QueueUrl = dlq, MessageAttributeNames = ["All"]
            }, stop.Token);
            var copy = Assert.Single(dead.Messages);
            Assert.Equal("logical", copy.MessageAttributes["autoorg-id"].StringValue);
            Assert.Equal("abc", copy.MessageAttributes["trace"].StringValue);
            Assert.Equal("""{"value":42}""", copy.Body);
        }
        finally
        {
            if (topic != null) await sns.DeleteTopicAsync(topic);
            if (url != null) await sqs.DeleteQueueAsync(url);
            if (dlq != null) await sqs.DeleteQueueAsync(dlq);
        }
    }
}
