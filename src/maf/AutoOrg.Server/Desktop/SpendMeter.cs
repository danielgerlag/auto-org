using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Microsoft.Extensions.AI;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutoOrg.Server;

internal sealed class SpendLimitException(string message) : Exception(message);

/// <summary>
/// Limits what each organization can spend on AI models in a day. A call first reserves the most it could cost, so calls
/// running at the same time can't pass the limit together, then settles to what it did cost. Reservations are written down
/// before the call: one that is never settled, because its process stopped, counts as spent.
/// </summary>
internal sealed class SpendMeter(IHostStore store, TimeProvider time)
{
    public const decimal DefaultDailyUsd = 2m;
    public const decimal MaxDailyUsd = 10_000m;
    public const decimal DraftPoolDailyUsd = 5m;
    private const string Document = "spend";
    /// <summary>Not a valid organization id, so nothing else can use it.</summary>
    private const string DraftPool = "~drafts";
    /// <summary>Longer than any model call may take.</summary>
    private static readonly TimeSpan CallLimit = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan LookAgain = TimeSpan.FromSeconds(1);

    /// <param name="Usd">Everything counted so far, including calls still running.</param>
    public sealed record Spent(string Day, decimal Usd, bool Refused = false, Dictionary<string, Hold>? Running = null)
    {
        [JsonIgnore]
        public decimal Settled => Usd - (Running?.Values.Sum(h => h.Usd) ?? 0);
    }
    public sealed record Hold(decimal Usd, DateTimeOffset Until);
    public sealed record Limit(string Incarnation, decimal DailyUsd);
    public sealed record State(Dictionary<string, Spent> Spent, Dictionary<string, Limit> Limits);
    public sealed record Status(decimal TodayUsd, decimal DailyUsd, bool Reached, DateTimeOffset ResetsAt);

    private readonly string _process = Guid.NewGuid().ToString("N");
    private TaskCompletionSource _changed = NewSignal();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Better not to start than to find out, at the first call, that the limits are gone.</summary>
    public void RequireReadable() => Load();

    private State Load() => store.Read<State>(Document) ?? new([], []);

    private void Change(Func<State, bool> change) => store.Update<State>(Document, current =>
    {
        var state = current ?? new([], []);
        return change(state) ? state : null;
    });

    /// <summary>Limits belong to one deployment: a new organization under a reused id starts at the default. What was spent today carries over.</summary>
    public decimal LimitFor(string orgId, string incarnation) => LimitIn(Load(), orgId, incarnation);

    private static decimal LimitIn(State state, string orgId, string incarnation)
        => state.Limits.TryGetValue(orgId, out var limit) && limit.Incarnation == incarnation ? limit.DailyUsd : DefaultDailyUsd;

    public void SetLimit(string orgId, string incarnation, decimal dailyUsd) => Change(state =>
    {
        state.Limits[orgId] = new(incarnation, dailyUsd);
        state.Spent[orgId] = Today(state, orgId) with { Refused = false };
        return true;
    });

    /// <summary>Drafts are free to create, so those the owner gave no higher limit share one more.</summary>
    private static bool IsPooled(State state, string orgId, string incarnation, bool draft) => draft && LimitIn(state, orgId, incarnation) <= DefaultDailyUsd;

    public Status For(string orgId, string incarnation, bool draft = false)
    {
        var state = Load();
        var account = Today(state, orgId);
        var limit = LimitIn(state, orgId, incarnation);
        var midnight = time.GetLocalNow().Date.AddDays(1);
        var poolReached = IsPooled(state, orgId, incarnation, draft) && Today(state, DraftPool) is var pool && (pool.Refused || pool.Settled >= DraftPoolDailyUsd);
        return new(account.Usd, limit, account.Refused || account.Settled >= limit || poolReached,
            new DateTimeOffset(midnight, time.LocalTimeZone.GetUtcOffset(midnight)));
    }

