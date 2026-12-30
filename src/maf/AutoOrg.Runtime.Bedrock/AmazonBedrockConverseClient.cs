using System.Runtime.CompilerServices;
using System.Text.Json;
using Amazon;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;
using Amazon.Runtime.Documents;
using Amazon.Runtime.Internal;
using AutoOrg.Runtime.Maf;
namespace AutoOrg.Runtime.Bedrock;

/// <summary>
/// AWS SDK adapter for the Bedrock Converse and ConverseStream APIs.
/// With an API key the client sends it as a bearer token. Otherwise it signs requests with SigV4, using the standard
/// credential chain unless <see cref="BedrockSettings.Profile"/> names a shared profile.
/// </summary>
public sealed class AmazonBedrockConverseClient : IBedrockConverseClient, IDisposable
{
    /// <summary>Default retries of one call after throttling, a server error or a lost connection (6 attempts in total).</summary>
    public const int DefaultMaxRetries = 5;

    private static readonly TimeSpan StreamRetryBaseDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan StreamRetryMaxDelay = TimeSpan.FromSeconds(20);

    private readonly IAmazonBedrockRuntime _inner;
    private readonly bool _ownsInner;

    internal Func<TimeSpan, CancellationToken, Task> DelayAsync { get; set; } = Task.Delay;
    internal Func<double> NextJitter { get; set; } = static () => Random.Shared.NextDouble();

