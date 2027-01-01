using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Authentication;
using System.Text;
using Amqp;
using Amqp.Framing;
using Amqp.Handler;
using AutoOrg.Core;

namespace AutoOrg.Messaging.Amqp;

public sealed class AmqpProviderFactory : IMessagingProviderFactory
{
    public string Provider => "amqp";

    public IMessagingProvider Create(MessagingConnection connection) => Create(connection, Console.Error.WriteLine);

    public IMessagingProvider Create(MessagingConnection connection, Action<string> warn)
    {
        var broker = Broker(connection);
        return new AmqpProvider(token => ConnectAsync(broker, TimeSpan.FromSeconds(30), token), warn);
    }

    // AMQPNetLite's cancellation token alone does not interrupt a pending SASL read.
    private sealed class Handshake(CancellationToken token) : IHandler, IDisposable
    {
        private CancellationTokenRegistration _abort;
        public bool CanHandle(EventId id) => id == EventId.SocketConnect;
        public void Handle(Event e) => _abort = token.Register(static s => ((Socket)s!).Dispose(), e.Context);
        public void Dispose() => _abort.Dispose();
    }

    internal static async Task<Connection> ConnectAsync(Address broker, TimeSpan timeout, CancellationToken token)
    {
        var factory = new ConnectionFactory();
        factory.AMQP.IdleTimeout = 60_000;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        using var handshake = new Handshake(deadline.Token);
        try
        {
            return await factory.CreateAsync(broker, deadline.Token, handshake);
        }
        catch (Exception ex) when (deadline.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("AMQP connection handshake timed out.", ex);
        }
    }

    public void Validate(MessagingConnection connection, IEnumerable<MessagingInput> inputs, IEnumerable<MessagingOutput> outputs)
    {
        Broker(connection);
        foreach (var input in inputs)
        {
            Endpoint(input.Options);
            Credit(input.Options);
        }
        foreach (var output in outputs) Endpoint(output.Options);
    }

    private static Address Broker(MessagingConnection connection)
    {
        if (!connection.Options.TryGetValue("url", out var url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("amqp" or "amqps") || uri.Host.Length == 0)
            throw new OrgBindingsValidationException("AMQP requires an amqp:// or amqps:// broker 'url'.");
        try { return new Address(url); }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            // AMQPNetLite parser errors can include the original URL with credentials.
            throw new OrgBindingsValidationException("AMQP requires a valid broker 'url'.");
        }
    }

    internal static string Endpoint(IReadOnlyDictionary<string, string> options) =>
        options.TryGetValue("address", out var address) && !string.IsNullOrWhiteSpace(address)
            ? address : throw new OrgBindingsValidationException("AMQP requires 'address'.");

    internal static int Credit(IReadOnlyDictionary<string, string> options)
    {
        if (!options.TryGetValue("credit", out var value)) return 1;
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var credit) && credit > 0
            ? credit : throw new OrgBindingsValidationException("AMQP requires a positive integer 'credit'.");
    }
}

internal sealed class AmqpProvider(Func<CancellationToken, Task<Connection>> connect, Action<string> warn) : IMessagingProvider
{
    private readonly CancellationTokenSource _closed = new();
    private readonly ConcurrentDictionary<string, Destination> _destinations = new();

    private sealed class Destination
    {
        internal readonly SemaphoreSlim Gate = new(1);
        internal SenderLink? Sender;

        internal async Task ResetAsync()
        {
            var sender = Sender;
            Sender = null;
            if (sender != null) await CloseAsync(sender.Session.Connection);
        }

        internal async Task CloseSenderAsync()
        {
            await Gate.WaitAsync();
            try { await ResetAsync(); }
            finally { Gate.Release(); }
        }
    }

    private static async Task CloseAsync(Connection connection)
    {
        if (connection.IsClosed) return;
        try { await connection.CloseAsync(TimeSpan.FromSeconds(2), null); }
        catch (Exception ex) when (ex is IOException or TimeoutException or SocketException or AmqpException)
        {
            // Closing an already disconnected transport must not mask the original error.
        }
    }

