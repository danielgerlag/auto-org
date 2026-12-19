using System.Globalization;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Visualizer;

/// <summary>
/// Mission Control counterfactual endpoints (<c>GET|POST /api/counterfactual</c>). Read-only with respect to the org:
/// comparisons run <see cref="CounterfactualComparer"/> over the host's own replay recording (the operator-configured
/// <c>[telemetry].replay_log</c>) or over a trace uploaded in the request body, against a self-contained candidate. Request
/// data never names files, the response omits raw envelopes and effect results, and work is bounded.
/// </summary>
public static class CounterfactualHttp
{
    public const long MaxRecordingBytes = 32L * 1024 * 1024;
    public const int MaxUploadBytes = 16 * 1024 * 1024;
    public const int MaxSourceBytes = 512 * 1024;
    public const int MaxRecords = 50_000;
    private const int MaxBodyBytes = MaxUploadBytes + MaxSourceBytes + 64 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private static readonly SemaphoreSlim Gate = new(2, 2);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false };

    public static void Map(WebApplication app, string path, Func<OrgFabricEngine> engine,
        Func<IReadOnlyDictionary<string, double>?> baselineTunables, Func<string?> rawSource, Func<HttpContext, bool>? authorizeRead)
    {
        app.MapGet(path, (HttpContext ctx) =>
        {
            if (authorizeRead is not null && !authorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            ctx.Response.Headers.CacheControl = "no-store";
            var eng = engine();
            var bundle = eng.ActiveBundle;
            var spec = bundle.Spec;
            var recording = ReadRecording(eng, out var issue);
            IReadOnlyDictionary<string, double> tunables;
            try { tunables = CounterfactualComparer.ValidateTunables(spec, baselineTunables()); }
            catch (CounterfactualInputException ex) { return Error(409, $"Active tunables cannot be replayed: {ex.Message}"); }
            var source = rawSource();
            string? sourceIssue = null;
            if (string.IsNullOrWhiteSpace(source)) sourceIssue = "The active .aorg source is not available on this host.";
            else if (Encoding.UTF8.GetByteCount(source) > MaxSourceBytes) sourceIssue = "The active source exceeds the editor limit.";
            else
            {
                try
                {
                    var parsed = CounterfactualComparer.ParseCandidateSource(source);
                    if (OrgBundle.ComputeIrSha256(parsed) != OrgBundle.ComputeIrSha256(spec))
                        sourceIssue = "The available source does not match the active bundle.";
                }
                catch (CounterfactualInputException ex) { sourceIssue = ex.Message; }
            }

            return Results.Json(new
            {
                available = true,
                recording = new
                {
                    configured = eng.ReplayRecorder is not null,
                    issue,
                    records = recording?.Parse.Records.Count ?? 0,
                    malformedLines = recording?.Parse.MalformedLines ?? 0,
                    truncated = recording is { } r && (r.Truncated || r.Parse.Truncated),
                    bytes = recording?.Bytes ?? 0
                },
                baseline = new
                {
                    orgName = spec.Name,
                    version = spec.Version,
                    lawSha256 = bundle.LawSha256,
                    irSha256 = OrgBundle.ComputeIrSha256(spec),
                    tunables = OrgBindingsLoader.ExtractTunableBounds(spec)
                        .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                        .Select(kv => new
                        {
                            key = kv.Key,
                            defaultValue = kv.Value.DefaultVal,
                            min = Math.Min(kv.Value.MinVal, kv.Value.MaxVal),
                            max = Math.Max(kv.Value.MinVal, kv.Value.MaxVal),
                            current = tunables.TryGetValue(kv.Key, out var v) ? v : kv.Value.DefaultVal
                        }),
                    source = sourceIssue is null ? source : null,
                    sourceIssue
                },
                correlations = recording is null ? [] : CounterfactualComparer.SummarizeCorrelations(recording.Parse.Records, 500),
                limits = new { maxUploadBytes = MaxUploadBytes, maxSourceBytes = MaxSourceBytes, maxRecords = MaxRecords }
            }, Json);
        });

        app.MapPost(path, async (HttpContext ctx) =>
        {
            if (AutoOrgVisualizerHost.RejectUnsafeBrowserWrite(ctx.Request) is { } unsafeWrite) return unsafeWrite;
            if (authorizeRead is not null && !authorizeRead(ctx))
                return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);
            ctx.Response.Headers.CacheControl = "no-store";
            if (ctx.Request.ContentLength > MaxBodyBytes)
                return Error(413, "Request is too large.");
            if (!await Gate.WaitAsync(0, ctx.RequestAborted))
                return Error(429, "Another comparison is running. Try again shortly.");
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                cts.CancelAfter(Timeout);
                var body = await ReadBoundedAsync(ctx.Request.Body, MaxBodyBytes, cts.Token);
                if (body is null) return Error(413, "Request is too large.");
                CompareRequest? request;
                try { request = JsonSerializer.Deserialize<CompareRequest>(body, Json); }
                catch (JsonException ex) { return Error(400, $"Invalid JSON: {ex.Message}"); }
                if (request is null) return Error(400, "Missing request body.");

                var eng = engine();
                return await RunOnLargeStackAsync(() => Compare(eng, request, baselineTunables(), cts.Token));
            }
            catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
            {
                return Error(504, $"The comparison did not finish within {Timeout.TotalSeconds:0} seconds. Narrow the recording or simplify the candidate.");
            }
            finally
            {
                Gate.Release();
            }
        });
    }

    private sealed record CompareRequest(
        string? CorrelationId,
        string? CandidateSource,
        Dictionary<string, double>? CandidateTunables,
        string? Trace,
        double? MinutesPerApproval,
        string? BaselineIrSha256);

    private static IResult Compare(OrgFabricEngine engine, CompareRequest request, IReadOnlyDictionary<string, double>? activeTunables, CancellationToken ct)
    {
        var baseline = engine.ActiveBundle.Spec;
        if (request.BaselineIrSha256 is not null && request.BaselineIrSha256 != OrgBundle.ComputeIrSha256(baseline))
            return Error(409, "The active organization changed. Refresh before comparing this draft.");
        if (request.MinutesPerApproval is { } minutes && (!double.IsFinite(minutes) || minutes is < 0 or > 10_000))
            return Error(422, "Reviewer minutes per approval must be between 0 and 10000.");
        IReadOnlyDictionary<string, double> baseTunables;
        try { baseTunables = CounterfactualComparer.ValidateTunables(baseline, activeTunables); }
        catch (CounterfactualInputException ex) { return Error(409, $"Active tunables cannot be replayed: {ex.Message}"); }

        OrgSpec candidate = baseline;
        bool sourceChanged = false;
        if (request.CandidateSource is not null)
        {
            if (string.IsNullOrWhiteSpace(request.CandidateSource)) return Error(422, "Candidate source is empty.");
            if (Encoding.UTF8.GetByteCount(request.CandidateSource) > MaxSourceBytes)
                return Error(413, $"Candidate source exceeds {MaxSourceBytes / 1024} KB.");
            try
            {
                candidate = CounterfactualComparer.ParseCandidateSource(request.CandidateSource);
                sourceChanged = OrgBundle.ComputeIrSha256(candidate) != OrgBundle.ComputeIrSha256(baseline);
            }
            catch (CounterfactualInputException ex)
            {
                return Results.Json(new { ok = false, stage = "candidate", error = ex.Message, diagnostics = ex.Diagnostics }, Json, statusCode: 422);
            }
            catch (JsonException) { return Error(422, "Candidate is too deeply nested to compare."); }
        }

        var declared = OrgBindingsLoader.ExtractTunableBounds(candidate);
        var candTunables = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (k, v) in baseTunables)
            if (declared.ContainsKey(k))
                candTunables[k] = v;
        foreach (var (k, v) in request.CandidateTunables ?? []) candTunables[k] = v;
        try { CounterfactualComparer.ValidateTunables(candidate, candTunables); }
        catch (CounterfactualInputException ex)
        {
            return Results.Json(new { ok = false, stage = "tunables", error = ex.Message }, Json, statusCode: 422);
        }

        CounterfactualTraceParse parse;
        bool truncated;
        string traceSource;
        if (request.Trace is not null)
        {
            if (Encoding.UTF8.GetByteCount(request.Trace) > MaxUploadBytes)
                return Error(413, $"Uploaded trace exceeds {MaxUploadBytes / (1024 * 1024)} MB.");
            parse = CounterfactualComparer.ParseTrace(request.Trace, MaxRecords);
            truncated = parse.Truncated;
            traceSource = "upload";
        }
        else if (ReadRecording(engine, out var issue) is { } recording)
        {
            parse = recording.Parse;
            truncated = recording.Truncated || parse.Truncated;
            traceSource = "host";
        }
        else
        {
            return issue is null ? Error(409, "This host has no replay recording ([telemetry].replay_log). Upload a replay JSONL trace instead.")
                : Error(503, issue);
        }
        if (parse.Records.Count == 0)
            return Error(422, "The trace contains no replayable turns.");
        if (request.CorrelationId is { } focus && !parse.Records.Any(r => r.CorrelationId == focus))
            return Error(404, $"Correlation '{focus}' is not in the selected trace.");

        var report = CounterfactualComparer.Compare(baseline, candidate, parse.Records, new CounterfactualOptions
        {
            FocusCorrelationId = request.CorrelationId,
            BaselineTunables = baseTunables,
            CandidateTunables = candTunables,
            Costs = BuildCostModel(engine, request.MinutesPerApproval),
            TraceTruncated = truncated,
            MaxRecords = MaxRecords
        }, ct);

        return Results.Json(new
        {
            ok = true,
            traceSource,
            malformedLines = parse.MalformedLines,
            malformedLineNumbers = parse.MalformedLineNumbers,
            sourceChanged,
            report
        }, Json);
    }

    /// <summary>Unit prices from this host's own recorded flights (means of reported model cost) and declared tool costs.</summary>
    private static CounterfactualCostModel BuildCostModel(OrgFabricEngine engine, double? minutesPerApproval)
    {
        var judges = new Dictionary<string, (double Sum, int N)>(StringComparer.Ordinal);
        var agents = new Dictionary<string, (double Sum, int N)>(StringComparer.Ordinal);
        foreach (var f in engine.FlightLog)
        {
            if (f.CostUsd is not { } usd || !double.IsFinite(usd) || usd < 0) continue;
            if (f.EventKind == "JUDGE_EVAL" && f.Principal.StartsWith("Judge:", StringComparison.Ordinal))
                Add(judges, f.Principal["Judge:".Length..], usd);
            else if (f.EventKind == "AGENT_RUN" && f.Principal.StartsWith("Agent:", StringComparison.Ordinal))
                Add(agents, f.Principal["Agent:".Length..].Split('(', 2)[0], usd);
        }
        var sources = new List<string>();
        if (judges.Count > 0) sources.Add($"Judge prices: mean reported cost of {judges.Values.Sum(v => v.N)} recorded JUDGE_EVAL flight(s) on this host.");
        if (agents.Count > 0) sources.Add($"Agent prices: mean reported cost of {agents.Values.Sum(v => v.N)} recorded AGENT_RUN flight(s) on this host.");
        sources.Add("Tool prices: declared `cost_usd` per call.");
        if (minutesPerApproval is { } m) sources.Add($"Human workload: {m.ToString("0.#", CultureInfo.InvariantCulture)} minute(s) per approval (operator input).");
        return new CounterfactualCostModel
        {
            JudgeUsd = judges.ToDictionary(kv => kv.Key, kv => kv.Value.Sum / kv.Value.N, StringComparer.Ordinal),
            AgentUsd = agents.ToDictionary(kv => kv.Key, kv => kv.Value.Sum / kv.Value.N, StringComparer.Ordinal),
            MinutesPerApproval = minutesPerApproval,
            Sources = sources
        };

        static void Add(Dictionary<string, (double Sum, int N)> map, string key, double usd)
        {
            var (s, n) = map.GetValueOrDefault(key);
            map[key] = (s + usd, n + 1);
        }
    }

    private sealed record Recording(CounterfactualTraceParse Parse, bool Truncated, long Bytes);

    /// <summary>Reads (the tail of) the engine's configured replay log. The path comes from host bindings, never from a request.</summary>
    private static Recording? ReadRecording(OrgFabricEngine engine, out string? issue)
    {
        issue = null;
        if (engine.ReplayRecorder?.FilePath is not { } path) return null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = fs.Length;
            bool truncated = length > MaxRecordingBytes;
            if (truncated) fs.Seek(length - MaxRecordingBytes, SeekOrigin.Begin);
            var bytes = new byte[Math.Min(length, MaxRecordingBytes)];
            fs.ReadExactly(bytes);
            var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
            if (truncated)
            {
                int nl = text.IndexOf('\n');
                text = nl >= 0 ? text[(nl + 1)..] : "";
            }
            return new Recording(CounterfactualComparer.ParseTrace(text, MaxRecords), truncated, length);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issue = "The host replay log could not be read. Retry or upload a replay trace.";
            return null;
        }
    }

    private static async Task<string?> ReadBoundedAsync(Stream body, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + read > maxBytes) return null;
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    /// <summary>Parsing and evaluating untrusted candidates recurses; a dedicated large stack keeps deep inputs from crashing the host.</summary>
    private static Task<IResult> RunOnLargeStackAsync(Func<IResult> work)
    {
        var tcs = new TaskCompletionSource<IResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.TrySetResult(work()); }
            catch (OperationCanceledException oce) { tcs.TrySetCanceled(oce.CancellationToken); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }, 64 * 1024 * 1024) { IsBackground = true, Name = "aorg-counterfactual" };
        thread.Start();
        // The comparison observes the token itself; waiting for it keeps the concurrency gate honest.
        return tcs.Task;
    }

    private static IResult Error(int status, string message) => Results.Json(new { ok = false, error = message }, Json, statusCode: status);
}
