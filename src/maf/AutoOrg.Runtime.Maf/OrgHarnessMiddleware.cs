using Microsoft.Extensions.AI;

using AutoOrg.Runtime;

namespace AutoOrg.Runtime.Maf;

public sealed class OrgHarnessBudgetExceededException(string agentName, string reason) : Exception($"Harness ceiling exceeded on '{agentName}': {reason}")
{
    public string AgentName { get; } = agentName;
    public string Reason { get; } = reason;
}

/// <summary>
/// Hard runtime middleware wrapping any Microsoft.Extensions.AI `IChatClient` (both ChatCompletions and Responses).
/// Enforces `max_turns` and `max_tokens` OUTSIDE the LLM so TLA+'s deterministic escalation liveness holds
/// even if a model spins in an infinite tool-call loop!
/// </summary>
public sealed class OrgHarnessEnforcingChatClient(
    IChatClient innerClient,
    string agentName,
    int maxTurns,
    int maxTotalTokens = 250_000,
    Action<int, int>? onTurnUsage = null) : DelegatingChatClient(innerClient)
{
    private int _turnsUsed;
    private long _tokensUsed;
    private long _inputTokens;
    private long _outputTokens;

    public int TurnsUsed => _turnsUsed;
    public long TokensUsed => Interlocked.Read(ref _tokensUsed);
    public long InputTokens => Interlocked.Read(ref _inputTokens);
    public long OutputTokens => Interlocked.Read(ref _outputTokens);

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.Increment(ref _turnsUsed) > maxTurns)
            throw new OrgHarnessBudgetExceededException(agentName, $"exceeded hard max_turns={maxTurns}");

        if (Interlocked.Read(ref _tokensUsed) >= maxTotalTokens)
            throw new OrgHarnessBudgetExceededException(agentName, $"exceeded hard token budget={maxTotalTokens}");

        var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);

        long inDelta = response.Usage?.InputTokenCount ?? 0;
        long outDelta = response.Usage?.OutputTokenCount ?? 0;
        if (inDelta > 0) Interlocked.Add(ref _inputTokens, inDelta);
        if (outDelta > 0) Interlocked.Add(ref _outputTokens, outDelta);
        if (inDelta > 0 || outDelta > 0) onTurnUsage?.Invoke((int)inDelta, (int)outDelta);
        long delta = inDelta + outDelta;
        if (Interlocked.Add(ref _tokensUsed, delta) > maxTotalTokens)
            throw new OrgHarnessBudgetExceededException(agentName, $"exceeded hard token budget={maxTotalTokens} (used={_tokensUsed})");

        return response;
    }
}