    public async Task<Reservation> ReserveAsync(string orgId, string incarnation, decimal usd, CancellationToken ct, bool draft = false)
    {
        while (true)
        {
            var changed = Volatile.Read(ref _changed).Task;
            string? refusal = null;
            Reservation? made = null;
            Change(state =>
            {
                (refusal, made) = (null, null);
                var limit = LimitIn(state, orgId, incarnation);
                List<(string Key, Spent Account, decimal Limit)> charged = [(orgId, Today(state, orgId), limit)];
                if (IsPooled(state, orgId, incarnation, draft)) charged.Add((DraftPool, Today(state, DraftPool), DraftPoolDailyUsd));
                if (charged.FirstOrDefault(c => c.Account.Settled + usd > c.Limit) is { Account: not null } over)
                {
                    state.Spent[over.Key] = over.Account with { Refused = true };
                    refusal = $"The daily AI spending limit {(over.Key == DraftPool ? "that drafts share, " : "of ")}{Money(over.Limit)}{(over.Key == DraftPool ? "," : "")} is reached: "
                        + $"{Money(over.Account.Settled)} is spent and this call could cost up to {Money(usd)}. "
                        + $"AI calls start again tomorrow, or when the owner raises {(over.Key == DraftPool ? "this draft's own" : "the")} limit.";
                    return true;
                }
                // Only calls still running are in the way, and they usually cost less than they reserved.
                if (charged.Any(c => c.Account.Usd + usd > c.Limit)) return false;
                var id = Guid.NewGuid().ToString("N");
                foreach (var (key, account, _) in charged)
                    state.Spent[key] = account with
                    {
                        Usd = account.Usd + usd, Running = new(account.Running ?? []) { [$"{_process}/{id}"] = new(usd, time.GetUtcNow() + CallLimit) }
                    };
                made = new Reservation(this, id, charged.Select(c => (c.Key, c.Account.Day)).ToList(), usd);
                return true;
            });
            if (refusal is not null) throw new SpendLimitException(refusal);
            if (made is not null) return made;
            await Task.WhenAny(changed, Task.Delay(LookAgain, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
    }

    public static string Money(decimal usd) => usd is > 0 and < 0.01m ? "less than $0.01" : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"${usd:0.00}");

    private Spent Today(State state, string orgId)
    {
        var day = time.GetLocalNow().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        // Never back: travelling west must not start a day over.
        if (state.Spent.GetValueOrDefault(orgId) is not { } known || string.CompareOrdinal(known.Day, day) < 0) return new(day, 0);
        // A call nobody will settle any more stays counted, but no longer has to be waited for.
        return known with
        {
            Usd = Math.Max(0, known.Usd),
            Running = known.Running?.Where(r => r.Value.Until > time.GetUtcNow() && !IsAbandoned(r.Key)).ToDictionary() is { Count: > 0 } running ? running : null
        };
    }

    /// <summary>The one process that owns a private store knows that reservations from before it started are over.</summary>
    private bool IsAbandoned(string reservation) => store is FileHostStore && !reservation.StartsWith(_process, StringComparison.Ordinal);

    internal sealed class Reservation
    {
        private readonly SpendMeter _meter;
        private readonly string _id;
        private readonly List<(string Key, string Day)> _accounts;
        private readonly decimal _usd;
        private int _closed;

        internal Reservation(SpendMeter meter, string id, List<(string Key, string Day)> accounts, decimal usd) => (_meter, _id, _accounts, _usd) = (meter, id, accounts, usd);

        /// <summary>Replaces the reservation with the real cost. Without one, the whole reservation counts as spent.</summary>
        public void Settle(decimal? cost)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            _meter.Change(state =>
            {
                var changed = false;
                foreach (var (key, day) in _accounts)
                    if (state.Spent.GetValueOrDefault(key) is { } account && account.Day == day && account.Running?.Remove($"{_meter._process}/{_id}") == true)
                    {
                        state.Spent[key] = account with { Usd = account.Usd - _usd + Math.Max(0, cost ?? _usd), Running = account.Running.Count > 0 ? account.Running : null };
                        state.Spent[key] = _meter.Today(state, key);
                        changed = true;
                    }
                return changed;
            });
            Interlocked.Exchange(ref _meter._changed, NewSignal()).SetResult();
        }
    }
}

/// <summary>
/// Puts the spending limit in front of every model call a driver makes, and keeps the key a call was made with out of its
/// answer. Drivers that talk to a model without the host seeing each call are refused: their cost can't be limited.
/// </summary>
internal sealed class MeteredModelDriver(IOrgModelDriver inner, SpendMeter meter, ModelConnections connection,
    SecretRedactor redactor, string orgId, string incarnation, bool draft, OrgRuntimeConfig config,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? ownProviders = null) : IOrgModelDriver
{
    /// <summary>Set on calls that don't set their own limit, so the most a call can cost is known.</summary>
    private const int MaxOutputTokens = 16_384;
    private const int JudgeOutputTokens = 64;
    /// <summary>Room for what providers add to a request on their side, such as tool-use instructions.</summary>
    private const int RequestOverheadTokens = 2_000;

    private string? _problem;

    public string Name => inner.Name;
    public ModelRetryPolicy Retry => inner.Retry;

    public void Validate(OrgRuntimeConfig config)
    {
        // A draft without a working model still runs everything else.
        try { inner.Validate(config); }
        catch (Exception ex) when (draft && ex is OrgBindingsValidationException or InvalidOperationException) { _problem = redactor.Redact(ex.Message); }
    }

    public bool HandlesJudge(DecisionTierBinding tier) => inner.HandlesJudge(tier);

    public IChatClient? TryCreateChatClient(ModelTierBinding tier) => inner.TryCreateChatClient(tier) is { } client ? new MeteredClient(this, client, tier) : null;

    public async Task<PreparedModelAgent> PrepareAgentAsync(ModelAgentRequest request)
    {
        if (_problem is not null) throw new InvalidOperationException(_problem);
        var metered = false;
        var prepared = await inner.PrepareAgentAsync(new ModelAgentRequest
        {
            Agent = request.Agent, Tier = request.Tier, Instructions = request.Instructions, Tools = request.Tools, MaxTurns = request.MaxTurns,
            MaxTotalTokens = request.MaxTotalTokens, Compaction = request.Compaction, Config = request.Config,
            SandboxWorkingDirectory = request.SandboxWorkingDirectory, IsRemoteSandbox = request.IsRemoteSandbox, CancellationToken = request.CancellationToken,
            Wrap = client =>
            {
                metered = true;
                return request.Wrap(new MeteredClient(this, client, request.Tier));
            }
        }).ConfigureAwait(false);
        if (metered) return prepared;
        if (prepared.Agent is IAsyncDisposable agent) await agent.DisposeAsync().ConfigureAwait(false);
        if (prepared.Release is { } release) await release().ConfigureAwait(false);
        throw new InvalidOperationException(ModelConnections.Unlimitable(Name));
    }

    public async Task<JudgeExecutionResult> EvaluateJudgeAsync(JudgeDecl judge, IReadOnlyList<object?> evidence, CancellationToken cancellationToken)
    {
        if (_problem is not null) throw new InvalidOperationException(_problem);
        if (!config.TryResolveDecisionTier(judge.DecisionTier, out var tier)) throw new InvalidOperationException($"No model is set for judge '{judge.Name}'.");
        var price = await connection.Prices.ForAsync(tier.Provider, tier.Deployment, tier.InputUsdPer1M, tier.OutputUsdPer1M, cancellationToken, Own(tier.Provider)).ConfigureAwait(false);
        var questions = Math.Max(1, judge.Questions.Count);
        var input = questions * (RequestOverheadTokens + evidence.Sum(e => Bytes(e?.ToString())) + Bytes(JsonSerializer.Serialize(judge.Questions.Cast<object>())));
        var reservation = await meter.ReserveAsync(orgId, incarnation, price.Cost(input, questions * JudgeOutputTokens, questions), cancellationToken, draft).ConfigureAwait(false);
        decimal? cost = null;
        try
        {
            var result = await inner.EvaluateJudgeAsync(judge, evidence, cancellationToken).ConfigureAwait(false);
            // A judge reports a failed call as an uncertain answer without usage. It may still have been billed.
            if (result.InputTokens > 0) cost = price.Cost(result.InputTokens, result.OutputTokens, questions);
            return result with { RawTelemetrySummary = redactor.Redact(result.RawTelemetrySummary) };
        }
        catch (Exception ex)
        {
            if (WasNotBilled(ex)) cost = 0;
            if (redactor.Redact(ex) is var safe && !ReferenceEquals(safe, ex)) throw safe;
            throw;
        }
        finally { reservation.Settle(cost); }
    }

    public Func<string, string, float[]?>? TryCreateEmbedder()
    {
        if (inner.TryCreateEmbedder() is not { } embed) return null;
        return (deployment, text) =>
        {
            var price = connection.Prices.ForAsync(Name, deployment, 0, 0, CancellationToken.None, Own(Name)).GetAwaiter().GetResult();
            var reservation = meter.ReserveAsync(orgId, incarnation, price.Cost(Bytes(text), 0, 1), CancellationToken.None, draft).GetAwaiter().GetResult();
            try { return embed(deployment, text); }
            finally { reservation.Settle(null); }
        };
    }

    public ValueTask DisposeAsync() => inner.DisposeAsync();

    private static int Bytes(string? text) => text is null ? 0 : Encoding.UTF8.GetByteCount(text);

    /// <summary>The most tokens a request can be: a token is at least one byte of what is sent.</summary>
    internal static int MostInputTokens(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        long total = RequestOverheadTokens + Bytes(options?.Instructions);
        foreach (var message in messages)
        {
            total += 32;
            foreach (var content in message.Contents)
                total += content switch
                {
                    TextContent text => Bytes(text.Text),
                    TextReasoningContent reasoning => Bytes(reasoning.Text) + Bytes(reasoning.ProtectedData),
                    // Images are priced by their dimensions, which a small file doesn't reveal.
                    DataContent data => Math.Max(data.Data.Length, 16_384),
                    FunctionCallContent call => Bytes(call.Name) + Bytes(JsonSerializer.Serialize(call.Arguments)) + 64,
                    FunctionResultContent result => Bytes(result.Result as string ?? JsonSerializer.Serialize(result.Result)) + 64,
                    _ => 16_384
                };
        }
        foreach (var tool in options?.Tools ?? [])
            total += 64 + Bytes(tool.Name) + Bytes(tool.Description) + (tool is AIFunctionDeclaration function ? Bytes(function.JsonSchema.GetRawText()) : 0);
        return (int)Math.Min(total, int.MaxValue);
    }

    internal static bool WasNotBilled(Exception ex) => ex switch
    {
        AggregateException { InnerExceptions.Count: > 0 } all => all.InnerExceptions.All(WasNotBilled),
        HttpRequestException { StatusCode: { } status } => (int)status is >= 400 and < 500 or 503,
        HttpRequestException http => http.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError,
        System.ClientModel.ClientResultException { Status: >= 400 and < 500 or 503 } => true,
        { InnerException: { } inner } => WasNotBilled(inner),
        _ => false
    };

    private sealed class MeteredClient(MeteredModelDriver owner, IChatClient client, ModelTierBinding tier) : DelegatingChatClient(client)
    {
        private async Task<(List<ChatMessage>, ChatOptions, ModelPrice, SpendMeter.Reservation)> ReserveAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken ct)
        {
            var sent = messages.ToList();
            var limited = options?.Clone() ?? new ChatOptions();
            limited.MaxOutputTokens = Math.Min(limited.MaxOutputTokens ?? MaxOutputTokens, MaxOutputTokens);
            var price = await owner.PriceAsync(tier, ct).ConfigureAwait(false);
            var most = price.Cost(MostInputTokens(sent, limited), limited.MaxOutputTokens.Value, 1);
            return (sent, limited, price, await owner.ReserveAsync(most, ct).ConfigureAwait(false));
        }

        public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var (sent, limited, price, reservation) = await ReserveAsync(messages, options, cancellationToken).ConfigureAwait(false);
            decimal? cost = null;
            try
            {
                var response = await base.GetResponseAsync(sent, limited, cancellationToken).ConfigureAwait(false);
                cost = Cost(price, response.Usage);
                owner.Succeeded(tier);
                foreach (var message in response.Messages) owner.Clean(message.Contents);
                return response;
            }
            catch (Exception ex)
            {
                if (owner.Failed(tier, ex)) cost = 0;
                if (owner.Redacted(ex) is { } safe) throw safe;
                throw;
            }
            finally { reservation.Settle(cost); }
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var (sent, limited, price, reservation) = await ReserveAsync(messages, options, cancellationToken).ConfigureAwait(false);
            decimal? cost = null;
            try
            {
                await foreach (var update in base.GetStreamingResponseAsync(sent, limited, cancellationToken).ConfigureAwait(false))
                {
                    foreach (var usage in update.Contents.OfType<UsageContent>()) cost = Cost(price, usage.Details);
                    owner.Clean(update.Contents);
                    yield return update;
                }
            }
            finally { reservation.Settle(cost); }
        }

