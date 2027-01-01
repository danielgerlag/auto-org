using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon;
using Amazon.Runtime;
using Amazon.SimpleNotificationService;
using Amazon.SQS;
using AutoOrg.Core;
using Sns = Amazon.SimpleNotificationService.Model;
using Sqs = Amazon.SQS.Model;

namespace AutoOrg.Messaging.Aws;

public sealed class AwsMessagingProviderFactory : IMessagingProviderFactory
{
    public string Provider => "aws";

    public void Validate(MessagingConnection connection, IEnumerable<MessagingInput> inputs, IEnumerable<MessagingOutput> outputs)
    {
        Required(connection.Options, "region");
        foreach (var input in inputs) InputSettings(input);
        foreach (var output in outputs)
        {
            var (_, destination) = Destination(output);
            if (destination.EndsWith(".fifo", StringComparison.Ordinal) &&
                output.Key?.Path is null && !ValidGroupId(IngressLane.CanonicalKey(output.Key?.Literal)))
                throw new OrgBindingsValidationException($"[outputs.{output.Name}] {GroupIdRequirement}");
            foreach (var name in output.Headers?.Keys ?? [])
                if (!ValidHeaderName(name))
                    throw new OrgBindingsValidationException($"[outputs.{output.Name}] Invalid or reserved AWS attribute name '{name}'.");
            var maxHeaders = output.Key is null ? 9 : 8;
            if (output.Headers?.Count > maxHeaders)
                throw new OrgBindingsValidationException(
                    $"[outputs.{output.Name}] AWS supports at most {maxHeaders} custom headers (10 attributes including ID and optional key).");
        }
    }

    internal static bool ValidHeaderName(string name) =>
        name.Length is >= 1 and <= 256 && name is not ("autoorg-id" or "autoorg-key") &&
        !name.StartsWith("AWS.", StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith("Amazon.", StringComparison.OrdinalIgnoreCase) &&
        name[0] != '.' && name[^1] != '.' && !name.Contains("..", StringComparison.Ordinal) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    internal const string GroupIdRequirement = "AWS FIFO requires a key of 1–128 printable ASCII characters excluding spaces.";
    internal static bool ValidGroupId(string? key) =>
        key is { Length: >= 1 and <= 128 } && key.All(c => c is >= '!' and <= '~');

    public IMessagingProvider Create(MessagingConnection connection)
    {
        var region = RegionEndpoint.GetBySystemName(Required(connection.Options, "region"));
        return new AwsProvider(new AmazonSQSClient(region), new AmazonSimpleNotificationServiceClient(region));
    }

    internal static (string Queue, int BatchSize) InputSettings(MessagingInput input)
    {
        var queue = Required(input.Options, "queue");
        // Keep FIFO deliveries single so we never process past an unsettled message in a group.
        var limit = queue.EndsWith(".fifo", StringComparison.Ordinal) ? 1 : 10;
        if (!input.Options.TryGetValue("max_messages", out var value)) return (queue, 1);
        if (!int.TryParse(value, out var size) || size < 1 || size > limit)
            throw new OrgBindingsValidationException($"[inputs.{input.Name}].max_messages must be between 1 and {limit}.");
        return (queue, size);
    }

    internal static (bool IsQueue, string Destination) Destination(MessagingOutput output)
    {
        var isQueue = output.Options.ContainsKey("queue");
        if (isQueue == output.Options.ContainsKey("topic_arn"))
            throw new OrgBindingsValidationException($"[outputs.{output.Name}] requires exactly one of queue or topic_arn.");
        return (isQueue, Required(output.Options, isQueue ? "queue" : "topic_arn"));
    }

    internal static string Required(IReadOnlyDictionary<string, string> options, string name) =>
        options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim() : throw new OrgBindingsValidationException($"Missing AWS messaging option '{name}'.");
}

internal sealed class AwsProvider(IAmazonSQS sqs, IAmazonSimpleNotificationService sns) : IMessagingProvider
{
    private const string Id = "autoorg-id";
    private const string Key = "autoorg-key";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private readonly ConcurrentDictionary<string, string> _outputUrls = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _lookups = new(StringComparer.Ordinal);

