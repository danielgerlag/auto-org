using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public sealed record TckResponse(bool Ok, JsonObject? Result = null, string? ErrorCode = null, string? ErrorMessage = null)
{
    public bool Rejected(string code) => !Ok && Result is null && ErrorCode == code;
    public string Describe() => Ok ? Result?.ToJsonString() ?? "missing result" : $"{ErrorCode}: {ErrorMessage}";
}

public interface IRuntimeTckAdapter : IAsyncDisposable
{
    Task<TckResponse> InvokeAsync(string op, JsonObject parameters, CancellationToken ct = default);
}

public sealed record CertificationCheckResult(string Id, string Name, bool Passed, string Detail, bool NotRun = false);

public sealed record CertificationSuiteResult(
    int Number,
    string Id,
    string Title,
    bool Passed,
    IReadOnlyList<CertificationCheckResult> Checks)
{
    public bool NotRun => Checks.All(c => c.NotRun);
}

public sealed record CertificationReport(
    string RuntimeName,
    string ProtocolVersion,
    bool Passed,
    int PassedChecks,
    int TotalChecks,
    long ElapsedMs,
    IReadOnlyList<CertificationSuiteResult> Suites,
    bool Partial)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Profile { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? NotApplicable { get; init; }
    public string? Evidence { get; init; }
    public bool Unavailable { get; init; }
    public string RegistryVersion => "aorg.profiles.v1";
    public string Verdict => Unavailable ? "unavailable" : !Passed ? "failed" : Partial ? "partial" : "passed";
    public bool Certified => Passed && !Partial && !Unavailable && Profile is not "orleans" && TotalChecks > 0 && PassedChecks == TotalChecks;
    public int NotRunChecks => Suites.Sum(s => s.Checks.Count(c => c.NotRun));
}

/// <summary>
/// Spawns any external runtime TCK adapter command over JSON-lines stdio (`aorg-tck/4.0`).
/// Request line:  {"id":1,"op":"verify_bundle","params":{...}}
/// Response line: {"id":1,"ok":true,"result":{...}} or {"id":1,"ok":false,"error":{"code":"...","message":"..."}}
/// </summary>
public sealed class StdioRuntimeTckAdapter : IRuntimeTckAdapter
{
    private readonly ProcessStartInfo _startInfo;
    private Process _proc;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly object _stderrLock = new();
    private readonly StringBuilder _stderrBuf = new();
    private const int MaxStderrChars = 8192;
    private int _seq;

    public StdioRuntimeTckAdapter(string commandLine, string? workingDirectory = null, TimeSpan? timeout = null)
        : this(TokenizeCommandLine(commandLine), workingDirectory, timeout)
    {
    }

    public StdioRuntimeTckAdapter(IReadOnlyList<string> tokens, string? workingDirectory = null, TimeSpan? timeout = null)
    {
        if (tokens.Count == 0)
            throw new ArgumentException("TCK adapter command line must not be empty.", nameof(tokens));

        var psi = new ProcessStartInfo(tokens[0])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
        };
        for (int i = 1; i < tokens.Count; i++)
            psi.ArgumentList.Add(tokens[i]);
        if (!string.IsNullOrWhiteSpace(workingDirectory))
            psi.WorkingDirectory = workingDirectory;

        _startInfo = psi;
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
        _proc = Start();
    }

    private Process Start()
    {
        var proc = Process.Start(_startInfo) ?? throw new InvalidOperationException($"Failed to launch TCK adapter: {_startInfo.FileName}");
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (_stderrLock)
            {
                _stderrBuf.AppendLine(e.Data);
                if (_stderrBuf.Length > MaxStderrChars)
                    _stderrBuf.Remove(0, _stderrBuf.Length - MaxStderrChars);
            }
        };
        proc.BeginErrorReadLine();
        return proc;
    }

    private string GetStderrTail()
    {
        lock (_stderrLock) return _stderrBuf.ToString().Trim();
    }

    internal void Restart()
    {
        lock (_stderrLock) _stderrBuf.Clear();
        var next = Start();
        _proc.Dispose();
        _proc = next;
    }

    public async Task<TckResponse> InvokeAsync(string op, JsonObject parameters, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var id = Interlocked.Increment(ref _seq);
            var req = new JsonObject
            {
                ["id"] = id,
                ["op"] = op,
                ["params"] = parameters
            };
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_timeout);

            string? line;
            try
            {
                // A blocked pipe may not observe cancellation until the child exits.
                await _proc.StandardInput.WriteLineAsync(req.ToJsonString().AsMemory(), timeoutCts.Token)
                    .WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                await _proc.StandardInput.FlushAsync(timeoutCts.Token).WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                line = await _proc.StandardOutput.ReadLineAsync(timeoutCts.Token).AsTask().WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                var scenario = parameters["scenario"] is { } name ? $" ({name})" : "";
                throw new TimeoutException($"TCK adapter timed out ({_timeout.TotalSeconds}s) during '{op}'{scenario}.");
            }

            if (line is null)
                throw new InvalidOperationException($"TCK adapter exited unexpectedly during '{op}'.");

            JsonObject node;
            try
            {
                node = JsonNode.Parse(line) as JsonObject ?? throw new JsonException("Expected an object.");
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"Expected JSON object for '{op}', got {line[..Math.Min(512, line.Length)]}", ex);
            }
            if (node["id"] is null || !node["id"]!.AsValue().TryGetValue<int>(out var respId) || respId != id)
                throw new InvalidOperationException($"TCK protocol response id mismatch during '{op}': expected {id}, got {node["id"]?.ToJsonString() ?? "null"}.");

            if (node["ok"] is JsonValue flag && flag.TryGetValue<bool>(out var ok))
            {
                if (ok && node["result"] is JsonObject { Count: > 0 } result && !node.ContainsKey("error"))
                    return new TckResponse(true, result);
                if (!ok && !node.ContainsKey("result") && node["error"] is JsonObject error
                    && error["code"]?.GetValue<string>() is { Length: > 0 } code
                    && error["message"]?.GetValue<string>() is string message)
                    return new TckResponse(false, null, code, message);
            }
            throw new InvalidOperationException($"Expected ok and exactly one result or error for '{op}', got {line[..Math.Min(512, line.Length)]}");
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public (double CpuMs, long PeakBytes)? Resources()
    {
        try
        {
            _proc.Refresh();
            return (_proc.TotalProcessorTime.TotalMilliseconds, _proc.PeakWorkingSet64);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    public async Task InterruptAsync()
    {
        await StopAsync().ConfigureAwait(false);
        if (!_proc.HasExited) throw new InvalidOperationException("Worker did not stop.");
    }

    internal async Task<string> StopAsync()
    {
        try
        {
            if (!_proc.HasExited) _proc.Kill(entireProcessTree: true);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return $"{GetStderrTail()} (stopping adapter: {ex.Message})";
        }
        return GetStderrTail();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_proc.HasExited)
        {
            try
            {
                _proc.StandardInput.Close();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                await StopAsync().ConfigureAwait(false);
            }
        }
        _proc.Dispose();
        _ioLock.Dispose();
    }

    internal static List<string> TokenizeCommandLine(string cmd)
    {
        var tokens = new List<string>();
        var cur = new StringBuilder();
        bool inSingle = false, inDouble = false, hasToken = false;
        for (int i = 0; i < cmd.Length; i++)
        {
            char c = cmd[i];
            if (c == '\\' && !inSingle && i + 1 < cmd.Length && (cmd[i + 1] is '"' or '\'' or '\\' || char.IsWhiteSpace(cmd[i + 1])))
            {
                cur.Append(cmd[++i]);
                hasToken = true;
            }
            else if (c == '\'' && !inDouble)
            {
                inSingle = !inSingle;
                hasToken = true;
            }
            else if (c == '"' && !inSingle)
            {
                inDouble = !inDouble;
                hasToken = true;
            }
            else if (char.IsWhiteSpace(c) && !inSingle && !inDouble)
            {
                if (hasToken)
                {
                    tokens.Add(cur.ToString());
                    cur.Clear();
                    hasToken = false;
                }
            }
            else
            {
                cur.Append(c);
                hasToken = true;
            }
        }
        if (inSingle || inDouble)
            throw new ArgumentException($"Unterminated quote in TCK adapter command line: {cmd}");
        if (hasToken)
            tokens.Add(cur.ToString());
        return tokens;
    }
}

/// <summary>
/// Language-agnostic Runtime Certification Harness (TCK) verifying any runtime target
/// against `docs/runtime-target-spec.md`.
/// </summary>
public static partial class RuntimeCertificationHarness
{
    private const string TckActorFeaturesSpec = """
        org TckActorFeaturesOrg version "1.0.0"
        msg EchoReq(req_id: Id, raw_val: Int, tags: List<Str>, text: Str)
        msg EchoRes(req_id: Id, final_val: Int)
        msg CheckWork(work_id: Id, tag: Str)
        msg OpenTicket(ticket_id: Id)
        msg CloseTicket(ticket_id: Id)
        msg Forward(src: Id, sink: Id, amount: Int)
        msg Credit(sink: Id, amount: Int)
        msg Increment(sink: Id, amount: Int)

        actor NumericState[sink: Id] {
          state { initial: Float = 2000000000 assigned: Float? = 0 ok: Bool = false }
          on i: Increment from Client {
            assigned = i.amount
            ok = initial + initial == 4000000000.0 && assigned + assigned == 4000000000.0
          }
        }

        actor Producer[src: Id] {
          state { sent: Int = 0 }
          on f: Forward from Client {
            sent = sent + 1
            emit Credit(f.sink, f.amount) -> Sink
          }
        }

        actor Sink[sink: Id] {
          state { hits: Int = 0 total: Int = 0 }
          on c: Credit from Producer {
            hits = hits + 1
            total = total + c.amount
          }
          on i: Increment from Client {
            hits = hits + 1
            total = i.amount + 1
          }
        }

        readonly tool SlowApi {
          inspect(work_id: Id, tag: Str) -> Str
        }

        irreversible tool EchoAudit {
          record(found: Bool, missing: Bool, included: Bool, units: Int) -> Str
        }

        stateless actor StatelessEcho {
          on r: EchoReq from Client {
            call EchoAudit.record("A" in r.tags, "B" in r.tags, {"A"} subset_of r.tags, len(r.text))
            emit EchoRes(r.req_id, r.raw_val + 5) -> External
          }
        }

        actor ConcurrentAcc[work_id: Id] {
          state { completed: Int = 0 }
          reentrant on w: CheckWork from Client {
            let res = call SlowApi.inspect(w.work_id, w.tag)
            completed = completed + 1
            emit EchoRes(w.work_id, completed) -> External
          }
        }

        actor WatchActor[ticket_id: Id] {
          state {
            timer_hits: Int = 0
            reminder_hits: Int = 0
          }
          on o: OpenTicket from Client {
            timer fast_tick after 150ms
            reminder sla_rem after 180ms
          }
          on c: CloseTicket from Client {
            cancel timer fast_tick
            cancel reminder sla_rem
          }
          on timer fast_tick {
            timer_hits = timer_hits + 1
          }
          on reminder sla_rem {
            reminder_hits = reminder_hits + 1
          }
        }

        verify FeaturesProof {
          bounds { Id: {"T1"} raw_val: {40} tag: {"ok"} inspect: {"OK"} max_mailboxes: 4 max_agent_steps: 1 }
          input Client : OpenTicket -> WatchActor
          invariant NonNegHits: forall w in WatchActor: w.timer_hits >= 0 && w.reminder_hits >= 0
        }
        """;

    private const string TckSpecV1 = """
        org TckCertOrg version "1.0.0"
        msg WorkItem(req_id: Id, amount: Int, score: Float, flags: Str)
        msg ContextReady(req_id: Id)
        msg CurateNote(req_id: Id, note: Str)
        msg WorkSettled(req_id: Id, status: Str, amount: Int)

        approval ApproveWork(amount: Int) {
          prompt "Approve work item?"
        }

        irreversible tool LedgerApi {
          commit_work(req_id: Id, amount: Int) -> Str
        }

        readonly tool LookupApi {
          fetch_meta(req_id: Id) -> Str
        }

        extern clamp_bonus(amount: Int) -> Int ensures result >= 0 && result <= amount

        memory SharedPlaybook : kv Internal
        memory AuditTrail : log Internal
        group OpsFull { SharedPlaybook: read | propose | curate AuditTrail: read | append }
        group OpsReadOnly { SharedPlaybook: read }

        decision RiskTier(amount: Int, score: Float) -> Str first {
          amount > 1000                         => "Escalate"
          score >= tunable(0.80, 0.40..0.90)    => "Escalate"
          else                                  => "Auto"
        }

        decision RequiredReviewers(amount: Int, score: Float) -> Set<Role> collect {
          amount > 500  => RiskLead
          score >= 0.70 => SecurityLead
        }

        role RiskLead sla 1h timeout expire
        role SecurityLead sla 1h timeout expire

        agent WorkerAgent {
          model "default-llm" turns 3
          memory OpsReadOnly
          private_memory {
            scratch : kv
          }
          tools LookupApi
          decisions RiskTier
          receives WorkItem
          emits WorkSettled -> External
          escalates RiskLead
          "Inspect WorkItem."
        }

        actor GateActor[req_id: Id] {
          memory OpsFull
          state {
            ready: Bool = false
            done: Bool = false
            settled_amount: Int = 0
            approvals: Set<Role> = {}
          }

          on ctx: ContextReady from Client {
            ready = true
          }

          on w: WorkItem from Client {
            stash_until ready
            require !done
            let bonus = extern clamp_bonus(w.amount)
            let tier = RiskTier(w.amount, w.score)
            let reviewers = RequiredReviewers(w.amount, w.score)
            done = true
            settled_amount = bonus
            append AuditTrail(req_id)
            if tier == "Auto" {
              call LedgerApi.commit_work(req_id, w.amount)
              emit WorkSettled(req_id, "Auto", w.amount) -> External
            } else {
              assign ApproveWork(w.amount) -> {RiskLead} on_hash req_id
            }
          }

          on c: CurateNote from RiskLead {
            curate SharedPlaybook(c.note)
          }

          on sig: ApproveWork from RiskLead {
            if sig.approved {
              approvals += sig.role
            }
          }
        }

        verify TckProof {
          bounds { Id: {"R1"} amount: {100, 1500} score: {0.2, 0.9} max_mailboxes: 3 max_agent_steps: 1 }
          input Client : ContextReady -> GateActor
          invariant NonNegativeSettled: forall g in GateActor: g.settled_amount >= 0
        }
        """;

    public const string ProtocolVersion = "4.0";

    private sealed record Suite(int Number, string Id, string Title, int Count, string? Capability = null)
    {
        // Protocol IDs are sequential except for the timestamp probe and the sandbox acquisition.
        public string CheckId(int index) => Number switch
        {
            7 => new[] { "7.1", "7.2", "7.2b", "7.3", "7.4" }[index],
            14 => $"14.{index}",
            _ => $"{Number}.{index + 1}"
        };
    }

    private static readonly Suite[] Suites =
    [
        new(1, "bundle-integrity", "Bundle Integrity & ProofPolicy", 10),
        new(2, "kernel-conformance", "Sans-I/O Step Kernel Conformance", 8),
        new(3, "hot-swap", "Zero-Downtime Law Hot-Swap", 4),
        new(4, "crash-recovery", "Two-Phase Crash Recovery & Cross-Runtime Actor Interop", 5),
        new(5, "memory-curation", "Scoped Memory ACLs, Quarantine & Private Isolation", 5),
        new(6, "bindings-validation", "Declarative TOML Bindings & Tunables Validation", 6),
        new(7, "ingress-role-tasks", "Ingress HMAC & Signed Role-Task Cryptography", 5),
        new(8, "shadow-mode", "Zero-Side-Effect Shadow Mode & Cross-Runtime JSONL", 4),
        new(9, "visualizer-topology", "Visualizer Topology Parity", 2),
        new(10, "budget-migration", "Enterprise Budgets & Zero-Downtime State Migration", 3),
        new(11, "actor-features", "Actor features & runtime parity", 15),
        new(12, "ingress-inbox", "Durable Ingress Inbox", 7, "ingress_inbox"),
        new(13, "internal-delivery", "Internal Delivery Flow Control", 19, "internal_delivery"),
        new(14, "sandboxes", "Portable Agent Sandboxes & Zero-Secret Egress", 12, "sandboxes"),
        new(15, "runtime-events", "Model Failures & Flight Events", 13, "runtime_events"),
    ];

    public static string[] CheckIds(int number)
    {
        var suite = Suites.Single(s => s.Number == number);
        return Enumerable.Range(0, suite.Count).Select(suite.CheckId).ToArray();
    }

    public static string SuiteNames => string.Join(", ", Suites.Select(s => $"{s.Number} ({s.Id})"));

    private static Suite[] SelectSuites(string? filter)
    {
        if (filter is null) return Suites;
        var suite = Suites.SingleOrDefault(s => filter == s.Number.ToString() || filter.Equals(s.Id, StringComparison.OrdinalIgnoreCase));
        return suite is null ? throw new ArgumentException($"Unknown suite '{filter}'. Valid suites: {SuiteNames}") : [suite];
    }

    public static void ValidateSuite(string? filter) => SelectSuites(filter);

    public static async Task<(string Runtime, HashSet<string> Capabilities)> HelloAsync(IRuntimeTckAdapter adapter, CancellationToken ct)
    {
        var hello = await adapter.InvokeAsync("hello", new JsonObject(), ct).ConfigureAwait(false);
        return ValidateHello(hello);
    }

    public static (string Runtime, HashSet<string> Capabilities) ValidateHello(TckResponse hello)
    {
        if (!hello.Ok) throw new InvalidOperationException($"TCK hello failed: {hello.Describe()}");
        var version = hello.Result?["protocolVersion"]?.ToString();
        if (hello.Result?["protocolVersion"] is not JsonValue v || !v.TryGetValue<string>(out var text) || text != ProtocolVersion)
            throw new InvalidOperationException($"Expected TCK protocolVersion '{ProtocolVersion}', got '{version ?? "missing"}'.");
        if (hello.Result["runtime"]?.GetValue<string>() is not { Length: > 0 } runtime || hello.Result["capabilities"] is not JsonArray caps)
            throw new InvalidOperationException($"Expected hello runtime and capabilities, got {hello.Describe()}");
        return (runtime, caps.Select(c => c?.GetValue<string>() ?? throw new InvalidDataException("Invalid null capability."))
            .ToHashSet(StringComparer.Ordinal));
    }

    internal static async Task<string> FailureAsync(IRuntimeTckAdapter adapter, Exception ex)
    {
        if (adapter is not StdioRuntimeTckAdapter stdio) return ex.Message;
        var tail = await stdio.StopAsync().ConfigureAwait(false);
        return tail.Length == 0 ? ex.Message : $"{ex.Message} stderr: {tail}";
    }

