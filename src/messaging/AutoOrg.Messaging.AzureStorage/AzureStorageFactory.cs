using System.Globalization;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using Azure;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;

namespace AutoOrg.Messaging.AzureStorage;

public sealed class AzureStorageFactory : IMessagingProviderFactory
{
    public string Provider => "azure-storage";

    public void Validate(MessagingConnection connection, IEnumerable<MessagingInput> inputs, IEnumerable<MessagingOutput> outputs)
    {
        static void Check(string section, IReadOnlyDictionary<string, string> options, params string[] allowed)
        {
            foreach (var key in options.Keys)
                if (!allowed.Contains(key))
                    throw new OrgBindingsValidationException($"Unknown azure-storage option '{key}' in [{section}].");
        }

        Check($"messaging.{connection.Name}", connection.Options, "connection_string");
        Required(connection.Options, "connection_string");
        foreach (var input in inputs)
        {
            Check($"inputs.{input.Name}", input.Options, "queue", "envelope", "poison_queue",
                "visibility_timeout_seconds", "max_dequeue_count");
            AzureStorageProvider.ParseInput(input);
        }
        foreach (var output in outputs)
        {
            Check($"outputs.{output.Name}", output.Options, "queue", "envelope");
            QueueName(Required(output.Options, "queue"), "queue");
            if (!AzureStorageProvider.Envelope(output.Options) && (output.Headers?.Count > 0 || output.Key is not null))
                throw new OrgBindingsValidationException("Azure Storage Queues require envelope=true for headers or key.");
        }
    }

    public IMessagingProvider Create(MessagingConnection connection) => Create(connection, Console.Error.WriteLine);

    public IMessagingProvider Create(MessagingConnection connection, Action<string> warn)
    {
        var value = Required(connection.Options, "connection_string");
        try { return new AzureStorageProvider(new QueueServiceClient(value), warn); }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            throw new OrgBindingsValidationException($"Invalid azure-storage 'connection_string' in [messaging.{connection.Name}].");
        }
    }

    internal static string QueueName(string value, string option)
    {
        if (value.Length is < 3 or > 63 || value.StartsWith('-') || value.EndsWith('-')
            || value.Contains("--", StringComparison.Ordinal)
            || value.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-'))
            throw new OrgBindingsValidationException(
                $"Invalid azure-storage '{option}'. Use 3–63 lowercase letters or digits separated by single hyphens.");
        return value;
    }

    internal static string Required(IReadOnlyDictionary<string, string> options, string name) =>
        options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new OrgBindingsValidationException($"azure-storage requires '{name}'.");
}

