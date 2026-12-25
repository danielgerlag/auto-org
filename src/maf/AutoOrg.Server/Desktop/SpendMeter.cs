using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Microsoft.Extensions.AI;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace AutoOrg.Server;

internal sealed class SpendLimitException(string message) : Exception(message);

/// <summary>
/// Limits what each organization can spend on AI models in a day. A call first reserves the most it could cost, so calls
/// running at the same time can't pass the limit together, then settles to what it did cost. Reservations are written down
/// before the call: after a crash they count as spent.
/// </summary>
internal sealed class SpendMeter(string path, TimeProvider time)
{
    public const decimal DefaultDailyUsd = 2m;
    public const decimal MaxDailyUsd = 10_000m;
    public const decimal DraftPoolDailyUsd = 5m;
    /// <summary>Not a valid organization id, so nothing else can use it.</summary>
    private const string DraftPool = "~drafts";

    public sealed record Spent(string Day, decimal Usd, bool Refused = false);
    public sealed record Limit(string Incarnation, decimal DailyUsd);
    public sealed record State(Dictionary<string, Spent> Spent, Dictionary<string, Limit> Limits);
    public sealed record Status(decimal TodayUsd, decimal DailyUsd, bool Reached, DateTimeOffset ResetsAt);

    private sealed class Account(string day)
    {
        public string Day => day;
        public decimal Settled;
        public decimal Reserved;
        public bool Refused;
        public TaskCompletionSource Changed = NewSignal();
    }

    private readonly object _gate = new();
    private readonly State _state = DesktopFiles.ReadJson<State>(path) ?? new([], []);
    private readonly Dictionary<string, Account> _accounts = new(StringComparer.Ordinal);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Limits belong to one deployment: a new organization under a reused id starts at the default. What was spent today carries over.</summary>
    public decimal LimitFor(string orgId, string incarnation)
    {
        lock (_gate) return _state.Limits.TryGetValue(orgId, out var limit) && limit.Incarnation == incarnation ? limit.DailyUsd : DefaultDailyUsd;
    }

    public void SetLimit(string orgId, string incarnation, decimal dailyUsd)
    {
        lock (_gate)
        {
            _state.Limits[orgId] = new(incarnation, dailyUsd);
            var account = Today(orgId);
            account.Refused = false;
            Save([(orgId, account)]);
        }
    }

    /// <summary>Drafts are free to create, so those the owner gave no higher limit share one more.</summary>
    private bool IsPooled(string orgId, string incarnation, bool draft) => draft && LimitFor(orgId, incarnation) <= DefaultDailyUsd;

    public Status For(string orgId, string incarnation, bool draft = false)
    {
        lock (_gate)
        {
            var account = Today(orgId);
            var limit = LimitFor(orgId, incarnation);
            var midnight = time.GetLocalNow().Date.AddDays(1);
            var poolReached = IsPooled(orgId, incarnation, draft) && Today(DraftPool) is var pool && (pool.Refused || pool.Settled >= DraftPoolDailyUsd);
            return new(account.Settled + account.Reserved, limit, account.Refused || account.Settled >= limit || poolReached,
                new DateTimeOffset(midnight, time.LocalTimeZone.GetUtcOffset(midnight)));
        }
    }

    public async Task<Reservation> ReserveAsync(string orgId, string incarnation, decimal usd, CancellationToken ct, bool draft = false)
    {
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                var limit = LimitFor(orgId, incarnation);
                List<(string Key, Account Account, decimal Limit)> charged = [(orgId, Today(orgId), limit)];
                if (IsPooled(orgId, incarnation, draft)) charged.Add((DraftPool, Today(DraftPool), DraftPoolDailyUsd));
                if (charged.FirstOrDefault(c => c.Account.Settled + usd > c.Limit) is { Account: not null } over)
                {
                    over.Account.Refused = true;
                    Save([(over.Key, over.Account)]);
                    throw new SpendLimitException(
                        $"The daily AI spending limit {(over.Key == DraftPool ? "that drafts share, " : "of ")}{Money(over.Limit)}{(over.Key == DraftPool ? "," : "")} is reached: "
                        + $"{Money(over.Account.Settled)} is spent and this call could cost up to {Money(usd)}. "
                        + $"AI calls start again tomorrow, or when the owner raises {(over.Key == DraftPool ? "this draft's own" : "the")} limit.");
                }
                if (charged.FirstOrDefault(c => c.Account.Settled + c.Account.Reserved + usd > c.Limit) is { Account: { } busy })
                    // Only calls still running are in the way, and they usually cost less than they reserved.
                    changed = busy.Changed.Task;
                else
                {
                    var accounts = charged.Select(c => (c.Key, c.Account)).ToList();
                    foreach (var (_, account) in accounts) account.Reserved += usd;
                    try { Save(accounts); }
                    catch
                    {
                        foreach (var (_, account) in accounts) account.Reserved -= usd;
                        throw;
                    }
                    return new Reservation(this, accounts, usd);
                }
            }
            await changed.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    public static string Money(decimal usd) => usd is > 0 and < 0.01m ? "less than $0.01" : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"${usd:0.00}");

    private Account Today(string orgId)
    {
        var day = time.GetLocalNow().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var known = _accounts.GetValueOrDefault(orgId);
        // Never back: travelling west must not start a day over.
        if (known is not null && string.CompareOrdinal(known.Day, day) >= 0) return known;
        var saved = known is null ? _state.Spent.GetValueOrDefault(orgId) : null;
        return _accounts[orgId] = saved is not null && string.CompareOrdinal(saved.Day, day) >= 0
            ? new Account(saved.Day) { Settled = Math.Max(0, saved.Usd), Refused = saved.Refused }
            : new Account(day);
    }

    private void Save(IEnumerable<(string Key, Account Account)> accounts)
    {
        foreach (var (key, account) in accounts) _state.Spent[key] = new(account.Day, account.Settled + account.Reserved, account.Refused);
        DesktopFiles.WritePrivateJson(path, _state);
    }

    internal sealed class Reservation
    {
        private readonly SpendMeter _meter;
        private readonly List<(string Key, Account Account)> _accounts;
        private readonly decimal _usd;
        private bool _closed;

        internal Reservation(SpendMeter meter, object accounts, decimal usd) => (_meter, _accounts, _usd) = (meter, (List<(string, Account)>)accounts, usd);

        /// <summary>Replaces the reservation with the real cost. Without one, the whole reservation counts as spent.</summary>
        public void Settle(decimal? cost)
        {
            lock (_meter._gate)
            {
                if (_closed) return;
                _closed = true;
                foreach (var (_, account) in _accounts)
                {
                    account.Reserved -= _usd;
                    account.Settled += Math.Max(0, cost ?? _usd);
                    (var changed, account.Changed) = (account.Changed, NewSignal());
                    changed.SetResult();
                }
                _meter.Save(_accounts.Where(a => ReferenceEquals(_meter._accounts.GetValueOrDefault(a.Key), a.Account)));
            }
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
