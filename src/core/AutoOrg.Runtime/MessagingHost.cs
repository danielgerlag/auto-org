using AutoOrg.Core;

namespace AutoOrg.Runtime;

public enum InputFailurePolicy { FailFast, Restart, Degraded }

/// <summary>One provider per connection. Keep alive until the engine has finished draining its outbox.</summary>
public sealed class MessagingHost : IAsyncDisposable
{
    private readonly Dictionary<string, IMessagingProvider> _providers = new(StringComparer.Ordinal);
    public MessagingBindings Bindings { get; }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _unavailable = new();
    public int UnavailableInputs => _unavailable.Count;
    public IReadOnlyDictionary<string, InputFailurePolicy> FailurePolicies { get; set; }
        = new Dictionary<string, InputFailurePolicy>();

    public event Action<string>? Warning;
    private void Warn(string message)
    {
        if (Warning is not { } handlers) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(message); }
            catch (Exception) { /* A logging failure must not change delivery or retry semantics. */ }
        }
    }

    public CancellationToken ApplicationStopping { get; set; }

    private readonly string _org;
    private readonly string _identity;
    private MessagingHost(string org, MessagingBindings bindings, string? deploymentScope)
    {
        (_org, Bindings) = (org, bindings);
        _identity = deploymentScope is null ? org : IngressLane.EncodeLengthPrefixed(org, deploymentScope);
    }

    public static void Validate(OrgSpec spec, MessagingBindings bindings)
    {
        bindings.Validate(spec);
        if (bindings.Outputs.Count == 0) return;
        var messages = bindings.Outputs.Values.Select(o => o.Message).ToHashSet(StringComparer.Ordinal);
        if (spec.Agents.SelectMany(a => a.Emits).Any(e => messages.Contains(e.MsgType) && e.Targets.Contains("External"))
            || spec.Actors.Where(a => a.IsStateless).SelectMany(a => a.Handlers)
                .SelectMany(h => StaticAnalyzer.FlattenStmts(h.Body)).OfType<EmitStmt>()
                .Any(e => messages.Contains(e.MsgType) && e.Targets.Contains("External")))
            throw new OrgBindingsValidationException("Broker outputs require stateful actor emitters with a durable outbox.");
    }

    public static void Validate(OrgSpec spec, MessagingBindings bindings,
        IReadOnlyDictionary<string, IMessagingProviderFactory> factories)
    {
        Validate(spec, bindings);
        foreach (var connection in bindings.Connections.Values)
        {
            if (!factories.TryGetValue(connection.Provider, out var factory))
                throw new OrgBindingsValidationException($"Messaging provider '{connection.Provider}' is not installed.");
            factory.Validate(connection,
                bindings.Inputs.Values.Where(i => i.Connection == connection.Name),
                bindings.Outputs.Values.Where(o => o.Connection == connection.Name));
        }
    }

    public static async Task<MessagingHost> OpenAsync(OrgSpec spec, MessagingBindings bindings,
        IReadOnlyDictionary<string, IMessagingProviderFactory> factories, string? deploymentScope = null)
    {
        Validate(spec, bindings, factories);
        var host = new MessagingHost(spec.Name, bindings, deploymentScope);
        try
        {
            foreach (var connection in bindings.Connections.Values)
                host._providers.Add(connection.Name, factories[connection.Provider].Create(connection, host.Warn));
            return host;
        }
        catch
        {
            await host.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static string Summary(Exception error)
    {
        var detail = error.Message.AsSpan();
        var end = detail.IndexOfAny('\r', '\n');
        if (end >= 0) detail = detail[..end];
        return detail[..Math.Min(512, detail.Length)].ToString();
    }

    public async Task RunAsync(IngressInbox inbox, CancellationToken ct)
    {
        if (inbox.Engine.ActiveBundle.Spec.Name != _org)
            throw new OrgBindingsValidationException("The messaging host and ingress inbox belong to different organizations.");
        if (!inbox.Store.Capabilities.Split(';').Contains("durable"))
            throw new OrgBindingsValidationException("Messaging inputs require a durable ingress inbox.");

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task ConsumeAsync(MessagingInput input)
        {
            var policy = FailurePolicies.GetValueOrDefault(input.Name);
            var delay = 1;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var run = _providers[input.Connection].RunAsync(input, (message, token) =>
                        AdmitAsync(inbox, input, message, token), stop.Token);
                    if (!run.IsCompleted) _unavailable.TryRemove(input.Name, out _);
                    await run.ConfigureAwait(false);
                    if (!stop.IsCancellationRequested)
                        throw new InvalidOperationException($"Messaging input '{input.Name}' stopped unexpectedly.");
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    var message = $"Input '{input.Name}' failed ({ex.GetType().Name}): {Summary(ex)}";
                    _unavailable[input.Name] = 0;
                    if (policy == InputFailurePolicy.FailFast)
                    {
                        await stop.CancelAsync().ConfigureAwait(false);
                        throw new InvalidOperationException(message, ex);
                    }
                    Warn($"{message} ({policy})");
                    if (policy == InputFailurePolicy.Degraded) return;
                    try { await Task.Delay(TimeSpan.FromSeconds(delay), stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                    delay = Math.Min(60, delay * 2);
                }
            }
        }
        await Task.WhenAll(Bindings.Inputs.Values.Select(ConsumeAsync)).ConfigureAwait(false);
    }

    private async Task<AdmissionDisposition> AdmitAsync(IngressInbox inbox, MessagingInput input,
        BrokerMessage message, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return AdmissionDisposition.Retry;
        var spec = inbox.Engine.ActiveBundle.Spec;
        try
        {
            var envelope = MessagingMapper.MapInput(spec, input, message);
            if (envelope is null) return AdmissionDisposition.Accept;
            var id = "mb_" + InboxEntryCodec.Sha256Hex(IngressLane.EncodeLengthPrefixed(_identity, input.Connection, input.Name, message.Id));
            envelope = envelope with { EnvelopeId = id, RootEnvelopeId = id };
            var hash = InboxEntryCodec.EnvelopeSha256(envelope);
            await inbox.AdmitAsync(new IngressSubmission(envelope, hash, inbox.PodId, $"messaging:{input.Name}", "async"), ct)
                .ConfigureAwait(false);
            return AdmissionDisposition.Accept;
        }
        catch (IngressRejectedException ex)
        {
            return ex.Code is IngressRejectedException.IdempotencyConflict or IngressRejectedException.InvalidPayload
                ? AdmissionDisposition.Reject : AdmissionDisposition.Retry;
        }
        catch (OperationCanceledException) { return AdmissionDisposition.Retry; }
        catch (Exception ex) when (ex is OrgBindingsValidationException or FormatException)
        {
            return AdmissionDisposition.Reject;
        }
    }

    public async Task DeliverAsync(ExternalOutputEvent output, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, ApplicationStopping);
        var envelope = new OrgEnvelope(output.EnvelopeId, output.CorrelationId, output.Sender, "External",
            output.MsgType, output.Payload, output.RootEnvelopeId);
        async Task PublishAsync(MessagingOutput binding)
        {
            var message = MessagingMapper.MapOutput(binding, envelope);
            if (message is null) return;
            var id = "mo_" + InboxEntryCodec.Sha256Hex(IngressLane.EncodeLengthPrefixed(_identity, binding.Connection, binding.Name, envelope.EnvelopeId));
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                await _providers[binding.Connection].SendAsync(binding, message with { Id = id }, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ApplicationStopping.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // The fabric lease and Orleans grain both preserve deferred work without charging a failure.
                throw new DeliveryDeferredException("messaging_shutdown");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var failure = new UnconfirmedSendException(binding.Name, ex);
                // Only the summary belongs in durable outbox state. Response bodies and
                // headers often follow the first line of an SDK exception.
                Warn($"{failure.Message} {Summary(ex)}");
                throw failure;
            }
        }
        await Task.WhenAll(Bindings.Outputs.Values.Where(o => o.Message == output.MsgType).Select(PublishAsync)).ConfigureAwait(false);
    }

    private sealed class UnconfirmedSendException(string name, Exception cause)
        : Exception($"Messaging output '{name}' was not confirmed ({cause.GetType().Name}).", cause), ITemporaryFailure;

    public async ValueTask DisposeAsync()
    {
        var providers = _providers.Values.ToArray();
        _providers.Clear();
        await Task.WhenAll(providers.Select(async p => await p.DisposeAsync().ConfigureAwait(false))).ConfigureAwait(false);
    }
}
