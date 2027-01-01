using System.Globalization;
using System.Text;
using AutoOrg.Core;
using Confluent.Kafka;

namespace AutoOrg.Messaging.Kafka;

public sealed class KafkaProviderFactory : IMessagingProviderFactory
{
    public string Provider => "kafka";

    public IMessagingProvider Create(MessagingConnection connection) =>
        new KafkaProvider(KafkaProvider.Required(connection.Options, "bootstrap_servers"));
}

internal sealed class KafkaProvider(string servers) : IMessagingProvider
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly CancellationTokenSource shutdown = new();
    private readonly SemaphoreSlim sending = new(1);
    private IProducer<byte[], byte[]>? producer;

    internal static string Required(IReadOnlyDictionary<string, string> options, string name) =>
        options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new OrgBindingsValidationException($"Kafka requires '{name}'.");

    public Task RunAsync(MessagingInput input, Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> admit,
        CancellationToken cancellationToken)
    {
        var topic = Required(input.Options, "topic");
        var group = Required(input.Options, "group_id");
        return Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdown.Token);
            linked.Token.ThrowIfCancellationRequested();
            using var consumer = new ConsumerBuilder<byte[], byte[]>(new ConsumerConfig
            {
                BootstrapServers = servers, GroupId = group, AutoOffsetReset = AutoOffsetReset.Earliest,
                EnableAutoCommit = false, EnableAutoOffsetStore = false
            }).Build();
            try
            {
                consumer.Subscribe(topic);
                await ConsumeAsync(consumer, admit, linked.Token);
            }
            finally { consumer.Close(); }
        }, cancellationToken);
    }

    internal static async Task ConsumeAsync(IConsumer<byte[], byte[]> consumer,
        Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> admit, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var record = consumer.Consume(token);
            token.ThrowIfCancellationRequested();
            var message = Decode(record);
            AdmissionDisposition result;
            try { result = await admit(message, token); }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                System.Diagnostics.Trace.TraceWarning("Kafka admission failed for {0} ({1}); retrying.",
                    message.Id, ex.GetType().Name);
                result = AdmissionDisposition.Retry;
            }

            token.ThrowIfCancellationRequested();
            switch (result)
            {
                case AdmissionDisposition.Accept:
                    consumer.Commit(record);
                    break;
                case AdmissionDisposition.Retry:
                    consumer.Seek(record.TopicPartitionOffset);
                    await Task.Delay(250, token);
                    break;
                default:
                    throw new InvalidDataException($"Rejected {message.Id}; Kafka offset not committed.");
            }
        }
    }

    private static BrokerMessage Decode(ConsumeResult<byte[], byte[]> record)
    {
        var partition = record.Partition.Value.ToString(CultureInfo.InvariantCulture);
        var offset = record.Offset.Value.ToString(CultureInfo.InvariantCulture);
        var id = $"kafka:{record.Topic}:{partition}:{offset}";
        var headers = new Dictionary<string, string>();
        var message = record.Message;
        if (message.Headers != null)
            foreach (var header in message.Headers)
                headers[header.Key] = Utf8.GetString(header.GetValueBytes() ?? []);
        return new BrokerMessage(id, message.Value ?? throw new InvalidDataException($"Kafka tombstone at {id}."),
            headers, new Dictionary<string, string>
            {
                ["topic"] = record.Topic, ["partition"] = partition, ["offset"] = offset
            }, message.Key == null ? null : Utf8.GetString(message.Key));
    }

    public async Task SendAsync(MessagingOutput output, BrokerMessage message, CancellationToken cancellationToken)
    {
        var topic = Required(output.Options, "topic");
        var headers = new Headers();
        foreach (var (name, value) in message.Headers)
            if (name != "autoorg-id") headers.Add(name, Utf8.GetBytes(value));
        headers.Add("autoorg-id", Utf8.GetBytes(message.Id));
        await sending.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(shutdown.IsCancellationRequested, this);
            producer ??= new ProducerBuilder<byte[], byte[]>(new ProducerConfig
            {
                BootstrapServers = servers, EnableIdempotence = true, Acks = Acks.All, MessageTimeoutMs = 30000
            }).Build();
            var delivery = await producer.ProduceAsync(topic, new Message<byte[], byte[]>
            {
                Key = message.Key == null ? null! : Utf8.GetBytes(message.Key),
                Value = message.Body, Headers = headers
            }, cancellationToken);
            if (delivery.Status != PersistenceStatus.Persisted)
                throw new IOException($"Kafka delivery of {message.Id} not confirmed.");
        }
        finally { sending.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await shutdown.CancelAsync();
        await sending.WaitAsync();
        try
        {
            using var current = producer;
            producer = null;
            if (current != null && current.Flush(TimeSpan.FromSeconds(30)) != 0)
                throw new IOException("Kafka shutdown with unconfirmed deliveries.");
        }
        finally { sending.Release(); }
    }
}