    private async Task<string> OutputUrlAsync(string queue, CancellationToken token)
    {
        if (_outputUrls.TryGetValue(queue, out var url)) return url;
        var lookup = _lookups.GetOrAdd(queue, static _ => new SemaphoreSlim(1, 1));
        await lookup.WaitAsync(token);
        try
        {
            if (_outputUrls.TryGetValue(queue, out url)) return url;
            return _outputUrls[queue] = (await sqs.GetQueueUrlAsync(queue, token)).QueueUrl;
        }
        finally { lookup.Release(); }
    }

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
        var (queue, batchSize) = AwsMessagingProviderFactory.InputSettings(input);
        try
        {
            await ConsumeAsync(queue, batchSize, admit, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var region = sqs.Config.RegionEndpoint?.SystemName ?? sqs.Config.AuthenticationRegion;
            var reason = ex switch
            {
                AmazonServiceException aws => $"HTTP {(int)aws.StatusCode}, {aws.ErrorCode}",
                AmazonClientException => "Check AWS credentials and client configuration.",
                InvalidOperationException => ex.Message,
                _ => "Check the queue, region and redrive policy."
            };
            throw new InvalidOperationException(
                $"SQS input '{input.Name}' on queue '{queue}' in region '{region}' failed: {ex.GetType().Name}: {reason}", ex);
        }
    }

    private async Task ConsumeAsync(string queue, int batchSize,
        Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> admit, CancellationToken cancellationToken)
    {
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
            QueueUrl = url, MaxNumberOfMessages = batchSize, WaitTimeSeconds = 2,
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
        try
        {
            await SendCoreAsync(output, message, cancellationToken);
        }
        catch (AmazonServiceException ex)
        {
            throw new InvalidOperationException(
                $"{ex.GetType().Name} ({ex.ErrorCode}, HTTP {(int)ex.StatusCode}): {ex.Message}", ex);
        }
    }

    private async Task SendCoreAsync(MessagingOutput output, BrokerMessage message, CancellationToken cancellationToken)
    {
        var (isQueue, destination) = AwsMessagingProviderFactory.Destination(output);
        if (string.IsNullOrWhiteSpace(message.Id)) throw new ArgumentException("AWS requires a message ID.");
        foreach (var name in message.Headers.Keys)
            if (!AwsMessagingProviderFactory.ValidHeaderName(name))
                throw new ArgumentException($"Invalid or reserved AWS attribute name '{name}'.");
        var headers = message.Headers.Where(h => !string.IsNullOrEmpty(h.Value)).ToDictionary();
        headers.Add(Id, message.Id);
        if (!string.IsNullOrEmpty(message.Key)) headers.Add(Key, message.Key);
        if (headers.Count > 10)
            throw new ArgumentException("AWS supports at most ten attributes including ID and key.");
        var fifo = destination.EndsWith(".fifo", StringComparison.Ordinal);
        if (fifo && !AwsMessagingProviderFactory.ValidGroupId(message.Key))
            throw new ArgumentException(AwsMessagingProviderFactory.GroupIdRequirement);
        var deduplicationId = fifo ? Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(message.Id))) : null;
        var body = Utf8.GetString(message.Body);
        string confirmation;
        if (isQueue)
        {
            var url = await OutputUrlAsync(destination, cancellationToken);
            try
            {
                confirmation = (await sqs.SendMessageAsync(new Sqs.SendMessageRequest
                {
                    QueueUrl = url, MessageBody = body,
                    MessageGroupId = fifo ? message.Key : null, MessageDeduplicationId = deduplicationId,
                    MessageAttributes = headers.ToDictionary(h => h.Key,
                        h => new Sqs.MessageAttributeValue { DataType = "String", StringValue = h.Value })
                }, cancellationToken)).MessageId;
            }
            catch (Sqs.QueueDoesNotExistException)
            {
                _outputUrls.TryRemove(new KeyValuePair<string, string>(destination, url));
                throw;
            }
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
        foreach (var lookup in _lookups.Values) lookup.Dispose();
        sqs.Dispose();
        sns.Dispose();
        return ValueTask.CompletedTask;
    }
}
