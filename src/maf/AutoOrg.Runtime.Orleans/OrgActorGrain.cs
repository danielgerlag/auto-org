using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using Orleans;
using Orleans.Runtime;
using Orleans.Timers;

namespace AutoOrg.Runtime.Orleans;

[GenerateSerializer]
public sealed class OrleansEnvelopeDto
{
    [Id(0)] public string EnvelopeId { get; set; } = "";
    [Id(1)] public string CorrelationId { get; set; } = "";
    [Id(2)] public string Sender { get; set; } = "";
    [Id(3)] public string Target { get; set; } = "";
    [Id(4)] public string MsgType { get; set; } = "";
    [Id(5)] public Dictionary<string, string> PayloadJson { get; set; } = new(StringComparer.Ordinal);
}

[GenerateSerializer]
public sealed class PendingOutboxItemDto
{
    [Id(0)] public string Kind { get; set; } = "";
    [Id(1)] public string IdempotencyKey { get; set; } = "";
    [Id(2)] public string TargetOrTool { get; set; } = "";
    [Id(3)] public string OpOrMsgType { get; set; } = "";
    [Id(4)] public Dictionary<string, string> ArgsJson { get; set; } = new(StringComparer.Ordinal);
}

[GenerateSerializer]
public sealed class OrleansActorRecord
{
    [Id(0)] public bool Initialized { get; set; }
    [Id(1)] public Dictionary<string, string> FieldsJson { get; set; } = new(StringComparer.Ordinal);
    [Id(2)] public HashSet<string> ProcessedEnvelopeIds { get; set; } = new(StringComparer.Ordinal);
    [Id(3)] public List<PendingOutboxItemDto> PendingOutbox { get; set; } = [];
    [Id(4)] public List<string> Escalations { get; set; } = [];
}

public interface IOrgActorGrain : IGrainWithStringKey
{
    Task<string> ReceiveEnvelopeAsync(OrleansEnvelopeDto envelope);
    Task<int> FlushPendingOutboxAsync();
    Task<OrleansActorRecord> InspectStateAsync();
    Task TriggerReminderForTestAsync(string reminderName);
}

public interface IOrleansEffectHost
{
    Task<object?> ExecutePreCommitAsync(string correlationId, string actorName, PreCommitEffect effect, CancellationToken ct = default);
    Task DispatchOutboxItemAsync(string correlationId, string actorName, string entityKey, PendingOutboxItemDto item, CancellationToken ct = default);
    Task RecordSlaEscalationAsync(string correlationId, string actorName, string entityKey, string roleName, string outcome, CancellationToken ct = default);
}