    public AmazonBedrockConverseClient(IAmazonBedrockRuntime inner, bool ownsInner = false)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _ownsInner = ownsInner;
    }

    public static RequestRetryMode? ParseRetryMode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Trim().ToLowerInvariant() switch
        {
            "adaptive" => RequestRetryMode.Adaptive,
            "standard" => RequestRetryMode.Standard,
            _ => null
        };
    }

    public static AmazonBedrockRuntimeConfig BuildConfig(BedrockSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.Region))
            throw new InvalidOperationException(
                "Bedrock provider is configured but no region was found. Set [bedrock].region or one of AWS_REGION, AWS_DEFAULT_REGION, BEDROCK_REGION.");

        var config = new AmazonBedrockRuntimeConfig
        {
            RegionEndpoint = RegionEndpoint.GetBySystemName(settings.Region),
            RetryMode = ParseRetryMode(settings.RetryMode) ?? RequestRetryMode.Adaptive,
            MaxErrorRetry = settings.MaxRetries ?? DefaultMaxRetries
        };
        // The SDK repeats reset connections up to 10 times on top of MaxErrorRetry.
        if (config.MaxErrorRetry == 0) config.MaxStaleConnectionRetries = 0;
        if (!string.IsNullOrWhiteSpace(settings.EndpointUrl))
        {
            config.ServiceURL = settings.EndpointUrl;
            config.AuthenticationRegion = settings.Region;
        }
        if (settings.AuthMethod == BedrockAuthMethod.ApiKey)
        {
            config.AWSTokenProvider = new ServiceBearerStaticTokenProvider(settings.ApiKey!);
            config.AuthSchemePreference = [BearerAuthScheme];
        }
        return config;
    }

    /// <summary>The AWS SDK short name for HTTP bearer authentication.</summary>
    public const string BearerAuthScheme = "httpBearerAuth";

    public static AmazonBedrockConverseClient Create(BedrockSettings settings)
    {
        var config = BuildConfig(settings);
        var profile = settings.Profile;
        IAmazonBedrockRuntime client;
        if (settings.AuthMethod == BedrockAuthMethod.ApiKey)
        {
            // The API key replaces the credential chain; the profile is not read.
            client = new AmazonBedrockRuntimeClient(config);
        }
        else if (!string.IsNullOrWhiteSpace(profile))
        {
            var store = new CredentialProfileStoreChain();
            if (!store.TryGetAWSCredentials(profile, out var credentials))
                throw new InvalidOperationException($"AWS shared profile '{profile}' was not found.");
            client = new AmazonBedrockRuntimeClient(credentials, config);
        }
        else
        {
            // Default chain: env vars, shared credentials file, ECS task role, EC2 instance profile.
            client = new AmazonBedrockRuntimeClient(config);
        }

        return new AmazonBedrockConverseClient(client, ownsInner: true);
    }

    public async Task<BedrockConverseResult> ConverseAsync(BedrockConverseCall call, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await _inner.ConverseAsync(BuildRequest(call), cancellationToken).ConfigureAwait(false);
            return MapResponse(response);
        }
        catch (AmazonServiceException ex)
        {
            throw Wrap(ex);
        }
    }

    public IAsyncEnumerable<BedrockStreamEvent> ConverseStreamAsync(
        BedrockConverseCall call,
        CancellationToken cancellationToken = default)
    {
        var maxStreamRetries = Math.Max(0, _inner.Config?.MaxErrorRetry ?? DefaultMaxRetries);
        return ConverseStreamCoreAsync(async ct =>
        {
            var response = await _inner.ConverseStreamAsync(BuildStreamRequest(call), ct).ConfigureAwait(false);
            return ((IDisposable?)response, EnumerateStream(response.Stream, ct));
        }, maxStreamRetries, cancellationToken);

        static async IAsyncEnumerable<object> EnumerateStream(
            ConverseStreamOutput stream,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var item in stream.WithCancellation(ct).ConfigureAwait(false))
                yield return item;
        }
    }

    internal async IAsyncEnumerable<BedrockStreamEvent> ConverseStreamCoreAsync(
        Func<CancellationToken, Task<(IDisposable? Owner, IAsyncEnumerable<object> Events)>> openStream,
        int maxStreamRetries,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        for (int attempt = 0; ; attempt++)
        {
            (IDisposable? owner, IAsyncEnumerable<object> stream) opened;
            try
            {
                opened = await openStream(cancellationToken).ConfigureAwait(false);
            }
            catch (AmazonServiceException ex)
            {
                throw Wrap(ex);
            }

            var yieldedAny = false;
            BedrockConverseException? retryableStreamError = null;
            using (opened.owner)
            {
                await using var events = opened.stream.WithCancellation(cancellationToken).ConfigureAwait(false).GetAsyncEnumerator();
                while (true)
                {
                    var (hasNext, streamEx) = await MoveNextOrCaptureAsync(events).ConfigureAwait(false);
                    if (streamEx is not null)
                    {
                        if (!yieldedAny && streamEx.IsTransient && attempt < maxStreamRetries)
                        {
                            retryableStreamError = streamEx;
                            break;
                        }
                        throw streamEx;
                    }
                    if (!hasNext)
                        yield break;

                    foreach (var ev in MapStreamItem(events.Current))
                    {
                        yieldedAny = true;
                        yield return ev;
                    }
                }
            }

            if (retryableStreamError is not null)
            {
                await DelayAsync(ComputeBackoff(attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }
            yield break;
        }
    }

    internal TimeSpan ComputeBackoff(int attempt)
    {
        var expMs = Math.Min(StreamRetryMaxDelay.TotalMilliseconds, StreamRetryBaseDelay.TotalMilliseconds * Math.Pow(2, Math.Min(attempt, 10)));
        var jitter = Math.Clamp(NextJitter(), 0.0, 1.0);
        return TimeSpan.FromMilliseconds(expMs * (0.5 + 0.5 * jitter));
    }

    // Guardrail and throttling errors can arrive inside the event stream, after the initial response.
    private static async Task<(bool HasNext, BedrockConverseException? Error)> MoveNextOrCaptureAsync<T>(
        ConfiguredCancelableAsyncEnumerable<T>.Enumerator events)
    {
        try
        {
            return (await events.MoveNextAsync(), null);
        }
        catch (AmazonServiceException ex)
        {
            return (false, Wrap(ex));
        }
    }

    public void Dispose()
    {
        if (_ownsInner)
            _inner.Dispose();
    }

    public static ConverseRequest BuildRequest(BedrockConverseCall call)
    {
        var request = new ConverseRequest
        {
            ModelId = call.ModelId,
            Messages = BuildMessages(call),
            InferenceConfig = BuildInference(call)
        };
        if (!string.IsNullOrWhiteSpace(call.System))
            request.System = [new SystemContentBlock { Text = call.System }];
        var tools = BuildToolConfig(call);
        if (tools is not null)
            request.ToolConfig = tools;
        return request;
    }

    public static ConverseStreamRequest BuildStreamRequest(BedrockConverseCall call)
    {
        var request = new ConverseStreamRequest
        {
            ModelId = call.ModelId,
            Messages = BuildMessages(call),
            InferenceConfig = BuildInference(call)
        };
        if (!string.IsNullOrWhiteSpace(call.System))
            request.System = [new SystemContentBlock { Text = call.System }];
        var tools = BuildToolConfig(call);
        if (tools is not null)
            request.ToolConfig = tools;
        return request;
    }

    public static BedrockConverseResult MapResponse(ConverseResponse response)
    {
        var text = new List<string>();
        var tools = new List<BedrockToolUse>();
        var content = response.Output?.Message?.Content;
        if (content is not null)
        {
            foreach (var block in content)
            {
                if (!string.IsNullOrEmpty(block.Text))
                    text.Add(block.Text);
                if (block.ToolUse is { } tool)
                {
                    tools.Add(new BedrockToolUse(
                        tool.ToolUseId ?? "",
                        tool.Name ?? "",
                        DocumentToDictionary(tool.Input)));
                }
            }
        }

        return new BedrockConverseResult(
            string.Join("\n", text),
            tools,
            NormalizeStop(response.StopReason),
            response.Usage?.InputTokens ?? 0,
            response.Usage?.OutputTokens ?? 0);
    }

    public static IReadOnlyList<BedrockStreamEvent> MapStreamItem(object item)
    {
        switch (item)
        {
            case ContentBlockDeltaEvent delta when !string.IsNullOrEmpty(delta.Delta?.Text):
                return [new BedrockTextDelta(delta.Delta.Text)];
            case ContentBlockDeltaEvent delta when delta.Delta?.ToolUse?.Input is string fragment && fragment.Length > 0:
                return [new BedrockToolDelta(delta.ContentBlockIndex ?? 0, fragment)];
            case ContentBlockStartEvent start when start.Start?.ToolUse is { } tool:
                return [new BedrockToolStart(start.ContentBlockIndex ?? 0, tool.ToolUseId ?? "", tool.Name ?? "")];
            case ContentBlockStopEvent stop:
                return [new BedrockToolStop(stop.ContentBlockIndex ?? 0)];
            case MessageStopEvent messageStop:
                return [new BedrockMessageStop(NormalizeStop(messageStop.StopReason))];
            case ConverseStreamMetadataEvent meta:
                return [new BedrockUsageEvent(meta.Usage?.InputTokens ?? 0, meta.Usage?.OutputTokens ?? 0)];
            default:
                return [];
        }
    }

    internal static string NormalizeStop(StopReason? stop)
    {
        if (stop is null) return "end_turn";
        if (stop == StopReason.Tool_use) return "tool_use";
        if (stop == StopReason.End_turn) return "end_turn";
        if (stop == StopReason.Max_tokens) return "max_tokens";
        if (stop == StopReason.Stop_sequence) return "stop_sequence";
        if (stop == StopReason.Guardrail_intervened) return "guardrail_intervened";
        if (stop == StopReason.Content_filtered) return "content_filtered";
        var raw = stop.Value ?? stop.ToString();
        return raw.Replace('-', '_').ToLowerInvariant();
    }

    private static List<Message> BuildMessages(BedrockConverseCall call)
    {
        var messages = new List<Message>(call.Messages.Count);
        foreach (var message in call.Messages)
        {
            var blocks = new List<ContentBlock>();
            foreach (var block in message.Blocks)
            {
                switch (block)
                {
                    case BedrockTextBlock text when text.Text.Length > 0:
                        blocks.Add(new ContentBlock { Text = text.Text });
                        break;
                    case BedrockImageBlock image:
                        blocks.Add(new ContentBlock
                        {
                            Image = new ImageBlock
                            {
                                Format = ImageFormat.FindValue(image.Format),
                                Source = new ImageSource { Bytes = new MemoryStream(image.Bytes, writable: false) }
                            }
                        });
                        break;
                    case BedrockDocumentBlock doc:
                        blocks.Add(new ContentBlock
                        {
                            Document = new DocumentBlock
                            {
                                Format = DocumentFormat.FindValue(doc.Format),
                                Name = doc.Name,
                                Source = new DocumentSource { Bytes = new MemoryStream(doc.Bytes, writable: false) }
                            }
                        });
                        break;
                    case BedrockToolUseBlock tool:
                        blocks.Add(new ContentBlock
                        {
                            ToolUse = new ToolUseBlock
                            {
                                ToolUseId = tool.Id,
                                Name = tool.Name,
                                Input = ToDocument(tool.Input)
                            }
                        });
                        break;
                    case BedrockToolResultBlock result:
                        blocks.Add(new ContentBlock
                        {
                            ToolResult = new ToolResultBlock
                            {
                                ToolUseId = result.Id,
                                Status = result.IsError ? ToolResultStatus.Error : ToolResultStatus.Success,
                                Content = [new ToolResultContentBlock { Text = result.Text }]
                            }
                        });
                        break;
                }
            }
            if (blocks.Count == 0) continue;
            messages.Add(new Message
            {
                Role = message.Role == "assistant" ? ConversationRole.Assistant : ConversationRole.User,
                Content = blocks
            });
        }
        return messages;
    }

    private static InferenceConfiguration BuildInference(BedrockConverseCall call)
    {
        var config = new InferenceConfiguration { MaxTokens = call.MaxTokens };
        if (call.Temperature is float temperature)
            config.Temperature = temperature;
        if (call.StopSequences is { Count: > 0 })
            config.StopSequences = [.. call.StopSequences];
        return config;
    }

    private static ToolConfiguration? BuildToolConfig(BedrockConverseCall call)
    {
        if (call.Tools.Count == 0) return null;
        var config = new ToolConfiguration
        {
            Tools = call.Tools.Select(tool => new Tool
            {
                ToolSpec = new ToolSpecification
                {
                    Name = tool.Name,
                    Description = tool.Description,
                    InputSchema = new ToolInputSchema { Json = ToDocument(tool.JsonSchema) }
                }
            }).ToList()
        };
        if (string.Equals(call.ToolChoice, "any", StringComparison.Ordinal))
            config.ToolChoice = new ToolChoice { Any = new AnyToolChoice() };
        else if (!string.IsNullOrWhiteSpace(call.ToolChoice))
            config.ToolChoice = new ToolChoice { Tool = new SpecificToolChoice { Name = call.ToolChoice } };
        return config;
    }

    internal static Document ToDocument(string json)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        return ToDocument(BedrockConverseChatClient.JsonToPlain(doc.RootElement) ?? new Dictionary<string, object?>());
    }

    internal static Document ToDocument(IReadOnlyDictionary<string, object?> map)
        => ToDocument((object?)map);

    private static Document ToDocument(object? value) => value switch
    {
        null => default,
        Document document => document,
        string text => Document.FromObject(text),
        bool flag => Document.FromObject(flag),
        int n => Document.FromObject(n),
        long n => Document.FromObject(n),
        float n => Document.FromObject((double)n),
        double n => Document.FromObject(n),
        decimal n => Document.FromObject((double)n),
        JsonElement el => ToDocument(BedrockConverseChatClient.JsonToPlain(el)),
        IReadOnlyDictionary<string, object?> map => Document.FromObject(map.ToDictionary(kv => kv.Key, kv => Plain(kv.Value), StringComparer.Ordinal)),
        IDictionary<string, object?> map => Document.FromObject(map.ToDictionary(kv => kv.Key, kv => Plain(kv.Value), StringComparer.Ordinal)),
        System.Collections.IEnumerable list when value is not string => Document.FromObject(list.Cast<object?>().Select(Plain).ToList()),
        _ => Document.FromObject(value)
    };

    private static object? Plain(object? value) => value switch
    {
        null => null,
        JsonElement el => BedrockConverseChatClient.JsonToPlain(el),
        IReadOnlyDictionary<string, object?> map => map.ToDictionary(kv => kv.Key, kv => Plain(kv.Value), StringComparer.Ordinal),
        IDictionary<string, object?> map => map.ToDictionary(kv => kv.Key, kv => Plain(kv.Value), StringComparer.Ordinal),
        string or bool or int or long or double or float or decimal => value,
        System.Collections.IEnumerable list => list.Cast<object?>().Select(Plain).ToList(),
        _ => value.ToString()
    };

    internal static Dictionary<string, object?> DocumentToDictionary(Document document)
    {
        if (!document.IsDictionary())
            return new Dictionary<string, object?>(StringComparer.Ordinal);
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in document.AsDictionary())
            map[key] = DocumentToPlain(value);
        return map;
    }

    private static object? DocumentToPlain(Document document)
    {
        if (document.IsNull()) return null;
        if (document.IsString()) return document.AsString();
        if (document.IsBool()) return document.AsBool();
        if (document.IsInt()) return document.AsInt();
        if (document.IsLong()) return document.AsLong();
        if (document.IsDouble()) return document.AsDouble();
        if (document.IsDictionary())
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (key, value) in document.AsDictionary())
                map[key] = DocumentToPlain(value);
            return map;
        }
        if (document.IsList())
            return document.AsList().Select(DocumentToPlain).ToList();
        return null;
    }

    private static BedrockConverseException Wrap(AmazonServiceException ex)
    {
        var code = ex.ErrorCode ?? ex.GetType().Name;
        var statusCode = ex.StatusCode != 0 ? (int)ex.StatusCode : (int?)null;
        var filtered = BedrockProviders.IsBlockedStop(code)
                       || code.Contains("Guardrail", StringComparison.OrdinalIgnoreCase)
                       || ex.Message.Contains("guardrail", StringComparison.OrdinalIgnoreCase)
                       || ex.Message.Contains("content filter", StringComparison.OrdinalIgnoreCase);
        var transient = !filtered && (ex is ThrottlingException or ServiceUnavailableException
                                      || BedrockProviders.IsTransientError(code, statusCode));
        var response = (ex.InnerException as HttpErrorResponseException)?.Response;
        var retryAfter = ModelRetryPolicy.ParseRetryAfter(name => response?.IsHeaderPresent(name) == true ? response.GetHeaderValue(name) : null);
        return new BedrockConverseException(code, ex.Message, filtered, ex, statusCode, transient, retryAfter);
    }
}