    private static async Task<string?> RestartAsync(IRuntimeTckAdapter adapter, string runtime, HashSet<string> capabilities, CancellationToken ct)
    {
        if (adapter is not StdioRuntimeTckAdapter stdio) return "Adapter cannot restart.";
        try
        {
            stdio.Restart();
            var next = await HelloAsync(stdio, ct).ConfigureAwait(false);
            if (next.Runtime != runtime || !capabilities.SetEquals(next.Capabilities))
                throw new InvalidOperationException($"Expected {runtime} with unchanged capabilities, got {next.Runtime}.");
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return $"Restart failed: {await FailureAsync(stdio, ex).ConfigureAwait(false)}";
        }
    }

    public static async Task<CertificationReport> RunAsync(
        IRuntimeTckAdapter adapter,
        string? suiteFilter = null,
        CancellationToken ct = default, string? profile = null, Func<int,string[]>? required = null)
    {
        var sw = Stopwatch.StartNew();
        var selected = SelectSuites(suiteFilter);
        if (profile == "durable")
        {
            selected = selected.Where(s => s.Number is 4 or 13).ToArray();
            if (selected.Length == 0) throw new ArgumentException("Durable suites are 4 and 13.");
        }
        string runtimeName;
        HashSet<string> capabilities;
        try
        {
            (runtimeName, capabilities) = await HelloAsync(adapter, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException(await FailureAsync(adapter, ex).ConfigureAwait(false), ex);
        }

        // Build verified v1 bundle, law-only v2 bundle, and breaking v3 bundle
        var specV1 = AorgParser.Parse(TckSpecV1);
        var proofV1 = OrgModelChecker.Verify(specV1, specV1.Verifications[0]);
        var bundleV1 = OrgBundle.Build(specV1, TckSpecV1, new ProofAttestation(
            "dev_bfs", proofV1.Passed, proofV1.ExploredStates, proofV1.TransitionsExplored, ["NonNegativeSettled"], "TCK"));

        var srcV2 = TckSpecV1.Replace("amount > 1000", "amount > 2000");
        var specV2 = AorgParser.Parse(srcV2);
        var bundleV2 = OrgBundle.Build(specV2, srcV2, new ProofAttestation(
            "dev_bfs", true, 10, 10, ["NonNegativeSettled"], "TCK"));

        var srcV3 = TckSpecV1.Replace("msg WorkSettled(", "msg BreakingExtra(x: Int)\n  msg WorkSettled(");
        var specV3 = AorgParser.Parse(srcV3);
        var bundleV3 = OrgBundle.Build(specV3, srcV3, new ProofAttestation(
            "dev_bfs", true, 10, 10, ["NonNegativeSettled"], "TCK"));

        // Leave room for the JSON store's hashed paths and atomic-write suffix on Windows.
        var tmpDir = Directory.CreateTempSubdirectory("tck-").FullName;

        try
        {
            var suites = new List<CertificationSuiteResult>();
            string? unavailable = null;
            foreach (var suite in selected)
            {
                ct.ThrowIfCancellationRequested();
                var checks = new List<CertificationCheckResult>();
                var missing = required?.Invoke(suite.Number).FirstOrDefault(name => !capabilities.Contains(name));
                if (missing != null)
                {
                    for (int i = 0; i < suite.Count; i++)
                        checks.Add(new(suite.CheckId(i), $"Requires {missing}", false, $"hello.capabilities lacks '{missing}'", NotRun: true));
                    suites.Add(new(suite.Number, suite.Id, suite.Title, false, checks));
                    continue;
                }
                var missingCapability = unavailable is null && suite.Capability is { } capability && !capabilities.Contains(capability);
                if (missingCapability)
                    checks.Add(new($"{suite.Number}.0", $"Requires {suite.Capability}", false, $"hello.capabilities lacks '{suite.Capability}'"));
                else if (unavailable is null)
                {
                    try
                    {
                        await (suite.Number switch
                        {
                            1 => RunSuite1BundleIntegrityAsync(adapter, checks, bundleV1, bundleV2, ct),
                            2 => RunSuite2KernelConformanceAsync(adapter, checks, bundleV1, ct),
                            3 => RunSuite3HotSwapAsync(adapter, checks, bundleV1, bundleV2, bundleV3, tmpDir, ct),
                            4 => RunSuite4CrashRecoveryAsync(adapter, checks, bundleV1, tmpDir, ct),
                            5 => RunSuite5MemoryCurationAsync(adapter, checks, tmpDir, ct),
                            6 => RunSuite6BindingsValidationAsync(adapter, checks, bundleV1, tmpDir, ct),
                            7 => RunSuite7IngressRoleTasksAsync(adapter, checks, ct),
                            8 => RunSuite8ShadowModeAsync(adapter, checks, bundleV1, tmpDir, ct),
                            9 => RunSuite9TopologyAsync(adapter, checks, bundleV1, ct),
                            10 => RunSuite10BudgetAndMigrationAsync(adapter, checks, bundleV1, tmpDir, ct),
                            11 => RunSuite11ActorFeaturesAsync(adapter, checks, tmpDir, ct),
                            12 => RunSuite12IngressInboxAsync(adapter, checks, tmpDir, ct),
                            13 => RunSuite13InternalDeliveryAsync(adapter, checks, tmpDir, ct),
                            14 => RunSuite14SandboxesAsync(adapter, checks, tmpDir, ct),
                            15 => RunSuite15RuntimeEventsAsync(adapter, checks, tmpDir, ct),
                            _ => throw new InvalidOperationException($"No runner for suite {suite.Number}")
                        }).ConfigureAwait(false);
                        if (suite.Number is 4 or 13)
                            await RecoveryChecksAsync(adapter, suite.Number, checks, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        var detail = await FailureAsync(adapter, ex).ConfigureAwait(false);
                        var id = checks.Count < suite.Count ? suite.CheckId(checks.Count) : $"{suite.Number}.cleanup";
                        checks.Add(new(id, "Expected a valid adapter response", false, detail));
                        if (suite != selected[^1])
                            unavailable = await RestartAsync(adapter, runtimeName, capabilities, ct).ConfigureAwait(false);
                    }
                }
                var completed = missingCapability && suite.Number != 14 ? 0 : checks.Count;
                for (int i = completed; i < suite.Count; i++)
                    checks.Add(new(suite.CheckId(i), "Not run", false, unavailable ?? "Suite interrupted.", NotRun: true));
                suites.Add(new(suite.Number, suite.Id, suite.Title, checks.All(c => c.Passed), checks));
            }

            sw.Stop();
            int total = suites.Sum(s => s.Checks.Count);
            int passed = suites.Sum(s => s.Checks.Count(c => c.Passed));
            return new CertificationReport(
                runtimeName,
                ProtocolVersion,
                suites.All(s => s.Passed) && total > 0,
                passed,
                total,
                sw.ElapsedMilliseconds,
                suites, suiteFilter is not null);
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static JsonObject ParseBundleObj(OrgBundle b) => JsonNode.Parse(b.ToManifestJson())!.AsObject();

    private static CertificationCheckResult Refusal(string id, string name, TckResponse response, string expected)
        => new(id, name, response.Rejected(expected), $"Expected {expected}, got {response.Describe()}");

    private static async Task RunSuite1BundleIntegrityAsync(
        IRuntimeTckAdapter adapter, List<CertificationCheckResult> checks, OrgBundle bundleV1, OrgBundle bundleV2, CancellationToken ct)
    {
        var r1 = await adapter.InvokeAsync("verify_bundle", new JsonObject
        {
            ["bundle"] = ParseBundleObj(bundleV1),
            ["proofPolicy"] = "dev_bfs"
        }, ct);
        bool Accepted(TckResponse r) => r.Ok && r.Result?["contractSha256"]?.GetValue<string>() == bundleV1.ContractSha256
            && r.Result["lawSha256"]?.GetValue<string>() == bundleV1.LawSha256;
        checks.Add(new("1.1", "Accepts valid dev_bfs bundle with matching hashes", Accepted(r1), r1.Describe()));

        using var trustedKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var trustedPem = trustedKey.ExportSubjectPublicKeyInfoPem();
        var r2 = await VerifyStrict(ParseBundleObj(bundleV1), trustedPem);
        checks.Add(Refusal("1.2", "Rejects dev_bfs bundle under strict_formal policy", r2, "SIGNATURE_REQUIRED"));

        var tampered = ParseBundleObj(bundleV1);
        tampered["ir"]!["messages"]!.AsArray()[0]!["fields"]!.AsArray().Add(new JsonObject { ["name"] = "tampered", ["typeName"] = "Str" });
        var r3 = await adapter.InvokeAsync("verify_bundle", new JsonObject
        {
            ["bundle"] = tampered,
            ["proofPolicy"] = "dev_bfs"
        }, ct);
        checks.Add(Refusal("1.3", "Rejects tampered contractSha256", r3, "CONTRACT_HASH_MISMATCH"));

        var badLaw = ParseBundleObj(bundleV1);
        badLaw["lawSha256"] = "not-a-valid-hash";
        var r4 = await adapter.InvokeAsync("verify_bundle", new JsonObject
        {
            ["bundle"] = badLaw,
            ["proofPolicy"] = "dev_bfs"
        }, ct);
        checks.Add(Refusal("1.4", "Rejects malformed lawSha256", r4, "INVALID_LAW_HASH"));

        using var untrustedKey = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var cert = ProofCertifier.Certify(bundleV1.Spec).Certificate
                   ?? throw new InvalidOperationException("TCK spec v1 failed to certify.");
        if (cert.Tier != ProofTiers.StrictFormal)
            throw new InvalidOperationException($"TCK spec v1 must certify strict_formal: {string.Join("; ", cert.StrictFormalBlockers())}");
        var signedV1 = ProofCertifier.Seal(bundleV1.Spec, bundleV1.RawSource, cert, trustedKey);

        Task<TckResponse> VerifyStrict(JsonObject bundle, string trustedPublicPem) => adapter.InvokeAsync("verify_bundle", new JsonObject
        {
            ["bundle"] = bundle,
            ["proofPolicy"] = "strict_formal",
            ["trustedKeys"] = new JsonArray(trustedPublicPem),
            ["reverify"] = false
        }, ct);

        var forged = ParseBundleObj(bundleV1);
        forged["attestation"]!["tier"] = "strict_formal";
        var r5 = await VerifyStrict(forged, trustedPem);
        checks.Add(Refusal("1.5", "Rejects unsigned attestation whose tier was edited to strict_formal", r5, "SIGNATURE_REQUIRED"));

        var r6 = await VerifyStrict(ParseBundleObj(signedV1), trustedPem);
        checks.Add(new("1.6", "Accepts strict_formal certificate DSSE-signed by a trusted key with matching hashes", Accepted(r6), r6.Describe()));

        var r7 = await VerifyStrict(ParseBundleObj(signedV1), untrustedKey.ExportSubjectPublicKeyInfoPem());
        checks.Add(Refusal("1.7", "Rejects signed certificate from an untrusted key", r7, "UNTRUSTED_SIGNATURE"));

        // Attacker swaps in different law (v2 IR) and recomputes both hashes, keeping v1's valid signature.
        var swapped = ParseBundleObj(signedV1);
        var v2Obj = ParseBundleObj(bundleV2);
        swapped["ir"] = v2Obj["ir"]!.DeepClone();
        swapped["contractSha256"] = bundleV2.ContractSha256;
        swapped["lawSha256"] = bundleV2.LawSha256;
        swapped["rawSource"] = bundleV2.RawSource;
        var r8 = await VerifyStrict(swapped, trustedPem);
        checks.Add(Refusal("1.8", "Rejects signed bundle whose IR was changed and hashes recomputed", r8, "CERTIFICATE_IR_MISMATCH"));

        var vacuous = cert with
        {
            Tier = ProofTiers.StrictFormal,
            Coverage = cert.Coverage with { VerifyBlocks = 0, PropertiesChecked = 0, PropertiesProved = 0 },
            Properties = cert.Properties.Where(p => p.Kind == "decision").ToList()
        };
        var r9 = await VerifyStrict(ParseBundleObj(ProofCertifier.Seal(bundleV1.Spec, bundleV1.RawSource, vacuous, trustedKey)), trustedPem);
        checks.Add(Refusal("1.9", "Rejects signed vacuous certificate (no properties checked)", r9, "VACUOUS_PROOF"));

        var skipped = cert with { Tier = ProofTiers.StrictFormal, Coverage = cert.Coverage with { DecisionsSkipped = 1 } };
        var r10 = await VerifyStrict(ParseBundleObj(ProofCertifier.Seal(bundleV1.Spec, bundleV1.RawSource, skipped, trustedKey)), trustedPem);
        checks.Add(Refusal("1.10", "Rejects signed certificate with skipped decision tables", r10, "SKIPPED_DECISIONS"));
    }

    private static async Task RunSuite2KernelConformanceAsync(
        IRuntimeTckAdapter adapter, List<CertificationCheckResult> checks, OrgBundle bundleV1, CancellationToken ct)
    {
        // 2.1 Routing ACL deny
        var rAcl = await adapter.InvokeAsync("step_turn", new JsonObject
        {
            ["bundle"] = ParseBundleObj(bundleV1),
            ["actorName"] = "GateActor",
            ["key"] = "R1",
            ["envelope"] = new JsonObject
            {
                ["envelopeId"] = "e-acl",
                ["correlationId"] = "R1",
                ["sender"] = "UnauthorizedSender",
                ["target"] = "GateActor",
                ["msgType"] = "ContextReady",
                ["payload"] = new JsonObject { ["req_id"] = "R1" }
            }
        }, ct);
        bool aclDenied = rAcl.Ok && rAcl.Result?["outcome"]?.GetValue<string>() == "acl_denied";
        checks.Add(new("2.1", "Enforces routing ACLs on unauthorized sender", aclDenied, $"Expected acl_denied, got {rAcl.Describe()}"));

        // 2.2 stash_until defers WorkItem before ContextReady, then unstashes on ContextReady
        var rStash = await adapter.InvokeAsync("step_turn", new JsonObject
        {
            ["bundle"] = ParseBundleObj(bundleV1),
            ["actorName"] = "GateActor",
            ["key"] = "R1",
            ["envelope"] = new JsonObject
            {
                ["envelopeId"] = "e-work-1",
                ["correlationId"] = "R1",
                ["sender"] = "Client",
                ["target"] = "GateActor",
                ["msgType"] = "WorkItem",
                ["payload"] = new JsonObject { ["req_id"] = "R1", ["amount"] = 600, ["score"] = 0.75, ["flags"] = "" },
                ["rootEnvelopeId"] = "root-work-1"
            }
        }, ct);
        bool isStashed = rStash.Ok && rStash.Result?["outcome"]?.GetValue<string>() == "stashed" && rStash.Result["state"] is JsonObject;
        checks.Add(new("2.2", "stash_until defers out-of-order envelope", isStashed, isStashed ? "stashed" : rStash.Describe()));

        var stashedState = rStash.Result?["state"]?.DeepClone();
        var rReady = await adapter.InvokeAsync("step_turn", new JsonObject
        {
            ["bundle"] = ParseBundleObj(bundleV1),
            ["actorName"] = "GateActor",
            ["key"] = "R1",
            ["state"] = stashedState,
            ["envelope"] = new JsonObject
            {
                ["envelopeId"] = "e-ready-1",
                ["correlationId"] = "R1",
                ["sender"] = "Client",
                ["target"] = "GateActor",
                ["msgType"] = "ContextReady",
                ["payload"] = new JsonObject { ["req_id"] = "R1" }
            }
        }, ct);
        var unstashedArr = rReady.Result?["unstashed"]?.AsArray();
        bool unstashOk = rReady.Ok
            && string.Equals(rReady.Result?["outcome"]?.GetValue<string>(), "committed", StringComparison.OrdinalIgnoreCase)
            && unstashedArr is { Count: 1 }
            && string.Equals(unstashedArr[0]?["rootEnvelopeId"]?.GetValue<string>(), "root-work-1", StringComparison.Ordinal);
        checks.Add(new("2.3", "Committing guard-satisfying turn drains unstashed envelopes and preserves rootEnvelopeId", unstashOk, unstashOk ? "1 unstashed envelope (rootEnvelopeId preserved)" : rReady.Describe()));

        // 2.4 Committed WorkItem checks canonical sorted set decision summary ({RiskLead,SecurityLead}),
        //     escaped idempotency key, extern postcondition pass, and outbox intents
        var readyState = rReady.Result?["state"]?.DeepClone();
        var rCommit = await adapter.InvokeAsync("step_turn", new JsonObject
        {
            ["bundle"] = ParseBundleObj(bundleV1),
            ["actorName"] = "GateActor",
            ["key"] = "a:b",
            ["state"] = readyState?.DeepClone(),
            ["effectResults"] = new JsonArray { 500 },
            ["envelope"] = new JsonObject
            {
                ["envelopeId"] = "c",
                ["correlationId"] = "a:b",
                ["sender"] = "Client",
                ["target"] = "GateActor",
                ["msgType"] = "WorkItem",
                ["payload"] = new JsonObject { ["req_id"] = "a:b", ["amount"] = 600, ["score"] = 0.75, ["flags"] = "" }
            }
        }, ct);
        var decs = rCommit.Result?["decisionsEvaluated"]?.AsArray();
        bool sortedSetOk = rCommit.Ok && rCommit.Result?["outcome"]?.GetValue<string>() == "committed"
            && decs is not null && decs.Any(d => d?["result"]?.GetValue<string>() == "{RiskLead,SecurityLead}");
        checks.Add(new("2.4", "Canonical sorted set decision summary ({RiskLead,SecurityLead})", sortedSetOk, sortedSetOk ? "{RiskLead,SecurityLead}" : rCommit.Describe()));

        // 2.5 Idempotency key colon escaping: ("a:b", "c") != ("a", "b:c")
        static string? LedgerIntent(TckResponse response, string key)
        {
            var intents = response.Result?["outbox"]?.AsArray().Where(o => o?["kind"]?.ToString() == "irreversible_tool").ToArray();
            return response.Ok && intents is [JsonObject intent] && intent["tool"]?.ToString() == "LedgerApi"
                && intent["op"]?.ToString() == "commit_work" && intent["args"]?["req_id"]?.ToString() == key
                && intent["args"]?["amount"]?.GetValue<int>() == 600 ? intent["idempotencyKey"]?.GetValue<string>() : null;
        }
        var idem1 = LedgerIntent(rCommit, "a:b");
        var rCommit2 = await adapter.InvokeAsync("step_turn", new JsonObject
        {
            ["bundle"] = ParseBundleObj(bundleV1),
            ["actorName"] = "GateActor",
            ["key"] = "a",
            ["state"] = readyState?.DeepClone(),
            ["effectResults"] = new JsonArray { 500 },
            ["envelope"] = new JsonObject
            {
                ["envelopeId"] = "b:c",
                ["correlationId"] = "a",
                ["sender"] = "Client",
                ["target"] = "GateActor",
                ["msgType"] = "WorkItem",
                ["payload"] = new JsonObject { ["req_id"] = "a", ["amount"] = 600, ["score"] = 0.75, ["flags"] = "" }
            }
        }, ct);
        var idem2 = LedgerIntent(rCommit2, "a");
        bool idemEscaped = idem1 == "TckCertOrg:GateActor:a%3Ab:c:1" && idem2 == "TckCertOrg:GateActor:a:b%3Ac:1";
        checks.Add(new("2.5", "Escapes ':' in irreversible tool idempotency keys", idemEscaped,
            idemEscaped ? $"{idem1} != {idem2}" : $"Expected distinct keys, got {idem1 ?? rCommit.Describe()} vs {idem2 ?? rCommit2.Describe()}"));

        // 2.6 Envelope deduplication
        var rDup = await adapter.InvokeAsync("step_turn", new JsonObject
        {
            ["bundle"] = ParseBundleObj(bundleV1),
            ["actorName"] = "GateActor",
            ["key"] = "a:b",
            ["state"] = rCommit.Result?["state"]?.DeepClone(),
            ["effectResults"] = new JsonArray { 500 },
            ["envelope"] = new JsonObject
            {
                ["envelopeId"] = "c",
                ["correlationId"] = "a:b",
                ["sender"] = "Client",
                ["target"] = "GateActor",
                ["msgType"] = "WorkItem",
                ["payload"] = new JsonObject { ["req_id"] = "a:b", ["amount"] = 600, ["score"] = 0.75, ["flags"] = "" }
            }
        }, ct);
        bool dedupOk = rCommit.Ok && rCommit.Result?["outcome"]?.GetValue<string>() == "committed"
            && rDup.Ok && rDup.Result?["outcome"]?.GetValue<string>() == "duplicate";
        checks.Add(new("2.6", "Deduplicates already-processed envelopeId", dedupOk,
            $"Expected committed then duplicate, got {rCommit.Result?["outcome"]} then {rDup.Describe()}"));

        // 2.7 extern fn ensures postcondition failure rolls back turn with contract_violation
        var rPost = await adapter.InvokeAsync("step_turn", new JsonObject
        {
            ["bundle"] = ParseBundleObj(bundleV1),
            ["actorName"] = "GateActor",
            ["key"] = "R-BAD",
            ["state"] = readyState?.DeepClone(),
            ["effectResults"] = new JsonArray { 999999 }, // violates result <= amount (600)
            ["envelope"] = new JsonObject
            {
                ["envelopeId"] = "e-post-fail",
                ["correlationId"] = "R-BAD",
                ["sender"] = "Client",
                ["target"] = "GateActor",
                ["msgType"] = "WorkItem",
                ["payload"] = new JsonObject { ["req_id"] = "R-BAD", ["amount"] = 600, ["score"] = 0.2, ["flags"] = "" }
            }
        }, ct);
        bool postViol = rPost.Ok && rPost.Result?["outcome"]?.GetValue<string>() == "contract_violation"
            && rPost.Result["errorCode"]?.GetValue<string>() == "ENSURES_VIOLATION";
        checks.Add(new("2.7", "Rolls back turn on extern fn ensures postcondition violation", postViol,
            $"Expected contract_violation/ENSURES_VIOLATION, got {rPost.Describe()}"));

        // 2.8 curate_memory outbox emitted by `curate SharedPlaybook(c.note)`
        var rCurate = await adapter.InvokeAsync("step_turn", new JsonObject
        {
            ["bundle"] = ParseBundleObj(bundleV1),
            ["actorName"] = "GateActor",
            ["key"] = "R-CUR",
            ["envelope"] = new JsonObject
            {
                ["envelopeId"] = "e-cur-1",
                ["correlationId"] = "R-CUR",
                ["sender"] = "RiskLead",
                ["target"] = "GateActor",
                ["msgType"] = "CurateNote",
                ["payload"] = new JsonObject { ["req_id"] = "R-CUR", ["note"] = "rule-1" }
            }
        }, ct);
        bool curateOutbox = rCurate.Ok
            && (rCurate.Result?["outbox"]?.AsArray()?.Any(o => o?["kind"]?.GetValue<string>() == "curate_memory" && o?["memory"]?.GetValue<string>() == "SharedPlaybook") ?? false);
        checks.Add(new("2.8", "Emits curate_memory outbox for in-spec curate statement", curateOutbox, curateOutbox ? "curate_memory emitted" : rCurate.Describe()));
    }

    private static async Task RunSuite3HotSwapAsync(
        IRuntimeTckAdapter adapter, List<CertificationCheckResult> checks, OrgBundle v1, OrgBundle v2, OrgBundle v3, string tmpDir, CancellationToken ct)
    {
        var bindingsPath = Path.Combine(tmpDir, "hotswap.toml");
        File.WriteAllText(bindingsPath, "[tunables]\n\"RiskTier#0\" = 0.80\n");

        var preEnv = new JsonObject
        {
            ["envelopeId"] = "hs-1",
            ["correlationId"] = "HS-1",
            ["sender"] = "Client",
            ["target"] = "GateActor",
            ["msgType"] = "ContextReady",
            ["payload"] = new JsonObject { ["req_id"] = "HS-1" }
        };
        // amount=1500 escalates under v1 (amount > 1000) but auto-commits LedgerApi under v2 (amount > 2000),
        // AND only commits without stashing if ready==true survived hot-swap!
        var postEnv = new JsonObject
        {
            ["envelopeId"] = "hs-2",
            ["correlationId"] = "HS-1",
            ["sender"] = "Client",
            ["target"] = "GateActor",
            ["msgType"] = "WorkItem",
            ["payload"] = new JsonObject { ["req_id"] = "HS-1", ["amount"] = 1500, ["score"] = 0.2, ["flags"] = "" }
        };

        var rOk = await adapter.InvokeAsync("hot_swap", new JsonObject
        {
            ["baseBundle"] = ParseBundleObj(v1),
            ["nextBundle"] = ParseBundleObj(v2),
            ["bindingsPath"] = bindingsPath,
            ["proofPolicy"] = "dev_bfs",
            ["preSwapEnvelope"] = preEnv.DeepClone(),
            ["postSwapEnvelope"] = postEnv.DeepClone()
        }, ct);
        bool swappedOk = rOk.Ok
            && rOk.Result?["lawSha256"]?.ToString() == v2.LawSha256
            && rOk.Result["state"]?["ready"]?.GetValue<bool>() == true
            && rOk.Result["replayEvents"]?.AsArray().Any(e => e?["eventKind"]?.ToString() == "ACTOR_DEDUP"
                && e["correlationId"]?.ToString() == "HS-1") == true
            && SingleLedgerCall(rOk.Result, "req_id", "HS-1", 1500);
        checks.Add(new("3.1", "Law-only hot-swap preserves live actor state and activates new law", swappedOk, swappedOk ? "ready, duplicate ignored, v2 committed HS-1" : rOk.Describe()));

        var rBad = await adapter.InvokeAsync("hot_swap", new JsonObject
        {
            ["baseBundle"] = ParseBundleObj(v1),
            ["nextBundle"] = ParseBundleObj(v3),
            ["bindingsPath"] = bindingsPath,
            ["proofPolicy"] = "dev_bfs",
            ["preSwapEnvelope"] = preEnv.DeepClone()
        }, ct);
        checks.Add(Refusal("3.2", "Refuses hot-swap when contractSha256 changes", rBad, "CONTRACT_CHANGED"));

        // The next law takes away GateActor's append and WorkerAgent's read, and gives WorkerAgent a new store.
        var regrantedSrc = TckSpecV1
            .Replace("AuditTrail: read | append", "AuditTrail: read")
            .Replace("memory AuditTrail : log Internal", "memory AuditTrail : log Internal\n  memory FieldNotes : kv Internal")
            .Replace("group OpsReadOnly { SharedPlaybook: read }", "group OpsReadOnly { FieldNotes: read | write }");
        var regranted = OrgBundle.Build(AorgParser.Parse(regrantedSrc), regrantedSrc,
            new ProofAttestation("dev_bfs", true, 10, 10, ["NonNegativeSettled"], "TCK"));
        foreach (var (id, policy) in new[] { ("3.3", "migrate_in_place"), ("3.4", "drain_in_flight") })
        {
            var r = await adapter.InvokeAsync("memory_upgrade_test", new JsonObject
            {
                ["bundle"] = ParseBundleObj(v1),
                ["nextBundle"] = ParseBundleObj(regranted),
                ["bindingsPath"] = bindingsPath,
                ["policy"] = policy
            }, ct);
            var enforced = r.Ok && r.Result is { } evidence
                && MemoryRows(evidence["appendsBefore"], "R1") && MemoryRows(evidence["appendsAfter"], "R1")
                && SingleLedgerCall(evidence, "req_id", "R1", 100, "callsBefore")
                && JsonNode.DeepEquals(evidence["callsBefore"], evidence["callsAfter"])
                && MemoryRows(evidence["deniedKeys"], "R2", "R3") && MemoryRows(evidence["deadKeys"], "R2", "R3")
                && evidence["revokedRead"]?.GetValue<string>() == "MEMORY_ACCESS_DENIED"
                && MemoryRows(evidence["retained"], "canon-1") && MemoryRows(evidence["fieldNotes"], "k: v");
            checks.Add(new(id, $"{policy} applies the new memory grants at once, also to actors that started before it",
                enforced, enforced ? "revoked access denied, kept data retained, added store usable" : r.Describe()));
        }
    }

    private static async Task RunSuite4CrashRecoveryAsync(
        IRuntimeTckAdapter adapter, List<CertificationCheckResult> checks, OrgBundle bundleV1, string tmpDir, CancellationToken ct)
    {
        var actorsDir = Path.Combine(tmpDir, "actors_recovery");
        static string PathDigest(params string[] values)
        {
            using var stream = new MemoryStream();
            foreach (var value in values)
            {
                var bytes = Encoding.UTF8.GetBytes(value);
                var length = BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(bytes.Length));
                stream.Write(length);
                stream.Write(bytes);
            }
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream.ToArray())).ToLowerInvariant();
        }
        var gateDir = Path.Combine(actorsDir, PathDigest("GateActor"));
        Directory.CreateDirectory(gateDir);

        // Recovery consumes the shared versioned wire format, not a runtime-specific snapshot.
        var actorFile = Path.Combine(gateDir, PathDigest("GateActor", "REC-1") + ".actor.json");
        File.WriteAllText(actorFile, """
            {
              "schema_version": 1, "actor_name": "GateActor", "key": "REC-1",
              "state": {
                "fields": { "ready": true, "done": true, "settled_amount": 250, "approvals": [] },
                "set_fields": ["approvals"], "processed_ids": ["env-precrash-1", "env-precrash-2"], "stashed_envelopes": []
              },
              "pending_batches": [{
                "batch_id": "batch-recovery", "input_envelope_id": "env-precrash-1", "correlation_id": "REC-1",
                "created_at_utc": "2026-01-01T00:00:00Z", "law_sha256": "recovery-law",
                "memory_groups": [], "approval_fields": {"ready": true, "done": true, "settled_amount": 250, "approvals": []},
                "effects": [{
                  "effect_id": "effect-recovery", "kind": "invoke_tool",
                  "idempotency_key": "tck-idem-rec-1", "tool_name": "LedgerApi", "op_name": "commit_work",
                  "args": { "req_id": "REC-1", "amount": 250 }
                }, {
                  "effect_id": "effect-recovery-2", "kind": "invoke_tool",
                  "idempotency_key": "tck-idem-rec-2", "tool_name": "LedgerApi", "op_name": "commit_work",
                  "args": { "req_id": "REC-1", "amount": 125 }
                }], "replay_envelopes": []
              }, {
                "batch_id": "batch-later", "input_envelope_id": "env-precrash-2", "correlation_id": "REC-1",
                "created_at_utc": "2026-01-01T00:00:01Z", "law_sha256": "recovery-law",
                "memory_groups": [], "approval_fields": {"ready": true, "done": true, "settled_amount": 250, "approvals": []},
                "effects": [{
                  "effect_id": "effect-later", "kind": "invoke_tool",
                  "idempotency_key": "tck-idem-rec-3", "tool_name": "LedgerApi", "op_name": "commit_work",
                  "args": { "req_id": "REC-1", "amount": 375 }
                }], "replay_envelopes": []
              }]
            }
            """);

        var bindingsPath = Path.Combine(tmpDir, "recovery.toml");
        File.WriteAllText(bindingsPath, $"""
            [actors]
            backend = "json_dir"
            path = "{actorsDir.Replace("\\", "/")}"
            """);

        var r = await adapter.InvokeAsync("recover_outbox", new JsonObject
        {
            ["bundle"] = ParseBundleObj(bundleV1),
            ["bindingsPath"] = bindingsPath
        }, ct);

        int recovered = r.Result?["recoveredCount"]?.GetValue<int>() ?? 0;
        var calls = r.Result?["toolCalls"]?.AsArray();
        int[] amounts = [250, 125, 375];
        bool matchCall = calls?.Count == amounts.Length && calls.Select((c, i) =>
            c?["tool"]?.GetValue<string>() == "LedgerApi"
            && c["op"]?.GetValue<string>() == "commit_work"
            && c["idempotencyKey"]?.GetValue<string>() == $"tck-idem-rec-{i + 1}"
            && c["args"]?["req_id"]?.GetValue<string>() == "REC-1"
            && c["args"]?["amount"]?.GetValue<int>() == amounts[i]).All(m => m);
        checks.Add(new("4.1", "Recovers actor-v1 effects in batch order with their original keys and arguments", r.Ok && recovered == 3 && matchCall,
            r.Ok ? $"recovered={recovered}, matchCall={matchCall}, toolCalls={calls?.ToJsonString()}" : r.Describe()));

        var replay = r.Result?["replayEvents"]?.AsArray();
        var persisted = JsonNode.Parse(File.ReadAllText(actorFile))!;
        checks.Add(new("4.2", "Restart retains the acknowledgement and deduplicates the original envelope",
            r.Ok && r.Result?["pendingBatchIds"]?.AsArray().Count == 0 && r.Result?["restartRecoveredCount"]?.GetValue<int>() == 0
            && r.Result["restartToolCalls"]?.AsArray().Count == 0
            && replay?.Count(e => e?["eventKind"]?.GetValue<string>() == "ACTOR_DEDUP"
                && e["correlationId"]?.GetValue<string>() == "REC-1"
                && e["detail"]?.GetValue<string>().Contains("env-precrash-1", StringComparison.Ordinal) == true) == 1
            && persisted["pending_batches"]?.AsArray().Count == 0
            && persisted["state"]?["processed_ids"]?.AsArray().Any(id => id?.GetValue<string>() == "env-precrash-1") == true,
            r.Describe()));
    }

    private static async Task RunSuite6BindingsValidationAsync(
        IRuntimeTckAdapter adapter, List<CertificationCheckResult> checks, OrgBundle bundleV1, string tmpDir, CancellationToken ct)
    {
        var validToml = Path.Combine(tmpDir, "b_valid.toml");
        File.WriteAllText(validToml, "[tunables]\n\"RiskTier#0\" = 0.65\n[shadow]\nsample_rate = 0.5\n[threads]\nttl_hours = 1.0\n");
        var r1 = await adapter.InvokeAsync("validate_bindings", new JsonObject { ["bundle"] = ParseBundleObj(bundleV1), ["bindingsPath"] = validToml }, ct);
        checks.Add(new("6.1", "Accepts valid tunable, sample rate and thread TTL", r1.Ok && r1.Result?["valid"]?.GetValue<bool>() == true, r1.Describe()));

        var oobToml = Path.Combine(tmpDir, "b_oob.toml");
        File.WriteAllText(oobToml, "[tunables]\n\"RiskTier#0\" = 0.99\n");
        var r2 = await adapter.InvokeAsync("validate_bindings", new JsonObject { ["bundle"] = ParseBundleObj(bundleV1), ["bindingsPath"] = oobToml }, ct);
        checks.Add(Refusal("6.2", "Rejects out-of-range tunable override", r2, "TUNABLE_RANGE"));

        var badRateToml = Path.Combine(tmpDir, "b_rate.toml");
        File.WriteAllText(badRateToml, "[shadow]\nsample_rate = 1.5\n");
        var r3 = await adapter.InvokeAsync("validate_bindings", new JsonObject { ["bundle"] = ParseBundleObj(bundleV1), ["bindingsPath"] = badRateToml }, ct);
        checks.Add(Refusal("6.3", "Rejects invalid [shadow].sample_rate > 1.0", r3, "SHADOW_SAMPLE_RATE"));

        var badTtlToml = Path.Combine(tmpDir, "b_ttl.toml");
        File.WriteAllText(badTtlToml, "[threads]\nttl_hours = -1.0\n");
        var r4 = await adapter.InvokeAsync("validate_bindings", new JsonObject { ["bundle"] = ParseBundleObj(bundleV1), ["bindingsPath"] = badTtlToml }, ct);
        checks.Add(Refusal("6.4", "Rejects non-positive [threads].ttl_hours", r4, "THREAD_TTL"));

        var validSbxToml = Path.Combine(tmpDir, "b_sbx_valid.toml");
        File.WriteAllText(validSbxToml, """
            [sandboxes]
            backend = "local_dir"
            idle_ttl_minutes = 15
            workspace_archive = "filestore"

            [sandboxes.profiles.builder]
            image = "python:3.12-slim"
            egress = "proxy_only"
            allowed_hosts = ["127.0.0.1"]
            cpu = 1.5
            memory_mb = 512

            [agents.Worker]
            sandbox_profile = "builder"
            """);
        var r5 = await adapter.InvokeAsync("validate_bindings", new JsonObject { ["bundle"] = ParseBundleObj(bundleV1), ["bindingsPath"] = validSbxToml }, ct);
        checks.Add(new("6.5", "Accepts valid [sandboxes], [sandboxes.profiles.*], and [agents.*].sandbox_profile", r5.Ok && r5.Result?["valid"]?.GetValue<bool>() == true, r5.Describe()));

        var badSbxToml = Path.Combine(tmpDir, "b_sbx_bad.toml");
        File.WriteAllText(badSbxToml, """
            [sandboxes]
            backend = "local_dir"

            [agents.Worker]
            sandbox_profile = "missing-profile"
            """);
        var r6 = await adapter.InvokeAsync("validate_bindings", new JsonObject { ["bundle"] = ParseBundleObj(bundleV1), ["bindingsPath"] = badSbxToml }, ct);
        var badEgressToml = Path.Combine(tmpDir, "b_sbx_egress.toml");
        File.WriteAllText(badEgressToml, """
            [sandboxes]
            backend = "local_dir"

            [sandboxes.profiles.builder]
            egress = "wide_open_invalid"
            """);
        var r7 = await adapter.InvokeAsync("validate_bindings", new JsonObject { ["bundle"] = ParseBundleObj(bundleV1), ["bindingsPath"] = badEgressToml }, ct);
        checks.Add(new("6.6", "Rejects unknown sandbox_profile and invalid egress",
            r6.Rejected("UNKNOWN_SANDBOX_PROFILE") && r7.Rejected("SANDBOX_EGRESS"),
            $"Expected UNKNOWN_SANDBOX_PROFILE and SANDBOX_EGRESS, got {r6.Describe()} and {r7.Describe()}"));
    }

    private static async Task RunSuite7IngressRoleTasksAsync(
        IRuntimeTckAdapter adapter, List<CertificationCheckResult> checks, CancellationToken ct)
    {
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        const string secret = "tck-shared-secret-key";
        const string rawBody = "{\"req_id\":\"R1\"}";

        static string LP(params string[] fs) => string.Join(";", fs.Select(f => $"{Encoding.UTF8.GetByteCount(f)}:{f}"));
        static string SignIngress(string sec, string method, string path, string sender, string corr, string idem, string ts, string body)
        {
            var pfx = Encoding.UTF8.GetBytes(LP(method, path, sender, corr, idem, ts) + "\n");
            var b = Encoding.UTF8.GetBytes(body);
            var buf = new byte[pfx.Length + b.Length];
            pfx.CopyTo(buf, 0);
            b.CopyTo(buf, pfx.Length);
            using var h = new System.Security.Cryptography.HMACSHA256(Encoding.UTF8.GetBytes(sec));
            return "sha256=" + Convert.ToHexString(h.ComputeHash(buf)).ToLowerInvariant();
        }
        static string SignRoleTask(string sec, string org, string corr, string actor, string actorKey, string role, string taskName, string bhash, string taskId, string principal, string responseSha256, long exp)
        {
            var can = LP("autoorg.role_task.v1", org, corr, actor, actorKey, role, taskName, bhash, taskId, principal, responseSha256, exp.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using var h = new System.Security.Cryptography.HMACSHA256(Encoding.UTF8.GetBytes(sec));
            return Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes(can))).ToLowerInvariant();
        }

        var validIngressSig = SignIngress(secret, "POST", "/ingress/GateActor/WorkItem", "Client", "corr-1", "idem-1", nowUnix.ToString(), rawBody);
        var ingress = new JsonObject
        {
            ["mode"] = "ingress",
            ["secret"] = secret,
            ["method"] = "POST",
            ["path"] = "/ingress/GateActor/WorkItem",
            ["sender"] = "Client",
            ["correlationId"] = "corr-1",
            ["idempotencyKey"] = "idem-1",
            ["timestamp"] = nowUnix.ToString(),
            ["rawBody"] = rawBody,
            ["signature"] = validIngressSig
        };
        var r1 = await adapter.InvokeAsync("verify_crypto", ingress.DeepClone().AsObject(), ct);
        ingress["rawBody"] = rawBody + " ";
        var changedBody = await adapter.InvokeAsync("verify_crypto", ingress, ct);
        checks.Add(new("7.1", "Verifies canonical ingress HMAC-SHA256 signature and rejects a changed body",
            r1.Ok && r1.Result?["valid"]?.GetValue<bool>() == true && changedBody.Rejected("INVALID_SIGNATURE"),
            $"Expected valid then INVALID_SIGNATURE, got {r1.Describe()} then {changedBody.Describe()}"));

        // Fresh valid HMAC over expired timestamp (now - 900s): can ONLY be rejected by the 300s replay window!
        var expiredTs = (nowUnix - 900).ToString();
        var expiredIngressSig = SignIngress(secret, "POST", "/ingress/GateActor/WorkItem", "Client", "corr-1", "idem-1", expiredTs, rawBody);
        var r2 = await adapter.InvokeAsync("verify_crypto", new JsonObject
        {
            ["mode"] = "ingress",
            ["secret"] = secret,
            ["method"] = "POST",
            ["path"] = "/ingress/GateActor/WorkItem",
            ["sender"] = "Client",
            ["correlationId"] = "corr-1",
            ["idempotencyKey"] = "idem-1",
            ["timestamp"] = expiredTs,
            ["rawBody"] = rawBody,
            ["signature"] = expiredIngressSig
        }, ct);
        checks.Add(Refusal("7.2", "Rejects valid-HMAC expired ingress timestamp (>300s replay window)", r2, "TIMESTAMP_EXPIRED"));

        // Valid HMAC over an empty timestamp: can ONLY be rejected because the timestamp is mandatory.
        var noTsIngressSig = SignIngress(secret, "POST", "/ingress/GateActor/WorkItem", "Client", "corr-1", "idem-1", "", rawBody);
        var r2b = await adapter.InvokeAsync("verify_crypto", new JsonObject
        {
            ["mode"] = "ingress",
            ["secret"] = secret,
            ["method"] = "POST",
            ["path"] = "/ingress/GateActor/WorkItem",
            ["sender"] = "Client",
            ["correlationId"] = "corr-1",
            ["idempotencyKey"] = "idem-1",
            ["timestamp"] = "",
            ["rawBody"] = rawBody,
            ["signature"] = noTsIngressSig
        }, ct);
        checks.Add(Refusal("7.2b", "Rejects valid-HMAC ingress signature without a timestamp", r2b, "TIMESTAMP_REQUIRED"));

        var respSha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(LP("autoorg.role_task_response.v1", "approved", "b:true"))));
        var expUnix = nowUnix + 600;
        var rtSig = SignRoleTask(secret, "TckCertOrg", "R1", "GateActor", "R1", "RiskLead", "ApproveWork", "R1", "rt_1", "lead@example.com", respSha, expUnix);
        var roleTask = new JsonObject
        {
            ["mode"] = "role_task",
            ["orgName"] = "TckCertOrg",
            ["secret"] = secret,
            ["allowedPrincipals"] = new JsonArray { "lead@example.com" },
            ["correlationId"] = "R1",
            ["actorName"] = "GateActor",
            ["actorKey"] = "R1",
            ["roleName"] = "RiskLead",
            ["taskName"] = "ApproveWork",
            ["boundHash"] = "R1",
            ["taskId"] = "rt_1",
            ["principalId"] = "lead@example.com",
            ["responseSha256"] = respSha,
            ["expiresAtUnix"] = expUnix,
            ["signatureHex"] = rtSig
        };
        var r3 = await adapter.InvokeAsync("verify_crypto", roleTask.DeepClone().AsObject(), ct);
        roleTask["taskId"] = "changed";
        var changedTask = await adapter.InvokeAsync("verify_crypto", roleTask, ct);
        checks.Add(new("7.3", "Verifies signed role response and rejects a changed task",
            r3.Ok && r3.Result?["valid"]?.GetValue<bool>() == true && changedTask.Rejected("INVALID_SIGNATURE"),
            $"Expected valid then INVALID_SIGNATURE, got {r3.Describe()} then {changedTask.Describe()}"));

        // Fresh valid HMAC over unauthorized principal: can ONLY be rejected by role_principals enforcement!
        var intruderSig = SignRoleTask(secret, "TckCertOrg", "R1", "GateActor", "R1", "RiskLead", "ApproveWork", "R1", "rt_1", "intruder@example.com", respSha, expUnix);
        var r4 = await adapter.InvokeAsync("verify_crypto", new JsonObject
        {
            ["mode"] = "role_task",
            ["orgName"] = "TckCertOrg",
            ["secret"] = secret,
            ["allowedPrincipals"] = new JsonArray { "lead@example.com" },
            ["correlationId"] = "R1",
            ["actorName"] = "GateActor",
            ["actorKey"] = "R1",
            ["roleName"] = "RiskLead",
            ["taskName"] = "ApproveWork",
            ["boundHash"] = "R1",
            ["taskId"] = "rt_1",
            ["principalId"] = "intruder@example.com",
            ["responseSha256"] = respSha,
            ["expiresAtUnix"] = expUnix,
            ["signatureHex"] = intruderSig
        }, ct);
        checks.Add(Refusal("7.4", "Rejects valid-HMAC unauthorized principal in role_principals policy", r4, "PRINCIPAL_DENIED"));
    }

    private static bool SingleLedgerCall(JsonObject? result, string field, string key, int? amount = null, string collection = "toolCalls")
        => result?[collection] is JsonArray { Count: 1 } calls
            && calls[0]?["tool"]?.ToString() == "LedgerApi" && calls[0]?["op"]?.ToString() == "commit_work"
            && calls[0]?["args"]?[field]?.ToString() == key
            && (amount is null || calls[0]?["args"]?["amount"]?.GetValue<int>() == amount)
            && !string.IsNullOrWhiteSpace(calls[0]?["idempotencyKey"]?.GetValue<string>());

    private static async Task RunSuite8ShadowModeAsync(
        IRuntimeTckAdapter adapter, List<CertificationCheckResult> checks, OrgBundle bundleV1, string tmpDir, CancellationToken ct)
    {
        var candToml = Path.Combine(tmpDir, "shadow_cand.toml");
        var diffLog = Path.Combine(tmpDir, "shadow_diff.jsonl");
        var bindingsPath = Path.Combine(tmpDir, "shadow_primary.toml");
        // Primary=0.50 (strict: score=0.65 => Escalate, 0 LedgerApi calls),
        // Shadow=0.80 (permissive: score=0.65 => Auto + LedgerApi.commit_work intent, MUST NOT execute!).
        // Second correlation SH-2 (score=0.20) is Auto on BOTH primary and shadow (1 primary call, 0 shadow calls).
        // Total LedgerApi calls MUST be 1 (any shadow execution produces 2 or 3!).
        File.WriteAllText(candToml, "[tunables]\n\"RiskTier#0\" = 0.80\n");
        File.WriteAllText(bindingsPath, $"""
            [tunables]
            "RiskTier#0" = 0.50

            [shadow]
            tunables_file = "{candToml.Replace("\\", "/")}"
            divergence_log = "{diffLog.Replace("\\", "/")}"
            sample_rate = 1.0
            """);

        var envelopes = new JsonArray
        {
            new JsonObject { ["envelopeId"] = "sh-1-ctx", ["correlationId"] = "SH-1", ["sender"] = "Client", ["target"] = "GateActor", ["msgType"] = "ContextReady", ["payload"] = new JsonObject { ["req_id"] = "SH-1" } },
            new JsonObject { ["envelopeId"] = "sh-1-work", ["correlationId"] = "SH-1", ["sender"] = "Client", ["target"] = "GateActor", ["msgType"] = "WorkItem", ["payload"] = new JsonObject { ["req_id"] = "SH-1", ["amount"] = 200, ["score"] = 0.65, ["flags"] = "" } },
            new JsonObject { ["envelopeId"] = "sh-2-ctx", ["correlationId"] = "SH-2", ["sender"] = "Client", ["target"] = "GateActor", ["msgType"] = "ContextReady", ["payload"] = new JsonObject { ["req_id"] = "SH-2" } },
            new JsonObject { ["envelopeId"] = "sh-2-work", ["correlationId"] = "SH-2", ["sender"] = "Client", ["target"] = "GateActor", ["msgType"] = "WorkItem", ["payload"] = new JsonObject { ["req_id"] = "SH-2", ["amount"] = 200, ["score"] = 0.20, ["flags"] = "" } },
        };

        var r = await adapter.InvokeAsync("shadow_turn", new JsonObject
        {
            ["bundle"] = ParseBundleObj(bundleV1),
            ["bindingsPath"] = bindingsPath,
            ["divergenceLogPath"] = diffLog,
            ["envelopes"] = envelopes
        }, ct);

        bool isolated = r.Ok && SingleLedgerCall(r.Result, "req_id", "SH-2", 200)
            && r.Result?["lookupCalls"] is JsonArray { Count: 0 };
        checks.Add(new("8.1", "Only the primary executes irreversible calls under the configured tunables",
            isolated, isolated ? "only SH-2 committed" : r.Describe()));
        const string intent = "irreversible_tool:LedgerApi.commit_work";
        static bool HasCommit(JsonArray intents) => intents.Any(i => i?.ToString() == intent);
        bool divergence = r.Ok && r.Result?["records"]?.AsArray().Any(e =>
            e?["EnvelopeId"]?.ToString() == "sh-1-work" && e["Diverged"]?.GetValue<bool>() == true
            && e["PrimaryOutboxIntents"] is JsonArray primary && !HasCommit(primary)
            && e["ShadowOutboxIntents"] is JsonArray shadow && HasCommit(shadow)) == true;
        checks.Add(new("8.2", "Detects primary vs shadow decision/outbox divergence", divergence,
            divergence ? "only candidate intends SH-1 commit" : r.Describe()));

        bool logValid = false;
        if (r.Ok && File.Exists(diffLog))
        {
            try
            {
                bool sawDiverged = false;
                bool allStructured = true;
                int parsedLines = 0;
                foreach (var ln in File.ReadAllLines(diffLog))
                {
                    if (string.IsNullOrWhiteSpace(ln)) continue;
                    var obj = JsonNode.Parse(ln)?.AsObject();
                    if (obj is null) { allStructured = false; break; }
                    parsedLines++;
                    bool hasCorr = obj.Any(kv => kv.Key.Equals("correlationId", StringComparison.OrdinalIgnoreCase));
                    bool hasActor = obj.Any(kv => kv.Key.Equals("actorName", StringComparison.OrdinalIgnoreCase));
                    bool hasPrim = obj.Any(kv => kv.Key.Equals("primaryOutcome", StringComparison.OrdinalIgnoreCase));
                    bool hasShad = obj.Any(kv => kv.Key.Equals("shadowOutcome", StringComparison.OrdinalIgnoreCase));
                    var divKv = obj.FirstOrDefault(kv => kv.Key.Equals("diverged", StringComparison.OrdinalIgnoreCase));
                    if (!hasCorr || !hasActor || !hasPrim || !hasShad || divKv.Value is null) { allStructured = false; break; }
                    if (divKv.Value.GetValue<bool>()) sawDiverged = true;
                }
                logValid = allStructured && parsedLines >= 4 && sawDiverged;
            }
            catch { logValid = false; }
        }

        checks.Add(new("8.3", "Writes structured cross-runtime shadow-diff.jsonl readable by aorg shadow-report", logValid, !r.Ok ? r.Describe() : $"logValid={logValid}"));
        checks.Add(await CheckStatelessRecordsAsync(adapter, tmpDir, ct));
    }

    private const string TckStatelessRecordsSpec = """
        org TckStatelessRecords version "1.0.0"
          msg Quote(id: Id, risk: Float)
          msg Quoted(id: Id, route: Str)
          readonly tool LookupApi { peek(id: Id) -> Str }
          irreversible tool LedgerApi { commit_work(id: Id) -> Str }
          decision Route(risk: Float) -> Str first { risk >= tunable(0.80, 0.50..0.90) => "Review" else => "Auto" }
          stateless actor Quoter {
            on q: Quote from Client {
              let seen = call LookupApi.peek(q.id)
              call LedgerApi.commit_work(q.id)
              emit Quoted(q.id, Route(q.risk)) -> External
            }
          }
        """;

    /// <summary>A stateless turn leaves no state behind, but the replay log and the shadow candidate must see it like any other.</summary>
    private static async Task<CertificationCheckResult> CheckStatelessRecordsAsync(IRuntimeTckAdapter adapter, string tmpDir, CancellationToken ct)
    {
        var bundle = OrgBundle.Build(AorgParser.Parse(TckStatelessRecordsSpec), TckStatelessRecordsSpec, new ProofAttestation("dev_bfs", true, 10, 10, [], "TCK"));
        string PathOf(string name) => Path.Combine(tmpDir, name).Replace("\\", "/");
        var bindingsPath = PathOf("stateless_primary.toml");
        File.WriteAllText(PathOf("stateless_cand.toml"), "[tunables]\n\"Route#0\" = 0.60\n");
        File.WriteAllText(bindingsPath, $"""
            [telemetry]
            replay_log = "{PathOf("stateless_replay.jsonl")}"

            [shadow]
            tunables_file = "{PathOf("stateless_cand.toml")}"
            divergence_log = "{PathOf("stateless_diff.jsonl")}"
            """);
        var r = await adapter.InvokeAsync("shadow_turn", new JsonObject
        {
            ["bundle"] = ParseBundleObj(bundle),
            ["bindingsPath"] = bindingsPath,
            ["divergenceLogPath"] = PathOf("stateless_diff.jsonl"),
            ["envelopes"] = new JsonArray(new JsonObject
            {
                ["envelopeId"] = "sl-1", ["correlationId"] = "SL-1", ["sender"] = "Client", ["target"] = "Quoter", ["msgType"] = "Quote",
                ["payload"] = new JsonObject { ["id"] = "SL-1", ["risk"] = 0.7 }
            })
        }, ct);

        JsonObject[] Lines(string name) => File.Exists(PathOf(name))
            ? File.ReadAllLines(PathOf(name)).Where(line => line.Length > 0).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray()
            : [];
        JsonObject[] recorded = Lines("stateless_replay.jsonl"), shadowed = Lines("stateless_diff.jsonl");
        bool isRecorded = recorded is [var turn] && (string?)turn["target"] == "Quoter" && turn["effectResults"] is JsonArray { Count: 1 };
        bool isShadowed = shadowed is [var diff] && (string?)diff["Key"] == OrgStepKernel.StatelessKey && (bool?)diff["Diverged"] == true;
        return new("8.4", "A stateless actor's turn is written to the replay log and compared with the shadow candidate",
            r.Ok && isRecorded && isShadowed && SingleLedgerCall(r.Result, "id", "SL-1")
                && r.Result?["lookupCalls"] is JsonArray { Count: 1 } lookups
                && lookups[0]?["op"]?.ToString() == "peek" && lookups[0]?["args"]?["id"]?.ToString() == "SL-1",
            r.Ok ? $"recorded={isRecorded}, shadowed={isShadowed}, {r.Result?.ToJsonString()}" : r.Describe());
    }

    private static async Task RunSuite9TopologyAsync(
        IRuntimeTckAdapter adapter, List<CertificationCheckResult> checks, OrgBundle bundleV1, CancellationToken ct)
    {
        var r = await adapter.InvokeAsync("build_topology", new JsonObject
        {
            ["bundle"] = ParseBundleObj(bundleV1)
        }, ct);

        var nodes = r.Result?["nodes"]?.AsArray();
        bool hasNodes = r.Ok && nodes is not null
            && nodes.Any(n => n?["id"]?.GetValue<string>() == "GateActor")
            && nodes.Any(n => n?["id"]?.GetValue<string>() == "SharedPlaybook");
        checks.Add(new("9.1", "Topology includes actor and memory nodes", hasNodes, hasNodes ? "GateActor + SharedPlaybook present" : r.Describe()));

        var edges = r.Result?["edges"]?.AsArray();
        bool hasCurateEdge = r.Ok && edges is not null
            && edges.Any(e => e?["source"]?.GetValue<string>() == "GateActor"
                              && e?["target"]?.GetValue<string>() == "SharedPlaybook"
                              && e?["label"]?.GetValue<string>() == "curate");

        checks.Add(new("9.2", "Topology includes curate edge from GateActor -> SharedPlaybook", hasCurateEdge, hasCurateEdge ? "curate edge present" : r.Describe()));
    }

    private static async Task RunSuite10BudgetAndMigrationAsync(
        IRuntimeTckAdapter adapter, List<CertificationCheckResult> checks, OrgBundle bundleV1, string tmpDir, CancellationToken ct)
    {
        await RunBudgetAsync(adapter, checks, tmpDir, ct).ConfigureAwait(false);

        // Build v2 spec with evolved actor state schema + declarative `migrate from "1.0.0"` block
        var migSrc = TckSpecV1
            .Replace("version \"1.0.0\"", "version \"2.0.0\"")
            .Replace("settled_amount: Int = 0", "migrated_amount: Int = 0\n      tier_label: Str = \"Standard\"")
            .Replace("settled_amount = bonus", "migrated_amount = bonus")
            .Replace("g.settled_amount >= 0", "g.migrated_amount >= 0")
            .Replace("verify TckProof {",
                "migrate from \"1.0.0\" {\n    actor GateActor {\n      map settled_amount -> migrated_amount\n      init tier_label = \"MigratedV2\"\n    }\n  }\n\n  verify TckProof {");
        var migSpec = AorgParser.Parse(migSrc);
        var migBundle = OrgBundle.Build(migSpec, migSrc, new ProofAttestation("dev_bfs", true, 10, 10, ["NonNegativeSettled"], "TCK"));

        var migBindings = Path.Combine(tmpDir, "migrate.toml");
        File.WriteAllText(migBindings, "[actors]\nbackend = \"in_memory\"\n");

        var rMig = await adapter.InvokeAsync("migrate_test", new JsonObject
        {
            ["v1Bundle"] = ParseBundleObj(bundleV1),
            ["v2Bundle"] = ParseBundleObj(migBundle),
            ["bindingsPath"] = migBindings,
            ["policy"] = "migrate_in_place"
        }, ct);
        int migratedAmt = rMig.Result?["R1"]?["migrated_amount"]?.GetValue<int>() ?? -1;
        string tierLabel = rMig.Result?["R1"]?["tier_label"]?.GetValue<string>() ?? "";
        bool migOk = rMig.Ok && migratedAmt == 600 && tierLabel == "MigratedV2"
            && !rMig.Result!["R1"]!.AsObject().ContainsKey("settled_amount");
        checks.Add(new("10.2", "Zero-downtime migrate_in_place maps renamed fields and initializes new fields",
            migOk, migOk ? $"migrated_amount={migratedAmt}, tier_label={tierLabel}" : rMig.Describe()));

        var rDrain = await adapter.InvokeAsync("migrate_test", new JsonObject
        {
            ["v1Bundle"] = ParseBundleObj(bundleV1),
            ["v2Bundle"] = ParseBundleObj(migBundle),
            ["bindingsPath"] = migBindings,
            ["policy"] = "drain_in_flight"
        }, ct);
        bool drainOk = rDrain.Ok
            && rDrain.Result?["R1"]?["settled_amount"]?.GetValue<int>() == 600
            && !rDrain.Result["R1"]!.AsObject().ContainsKey("migrated_amount")
            && rDrain.Result["R2"]?["migrated_amount"]?.GetValue<int>() == 450
            && !rDrain.Result["R2"]!.AsObject().ContainsKey("settled_amount");
        checks.Add(new("10.3", "Zero-downtime drain_in_flight pins existing keys on v1 while routing new keys to v2",
            drainOk, drainOk ? "oldKey=v1, newKey=v2" : rDrain.Describe()));
    }

    private static async Task RunSuite11ActorFeaturesAsync(
        IRuntimeTckAdapter adapter, List<CertificationCheckResult> checks, string tmpDir, CancellationToken ct)
    {
        var fSpec = AorgParser.Parse(TckActorFeaturesSpec);
        var fBundle = OrgBundle.Build(fSpec, TckActorFeaturesSpec,
            new ProofAttestation("dev_bfs", true, 12, 16, ["NonNegHits"], "TCK"));

        // 11.1 Kernel emits schedule_timer, schedule_reminder, cancel_timer, cancel_reminder outbox intents
        var rOpen = await adapter.InvokeAsync("step_turn", new JsonObject
        {
            ["bundle"] = ParseBundleObj(fBundle),
            ["actorName"] = "WatchActor",
            ["key"] = "TK1",
            ["envelope"] = new JsonObject
            {
                ["envelopeId"] = "env-tck-open",
                ["correlationId"] = "TK1",
                ["sender"] = "Client",
                ["target"] = "WatchActor",
                ["msgType"] = "OpenTicket",
                ["payload"] = new JsonObject { ["ticket_id"] = "TK1" }
            }
        }, ct);
        var openOutbox = rOpen.Result?["outbox"]?.AsArray();
        bool hasSchedTimer = openOutbox?.Any(x => x?["kind"]?.GetValue<string>() == "schedule_timer" && x?["timerName"]?.GetValue<string>() == "fast_tick") ?? false;
        bool hasSchedRem = openOutbox?.Any(x => x?["kind"]?.GetValue<string>() == "schedule_reminder" && x?["reminderName"]?.GetValue<string>() == "sla_rem") ?? false;

        var rClose = await adapter.InvokeAsync("step_turn", new JsonObject
        {
            ["bundle"] = ParseBundleObj(fBundle),
            ["actorName"] = "WatchActor",
            ["key"] = "TK1",
            ["envelope"] = new JsonObject
            {
                ["envelopeId"] = "env-tck-close",
                ["correlationId"] = "TK1",
                ["sender"] = "Client",
                ["target"] = "WatchActor",
                ["msgType"] = "CloseTicket",
                ["payload"] = new JsonObject { ["ticket_id"] = "TK1" }
            }
        }, ct);
        var closeOutbox = rClose.Result?["outbox"]?.AsArray();
        bool hasCancelTimer = closeOutbox?.Any(x => x?["kind"]?.GetValue<string>() == "cancel_timer" && x?["timerName"]?.GetValue<string>() == "fast_tick") ?? false;
        bool hasCancelRem = closeOutbox?.Any(x => x?["kind"]?.GetValue<string>() == "cancel_reminder" && x?["reminderName"]?.GetValue<string>() == "sla_rem") ?? false;
        bool outboxOk = rOpen.Ok && rClose.Ok && hasSchedTimer && hasSchedRem && hasCancelTimer && hasCancelRem;
        checks.Add(new("11.1", "Kernel emits schedule/cancel timer & reminder outbox intents", outboxOk,
            outboxOk ? "schedule_timer, schedule_reminder, cancel_timer, cancel_reminder verified" : $"open={rOpen.Describe()} close={rClose.Describe()}"));

        // 11.2-11.5 End-to-end runtime execution of stateless, reentrant (+RebaseState), timers, and durable reminders across restart
        var actorsDir = Path.Combine(tmpDir, "actor-features-data");
        Directory.CreateDirectory(actorsDir);
        var featBindings = Path.Combine(tmpDir, "actor-features.toml");
        File.WriteAllText(featBindings, $"[actors]\nbackend = \"json_dir\"\npath = \"{actorsDir.Replace("\\", "/")}\"\n");

        var rFeat = await adapter.InvokeAsync("actor_features_test", new JsonObject
        {
            ["bundle"] = ParseBundleObj(fBundle),
            ["bindingsPath"] = featBindings,
            ["fanIn"] = new JsonArray(
                new JsonObject { ["src"] = "A", ["sink"] = "S", ["amount"] = 2 },
                new JsonObject { ["src"] = "B", ["sink"] = "S", ["amount"] = 5 }),
            ["invalidInts"] = new JsonArray((long)int.MinValue - 1, (long)int.MaxValue + 1),
            ["overflow"] = int.MaxValue,
            ["echoPayload"] = new JsonObject
            {
                ["req_id"] = "E1", ["raw_val"] = 40, ["tags"] = new JsonArray("A"), ["text"] = "x\U0001F600"
            }
        }, ct);

        bool statelessOk = rFeat.Ok
            && rFeat.Result?["writtenActors"] is JsonArray writes
            && writes.Any(a => a?.ToString() == "ConcurrentAcc") && !writes.Any(a => a?.ToString() == "StatelessEcho")
            && (rFeat.Result?["statelessOutputVal"]?.GetValue<int>() ?? -1) == 45;
        checks.Add(new("11.2", "Stateless actor executes lock-free without persisting actor state", statelessOk,
            statelessOk ? "output=45, persisted=false" : rFeat.Describe()));

        var orderArr = rFeat.Result?["reentrantCompletionOrder"]?.AsArray()?.Select(x => x?.GetValue<string>()).ToList() ?? [];
        bool reentrantOk = rFeat.Ok
            && orderArr.SequenceEqual(["fast", "slow"])
            && rFeat.Result?["beforeReplay"]?["completed"]?.GetValue<int>() == 2
            && rFeat.Result["afterReplay"]?["completed"]?.GetValue<int>() == 2;
        checks.Add(new("11.3", "Reentrant handler interleaves turns and rebases state + processedEnvelopeIds", reentrantOk,
            reentrantOk ? "order=[fast,slow], completed=2, dedup=preserved" : rFeat.Describe()));

        bool timerOk = rFeat.Ok
            && rFeat.Result?["timerHits"]?.GetValue<int>() == 1
            && (rFeat.Result?["cancelledTimerHits"]?.GetValue<int>() ?? -1) == 0;
        checks.Add(new("11.4", "Ephemeral timer fires on schedule and honors cancel_timer", timerOk,
            timerOk ? $"hits={rFeat.Result?["timerHits"]}, cancelled=0" : rFeat.Describe()));

        bool reminderOk = rFeat.Ok
            && rFeat.Result?["restartedReminderHits"]?.GetValue<int>() == 1
            && (rFeat.Result?["cancelledReminderHits"]?.GetValue<int>() ?? -1) == 0
            && rFeat.Result?["rescheduledReminderHits"]?.GetValue<int>() == 2;
        checks.Add(new("11.5", "Durable reminder survives engine restart, honors cancel_reminder, and re-schedules without dedup collision", reminderOk,
            reminderOk ? $"afterRestart={rFeat.Result?["restartedReminderHits"]}, rescheduled={rFeat.Result?["rescheduledReminderHits"]}, cancelled=0" : rFeat.Describe()));

        // 11.6 System-sender anti-spoofing: non-system sender targeting __timer__ / __reminder__ handler must be denied
        var rSpoof = await adapter.InvokeAsync("step_turn", new JsonObject
        {
            ["bundle"] = ParseBundleObj(fBundle),
            ["actorName"] = "WatchActor",
            ["key"] = "TK1",
            ["envelope"] = new JsonObject
            {
                ["envelopeId"] = "env-spoof-rem",
                ["correlationId"] = "TK1",
                ["sender"] = "Attacker",
                ["target"] = "WatchActor",
                ["msgType"] = OrgStepKernel.ReminderMsgType("sla_rem"),
                ["payload"] = new JsonObject()
            }
        }, ct);
        bool spoofBlocked = rSpoof.Ok && rSpoof.Result?["outcome"]?.GetValue<string>() == "acl_denied";
        checks.Add(new("11.6", "Rejects external spoofing of system __timer__ / __reminder__ handlers", spoofBlocked,
            spoofBlocked ? "acl_denied" : rSpoof.Describe()));

        var call = rFeat.Result?["toolCalls"] is JsonArray { Count: 1 } calls ? calls[0] : null;
        var key = call?["idempotencyKey"]?.GetValue<string>();
        var audit = call?["tool"]?.ToString() == "EchoAudit" && call["op"]?.ToString() == "record" ? call["args"] : null;
        checks.Add(new("11.7", "Stateless irreversible tool uses the canonical execution key",
            rFeat.Ok && key == "TckActorFeaturesOrg:StatelessEcho:__stateless__:env-echo-1:1", !rFeat.Ok ? rFeat.Describe() : $"key={key}"));
        checks.Add(new("11.8", "List membership and subset use declared message values",
            rFeat.Ok && audit?["found"]?.GetValue<bool>() == true && audit?["missing"]?.GetValue<bool>() == false
            && audit?["included"]?.GetValue<bool>() == true, !rFeat.Ok ? rFeat.Describe() : $"audit={audit}"));
        checks.Add(new("11.9", "String length counts UTF-16 code units",
            rFeat.Ok && audit?["units"]?.GetValue<int>() == 3, !rFeat.Ok ? rFeat.Describe() : $"audit={audit}"));

        var result = rFeat.Result;
        static bool BothCredits(JsonNode? state) =>
            state?["hits"]?.GetValue<int>() == 2 && state["total"]?.GetValue<int>() == 7;
        checks.Add(new("11.10", "Two first-time producers both deliver to the same sink key",
            rFeat.Ok && BothCredits(result?["fanInState"]), !rFeat.Ok ? rFeat.Describe() : $"sink={result?["fanInState"]}"));
        checks.Add(new("11.11", "Rejects Int payloads beyond both signed 32-bit limits before mutation",
            rFeat.Ok && result?["rejectedInts"] is JsonArray { Count: 2 } rejected
            && rejected[0]?.GetValue<long>() == (long)int.MinValue - 1 && rejected[1]?.GetValue<long>() == (long)int.MaxValue + 1
            && BothCredits(result["afterInvalid"]),
            !rFeat.Ok ? rFeat.Describe() : $"rejected={result?["rejectedInts"]}, sink={result?["afterInvalid"]}"));
        checks.Add(new("11.12", "Checked Int overflow reports a contract violation and rolls back the turn",
            rFeat.Ok && result?["overflowError"]?.GetValue<string>() == "CONTRACT_VIOLATION"
            && result["overflowCodes"] is JsonArray { Count: 1 } codes && codes[0]?.ToString() == "EVAL_ERROR"
            && BothCredits(result["afterOverflow"]),
            !rFeat.Ok ? rFeat.Describe() : $"error={result?["overflowError"]}, codes={result?["overflowCodes"]}, sink={result?["afterOverflow"]}"));
        checks.Add(new("11.13", "Live reminder fires; ephemeral timer is lost on restart and can be scheduled again",
            rFeat.Ok && result?["reminderHits"]?.GetValue<int>() == 1
            && result["restartedTimerHits"]?.GetValue<int>() == 0 && result["rescheduledTimerHits"]?.GetValue<int>() == 1,
            !rFeat.Ok ? rFeat.Describe() : $"reminder={result?["reminderHits"]}, timerAfterRestart={result?["restartedTimerHits"]}, timerAfterReopen={result?["rescheduledTimerHits"]}"));
        var race = result?["duplicateRace"];
        checks.Add(new("11.14", "Concurrent copies of one reentrant envelope commit and emit only once",
            rFeat.Ok && JsonNode.DeepEquals(race?["order"], new JsonArray("started", "second", "released"))
            && JsonNode.DeepEquals(race?["commits"], new JsonArray(1))
            && race?["state"]?["completed"]?.GetValue<int>() == 1
            && JsonNode.DeepEquals(race["outputs"], new JsonArray(new JsonObject { ["req_id"] = "W2", ["final_val"] = 1 })),
            race?.ToJsonString() ?? rFeat.Describe()));

        var numbers = await adapter.InvokeAsync("step_turn", new JsonObject
        {
            ["bundle"] = ParseBundleObj(fBundle), ["actorName"] = "NumericState", ["key"] = "N",
            ["envelope"] = new JsonObject
            {
                ["envelopeId"] = "number", ["correlationId"] = "N", ["sender"] = "Client",
                ["target"] = "NumericState", ["msgType"] = "Increment",
                ["payload"] = new JsonObject { ["sink"] = "N", ["amount"] = 2000000000 }
            }
        }, ct);
        bool typed = numbers.Ok && numbers.Result?["outcome"]?.ToString() == "committed"
            && numbers.Result["state"]?["fields"]?["ok"]?.GetValue<bool>() == true;
        checks.Add(new("11.15", "Float defaults and assignments use floating-point arithmetic within the same turn",
            typed, typed ? "both sums=4000000000" : numbers.Describe()));
    }

    private const string TckLaneSpec = """
        org TckLaneOrg version "1.0.0"
        msg Ping(id: Id)
        msg Ask(topic: Str)
        role Ops sla 1h timeout expire
        actor Keyed[id: Id] {
          state { n: Int = 0 }
          on p: Ping from Client { n = n + 1 }
        }
        actor Single {
          state { n: Int = 0 }
          on p: Ping from Client { n = n + 1 }
        }
        stateless actor Free {
          on p: Ping from Client { emit Ping(p.id) -> External }
        }
        agent Threaded[topic] {
          model "m" turns 2
          receives Ask
          escalates Ops
          "answer"
        }
        agent Loose {
          model "m" turns 2
          receives Ask
          escalates Ops
          "answer"
        }
        """;

    private const string TckInboxSpec = """
        org TckInboxOrg version "1.0.0"
        msg Ping(id: Id, n: Int)
        msg Pong(id: Id, hits: Int)
        actor Counter[id: Id] {
          state { hits: Int = 0 }
          on p: Ping from Client {
            hits = hits + 1
            emit Pong(p.id, hits) -> External
          }
        }
        stateless actor Echo {
          on p: Ping from Client {
            emit Pong(p.id, p.n) -> External
          }
        }
        """;

    // (target, payload JSON, envelopeId, correlationId); expected lanes come from the reference IngressLane.
    private static readonly (string Target, string Payload, string EnvelopeId, string CorrelationId)[] TckLaneVectors =
    [
        ("Keyed", """{"id":"abc"}""", "e1", "c1"), ("Keyed", """{"id":42}""", "e1", "c1"), ("Keyed", """{"id":123456789012}""", "e1", "c1"),
        ("Keyed", """{"id":-7}""", "e1", "c1"), ("Keyed", """{"id":true}""", "e1", "c1"), ("Keyed", """{"id":false}""", "e1", "c1"),
        ("Keyed", """{"id":1.5}""", "e1", "c1"), ("Keyed", """{"id":1.0}""", "e1", "c1"), ("Keyed", """{"id":1e20}""", "e1", "c1"),
        ("Keyed", """{"id":1e-7}""", "e1", "c1"), ("Keyed", """{"id":0.1}""", "e1", "c1"), ("Keyed", """{"id":-0.0}""", "e1", "c1"),
        ("Keyed", """{"id":1e16}""", "e1", "c1"), ("Keyed", """{"id":1e17}""", "e1", "c1"), ("Keyed", """{"id":123456789.125}""", "e1", "c1"),
        ("Keyed", """{"id":null}""", "e1", "c1"), ("Keyed", """{}""", "e1", "c1"), ("Keyed", """{"id":""}""", "e1", "c1"),
        ("Keyed", """{"id":"a;3:b"}""", "e1", "c1"), ("Keyed", """{"id":"\u00e9\u6771\ud83d\ude00"}""", "e1", "c1"),
        ("Keyed", """{"id":["a","b"]}""", "e1", "c1"), ("Single", """{"id":"x"}""", "e1", "c1"), ("Free", """{"id":"x"}""", "env-1", "c1"),
        ("Threaded", """{"topic":"T1"}""", "e1", "c-1"), ("Threaded", """{}""", "e1", "c-1"), ("Threaded", """{"topic":"  "}""", "e1", "c-1"),
        ("Threaded", """{"topic":7}""", "e1", "c-1"), ("Loose", """{"topic":"T1"}""", "env-2", "c-1"),
    ];

    private const string TckInboxEntry = """
        {"schema":"autoorg.ingress.v1","scope":"Tck\u00e9Org","envelope":{"envelopeId":"ing_tck","correlationId":"corr-<&>","sender":"Client","target":"Counter","msgType":"Ping","payload":{"id":"K \"q\" \\ \u6771\u4eac \ud83d\ude00 +`'","n":3,"big":123456789012,"price":2.5,"rounded":3.0,"tiny":1e-7,"huge":1e20,"flag":true,"none":null,"tags":["a",1.0,{"k":0.5}],"meta":{"source":"web"}}},"lane":{"key":"5:actor;7:Counter;1:K","seq":17},"admission":{"admittedAtUtc":"2026-12-14T10:00:00.123Z","ingressPod":"pod-a","bodySha256":"00","lawSha256":"11","contractSha256":"22","generation":3,"traceparent":null,"authenticated":"hmac","responseMode":"async"},"receiptIdSha256":"33","status":"dead","attempts":8,"nextAttemptAtUtc":"2026-12-14T10:00:05.5Z","outcome":"internal_error","lastError":"boom\n<x>","executedPod":null,"outputsComplete":false,"handedOffAtUtc":null,"completedAtUtc":"2026-12-14T10:00:06.789Z","expiresAtUtc":"2026-12-21T10:00:06.789Z"}
        """;

    /// <summary>`InboxEntryCodec.Serialize(Parse(TckInboxEntry))`: the canonical `autoorg.ingress.v1` bytes every runtime must write (only JSON-required escapes, `UnsafeRelaxedJsonEscaping`).</summary>
    private const string TckInboxEntryCanonical = """
        {"schema":"autoorg.ingress.v1","scope":"TckéOrg","envelope":{"envelopeId":"ing_tck","correlationId":"corr-<&>","sender":"Client","target":"Counter","msgType":"Ping","payload":{"id":"K \"q\" \\ 東京 \uD83D\uDE00 +`'","n":3,"big":123456789012,"price":2.5,"rounded":3.0,"tiny":1E-07,"huge":1E+20,"flag":true,"none":null,"tags":["a",1.0,{"k":0.5}],"meta":{"source":"web"}}},"lane":{"key":"5:actor;7:Counter;1:K","seq":17},"admission":{"admittedAtUtc":"2026-12-14T10:00:00.123Z","ingressPod":"pod-a","bodySha256":"00","lawSha256":"11","contractSha256":"22","generation":3,"traceparent":null,"authenticated":"hmac","responseMode":"async"},"receiptIdSha256":"33","status":"dead","attempts":8,"nextAttemptAtUtc":"2026-12-14T10:00:05.500Z","outcome":"internal_error","lastError":"boom\n<x>","executedPod":null,"outputsComplete":false,"handedOffAtUtc":null,"completedAtUtc":"2026-12-14T10:00:06.789Z","expiresAtUtc":"2026-12-21T10:00:06.789Z"}
        """;

    private static string Sha256Hex(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static async Task RunSuite12IngressInboxAsync(
        IRuntimeTckAdapter adapter, List<CertificationCheckResult> checks, string tmpDir, CancellationToken ct)
    {
        // 12.1-12.2 Lane function against the reference IngressLane on the same bundle.
        var laneSpec = AorgParser.Parse(TckLaneSpec);
        var laneBundle = ParseBundleObj(OrgBundle.Build(laneSpec, TckLaneSpec, new ProofAttestation("dev_bfs", true, 1, 1, [], "TCK")));
        var mismatches = new List<string>();
        foreach (var (target, payloadJson, envelopeId, correlationId) in TckLaneVectors)
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var payload = doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone(), StringComparer.Ordinal);
            var expected = IngressLane.For(laneSpec, target, payload, envelopeId, correlationId);
            var r = await adapter.InvokeAsync("ingress_lane", new JsonObject
            {
                ["bundle"] = laneBundle.DeepClone(),
                ["target"] = target,
                ["payload"] = JsonNode.Parse(payloadJson),
                ["envelopeId"] = envelopeId,
                ["correlationId"] = correlationId
            }, ct).ConfigureAwait(false);
            var actual = r.Result?["lane"]?.GetValue<string>();
            if (!r.Ok || actual != expected)
                mismatches.Add($"{target} {payloadJson}: expected {expected}, got {(r.Ok ? actual : r.Describe())}");
        }
        checks.Add(new("12.1", "Lane function matches the reference lanes (keyed, singleton, free, thread_by, canonical keys)", mismatches.Count == 0,
            mismatches.Count == 0 ? $"{TckLaneVectors.Length} vectors matched" : string.Join("; ", mismatches)));

        var wrongTargets = new List<string>();
        foreach (var target in new[] { "Nope", "External" })
        {
            var r = await adapter.InvokeAsync("ingress_lane", new JsonObject
            {
                ["bundle"] = laneBundle.DeepClone(), ["target"] = target, ["payload"] = new JsonObject(), ["envelopeId"] = "e1", ["correlationId"] = "c1"
            }, ct).ConfigureAwait(false);
            if (!r.Rejected("UNKNOWN_TARGET")) wrongTargets.Add($"{target}: {r.Describe()}");
        }
        checks.Add(new("12.2", "Lane function rejects undeclared targets and the External channel", wrongTargets.Count == 0,
            wrongTargets.Count == 0 ? "UNKNOWN_TARGET for both" : $"Expected UNKNOWN_TARGET, got {string.Join("; ", wrongTargets)}"));

        // 12.3 Canonical autoorg.ingress.v1 bytes; an unknown schema version is an error.
        var codec = await adapter.InvokeAsync("inbox_codec", new JsonObject { ["entry"] = JsonNode.Parse(TckInboxEntry) }, ct).ConfigureAwait(false);
        var serialized = codec.Result?["serialized"]?.GetValue<string>();
        var future = await adapter.InvokeAsync("inbox_codec", new JsonObject
        {
            ["entry"] = JsonNode.Parse(TckInboxEntry.Replace("autoorg.ingress.v1", "autoorg.ingress.v2", StringComparison.Ordinal))
        }, ct).ConfigureAwait(false);
        var codecOk = codec.Ok && serialized == TckInboxEntryCanonical.Trim() && future.Rejected("UNKNOWN_INBOX_SCHEMA");
        checks.Add(new("12.3", "Entry codec writes byte-identical autoorg.ingress.v1 JSON and rejects unknown schemas", codecOk,
            codecOk ? "canonical bytes matched; v2 rejected" : $"Expected canonical v1 and UNKNOWN_INBOX_SCHEMA for v2, got {codec.Describe()} and {future.Describe()}"));

        // 12.4 Receipt ids: rcpt_ + 128 bits of HMAC-SHA256(scope secret, LP("autoorg.inbox_receipt.v1", scope, envelopeId)).
        var secret = Enumerable.Range(1, 32).Select(i => (byte)(i * 7)).ToArray();
        var mac = HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(IngressLane.EncodeLengthPrefixed("autoorg.inbox_receipt.v1", "Tck\u00e9Org", "env-\u6771")));
        var expectedReceipt = "rcpt_" + Convert.ToHexString(mac.AsSpan(0, 16)).ToLowerInvariant();
        var receipt = await adapter.InvokeAsync("inbox_receipt_id", new JsonObject
        {
            ["secretBase64"] = Convert.ToBase64String(secret), ["scope"] = "Tck\u00e9Org", ["envelopeId"] = "env-\u6771"
        }, ct).ConfigureAwait(false);
        var receiptOk = receipt.Ok && receipt.Result?["receiptId"]?.GetValue<string>() == expectedReceipt
            && receipt.Result?["receiptIdSha256"]?.GetValue<string>() == Sha256Hex(expectedReceipt);
        checks.Add(new("12.4", "Receipt ids derive from the per-scope secret exactly like the reference", receiptOk,
            receiptOk ? expectedReceipt : $"expected {expectedReceipt}, got {receipt.Describe()}"));

        // 12.5-12.7 Admission, leased FIFO dispatch, and receipts on the runtime's own engine and in-memory inbox.
        var inboxSpec = AorgParser.Parse(TckInboxSpec);
        var inboxBundle = ParseBundleObj(OrgBundle.Build(inboxSpec, TckInboxSpec, new ProofAttestation("dev_bfs", true, 1, 1, [], "TCK")));
        var bindings = Path.Combine(tmpDir, "ingress-inbox.toml");
        File.WriteAllText(bindings, "[ingress]\ninbox = \"on\"\nmax_lane_depth = 2\n");
        var session = $"tck-inbox-{Guid.NewGuid():N}";

        async Task<JsonObject> Admit(string envelopeId, string key, string body = "b", string target = "Counter")
        {
            var r = await adapter.InvokeAsync("inbox_admit", new JsonObject
            {
                ["session"] = session,
                ["bundle"] = inboxBundle.DeepClone(),
                ["bindingsPath"] = bindings,
                ["envelope"] = new JsonObject
                {
                    ["envelopeId"] = envelopeId, ["correlationId"] = $"c-{envelopeId}", ["sender"] = "Client", ["target"] = target,
                    ["msgType"] = "Ping", ["payload"] = new JsonObject { ["id"] = key, ["n"] = 7 }
                },
                ["bodySha256"] = Sha256Hex(body)
            }, ct).ConfigureAwait(false);
            return r.Ok ? r.Result ?? [] : new JsonObject { ["error"] = r.Describe() };
        }
        static string? S(JsonNode? n, string name) => n?[name]?.ToJsonString().Trim('"');

        var k1 = await Admit("K-1", "K");
        var k2 = await Admit("K-2", "K");
        var l1 = await Admit("L-1", "L");
        var dup = await Admit("K-1", "K");
        var conflict = await Admit("K-1", "K", body: "other");
        var full = await Admit("K-3", "K");
        var e1 = await Admit("E-1", "x", target: "Echo");
        var admitOk = S(k1, "decision") == "admitted" && S(k1, "lanePosition") == "0" && S(k2, "lanePosition") == "1"
            && S(l1, "lanePosition") == "0" && S(k1, "laneKey") == "5:actor;7:Counter;1:K"
            && S(dup, "decision") == "duplicate" && S(dup, "receiptId") == S(k1, "receiptId") && S(k1, "receiptId")?.StartsWith("rcpt_", StringComparison.Ordinal) == true
            && S(conflict, "decision") == "conflict" && S(conflict, "statusCode") == "409"
            && S(full, "decision") == "lane_full" && S(full, "statusCode") == "429" && int.TryParse(S(full, "retryAfter"), out var retry) && retry >= 1
            && S(e1, "decision") == "admitted" && S(e1, "laneKey") == "4:free;3:E-1";
        checks.Add(new("12.5", "Admission dedups by envelope id and body hash, keeps exact lane positions, and answers 409/429", admitOk,
            $"k1={k1.ToJsonString()} k2={k2.ToJsonString()} l1={l1.ToJsonString()} dup={dup.ToJsonString()} conflict={conflict.ToJsonString()} full={full.ToJsonString()} e1={e1.ToJsonString()}"));

        var drain = await adapter.InvokeAsync("inbox_drain_step", new JsonObject
        {
            ["session"] = session, ["envelopeIds"] = new JsonArray("K-1", "K-2", "L-1", "E-1"), ["timeoutMs"] = 15000
        }, ct).ConfigureAwait(false);
        var drained = drain.Result?["entries"]?.AsArray().ToDictionary(e => S(e, "envelopeId") ?? "", e => e, StringComparer.Ordinal)
            ?? new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        async Task<JsonObject> Status(string? receiptId)
        {
            var r = await adapter.InvokeAsync("inbox_status", new JsonObject { ["session"] = session, ["receiptId"] = receiptId }, ct).ConfigureAwait(false);
            return r.Ok ? r.Result ?? [] : new JsonObject { ["error"] = r.Describe() };
        }
        string? Hits(JsonObject status) => status["externalOutputs"] is JsonArray { Count: 1 } outs ? S(outs[0]?["payload"], "hits") : null;
        var s1 = await Status(S(k1, "receiptId"));
        var s2 = await Status(S(k2, "receiptId"));
        var sl = await Status(S(l1, "receiptId"));
        var drainOk = drain.Ok && drained.Count == 4
            && drained.Values.All(e => S(e, "status") == "completed")
            && new[] { "K-1", "K-2", "L-1" }.All(k => drained.TryGetValue(k, out var e) && S(e, "outcome") == "committed")
            && drained.TryGetValue("E-1", out var echo) && S(echo, "outcome") == "stateless_completed"
            && (Hits(s1), Hits(s2), Hits(sl)) == ("1", "2", "1");
        checks.Add(new("12.6", "Dispatcher drains lanes FIFO and exactly once, with the shared outcome vocabulary", drainOk,
            $"entries={drain.Result?["entries"]?.ToJsonString() ?? drain.ErrorMessage} hits=({Hits(s1)},{Hits(s2)},{Hits(sl)})"));

        var replay = await Admit("K-1", "K");
        var again = await Status(S(k1, "receiptId"));
        var unknown = await Status("rcpt_00000000000000000000000000000000");
        var statusOk = S(s1, "found") == "true" && S(s1, "status") == "completed" && S(s1, "outcome") == "committed"
            && S(s1, "outputsComplete") == "true" && S(s1, "envelopeId") == "K-1" && S(s1, "lanePosition") is null
            && S(replay, "decision") == "duplicate" && S(replay, "status") == "completed" && Hits(again) == "1"
            && S(unknown, "found") == "false";
        checks.Add(new("12.7", "Receipts report terminal status and outputs; replays after completion stay deduplicated", statusOk,
            $"status={s1.ToJsonString()} replay={replay.ToJsonString()} unknown={unknown.ToJsonString()}"));
    }

    private const string TckInternalDeliverySpec = """
        org TckInternalDelivery version "1.0.0"
        memory AuditLog : log Internal
        group Ops { AuditLog: read | append }
        msg Start(id: Id, n: Int)
        msg Hop(id: Id, n: Int)
        msg Done(id: Id, count: Int)
        msg Relay(id: Id)
        msg Review(id: Id)
        msg Again(id: Id)
        role Owner sla 1h timeout expire
        task Approve() { prompt "Again?" response { approved: Bool } authorizes when approved }
        actor Front[id: Id] {
          state { rounds: Int = 0 }
          on r: Relay from Client { emit Relay(r.id) -> Relayer }
          on r: Review from Client { emit Review(r.id) -> Relayer }
          on a: Again from Relayer {
            rounds = rounds + 1
            if rounds < 4 { emit Review(id) -> Relayer }
          }
        }
        stateless actor Relayer {
          memory Ops
          on r: Relay from Front {
            append AuditLog("relayed")
            emit Relay(r.id) -> Receiver
          }
          on r: Review from Front { assign Approve() -> {Owner} on_hash r.id }
          on a: Approve from Owner { emit Again("A") -> Front }
        }
        actor Sender[id: Id] {
          memory Ops
          state { sent: Int = 0 }
          on s: Start from Client {
            sent = sent + 1
            append AuditLog("sent")
            emit Hop(s.id, s.n) -> Receiver
          }
        }
        actor Receiver[id: Id] {
          state { hits: Int = 0 }
          on h: Hop from Sender {
            hits = hits + 1
            emit Done(h.id, hits) -> External
          }
          on r: Relay from Relayer { hits = hits + 1 }
        }
        actor Ping[id: Id] {
          state { hits: Int = 0 }
          on s: Start from Client {
            hits = hits + 1
            emit Hop(s.id, hits) -> Pong
          }
          on h: Hop from Pong {
            hits = hits + 1
            emit Hop(h.id, hits) -> Pong
          }
        }
        actor Pong[id: Id] {
          state { hits: Int = 0 }
          on h: Hop from Ping {
            hits = hits + 1
            emit Hop(h.id, hits) -> Ping
          }
        }
        verify V {
          bounds { Id: {"A"} max_mailboxes: 4 max_agent_steps: 0 }
          input Client : Start -> Sender
          invariant NonNeg: forall r in Receiver: r.hits >= 0
        }
        """;

    /// <summary>One batch containing two charges or a single external output.</summary>
    internal const string TckFailedDeliverySpec = """
        org TckFailedDelivery version "1.0.0"
        msg Start(id: Id, n: Int)
        msg Paid(id: Id, n: Int)
        irreversible tool Ledger { charge(id: Id, n: Int) -> Str }
        actor Payer[id: Id] {
          state { paid: Int = 0 }
          on s: Start from Client {
            paid = paid + 1
            if s.n == 0 {
              emit Paid(s.id, paid) -> External
            } else {
              call Ledger.charge(s.id, s.n)
              call Ledger.charge(s.id, s.n + 1)
            }
          }
        }
        verify V {
          bounds { Id: {"A"} max_mailboxes: 4 max_agent_steps: 0 }
          input Client : Start -> Payer
          invariant NonNeg: forall p in Payer: p.paid >= 0
        }
        """;

    private sealed record FailedDeliveries(FailedDeliveryStep[] Steps, DeliveryEvent[] Warnings);
    private sealed record DeliveryEvent(string CorrelationId, string EventKind, string Detail);
    private sealed record ChargeCall(int N, string? IdempotencyKey, double? ElapsedSec);
    private sealed record FailedDeliveryStep(
        ChargeCall[] ToolCalls, string? BatchId, bool Dead, int Attempts, int DeliveredThrough, double? NextInSec, string? Change,
        string[]? PendingBatchIds);

    private static async Task RunSuite13InternalDeliveryAsync(
        IRuntimeTckAdapter adapter, List<CertificationCheckResult> checks, string tmpDir, CancellationToken ct)
    {
        var spec = AorgParser.Parse(TckInternalDeliverySpec);
        var bundleObj = ParseBundleObj(OrgBundle.Build(spec, TckInternalDeliverySpec, new ProofAttestation("dev_bfs", true, 1, 1, [], "TCK")));

        // 13.1 [delivery] bindings validation (valid + invalid).
        var validToml = Path.Combine(tmpDir, "delivery-valid.toml");
        File.WriteAllText(validToml, """
            [delivery]
            receiver_wait_ms = 25
            max_waiters_per_key = 4
            max_hops = 5
            internal_concurrency = 16
            retry_concurrency = 8
            retry_backoff_ms = [10, 200]
            failure_backoff_sec = [1, 60]
            failure_window_hours = 12
            failure_max_attempts = 4

            [delivery.targets.Receiver]
            max_concurrency = 2
            """);
        var badToml = Path.Combine(tmpDir, "delivery-invalid.toml");
        File.WriteAllText(badToml, """
            [delivery]
            receiver_wait_ms = -5
            """);
        var unknownKeyToml = Path.Combine(tmpDir, "delivery-unknown.toml");
        File.WriteAllText(unknownKeyToml, """
            [delivery]
            bogus_option = 1
            """);
        var rValid = await adapter.InvokeAsync("validate_bindings", new JsonObject { ["bundle"] = bundleObj.DeepClone(), ["bindingsPath"] = validToml }, ct).ConfigureAwait(false);
        var rBad = await adapter.InvokeAsync("validate_bindings", new JsonObject { ["bundle"] = bundleObj.DeepClone(), ["bindingsPath"] = badToml }, ct).ConfigureAwait(false);
        var rUnk = await adapter.InvokeAsync("validate_bindings", new JsonObject { ["bundle"] = bundleObj.DeepClone(), ["bindingsPath"] = unknownKeyToml }, ct).ConfigureAwait(false);
        var errors = new List<string>();
        if (!rValid.Ok || rValid.Result?["valid"]?.GetValue<bool>() != true) errors.Add($"Expected valid, got {rValid.Describe()}");
        if (!rBad.Rejected("DELIVERY_RECEIVER_WAIT")) errors.Add($"Expected DELIVERY_RECEIVER_WAIT, got {rBad.Describe()}");
        if (!rUnk.Rejected("UNKNOWN_DELIVERY_KEY")) errors.Add($"Expected UNKNOWN_DELIVERY_KEY, got {rUnk.Describe()}");
        foreach (var (line, code) in new[]
        {
            ("failure_backoff_sec = [60, 1]", "DELIVERY_BACKOFF"),
            ("failure_window_hours = -1", "DELIVERY_WINDOW"),
            ("failure_max_attempts = 0", "DELIVERY_ATTEMPTS")
        })
        {
            var failureToml = Path.Combine(tmpDir, "delivery-failure.toml");
            File.WriteAllText(failureToml, $"[delivery]\n{line}\n");
            var response = await adapter.InvokeAsync("validate_bindings",
                new JsonObject { ["bundle"] = bundleObj.DeepClone(), ["bindingsPath"] = failureToml }, ct).ConfigureAwait(false);
            if (!response.Rejected(code)) errors.Add($"Expected {code}, got {response.Describe()}");
        }
        checks.Add(new("13.1", "[delivery] and [delivery.targets.<Target>] bindings parse and reject invalid values", errors.Count == 0,
            errors.Count == 0 ? "valid settings accepted; five expected refusals" : string.Join("; ", errors)));

        // 13.2 Lease-fenced delivered_through cursor persistence.
        var rCursor = await adapter.InvokeAsync("internal_delivery_test", new JsonObject
        {
            ["scenario"] = "fenced_cursor",
            ["bundle"] = bundleObj.DeepClone(),
        }, ct).ConfigureAwait(false);
        var cursorOk = rCursor.Ok
            && rCursor.Result?["initialBatch"] is JsonObject initial && !initial.ContainsKey("delivered_through")
            && initial["batch_id"]?.GetValue<string>() is { Length: > 0 } batchId
            && rCursor.Result?["fencedWriteAccepted"]?.GetValue<bool>() == true
            && rCursor.Result?["staleWriteAccepted"]?.GetValue<bool>() == false
            && rCursor.Result?["persistedBatch"]?["batch_id"]?.GetValue<string>() == batchId
            && rCursor.Result?["persistedBatch"]?["delivered_through"]?.GetValue<int>() == 1;
        checks.Add(new("13.2", "actor-v1 delivered_through is omitted when 0 and requires a live lease fence to advance", cursorOk,
            rCursor.Describe()));

        // 13.3 Checkpoint-then-defer resumes at delivered_through without re-appending Memory.AppendDirect.
        var rDefer = await adapter.InvokeAsync("internal_delivery_test", new JsonObject
        {
            ["scenario"] = "checkpoint_defer_memory_once",
            ["bundle"] = bundleObj.DeepClone(),
        }, ct).ConfigureAwait(false);
        var deferOk = rDefer.Ok
            && rDefer.Result?["deferredCount"]?.GetValue<long>() >= 1
            && rDefer.Result?["cursorWhileBusy"]?.GetValue<int>() == 1
            && rDefer.Result?["memoryAppends"]?.AsArray() is [var sent] && sent?.GetValue<string>() == "sent"
            && rDefer.Result?["receiverHits"]?.GetValue<int>() == 1
            && rDefer.Result?["pendingBatchIds"]?.AsArray().Count == 0;
        checks.Add(new("13.3", "Checkpointed deferral resumes at delivered_through without re-appending Memory.AppendDirect", deferOk,
            rDefer.Describe()));

        // 13.4 max_hops cycle breaker stops Ping <-> Pong cleanly.
        var rHops = await adapter.InvokeAsync("internal_delivery_test", new JsonObject
        {
            ["scenario"] = "max_hops_cycle",
            ["bundle"] = bundleObj.DeepClone(),
        }, ct).ConfigureAwait(false);
        var hopsOk = rHops.Ok
            && rHops.Result?["events"]?.AsArray().Count(e => e?["eventKind"]?.GetValue<string>() == "DELIVERY_MAX_HOPS_EXCEEDED"
                && e["correlationId"]?.GetValue<string>() == "c-hops"
                && e["detail"]?.GetValue<string>().Contains("Hop -> Ping at hop 4", StringComparison.Ordinal) == true) == 1
            && rHops.Result?["pingHits"]?.GetValue<int>() == 2
            && rHops.Result?["pongHits"]?.GetValue<int>() == 2
            && rHops.Result?["pendingBatchIds"]?.AsArray().Count == 0;
        checks.Add(new("13.4", "[delivery].max_hops breaks cyclic emit graphs cleanly and acknowledges all batches", hopsOk,
            rHops.Describe()));

        // 13.5 Contended 2-cycle under bounded per-target max_concurrency=1 and receiver_wait_ms=20 completes without deadlock.
        var rCycle = await adapter.InvokeAsync("internal_delivery_test", new JsonObject
        {
            ["scenario"] = "contended_cycle_no_deadlock",
            ["bundle"] = bundleObj.DeepClone(),
        }, ct).ConfigureAwait(false);
        var cycleOk = rCycle.Ok
            && rCycle.Result?["pingHits"]?.GetValue<int>() == 18
            && rCycle.Result?["pongHits"]?.GetValue<int>() == 12
            && rCycle.Result?["pendingBatchIds"]?.AsArray().Count == 0;
        checks.Add(new("13.5", "Bounded per-target max_concurrency + receiver_wait_ms drains contended 2-cycle without deadlock", cycleOk,
            rCycle.Describe()));

        // 13.6 A stateless turn has no stored cursor, so deferring its emit would run the turn's side effects again.
        var rStateless = await adapter.InvokeAsync("internal_delivery_test", new JsonObject
        {
            ["scenario"] = "stateless_busy_receiver",
            ["bundle"] = bundleObj.DeepClone(),
        }, ct).ConfigureAwait(false);
        var statelessOk = rStateless.Ok
            && rStateless.Result?["deferredCount"]?.GetValue<long>() == 0
            && rStateless.Result?["memoryAppends"]?.AsArray() is [var relay] && relay?.GetValue<string>() == "relayed"
            && rStateless.Result?["receiverHits"]?.GetValue<int>() == 1
            && rStateless.Result?["pendingBatchIds"]?.AsArray().Count == 0;
        checks.Add(new("13.6", "A stateless actor's emit waits for a busy receiver instead of running the stateless turn again", statelessOk,
            rStateless.Describe()));

        // 13.7 Each of the four rounds takes two hops, so all of them fit in max_hops = 2 only if every answer starts at 0.
        var rAnswer = await adapter.InvokeAsync("internal_delivery_test", new JsonObject
        {
            ["scenario"] = "hops_after_role_answer",
            ["bundle"] = bundleObj.DeepClone(),
        }, ct).ConfigureAwait(false);
        var answerOk = rAnswer.Ok
            && rAnswer.Result?["events"]?.AsArray() is { Count: > 0 } answerEvents
            && answerEvents.All(e => e?["eventKind"]?.GetValue<string>() != "DELIVERY_MAX_HOPS_EXCEEDED")
            && rAnswer.Result?["rounds"]?.GetValue<int>() == 4
            && rAnswer.Result?["pendingBatchIds"]?.AsArray().Count == 0;
        checks.Add(new("13.7", "A role's answer starts a new count of hops for [delivery].max_hops", answerOk,
            rAnswer.Describe()));

        // 13.8 The limit applies before the stateless turn starts, so its sender can defer without repeating anything.
        var rLimit = await adapter.InvokeAsync("internal_delivery_test", new JsonObject
        {
            ["scenario"] = "busy_stateless_actor",
            ["bundle"] = bundleObj.DeepClone(),
        }, ct).ConfigureAwait(false);
        var limitOk = rLimit.Ok
            && rLimit.Result?["deferredCount"]?.GetValue<long>() >= 1
            && rLimit.Result?["memoryAppendsWhileBusy"]?.AsArray().Count == 0
            && rLimit.Result?["memoryAppends"]?.AsArray() is [var released] && released?.GetValue<string>() == "relayed"
            && rLimit.Result?["receiverHits"]?.GetValue<int>() == 1
            && rLimit.Result?["pendingBatchIds"]?.AsArray().Count == 0;
        checks.Add(new("13.8", "A stateless actor at its max_concurrency defers a stored message before its turn starts", limitOk,
            rLimit.Describe()));

        // 13.9 to 13.14 Failed deliveries. The tool answers with these statuses: 0 refuses the connection, -1 is an unknown error.
        // The turn pays twice, so a call that succeeds is followed by the second one with its own key.
        const double hour = 3600;
        var payerBundle = ParseBundleObj(OrgBundle.Build(AorgParser.Parse(TckFailedDeliverySpec), TckFailedDeliverySpec,
            new ProofAttestation("dev_bfs", true, 1, 1, [], "TCK")));
        async Task<(FailedDeliveries? Run, string Detail)> FailAsync(int[] answers, params JsonObject[] steps)
        {
            var response = await adapter.InvokeAsync("internal_delivery_test", new JsonObject
            {
                ["scenario"] = "failed_deliveries",
                ["bundle"] = payerBundle.DeepClone(),
                ["answers"] = new JsonArray([.. answers.Select(a => (JsonNode)a)]),
                ["steps"] = new JsonArray([.. steps])
            }, ct).ConfigureAwait(false);
            if (!response.Ok || response.Result is null) return (null, response.Describe());
            var run = response.Result.Deserialize<FailedDeliveries>(JsonSerializerOptions.Web);
            if (run is not { Steps: [{ ToolCalls.Length: 1, BatchId: { Length: > 0 } }, ..], Warnings: not null }
                || run.Steps.Any(s => s?.ToolCalls is null || (s.BatchId is not null && s.BatchId != run.Steps[0].BatchId)))
                return (null, $"Missing or inconsistent toolCalls: {response.Result.ToJsonString()}");

            // Each effect must keep its own key, including over restarts and operator requeues.
            var keys = new Dictionary<int, string>();
            int effect = 1;
            var calls = run.Steps.SelectMany(s => s.ToolCalls).ToArray();
            for (var i = 0; i < calls.Length; i++)
            {
                var call = calls[i];
                if (call is null || call.N != effect || effect > 2 || string.IsNullOrWhiteSpace(call.IdempotencyKey)
                    || call.ElapsedSec is not >= 0 || (i == 0 ? call.ElapsedSec != 0 : call.ElapsedSec < calls[i - 1].ElapsedSec)
                    || (keys.TryGetValue(effect, out var key) ? key != call.IdempotencyKey : keys.ContainsValue(call.IdempotencyKey)))
                    return (null, $"Unexpected toolCalls[{i}] for charge {effect}: {call}; prior keys: {string.Join(", ", keys.Values)}");
                keys[effect] = call.IdempotencyKey;
                if (answers[Math.Min(i, answers.Length - 1)] == 200) effect++;
            }
            var details = run.Steps.Select(s => $"calls={s.ToolCalls.Length} batch={s.BatchId} dead={s.Dead} attempts={s.Attempts} delivered={s.DeliveredThrough} next={s.NextInSec} change={s.Change}");
            return (run, $"{string.Join("; ", details)}, warnings={run.Warnings.Length}, keys={string.Join(", ", keys.Values)}");
        }
        static JsonObject After(double seconds, bool restart = false, string? operation = null, int recoveries = 1, double every = 0)
            => new() { ["advanceSec"] = seconds, ["restart"] = restart, ["operator"] = operation, ["recoveries"] = recoveries, ["everySec"] = every };
        static bool Waits(FailedDeliveryStep step, int calls, double longest)
            => step.ToolCalls.Length == calls && step is { BatchId: not null, Dead: false } && step.NextInSec is { } next && next <= longest + 0.01 && next >= longest * 0.8 - 0.01;

        var (waiting, waitingDetail) = await FailAsync([503, 0, 429, 200],
            After(0.5), After(0.6), After(0.5, restart: true), After(1.6), After(4.1)).ConfigureAwait(false);
        checks.Add(new("13.9", "A failed delivery waits for its stored next attempt, also after a restart, and the waits double",
            waiting is { Steps: [var w0, { ToolCalls.Length: 0 }, var w2, { ToolCalls.Length: 0 }, var w4, { ToolCalls.Length: 2, BatchId: null }] }
                && Waits(w0, 1, 1) && Waits(w2, 1, 2) && Waits(w4, 1, 4), waitingDetail));

        var (refused, refusedDetail) = await FailAsync([422, 200], After(hour)).ConfigureAwait(false);
        var (unknown, unknownDetail) = await FailAsync([-1], After(0, recoveries: 10, every: 301)).ConfigureAwait(false);
        var (denied, deniedDetail) = await FailAsync([403], After(0, recoveries: 10, every: 301)).ConfigureAwait(false);
        checks.Add(new("13.10", "A refused request is not repeated, and an unknown error or a refused credential 8 times at most",
            refused is { Steps: [_, { ToolCalls.Length: 0, Dead: true }] } && unknown is { Steps: [_, { ToolCalls.Length: 7, Dead: true }] }
                && denied is { Steps: [_, { ToolCalls.Length: 7, Dead: true }] }, $"{refusedDetail} {unknownDetail} {deniedDetail}"));

        var (outage, outageDetail) = await FailAsync([.. Enumerable.Repeat(503, 60), 404, 200],
            After(0, recoveries: 5, every: 9), After(301, recoveries: 60, every: 301)).ConfigureAwait(false);
        checks.Add(new("13.11", "An outage of hours ends in one delivery with the same idempotency key, after an early warning",
            outage is { Warnings.Length: 5, Steps: [_, { BatchId: not null, ToolCalls.Length: 4 }, { ToolCalls.Length: 58, BatchId: null }] }
                && new[] { 5, 17, 29, 41, 53 }.All(attempt => outage.Warnings.Any(w =>
                    w is { EventKind: "OUTBOX_BATCH_RETRYING", CorrelationId: "c-fail" }
                    && w.Detail?.Contains($"attempts={attempt},", StringComparison.Ordinal) == true)),
            outageDetail));

        var (window, windowDetail) = await FailAsync([.. Enumerable.Repeat(503, 400)],
            After(301, recoveries: 300, every: 301), After(0, operation: "requeue"), After(0, operation: "requeue_confirmed")).ConfigureAwait(false);
        var (down, downDetail) = await FailAsync([0, 200],
            After(23 * hour + 1, restart: true), After(0, operation: "requeue"), After(0, operation: "requeue_confirmed")).ConfigureAwait(false);
        // Poll every 301s (beyond maximum backoff). Poll 275 is 25s before the 23h deadline;
        // even the shortest jittered wait would cross it. Only confirmation at poll 300 can resume.
        checks.Add(new("13.12", "After the retry window, also when the host was down, only a confirmed requeue sends the call again",
            window is { Steps: [_, { Dead: true, ToolCalls.Length: 275 } expired, { ToolCalls.Length: 0, Change: "needs_confirmation", Dead: true },
                { ToolCalls: [{ ElapsedSec: 300 * 301 }], Change: "done", Dead: false, BatchId: not null }] }
                && expired.ToolCalls.Select((call, i) => call.ElapsedSec == (i + 1) * 301).All(matches => matches)
                && down is { Steps: [_, { ToolCalls.Length: 0, Dead: true }, { ToolCalls.Length: 0, Change: "needs_confirmation", Dead: true },
                    { ToolCalls.Length: 2, Change: "done", BatchId: null } resumed] }
                && resumed.ToolCalls.All(call => call.ElapsedSec == 23 * hour + 1),
            $"{windowDetail} {downDetail}"));

        var (progress, progressDetail) = await FailAsync([503, 503, 503, 200, 503],
            After(0, recoveries: 3, every: 9), After(9)).ConfigureAwait(false);
        checks.Add(new("13.13", "The attempts and the retry window belong to one effect and start again for the next",
            progress is { Steps: [_, { ToolCalls.Length: 2, Attempts: 3, DeliveredThrough: 0 }, { Attempts: 1, DeliveredThrough: 1 } next2] }
                && Waits(next2, 2, 1), progressDetail));

        var (operated, operatedDetail) = await FailAsync([503, 503, 503, 200],
            After(0, operation: "retry"), After(0, operation: "stop"), After(hour), After(0, operation: "requeue"), After(9)).ConfigureAwait(false);
        checks.Add(new("13.14", "An operator can try a waiting delivery at once, stop it, and requeue it",
            operated is { Steps: [_, { ToolCalls.Length: 1, Change: "done" }, { ToolCalls.Length: 0, Change: "done", Dead: true }, { ToolCalls.Length: 0, Dead: true },
                { ToolCalls.Length: 1, Change: "done", Dead: false }, { ToolCalls.Length: 2, BatchId: null }] }, operatedDetail));

        // The next jittered wait (1.6–2 s) would cross the deadline. No tool-key guard can mask a scheduler bug.
        var output = await adapter.InvokeAsync("internal_delivery_test", new JsonObject
        {
            ["scenario"] = "failed_deliveries", ["bundle"] = payerBundle.DeepClone(), ["outputOnly"] = true,
            ["answers"] = new JsonArray(503), ["steps"] = new JsonArray(After(23 * hour - 1), After(301, restart: true))
        }, ct).ConfigureAwait(false);
        var steps = output.Result?["steps"]?.AsArray();
        var id = steps?.FirstOrDefault()?["batchId"]?.GetValue<string>();
        checks.Add(new("13.15", "An external output stops retrying at the window even without a tool call",
            output.Ok && steps is { Count: 3 } && !string.IsNullOrWhiteSpace(id)
            && steps.All(s => s?["batchId"]?.GetValue<string>() == id && s["toolCalls"]?.AsArray().Count == 0)
            && steps[0]?["dead"]?.GetValue<bool>() == false && steps[0]?["attempts"]?.GetValue<int>() == 1
            && steps[0]?["nextInSec"]?.GetValue<double>() is >= 0.79 and <= 1.01
            && steps.Skip(1).All(s => s?["dead"]?.GetValue<bool>() == true && s["attempts"]?.GetValue<int>() == 2
                && s.AsObject().ContainsKey("nextInSec") && s["nextInSec"] is null)
            && JsonNode.DeepEquals(output.Result?["outputAttempts"], new JsonArray(0, 23 * hour - 1)),
            output.Describe()));

        var followUp = After(0, recoveries: 0);
        followUp["followUp"] = true;
        var ordered = await adapter.InvokeAsync("internal_delivery_test", new JsonObject
        {
            ["scenario"] = "failed_deliveries", ["bundle"] = payerBundle.DeepClone(), ["answers"] = new JsonArray(503, 200),
            ["steps"] = new JsonArray(followUp, After(0, restart: true), After(2, recoveries: 2))
        }, ct).ConfigureAwait(false);
        var order = ordered.Result?.Deserialize<FailedDeliveries>(JsonSerializerOptions.Web);
        checks.Add(new("13.16", "A later tool batch waits on submission and recovery until the first batch retries",
            ordered.Ok && order is { Steps: [
                { ToolCalls: [{ N: 1, ElapsedSec: 0 } failed], PendingBatchIds: [var head] },
                { ToolCalls: [], PendingBatchIds: [_, _] queued },
                { ToolCalls: [], PendingBatchIds: [_, _] recovered },
                { ToolCalls: [{ N: 1 }, { N: 2 }, { N: 3 }, { N: 4 }] drained, PendingBatchIds: [] }] }
            && !string.IsNullOrWhiteSpace(head) && queued[0] == head && !string.IsNullOrWhiteSpace(queued[1])
            && queued[1] != head && recovered.SequenceEqual(queued)
            && failed.IdempotencyKey == drained[0].IdempotencyKey
            && drained.All(c => c.ElapsedSec == 2 && !string.IsNullOrWhiteSpace(c.IdempotencyKey))
            && drained.Select(c => c.IdempotencyKey).Distinct().Count() == 4, ordered.Describe()));
    }

    // -------------------------------------------------------------------------
    // Suite 14: Portable Agent Sandboxes (thread isolation, path jail, seed files,
    //           Node A -> Node B migration, zero-secret egress proxy, cleanup)
    // -------------------------------------------------------------------------
    private static async Task RunSuite14SandboxesAsync(
        IRuntimeTckAdapter adapter, List<CertificationCheckResult> checks, string tmpDir, CancellationToken ct)
    {
        static bool Acquired(TckResponse r) => r.Ok && r.Result?["sandboxId"]?.GetValue<string>() is { Length: > 0 };
        static bool Succeeded(TckResponse r) => r.Ok && r.Result?["ok"]?.GetValue<bool>() == true;
        static bool Denied(TckResponse r, string code) => r.Ok && r.Result?["ok"]?.GetValue<bool>() == false
            && r.Result["errorCode"]?.GetValue<string>() == code;

        var sbxDir = Path.Combine(tmpDir, "suite14");
        var nodeADir = Path.Combine(sbxDir, "node-a");
        var nodeBDir = Path.Combine(sbxDir, "node-b");
        var sharedThreads = Path.Combine(sbxDir, "shared-threads");
        var sharedFiles = Path.Combine(sbxDir, "shared-files");
        var seedDir = Path.Combine(sbxDir, "seed");
        Directory.CreateDirectory(nodeADir);
        Directory.CreateDirectory(nodeBDir);
        Directory.CreateDirectory(sharedThreads);
        Directory.CreateDirectory(sharedFiles);
        Directory.CreateDirectory(seedDir);
        await File.WriteAllTextAsync(Path.Combine(seedDir, "policy.txt"), "immutable-seed-v1", ct).ConfigureAwait(false);

        static string EscToml(string p) => p.Replace("\\", "\\\\");

        // Start a real loopback HTTP upstream to verify on-the-wire credential injection and host blocking.
        using var upstreamListener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        upstreamListener.Start();
        int upstreamPort = ((System.Net.IPEndPoint)upstreamListener.LocalEndpoint).Port;
        string? observedAuthHeader = null;
        using var upstreamCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var upstreamTask = Task.Run(async () =>
        {
            while (!upstreamCts.IsCancellationRequested)
            {
                try
                {
                    using var client = await upstreamListener.AcceptTcpClientAsync(upstreamCts.Token).ConfigureAwait(false);
                    await using var st = client.GetStream();
                    var buf = new byte[4096];
                    int n = await st.ReadAsync(buf, upstreamCts.Token).ConfigureAwait(false);
                    var head = Encoding.ASCII.GetString(buf, 0, Math.Max(0, n));
                    foreach (var line in head.Split("\r\n"))
                        if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                            observedAuthHeader = line["Authorization:".Length..].Trim();
                    var body = Encoding.UTF8.GetBytes("{\"ok\":true,\"upstream\":\"tck\"}");
                    var resp = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    await st.WriteAsync(resp, upstreamCts.Token).ConfigureAwait(false);
                    await st.WriteAsync(body, upstreamCts.Token).ConfigureAwait(false);
                }
                catch { break; }
            }
        });

        try
        {
            string WriteBindings(string path, string rootDir)
            {
                File.WriteAllText(path, $"""
                    [threads]
                    backend = "json_dir"
                    path = "{EscToml(sharedThreads)}"

                    [files]
                    backend = "local"
                    path = "{EscToml(sharedFiles)}"

                    [sandboxes]
                    backend = "local_dir"
                    root_dir = "{EscToml(rootDir)}"
                    workspace_archive = "filestore"
                    trust_local_exec = true

                    [sandboxes.profiles.tck]
                    workdir = "/workspace"
                    persist_user_toolchains = true
                    egress = "proxy_only"
                    allowed_hosts = ["127.0.0.1:{upstreamPort}"]

                    [sandboxes.profiles.tck.env]
                    AORG_TCK_MARKER = "tck-env-ok"

                    [[sandboxes.profiles.tck.seed_files]]
                    src = "{EscToml(seedDir)}"
                    dest = "/workspace/seed"
                    readonly = true

                    [[sandboxes.profiles.tck.credentials]]
                    name = "tck-api"
                    hosts = ["127.0.0.1:{upstreamPort}"]
                    header = "Authorization"
                    scheme = "Bearer"
                    secret_env = "AORG_TCK_SANDBOX_SECRET"

                    [agents.AgentA]
                    sandbox_profile = "tck"

                    [agents.AgentB]
                    sandbox_profile = "tck"
                    """);
                return path;
            }

            var bindingsA = WriteBindings(Path.Combine(sbxDir, "node-a.toml"), nodeADir);
            var bindingsB = WriteBindings(Path.Combine(sbxDir, "node-b.toml"), nodeBDir);

            // 14.1 Thread & agent isolation
            var acq1 = await adapter.InvokeAsync("sandbox_acquire", new JsonObject { ["bindingsPath"] = bindingsA, ["agentName"] = "AgentA", ["threadKey"] = "t1", ["hostNode"] = "node-a" }, ct).ConfigureAwait(false);
            checks.Add(new("14.0", "Runtime advertises sandboxes and acquires a workspace", Acquired(acq1), $"Expected sandboxId, got {acq1.Describe()}"));
            var w1 = await adapter.InvokeAsync("sandbox_op", new JsonObject { ["bindingsPath"] = bindingsA, ["agentName"] = "AgentA", ["threadKey"] = "t1", ["action"] = "write", ["path"] = "note.txt", ["content"] = "secret-from-t1" }, ct).ConfigureAwait(false);
            var own = await adapter.InvokeAsync("sandbox_op", new JsonObject { ["bindingsPath"] = bindingsA, ["agentName"] = "AgentA", ["threadKey"] = "t1", ["action"] = "read", ["path"] = "note.txt" }, ct).ConfigureAwait(false);
            var acq2 = await adapter.InvokeAsync("sandbox_acquire", new JsonObject { ["bindingsPath"] = bindingsA, ["agentName"] = "AgentA", ["threadKey"] = "t2", ["hostNode"] = "node-a" }, ct).ConfigureAwait(false);
            var rOtherThread = await adapter.InvokeAsync("sandbox_op", new JsonObject { ["bindingsPath"] = bindingsA, ["agentName"] = "AgentA", ["threadKey"] = "t2", ["action"] = "read", ["path"] = "note.txt" }, ct).ConfigureAwait(false);
            var acqB = await adapter.InvokeAsync("sandbox_acquire", new JsonObject { ["bindingsPath"] = bindingsA, ["agentName"] = "AgentB", ["threadKey"] = "t1", ["hostNode"] = "node-a" }, ct).ConfigureAwait(false);
            var rOtherAgent = await adapter.InvokeAsync("sandbox_op", new JsonObject { ["bindingsPath"] = bindingsA, ["agentName"] = "AgentB", ["threadKey"] = "t1", ["action"] = "read", ["path"] = "note.txt" }, ct).ConfigureAwait(false);
            bool isolated = Acquired(acq1) && Acquired(acq2) && Acquired(acqB) && Succeeded(w1)
                && Succeeded(own) && own.Result?["content"]?.GetValue<string>() == "secret-from-t1"
                && Denied(rOtherThread, "NOT_FOUND") && Denied(rOtherAgent, "NOT_FOUND");
            checks.Add(new("14.1", "Per-(agent, thread_key) workspace isolation", isolated,
                $"Expected successful write/read and NOT_FOUND elsewhere; got write={w1.Describe()} own={own.Describe()} thread={rOtherThread.Describe()} agent={rOtherAgent.Describe()}"));

            // 14.2 Path-jail traversal rejection (POSIX + Windows separators + absolute path)
            var esc1 = await adapter.InvokeAsync("sandbox_op", new JsonObject { ["bindingsPath"] = bindingsA, ["agentName"] = "AgentA", ["threadKey"] = "t1", ["action"] = "write", ["path"] = "../escape.txt", ["content"] = "nope" }, ct).ConfigureAwait(false);
            var esc2 = await adapter.InvokeAsync("sandbox_op", new JsonObject { ["bindingsPath"] = bindingsA, ["agentName"] = "AgentA", ["threadKey"] = "t1", ["action"] = "read", ["path"] = "..\\..\\etc\\passwd" }, ct).ConfigureAwait(false);
            var esc3 = await adapter.InvokeAsync("sandbox_op", new JsonObject { ["bindingsPath"] = bindingsA, ["agentName"] = "AgentA", ["threadKey"] = "t1", ["action"] = "read", ["path"] = "/etc/passwd" }, ct).ConfigureAwait(false);
            bool jailed = Denied(esc1, "PATH_JAIL_VIOLATION") && Denied(esc2, "PATH_JAIL_VIOLATION") && Denied(esc3, "PATH_JAIL_VIOLATION");
            checks.Add(new("14.2", "Cross-OS path-jail blocks traversal and absolute escapes", jailed,
                $"Expected PATH_JAIL_VIOLATION, got dotdot={esc1.Describe()} winSep={esc2.Describe()} abs={esc3.Describe()}"));

            // 14.3 Seed files present & read-only enforcement
            var rSeed = await adapter.InvokeAsync("sandbox_op", new JsonObject { ["bindingsPath"] = bindingsA, ["agentName"] = "AgentA", ["threadKey"] = "t1", ["action"] = "read", ["path"] = "seed/policy.txt" }, ct).ConfigureAwait(false);
            var wSeed = await adapter.InvokeAsync("sandbox_op", new JsonObject { ["bindingsPath"] = bindingsA, ["agentName"] = "AgentA", ["threadKey"] = "t1", ["action"] = "write", ["path"] = "seed/policy.txt", ["content"] = "tampered" }, ct).ConfigureAwait(false);
            bool seedOk = Succeeded(rSeed) && rSeed.Result?["content"]?.GetValue<string>() == "immutable-seed-v1"
                && Denied(wSeed, "READ_ONLY_VIOLATION");
            checks.Add(new("14.3", "Profile seed_files populated and readonly=true blocks writes", seedOk,
                $"Expected seed read and READ_ONLY_VIOLATION, got {rSeed.Describe()} and {wSeed.Describe()}"));

            // 14.4 Non-secret env & workspace toolchain redirection
            var execEnv = await adapter.InvokeAsync("sandbox_op", new JsonObject
            {
                ["bindingsPath"] = bindingsA,
                ["agentName"] = "AgentA",
                ["threadKey"] = "t1",
                ["action"] = "exec",
                ["cmd"] = OperatingSystem.IsWindows() ? "echo %AORG_TCK_MARKER%^|%PIP_TARGET%" : "printf '%s|%s' \"$AORG_TCK_MARKER\" \"$PIP_TARGET\""
            }, ct).ConfigureAwait(false);
            var envOut = execEnv.Result?["stdout"]?.GetValue<string>() ?? "";
            bool envOk = Succeeded(execEnv) && envOut.Contains("tck-env-ok", StringComparison.Ordinal) && envOut.Contains(".aorg-tools", StringComparison.Ordinal);
            checks.Add(new("14.4", "Non-secret profile env and workspace-local toolchain prefixes applied", envOk, $"stdout={envOut.Trim()}"));

            // 14.5 Node A -> Node B migration via snapshot + rehydrate
            var snap = await adapter.InvokeAsync("sandbox_snapshot", new JsonObject { ["bindingsPath"] = bindingsA, ["agentName"] = "AgentA", ["threadKey"] = "t1" }, ct).ConfigureAwait(false);
            var acqNodeB = await adapter.InvokeAsync("sandbox_acquire", new JsonObject { ["bindingsPath"] = bindingsB, ["agentName"] = "AgentA", ["threadKey"] = "t1", ["hostNode"] = "node-b" }, ct).ConfigureAwait(false);
            var readNodeB = await adapter.InvokeAsync("sandbox_op", new JsonObject { ["bindingsPath"] = bindingsB, ["agentName"] = "AgentA", ["threadKey"] = "t1", ["action"] = "read", ["path"] = "note.txt" }, ct).ConfigureAwait(false);
            bool migrated = snap.Ok
                && acqNodeB.Ok && acqNodeB.Result?["hydrated"]?.GetValue<bool>() == true
                && Succeeded(readNodeB) && readNodeB.Result?["content"]?.GetValue<string>() == "secret-from-t1";
            checks.Add(new("14.5", "Node A -> Node B snapshot & rehydration preserves workspace files", migrated,
                $"hydrated={acqNodeB.Result?["hydrated"]} content={readNodeB.Result?["content"]}"));

            // 14.6 Zero-secret egress proxy & host allowlist
            const string secretVal = "tck-super-secret-token-99";
            var pxAllow = await adapter.InvokeAsync("sandbox_proxy_check", new JsonObject
            {
                ["bindingsPath"] = bindingsA,
                ["agentName"] = "AgentA",
                ["threadKey"] = "t1",
                ["targetUrl"] = $"http://127.0.0.1:{upstreamPort}/v1/check",
                ["secretEnvName"] = "AORG_TCK_SANDBOX_SECRET",
                ["secretValue"] = secretVal
            }, ct).ConfigureAwait(false);
            var pxDeny = await adapter.InvokeAsync("sandbox_proxy_check", new JsonObject
            {
                ["bindingsPath"] = bindingsA,
                ["agentName"] = "AgentA",
                ["threadKey"] = "t1",
                ["targetUrl"] = "http://blocked.invalid:80/exfil",
                ["secretEnvName"] = "AORG_TCK_SANDBOX_SECRET",
                ["secretValue"] = secretVal
            }, ct).ConfigureAwait(false);
            bool proxyOk = pxAllow.Ok
                && pxAllow.Result?["statusCode"]?.GetValue<int>() == 200
                && pxAllow.Result?["envExitCode"]?.GetValue<int>() == 0
                && pxDeny.Result?["envExitCode"]?.GetValue<int>() == 0
                && string.Equals(observedAuthHeader, $"Bearer {secretVal}", StringComparison.Ordinal)
                && pxDeny.Ok && pxDeny.Result?["statusCode"]?.GetValue<int>() == 403;
            checks.Add(new("14.6", "Zero-secret egress proxy injects auth on wire, scrubs env, and blocks unlisted hosts", proxyOk,
                $"allowStatus={pxAllow.Result?["statusCode"]} envExitCodes={pxAllow.Result?["envExitCode"]},{pxDeny.Result?["envExitCode"]} headerInjected={observedAuthHeader == $"Bearer {secretVal}"} denyStatus={pxDeny.Result?["statusCode"]}"));

            // 14.7 Destroy & purge removes lease cleanly
            var dest = await adapter.InvokeAsync("sandbox_destroy", new JsonObject { ["bindingsPath"] = bindingsB, ["agentName"] = "AgentA", ["threadKey"] = "t1", ["purge"] = true }, ct).ConfigureAwait(false);
            bool destroyed = dest.Ok && dest.Result?["destroyed"]?.GetValue<bool>() == true;
            checks.Add(new("14.7", "sandbox_destroy(purge=true) cleans up workspace and lease", destroyed, $"destroyed={destroyed}"));

            checks.Add(await CheckWorkspaceLockAsync(adapter, sbxDir, ct).ConfigureAwait(false));
            checks.Add(await CheckWorkspaceInOneProcessAsync(adapter, sbxDir, ct).ConfigureAwait(false));
            checks.Add(await CheckWorkspaceBindingsAsync(adapter, sbxDir, ct).ConfigureAwait(false));
            checks.Add(await CheckWorkspaceUpgradeAsync(adapter, sbxDir, ct).ConfigureAwait(false));
        }
        finally
        {
            upstreamCts.Cancel();
            try { upstreamListener.Stop(); } catch { }
            try { await upstreamTask.ConfigureAwait(false); } catch { }
        }
    }
}
