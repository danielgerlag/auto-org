using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon;
using Amazon.SimpleNotificationService;
using Amazon.SQS;
using AutoOrg.Core;
using Sns = Amazon.SimpleNotificationService.Model;
using Sqs = Amazon.SQS.Model;

namespace AutoOrg.Messaging.Aws;

public sealed class AwsMessagingProviderFactory : IMessagingProviderFactory
{
    public string Provider => "aws";

    public IMessagingProvider Create(MessagingConnection connection)
    {
        var region = RegionEndpoint.GetBySystemName(Required(connection.Options, "region"));
        return new AwsProvider(new AmazonSQSClient(region), new AmazonSimpleNotificationServiceClient(region));
    }

    internal static string Required(IReadOnlyDictionary<string, string> options, string name) =>
        options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim() : throw new ArgumentException($"Missing AWS messaging option '{name}'.");
}

internal sealed class AwsProvider(IAmazonSQS sqs, IAmazonSimpleNotificationService sns) : IMessagingProvider
{
    private const string Id = "autoorg-id";
    private const string Key = "autoorg-key";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private static BrokerMessage Decode(Sqs.Message item)
    {
        var headers = (item.MessageAttributes ?? []).ToDictionary(a => a.Key,
            a => a.Value.StringValue ?? Convert.ToBase64String(a.Value.BinaryValue.ToArray()));
        var metadata = new Dictionary<string, string>(item.Attributes ?? []) { ["MessageId"] = item.MessageId };
        headers.Remove(Id, out var logicalId);
        headers.Remove(Key, out var key);
        return new BrokerMessage(string.IsNullOrWhiteSpace(logicalId) ? item.MessageId : logicalId,
            Utf8.GetBytes(item.Body), headers, metadata, key ?? metadata.GetValueOrDefault("MessageGroupId"));
    }

