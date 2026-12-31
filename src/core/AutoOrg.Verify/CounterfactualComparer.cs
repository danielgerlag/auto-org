using System.Collections;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Verify;

/// <summary>
/// Counterfactual "time machine": replays a recorded JSONL flight trace (<see cref="ReplayTraceRecord"/>) through the real
/// <see cref="OrgStepKernel"/> twice — once under the baseline law, once under a candidate — using only recorded inputs and
/// recorded pre-commit effect results, with fully isolated in-memory actor state. Nothing is dispatched: no tool, judge,
/// agent, outbox, timer, memory or live state is touched.
/// <para>
/// Envelopes the recording only holds because the baseline produced them (actor emits, approval responses, agent outputs,
/// timer fires, unstash redeliveries) are delivered to the candidate only when the candidate produces the same cause.
/// Whenever the candidate would need data the recording does not hold — a new or changed effect request, a changed agent
/// input or approval request — the affected turn is reported as uncertain instead of being invented.
/// </para>
/// </summary>
public static class CounterfactualComparer
{
    public const string Schema = "autoorg.counterfactual.v1";
    private const int MaxSourceNesting = 200;

    // ---------------------------------------------------------------- Parsing

    /// <summary>
    /// Parses replay JSONL (or a JSON array) text into records. Malformed lines are skipped and counted. When more than
    /// <paramref name="maxRecords"/> records are present only the most recent ones are kept and the result is marked truncated.
    /// </summary>
    public static CounterfactualTraceParse ParseTrace(string text, int maxRecords = 50_000)
    {
        ArgumentNullException.ThrowIfNull(text);
        maxRecords = Math.Max(1, maxRecords);
        var records = new Queue<ReplayTraceRecord>();
        var json = new JsonDocumentOptions { AllowDuplicateProperties = false };
        var badLines = new List<int>();
        int bad = 0;
        bool truncated = false;

        void Add(ReplayTraceRecord rec)
        {
            records.Enqueue(rec);
            if (records.Count > maxRecords)
            {
                records.Dequeue();
                truncated = true;
            }
        }

        var trimmed = text.TrimStart();
        if (trimmed.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed, json);
                int n = 0;
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    n++;
                    if (TryReadRecord(item) is { } rec) Add(rec);
                    else { bad++; if (badLines.Count < 10) badLines.Add(n); }
                }
            }
            catch (JsonException)
            {
                bad++;
                badLines.Add(1);
            }
            return new CounterfactualTraceParse(records.ToList(), bad, badLines, truncated);
        }

        int lineNo = 0;
        foreach (var raw in text.Split('\n'))
        {
            lineNo++;
            var line = raw.Trim();
            if (line.Length == 0) continue;
            ReplayTraceRecord? rec = null;
            try
            {
                using var doc = JsonDocument.Parse(line, json);
                rec = TryReadRecord(doc.RootElement);
            }
            catch (JsonException) { }
            if (rec is not null) Add(rec);
            else { bad++; if (badLines.Count < 10) badLines.Add(lineNo); }
        }
        return new CounterfactualTraceParse(records.ToList(), bad, badLines, truncated);
    }

    private static ReplayTraceRecord? TryReadRecord(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        string? envelopeId = null, correlationId = null, sender = null, target = null, msgType = null;
        Dictionary<string, object?>? payload = null;
        List<object?>? effects = null;
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in e.EnumerateObject())
        {
            if (!fields.Add(p.Name)) return null;
            switch (p.Name.ToLowerInvariant())
            {
                case "envelopeid": envelopeId = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null; break;
                case "correlationid": correlationId = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null; break;
                case "sender": sender = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null; break;
                case "target": target = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null; break;
                case "msgtype": msgType = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null; break;
                case "payload":
                    if (p.Value.ValueKind != JsonValueKind.Object) return null;
                    payload = p.Value.EnumerateObject().ToDictionary(x => x.Name, x => OrgValueTypes.FromJson(x.Value), StringComparer.Ordinal);
                    break;
                case "effectresults":
                    if (p.Value.ValueKind == JsonValueKind.Array) effects = p.Value.EnumerateArray().Select(OrgValueTypes.FromJson).ToList();
                    else if (p.Value.ValueKind != JsonValueKind.Null) return null;
                    break;
            }
        }
        if (string.IsNullOrEmpty(envelopeId) || string.IsNullOrEmpty(correlationId) || string.IsNullOrEmpty(sender)
            || string.IsNullOrEmpty(target) || string.IsNullOrEmpty(msgType) || payload is null)
            return null;
        return new ReplayTraceRecord(envelopeId, correlationId, sender, target, msgType, payload, effects);
    }

    /// <summary>Lists the correlations present in a recording, most recent first. Contains no payload values.</summary>
    public static IReadOnlyList<CounterfactualCorrelationSummary> SummarizeCorrelations(IReadOnlyList<ReplayTraceRecord> records, int limit = 500)
    {
        var map = new Dictionary<string, (int Turns, string First, string Last, SortedSet<string> Actors, int FirstIdx, int LastIdx, int Effects)>(StringComparer.Ordinal);
        for (int i = 0; i < records.Count; i++)
        {
            var r = records[i];
            if (!map.TryGetValue(r.CorrelationId, out var acc))
                acc = (0, r.MsgType, r.MsgType, new SortedSet<string>(StringComparer.Ordinal), i, i, 0);
            acc.Actors.Add(r.Target);
            map[r.CorrelationId] = (acc.Turns + 1, acc.First, r.MsgType, acc.Actors, acc.FirstIdx, i, acc.Effects + (r.EffectResults?.Count ?? 0));
        }
        return map.Select(kv => new CounterfactualCorrelationSummary(kv.Key, kv.Value.Turns, kv.Value.First, kv.Value.Last,
                kv.Value.Actors.ToList(), kv.Value.FirstIdx, kv.Value.LastIdx, kv.Value.Effects))
            .OrderByDescending(s => s.LastIndex)
            .Take(Math.Max(0, limit))
            .ToList();
    }

    /// <summary>
    /// Parses a self-contained candidate `.aorg` source submitted over the network. Rejects anything that would make the
    /// parser touch the file system or network (`import`, `domain … from`, skill sources) and pathological nesting, and
    /// refuses candidates with static-analysis errors (the runtime would not deploy them either).
    /// </summary>
    public static OrgSpec ParseCandidateSource(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        List<Token> tokens;
        try { tokens = AorgParser.Tokenize(source); }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or ArgumentException)
        {
            throw new CounterfactualInputException($"Candidate does not parse: {ex.Message}");
        }

        int depth = 0;
        for (int i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Kind == "STRING") continue;
            switch (t.Text)
            {
                case "(" or "[" or "{":
                    if (++depth > MaxSourceNesting)
                        throw new CounterfactualInputException($"Candidate nesting exceeds {MaxSourceNesting} levels (line {t.Line}).");
                    break;
                case ")" or "]" or "}":
                    depth = Math.Max(0, depth - 1);
                    break;
                case "import" when i + 1 < tokens.Count && tokens[i + 1].Kind == "STRING":
                    throw new CounterfactualInputException(
                        $"Candidate imports '{tokens[i + 1].Text}' (line {t.Line}). Submitted candidates must be self-contained; compare modular orgs with the CLI.");
                case "domain" when i + 2 < tokens.Count && tokens[i + 2].Text == "from":
                    throw new CounterfactualInputException(
                        $"Candidate loads domain '{tokens[i + 1].Text}' from a file (line {t.Line}). Submitted candidates must be self-contained; compare modular orgs with the CLI.");
                case "skill" when i + 2 < tokens.Count && tokens[i + 2].Text == "{":
                    throw new CounterfactualInputException(
                        $"Candidate declares skill '{tokens[i + 1].Text}' (line {t.Line}), which loads a SKILL.md source. Submitted candidates must be self-contained; compare with the CLI.");
            }
        }

        OrgSpec spec;
        try { spec = AorgParser.Parse(source, baseDirectory: null); }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or ArgumentException or KeyNotFoundException
            or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            throw new CounterfactualInputException($"Candidate does not parse: {ex.Message}");
        }

        var errors = StaticAnalyzer.Analyze(spec).Where(d => d.Severity == "ERROR")
            .Select(d => new CounterfactualDiagnostic(d.Severity, d.Code, d.Message)).ToList();
        if (errors.Count > 0)
            throw new CounterfactualInputException($"Candidate has {errors.Count} static error(s): {errors[0].Code} {errors[0].Message}", errors);
        return spec;
    }

    /// <summary>
    /// Validates tunable overrides against <paramref name="spec"/>'s declared `tunable(default, min..max)` envelope.
    /// </summary>
    public static IReadOnlyDictionary<string, double> ValidateTunables(OrgSpec spec, IReadOnlyDictionary<string, double>? tunables)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        if (tunables is null) return result;
        var bounds = OrgBindingsLoader.ExtractTunableBounds(spec);
        foreach (var (key, value) in tunables)
        {
            if (!bounds.TryGetValue(key, out var b))
                throw new CounterfactualInputException($"Tunable '{key}' is not declared by {spec.Name}. Declared: [{string.Join(", ", bounds.Keys)}].");
            if (double.IsNaN(value) || double.IsInfinity(value) || value < Math.Min(b.MinVal, b.MaxVal) || value > Math.Max(b.MinVal, b.MaxVal))
                throw new CounterfactualInputException($"Tunable '{key}={value.ToString(CultureInfo.InvariantCulture)}' is outside its declared bounds [{b.MinVal.ToString(CultureInfo.InvariantCulture)}..{b.MaxVal.ToString(CultureInfo.InvariantCulture)}].");
            result[key] = value;
        }
        return result;
    }

    // ---------------------------------------------------------------- Comparison

    /// <summary>
    /// Replays <paramref name="trace"/> under <paramref name="baseline"/> and <paramref name="candidate"/> side by side and
    /// reports per-correlation outcome/intent differences, cost and approval-workload deltas, and trace quality.
    /// </summary>
    public static CounterfactualReport Compare(
        OrgSpec baseline,
        OrgSpec candidate,
        IReadOnlyList<ReplayTraceRecord> trace,
        CounterfactualOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(trace);
        options ??= new CounterfactualOptions();
        var baseTunables = ValidateTunables(baseline, options.BaselineTunables);
        var candTunables = ValidateTunables(candidate, options.CandidateTunables);
        var limits = new List<string>();
        bool truncated = options.TraceTruncated;
        IReadOnlyList<ReplayTraceRecord> records = trace;
        if (trace.Count > options.MaxRecords)
        {
            records = trace.Skip(trace.Count - options.MaxRecords).ToList();
            truncated = true;
            limits.Add($"Only the most recent {options.MaxRecords} recorded turns were compared.");
        }

        var run = new Run(baseline, candidate, baseTunables, candTunables, records, options, ct);
        run.Execute();
        return run.BuildReport(truncated, limits);
    }

    /// <summary>Score only fully reproduced evidence; a redesign may not guess the answer to a new approval request.</summary>
    internal static StructuralReplayReport ReplayStructural(OrgSpec baseline, OrgSpec candidate,
        IReadOnlyList<ReplayTraceRecord> trace, IReadOnlyList<FrozenEvalLabel> labels, IReadOnlyDictionary<string, double>? tunables)
    {
        var run = new Run(baseline, candidate, ValidateTunables(baseline, tunables), ValidateTunables(candidate, tunables),
            trace, new CounterfactualOptions(), CancellationToken.None);
        run.Execute();
        return run.Score(labels);
    }

    // ---------------------------------------------------------------- Internals

    private enum Origin { Ingress, ActorEmit, Approval, ApprovalTimeout, Opaque, Timer, Redelivery }

    private static string OriginName(Origin o) => o switch
    {
        Origin.Ingress => "recorded_input",
        Origin.ActorEmit => "actor_emit",
        Origin.Approval => "approval_response",
        Origin.ApprovalTimeout => "approval_timeout",
        Origin.Opaque => "agent_output",
        Origin.Timer => "timer",
        Origin.Redelivery => "redelivery",
        _ => "unknown"
    };

    private sealed record Intent(string Display, string Key);

    private sealed class Usage
    {
        public readonly Dictionary<string, int> Judges = new(StringComparer.Ordinal);
        public readonly Dictionary<string, int> Tools = new(StringComparer.Ordinal);
        public readonly Dictionary<string, int> Externs = new(StringComparer.Ordinal);
        public readonly Dictionary<string, int> Irreversible = new(StringComparer.Ordinal);
        public readonly Dictionary<string, int> Agents = new(StringComparer.Ordinal);
        public readonly Dictionary<string, int> Approvals = new(StringComparer.Ordinal);
        public readonly Dictionary<string, int> Escalations = new(StringComparer.Ordinal);

        public static void Bump(Dictionary<string, int> d, string key) => d[key] = d.GetValueOrDefault(key) + 1;
    }

    private sealed class CorrAcc
    {
        public readonly List<Intent> Intents = [];
        public readonly List<string> Decisions = [];
        public string? LastOutput;
        public string? LastDecision;
        public string? OutputValue;
        public string? LearnVerdict;
        public string? LastTurnOutcome;
        public readonly List<string> Violations = [];
        public int Turns;
        public readonly List<string> Uncertain = [];
        public readonly List<string> Incompatible = [];
        public readonly List<string> TraceGaps = [];
        public readonly List<string> Open = [];

        public static void Note(List<string> list, string note)
        {
            if (list.Count < 12 && !list.Contains(note)) list.Add(note);
        }
    }

    /// <summary>Recorded pre-commit effect results for one envelope, keyed by the baseline request that consumed them.</summary>
    private sealed class EffectPool
    {
        private readonly List<(string Sig, string KindName, object? Result, bool Used)> _entries = [];
        public bool BaselineKnown { get; set; } = true;
        public void Add(string sig, string kindName, object? result) => _entries.Add((sig, kindName, result, false));

        public bool TryTake(string sig, out object? result)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Used || _entries[i].Sig != sig) continue;
                result = _entries[i].Result;
                _entries[i] = _entries[i] with { Used = true };
                return true;
            }
            result = null;
            return false;
        }

        public bool HasKindName(string kindName) => _entries.Any(e => e.KindName == kindName);
    }

    private sealed class TurnResult
    {
        public string Outcome = "not_delivered";
        public string? Key;
        public string? Detail;
        public string? Note;
        public List<string> Decisions = [];
        public List<Intent> Intents = [];

        public CounterfactualTurnView View() => new(Outcome, Key, Detail, Decisions, Intents.Select(i => i.Display).ToList(), Note);
    }

    private sealed class Side
    {
        public readonly bool IsBaseline;
        public readonly OrgStepKernel Kernel;
        public readonly Dictionary<string, ActorDecl> Actors;
        public readonly HashSet<string> Opaque;
        public readonly HashSet<string> AgentNames;
        public readonly Dictionary<string, MsgDecl> Messages;
        public readonly Dictionary<string, ToolDecl> Tools;
        public readonly Dictionary<(string Actor, string Key), ActorInstanceState> States = [];
        public readonly HashSet<(string Actor, string Key)> Tainted = [];
        public readonly Dictionary<string, int> EmitCredits = new(StringComparer.Ordinal);
        public readonly Dictionary<(string Correlation, string Role, string Task, string Actor, string Key, string Hash), Queue<string>> Tasks = [];
        public readonly Dictionary<(string Correlation, string Target), List<string>> OpaqueInputs = [];
        public readonly Dictionary<string, string> TaskDefinitions;
        public readonly Dictionary<string, string> OpaqueDefinitions;
        public readonly Dictionary<string, string> JudgeDefinitions;
        public readonly Dictionary<string, bool> Timers = new(StringComparer.Ordinal);
        public readonly Dictionary<string, int> UnstashCredits = new(StringComparer.Ordinal);
        public readonly HashSet<string> Stashed = new(StringComparer.Ordinal);
        public readonly HashSet<string> Received = new(StringComparer.Ordinal);
        public readonly Dictionary<string, CorrAcc> Corr = new(StringComparer.Ordinal);
        public readonly Usage Usage = new();
        public int MissingEffects;
        public int UnrecordedEmits;

        public Side(bool isBaseline, OrgSpec spec, IReadOnlyDictionary<string, double> tunables)
        {
            IsBaseline = isBaseline;
            Kernel = new OrgStepKernel(spec, tunables.Count > 0 ? tunables : null);
            Actors = spec.Actors.Where(a => !a.IsStateless).ToDictionary(a => a.Name, StringComparer.Ordinal);
            AgentNames = spec.Agents.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
            Opaque = spec.Agents.Select(a => a.Name).Concat(spec.Actors.Where(a => a.IsStateless).Select(a => a.Name)).ToHashSet(StringComparer.Ordinal);
            Messages = spec.Messages.GroupBy(m => m.Name).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            Tools = spec.Tools.GroupBy(t => t.Name).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            TaskDefinitions = spec.RoleTaskDecls.ToDictionary(t => t.Name, t => Fingerprint(t), StringComparer.Ordinal);
            JudgeDefinitions = spec.Judges.ToDictionary(j => j.Name, j => Fingerprint(j), StringComparer.Ordinal);
            var decisions = spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
            var overrides = tunables.OrderBy(p => p.Key, StringComparer.Ordinal).ToLookup(p => p.Key.Split('#')[0], StringComparer.Ordinal);
            string DecisionInputs(IEnumerable<string> roots) => Fingerprint(OrgModelChecker.DecisionClosure(decisions, roots)
                .Order(StringComparer.Ordinal)
                .Select(name => new { Decision = decisions[name], Tunables = overrides[name] }));

            OpaqueDefinitions = spec.Agents.ToDictionary(a => a.Name, a => Fingerprint(new
            {
                Agent = a,
                Decisions = DecisionInputs(a.Decisions),
                Skills = spec.SkillDecls.Where(s => a.SkillNames.Contains(s.Name))
            }), StringComparer.Ordinal);
            foreach (var actor in spec.Actors.Where(a => a.IsStateless))
                OpaqueDefinitions[actor.Name] = Fingerprint(new
                {
                    Actor = actor,
                    Decisions = DecisionInputs(OrgModelChecker.ActorDecisionNames(actor)),
                    Receives = actor.Handlers.Select(h => Messages.GetValueOrDefault(h.MsgType)),
                    Uses = actor.Handlers.SelectMany(h => StaticAnalyzer.FlattenStmts(h.Body)).Select(UsedDeclaration),
                    // The kernel rolls a turn back when it breaks one of these.
                    Invariants = spec.Verifications.SelectMany(v => v.Invariants)
                        .Where(i => i.TargetCollection == actor.Name && !OrgStepKernel.ReadsBuiltInEscalated(i, actor)),
                    EffectContracts = spec.Verifications.SelectMany(v => v.EffectList)
                });

            // What the kernel reads besides the actor. A tool's price doesn't change its result.
            object? UsedDeclaration(ActorStmt stmt) => stmt switch
            {
                LetJudgeStmt judge => JudgeDefinitions.GetValueOrDefault(judge.JudgeName),
                LetExternStmt ext => spec.ExternFunctions.FirstOrDefault(e => e.Name == ext.ExternName),
                LetCallStmt call when Tools.GetValueOrDefault(call.ToolName) is { } tool
                    => new { tool.Effect, Operation = tool.OpDecls.FirstOrDefault(o => o.Name == call.OpName) },
                EmitStmt emit => Messages.GetValueOrDefault(emit.MsgType),
                _ => null
            };

            static string Fingerprint<T>(T value) => CanonicalJson.Sha256(JsonSerializer.SerializeToElement(value));
        }

        public CorrAcc Acc(string corr)
        {
            if (!Corr.TryGetValue(corr, out var acc)) Corr[corr] = acc = new CorrAcc();
            return acc;
        }
    }

    private sealed class Run
    {
        private readonly OrgSpec _baselineSpec;
        private readonly OrgSpec _candidateSpec;
        private readonly IReadOnlyDictionary<string, double> _baseTunables;
        private readonly IReadOnlyDictionary<string, double> _candTunables;
        private readonly IReadOnlyList<ReplayTraceRecord> _records;
        private readonly CounterfactualOptions _options;
        private readonly CancellationToken _ct;
        private readonly Side _base;
        private readonly Side _cand;
        private readonly Origin[] _origins;
        private readonly string?[] _sigs;
        private readonly Dictionary<string, int> _futureEmits = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _futureRedeliveries = new(StringComparer.Ordinal);
        private readonly Dictionary<string, EffectPool> _poolsByEnvelope = new(StringComparer.Ordinal);
        private readonly HashSet<string> _roles;
        private readonly HashSet<string> _roleTasks;
        private readonly List<string> _corrOrder = [];
        private readonly HashSet<string> _corrSeen = new(StringComparer.Ordinal);
        private readonly List<CounterfactualStep> _steps = [];
        private readonly List<string> _incompatibilities = [];
        private bool _stepsTruncated;
        private int _novelTurns;
        private bool _novelLimitHit;
        private int _ingress, _derived, _redeliveries;
        private int _unreproducedDeliveries;

        public Run(OrgSpec baseline, OrgSpec candidate, IReadOnlyDictionary<string, double> baseTunables,
            IReadOnlyDictionary<string, double> candTunables, IReadOnlyList<ReplayTraceRecord> records,
            CounterfactualOptions options, CancellationToken ct)
        {
            _baselineSpec = baseline;
            _candidateSpec = candidate;
            _baseTunables = baseTunables;
            _candTunables = candTunables;
            _records = records;
            _options = options;
            _ct = ct;
            _base = new Side(true, baseline, baseTunables);
            _cand = new Side(false, candidate, candTunables);
            _roles = baseline.Roles.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
            _roleTasks = baseline.RoleTaskDecls.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            _origins = new Origin[records.Count];
            _sigs = new string?[records.Count];
            Classify();
        }

        private bool Focus(string corr) => _options.FocusCorrelationId is { } f && string.Equals(f, corr, StringComparison.Ordinal);

        private void Classify()
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < _records.Count; i++)
            {
                var r = _records[i];
                Origin o;
                if (!seen.Add(r.EnvelopeId)) o = Origin.Redelivery;
                else if (r.Sender is OrgStepKernel.TimerSender or OrgStepKernel.ReminderSender) o = Origin.Timer;
                else if (r.Sender == OrgStepKernel.RoleTaskTimeoutSender) o = Origin.ApprovalTimeout;
                else if (_roles.Contains(r.Sender) && _roleTasks.Contains(r.MsgType)) o = Origin.Approval;
                else if (_base.Actors.ContainsKey(r.Sender)) o = Origin.ActorEmit;
                else if (_base.Opaque.Contains(r.Sender)) o = Origin.Opaque;
                else o = Origin.Ingress;
                _origins[i] = o;
                if (o == Origin.ActorEmit && !_base.Opaque.Contains(r.Target))
                {
                    var payload = TryCoerce(_base, r.MsgType, ToPayload(r.Payload)) ?? ToPayload(r.Payload);
                    var sig = EmitSig(r.CorrelationId, r.Sender, r.Target, r.MsgType, payload);
                    _sigs[i] = sig;
                    _futureEmits[sig] = _futureEmits.GetValueOrDefault(sig) + 1;
                }
                else if (o == Origin.Redelivery)
                {
                    _futureRedeliveries[r.EnvelopeId] = _futureRedeliveries.GetValueOrDefault(r.EnvelopeId) + 1;
                }
                if (o == Origin.Ingress) _ingress++;
                else if (o == Origin.Redelivery) _redeliveries++;
                else _derived++;
            }
        }

        public void Execute()
        {
            for (int i = 0; i < _records.Count; i++)
            {
                _ct.ThrowIfCancellationRequested();
                var r = _records[i];
                var origin = _origins[i];
                if (_sigs[i] is { } s) _futureEmits[s]--;
                if (origin == Origin.Redelivery) _futureRedeliveries[r.EnvelopeId]--;
                if (_corrSeen.Add(r.CorrelationId)) _corrOrder.Add(r.CorrelationId);

                if (_base.Opaque.Contains(r.Target))
                {
                    NoteOpaqueTurn(i, r, origin);
                    continue;
                }

                var env = new OrgEnvelope(r.EnvelopeId, r.CorrelationId, r.Sender, r.Target, r.MsgType, ToPayload(r.Payload));
                var (deliverBase, baseNote, deliverCand, candNote, candUncertain) = Route(i, r, origin);

                var pool = new EffectPool();
                var recorded = r.EffectResults ?? [];
                TurnResult baseTurn, candTurn;
                if (deliverBase)
                {
                    baseTurn = Deliver(_base, env, pool, recorded, depth: 0);
                    if (baseNote is not null) baseTurn.Note = baseNote;
                }
                else
                {
                    baseTurn = new TurnResult { Outcome = "not_delivered", Note = baseNote };
                    pool.BaselineKnown = false;
                }
                if (deliverBase || !_poolsByEnvelope.ContainsKey(r.EnvelopeId)) _poolsByEnvelope[r.EnvelopeId] = pool;

                var pending = new List<(Side Side, OrgEnvelope Env, int Depth)>();
                if (deliverCand)
                {
                    candTurn = Deliver(_cand, env, pool, recorded, depth: 0, novel: pending);
                    if (candNote is not null) candTurn.Note = candNote;
                }
                else
                {
                    candTurn = new TurnResult { Outcome = candUncertain ? "unknown" : "suppressed", Note = candNote };
                    if (candUncertain)
                    {
                        CorrAcc.Note(_cand.Acc(r.CorrelationId).Uncertain, candNote ?? "Recorded input does not apply to the candidate.");
                        // A skipped reply could have changed the receiver's state across correlations.
                        if (_cand.Actors.TryGetValue(env.Target, out var receiver))
                        {
                            var payload = TryCoerce(_cand, env.MsgType, env.Payload) ?? env.Payload;
                            candTurn.Key = OrgStepKernel.ResolveEntityKey(receiver, payload);
                            _cand.Tainted.Add((receiver.Name, candTurn.Key));
                        }
                    }
                }

                if (Focus(r.CorrelationId)) AddStep(i, origin, env, baseTurn, candTurn);
                DrainNovel(pending);
            }

            FinishOpenWork(_base);
            FinishOpenWork(_cand);
            foreach (var (k, cIn) in _cand.OpaqueInputs)
            {
                var bIn = _base.OpaqueInputs.GetValueOrDefault(k) ?? [];
                if (_base.OpaqueDefinitions.GetValueOrDefault(k.Target) != _cand.OpaqueDefinitions.GetValueOrDefault(k.Target))
                    CorrAcc.Note(_cand.Acc(k.Correlation).Uncertain, $"{k.Target} changed; its reply is unknown.");
                else if (!Contains(bIn, cIn))
                    CorrAcc.Note(_cand.Acc(k.Correlation).Uncertain, $"{k.Target} receives input the recording never saw; its reply is unknown.");
            }
        }

        /// <summary>
        /// A recorded turn of a stateless actor, as an input that the actor's recorded output depends on. The turn must run under the
        /// baseline. Under the candidate it gives the same result if the actor's <see cref="Side.OpaqueDefinitions"/> entry is the
        /// same, because that covers everything the kernel reads.
        /// </summary>
        private void NoteOpaqueTurn(int index, ReplayTraceRecord r, Origin origin)
        {
            // A repeated turn has the same input.
            if (origin == Origin.Redelivery) return;
            var payload = ToPayload(r.Payload);
            var input = EmitSig(r.CorrelationId, r.Sender, r.Target, r.MsgType, TryCoerce(_base, r.MsgType, payload) ?? payload);
            var (deliver, note, uncertain) = (true, (string?)null, false);
            if (FindBaselineGap(r) is { } gap)
            {
                (deliver, note, uncertain) = (false, $"The baseline cannot reproduce {r.Target}'s recorded turn on {r.MsgType}: {gap}", true);
                CorrAcc.Note(_base.Acc(r.CorrelationId).TraceGaps, note);
            }
            else if (origin == Origin.ActorEmit) return;
            else if (origin == Origin.Opaque) (_, _, deliver, note, uncertain) = Route(index, r, origin);
            else if (origin is Origin.Approval or Origin.ApprovalTimeout)
            {
                // The actor asked for it in an earlier turn, so it depends on the same things as the actor's messages.
                (_, _, deliver, note, uncertain) = RouteOpaqueOutput(r.CorrelationId, r.Target);
                var task = TaskOf(r, origin);
                if (deliver && _base.TaskDefinitions.GetValueOrDefault(task) != _cand.TaskDefinitions.GetValueOrDefault(task))
                    (deliver, note, uncertain) = (false, $"The candidate changes {task}; its recorded response may not apply.", true);
            }
            // Only now: an actor that sends to itself must not be compared with the input it is about to get.
            // An actor's emit was added when the emitting turn was replayed.
            if (origin != Origin.ActorEmit) AddOpaqueInput(_base, r.CorrelationId, r.Target, input);
            if (deliver) AddOpaqueInput(_cand, r.CorrelationId, r.Target, input);
            else if (uncertain)
            {
                CorrAcc.Note(_cand.Acc(r.CorrelationId).Uncertain, note ?? "Recorded input does not apply to the candidate.");
                AddOpaqueInput(_cand, r.CorrelationId, r.Target, $"unknown:{input}");
            }
        }

        /// <summary>Runs a stateless actor's recorded turn under the baseline. Returns why that isn't possible, or null.</summary>
        private string? FindBaselineGap(ReplayTraceRecord r)
        {
            var actor = _baselineSpec.Actors.Single(a => a.Name == r.Target);
            var results = r.EffectResults ?? [];
            try
            {
                var env = new OrgEnvelope(r.EnvelopeId, r.CorrelationId, r.Sender, r.Target, r.MsgType, ToPayload(r.Payload));
                if (_base.Messages.ContainsKey(r.MsgType)) env = OrgValueTypes.CoerceEnvelope(env, _base.Messages);
                var session = _base.Kernel.BeginTurn(actor, OrgStepKernel.StatelessKey, ActorInstanceState.CreateInitial(actor), env);
                var step = session.Advance();
                var used = 0;
                while (step is NeedPreCommitEffect need)
                {
                    if (used >= results.Count) return "an effect result is missing.";
                    step = session.Resume(need.ContinuationId, results[used++]);
                }
                return used == results.Count ? null : "it has effect results that the baseline never requests.";
            }
            catch (Exception ex) when (ex is OrgAclDeniedException or OrgValueTypeException or InvalidOperationException or KeyNotFoundException
                or OverflowException or FormatException or ArgumentException or NotSupportedException or InvalidCastException)
            {
                return ex.Message;
            }
        }

        private static void AddOpaqueInput(Side side, string correlation, string target, string input)
        {
            if (!side.OpaqueInputs.TryGetValue((correlation, target), out var inputs)) side.OpaqueInputs[(correlation, target)] = inputs = [];
            inputs.Add(input);
        }

        private (bool Base, string? BaseNote, bool Cand, string? CandNote, bool CandUncertain) Route(int index, ReplayTraceRecord r, Origin origin)
        {
            var corr = r.CorrelationId;
            switch (origin)
            {
                case Origin.Ingress:
                    return (true, null, true, null, false);

                case Origin.ActorEmit:
                {
                    var sig = _sigs[index]!;
                    bool baseHad = Take(_base.EmitCredits, sig);
                    bool candHad = Take(_cand.EmitCredits, sig);
                    if (!baseHad)
                    {
                        _unreproducedDeliveries++;
                        const string note = "The baseline replay did not produce this delivery (its cause is outside the recording window or the law changed); treated as a recorded input.";
                        CorrAcc.Note(_base.Acc(corr).TraceGaps, note);
                        return (true, note, true, note, false);
                    }
                    return candHad
                        ? (true, null, true, null, false)
                        : (true, null, false, $"The candidate never emits {r.MsgType} from {r.Sender} to {r.Target} here.", false);
                }

                case Origin.Approval:
                case Origin.ApprovalTimeout:
                {
                    var task = TaskOf(r, origin);
                    var role = origin == Origin.Approval ? r.Sender : r.Payload.GetValueOrDefault("role")?.ToString();
                    var bArg = TakeTask(_base, r, role, task);
                    var what = origin == Origin.Approval ? $"{r.Sender}'s recorded {task} response" : $"the recorded {task} timeout";
                    if (bArg is null)
                    {
                        _unreproducedDeliveries++;
                        var note = $"No matching baseline request for {what} was recorded.";
                        CorrAcc.Note(_base.Acc(corr).TraceGaps, note);
                        return (true, note, false, note, true);
                    }
                    var cArg = TakeTask(_cand, r, role, task);
                    if (cArg is null)
                    {
                        if (_cand.Tasks.Any(p => p.Key.Correlation == corr && p.Key.Actor == r.Target && p.Key.Task == task && p.Key.Role == role && p.Value.Count > 0))
                            return (true, null, false, $"The candidate changed the key or binding of {task}; {what} does not apply.", true);
                        return (true, null, false, $"The candidate never requests {task}, so {what} would not happen.", false);
                    }
                    if (cArg != bArg)
                        return (true, null, false, $"The candidate requests {task} with different content; {what} may not apply.", true);
                    return (true, null, true, null, false);
                }

                case Origin.Opaque:
                    return RouteOpaqueOutput(corr, r.Sender);

                case Origin.Timer:
                {
                    var bKey = TimerKey(_base, r);
                    var cKey = TimerKey(_cand, r);
                    bool baseActive = bKey is not null && _base.Timers.ContainsKey(bKey);
                    bool candActive = cKey is not null && _cand.Timers.ContainsKey(cKey);
                    if (baseActive && !_base.Timers[bKey!]) _base.Timers.Remove(bKey!);
                    if (candActive && !_cand.Timers[cKey!]) _cand.Timers.Remove(cKey!);
                    if (!baseActive)
                    {
                        const string note = "Timer was scheduled before the recording window; treated as a recorded input.";
                        CorrAcc.Note(_base.Acc(corr).TraceGaps, note);
                        return (true, note, true, note, false);
                    }
                    return candActive
                        ? (true, null, true, null, false)
                        : (true, null, false, $"The candidate does not schedule {r.MsgType}.", false);
                }

                case Origin.Redelivery:
                {
                    var b = RouteRedelivery(_base, r);
                    var c = RouteRedelivery(_cand, r);
                    return (b.Deliver, b.Note, c.Deliver, c.Note, false);
                }
            }
            return (true, null, true, null, false);
        }

        /// <summary>Whether what an agent or stateless actor sent, or asked a role, would be the same under the candidate.</summary>
        private (bool Base, string? BaseNote, bool Cand, string? CandNote, bool CandUncertain) RouteOpaqueOutput(string corr, string name)
        {
            var bIn = _base.OpaqueInputs.GetValueOrDefault((corr, name)) ?? [];
            var cIn = _cand.OpaqueInputs.GetValueOrDefault((corr, name)) ?? [];
            var kind = _base.AgentNames.Contains(name) ? "agent" : "stateless actor";
            if (bIn.Count == 0)
            {
                var note = $"The recording does not contain the input to {kind} {name}.";
                CorrAcc.Note(_base.Acc(corr).TraceGaps, note);
                return (true, note, false, note, true);
            }
            if (cIn.Count == 0)
                return (true, null, false, $"The candidate never invokes {kind} {name}, so its recorded output would not exist.", false);
            if (_base.OpaqueDefinitions[name] != _cand.OpaqueDefinitions.GetValueOrDefault(name))
                return (true, null, false, $"The candidate changes {kind} {name}; its reply is unknown.", true);
            if (cIn.SequenceEqual(bIn)) return (true, null, true, null, false);
            return (true, null, false, $"The candidate gives {kind} {name} different input; its recorded output does not apply.", true);
        }

        private static string TaskOf(ReplayTraceRecord r, Origin origin)
        {
            const string timeoutPrefix = OrgStepKernel.RoleTaskTimeoutSender + ":";
            return origin == Origin.ApprovalTimeout && r.MsgType.StartsWith(timeoutPrefix, StringComparison.Ordinal)
                ? r.MsgType[timeoutPrefix.Length..]
                : r.MsgType;
        }

        private static (bool Deliver, string? Note) RouteRedelivery(Side side, ReplayTraceRecord r)
        {
            if (Take(side.UnstashCredits, r.EnvelopeId)) return (true, null);
            if (side.Stashed.Contains(r.EnvelopeId)) return (false, "Still stashed on this side; the recorded redelivery would not happen yet.");
            if (side.Received.Contains(r.EnvelopeId)) return (true, null);
            return (false, "This side never received the original envelope.");
        }

        private static string? TimerKey(Side side, ReplayTraceRecord r)
        {
            if (!side.Actors.TryGetValue(r.Target, out var actor)) return null;
            var payload = TryCoerce(side, r.MsgType, ToPayload(r.Payload)) ?? ToPayload(r.Payload);
            return $"{r.Target}\u0001{OrgStepKernel.ResolveEntityKey(actor, payload)}\u0001{r.MsgType}";
        }

        private static string? TakeTask(Side side, ReplayTraceRecord record, string? role, string task)
        {
            if (role is null || !side.Actors.TryGetValue(record.Target, out var actor)) return null;
            var key = OrgStepKernel.ResolveEntityKey(actor, record.Payload);
            var hash = record.Payload.GetValueOrDefault("hash")?.ToString() ?? "";
            return side.Tasks.TryGetValue((record.CorrelationId, role, task, actor.Name, key, hash), out var queue)
                && queue.TryDequeue(out var content) ? content : null;
        }

        private static bool Take(Dictionary<string, int> credits, string key)
        {
            if (credits.GetValueOrDefault(key) <= 0) return false;
            credits[key]--;
            return true;
        }

        private static bool Contains(List<string> superset, List<string> subset)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var s in superset) counts[s] = counts.GetValueOrDefault(s) + 1;
            foreach (var s in subset)
            {
                if (counts.GetValueOrDefault(s) <= 0) return false;
                counts[s]--;
            }
            return true;
        }

        private void DrainNovel(List<(Side Side, OrgEnvelope Env, int Depth)> pending)
        {
            for (int n = 0; n < pending.Count; n++)
            {
                _ct.ThrowIfCancellationRequested();
                var (side, env, depth) = pending[n];
                var acc = side.Acc(env.CorrelationId);
                if (_novelTurns >= _options.MaxNovelTurns || depth > _options.MaxNovelDepth)
                {
                    _novelLimitHit = true;
                    CorrAcc.Note(acc.Uncertain, "Candidate-only follow-up turns exceeded the comparison bounds.");
                    continue;
                }
                _novelTurns++;
                var pool = _poolsByEnvelope.GetValueOrDefault(env.EnvelopeId) ?? new EffectPool { BaselineKnown = false };
                var turn = Deliver(side, env, pool, [], depth, novel: pending);
                turn.Note ??= "Candidate-only turn beyond the recording (delivery order assumed: right after its cause).";
                if (Focus(env.CorrelationId))
                    AddStep(null, Origin.ActorEmit, env, new TurnResult { Outcome = "not_delivered", Note = "Not in the recording." }, turn, novel: true);
            }
            pending.Clear();
        }

        private void AddStep(int? index, Origin origin, OrgEnvelope env, TurnResult b, TurnResult c, bool novel = false)
        {
            if (_steps.Count >= _options.MaxFocusSteps)
            {
                _stepsTruncated = true;
                return;
            }
            bool diverged = b.Outcome != c.Outcome
                || !b.Decisions.SequenceEqual(c.Decisions, StringComparer.Ordinal)
                || !b.Intents.Select(x => x.Key).SequenceEqual(c.Intents.Select(x => x.Key), StringComparer.Ordinal);
            _steps.Add(new CounterfactualStep(_steps.Count + 1, index, novel ? "candidate_only" : OriginName(origin),
                env.Sender, env.Target, env.MsgType, env.Payload.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList(),
                b.View(), c.View(), diverged));
        }

        /// <summary>Runs one isolated kernel turn on <paramref name="side"/>, satisfying effects only from recorded results.</summary>
        private TurnResult Deliver(Side side, OrgEnvelope rawEnv, EffectPool pool, IReadOnlyList<object?> recorded, int depth,
            List<(Side, OrgEnvelope, int)>? novel = null)
        {
            var corr = rawEnv.CorrelationId;
            var acc = side.Acc(corr);
            var result = new TurnResult();
            side.Received.Add(rawEnv.EnvelopeId);

            if (!side.Actors.TryGetValue(rawEnv.Target, out var actor))
            {
                result.Outcome = "incompatible";
                result.Detail = side.Opaque.Contains(rawEnv.Target)
                    ? $"{rawEnv.Target} is not a stateful actor in this law."
                    : $"Actor {rawEnv.Target} does not exist in this law.";
                if (side.IsBaseline)
                {
                    pool.BaselineKnown = false;
                    CorrAcc.Note(acc.Incompatible, result.Detail);
                }
                else
                {
                    CorrAcc.Note(acc.Incompatible, result.Detail);
                    NoteIncompatibility(result.Detail);
                }
                return result;
            }

            OrgEnvelope env;
            try
            {
                env = side.Messages.ContainsKey(rawEnv.MsgType) ? OrgValueTypes.CoerceEnvelope(rawEnv, side.Messages) : rawEnv;
            }
            catch (OrgValueTypeException ex)
            {
                result.Outcome = "incompatible";
                result.Detail = ex.Message;
                CorrAcc.Note(acc.Incompatible, ex.Message);
                if (side.IsBaseline) pool.BaselineKnown = false;
                else NoteIncompatibility(ex.Message);
                return result;
            }

            var key = OrgStepKernel.ResolveEntityKey(actor, env.Payload);
            result.Key = key;
            var skey = (actor.Name, key);
            var state = side.States.TryGetValue(skey, out var st) ? st : ActorInstanceState.CreateInitial(actor);
            if (side.Tainted.Contains(skey))
                CorrAcc.Note(acc.Uncertain, $"{actor.Name}[{key}] state depends on an earlier turn that could not be replayed.");

            OrgStepKernel.TurnSession session;
            try
            {
                session = side.Kernel.BeginTurn(actor, key, state.Clone(), env);
            }
            catch (OrgAclDeniedException ex)
            {
                result.Outcome = "rejected";
                result.Detail = ex.Message;
                CorrAcc.Note(acc.Incompatible, ex.Message);
                if (side.IsBaseline) pool.BaselineKnown = false;
                else NoteIncompatibility(ex.Message);
                return result;
            }

            acc.Turns++;
            StepOutcome step;
            try
            {
                step = session.Advance();
                int idx = 0;
                while (step is NeedPreCommitEffect need)
                {
                    var (sig, kindName, display) = EffectSig(side, need.Effect);
                    CountEffect(side, need.Effect);
                    AddIntent(result, acc, display, $"pre|{Hash(sig)}");
                    object? value;
                    if (side.IsBaseline)
                    {
                        if (idx >= recorded.Count)
                        {
                            side.MissingEffects++;
                            pool.BaselineKnown = false;
                            return Unknown(side, acc, skey, result,
                                $"The recording has no result for {display} (incomplete trace).", baselineGap: true);
                        }
                        value = recorded[idx++];
                        pool.Add(sig, kindName, value);
                    }
                    else if (!pool.BaselineKnown)
                    {
                        return Unknown(side, acc, skey, result,
                            $"Needs {display}, but no recorded baseline request is available to reuse.");
                    }
                    else if (!pool.TryTake(sig, out value))
                    {
                        return Unknown(side, acc, skey, result, pool.HasKindName(kindName)
                            ? $"Requests {display} with different arguments than recorded; its result is unknown."
                            : $"Requests {display}, which the recording never made; its result is unknown.");
                    }
                    step = session.Resume(need.ContinuationId, value);
                }
                if (side.IsBaseline && idx != recorded.Count)
                {
                    pool.BaselineKnown = false;
                    CorrAcc.Note(acc.TraceGaps, "The recorded turn contains effect results not requested by the baseline.");
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or OverflowException
                or FormatException or ArgumentException or OrgValueTypeException or NotSupportedException or InvalidCastException)
            {
                result.Outcome = "error";
                result.Detail = ex.Message;
                CorrAcc.Note(acc.Uncertain, $"Kernel error on {actor.Name}[{key}]: {ex.Message}");
                side.Tainted.Add(skey);
                return result;
            }

            switch (step)
            {
                case DuplicateEnvelopeIgnored:
                    result.Outcome = "duplicate";
                    break;
                case GuardBlocked gb:
                    result.Outcome = "guard_blocked";
                    result.Detail = gb.Detail;
                    break;
                case Stashed stashed:
                    result.Outcome = "stashed";
                    result.Detail = stashed.Detail;
                    side.States[skey] = stashed.UpdatedState;
                    side.Stashed.Add(env.EnvelopeId);
                    break;
                case ContractViolation cv:
                    result.Outcome = "violation";
                    result.Detail = $"{cv.Code}: {cv.Detail}";
                    acc.Violations.Add($"{actor.Name} on {env.MsgType}: {result.Detail}");
                    break;
                case Committed c:
                    result.Outcome = "committed";
                    side.States[skey] = c.NewState;
                    acc.LearnVerdict = LearnLoopEngine.SelectVerdict(c, acc.LearnVerdict);
                    foreach (var d in c.DecisionsEvaluated)
                    {
                        var text = $"{d.DecisionName} → {d.ResultSummary}";
                        result.Decisions.Add(text);
                        acc.Decisions.Add(text);
                        acc.LastDecision = text;
                    }
                    ProcessOutbox(side, actor, key, env, c, result, acc, depth, novel);
                    break;
            }
            acc.LastTurnOutcome = result.Outcome;
            return result;
        }

        private static TurnResult Unknown(Side side, CorrAcc acc, (string Actor, string Key) skey, TurnResult result, string reason, bool baselineGap = false)
        {
            result.Outcome = "unknown";
            result.Detail = reason;
            side.Tainted.Add(skey);
            CorrAcc.Note(acc.Uncertain, reason);
            if (baselineGap) CorrAcc.Note(acc.TraceGaps, reason);
            return result;
        }

        private void NoteIncompatibility(string detail)
        {
            if (_incompatibilities.Count < 25 && !_incompatibilities.Contains(detail)) _incompatibilities.Add(detail);
        }

        private static void CountEffect(Side side, PreCommitEffect effect)
        {
            switch (effect)
            {
                case EvalJudgeEffect je: Usage.Bump(side.Usage.Judges, je.JudgeName); break;
                case InvokePreCommitToolEffect te: Usage.Bump(side.Usage.Tools, te.ToolName); break;
                case InvokeExternFnEffect ee: Usage.Bump(side.Usage.Externs, ee.ExternDecl.Name); break;
            }
        }

        private void ProcessOutbox(Side side, ActorDecl actor, string key, OrgEnvelope env, Committed c, TurnResult result,
            CorrAcc acc, int depth, List<(Side, OrgEnvelope, int)>? novel)
        {
            var corr = env.CorrelationId;
            int emitSeq = 0;
            foreach (var eff in c.Outbox)
            {
                switch (eff)
                {
                    case EmitMessageOutbox em when em.Target == ExternalIngressGuard.ExternalTarget:
                    {
                        var label = OutputLabel(em.MsgType, em.Payload);
                        AddIntent(result, acc, $"output {label}", $"out|{em.MsgType}|{Hash(Canon(em.Payload))}");
                        acc.LastOutput = label;
                        acc.OutputValue = em.Payload.GetValueOrDefault("status")?.ToString() ?? em.MsgType;
                        break;
                    }
                    case EmitMessageOutbox em when side.Opaque.Contains(em.Target):
                    {
                        AddOpaqueInput(side, corr, em.Target, EmitSig(corr, actor.Name, em.Target, em.MsgType, em.Payload));
                        if (side.AgentNames.Contains(em.Target))
                        {
                            Usage.Bump(side.Usage.Agents, em.Target);
                            AddIntent(result, acc, $"dispatch {em.Target} ({em.MsgType})", $"agent|{em.Target}|{em.MsgType}|{Hash(Canon(em.Payload))}");
                        }
                        break;
                    }
                    case EmitMessageOutbox em when side.Actors.ContainsKey(em.Target):
                    {
                        var sig = EmitSig(corr, actor.Name, em.Target, em.MsgType, em.Payload);
                        int available = _futureEmits.GetValueOrDefault(sig) - side.EmitCredits.GetValueOrDefault(sig);
                        if (available > 0)
                        {
                            side.EmitCredits[sig] = side.EmitCredits.GetValueOrDefault(sig) + 1;
                        }
                        else if (side.IsBaseline)
                        {
                            side.UnrecordedEmits++;
                            CorrAcc.Note(acc.TraceGaps, $"The baseline emits {em.MsgType} to {em.Target}, but the recording has no matching delivery (still in flight, failed, or not recorded).");
                        }
                        else if (novel is not null)
                        {
                            var id = $"cf:{env.EnvelopeId}:{++emitSeq}";
                            novel.Add((side, new OrgEnvelope(id, corr, actor.Name, em.Target, em.MsgType, em.Payload, env.RootEnvelopeId), depth + 1));
                        }
                        break;
                    }
                    case EmitMessageOutbox em:
                        CorrAcc.Note(acc.Uncertain, $"Emit to undeclared target {em.Target} ignored.");
                        break;
                    case InvokeIrreversibleToolOutbox irr:
                        Usage.Bump(side.Usage.Irreversible, irr.ToolName);
                        AddIntent(result, acc, $"call {irr.ToolName}.{irr.OpName}", $"irr|{irr.ToolName}.{irr.OpName}|{Hash(Canon(irr.NamedArgs))}");
                        break;
                    case RoleTaskOutbox rt:
                    {
                        Usage.Bump(side.Usage.Approvals, rt.RoleName);
                        var argHash = Hash(Canon(rt.ContextArgs) + "|" + side.TaskDefinitions[rt.TaskName] + "|" + rt.BoundHash);
                        var k = (corr, rt.RoleName, rt.TaskName, actor.Name, key, rt.BoundHash);
                        if (!side.Tasks.TryGetValue(k, out var q)) side.Tasks[k] = q = new Queue<string>();
                        q.Enqueue(argHash);
                        AddIntent(result, acc, $"request approval {rt.TaskName} from {rt.RoleName}", $"task|{rt.RoleName}|{rt.TaskName}|{argHash}");
                        break;
                    }
                    case EscalateOutbox esc:
                        Usage.Bump(side.Usage.Escalations, esc.RoleName);
                        AddIntent(result, acc, $"escalate to {esc.RoleName}", $"esc|{esc.RoleName}|{esc.Reason}");
                        break;
                    case AppendMemoryOutbox am:
                        AddIntent(result, acc, $"append memory {am.MemoryName}", $"mem|{am.MemoryName}|{Hash(am.Entry)}");
                        break;
                    case CurateMemoryOutbox cm:
                        AddIntent(result, acc, $"propose memory {cm.MemoryName}", $"cur|{cm.MemoryName}|{Hash(cm.Entry)}");
                        break;
                    case ScheduleTimerOutbox t:
                        side.Timers[$"{actor.Name}\u0001{key}\u0001{OrgStepKernel.TimerMsgType(t.TimerName)}"] = t.EveryDuration is not null;
                        AddIntent(result, acc, $"schedule timer {t.TimerName}", $"timer|{t.TimerName}|{t.AfterDuration}|{t.EveryDuration}");
                        break;
                    case CancelTimerOutbox t:
                        side.Timers.Remove($"{actor.Name}\u0001{key}\u0001{OrgStepKernel.TimerMsgType(t.TimerName)}");
                        break;
                    case ScheduleReminderOutbox t:
                        side.Timers[$"{actor.Name}\u0001{key}\u0001{OrgStepKernel.ReminderMsgType(t.ReminderName)}"] = t.EveryDuration is not null;
                        AddIntent(result, acc, $"schedule reminder {t.ReminderName}", $"rem|{t.ReminderName}|{t.AfterDuration}|{t.EveryDuration}");
                        break;
                    case CancelReminderOutbox t:
                        side.Timers.Remove($"{actor.Name}\u0001{key}\u0001{OrgStepKernel.ReminderMsgType(t.ReminderName)}");
                        break;
                }
            }

            foreach (var un in c.UnstashedToReplay)
            {
                side.Stashed.Remove(un.EnvelopeId);
                int available = _futureRedeliveries.GetValueOrDefault(un.EnvelopeId) - side.UnstashCredits.GetValueOrDefault(un.EnvelopeId);
                if (available > 0)
                    side.UnstashCredits[un.EnvelopeId] = side.UnstashCredits.GetValueOrDefault(un.EnvelopeId) + 1;
                else if (side.IsBaseline)
                    CorrAcc.Note(acc.TraceGaps, $"The baseline releases stashed {un.MsgType}, but the recording has no redelivery.");
                else novel?.Add((side, un, depth + 1));
            }
        }

        private static void AddIntent(TurnResult result, CorrAcc acc, string display, string key)
        {
            var intent = new Intent(display, key);
            result.Intents.Add(intent);
            acc.Intents.Add(intent);
        }

        private static void FinishOpenWork(Side side)
        {
            foreach (var (k, q) in side.Tasks)
            {
                if (q.Count == 0) continue;
                var acc = side.Acc(k.Correlation);
                CorrAcc.Note(acc.Open, $"Awaiting {k.Task} from {k.Role} (no recorded response).");
            }
        }

        // ------------------------------------------------------------ Report

        public StructuralReplayReport Score(IReadOnlyList<FrozenEvalLabel> labels)
        {
            // ResolveObjective requires any supplied labels to match the declared frozen evaluator.
            bool inherited = _baselineSpec.LearnLoops.Any(l => l.EvaluatorIsFrozen);
            var outcomes = new Dictionary<string, string>(StringComparer.Ordinal);
            var inconclusive = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var violations = new List<string>();
            int turns = 0;
            foreach (var corr in _corrOrder)
            {
                var diff = BuildDiff(corr);
                var acc = _cand.Acc(corr);
                turns += acc.Turns;
                violations.AddRange(acc.Violations.Select(v => $"{corr}: {v}"));
                if (diff.Status != CounterfactualStatuses.Replayed)
                    inconclusive[corr] = string.Join("; ", diff.Reasons);
                else if (acc.Open.Count > 0 || acc.LastTurnOutcome == "stashed")
                    inconclusive[corr] = acc.Open.FirstOrDefault() ?? "Waiting for an unrecorded delivery.";
                else if ((inherited ? acc.LearnVerdict : acc.OutputValue ?? acc.LearnVerdict) is { } outcome)
                    outcomes[corr] = outcome;
            }

            double weight = 0;
            int matches = 0;
            foreach (var label in labels)
            {
                if (!outcomes.TryGetValue(label.CorrelationId, out var outcome))
                {
                    if (_cand.Acc(label.CorrelationId).Violations.Count == 0)
                        inconclusive.TryAdd(label.CorrelationId, "No recorded outcome for the frozen label.");
                    continue;
                }
                if (!StringComparer.OrdinalIgnoreCase.Equals(outcome, label.ExpectedVerdict)) continue;
                matches++;
                weight += label.Weight;
            }
            return new(weight / labels.Sum(l => l.Weight), labels.Count, matches, turns, outcomes, inconclusive, violations);
        }

        public CounterfactualReport BuildReport(bool truncated, List<string> limits)
        {
            if (_novelLimitHit)
                limits.Add($"Candidate-only follow-up turns were capped at {_options.MaxNovelTurns} (depth {_options.MaxNovelDepth}).");

            var diffs = new List<CounterfactualCorrelationDiff>();
            foreach (var corr in _corrOrder)
                diffs.Add(BuildDiff(corr));

            int unchanged = 0, changed = 0, outcomeChanged = 0, intentChanged = 0, uncertain = 0, incompatible = 0, incomplete = 0;
            foreach (var d in diffs)
            {
                switch (d.Status)
                {
                    case CounterfactualStatuses.Replayed:
                        if (d.OutcomeChanged || d.IntentChanged) changed++; else unchanged++;
                        if (d.OutcomeChanged) outcomeChanged++;
                        if (d.IntentChanged) intentChanged++;
                        break;
                    case CounterfactualStatuses.Uncertain: uncertain++; break;
                    case CounterfactualStatuses.Incompatible: incompatible++; break;
                    default: incomplete++; break;
                }
            }

            static int Rank(CounterfactualCorrelationDiff d) => d.Status switch
            {
                CounterfactualStatuses.Replayed => 0,
                CounterfactualStatuses.Incompatible => 1,
                CounterfactualStatuses.Uncertain => 2,
                _ => 3
            };
            var interesting = diffs
                .Select((d, i) => (d, i))
                .Where(x => x.d.Status != CounterfactualStatuses.Replayed || x.d.OutcomeChanged || x.d.IntentChanged)
                .OrderBy(x => Rank(x.d)).ThenByDescending(x => x.i)
                .Select(x => x.d)
                .ToList();
            var listed = interesting.Take(_options.MaxListedCorrelations).ToList();

            var population = new CounterfactualPopulation(diffs.Count, unchanged, changed, outcomeChanged, intentChanged,
                uncertain, incompatible, incomplete, changed + uncertain + incompatible + incomplete, listed, interesting.Count > listed.Count);

            CounterfactualFocus? focus = null;
            if (_options.FocusCorrelationId is { } fid)
            {
                var fd = diffs.FirstOrDefault(d => d.CorrelationId == fid);
                focus = new CounterfactualFocus(fid, fd is not null, fd, _steps, _stepsTruncated);
            }

            var (bc, bl) = OrgBundle.ComputeHashes(_baselineSpec);
            var (cc, cl) = OrgBundle.ComputeHashes(_candidateSpec);
            var classification = SafeClassify();
            // Tunable overrides are not part of the bundle hashes, so StateMigrator sees an identical bundle.
            if (classification.Classification == "NO_SEMANTIC_CHANGE" && TunablesChanged)
                classification = classification with
                {
                    Detail = "Same bundle (contract_sha256 and law_sha256 identical); only tunable overrides differ, so it deploys as a configuration change. This is about deployment, not behaviour: see the replayed outcomes."
                };
            var diagnostics = StaticAnalyzer.Analyze(_candidateSpec)
                .Where(d => d.Severity is "ERROR" or "WARNING")
                .Take(20)
                .Select(d => new CounterfactualDiagnostic(d.Severity, d.Code, d.Message))
                .ToList();
            if (_candidateSpec.Name != _baselineSpec.Name)
                NoteIncompatibility($"Candidate org is named {_candidateSpec.Name}, not {_baselineSpec.Name}.");

            var traceNotes = new List<string>();
            if (truncated) traceNotes.Add("The recording was truncated: earlier turns are missing, so actor state at the start of the window is reconstructed from defaults.");
            if (_base.MissingEffects > 0) traceNotes.Add($"{_base.MissingEffects} baseline turn(s) needed effect results the recording does not hold.");
            if (_unreproducedDeliveries > 0) traceNotes.Add($"{_unreproducedDeliveries} recorded delivery(ies) were not reproduced by the baseline replay and were treated as recorded inputs.");
            if (_base.UnrecordedEmits > 0) traceNotes.Add($"{_base.UnrecordedEmits} baseline emit(s) have no matching recorded delivery.");
            if (_base.Corr.Values.Any(a => a.Incompatible.Count > 0)) traceNotes.Add("Some recorded turns do not fit the baseline law (recorded under a different version?).");

            var trace = new CounterfactualTraceInfo(_records.Count, diffs.Count, _ingress, _derived, _redeliveries, truncated,
                _base.MissingEffects, _unreproducedDeliveries, _base.UnrecordedEmits, traceNotes);

            var assumptions = new List<string>
            {
                "Recorded envelopes are replayed in recording (turn-completion) order with fresh, isolated actor state; no live state, tool, judge, agent, outbox or timer is touched.",
                "A recorded effect result is reused only for a byte-identical request (same kind, name and canonical arguments) on the same envelope.",
                "Deliveries caused by the baseline (emits, approval responses, agent outputs, timer fires, unstash redeliveries) reach the candidate only if the candidate produces the same cause.",
                "Candidate-only follow-up turns run immediately after their cause and may not request effects; recorded human decisions are never re-applied to changed approval requests.",
                "Costs are estimates from replayed call counts and the unit prices listed; calls without a known price are counted, not priced."
            };

            return new CounterfactualReport(
                Schema,
                new CounterfactualSpecInfo(_baselineSpec.Name, _baselineSpec.Version, bc, bl, _baseTunables),
                new CounterfactualSpecInfo(_candidateSpec.Name, _candidateSpec.Version, cc, cl, _candTunables),
                new CounterfactualCompatibility(classification.Classification, classification.Detail, diagnostics, _incompatibilities),
                trace,
                population,
                BuildCosts(),
                focus,
                BuildProof(population),
                assumptions,
                truncated || limits.Count > 0,
                limits);
        }

        private BundleDiffClassification SafeClassify()
        {
            try { return StateMigrator.ClassifyUpgrade(_baselineSpec, _candidateSpec); }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or KeyNotFoundException or ArgumentException)
            {
                return new BundleDiffClassification("UNKNOWN", ex.Message);
            }
        }

        private bool TunablesChanged => !_baseTunables.OrderBy(kv => kv.Key).SequenceEqual(_candTunables.OrderBy(kv => kv.Key));

        private CounterfactualProof BuildProof(CounterfactualPopulation population)
        {
            var notes = new List<string>
            {
                "Replay agreement on recorded traffic is evidence, not a proof: unseen inputs and orderings are not covered.",
                "Run `aorg verify` / `aorg prove` on the candidate before deploying it."
            };
            bool sameSpec = ReferenceEquals(_baselineSpec, _candidateSpec)
                || OrgBundle.ComputeIrSha256(_baselineSpec) == OrgBundle.ComputeIrSha256(_candidateSpec);
            if (sameSpec && TunablesChanged)
            {
                int undecided = population.Correlations - population.Unchanged - population.Changed;
                return new CounterfactualProof(false, "tunable_envelope",
                    "Only tunables changed, within their declared bounds. Existing proofs apply only within the scope they actually covered. "
                    + $"Replay found changes in {population.Changed} of {population.Correlations} recorded request(s); {undecided} undecided.",
                    notes);
            }
            if (sameSpec)
                return new CounterfactualProof(false, "identical_law", "The candidate law and tunables are identical to the active law.", notes);
            return new CounterfactualProof(false, "none",
                "The candidate changes the law. No formal property of the candidate was established by this comparison.", notes);
        }

        private CounterfactualCostModel Costs => _options.Costs ?? new CounterfactualCostModel();

        private CounterfactualCosts BuildCosts()
        {
            var lines = new List<CounterfactualCostLine>();
            double bUsd = 0, cUsd = 0;
            int bUnpriced = 0, cUnpriced = 0;
            var model = Costs;

            void Lines(string category, Func<Usage, Dictionary<string, int>> pick, Func<string, Side, double?> price, bool billable)
            {
                var names = pick(_base.Usage).Keys.Union(pick(_cand.Usage).Keys).OrderBy(n => n, StringComparer.Ordinal);
                foreach (var name in names)
                {
                    int b = pick(_base.Usage).GetValueOrDefault(name), c = pick(_cand.Usage).GetValueOrDefault(name);
                    double? bp = billable ? price(name, _base) : null, cp = billable ? price(name, _cand) : null;
                    double? unit = cp ?? bp;
                    double? bTotal = bp is { } x ? x * b : null, cTotal = cp is { } y ? y * c : null;
                    if (billable)
                    {
                        if (bTotal is { } bt) bUsd += bt; else bUnpriced += b;
                        if (cTotal is { } ctl) cUsd += ctl; else cUnpriced += c;
                    }
                    lines.Add(new CounterfactualCostLine(category, name, b, c, unit, bTotal, cTotal));
                }
            }

            double? ToolPrice(string name, Side side)
                => model.ToolUsd?.TryGetValue(name, out var p) == true ? p
                    : side.Tools.TryGetValue(name, out var t) && t.CostUsd > 0 ? t.CostUsd : null;

            Lines("judge", u => u.Judges, (n, _) => model.JudgeUsd?.TryGetValue(n, out var p) == true ? p : null, true);
            Lines("agent", u => u.Agents, (n, _) => model.AgentUsd?.TryGetValue(n, out var p) == true ? p : null, true);
            Lines("tool", u => u.Tools, ToolPrice, true);
            Lines("irreversible_tool", u => u.Irreversible, ToolPrice, true);
            Lines("extern", u => u.Externs, (_, _) => null, false);
            Lines("approval", u => u.Approvals, (_, _) => null, false);
            Lines("escalation", u => u.Escalations, (_, _) => null, false);

            int bApprovals = _base.Usage.Approvals.Values.Sum(), cApprovals = _cand.Usage.Approvals.Values.Sum();
            return new CounterfactualCosts(lines, Math.Round(bUsd, 6), Math.Round(cUsd, 6), bUnpriced, cUnpriced,
                bApprovals, cApprovals,
                _base.Usage.Escalations.Values.Sum(), _cand.Usage.Escalations.Values.Sum(),
                model.MinutesPerApproval is { } m ? m * bApprovals : null,
                model.MinutesPerApproval is { } m2 ? m2 * cApprovals : null,
                model.Sources);
        }

        private CounterfactualCorrelationDiff BuildDiff(string corr)
        {
            var b = _base.Corr.GetValueOrDefault(corr) ?? new CorrAcc();
            var c = _cand.Corr.GetValueOrDefault(corr) ?? new CorrAcc();
            var bs = Summary(b);
            var cs = Summary(c);
            var reasons = new List<string>();
            string status;
            if (b.Incompatible.Count > 0 || b.TraceGaps.Count > 0)
            {
                status = CounterfactualStatuses.IncompleteTrace;
                reasons.AddRange(b.TraceGaps);
                reasons.AddRange(b.Incompatible);
                reasons.AddRange(b.Uncertain);
            }
            else if (c.Incompatible.Count > 0)
            {
                status = CounterfactualStatuses.Incompatible;
                reasons.AddRange(c.Incompatible);
            }
            else if (b.Uncertain.Count > 0 || c.Uncertain.Count > 0)
            {
                status = CounterfactualStatuses.Uncertain;
                reasons.AddRange(b.Uncertain);
                reasons.AddRange(c.Uncertain);
            }
            else status = CounterfactualStatuses.Replayed;

            var bKeys = b.Intents.Select(i => i.Key).OrderBy(k => k, StringComparer.Ordinal);
            var cKeys = c.Intents.Select(i => i.Key).OrderBy(k => k, StringComparer.Ordinal);
            bool intentChanged = !bKeys.SequenceEqual(cKeys, StringComparer.Ordinal);
            bool outcomeChanged = bs.Outcome != cs.Outcome;
            return new CounterfactualCorrelationDiff(corr, status, outcomeChanged, intentChanged, bs, cs, reasons.Distinct().Take(12).ToList());
        }

        private static CounterfactualSideSummary Summary(CorrAcc acc)
        {
            string outcome = acc.Violations.Count > 0 ? "Contract violation"
                : acc.LastOutput is { } o ? o
                : acc.Open.FirstOrDefault(n => n.StartsWith("Awaiting ", StringComparison.Ordinal)) is { } open ? open.Split(" (", 2)[0]
                : acc.LastDecision is { } d ? d
                : acc.LastTurnOutcome switch
                {
                    null => "Not reached",
                    "guard_blocked" => "Guard blocked",
                    "stashed" => "Waiting (stashed)",
                    "rejected" => "Rejected by routing ACL",
                    "unknown" => "Unknown",
                    "incompatible" => "Incompatible",
                    "duplicate" => "Duplicate ignored",
                    _ => "No external outcome"
                };
            var notes = acc.TraceGaps.Concat(acc.Open).Distinct().Take(12).ToList();
            return new CounterfactualSideSummary(outcome, acc.Intents.Select(i => i.Display).ToList(), acc.Decisions.ToList(),
                acc.Turns, acc.Open.Count > 0, notes);
        }
    }

    // ---------------------------------------------------------------- Helpers

    private static Dictionary<string, object?> ToPayload(IReadOnlyDictionary<string, object?> payload)
        => payload.ToDictionary(kv => kv.Key, kv => kv.Value is JsonElement je ? OrgValueTypes.FromJson(je) : kv.Value, StringComparer.Ordinal);

    private static Dictionary<string, object?>? TryCoerce(Side side, string msgType, IReadOnlyDictionary<string, object?> payload)
    {
        if (!side.Messages.TryGetValue(msgType, out var decl)) return null;
        try { return OrgValueTypes.CoercePayload(payload, decl); }
        catch (OrgValueTypeException) { return null; }
    }

    private static string EmitSig(string corr, string sender, string target, string msgType, IReadOnlyDictionary<string, object?> payload)
        => string.Join('\u0001', "emit", corr, sender, target, msgType, Canon(payload));

    private static (string Sig, string KindName, string Display) EffectSig(Side side, PreCommitEffect effect) => effect switch
    {
        EvalJudgeEffect je => ($"judge\u0001{je.JudgeName}\u0001{side.JudgeDefinitions[je.JudgeName]}\u0001{Canon(je.Evidence)}", $"judge\u0001{je.JudgeName}", $"judge {je.JudgeName}"),
        InvokePreCommitToolEffect te => ($"tool\u0001{te.ToolName}.{te.OpName}\u0001{Canon(te.NamedArgs)}", $"tool\u0001{te.ToolName}.{te.OpName}", $"tool {te.ToolName}.{te.OpName}"),
        InvokeExternFnEffect ee => ($"extern\u0001{ee.ExternDecl.Name}\u0001{Canon(ee.NamedArgs)}", $"extern\u0001{ee.ExternDecl.Name}", $"extern {ee.ExternDecl.Name}"),
        EvalDecisionEffect de => ($"decision\u0001{de.Decision.Name}\u0001{Canon(de.Args)}", $"decision\u0001{de.Decision.Name}", $"decision {de.Decision.Name}"),
        _ => (effect.GetType().Name, effect.GetType().Name, effect.GetType().Name)
    };

    private static readonly string[] StatusFields = ["status", "verdict", "decision", "outcome", "result"];

    private static string OutputLabel(string msgType, IReadOnlyDictionary<string, object?> payload)
    {
        foreach (var f in StatusFields)
            if (payload.TryGetValue(f, out var v) && v is string s && s.Length is > 0 and <= 64)
                return $"{msgType}: {s}";
        return msgType;
    }

    private static string Hash(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

    /// <summary>Order- and representation-insensitive rendering: sets and object keys sorted, numbers compared numerically.</summary>
    internal static string Canon(object? value)
    {
        var sb = new StringBuilder();
        Write(sb, value, 0);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, object? v, int depth)
    {
        if (depth > 64) { sb.Append("\"…\""); return; }
        switch (v)
        {
            case null: sb.Append("null"); break;
            case JsonElement je: Write(sb, OrgValueTypes.FromJson(je), depth); break;
            case string s: sb.Append(JsonSerializer.Serialize(s)); break;
            case bool b: sb.Append(b ? "true" : "false"); break;
            case int or long or decimal or short or byte or uint or ulong:
                sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture));
                break;
            case double or float:
                sb.Append(Convert.ToDouble(v, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture));
                break;
            case HashSet<string> hs:
                sb.Append('[');
                sb.AppendJoin(',', hs.OrderBy(x => x, StringComparer.Ordinal).Select(x => JsonSerializer.Serialize(x)));
                sb.Append(']');
                break;
            case IReadOnlyDictionary<string, object?> rd: WriteMap(sb, rd.Select(kv => (kv.Key, kv.Value)), depth); break;
            case IDictionary<string, object?> d: WriteMap(sb, d.Select(kv => (kv.Key, kv.Value)), depth); break;
            case IDictionary nd:
                WriteMap(sb, nd.Cast<DictionaryEntry>().Select(e => (Convert.ToString(e.Key, CultureInfo.InvariantCulture) ?? "", e.Value)), depth);
                break;
            case IEnumerable e:
                sb.Append('[');
                bool first = true;
                foreach (var item in e)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    Write(sb, item, depth + 1);
                }
                sb.Append(']');
                break;
            default:
                try { Write(sb, JsonSerializer.SerializeToElement(v), depth + 1); }
                catch (NotSupportedException) { sb.Append(JsonSerializer.Serialize(v.ToString())); }
                break;
        }
    }

    private static void WriteMap(StringBuilder sb, IEnumerable<(string Key, object? Value)> entries, int depth)
    {
        sb.Append('{');
        bool first = true;
        foreach (var (k, val) in entries.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append(JsonSerializer.Serialize(k)).Append(':');
            Write(sb, val, depth + 1);
        }
        sb.Append('}');
    }
}
