using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace AutoOrg.Runtime.Vertex;

/// <summary>
/// The Google Gen AI SDK reports Gemini thinking tokens in <see cref="UsageDetails.ReasoningTokenCount"/>,
/// separate from <see cref="UsageDetails.OutputTokenCount"/>. Gemini bills thinking tokens as output, so this
/// wrapper folds them into the output count once. The harness ceilings and budget accounting then include them.
/// </summary>
internal sealed class VertexUsageChatClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        IncludeReasoningTokens(response.Usage);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
        {
            foreach (var content in update.Contents)
            {
                if (content is UsageContent usage) IncludeReasoningTokens(usage.Details);
            }
            yield return update;
        }
    }

    internal static void IncludeReasoningTokens(UsageDetails? usage)
    {
        if (usage?.ReasoningTokenCount is not { } reasoning || reasoning <= 0) return;
        usage.OutputTokenCount = (usage.OutputTokenCount ?? 0) + reasoning;
        usage.ReasoningTokenCount = null;
    }
}
