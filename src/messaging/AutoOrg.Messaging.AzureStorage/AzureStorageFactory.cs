using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;

namespace AutoOrg.Messaging.AzureStorage;

public sealed class AzureStorageFactory : IMessagingProviderFactory
{
    public string Provider => "azure-storage";

    public IMessagingProvider Create(MessagingConnection connection) =>
        new AzureStorageProvider(new QueueServiceClient(Required(connection.Options, "connection_string")));

    internal static string Required(IReadOnlyDictionary<string, string> options, string name) =>
        options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new ArgumentException($"azure-storage requires '{name}'.");
}

internal sealed class AzureStorageProvider(QueueServiceClient service) : IMessagingProvider
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record WireMessage(string Id, string Body, Dictionary<string, string> Headers, string? Key);
    private static readonly JsonSerializerOptions WireOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static int Number(IReadOnlyDictionary<string, string> options, string name, int fallback, int max)
    {
        if (!options.TryGetValue(name, out var value)) return fallback;
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0 && n <= max)
            return n;
        throw new ArgumentException($"'{name}' must be between 1 and {max}.");
    }

    private static bool Envelope(IReadOnlyDictionary<string, string> options) =>
        bool.Parse(options.GetValueOrDefault("envelope", "false"));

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

    public async Task RunAsync(MessagingInput input, Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> admit,
        CancellationToken cancellationToken)
    {
        var options = input.Options;
        var name = AzureStorageFactory.Required(options, "queue");
        var poison = options.GetValueOrDefault("poison_queue", name + "-poison");
        if (poison == name || string.IsNullOrWhiteSpace(poison) || poison.Length > 63)
            throw new ArgumentException("Set poison_queue to a distinct queue name of at most 63 characters.");
        var visibility = TimeSpan.FromSeconds(Number(options, "visibility_timeout_seconds", 30, 604800));
        var limit = Number(options, "max_dequeue_count", 5, int.MaxValue);
        var envelope = Envelope(options);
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
            if (delivery.DequeueCount <= limit)
            {
                BrokerMessage? message;
                try { message = Decode(delivery, name, envelope); }
                catch (JsonException)
                {
                    Trace.TraceWarning("Invalid Azure Storage message {0}; sending to poison queue.", delivery.MessageId);
                    message = null;
                }
                if (message is not null)
                {
                    try { result = await admit(message, cancellationToken); }
                    catch (Exception) when (!cancellationToken.IsCancellationRequested)
                    {
                        Trace.TraceWarning("Admission failed for Azure Storage message {0}.", delivery.MessageId);
                        result = AdmissionDisposition.Retry;
                    }
                }
            }
            if (result == AdmissionDisposition.Retry && delivery.DequeueCount < limit) continue;
            if (result is AdmissionDisposition.Reject or AdmissionDisposition.Retry)
                await SendConfirmed(service.GetQueueClient(poison), delivery.Body.ToString(), cancellationToken);
            else if (result != AdmissionDisposition.Accept)
                throw new InvalidOperationException("Unknown admission disposition.");
            await queue.DeleteMessageAsync(delivery.MessageId, delivery.PopReceipt, cancellationToken);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
