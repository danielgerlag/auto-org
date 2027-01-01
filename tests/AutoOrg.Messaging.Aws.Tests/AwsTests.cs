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
        public bool ConfirmTransfer;
        public bool Expired;
        public int Polls;
        public SendMessageRequest? Sent;
        public override Task<GetQueueUrlResponse> GetQueueUrlAsync(string queueName, CancellationToken token) =>
            Task.FromResult(new GetQueueUrlResponse { QueueUrl = Local });
        public override Task<GetQueueAttributesResponse> GetQueueAttributesAsync(string url, List<string> names, CancellationToken token) =>
            Task.FromResult(new GetQueueAttributesResponse { Attributes = new()
            {
                ["RedrivePolicy"] = """{"deadLetterTargetArn":"arn:aws:sqs:us-east-1:123456789012:dead"}"""
            } });
        public override Task<GetQueueUrlResponse> GetQueueUrlAsync(GetQueueUrlRequest request, CancellationToken token) =>
            Task.FromResult(new GetQueueUrlResponse { QueueUrl = Local + "/" + request.QueueName });
        public override Task<ReceiveMessageResponse> ReceiveMessageAsync(ReceiveMessageRequest request, CancellationToken token)
        {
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