/// <summary>
/// Plane 1 Generic Microsoft Orleans Virtual Grain.
/// ONE grain class serves EVERY `.aorg` actor in any verified OrgBundle (zero generated grain classes!).
/// Key format: "{ActorName}::{EntityKey}"
/// </summary>
public sealed class OrgActorGrain(
    OrgBundle bundle,
    IOrleansEffectHost effectHost,
    IReminderRegistry reminderRegistry,
    [PersistentState("orgActor", "AutoOrgStore")] IPersistentState<OrleansActorRecord> storage)
    : Grain, IOrgActorGrain, IRemindable
{
    private readonly OrgStepKernel _kernel = new(bundle.Spec);

    private (string ActorName, string EntityKey, ActorDecl Decl) ResolveIdentity()
    {
        var rawKey = this.GetPrimaryKeyString();
        var sep = rawKey.IndexOf("::", StringComparison.Ordinal);
        if (sep <= 0) throw new InvalidOperationException($"Invalid OrgActorGrain key '{rawKey}'. Expected 'ActorName::EntityKey'.");
        var actorName = rawKey[..sep];
        var entityKey = rawKey[(sep + 2)..];
        var decl = bundle.Spec.Actors.First(a => a.Name == actorName);
        return (actorName, entityKey, decl);
    }

    public async Task<string> ReceiveEnvelopeAsync(OrleansEnvelopeDto dto)
    {
        var (actorName, entityKey, decl) = ResolveIdentity();
        var currentState = RehydrateState(decl);

        var env = new OrgEnvelope(
            dto.EnvelopeId, dto.CorrelationId, dto.Sender, dto.Target, dto.MsgType,
            dto.PayloadJson.ToDictionary(kv => kv.Key, kv => DeserializeScalar(kv.Value), StringComparer.Ordinal));

        var session = _kernel.BeginTurn(decl, entityKey, currentState, env);
        var step = session.Advance();

        // Phase 1: Pre-Commit Effect Loop over copy-on-write draft
        while (step is NeedPreCommitEffect need)
        {
            var val = await effectHost.ExecutePreCommitAsync(dto.CorrelationId, actorName, need.Effect);
            step = session.Resume(need.ContinuationId, val);
        }

        switch (step)
        {
            case DuplicateEnvelopeIgnored:
                // Even on duplicate redelivery, drain any crashed pending outbox!
                if (storage.State.PendingOutbox.Count > 0)
                    await FlushPendingOutboxAsync();
                return "DuplicateIgnored";

            case GuardBlocked:
                return "GuardBlocked";

            case ContractViolation cv:
                throw new OrgSecurityViolationException($"{cv.Code}: {cv.Detail}");

            case Committed committed:
                // Phase 2A: Persist NewState + ProcessedEnvelopeId + PendingOutbox ATOMICALLY BEFORE external side effects!
                storage.State.Initialized = true;
                storage.State.FieldsJson = SerializeFields(committed.NewState.Fields);
                storage.State.ProcessedEnvelopeIds = committed.NewState.ProcessedEnvelopeIds;
                storage.State.PendingOutbox.AddRange(committed.Outbox.Select(ToOutboxDto));
                await storage.WriteStateAsync();

                // Register real Orleans SLA Reminders for any human `request_approval` outbox items!
                foreach (var req in committed.Outbox.OfType<RequestApprovalOutbox>())
                {
                    await reminderRegistry.RegisterOrUpdateReminder(
                        this.GetGrainId(),
                        reminderName: $"sla:{req.RoleName}:{dto.CorrelationId}:{req.BoundHash}",
                        dueTime: TimeSpan.FromMinutes(1),
                        period: TimeSpan.FromMinutes(1));
                }

                // Phase 2B: Flush persisted Outbox (if this crashes, WriteStateAsync already committed safely for replay!)
                await FlushPendingOutboxAsync();
                return "Committed";

            default:
                return step.GetType().Name;
        }
    }

    public async Task<int> FlushPendingOutboxAsync()
    {
        var (actorName, entityKey, _) = ResolveIdentity();
        int flushed = 0;
        while (storage.State.PendingOutbox.Count > 0)
        {
            var next = storage.State.PendingOutbox[0];
            await effectHost.DispatchOutboxItemAsync(entityKey, actorName, entityKey, next);
            storage.State.PendingOutbox.RemoveAt(0);
            await storage.WriteStateAsync();
            flushed++;
        }
        return flushed;
    }

    public Task<OrleansActorRecord> InspectStateAsync() => Task.FromResult(storage.State);

    public async Task ReceiveReminder(string reminderName, TickStatus status)
    {
        if (reminderName.StartsWith("sla:", StringComparison.Ordinal))
        {
            var parts = reminderName.Split(':');
            var roleName = parts.Length > 1 ? parts[1] : "UnknownRole";
            var corrId = parts.Length > 2 ? parts[2] : "";
            var (actorName, entityKey, _) = ResolveIdentity();

            var role = bundle.Spec.Roles.FirstOrDefault(r => r.Name == roleName);
            var outcome = role?.TimeoutAction == "escalate" && role.EscalateTarget is not null
                ? $"sla_escalated->{role.EscalateTarget}"
                : "sla_default_reject";

            storage.State.Escalations.Add($"{roleName}:{outcome}");
            await storage.WriteStateAsync();
            await effectHost.RecordSlaEscalationAsync(corrId, actorName, entityKey, roleName, outcome);

            var rem = await reminderRegistry.GetReminder(this.GetGrainId(), reminderName);
            if (rem is not null)
                await reminderRegistry.UnregisterReminder(this.GetGrainId(), rem);
        }
    }

    public Task TriggerReminderForTestAsync(string reminderName)
        => ReceiveReminder(reminderName, default);

    private ActorInstanceState RehydrateState(ActorDecl decl)
    {
        if (!storage.State.Initialized)
            return ActorInstanceState.CreateInitial(decl);
        var fields = storage.State.FieldsJson.ToDictionary(kv => kv.Key, kv => DeserializeScalar(kv.Value), StringComparer.Ordinal);
        return new ActorInstanceState(fields, new HashSet<string>(storage.State.ProcessedEnvelopeIds, StringComparer.Ordinal));
    }

    private static Dictionary<string, string> SerializeFields(Dictionary<string, object?> fields)
        => fields.ToDictionary(
            kv => kv.Key,
            kv => System.Text.Json.JsonSerializer.Serialize(kv.Value is IEnumerable<string> set ? set.ToArray() : kv.Value),
            StringComparer.Ordinal);

    private static object? DeserializeScalar(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.ValueKind switch
        {
            System.Text.Json.JsonValueKind.True => true,
            System.Text.Json.JsonValueKind.False => false,
            System.Text.Json.JsonValueKind.Number => doc.RootElement.TryGetInt32(out var iv) ? iv : doc.RootElement.GetDouble(),
            System.Text.Json.JsonValueKind.Array => doc.RootElement.EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal),
            System.Text.Json.JsonValueKind.Null => null,
            _ => doc.RootElement.GetString()
        };
    }

    private static PendingOutboxItemDto ToOutboxDto(OutboxEffect eff) => eff switch
    {
        InvokeIrreversibleToolOutbox irr => new PendingOutboxItemDto
        {
            Kind = "irreversible_tool",
            IdempotencyKey = irr.IdempotencyKey,
            TargetOrTool = irr.ToolName,
            OpOrMsgType = irr.OpName,
            ArgsJson = SerializeFields(irr.NamedArgs.ToDictionary(k => k.Key, k => k.Value, StringComparer.Ordinal))
        },
        EmitMessageOutbox em => new PendingOutboxItemDto
        {
            Kind = "emit",
            TargetOrTool = em.Target,
            OpOrMsgType = em.MsgType,
            ArgsJson = SerializeFields(em.Payload)
        },
        RequestApprovalOutbox ra => new PendingOutboxItemDto
        {
            Kind = "request_approval",
            TargetOrTool = ra.RoleName,
            OpOrMsgType = ra.BoundHash
        },
        AppendMemoryOutbox am => new PendingOutboxItemDto
        {
            Kind = "append_memory",
            TargetOrTool = am.MemoryName,
            OpOrMsgType = am.Entry
        },
        EscalateOutbox esc => new PendingOutboxItemDto
        {
            Kind = "escalate",
            TargetOrTool = esc.RoleName,
            OpOrMsgType = esc.Reason
        },
        _ => throw new NotSupportedException(eff.GetType().Name)
    };
}
