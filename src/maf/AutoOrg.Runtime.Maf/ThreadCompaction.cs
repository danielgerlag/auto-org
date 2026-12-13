using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AutoOrg.Core;
using Microsoft.Extensions.AI;

using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;

namespace AutoOrg.Runtime.Maf;

/// <summary>
/// Optional escape hatch for custom domain-specific thread compaction in Plane 3 C# code.
/// Most users configure `[threads.compaction]` declaratively in `bindings/aorg.&lt;env&gt;.toml` without implementing this.
/// </summary>
public interface IThreadCompactor
{
    Task<IReadOnlyList<ChatMessage>> CompactAsync(
        string agentName,
        IReadOnlyList<ChatMessage> conversationMessages,
        CompactionBindingEntry policy,
        CancellationToken ct = default);
}

/// <summary>
/// `DelegatingChatClient` implementing declarative `[threads.compaction]` (`none` | `sliding_window` | `summarize`)
/// across both Foundry ChatCompletions and Responses APIs. Preserves system instructions and never splits tool call/result pairs.
/// </summary>
public sealed class CompactingChatClient(
    IChatClient innerClient,
    string agentName,
    CompactionBindingEntry policy,
    IChatClient? summarizerClient = null,
    IThreadCompactor? customCompactor = null,
    Action<string>? onCompacted = null) : DelegatingChatClient(innerClient)
{
    private readonly ConcurrentDictionary<string, string> _summaryCache = new(StringComparer.Ordinal);

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        if (string.Equals(policy.Strategy, "none", StringComparison.OrdinalIgnoreCase))
            return await base.GetResponseAsync(list, options, cancellationToken).ConfigureAwait(false);

        var systemMsgs = new List<ChatMessage>();
        var convMsgs = new List<ChatMessage>();
        foreach (var m in list)
        {
            if (m.Role == ChatRole.System && convMsgs.Count == 0) systemMsgs.Add(m);
            else convMsgs.Add(m);
        }

        int estTokens = EstimateTokens(convMsgs);
        if (estTokens < policy.TriggerTokens)
            return await base.GetResponseAsync(list, options, cancellationToken).ConfigureAwait(false);

        if (customCompactor is not null)
        {
            var customCompacted = await customCompactor.CompactAsync(agentName, convMsgs, policy, cancellationToken).ConfigureAwait(false);
            onCompacted?.Invoke($"custom ({convMsgs.Count} -> {customCompacted.Count} msgs, ~{estTokens} tok)");
            return await base.GetResponseAsync(systemMsgs.Concat(customCompacted), options, cancellationToken).ConfigureAwait(false);
        }

        int cutIndex = FindSafeCutIndex(convMsgs, policy.KeepLastTurns);
        if (cutIndex <= 0)
            return await base.GetResponseAsync(list, options, cancellationToken).ConfigureAwait(false);

        var head = convMsgs.Take(cutIndex).ToList();
        var tail = convMsgs.Skip(cutIndex).ToList();

        ChatMessage headSummaryMsg;
        if (string.Equals(policy.Strategy, "summarize", StringComparison.OrdinalIgnoreCase))
        {
            var summaryText = await SummarizeHeadAsync(head, cancellationToken).ConfigureAwait(false);
            headSummaryMsg = new ChatMessage(ChatRole.User, $"[Compacted Conversation Summary — {head.Count} earlier messages]\n{summaryText}");
        }
        else
        {
            headSummaryMsg = new ChatMessage(ChatRole.User, $"[Sliding-Window Compaction: {head.Count} earlier messages trimmed to stay within context budget.]");
        }

        var compacted = new List<ChatMessage>(systemMsgs.Count + 1 + tail.Count);
        compacted.AddRange(systemMsgs);
        compacted.Add(headSummaryMsg);
        compacted.AddRange(tail);

        int afterTokens = EstimateTokens(compacted.Skip(systemMsgs.Count));
        onCompacted?.Invoke($"{policy.Strategy} ({convMsgs.Count} -> {1 + tail.Count} msgs, ~{estTokens} -> ~{afterTokens} tok)");
        return await base.GetResponseAsync(compacted, options, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> SummarizeHeadAsync(List<ChatMessage> head, CancellationToken ct)
    {
        var transcript = FormatTranscript(head);
        var cacheKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(transcript)));
        if (_summaryCache.TryGetValue(cacheKey, out var cached))
            return cached;

        var client = summarizerClient ?? InnerClient;
        var prompt = new List<ChatMessage>
        {
            new(ChatRole.System,
                "You are a precise conversation compactor. Distill the earlier conversation into a concise, " +
                "factual summary preserving user goals, decisions, verified hashes/IDs, tool outcomes, and open tasks. " +
                "Never invent facts."),
            new(ChatRole.User, $"Summarize these {head.Count} earlier messages:\n\n{transcript}")
        };
        var resp = await client.GetResponseAsync(prompt, options: null, cancellationToken: ct).ConfigureAwait(false);
        var text = string.IsNullOrWhiteSpace(resp.Text) ? "(empty summary)" : resp.Text.Trim();
        _summaryCache[cacheKey] = text;
        return text;
    }

    internal static int EstimateTokens(IEnumerable<ChatMessage> messages)
    {
        long chars = 0;
        foreach (var m in messages)
        {
            chars += (m.Text?.Length ?? 0) + 16;
            foreach (var c in m.Contents)
            {
                if (c is FunctionCallContent fc) chars += (fc.Name?.Length ?? 0) + 48;
                else if (c is FunctionResultContent fr) chars += (fr.Result?.ToString()?.Length ?? 0) + 24;
            }
        }
        return (int)(chars / 4);
    }

    /// <summary>
    /// Finds the index where the last `keepLastTurns` user-initiated turns begin,
    /// guaranteeing we never orphan a tool-result message from its preceding assistant tool call.
    /// </summary>
    internal static int FindSafeCutIndex(IList<ChatMessage> convMsgs, int keepLastTurns)
    {
        int userTurnsFound = 0;
        int cut = 0;
        for (int i = convMsgs.Count - 1; i >= 0; i--)
        {
            if (convMsgs[i].Role == ChatRole.User)
            {
                userTurnsFound++;
                if (userTurnsFound >= keepLastTurns)
                {
                    cut = i;
                    break;
                }
            }
        }
        // Never cut directly onto a Tool role message (move left to include its owning assistant tool_call)
        while (cut > 0 && convMsgs[cut].Role == ChatRole.Tool) cut--;
        return cut;
    }

    private static string FormatTranscript(List<ChatMessage> msgs)
    {
        var sb = new StringBuilder();
        foreach (var m in msgs)
        {
            sb.Append('[').Append(m.Role.Value).Append("] ");
            if (!string.IsNullOrEmpty(m.Text)) sb.AppendLine(m.Text);
            foreach (var c in m.Contents)
            {
                if (c is FunctionCallContent fc) sb.AppendLine($"  -> tool_call {fc.Name}");
                else if (c is FunctionResultContent fr) sb.AppendLine($"  <- tool_result {fr.Result}");
            }
        }
        return sb.ToString();
    }
}
