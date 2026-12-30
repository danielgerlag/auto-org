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
/// even if a model spins in an infinite tool-call loop.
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

    public static bool IsTerminalActionTool(string? name) =>
        !string.IsNullOrEmpty(name) &&
        (name.StartsWith("emit_", StringComparison.Ordinal) || name.StartsWith("escalate_", StringComparison.Ordinal));

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        int turn = Interlocked.Increment(ref _turnsUsed);
        if (turn > maxTurns)
            throw new OrgHarnessBudgetExceededException(agentName, $"exceeded hard max_turns={maxTurns}");

        long usedBefore = Interlocked.Read(ref _tokensUsed);
        if (usedBefore >= maxTotalTokens)
            throw new OrgHarnessBudgetExceededException(agentName, $"exceeded hard token budget={maxTotalTokens}");

        IEnumerable<ChatMessage> effectiveMessages = messages;
        ChatOptions? effectiveOptions = options;

        bool isFinalTurn = maxTurns >= 2 && turn == maxTurns;
        bool isWrapUpWarning = !isFinalTurn &&
            ((maxTurns >= 3 && turn == maxTurns - 1) ||
             (maxTotalTokens > 0 && usedBefore >= (long)(maxTotalTokens * 0.80)));

        if (isFinalTurn)
        {
            effectiveMessages = PrependOrMergeSystemNotice(
                messages,
                "[AutoOrg Harness] Final turn reached. Stop calling exploratory tools and emit your required output message now.");

            if (options?.Tools is { Count: > 0 } tools && tools.Any(t => IsTerminalActionTool(t.Name)))
            {
                effectiveOptions = options.Clone();
                effectiveOptions.Tools = tools.Where(t => IsTerminalActionTool(t.Name)).ToList();
            }
        }
        else if (isWrapUpWarning)
        {
            effectiveMessages = PrependOrMergeSystemNotice(
                messages,
                $"[AutoOrg Harness] Budget notice: {maxTurns - turn} turn(s) remaining ({usedBefore}/{maxTotalTokens} tokens used). Wrap up exploration and emit your output message soon.");
        }

        var response = await base.GetResponseAsync(effectiveMessages, effectiveOptions, cancellationToken).ConfigureAwait(false);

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

    private static List<ChatMessage> PrependOrMergeSystemNotice(IEnumerable<ChatMessage> messages, string notice)
    {
        var list = messages.ToList();
        if (list.Count > 0 && list[0].Role == ChatRole.System)
        {
            var existing = list[0].Text ?? "";
            list[0] = new ChatMessage(ChatRole.System, string.IsNullOrEmpty(existing) ? notice : $"{existing}\n\n{notice}");
        }
        else
        {
            list.Insert(0, new ChatMessage(ChatRole.System, notice));
        }
        return list;
    }

}
