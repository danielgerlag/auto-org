using System.Globalization;
using System.Text;
using Amqp;
using Amqp.Framing;
using AutoOrg.Core;

namespace AutoOrg.Messaging.Amqp;

public sealed class AmqpProviderFactory : IMessagingProviderFactory
{
    public string Provider => "amqp";

    public IMessagingProvider Create(MessagingConnection connection)
    {
        if (!connection.Options.TryGetValue("url", out var url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("amqp" or "amqps") || uri.Host.Length == 0)
            throw new ArgumentException("AMQP requires an amqp:// or amqps:// broker url.");
        return new AmqpProvider(new Address(url));
    }
}

internal sealed class AmqpProvider(Address broker) : IMessagingProvider
{
    private readonly CancellationTokenSource _closed = new();

    private static string Endpoint(IReadOnlyDictionary<string, string> options) =>
        options.TryGetValue("address", out var address) && !string.IsNullOrWhiteSpace(address)
            ? address : throw new ArgumentException("AMQP requires a non-empty address.");

    public async Task RunAsync(MessagingInput input, Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> admit,
        CancellationToken cancellationToken)
    {
        var address = Endpoint(input.Options);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token);
        var token = lifetime.Token;
        if (token.IsCancellationRequested) return;
        var connection = await new ConnectionFactory().CreateAsync(broker, token);
        try
        {
            var attached = new TaskCompletionSource<Attach>(TaskCreationOptions.RunContinuationsAsynchronously);
            var request = new Attach
            {
                Source = new Source { Address = address },
                Target = new Target(),
                SndSettleMode = SenderSettleMode.Unsettled,
                RcvSettleMode = ReceiverSettleMode.First
            };
            var receiver = new ReceiverLink(new Session(connection), Guid.NewGuid().ToString(), request,
                (_, response) => attached.TrySetResult(response));
            receiver.AddClosedCallback((_, _) => attached.TrySetException(new IOException("AMQP attach failed.")));
            var peer = await attached.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            // An omitted snd-settle-mode (attach field 3) means mixed, not unsettled.
            if (!peer.HasField(3) || peer.SndSettleMode != SenderSettleMode.Unsettled)
                throw new IOException("AMQP input requires unsettled deliveries.");
            receiver.SetCredit(1, true);
            while (!token.IsCancellationRequested)
            {
                using var delivery = await receiver.ReceiveAsync(TimeSpan.FromMilliseconds(250));
                if (delivery is null)
                {
                    if (receiver.IsClosed) throw new IOException("AMQP receiver closed unexpectedly.");
                    continue;
                }
                switch (await AdmitAsync(delivery, address, admit, token))
                {
                    case AdmissionDisposition.Accept: receiver.Accept(delivery); break;
                    case AdmissionDisposition.Reject: receiver.Reject(delivery, null); break;
                    default: receiver.Release(delivery); break;
                }
            }
        }
        finally
        {
            await connection.CloseAsync();
        }
    }

    internal static async Task<AdmissionDisposition> AdmitAsync(Message delivery, string address,
        Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> admit, CancellationToken token)
    {
        if (token.IsCancellationRequested) return AdmissionDisposition.Retry;
        var props = delivery.Properties;
        if (props is null) return AdmissionDisposition.Reject;
        var id = Scalar(props.GetMessageId());
        var body = delivery.Body switch
        {
            byte[] bytes => bytes,
            Data[] sections => sections.SelectMany(section => section.Binary).ToArray(),
            string text => Encoding.UTF8.GetBytes(text),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(id) || body is null) return AdmissionDisposition.Reject;
        var headers = new Dictionary<string, string>();
        if (delivery.ApplicationProperties is { } properties)
            foreach (string key in properties.Map.Keys)
                headers[key] = Scalar(properties[key]);
        var metadata = new Dictionary<string, string> { ["address"] = address };
        if (props.GetCorrelationId() is { } correlation) metadata["correlation_id"] = Scalar(correlation);
        if (props.Subject is { } subject) metadata["subject"] = subject;
        try
        {
            return await admit(new BrokerMessage(id, body, headers, metadata, props.GroupId), token);
        }
        catch (Exception)
        {
            // Admission may have failed after persisting. Redeliver with the same logical ID.
            return AdmissionDisposition.Retry;
        }
    }

    private static string Scalar(object? value) => value switch
    {
        byte[] bytes => Convert.ToBase64String(bytes),
        bool flag => flag ? "true" : "false",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
    };

    public async Task SendAsync(MessagingOutput output, BrokerMessage message, CancellationToken cancellationToken)
    {
        var address = Endpoint(output.Options);
        ArgumentException.ThrowIfNullOrWhiteSpace(message.Id);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token);
        lifetime.Token.ThrowIfCancellationRequested();
        var connection = await new ConnectionFactory().CreateAsync(broker, lifetime.Token);
        try
        {
            var sender = new SenderLink(new Session(connection), Guid.NewGuid().ToString(), address);
            using var delivery = new Message
            {
                Header = new Header { Durable = true },
                BodySection = new Data { Binary = message.Body },
                Properties = new Properties { MessageId = message.Id },
                ApplicationProperties = new ApplicationProperties()
            };
            if (message.Key is not null) delivery.Properties.GroupId = message.Key;
            if (message.Metadata.TryGetValue("correlation_id", out var correlation))
                delivery.Properties.CorrelationId = correlation;
            if (message.Metadata.TryGetValue("subject", out var subject)) delivery.Properties.Subject = subject;
            foreach (var (key, value) in message.Headers) delivery.ApplicationProperties[key] = value;
            await sender.SendAsync(delivery, TimeSpan.FromSeconds(30)).WaitAsync(lifetime.Token);
        }
        finally
        {
            await connection.CloseAsync();
        }
    }

    public ValueTask DisposeAsync() => new(_closed.CancelAsync());
}
