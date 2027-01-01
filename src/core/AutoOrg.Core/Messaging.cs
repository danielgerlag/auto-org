using System.Reflection;

namespace AutoOrg.Core;

public sealed record MessagingConnection(string Name, string Provider, IReadOnlyDictionary<string, string> Options);

public sealed record MessagingInput(
    string Name, string Connection, string Message, string Target, string Sender,
    IReadOnlyDictionary<string, string> Options,
    IReadOnlyDictionary<string, MessageValue>? Map = null,
    MessageValue? CorrelationId = null, MessageFilter? Filter = null);

public sealed record MessagingOutput(
    string Name, string Connection, string Message, IReadOnlyDictionary<string, string> Options,
    IReadOnlyDictionary<string, MessageValue>? Body = null,
    IReadOnlyDictionary<string, MessageValue>? Headers = null,
    MessageValue? Key = null, MessageFilter? Filter = null);

public sealed record MessageValue(string? Path, object? Literal = null, string? Convert = null, object? Default = null);
public sealed record MessageFilter(string Path, object Expected);

/// <summary>Id identifies a logical message across retries, never a delivery attempt.</summary>
public sealed record BrokerMessage(
    string Id, byte[] Body, IReadOnlyDictionary<string, string> Headers,
    IReadOnlyDictionary<string, string> Metadata, string? Key = null);

public enum AdmissionDisposition { Retry, Accept, Reject }

public interface IMessagingProviderFactory
{
    string Provider { get; }
    /// <summary>Check provider-specific options for this connection before starting any consumers.</summary>
    void Validate(MessagingConnection connection, IEnumerable<MessagingInput> inputs, IEnumerable<MessagingOutput> outputs) { }

    IMessagingProvider Create(MessagingConnection connection);

    /// <summary>Report operational warnings to the host without requiring a logging dependency in plugins.</summary>
    IMessagingProvider Create(MessagingConnection connection, Action<string> warn) => Create(connection);
}

public interface IMessagingProvider : IAsyncDisposable
{
    /// <summary>
    /// Run until cancelled. Acknowledge only Accept; retry exceptions and Retry, permanently
    /// reject or dead-letter Reject. Never commit past an unsettled delivery.
    /// </summary>
    Task RunAsync(MessagingInput input, Func<BrokerMessage, CancellationToken, Task<AdmissionDisposition>> admit,
        CancellationToken cancellationToken);

    /// <summary>Complete only after broker confirmation. Throw on failure or uncertain delivery.</summary>
    Task SendAsync(MessagingOutput output, BrokerMessage message, CancellationToken cancellationToken);
}

public static class MessagingProviders
{
    /// <summary>Discover public, parameterless factories in explicitly trusted plugin assemblies.</summary>
    public static IReadOnlyDictionary<string, IMessagingProviderFactory> Discover(IEnumerable<Assembly> assemblies)
    {
        var factories = new Dictionary<string, IMessagingProviderFactory>(StringComparer.Ordinal);
        foreach (var type in assemblies.Distinct().SelectMany(a => a.GetExportedTypes()))
        {
            if (type.IsAbstract || !typeof(IMessagingProviderFactory).IsAssignableFrom(type)) continue;
            var factory = (IMessagingProviderFactory)Activator.CreateInstance(type)!;
            if (string.IsNullOrWhiteSpace(factory.Provider) || !factories.TryAdd(factory.Provider, factory))
                throw new OrgBindingsValidationException($"Empty or duplicate messaging provider '{factory.Provider}'.");
        }
        return factories;
    }
}
