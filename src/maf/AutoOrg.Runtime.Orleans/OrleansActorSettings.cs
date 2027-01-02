using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Metadata;
using Orleans.Runtime;
using Orleans.Serialization;

namespace AutoOrg.Runtime.Orleans;

/// <summary>
/// The bundle a silo's actor grains start from, the bindings they run it with, and the proof the host requires of it and of every
/// bundle a grain migrated to. Every silo must register it as a singleton.
/// </summary>
public sealed class OrleansActorSettings
{
    private const int MaxRememberedBundles = 64;

    private readonly IReadOnlyDictionary<string, double>? _tunables;
    private readonly IReadOnlyDictionary<string, AgentSandboxBindingEntry>? _agentSandboxes;
    private readonly IReadOnlyDictionary<string, ToolBindingEntry>? _tools;
    private readonly MessagingBindings? _messaging;
    private readonly ProofPolicy _proofPolicy;
    private readonly ProofTrustOptions _proofTrust;
    private readonly ConcurrentDictionary<string, Lazy<Task<BundleAdmission>>> _admissions = new(StringComparer.Ordinal);

    /// <param name="proofPolicy">The least proof a grain accepts, also for a bundle stored before this host started.</param>
    /// <param name="proofTrust">The keys and checks for <paramref name="proofPolicy"/>. <see cref="ProofTrustOptions.None"/> trusts no key.</param>
    /// <exception cref="OrgBundleIntegrityException"><paramref name="bundle"/> doesn't meet <paramref name="proofPolicy"/>.</exception>
    /// <exception cref="OrgBindingsValidationException">
    /// A <c>[tunables]</c> override isn't declared by <paramref name="bundle"/>, or is outside the range it was proven for. Or a
    /// <c>[delivery]</c> setting can't have any effect on grains, or agents that share workspaces could deadlock.
    /// </exception>
    public OrleansActorSettings(OrgBundle bundle, OrgRuntimeConfig config, ProofPolicy proofPolicy, ProofTrustOptions proofTrust)
    {
        ArgumentNullException.ThrowIfNull(proofTrust);
        bundle.VerifyIntegrity(proofPolicy, proofTrust);
        _proofPolicy = proofPolicy;
        _proofTrust = proofTrust;
        _tunables = config.TunableOverrides;
        _agentSandboxes = config.AgentSandboxBindings;
        _tools = config.ToolBindings;
        _messaging = config.Messaging;
        OrgBindingsLoader.ValidateWorkspaceLocks(_agentSandboxes, _tools, bundle.Spec);
        ValidateQueues(config);
        Delivery = CreateDelivery(bundle.Spec.Name, config.DeliveryBinding ?? DeliveryBindingEntry.Default);
        OutboxRetry = OutboxRetryPolicy.From(config.DeliveryBinding);
        Bundle = bundle;
        Kernel = CreateKernel(bundle.Spec);
    }

    public OrgBundle Bundle { get; }

    /// <summary>When a grain tries a failed effect again, and when it needs a person. From <c>[delivery] failure_*</c>.</summary>
    public OutboxRetryPolicy OutboxRetry { get; }

    /// <summary>The clock for <see cref="OutboxRetry"/>.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>
    /// Whether the retry window is over and delivering the effect could repeat an irreversible call. An agent or a stateless
    /// actor keeps nothing that shows whether its tools were called. A stateful actor ignores a message it already handled.
    /// </summary>
    public bool NeedsConfirmation(PendingOutboxItemDto item)
        => OutboxRetry.IsWindowOver(item.FirstFailedAtUtc, Time.GetUtcNow()) && item.Kind switch
        {
            "irreversible_tool" => true,
            "emit" => Bundle.Spec.Agents.Any(a => a.Name == item.TargetOrTool)
                || Bundle.Spec.Actors.Any(a => a.Name == item.TargetOrTool && a.IsStateless),
            _ => false
        };

    /// <exception cref="OutboxRetryWindowException">The effect <see cref="NeedsConfirmation"/>.</exception>
    internal void CheckRetryWindow(PendingOutboxItemDto item)
    {
        if (NeedsConfirmation(item)) throw new OutboxRetryWindowException(item.FirstFailedAtUtc!.Value, item.LastError);
    }

    /// <summary>The kernel for <see cref="Bundle"/>, with the overrides.</summary>
    internal OrgStepKernel Kernel { get; }

    /// <summary>
    /// The <c>[delivery]</c> limits that the grains of this silo share. <c>max_hops</c> is not applied here: the effect host counts
    /// hops when it sends an emit.
    /// </summary>
    internal InternalDeliveryController Delivery { get; }