    private static bool IsTransient(Exception ex) => ex switch
    {
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData } => false,
        IOException or TimeoutException or SocketException => true,
        AmqpException amqp => amqp.Error.Condition.ToString() is "amqp:connection:forced"
            or "amqp:link:detach-forced" or "amqp:internal-error" or "amqp:resource-limit-exceeded",
        _ => false
    };

    public async Task RunAsync(MessagingInput input, Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> admit,
        CancellationToken cancellationToken)
    {
        var address = AmqpProviderFactory.Endpoint(input.Options);
        var credit = AmqpProviderFactory.Credit(input.Options);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token);
        var token = lifetime.Token;
        var delay = 1;
        var connectedOnce = false;
        var interruptedHandshakes = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                Connection connection;
                try { connection = await connect(token); }
                catch (Exception ex) when (!token.IsCancellationRequested && ex is OperationCanceledException or IOException)
                {
                    // AMQPNetLite can wrap failed TLS negotiation or cancel setup on a peer close.
                    for (var cause = ex.InnerException; cause != null; cause = cause.InnerException)
                    {
                        if (cause is AuthenticationException or ArgumentException or FormatException or NotSupportedException
                            || (cause is AmqpException or SocketException && !IsTransient(cause)))
                            ExceptionDispatchInfo.Throw(cause);
                    }
                    if (ex is not OperationCanceledException) throw;
                    if (!connectedOnce && ++interruptedHandshakes >= 3)
                        throw new InvalidOperationException(
                            "AMQP connection setup interrupted three times. Check the broker port and TLS settings.", ex);
                    throw new IOException("AMQP connection setup interrupted.", ex);
                }
                connectedOnce = true;
                await ConsumeAsync(connection, address, credit, admit, () => delay = 1, token);
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                if (token.IsCancellationRequested) return;
                var reason = ex is AmqpException amqp ? amqp.Error.Condition.ToString() : ex.Message;
                warn($"AMQP input '{input.Name}' disconnected ({reason}). Reconnecting in {delay}s.");
                await Task.Delay(TimeSpan.FromSeconds(delay), token);
                delay = Math.Min(30, delay * 2);
            }
        }
    }

    private static async Task ConsumeAsync(Connection connection, string address, int credit,
        Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> admit, Action onDelivery, CancellationToken token)
    {
        ReceiverLink? receiver = null;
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
            receiver = new ReceiverLink(new Session(connection), Guid.NewGuid().ToString(), request,
                (_, response) => attached.TrySetResult(response));
            receiver.AddClosedCallback((_, error) => attached.TrySetException(error == null
                ? new IOException("AMQP attach failed.") : new AmqpException(error)));
            var peer = await attached.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            // An omitted snd-settle-mode (attach field 3) means mixed, not unsettled.
            if (!peer.HasField(3) || peer.SndSettleMode != SenderSettleMode.Unsettled)
                throw new InvalidOperationException("AMQP input requires unsettled deliveries.");
            receiver.SetCredit(credit, true);
            while (!token.IsCancellationRequested)
            {
                using var delivery = await receiver.ReceiveAsync(TimeSpan.FromMilliseconds(250));
                if (delivery is null)
                {
                    if (IsClosing(receiver)) throw Disconnect(receiver);
                    continue;
                }
                onDelivery();
                switch (await AdmitAsync(delivery, address, admit, token))
                {
                    case AdmissionDisposition.Accept: receiver.Accept(delivery); break;
                    case AdmissionDisposition.Reject: receiver.Reject(delivery, null); break;
                    default: receiver.Release(delivery); break;
                }
            }
        }
        catch (AmqpException ex) when (ex.Error.Condition.ToString() == "amqp:illegal-state"
            && receiver != null && IsClosing(receiver))
        {
            // A close during receive or settlement can surface as a local state error.
            throw Disconnect(receiver);
        }
        finally
        {
            await CloseAsync(connection);
        }
    }

    private static bool IsClosing(ReceiverLink receiver) =>
        receiver.IsClosed || receiver.Session.IsClosed || receiver.Session.Connection.IsClosed ||
        receiver.LinkState >= LinkState.DetachPipe || receiver.Session.SessionState >= SessionState.EndReceived ||
        receiver.Session.Connection.ConnectionState >= ConnectionState.CloseReceived;

    private static Exception Disconnect(ReceiverLink receiver)
    {
        var error = receiver.Error ?? receiver.Session.Error ?? receiver.Session.Connection.Error;
        return error != null ? new AmqpException(error) : new IOException("AMQP receiver closed unexpectedly.");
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
        var address = AmqpProviderFactory.Endpoint(output.Options);
        ArgumentException.ThrowIfNullOrWhiteSpace(message.Id);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token);
        var token = lifetime.Token;
        var destination = _destinations.GetOrAdd(address, _ => new Destination());
        await destination.Gate.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            if (destination.Sender is not { IsClosed: false, Session.IsClosed: false, Session.Connection.IsClosed: false })
            {
                await destination.ResetAsync();
                var connection = await connect(token);
                try
                {
                    destination.Sender = new SenderLink(new Session(connection), Guid.NewGuid().ToString(), address);
                }
                catch
                {
                    await CloseAsync(connection);
                    throw;
                }
            }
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
            await destination.Sender.SendAsync(delivery, TimeSpan.FromSeconds(30)).WaitAsync(token);
        }
        catch
        {
            // The result may be uncertain. Leave retry decisions to the outbox.
            await destination.ResetAsync();
            throw;
        }
        finally
        {
            destination.Gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _closed.CancelAsync();
        await Task.WhenAll(_destinations.Values.Select(destination => destination.CloseSenderAsync()));
    }
}