        private static decimal? Cost(ModelPrice price, UsageDetails? usage)
            => usage is { InputTokenCount: > 0 } ? price.Cost(usage.InputTokenCount.Value, usage.OutputTokenCount ?? 0, 1) : null;
    }

    private Task<ModelPrice> PriceAsync(ModelTierBinding tier, CancellationToken ct)
        => connection.Prices.ForAsync(tier.Provider, tier.Deployment, tier.InputUsdPer1M, tier.OutputUsdPer1M, ct, Own(tier.Provider));

    private IReadOnlyDictionary<string, string>? Own(string provider) => ownProviders?.GetValueOrDefault(provider);

    private Task<SpendMeter.Reservation> ReserveAsync(decimal usd, CancellationToken ct) => meter.ReserveAsync(orgId, incarnation, usd, ct, draft);

    private void Succeeded(ModelTierBinding tier) => connection.Report(tier.Provider, null);

    private bool Failed(ModelTierBinding tier, Exception ex)
    {
        connection.Report(tier.Provider, ex);
        return WasNotBilled(ex);
    }

    private Exception? Redacted(Exception ex) => redactor.Redact(ex) is var safe && !ReferenceEquals(safe, ex) ? safe : null;

    private void Clean(IList<AIContent> contents)
    {
        foreach (var content in contents)
            if (content is TextContent text) text.Text = redactor.Redact(text.Text);
            else if (content is FunctionCallContent { Arguments: { } arguments })
                foreach (var (key, value) in arguments.ToList()) arguments[key] = Clean(value);
    }

    private object? Clean(object? value) => value switch
    {
        string text => redactor.Redact(text),
        JsonElement { ValueKind: JsonValueKind.String or JsonValueKind.Object or JsonValueKind.Array } json
            when json.GetRawText() is var raw && redactor.Redact(raw) is var safe && safe != raw => JsonSerializer.Deserialize<JsonElement>(safe),
        _ => value
    };
}

/// <summary>Stands in for a model nobody connected, so an organization runs up to the point where it needs one and says so there.</summary>
internal sealed class UnconnectedModelDriver(string agentMessage, string judgeMessage) : IOrgModelDriver
{
    public const string Provider = "not_connected";

    public string Name => Provider;
    public void Validate(OrgRuntimeConfig config) { }
    public IChatClient? TryCreateChatClient(ModelTierBinding tier) => null;
    public bool HandlesJudge(DecisionTierBinding tier) => tier.Provider == Provider;
    public Task<JudgeExecutionResult> EvaluateJudgeAsync(JudgeDecl judge, IReadOnlyList<object?> evidence, CancellationToken cancellationToken)
        => throw new InvalidOperationException(judgeMessage);
    public Task<PreparedModelAgent> PrepareAgentAsync(ModelAgentRequest request) => throw new InvalidOperationException(agentMessage);
    public Func<string, string, float[]?>? TryCreateEmbedder() => null;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
