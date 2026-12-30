using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AutoOrg.Runtime.Maf;
using Microsoft.Extensions.AI;

namespace AutoOrg.Runtime.Bedrock;

public static class BedrockProviders
{
    public const string Name = "bedrock";
    public const string Protocol = "converse";
    public const string JudgeMode = "constrained_token";
    public const int DefaultMaxTokens = 4096;

    public static bool IsBedrock(string? provider)
        => string.Equals(provider, Name, StringComparison.OrdinalIgnoreCase);

    public static bool IsConverseProtocol(string? protocol)
        => string.IsNullOrWhiteSpace(protocol)
           || string.Equals(protocol, Protocol, StringComparison.OrdinalIgnoreCase);

    public static bool IsBlockedStop(string? stopReason)
    {
        var stop = stopReason ?? "";
        return stop.Equals("guardrail_intervened", StringComparison.OrdinalIgnoreCase)
               || stop.Equals("content_filtered", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsTransientError(string? code, int? statusCode = null)
    {
        if (statusCode is 429 or 503) return true;
        if (string.IsNullOrWhiteSpace(code)) return false;
        return code.Equals("ThrottlingException", StringComparison.OrdinalIgnoreCase)
               || code.Equals("Throttling", StringComparison.OrdinalIgnoreCase)
               || code.Equals("TooManyRequestsException", StringComparison.OrdinalIgnoreCase)
               || code.Equals("ServiceUnavailableException", StringComparison.OrdinalIgnoreCase)
               || code.Equals("ServiceUnavailable", StringComparison.OrdinalIgnoreCase)
               || code.Equals("RequestLimitExceeded", StringComparison.OrdinalIgnoreCase)
               || code.Equals("ModelNotReadyException", StringComparison.OrdinalIgnoreCase)
               || code.Equals("SlowDown", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class BedrockConverseException(
    string code,
    string message,
    bool contentFiltered,
    Exception? inner = null,
    int? statusCode = null,
    bool? isTransient = null,
    TimeSpan? retryAfter = null)
    : Exception(message, inner), ITransientModelError
{
    public string Code { get; } = code;
    public bool ContentFiltered { get; } = contentFiltered;
    public int? StatusCode { get; } = statusCode;
    public bool IsTransient { get; } = isTransient ?? (!contentFiltered && BedrockProviders.IsTransientError(code, statusCode));
    public TimeSpan? RetryAfter { get; } = retryAfter;
    string ITransientModelError.ErrorCode => Code;
}

public sealed class BedrockConverseCall
{
    public required string ModelId { get; init; }
    public string? System { get; init; }
    public required IReadOnlyList<BedrockMessage> Messages { get; init; }
    public IReadOnlyList<BedrockToolSpec> Tools { get; init; } = [];
    /// <summary><c>null</c> lets the model choose, <c>"any"</c> requires some tool, otherwise a specific tool name.</summary>
    public string? ToolChoice { get; init; }
    public int MaxTokens { get; init; } = BedrockProviders.DefaultMaxTokens;
    public float? Temperature { get; init; }
    public IReadOnlyList<string>? StopSequences { get; init; }
}

public sealed record BedrockMessage(string Role, IReadOnlyList<BedrockContentBlock> Blocks);

public abstract record BedrockContentBlock;
public sealed record BedrockTextBlock(string Text) : BedrockContentBlock;
public sealed record BedrockImageBlock(string Format, byte[] Bytes) : BedrockContentBlock;
public sealed record BedrockDocumentBlock(string Format, string Name, byte[] Bytes) : BedrockContentBlock;
public sealed record BedrockToolUseBlock(string Id, string Name, IReadOnlyDictionary<string, object?> Input) : BedrockContentBlock;
public sealed record BedrockToolResultBlock(string Id, string Text, bool IsError = false) : BedrockContentBlock;
public sealed record BedrockToolSpec(string Name, string Description, string JsonSchema);
public sealed record BedrockToolUse(string Id, string Name, IReadOnlyDictionary<string, object?> Input);

public sealed record BedrockConverseResult(
    string Text,
    IReadOnlyList<BedrockToolUse> ToolUses,
    string StopReason,
    int InputTokens,
    int OutputTokens);

public abstract record BedrockStreamEvent;
public sealed record BedrockTextDelta(string Text) : BedrockStreamEvent;
public sealed record BedrockToolStart(int Index, string Id, string Name) : BedrockStreamEvent;
public sealed record BedrockToolDelta(int Index, string InputFragment) : BedrockStreamEvent;
public sealed record BedrockToolStop(int Index) : BedrockStreamEvent;
public sealed record BedrockMessageStop(string StopReason) : BedrockStreamEvent;
public sealed record BedrockUsageEvent(int InputTokens, int OutputTokens) : BedrockStreamEvent;

public interface IBedrockConverseClient
{
    Task<BedrockConverseResult> ConverseAsync(BedrockConverseCall call, CancellationToken cancellationToken = default);
    IAsyncEnumerable<BedrockStreamEvent> ConverseStreamAsync(BedrockConverseCall call, CancellationToken cancellationToken = default);
}

/// <summary>
/// Microsoft.Extensions.AI chat client over the Bedrock Converse API.
/// One instance is bound to a model id or inference profile id and shares the process-wide AWS client.
/// </summary>
public sealed class BedrockConverseChatClient : IChatClient
{
    private readonly string _modelId;
    private readonly IBedrockConverseClient _client;
    private readonly ChatClientMetadata _metadata;

    public BedrockConverseChatClient(string modelId, IBedrockConverseClient client, string? region = null)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            throw new ArgumentException("Bedrock model id is required.", nameof(modelId));
        _modelId = modelId;
        _client = client ?? throw new ArgumentNullException(nameof(client));
        var host = string.IsNullOrWhiteSpace(region) ? "bedrock-runtime.amazonaws.com" : $"bedrock-runtime.{region}.amazonaws.com";
        _metadata = new ChatClientMetadata("amazon-bedrock", new Uri($"https://{host}"), modelId);
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var call = BuildCall(messages, options);
        BedrockConverseResult result;
        try
        {
            result = await _client.ConverseAsync(call, cancellationToken).ConfigureAwait(false);
        }
        catch (BedrockConverseException ex) when (ex.ContentFiltered)
        {
            return Finish(new BedrockConverseResult(ex.Message, [], "content_filtered", 0, 0), call.ModelId);
        }

        return Finish(result, call.ModelId);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var call = BuildCall(messages, options);
        var tools = new Dictionary<int, (string Id, string Name, StringBuilder Input)>();
        string? stop = null;
        int inputTokens = 0, outputTokens = 0;
        var streamed = false;

        await using var enumerator = _client.ConverseStreamAsync(call, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            var (hasEvent, blocked) = await TryMoveNextAsync(enumerator).ConfigureAwait(false);
            if (blocked is not null)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, blocked.Message) { FinishReason = ChatFinishReason.ContentFilter, ModelId = call.ModelId };
                yield break;
            }
            if (!hasEvent) break;

            streamed = true;
            switch (enumerator.Current)
            {
                case BedrockTextDelta text when text.Text.Length > 0:
                    yield return new ChatResponseUpdate(ChatRole.Assistant, text.Text) { ModelId = call.ModelId };
                    break;
                case BedrockToolStart start:
                    tools[start.Index] = (start.Id, start.Name, new StringBuilder());
                    break;
                case BedrockToolDelta delta:
                    if (tools.TryGetValue(delta.Index, out var partial))
                        partial.Input.Append(delta.InputFragment);
                    break;
                case BedrockToolStop stopEv when tools.Remove(stopEv.Index, out var done):
                    yield return ToolCallUpdate(done, call.ModelId);
                    break;
                case BedrockMessageStop messageStop:
                    stop = messageStop.StopReason;
                    break;
                case BedrockUsageEvent usage:
                    inputTokens = usage.InputTokens;
                    outputTokens = usage.OutputTokens;
                    break;
            }
        }

        // A tool block with no contentBlockStop still surfaces; truncated arguments fail in ParseArguments.
        foreach (var index in tools.Keys.Order().ToList())
            yield return ToolCallUpdate(tools[index], call.ModelId);

        if (!streamed && stop is null)
            yield break;

        var details = new UsageDetails
        {
            InputTokenCount = inputTokens,
            OutputTokenCount = outputTokens,
            TotalTokenCount = inputTokens + outputTokens
        };
        yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(details)])
        {
            FinishReason = MapFinish(stop),
            ModelId = call.ModelId
        };
    }

