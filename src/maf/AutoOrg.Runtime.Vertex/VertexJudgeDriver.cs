using System.Diagnostics;
using AutoOrg.Core;
using AutoOrg.Runtime;
using static AutoOrg.Runtime.ConstrainedTokenJudge;

namespace AutoOrg.Runtime.Vertex;

/// <summary>
/// System-1 judge over Vertex AI Gemini. Asks for a single digit and reads that token.
/// Current Gemini models on Vertex AI do not return token logprobs, so the verdict is a hard assignment
/// inside the same value domain the proof checker explores (noul 0 or 1, one choice, one score index).
/// Thinking is disabled for the call so the digit fits a small output budget; a model that rejects a zero
/// thinking budget is retried once with default thinking. Safety and policy stops fail closed, matching Foundry.
/// </summary>
public sealed class VertexJudgeDriver
{
    internal const int JudgeMaxTokens = 16;
    internal const int ThinkingFallbackMaxTokens = 1024;

    private readonly OrgRuntimeConfig _config;
    private readonly IVertexGenerateClient _client;

    public VertexJudgeDriver(OrgRuntimeConfig config, IVertexGenerateClient client)
    {
        _config = config;
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public async Task<JudgeExecutionResult> EvaluateAsync(
        JudgeDecl judge,
        IReadOnlyList<object?> evidenceValues,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (!_config.TryResolveDecisionTier(judge.DecisionTier, out var binding))
            throw new InvalidOperationException($"Missing DecisionTier binding for '{judge.DecisionTier}'.");
        if (!VertexProviders.IsVertex(binding.Provider))
            throw new InvalidOperationException($"Decision tier '{judge.DecisionTier}' is not a Vertex AI tier.");
        if (!VertexProviders.IsSupportedJudgeMode(binding.Mode))
            throw new InvalidOperationException(
                $"Decision tier '{judge.DecisionTier}' uses provider 'vertex', which only supports mode '{VertexProviders.JudgeMode}' (got '{binding.Mode}').");
        if (string.IsNullOrWhiteSpace(binding.Deployment))
            throw new InvalidOperationException($"Decision tier '{judge.DecisionTier}' is missing a Vertex AI model id.");

        var evidenceText = string.Join("\n---\n", evidenceValues.Select(v => v?.ToString() ?? ""));
        var tasks = judge.Questions.Select(q => EvaluateSingleQuestionAsync(binding.Deployment, evidenceText, q, ct)).ToList();
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);

        return Aggregate(results, sw);
    }

    private async Task<SingleQuestionResult> EvaluateSingleQuestionAsync(
        string model,
        string evidence,
        JudgeQuestion question,
        CancellationToken ct)
    {
        var (systemPrompt, labels) = PromptFor("Vertex AI", question);
        var request = new VertexGenerateRequest(
            model,
            systemPrompt,
            $"<EVIDENCE>\n{evidence}\n</EVIDENCE>",
            JudgeMaxTokens,
            0f,
            DisableThinking: true);

        VertexGenerateResult response;
        try
        {
            try
            {
                response = await _client.GenerateAsync(request, ct).ConfigureAwait(false);
            }
            catch (VertexApiException ex) when (RejectsThinkingBudget(ex))
            {
                response = await _client.GenerateAsync(
                    request with { DisableThinking = false, MaxOutputTokens = ThinkingFallbackMaxTokens }, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogJudgeFailure(question.Name, ex);
            var code = ex is VertexApiException api ? $"HTTP_{api.StatusCode}" : ex.GetType().Name;
            return Uncertain(question, $"{question.Name}=ERR({code}): {OneLine(ex)}", 0, 0);
        }

        if (response.BlockReason is { Length: > 0 } block)
            return FailClosed(question, $"blocked:{block}", response.InputTokens, response.OutputTokens);
        if (VertexProviders.IsBlockedFinish(response.FinishReason))
            return FailClosed(question, response.FinishReason.ToLowerInvariant(), response.InputTokens, response.OutputTokens);

        return ParseAnswer(question, response.Text, labels, response.InputTokens, response.OutputTokens);
    }

    internal static bool RejectsThinkingBudget(VertexApiException ex)
        => ex.StatusCode == 400 && ex.Message.Contains("thinking", StringComparison.OrdinalIgnoreCase);

    internal static Action<string> WriteError { get; set; } = static line => Console.Error.WriteLine(line);

    private static void LogJudgeFailure(string question, Exception ex)
    {
        var code = ex is VertexApiException api ? $"HTTP_{api.StatusCode}" : ex.GetType().Name;
        WriteError($"[autoorg.vertex] judge '{question}' failed: {code}: {OneLine(ex)}");
        Activity.Current?.AddException(ex);
    }

    private static string OneLine(Exception ex)
    {
        var text = ex.Message;
        if (string.IsNullOrWhiteSpace(text)) text = ex.InnerException?.Message ?? ex.GetType().Name;
        text = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return text.Length <= 240 ? text : text[..240];
    }
}
