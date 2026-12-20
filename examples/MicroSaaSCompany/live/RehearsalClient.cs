using System.Text.Json;
using Microsoft.Extensions.AI;

namespace PulseMetrics;

// A deterministic chat participant, not a second workflow engine. The MAF
// harness invokes every tool and emit, exactly as it does for a remote model.
internal sealed class RehearsalClient : IChatClient
{
    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var history = messages.ToList();
        var start = history.FindLastIndex(m => m.Role == ChatRole.User);
        var prompt = history[start].Text;
        var input = JsonSerializer.Deserialize<JsonElement>(prompt[prompt.IndexOf('{')..]);
        var results = history.Skip(start).SelectMany(m => m.Contents.OfType<FunctionResultContent>()).ToList();
        if (results.Any(r => r.Exception is not null))
            throw new InvalidOperationException("A rehearsal tool failed.", results.First(r => r.Exception is not null).Exception);
        // Leave time to see the failed CI receipt before the next revision starts.
        var revising = results.Count == 0 && input.TryGetProperty("revision", out var revision) && revision.GetInt32() > 1;
        await Task.Delay(revising ? 1800 : 350, cancellationToken);
        var ticket = input.GetProperty("ticket_id").GetString();
        var args = new Dictionary<string, object?> { ["ticket_id"] = ticket };
        string Result(int index) => results[index].Result?.ToString() ?? throw new InvalidDataException("Missing tool result.");
        JsonElement Data(int index) => JsonSerializer.Deserialize<JsonElement>(Result(index));
        ChatResponse Call(string operation) => new(new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent($"call_{results.Count}", operation, args)]));

        switch (prompt.Split('`')[1], results.Count)
        {
            case ("SupportPrompt", 0): return Call("Helpdesk_read_ticket");
            case ("SupportPrompt", 1):
                args["summary"] = Data(0).GetProperty("subject").GetString();
                return Call("emit_TicketBrief_to_SupportDeskActor");
            case ("WorkOrder", 0): return Call("Roadmap_read_issue");
            case ("WorkOrder", 1): return Call("Signal_diagnose");
            case ("WorkOrder", 2):
                args["revision"] = input.GetProperty("revision").GetInt32();
                args["summary"] = Data(0).GetProperty("implementation").GetString();
                return Call("CodeWorkspace_prepare_patch");
            case ("WorkOrder", 3):
                args["build_hash"] = Result(2);
                return Call("emit_ReleaseCandidate_to_ReleaseGateActor");
            case ("FeatureShipped", 0): return Call("AdInsights_get_funnel");
            case ("FeatureShipped", 1):
                var funnel = Data(0);
                args["headline"] = $"{funnel.GetProperty("feature")} is here. Try it in PulseMetrics.";
                args["ad_spend_usd"] = funnel.GetProperty("recommended_usd").GetInt32();
                return Call("emit_CampaignProposal_to_CampaignGateActor");
            case ("WeeklyReview", 0):
                args.Clear();
                return Call("Books_weekly_report");
            case ("WeeklyReview", 1):
                var report = Data(0);
                args["priority"] = report.GetProperty("top_request").GetString();
                args["weekly_budget_usd"] = report.GetProperty("suggested_budget").GetInt32();
                args["rationale"] = report.GetProperty("guidance").GetString();
                return Call("emit_PlanProposal_to_OperationsActor");
            case ("SupportPrompt", 2) or ("WorkOrder", 4) or ("FeatureShipped", 2) or ("WeeklyReview", 2):
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done."));
            default:
                throw new InvalidOperationException("Unexpected rehearsal turn. Check the live company message contracts.");
        }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates()) yield return update;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