    private static async ValueTask<(bool HasEvent, BedrockConverseException? Blocked)> TryMoveNextAsync(IAsyncEnumerator<BedrockStreamEvent> enumerator)
    {
        try
        {
            return (await enumerator.MoveNextAsync().ConfigureAwait(false), null);
        }
        catch (BedrockConverseException ex) when (ex.ContentFiltered)
        {
            return (false, ex);
        }
    }

    private static ChatResponseUpdate ToolCallUpdate((string Id, string Name, StringBuilder Input) tool, string modelId)
        => new(ChatRole.Assistant, [new FunctionCallContent(tool.Id, tool.Name, ParseArguments(tool.Input.ToString()))])
        {
            ModelId = modelId
        };

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceKey is not null) return null;
        if (serviceType == typeof(ChatClientMetadata)) return _metadata;
        if (serviceType == typeof(IBedrockConverseClient)) return _client;
        return null;
    }

    public void Dispose() { }

    internal BedrockConverseCall BuildCall(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var systemParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(options?.Instructions))
            systemParts.Add(options.Instructions!);

        var converseMessages = new List<BedrockMessage>();
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.System)
            {
                var text = ReadText(message);
                if (text.Length > 0) systemParts.Add(text);
                continue;
            }

            var blocks = ReadBlocks(message);
            if (blocks.Count == 0) continue;
            var role = message.Role == ChatRole.Assistant ? "assistant" : "user";
            if (converseMessages.Count > 0 && converseMessages[^1].Role == role)
            {
                var merged = converseMessages[^1].Blocks.Concat(blocks).ToList();
                converseMessages[^1] = new BedrockMessage(role, merged);
            }
            else
            {
                converseMessages.Add(new BedrockMessage(role, blocks));
            }
        }

        if (converseMessages.Count > 0 && converseMessages[0].Role == "assistant")
            converseMessages.Insert(0, new BedrockMessage("user", [new BedrockTextBlock("[conversation continued]")]));

        var includeTools = options?.ToolMode is not NoneChatToolMode;
        string? toolChoice = null;
        if (options?.ToolMode is RequiredChatToolMode required)
            toolChoice = string.IsNullOrWhiteSpace(required.RequiredFunctionName) ? "any" : required.RequiredFunctionName;

        var tools = includeTools
            ? (options?.Tools ?? []).Select(ToToolSpec).Where(t => t is not null).Cast<BedrockToolSpec>().ToList()
            : [];

        return new BedrockConverseCall
        {
            ModelId = string.IsNullOrWhiteSpace(options?.ModelId) ? _modelId : options!.ModelId!,
            System = systemParts.Count == 0 ? null : string.Join("\n\n", systemParts),
            Messages = converseMessages,
            Tools = tools,
            ToolChoice = tools.Count == 0 ? null : toolChoice,
            MaxTokens = options?.MaxOutputTokens is int max && max > 0 ? max : BedrockProviders.DefaultMaxTokens,
            Temperature = options?.Temperature,
            StopSequences = options?.StopSequences is { } stops ? stops.ToList() : null
        };
    }

    private static ChatResponse Finish(BedrockConverseResult result, string modelId)
    {
        var contents = new List<AIContent>();
        if (!string.IsNullOrEmpty(result.Text))
            contents.Add(new TextContent(result.Text));
        foreach (var call in result.ToolUses)
            contents.Add(new FunctionCallContent(call.Id, call.Name, ToArgumentMap(call.Input)));
        if (contents.Count == 0)
            contents.Add(new TextContent(""));

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            FinishReason = MapFinish(result.StopReason),
            ModelId = modelId,
            Usage = new UsageDetails
            {
                InputTokenCount = result.InputTokens,
                OutputTokenCount = result.OutputTokens,
                TotalTokenCount = result.InputTokens + result.OutputTokens
            }
        };
    }

    private static ChatFinishReason MapFinish(string? stop) => stop switch
    {
        "tool_use" => ChatFinishReason.ToolCalls,
        "max_tokens" => ChatFinishReason.Length,
        "content_filtered" or "guardrail_intervened" => ChatFinishReason.ContentFilter,
        _ => ChatFinishReason.Stop
    };

    private static List<BedrockContentBlock> ReadBlocks(ChatMessage message)
    {
        var blocks = new List<BedrockContentBlock>();
        var sawText = false;
        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextContent text when !string.IsNullOrEmpty(text.Text):
                    blocks.Add(new BedrockTextBlock(text.Text));
                    sawText = true;
                    break;
                case DataContent data when !data.Data.IsEmpty:
                    var block = MapDataContent(data);
                    if (block is not null) blocks.Add(block);
                    break;
                case FunctionCallContent call:
                    blocks.Add(new BedrockToolUseBlock(call.CallId, call.Name, FromArgumentMap(call.Arguments)));
                    break;
                case FunctionResultContent result:
                    var failed = result.Exception is not null;
                    blocks.Add(new BedrockToolResultBlock(result.CallId, ToolResultText(result), failed));
                    break;
            }
        }

        if (!sawText && blocks.Count == 0)
        {
            var text = message.Text;
            if (!string.IsNullOrEmpty(text))
                blocks.Add(new BedrockTextBlock(text));
        }
        return blocks;
    }

    internal static string ToolResultText(FunctionResultContent result) => result.Result switch
    {
        null => result.Exception?.Message ?? "",
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? "",
        JsonElement element => element.GetRawText(),
        var value => JsonSerializer.Serialize(value, CompactJson)
    };

    private static readonly JsonSerializerOptions CompactJson = new(AIJsonUtilities.DefaultOptions) { WriteIndented = false };

    internal static BedrockContentBlock? MapDataContent(DataContent data)
    {
        var media = (data.MediaType ?? "").Split(';', 2)[0].Trim().ToLowerInvariant();
        var bytes = data.Data.ToArray();
        return media switch
        {
            "image/png" => new BedrockImageBlock("png", bytes),
            "image/jpeg" or "image/jpg" => new BedrockImageBlock("jpeg", bytes),
            "image/gif" => new BedrockImageBlock("gif", bytes),
            "image/webp" => new BedrockImageBlock("webp", bytes),
            "application/pdf" => new BedrockDocumentBlock("pdf", SanitizeDocumentName(data.Name), bytes),
            "text/csv" => new BedrockDocumentBlock("csv", SanitizeDocumentName(data.Name), bytes),
            "text/plain" => new BedrockDocumentBlock("txt", SanitizeDocumentName(data.Name), bytes),
            "text/markdown" => new BedrockDocumentBlock("md", SanitizeDocumentName(data.Name), bytes),
            "text/html" => new BedrockDocumentBlock("html", SanitizeDocumentName(data.Name), bytes),
            "application/msword" => new BedrockDocumentBlock("doc", SanitizeDocumentName(data.Name), bytes),
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => new BedrockDocumentBlock("docx", SanitizeDocumentName(data.Name), bytes),
            "application/vnd.ms-excel" => new BedrockDocumentBlock("xls", SanitizeDocumentName(data.Name), bytes),
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => new BedrockDocumentBlock("xlsx", SanitizeDocumentName(data.Name), bytes),
            _ => new BedrockTextBlock($"[Attached binary file '{SanitizeDocumentName(data.Name)}' ({media}, {bytes.Length} bytes) — unsupported by Bedrock Converse inline blocks]")
        };
    }

    // Bedrock Converse requires document names containing only alphanumeric, whitespace, hyphens, parens, and brackets.
    internal static string SanitizeDocumentName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "document";
        var stem = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrWhiteSpace(stem)) stem = name;
        var sb = new StringBuilder(stem.Length);
        bool prevSpace = false;
        foreach (var c in stem)
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '(' or ')' or '[' or ']')
            {
                sb.Append(c);
                prevSpace = false;
            }
            else if ((char.IsWhiteSpace(c) || c is '_' or '.') && !prevSpace && sb.Length > 0)
            {
                sb.Append('-');
                prevSpace = true;
            }
        }
        var clean = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(clean) ? "document" : (clean.Length > 100 ? clean[..100] : clean);
    }

    private static string ReadText(ChatMessage message)
    {
        var parts = message.Contents.OfType<TextContent>().Select(t => t.Text).Where(t => !string.IsNullOrEmpty(t)).ToList();
        if (parts.Count > 0) return string.Join("\n", parts);
        return message.Text ?? "";
    }

    private static BedrockToolSpec? ToToolSpec(AITool tool)
    {
        var schema = tool is AIFunctionDeclaration fn && fn.JsonSchema.ValueKind == JsonValueKind.Object
            ? fn.JsonSchema.GetRawText()
            : """{"type":"object","properties":{}}""";
        var name = tool.Name;
        if (string.IsNullOrWhiteSpace(name)) return null;
        return new BedrockToolSpec(name, tool.Description ?? "", schema);
    }

    internal static Dictionary<string, object?> ParseArguments(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new Dictionary<string, object?>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Bedrock tool arguments must be a JSON object.");
            return FromArgumentMap(JsonToDictionary(doc.RootElement));
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Truncated or malformed Bedrock tool arguments.", ex);
        }
    }

    private static Dictionary<string, object?> JsonToDictionary(JsonElement element)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in element.EnumerateObject())
            map[prop.Name] = JsonToPlain(prop.Value);
        return map;
    }

    public static object? JsonToPlain(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().ToDictionary(p => p.Name, p => JsonToPlain(p.Value), StringComparer.Ordinal),
        JsonValueKind.Array => element.EnumerateArray().Select(JsonToPlain).ToList(),
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => BoxNumber(element),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };

    private static object BoxNumber(JsonElement element)
    {
        if (element.TryGetInt64(out var n)) return n;
        return element.GetDouble();
    }

    private static Dictionary<string, object?> FromArgumentMap(IDictionary<string, object?>? arguments)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (arguments is null) return map;
        foreach (var (key, value) in arguments)
            map[key] = value is JsonElement el ? JsonToPlain(el) : value;
        return map;
    }

    private static Dictionary<string, object?> ToArgumentMap(IReadOnlyDictionary<string, object?> input)
        => new(input, StringComparer.Ordinal);
}