internal sealed class AzureStorageProvider(QueueServiceClient service, Action<string>? warn = null) : IMessagingProvider
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record WireMessage(string Id, string Body, Dictionary<string, string> Headers, string? Key);
    private static readonly JsonSerializerOptions WireOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static int Number(IReadOnlyDictionary<string, string> options, string name, int fallback, int max)
    {
        if (!options.TryGetValue(name, out var value)) return fallback;
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0 && n <= max)
            return n;
        throw new OrgBindingsValidationException($"'{name}' must be between 1 and {max}.");
    }

    internal static bool Envelope(IReadOnlyDictionary<string, string> options) =>
        bool.TryParse(options.GetValueOrDefault("envelope", "false"), out var value)
            ? value : throw new OrgBindingsValidationException("'envelope' must be true or false.");

    public Task SendAsync(MessagingOutput output, BrokerMessage message, CancellationToken cancellationToken)
    {
        var queue = service.GetQueueClient(AzureStorageFactory.Required(output.Options, "queue"));
        var text = Utf8.GetString(message.Body);
        using var json = JsonDocument.Parse(text);
        if (Envelope(output.Options))
        {
            if (string.IsNullOrWhiteSpace(message.Id)) throw new ArgumentException("Envelope requires an id.");
            text = JsonSerializer.Serialize(new WireMessage(message.Id, text, new(message.Headers), message.Key), WireOptions);
        }
        else if (message.Headers.Count != 0 || message.Key is not null)
            throw new ArgumentException("Azure Storage Queues require envelope=true for headers or key.");
        return SendConfirmed(queue, text, cancellationToken);
    }

    private static async Task SendConfirmed(QueueClient queue, string text, CancellationToken token)
    {
        var receipt = await queue.SendMessageAsync(text, token);
        if (string.IsNullOrWhiteSpace(receipt.Value?.MessageId))
            throw new IOException("Azure Storage did not confirm the message ID.");
    }

    private static BrokerMessage Decode(QueueMessage delivery, string queue, bool envelope)
    {
        var metadata = new Dictionary<string, string>
        {
            ["queue"] = queue,
            ["message_id"] = delivery.MessageId,
            ["dequeue_count"] = delivery.DequeueCount.ToString(CultureInfo.InvariantCulture)
        };
        var text = delivery.Body.ToString();
        var wire = envelope ? JsonSerializer.Deserialize<WireMessage>(text, WireOptions)
            : new WireMessage(delivery.MessageId, text, new(), null);
        if (wire is null || string.IsNullOrWhiteSpace(wire.Id) || wire.Body is null ||
            wire.Headers is null || wire.Headers.Values.Any(v => v is null))
            throw new JsonException("Invalid Azure Storage envelope.");
        using var payload = JsonDocument.Parse(wire.Body);
        return new(wire.Id, Utf8.GetBytes(wire.Body), wire.Headers, metadata, wire.Key);
    }

    internal static (string, string, TimeSpan, int, bool) ParseInput(MessagingInput input)
    {
        var options = input.Options;
        var name = AzureStorageFactory.QueueName(AzureStorageFactory.Required(options, "queue"), "queue");
        var poison = AzureStorageFactory.QueueName(options.GetValueOrDefault("poison_queue", name + "-poison"), "poison_queue");
        if (poison == name)
            throw new OrgBindingsValidationException("Set poison_queue to a distinct queue name of at most 63 characters.");
        var visibility = TimeSpan.FromSeconds(Number(options, "visibility_timeout_seconds", 30, 604800));
        var limit = Number(options, "max_dequeue_count", 5, int.MaxValue);
        var envelope = Envelope(options);
        return (name, poison, visibility, limit, envelope);
    }

    public async Task RunAsync(MessagingInput input, Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> admit,
        CancellationToken cancellationToken)
    {
        try { await ConsumeAsync(input, admit, cancellationToken); }
        catch (RequestFailedException ex)
        {
            // The SDK message can include response content, request headers and credentials.
            var code = ex.ErrorCode is { Length: > 0 and <= 100 } value && value.All(char.IsAsciiLetterOrDigit)
                ? value : "Unknown";
            throw new InvalidOperationException(
                $"Azure Storage input '{input.Name}' RequestFailedException (HTTP {ex.Status}, {code}).", ex);
        }
    }

    private async Task ConsumeAsync(MessagingInput input, Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> admit,
        CancellationToken cancellationToken)
    {
        var (name, poison, visibility, limit, envelope) = ParseInput(input);
        var queue = service.GetQueueClient(name);
        while (!cancellationToken.IsCancellationRequested)
        {
            var delivery = (await queue.ReceiveMessageAsync(visibility, cancellationToken)).Value;
            if (delivery is null)
            {
                await Task.Delay(500, cancellationToken);
                continue;
            }
            cancellationToken.ThrowIfCancellationRequested();
            var result = AdmissionDisposition.Reject;
            var reason = "max_dequeue_count reached";
            if (delivery.DequeueCount <= limit)
            {
                BrokerMessage? message;
                try { message = Decode(delivery, name, envelope); }
                catch (JsonException)
                {
                    reason = "invalid JSON or envelope";
                    message = null;
                }
                if (message is not null)
                {
                    try
                    {
                        result = await admit(message, cancellationToken);
                        if (result == AdmissionDisposition.Reject) reason = "admission rejected";
                    }
                    catch (Exception) when (!cancellationToken.IsCancellationRequested)
                    {
                        if (delivery.DequeueCount < limit)
                            warn?.Invoke($"Admission failed for Azure Storage message {delivery.MessageId} on '{name}', retrying.");
                        result = AdmissionDisposition.Retry;
                    }
                }
            }
            if (result == AdmissionDisposition.Retry && delivery.DequeueCount < limit) continue;
            if (result is AdmissionDisposition.Reject or AdmissionDisposition.Retry)
            {
                await SendConfirmed(service.GetQueueClient(poison), delivery.Body.ToString(), cancellationToken);
                warn?.Invoke($"Sent Azure Storage message {delivery.MessageId} from '{name}' to poison queue '{poison}' ({reason}).");
            }
            else if (result != AdmissionDisposition.Accept)
                throw new InvalidOperationException("Unknown admission disposition.");
            await queue.DeleteMessageAsync(delivery.MessageId, delivery.PopReceipt, cancellationToken);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