    /// <summary>Check appliance options and the compiled law without starting a silo or accepting work.</summary>
    public static void ValidateDeployment(OrgSpec spec, OrgRuntimeConfig config, bool watch, string roleTaskMode)
    {
        if (watch)
            throw new NotSupportedException("--watch is not supported with --cluster orleans. Use rolling deploys or OrgActorGrain.MigrateStateAsync.");
        ValidateQueues(config);
        ValidateHandlers(spec, string.Equals(roleTaskMode, "webhook", StringComparison.OrdinalIgnoreCase));
    }

    private static void ValidateHandlers(OrgSpec spec, bool webhook)
    {
        foreach (var actor in spec.Actors)
            foreach (var handler in actor.Handlers)
                Visit(actor.Name, handler.Body);

        void Visit(string actor, IEnumerable<ActorStmt> body)
        {
            foreach (var statement in body)
                switch (statement)
                {
                    case IfStmt branch:
                        Visit(actor, branch.ThenBranch);
                        Visit(actor, branch.ElseBranch);
                        break;
                    case AssignRoleTaskStmt when webhook:
                        throw new NotSupportedException($"--role-tasks webhook is not supported with --cluster orleans for assignments in {actor}. Use --role-tasks deferred.");
                    case ScheduleReminderStmt reminder:
                        CheckDuration(actor, reminder.ReminderName, "after", reminder.AfterDuration);
                        if (reminder.EveryDuration is { } every)
                            CheckDuration(actor, reminder.ReminderName, "every", every);
                        break;
                }
        }
    }

    internal static void CheckDuration(string actor, string reminder, string clause, string value)
    {
        if (!DurationParser.TryParse(value, out var duration) || duration < TimeSpan.FromMinutes(1))
            throw new OrgBindingsValidationException(
                $"Orleans actor {actor} reminder {reminder} {clause} {value} requires at least 1m. Use a timer only if activation-local delivery is sufficient.");
    }

    private static void ValidateQueues(OrgRuntimeConfig config)
    {
        if (config.IngressBinding?.MaxWaitersPerKey > 0)
            throw new OrgBindingsValidationException(
                "[ingress] max_waiters_per_key cannot count the Orleans queue. Remove it or use max_inflight for a host-wide limit.");
        var binding = config.DeliveryBinding ?? DeliveryBindingEntry.Default;
        if (binding.MaxWaitersPerKey > 0)
            throw new OrgBindingsValidationException(
                "[delivery] max_waiters_per_key can't be applied on Orleans: messages for a busy grain wait in its Orleans queue, which can't be counted. Remove the setting.");
        if (binding.ReceiverWaitMs is not null && binding.Targets?.Values.Any(t => t.MaxConcurrency > 0) != true)
            throw new OrgBindingsValidationException(
                "[delivery] receiver_wait_ms has no effect on Orleans without a [delivery.targets.<Target>] max_concurrency: a message sent to a busy grain can't be taken back from its Orleans queue. Remove the setting or add a limit.");
    }

    private static InternalDeliveryController CreateDelivery(string orgName, DeliveryBindingEntry binding)
    {
        return new InternalDeliveryController(orgName, binding with
        {
            // An Orleans call times out, by default after 30 seconds. A sender that waited that long would count a failed attempt.
            ReceiverWaitMs = binding.ReceiverWaitMs ?? 5000,
            RetryBackoffMinMs = binding.RetryBackoffMinMs ?? 100,
            RetryBackoffMaxMs = binding.RetryBackoffMaxMs ?? 5000
        });
    }

    /// <summary>Waits for one of the actor's <c>[delivery.targets.&lt;Actor&gt;] max_concurrency</c> turns. Null when it has no limit.</summary>
    /// <param name="fromOutbox">The sender keeps the message and sends it again, so it doesn't wait longer than <c>receiver_wait_ms</c>.</param>
    /// <param name="isRetry">The message was refused before, so it goes first.</param>
    /// <exception cref="ActorBusyException">The limit was still reached after <c>receiver_wait_ms</c>.</exception>
    internal async Task<IDisposable?> AcquireTurnAsync(string actorName, bool fromOutbox, bool isRetry)
    {
        try { return await Delivery.AcquireTargetPermitOrDeferAsync(actorName, fromOutbox, isRetry, CancellationToken.None).ConfigureAwait(false); }
        catch (DeliveryDeferredException)
        {
            throw new ActorBusyException($"{actorName} already runs its [delivery.targets.{actorName}] max_concurrency of turns on this silo. Send the message again later.");
        }
    }

