using System.Diagnostics;
using AutoOrg.Core;
using AutoOrg.Runtime;
using static AutoOrg.Runtime.ConstrainedTokenJudge;

namespace AutoOrg.Runtime.Bedrock;

/// <summary>
/// System-1 judge over Bedrock Converse. Asks for a single digit and reads that token.
/// Converse does not expose a uniform logprob distribution, so the verdict is a hard assignment
/// inside the same value domain the proof checker explores (noul 0 or 1, one choice, one score index).
/// Guardrail and content-filter stops fail closed, matching Foundry.
/// </summary>
public sealed class BedrockJudgeDriver
{
    private readonly OrgRuntimeConfig _config;
    private readonly IBedrockConverseClient _client;

    public BedrockJudgeDriver(OrgRuntimeConfig config, IBedrockConverseClient client)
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
        if (!BedrockProviders.IsBedrock(binding.Provider))
            throw new InvalidOperationException($"Decision tier '{judge.DecisionTier}' is not a Bedrock tier.");
        var mode = string.IsNullOrWhiteSpace(binding.Mode) ? BedrockProviders.JudgeMode : binding.Mode;
        if (!string.Equals(mode, BedrockProviders.JudgeMode, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Decision tier '{judge.DecisionTier}' uses provider 'bedrock', which only supports mode '{BedrockProviders.JudgeMode}' (got '{binding.Mode}').");
        if (string.IsNullOrWhiteSpace(binding.Deployment))
            throw new InvalidOperationException($"Decision tier '{judge.DecisionTier}' is missing a Bedrock model id.");

        var evidenceText = string.Join("\n---\n", evidenceValues.Select(v => v?.ToString() ?? ""));
        var tasks = judge.Questions.Select(q => EvaluateSingleQuestionAsync(binding.Deployment, evidenceText, q, ct)).ToList();
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);

        return Aggregate(results, sw);
    }

    private async Task<SingleQuestionResult> EvaluateSingleQuestionAsync(
        string modelId,
        string evidence,
        JudgeQuestion question,
        CancellationToken ct)
    {
        var (systemPrompt, labels) = PromptFor("Bedrock", question);
        var call = new BedrockConverseCall
        {
            ModelId = modelId,
            System = systemPrompt,
            Messages = [new BedrockMessage("user", [new BedrockTextBlock($"<EVIDENCE>\n{evidence}\n</EVIDENCE>")])],
            MaxTokens = 16,
            Temperature = 0
        };

        BedrockConverseResult response;
        try
        {
            response = await _client.ConverseAsync(call, ct).ConfigureAwait(false);
        }
        catch (BedrockConverseException ex) when (ex.ContentFiltered)
        {
            LogJudgeFailure(question.Name, ex);
            return FailClosed(question, "guardrail", 0, 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogJudgeFailure(question.Name, ex);
            var code = ex is BedrockConverseException bedrock ? bedrock.Code : ex.GetType().Name;
            return Uncertain(question, $"{question.Name}=ERR({code}): {OneLine(ex)}", 0, 0);
        }

        if (BedrockProviders.IsBlockedStop(response.StopReason))
            return FailClosed(question, response.StopReason, response.InputTokens, response.OutputTokens);

        return ParseAnswer(question, response.Text, labels, response.InputTokens, response.OutputTokens);
    }

    internal static Action<string> WriteError { get; set; } = static line => Console.Error.WriteLine(line);

    private static void LogJudgeFailure(string question, Exception ex)
    {
        var inner = ex.InnerException;
        var detail = inner is null
            ? ex.Message
            : $"{ex.Message} | {inner.GetType().Name}: {inner.Message}";
        var code = ex is BedrockConverseException bedrock ? bedrock.Code : ex.GetType().Name;
        WriteError($"[autoorg.bedrock] judge '{question}' failed: {code}: {detail}");
        Activity.Current?.AddException(ex);
    }

    private static string OneLine(Exception ex)
    {
        var text = ex.InnerException?.Message;
        if (string.IsNullOrWhiteSpace(text)) text = ex.Message;
        text = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return text.Length <= 240 ? text : text[..240];
    }
}