    public async Task RunAsync(MessagingInput input,
        Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> admit, CancellationToken cancellationToken)
    {
        var queue = AwsMessagingProviderFactory.Required(input.Options, "queue");
        var url = (await sqs.GetQueueUrlAsync(queue, cancellationToken)).QueueUrl;
        var attributes = await sqs.GetQueueAttributesAsync(url, ["RedrivePolicy"], cancellationToken);
        var policy = attributes.Attributes?.GetValueOrDefault("RedrivePolicy");
        if (string.IsNullOrWhiteSpace(policy))
            throw new InvalidOperationException("AWS input requires an SQS redrive policy for rejected messages.");
        using var redrive = JsonDocument.Parse(policy);
        var target = redrive.RootElement.GetProperty("deadLetterTargetArn").GetString()!.Split(':');
        var deadLetter = new Sqs.GetQueueUrlRequest { QueueName = target[5], QueueOwnerAWSAccountId = target[4] };
        var request = new Sqs.ReceiveMessageRequest
        {
            QueueUrl = url, MaxNumberOfMessages = 1, WaitTimeSeconds = 2,
            MessageAttributeNames = ["All"], MessageSystemAttributeNames = ["All"]
        };
        while (!cancellationToken.IsCancellationRequested)
        {
            Sqs.ReceiveMessageResponse response;
            try
            {
                response = await sqs.ReceiveMessageAsync(request, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsTransient(ex))
            {
                Trace.TraceWarning("Transient SQS poll failure; retrying: {0}", ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                continue;
            }
            foreach (var item in response.Messages ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                var message = Decode(item);
                AdmissionDisposition disposition;
                try
                {
                    disposition = await admit(message, cancellationToken);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    Trace.TraceError("SQS admission failed for {0}; leaving for retry: {1}", item.MessageId, ex);
                    continue;
                }
                if (disposition == AdmissionDisposition.Retry) continue;
                if (disposition == AdmissionDisposition.Reject)
                {
                    if (!await DeadLetterAsync(deadLetter, item, cancellationToken)) continue;
                }
                else if (disposition != AdmissionDisposition.Accept)
                    throw new InvalidOperationException("Invalid SQS admission disposition.");
                try
                {
                    await sqs.DeleteMessageAsync(url, item.ReceiptHandle, cancellationToken);
                }
                catch (AmazonSQSException ex) when (!cancellationToken.IsCancellationRequested && IsStale(ex))
                {
                    Trace.TraceWarning("SQS receipt expired for {0}; settlement not confirmed.", item.MessageId);
                }
            }
        }
    }

    private async Task<bool> DeadLetterAsync(Sqs.GetQueueUrlRequest target, Sqs.Message item, CancellationToken token)
    {
        var attributes = new Dictionary<string, Sqs.MessageAttributeValue>(item.MessageAttributes ?? []);
        if (attributes.Count < 10)
            attributes.TryAdd(Id, new Sqs.MessageAttributeValue { DataType = "String", StringValue = item.MessageId });
        var fifo = target.QueueName.EndsWith(".fifo", StringComparison.Ordinal);
        try
        {
            var response = await sqs.SendMessageAsync(new Sqs.SendMessageRequest
            {
                QueueUrl = (await sqs.GetQueueUrlAsync(target, token)).QueueUrl,
                MessageBody = item.Body, MessageAttributes = attributes,
                MessageGroupId = fifo ? item.Attributes["MessageGroupId"] : null,
                MessageDeduplicationId = fifo ? item.MessageId : null
            }, token);
            if (!string.IsNullOrWhiteSpace(response.MessageId)) return true;
            Trace.TraceError("Unconfirmed dead-letter transfer for {0}; leaving for redrive.", item.MessageId);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && (ex is AmazonSQSException || IsTransient(ex)))
        {
            Trace.TraceError("Dead-letter transfer failed for {0}; leaving for redrive: {1}", item.MessageId, ex.Message);
        }
        return false;
    }

    private static bool IsTransient(Exception ex) =>
        ex is HttpRequestException or TimeoutException or TaskCanceledException ||
        ex is AmazonSQSException aws && ((int)aws.StatusCode is 408 or 429 or >= 500 ||
            aws.Retryable?.Throttling == true || aws.ErrorCode is "RequestThrottled" or "Throttling" or "RequestTimeout");

    private static bool IsStale(AmazonSQSException ex) =>
        ex is Sqs.ReceiptHandleIsInvalidException or Sqs.MessageNotInflightException ||
        ex.ErrorCode == "InvalidParameterValue" && ex.Message.Contains("expired", StringComparison.OrdinalIgnoreCase);

    public async Task SendAsync(MessagingOutput output, BrokerMessage message, CancellationToken cancellationToken)
    {
        var isQueue = output.Options.ContainsKey("queue");
        if (isQueue == output.Options.ContainsKey("topic_arn"))
            throw new ArgumentException("AWS output requires exactly one of queue or topic_arn.");
        var destination = AwsMessagingProviderFactory.Required(output.Options, isQueue ? "queue" : "topic_arn");
        var headers = new Dictionary<string, string>(message.Headers);
        if (string.IsNullOrWhiteSpace(message.Id) || !headers.TryAdd(Id, message.Id) || headers.ContainsKey(Key))
            throw new ArgumentException("AWS requires a message ID and reserves autoorg-id and autoorg-key.");
        if (message.Key != null) headers.Add(Key, message.Key);
        if (headers.Count > 10)
            throw new ArgumentException("AWS supports at most ten attributes including ID and key.");
        var fifo = destination.EndsWith(".fifo", StringComparison.Ordinal);
        if (fifo && string.IsNullOrEmpty(message.Key))
            throw new ArgumentException("AWS FIFO requires a message key.");
        var deduplicationId = fifo ? Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(message.Id))) : null;
        var body = Utf8.GetString(message.Body);
        string confirmation;
        if (isQueue)
        {
            var url = (await sqs.GetQueueUrlAsync(destination, cancellationToken)).QueueUrl;
            confirmation = (await sqs.SendMessageAsync(new Sqs.SendMessageRequest
            {
                QueueUrl = url, MessageBody = body,
                MessageGroupId = fifo ? message.Key : null, MessageDeduplicationId = deduplicationId,
                MessageAttributes = headers.ToDictionary(h => h.Key,
                    h => new Sqs.MessageAttributeValue { DataType = "String", StringValue = h.Value })
            }, cancellationToken)).MessageId;
        }
        else
        {
            confirmation = (await sns.PublishAsync(new Sns.PublishRequest
            {
                TopicArn = destination, Message = body,
                MessageGroupId = fifo ? message.Key : null, MessageDeduplicationId = deduplicationId,
                MessageAttributes = headers.ToDictionary(h => h.Key,
                    h => new Sns.MessageAttributeValue { DataType = "String", StringValue = h.Value })
            }, cancellationToken)).MessageId;
        }
        if (string.IsNullOrWhiteSpace(confirmation))
            throw new InvalidOperationException("AWS did not confirm the message.");
    }

    public ValueTask DisposeAsync()
    {
        sqs.Dispose();
        sns.Dispose();
        return ValueTask.CompletedTask;
    }
}