    /// <summary>A kernel for a bundle a grain migrated to, whose tunables may differ.</summary>
    internal OrgStepKernel CreateKernel(OrgSpec spec)
    {
        ValidateHandlers(spec, webhook: false);
        if (_messaging is not null) MessagingHost.Validate(spec, _messaging);
        OrgBindingsLoader.ValidateTunables(_tunables, spec);
        return new OrgStepKernel(spec, _tunables);
    }

    /// <summary>
    /// Refuses a migration to a bundle whose agents, together with those of <see cref="Bundle"/>, could wait for each other's
    /// workspaces forever. Silos of both run side by side while the grains migrate.
    /// </summary>
    internal void CheckWorkspaceLocks(OrgSpec next)
        => OrgBindingsLoader.ValidateWorkspaceLocks(_agentSandboxes, _tools, Bundle.Spec, next);

    /// <summary>
    /// Checks a stored or offered bundle against the host's policy. All grains of the silo share the answer, and the check runs off
    /// the grain's scheduler, because re-verifying a proof can take long.
    /// </summary>
    internal Task<BundleAdmission> AdmitAsync(string manifestJson)
    {
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(manifestJson)));
        if (_admissions.Count >= MaxRememberedBundles && !_admissions.ContainsKey(id)) _admissions.Clear();
        return _admissions.GetOrAdd(id, _ => new(() => Task.Run(() => Admit(manifestJson)))).Value;
    }

    private BundleAdmission Admit(string manifestJson)
    {
        try { return new(OrgBundle.FromManifestJson(manifestJson, _proofPolicy, _proofTrust), null); }
        catch (Exception ex)
        {
            // A stored manifest can be damaged in ways that the checks don't expect. The grain must still activate.
            OrgBundle? unverified = null;
            try { unverified = OrgBundle.ReadWithoutVerifying(manifestJson); } catch { }
            return new(unverified, ex.Message);
        }
    }
}

/// <summary>
/// The host's answer for one bundle. With a <paramref name="Refusal"/>, <paramref name="Bundle"/> is unverified and must not run. It is
/// null when the manifest can't be read.
/// </summary>
internal sealed record BundleAdmission(OrgBundle? Bundle, string? Refusal);

/// <summary>
/// The grain's stored bundle doesn't meet the host's proof policy. The grain runs no turns and delivers no effects until it is
/// migrated to a bundle that does.
/// </summary>
[GenerateSerializer]
public sealed class ActorBundleRejectedException(string message) : Exception(message);

/// <summary>
/// The actor runs as many turns on this silo as <c>[delivery.targets.&lt;Actor&gt;] max_concurrency</c> allows. Only a message with
/// <see cref="OrleansEnvelopeDto.FromOutbox"/> gets this. The turn didn't start, and the sending grain retries without counting a failure.
/// </summary>
[GenerateSerializer]
public sealed class ActorBusyException(string message) : Exception(message);

/// <summary>
/// The grain's outbox has effects that failed and wait for their next attempt, or for one that does. They are tried again by
/// themselves.
/// </summary>
[GenerateSerializer]
public sealed class OutboxWaitingException(string message) : Exception(message);

public static class OrleansActorServices
{
    /// <summary>
    /// Registers what the actor grains of a silo need, except its <see cref="IOrleansEffectHost"/>. Also lets every kind of
    /// exception travel between silos. By default Orleans replaces those of other libraries with a serialization error, so a
    /// grain on another silo could neither tell why an actor refused its message nor whether trying again can help.
    /// </summary>
    public static IServiceCollection AddOrgActorGrains(this IServiceCollection services, OrleansActorSettings settings)
        => services.AddSingleton(settings).Configure<ExceptionSerializationOptions>(o => o.SupportedExceptionTypeFilter = _ => true);
}

/// <summary>Stops a silo from starting without <see cref="OrleansActorSettings"/>: Orleans reads grain properties at startup.</summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class RequiresActorSettingsAttribute : Attribute, IGrainPropertiesProviderAttribute
{
    public void Populate(IServiceProvider services, Type grainClass, GrainType grainType, Dictionary<string, string> properties)
    {
        if (services.GetService(typeof(OrleansActorSettings)) is null)
            throw new OrgConfigurationException(
                $"{grainClass.Name} needs the bundle and its bindings. Register them with services.AddOrgActorGrains(new OrleansActorSettings(bundle, config, proofPolicy, proofTrust)).");
    }
}
