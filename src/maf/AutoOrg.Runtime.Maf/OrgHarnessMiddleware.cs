using Microsoft.Extensions.AI;

using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;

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
    int maxTotalTokens = 250_000) : DelegatingChatClient(innerClient)
{
    private int _turnsUsed;
    private long _tokensUsed;

    public int TurnsUsed => _turnsUsed;
    public long TokensUsed => _tokensUsed;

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

        long delta = (response.Usage?.InputTokenCount ?? 0) + (response.Usage?.OutputTokenCount ?? 0);
        if (Interlocked.Add(ref _tokensUsed, delta) > maxTotalTokens)
            throw new OrgHarnessBudgetExceededException(agentName, $"exceeded hard token budget={maxTotalTokens} (used={_tokensUsed})");

        return response;
    }
}
