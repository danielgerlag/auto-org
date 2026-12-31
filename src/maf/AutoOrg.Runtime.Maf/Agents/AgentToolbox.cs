using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.Extensions.AI;

namespace AutoOrg.Runtime.Maf;

/// <summary>What an agent's tools did during one turn, and the sandbox they run in once it is bound.</summary>
internal sealed class AgentToolUse
{
    private readonly List<OrgEnvelope> _emits = [];
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);
    public bool Emitted => Emits.Count > 0;
    public IReadOnlyList<OrgEnvelope> Emits { get { lock (_emits) return _emits.ToArray(); } }
    public string? CapReason { get; set; }
    /// <summary>Set when a tool was denied by a budget, so the turn does not record the same breach again.</summary>
    public bool BudgetBreachRecorded { get; set; }
    public ActiveCallerSandbox? CallerSandbox { get; set; }
    /// <summary>
    /// Tells the sandbox manager which locks the turn holds. Each tool call needs it, because a driver can make the call from a
    /// flow of its own.
    /// </summary>
    public Func<IDisposable>? MarkLocksHeld { get; set; }

    public void CountCall() => Interlocked.Increment(ref _calls);
    public void RecordEmit(OrgEnvelope envelope) { lock (_emits) _emits.Add(envelope); }
}

/// <summary>
/// Counts a tool's calls. After the first one, a failed turn is never run again. Runs each with the turn's locks marked as held.
/// </summary>
internal sealed class CountedTool(AIFunction inner, AgentToolUse use) : DelegatingAIFunction(inner)
{
    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        use.CountCall();
        using var heldLocks = use.MarkLocksHeld?.Invoke();
        return await base.InvokeCoreAsync(arguments, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>What a tool family needs to build one turn's tools.</summary>
internal sealed record AgentToolContext(AgentActivation Activation, AgentToolUse Use, IAgentTurnDelivery Delivery);

/// <summary>
/// A memory tool that tells the model when the access is gone. A turn keeps the tools it started with, and an upgrade during
/// the turn may have revoked what they do.
/// </summary>
internal sealed class MemoryTool(AIFunction inner, AgentActivation activation, OrgEventLog events) : DelegatingAIFunction(inner)
{
    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        try
        {
            return await base.InvokeCoreAsync(arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (MemoryAccessDeniedException ex)
        {
            events.RecordFlight(activation.CorrelationId, $"Agent:{activation.Agent.Name}", "AGENT_TOOL_ERROR", $"{Name}: {ex.Message}");
            return $"ERROR: tool call '{Name}' failed: {ex.Message}";
        }
    }
}

/// <summary>Builds an agent's capability-jailed tools. An agent can only do what a tool built here lets it do.</summary>
internal sealed class AgentToolbox(
    OrgRuntimeConfig config,
    IReadOnlyDictionary<string, IOrgToolAdapter> adapters,
    ScopedMemoryBroker memory,
    CorrelationFiles files,
    BudgetGate budget,
    OrgEventLog events)
{
    private readonly EmitTools _emit = new(config, budget, files, events);
    private readonly DecisionTools _decisions = new(config, events);
    private readonly PrivateMemoryTools _privateMemory = new(memory, events);
    private readonly SharedMemoryTools _sharedMemory = new(memory, events);
    private readonly ExternalTools _external = new(adapters, config, budget, files, events);
    private readonly FileTools _files = new(budget, files, events);

    public List<AITool> Build(AgentToolContext turn)
    {
        var tools = new List<AITool>();
        _emit.AddTo(tools, turn);
        _decisions.AddTo(tools, turn);
        var memoryTools = new List<AITool>();
        _privateMemory.AddTo(memoryTools, turn);
        _sharedMemory.AddTo(memoryTools, turn);
        tools.AddRange(memoryTools.Cast<AIFunction>().Select(tool => new MemoryTool(tool, turn.Activation, events)));
        _external.AddTo(tools, turn);
        _files.AddTo(tools, turn);
        return Counted(tools, turn.Use);
    }

    /// <summary>Builds the <c>sandbox_*</c> tools for a sandbox bound to this turn.</summary>
    public List<AITool> BuildSandboxTools(AgentActivation activation, AgentToolUse use, ActiveCallerSandbox sandbox)
        => Counted(SandboxAiTools.Build(
            sandbox.Sandbox,
            files.Store,
            files.Scope,
            onAudit: (kind, detail) => events.RecordFlight(activation.CorrelationId, $"Sandbox:{activation.Agent.Name}", kind, detail),
            onFileCreated: file => files.Register(activation.CorrelationId, [file]),
            profile: sandbox.Profile), use);

    private static List<AITool> Counted(IEnumerable<AITool> tools, AgentToolUse use)
        => tools.Select(tool => (AITool)new CountedTool((AIFunction)tool, use)).ToList();
}
