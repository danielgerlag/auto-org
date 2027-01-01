using System.Diagnostics;
using System.Globalization;
using System.Text;
using AutoOrg.Core;
using Confluent.Kafka;

namespace AutoOrg.Messaging.Kafka;

public sealed class KafkaProviderFactory : IMessagingProviderFactory
{
    public string Provider => "kafka";

    public void Validate(MessagingConnection connection, IEnumerable<MessagingInput> inputs,
        IEnumerable<MessagingOutput> outputs)
    {
        KafkaProvider.Required(connection.Options, "bootstrap_servers");
        foreach (var input in inputs)
        {
            KafkaProvider.InputTopic(input);
            KafkaProvider.Required(input.Options, "group_id");
        }
        foreach (var output in outputs) KafkaProvider.Required(output.Options, "topic");
    }

    public IMessagingProvider Create(MessagingConnection connection) =>
        Create(connection, message => Trace.TraceWarning(message));

    public IMessagingProvider Create(MessagingConnection connection, Action<string> warn) =>
        new KafkaProvider(KafkaProvider.Required(connection.Options, "bootstrap_servers"), warn);
}

internal sealed class KafkaProvider(string servers, Action<string> warn,
    IProducer<byte[], byte[]>? initialProducer = null) : IMessagingProvider
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly CancellationTokenSource shutdown = new();
    private readonly Lock producerLock = new();
    private IProducer<byte[], byte[]>? producer = initialProducer;

    internal static string Required(IReadOnlyDictionary<string, string> options, string name) =>
        options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new OrgBindingsValidationException($"Kafka requires '{name}'.");

    internal static string InputTopic(MessagingInput input)
    {
        var topic = Required(input.Options, "topic");
        if (input.Options.TryGetValue("topic_id", out var id) &&
            (topic.StartsWith('^') || id.Length != 22 || id[^1] is not ('A' or 'Q' or 'g' or 'w')
             || id.All(c => c == 'A') || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))))
            throw new OrgBindingsValidationException("Kafka 'topic_id' requires a literal topic and a 22-character Kafka ID.");
        return topic;
    }

    public Task RunAsync(MessagingInput input, Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> admit,
        CancellationToken cancellationToken)
    {
        var topic = InputTopic(input);
        var group = Required(input.Options, "group_id");
        return Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdown.Token);
            linked.Token.ThrowIfCancellationRequested();
            var identity = new TopicIdentity(input.Options.GetValueOrDefault("topic_id"));
            long? lastWarning = null;
            void Warn(Error error)
            {
                if (lastWarning is long last && Stopwatch.GetElapsedTime(last) < TimeSpan.FromSeconds(10)) return;
                lastWarning = Stopwatch.GetTimestamp();
                warn($"Kafka input '{topic}': {error.Code} ({error.Reason}).");
            }

            await RunSubscriptionAsync(topic, admit, linked.Token, Warn, () =>
                new ConsumerBuilder<byte[], byte[]>(new ConsumerConfig
                {
                    BootstrapServers = servers, GroupId = group, AutoOffsetReset = AutoOffsetReset.Earliest,
                    EnableAutoCommit = false, EnableAutoOffsetStore = false
                }).SetPartitionsAssignedHandler((_, _) => identity.NeedsCheck = true)
                  .SetErrorHandler((_, error) =>
                  {
                      identity.Observe(error);
                      Warn(error);
                  }).Build(), identity);
        }, cancellationToken);
    }

    internal static async Task RunSubscriptionAsync(string topic,
        Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> admit, CancellationToken token,
        Action<Error> warn, Func<IConsumer<byte[], byte[]>> create, TopicIdentity? identity = null)
    {
        identity ??= new TopicIdentity(null);
        while (!token.IsCancellationRequested)
        {
            using var consumer = create();
            try
            {
                // The admin borrows the consumer handle and must be disposed before Close().
                // Regex subscriptions have no single topic to describe.
                using var admin = topic.StartsWith('^') ? null : new DependentAdminClientBuilder(consumer.Handle).Build();
                identity.NeedsCheck = true;
                consumer.Subscribe(topic);
                void Report(Error error)
                {
                    identity.Observe(error);
                    warn(error);
                }
                await ConsumeAsync(consumer, admit, token, Report,
                    admin is null ? null : () => identity.ProbeAsync(admin, topic, Report),
                    beforeAdmission: admin is null ? null : () => identity.VerifyAsync(admin, topic));
                return;
            }
            catch (KafkaException ex) when (TransientError(ex) is { } error)
            {
                // An uncertain commit must not be followed by a later commit on this assignment.
                // Rejoin at the broker's committed offset. The durable inbox deduplicates replay.
                warn(error);
            }
            finally
            {
                try { consumer.Close(); }
                catch (KafkaException ex) when (TransientError(ex) is { } error) { warn(error); }
            }
            await Task.Delay(1000, token);
        }
    }

    private static Error? TransientError(KafkaException exception)
    {
        static bool Retry(Error error) => !error.IsFatal && (error.Code is
            ErrorCode.Local_Transport or ErrorCode.Local_AllBrokersDown or ErrorCode.Local_TimedOut
            or ErrorCode.Local_WaitCoord or ErrorCode.Local_TimedOutQueue or ErrorCode.Local_Resolve
            or ErrorCode.RequestTimedOut or ErrorCode.NetworkException or ErrorCode.BrokerNotAvailable
            or ErrorCode.GroupLoadInProgress or ErrorCode.GroupCoordinatorNotAvailable
            or ErrorCode.NotCoordinatorForGroup or ErrorCode.RebalanceInProgress or ErrorCode.IllegalGeneration
            or ErrorCode.UnknownMemberId or ErrorCode.Local_AssignmentLost or ErrorCode.UnknownTopicOrPart
            or ErrorCode.UnknownTopicId or ErrorCode.Local_UnknownTopic);
        if (exception.Error.IsFatal) return null;
        if (exception is not TopicPartitionOffsetException offsets)
            return Retry(exception.Error) ? exception.Error : null;
        var failures = offsets.Results.Select(r => r.Error).Where(e => e.IsError).ToArray();
        return failures.All(Retry) ? failures.FirstOrDefault() : null;
    }

    // Retain the expected ID across consumer replacements without changing cross-SDK inbox IDs.
    internal sealed class TopicIdentity(string? pinned)
    {
        private string? expected = pinned;
        private readonly bool verifyEveryRecord = pinned != null;
        public bool NeedsCheck { get; set; } = true;

        public void Observe(Error error)
        {
            if (error.Code is ErrorCode.UnknownTopicOrPart or ErrorCode.Local_UnknownTopic or ErrorCode.UnknownTopicId)
                NeedsCheck = true;
        }

        public async Task ProbeAsync(IAdminClient admin, string topic, Action<Error> warn)
        {
            NeedsCheck = true;
            try { await VerifyAsync(admin, topic); }
            catch (KafkaException ex) when (!ex.Error.IsFatal) { warn(ex.Error); }
        }

        public async Task VerifyAsync(IAdminClient admin, string topic)
        {
            // A same-size replacement can arrive without a rebalance. Explicit pins trade
            // one metadata request per record for checking even in that case.
            if (!NeedsCheck && !verifyEveryRecord) return;
            try
            {
                var result = await admin.DescribeTopicsAsync(TopicCollection.OfTopicNames([topic]),
                    new() { RequestTimeout = TimeSpan.FromSeconds(2) });
                var id = result.TopicDescriptions.Single().TopicId;
                if (id is null || (id.MostSignificantBits == 0 && id.LeastSignificantBits == 0))
                {
                    if (expected != null) throw new InvalidDataException($"Kafka cannot verify the topic ID of '{topic}'.");
                }
                else
                {
                    expected ??= id.ToString();
                    if (expected != id.ToString())
                        throw new InvalidDataException($"Kafka topic '{topic}' changed ID from {expected} to {id}. Use a new input name and group for the replacement topic.");
                }
                NeedsCheck = false;
            }
            catch (Confluent.Kafka.Admin.DescribeTopicsException ex)
            {
                throw new KafkaException(ex.Results.TopicDescriptions.Single().Error);
            }
            finally { await Task.Yield(); } // Leave the admin poll thread before returning or closing.
        }
    }

    internal static async Task ConsumeAsync(IConsumer<byte[], byte[]> consumer,
        Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> admit, CancellationToken token,
        Action<Error> warn, Func<Task>? checkTopic, TimeSpan? probeInterval = null, Func<Task>? beforeAdmission = null)
    {
        var idleTimeout = probeInterval ?? TimeSpan.FromSeconds(15);
        var lastActivity = Stopwatch.GetTimestamp();
        while (!token.IsCancellationRequested)
        {
            ConsumeResult<byte[], byte[]>? record;
            try { record = consumer.Consume(TimeSpan.FromMilliseconds(250)); }
            catch (ConsumeException ex) when (!ex.Error.IsFatal && ex.Error.Code is
                ErrorCode.UnknownTopicOrPart or ErrorCode.Local_UnknownTopic or ErrorCode.Local_AllBrokersDown
                or ErrorCode.Local_Transport or ErrorCode.UnknownTopicId)
            {
                warn(ex.Error);
                await Task.Delay(250, token);
                continue;
            }
            token.ThrowIfCancellationRequested();
            if (record is null)
            {
                if (checkTopic is null || Stopwatch.GetElapsedTime(lastActivity) < idleTimeout) continue;
                try { await checkTopic(); }
                finally
                {
                    // Confluent may complete the probe inline on its admin poll thread.
                    // Move off that thread before polling again or joining it during disposal.
                    await Task.Yield();
                }
                lastActivity = Stopwatch.GetTimestamp();
                continue;
            }
            lastActivity = Stopwatch.GetTimestamp();
            if (beforeAdmission != null) await beforeAdmission();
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
                    try { consumer.Commit(record); }
                    catch (KafkaException ex) when (!ex.Error.IsFatal && ex.Error.Code == ErrorCode.Local_State)
                    {
                        // The assignment was revoked during admission. Rejoin before consuming again.
                        throw new KafkaException(new Error(ErrorCode.Local_AssignmentLost, ex.Error.Reason));
                    }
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
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdown.Token);
        linked.Token.ThrowIfCancellationRequested();
        // Synchronize creation and enqueue with disposal. Kafka can confirm many records in flight.
        Task<DeliveryResult<byte[], byte[]>> pending;
        lock (producerLock)
        {
            ObjectDisposedException.ThrowIf(shutdown.IsCancellationRequested, this);
            producer ??= new ProducerBuilder<byte[], byte[]>(new ProducerConfig
            {
                BootstrapServers = servers, EnableIdempotence = true, Acks = Acks.All, MessageTimeoutMs = 30000
            }).Build();
            // Shutdown can begin while waiting for the lock or constructing the producer.
            linked.Token.ThrowIfCancellationRequested();
            pending = producer.ProduceAsync(topic, new Message<byte[], byte[]>
            {
                Key = message.Key == null ? null! : Utf8.GetBytes(message.Key),
                Value = message.Body, Headers = headers
            }, linked.Token);
        }
        var delivery = await pending;
        if (delivery.Status != PersistenceStatus.Persisted)
            throw new IOException($"Kafka delivery of {message.Id} not confirmed.");
    }

    public async ValueTask DisposeAsync()
    {
        await shutdown.CancelAsync();
        IProducer<byte[], byte[]>? current;
        lock (producerLock)
        {
            current = producer;
            producer = null;
        }
        using (current)
        {
            if (current != null && current.Flush(TimeSpan.FromSeconds(1)) != 0)
                warn("Kafka shutdown with unconfirmed deliveries. Pending outbox messages may be retried.");
        }
    }
}
