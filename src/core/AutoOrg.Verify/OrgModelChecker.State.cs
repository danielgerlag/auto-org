using System.Collections.Immutable;
using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public static partial class OrgModelChecker
{
    private sealed record MsgEnvelope(string Sender, string Target, string MsgType, Dictionary<string, object?> Payload, int AgentTurn = 0, int AgentToolCalls = 0, int Corr = 0)
    {
        // The cached core excludes both activation counters, which change on continuation.
        private string? _rendered;
        public string RenderedCore => _rendered ??= RenderMessageCore(new StringBuilder(), this, null);
    }

    /// <summary>Committed fields and effect history, shared read-only until a turn replaces the instance.</summary>
    private sealed class Instance(Dictionary<string, object?> fields, HashSet<string>? effectLedger = null)
    {
        private string? _rendered;
        public Dictionary<string, object?> Fields { get; } = fields;
        public HashSet<string>? EffectLedger { get; } = effectLedger is { Count: > 0 } ? effectLedger : null;
        public ActorInstanceState ForTurn() => new(Fields, effectLedger: EffectLedger);

        public void Render(StringBuilder sb, Func<string, string>? map)
        {
            AppendMap(sb, Fields, map);
            if (EffectLedger is not null) AppendValue(sb, EffectLedger, null);
        }

        public string Rendered
        {
            get
            {
                if (_rendered is null)
                {
                    var sb = new StringBuilder();
                    Render(sb, null);
                    _rendered = sb.ToString();
                }
                return _rendered;
            }
        }
    }
    private sealed record PendingRoleTask(string ActorName, string Key, string RoleName, string TaskName, string BoundHash, int Corr = 0);
    private sealed record ScheduledTick(string ActorName, string Key, string Name, bool IsRepeating, int Corr = 0);
    private sealed record TickCounter(bool IsReminder, string ActorName, string Key, string Name);
    private sealed record Escalation(string Role, string Key);

    /// <summary>A reentrant actor turn parked at a pre-commit effect while other turns interleave.</summary>
    private sealed record SuspendedTurn(OrgStepKernel.TurnSession Session, NeedPreCommitEffect Pending, string PendingKind, string PendingName, int Corr = 0);

    /// <summary>What one correlation (one request and everything it causes) has spent so far.</summary>
    private readonly record struct CorrTally(double CostUsd, int Tokens, int Steps)
    {
        public static CorrTally Max(CorrTally a, CorrTally b) =>
            new(Math.Max(a.CostUsd, b.CostUsd), Math.Max(a.Tokens, b.Tokens), Math.Max(a.Steps, b.Steps));
    }

    /// <summary>One input budget. Keep agent Id tuples ordered and individually renameable under symmetry.</summary>
    private sealed class WorldInputGroup(int declaration, string[] keys) : IEquatable<WorldInputGroup>
    {
        public int Declaration { get; } = declaration;
        public string[] Keys { get; } = keys;

        public bool Equals(WorldInputGroup? other) =>
            other is not null && Declaration == other.Declaration && Keys.AsSpan().SequenceEqual(other.Keys);
        public override bool Equals(object? obj) => Equals(obj as WorldInputGroup);
        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(Declaration);
            foreach (var key in Keys) hash.Add(key);
            return hash.ToHashCode();
        }
    }

    /// <summary>
    /// One explored world state. Actor field dictionaries are never mutated once stored here (a turn commits a new
    /// dictionary), so <see cref="Clone"/> can share them between states.
    /// </summary>
    private sealed partial class WorldState
    {
        public static readonly IReadOnlyDictionary<string, double> EmptyTunables =
            new Dictionary<string, double>(StringComparer.Ordinal);

        // ActorName -> Key -> Field -> Value
        public Dictionary<string, Dictionary<string, Instance>> ActorStates { get; init; } = new(StringComparer.Ordinal);
        public List<MsgEnvelope> Mailbox { get; init; } = [];
        public ImmutableList<(string Key, MsgEnvelope Message)> Stash { get; set; } = [];
        private IReadOnlyDictionary<string, double> _tunables = EmptyTunables;
        /// <summary>Fixed tunable assignment chosen so far on this exploration path (lazily populated on first read).</summary>
        public IReadOnlyDictionary<string, double> Tunables { get => _tunables; set { _tunables = value; _tailRendered = null; } }
        // Immutable, so clones share them until a transition changes one.
        // Setting any of them drops the cached rendering of this part of the state.
        private ImmutableList<PendingRoleTask> _roleTasks = [];
        private ImmutableHashSet<ScheduledTick> _timers = [];
        private ImmutableHashSet<ScheduledTick> _reminders = [];
        private ImmutableDictionary<TickCounter, int> _tickCounts = ImmutableDictionary<TickCounter, int>.Empty;
        private ImmutableList<SuspendedTurn> _suspended = [];
        private ImmutableDictionary<WorldInputGroup, int> _worldCounts = ImmutableDictionary<WorldInputGroup, int>.Empty;
        private ImmutableHashSet<Escalation> _escalations = [];
        private string? _tailRendered;
        public ImmutableList<PendingRoleTask> RoleTasks { get => _roleTasks; set { _roleTasks = value; _tailRendered = null; } }
        public ImmutableHashSet<ScheduledTick> ActiveTimers { get => _timers; set { _timers = value; _tailRendered = null; } }
        public ImmutableHashSet<ScheduledTick> ActiveReminders { get => _reminders; set { _reminders = value; _tailRendered = null; } }
        public ImmutableDictionary<TickCounter, int> RepeatingTickCounts { get => _tickCounts; set { _tickCounts = value; _tailRendered = null; } }
        public ImmutableList<SuspendedTurn> SuspendedTurns { get => _suspended; set { _suspended = value; _tailRendered = null; } }
        public ImmutableDictionary<WorldInputGroup, int> WorldCounts { get => _worldCounts; set { _worldCounts = value; _tailRendered = null; } }
        public ImmutableHashSet<Escalation> Escalations { get => _escalations; set { _escalations = value; _tailRendered = null; } }
        // Spend per live correlation (absent = nothing spent yet). Correlations that ended on the step into this state
        // keep their final tally in Finished until the next step, so global invariants still see it.
        private ImmutableDictionary<int, CorrTally> _tallies = ImmutableDictionary<int, CorrTally>.Empty;
        public ImmutableDictionary<int, CorrTally> Tallies { get => _tallies; set { _tallies = value; _peak = null; } }
        private ImmutableList<CorrTally> _finished = [];
        public ImmutableList<CorrTally> Finished { get => _finished; set { _finished = value; _peak = null; } }
        private CorrTally? _peak;

        /// <summary>The largest spend of any one correlation, per component. Only for reporting: the maxima can come from different requests.</summary>
        public CorrTally Peak
        {
            get
            {
                if (_peak is { } p) return p;
                var max = default(CorrTally);
                foreach (var t in _tallies.Values) max = CorrTally.Max(max, t);
                foreach (var t in _finished) max = CorrTally.Max(max, t);
                _peak = max;
                return max;
            }
        }

        public int AgentStepCount => Peak.Steps;
        public double CorrelationCostUsd => Peak.CostUsd;
        public int CorrelationTokens => Peak.Tokens;
        public CorrTally Tally(int corr) => _tallies.GetValueOrDefault(corr);

        /// <summary>
        /// Every request's spend that global properties must hold for: each live tally, each one that ended on the step
        /// into this state, and a zero tally when nothing has spent yet or a live request hasn't spent anything.
        /// </summary>
        public IEnumerable<CorrTally> CorrelationTallies()
        {
            if ((_tallies.IsEmpty && _finished.IsEmpty) || ReferencedCorrelations().Any(id => !_tallies.ContainsKey(id)))
                yield return default;
            foreach (var t in _tallies.Values) yield return t;
            foreach (var t in _finished) yield return t;
        }

        public static Dictionary<string, object?> GlobalEnvironment(CorrTally t) => new(StringComparer.Ordinal)
        {
            ["correlation_cost"] = t.CostUsd,
            ["correlation_tokens"] = t.Tokens,
            ["agent_steps"] = t.Steps
        };
        /// <summary>Whether a correlation that has since ended spent anything on the path to this state.</summary>
        public bool SpendClosed { get; set; }

        public bool OtherCorrelationsSpent(int corr)
        {
            if (SpendClosed) return true;
            foreach (var (id, _) in _tallies) if (id != corr) return true;
            return false;
        }

        public void Charge(int corr, double costUsd = 0, int tokens = 0, int steps = 0)
        {
            if (costUsd == 0 && tokens == 0 && steps == 0) return;
            var t = Tally(corr);
            Tallies = _tallies.SetItem(corr, new CorrTally(Math.Round(t.CostUsd + costUsd, 6), t.Tokens + tokens, t.Steps + steps));
        }

        private HashSet<int> ReferencedCorrelations()
        {
            var refs = new HashSet<int>();
            foreach (var m in Mailbox) refs.Add(m.Corr);
            foreach (var (_, m) in Stash) refs.Add(m.Corr);
            foreach (var rt in RoleTasks) refs.Add(rt.Corr);
            foreach (var t in ActiveTimers) refs.Add(t.Corr);
            foreach (var r in ActiveReminders) refs.Add(r.Corr);
            foreach (var s in SuspendedTurns) refs.Add(s.Corr);
            return refs;
        }

        /// <summary>A correlation id for a new request: the smallest one nothing refers to any more.</summary>
        public int NewCorrelation()
        {
            var used = ReferencedCorrelations();
            int id = 1;
            while (used.Contains(id) || _tallies.ContainsKey(id)) id++;
            return id;
        }

        /// <summary>
        /// Moves the tallies of correlations nothing refers to any more into <see cref="Finished"/>, then renumbers the
        /// live correlations in a canonical order. Ids only tell requests apart, so states that differ just by how their
        /// requests are numbered behave the same and should be explored once.
        /// </summary>
        public void NormalizeCorrelations()
        {
            var refs = ReferencedCorrelations();
            foreach (var (id, t) in _tallies)
            {
                if (refs.Contains(id)) continue;
                Tallies = _tallies.Remove(id);
                Finished = _finished.Add(t);
                SpendClosed = true;
            }
            refs.Remove(0);
            if (refs.Count == 0 || (refs.Count == 1 && refs.Contains(1))) return;

            // Order by what each correlation holds (ties keep their current order); this doesn't merge every renaming,
            // but it never merges states that aren't renamings of each other.
            var signatures = refs.ToDictionary(id => id, _ => new List<string>());
            void Add(int id, string s) { if (id != 0) signatures[id].Add(s); }
            foreach (var m in Mailbox) Add(m.Corr, $"M{m.RenderedCore}#{m.AgentTurn}:{m.AgentToolCalls}");
            foreach (var (k, m) in Stash) Add(m.Corr, $"S{k}:{m.RenderedCore}");
            foreach (var rt in RoleTasks) Add(rt.Corr, $"R{rt.ActorName}:{rt.Key}:{rt.RoleName}:{rt.TaskName}:{rt.BoundHash}");
            foreach (var t in ActiveTimers) Add(t.Corr, $"T{t.ActorName}:{t.Key}:{t.Name}:{t.IsRepeating}");
            foreach (var t in ActiveReminders) Add(t.Corr, $"N{t.ActorName}:{t.Key}:{t.Name}:{t.IsRepeating}");
            foreach (var s in SuspendedTurns) Add(s.Corr, $"U{s.Session.Actor.Name}:{s.Session.EntityKey}:{s.Session.Envelope.MsgType}:{s.PendingKind}:{s.PendingName}");
            foreach (var (id, t) in _tallies) Add(id, "$" + RenderTally(t));
            var order = refs
                .Select(id => (Id: id, Sig: string.Join("\n", signatures[id].OrderBy(x => x, StringComparer.Ordinal))))
                .OrderBy(x => x.Sig, StringComparer.Ordinal).ThenBy(x => x.Id)
                .Select(x => x.Id).ToList();
            var rename = new Dictionary<int, int> { [0] = 0 };
            bool identity = true;
            for (int i = 0; i < order.Count; i++)
            {
                rename[order[i]] = i + 1;
                identity &= order[i] == i + 1;
            }
            if (identity) return;

            for (int i = 0; i < Mailbox.Count; i++)
                if (Mailbox[i].Corr != 0) Mailbox[i] = Mailbox[i] with { Corr = rename[Mailbox[i].Corr] };
            if (!Stash.IsEmpty) Stash = Stash.Select(e => (e.Key, e.Message with { Corr = rename[e.Message.Corr] })).ToImmutableList();
            if (!RoleTasks.IsEmpty) RoleTasks = RoleTasks.Select(rt => rt with { Corr = rename[rt.Corr] }).ToImmutableList();
            if (!ActiveTimers.IsEmpty) ActiveTimers = ActiveTimers.Select(t => t with { Corr = rename[t.Corr] }).ToImmutableHashSet();
            if (!ActiveReminders.IsEmpty) ActiveReminders = ActiveReminders.Select(t => t with { Corr = rename[t.Corr] }).ToImmutableHashSet();
            if (!SuspendedTurns.IsEmpty) SuspendedTurns = SuspendedTurns.Select(s => s with { Corr = rename[s.Corr] }).ToImmutableList();
            if (!_tallies.IsEmpty) Tallies = _tallies.ToImmutableDictionary(kv => rename[kv.Key], kv => kv.Value);
        }
        public ImmutableDictionary<Slot, int?> PendingResponses { get; set; } = ImmutableDictionary<Slot, int?>.Empty;
        public ImmutableHashSet<Slot> Prerequisites { get; set; } = [];

        /// <summary>Messages waiting to be processed; an agent activation that is still emitting is not one of them.</summary>
        public int PendingCount
        {
            get
            {
                int n = Stash.Count;
                foreach (var m in Mailbox) if (m.AgentTurn == 0) n++;
                return n;
            }
        }

        public bool IsEscalated(string key)
        {
            foreach (var e in Escalations) if (e.Key == key) return true;
            return false;
        }

        public WorldState Clone()
        {
            var actorsCopy = new Dictionary<string, Dictionary<string, Instance>>(ActorStates.Count, StringComparer.Ordinal);
            foreach (var (an, byKey) in ActorStates)
                actorsCopy[an] = new Dictionary<string, Instance>(byKey, StringComparer.Ordinal);
            var copy = new WorldState
            {
                ActorStates = actorsCopy,
                Mailbox = new List<MsgEnvelope>(Mailbox),
                Stash = Stash,
                Tunables = Tunables,
                RoleTasks = RoleTasks,
                ActiveTimers = ActiveTimers,
                ActiveReminders = ActiveReminders,
                RepeatingTickCounts = RepeatingTickCounts,
                SuspendedTurns = SuspendedTurns,
                WorldCounts = WorldCounts,
                Escalations = Escalations,
                PendingResponses = PendingResponses,
                Prerequisites = Prerequisites,
                Tallies = Tallies,
                SpendClosed = SpendClosed
            };
            copy._tailRendered = _tailRendered;
            return copy;
        }

        /// <summary>
        /// Canonical rendering of the state. <paramref name="map"/> renames string values (symmetry reduction renames
        /// interchangeable `Id` values); everything order-independent (mailbox multiset, instances, sets) is sorted after
        /// renaming so renamed states render identically.
        /// </summary>
        public void Render(StringBuilder sb, Func<string, string>? map, Func<IReadOnlyList<ActorStmt>, int> blockId, bool preserveSuspensionOrder)
        {
            var items = s_items ??= [];
            var item = s_item ??= new StringBuilder();
            foreach (var an in ActorStates.Keys.OrderBy(x => x, StringComparer.Ordinal))
            {
                sb.Append(an).Append('{');
                items.Clear();
                foreach (var (k, fields) in ActorStates[an])
                {
                    item.Clear();
                    AppendString(item, k, map);
                    item.Append(':');
                    if (map is null)
                        item.Append(fields.Rendered);
                    else
                        fields.Render(item, map);
                    items.Add(item.ToString());
                }
                AppendSorted(sb, items);
                sb.Append('}');
            }

            sb.Append("|M:");
            items.Clear();
            foreach (var m in Mailbox)
            {
                if (map is null)
                {
                    items.Add(m.AgentTurn > 0 ? $"{m.RenderedCore}@{m.Corr}#{m.AgentTurn}:{m.AgentToolCalls}" : $"{m.RenderedCore}@{m.Corr}");
                    continue;
                }
                item.Clear();
                RenderMessageCore(item, m, map);
                item.Append('@').Append(m.Corr);
                if (m.AgentTurn > 0) item.Append('#').Append(m.AgentTurn).Append(':').Append(m.AgentToolCalls);
                items.Add(item.ToString());
            }
            AppendSorted(sb, items);

            if (Stash.Count > 0)
            {
                sb.Append("|Stash:");
                items.Clear();
                foreach (var (key, message) in Stash)
                {
                    item.Clear();
                    AppendString(item, key, map);
                    RenderMessageCore(item, message, map);
                    items.Add(item.Append('@').Append(message.Corr).ToString());
                }
                AppendSorted(sb, items);
            }

            if (map is null && _tailRendered is not null)
            {
                sb.Append(_tailRendered);
            }
            else
            {
                var tb = new StringBuilder();
                if (RoleTasks.Count > 0)
                {
                    tb.Append("|RT:");
                    items.Clear();
                    foreach (var rt in RoleTasks)
                    {
                        item.Clear();
                        item.Append(rt.ActorName).Append(':');
                        AppendString(item, rt.Key, map);
                        item.Append(':').Append(rt.RoleName).Append(':').Append(rt.TaskName).Append(':');
                        AppendString(item, rt.BoundHash, map);
                        item.Append('@').Append(rt.Corr);
                        items.Add(item.ToString());
                    }
                    AppendSorted(tb, items);
                }
                RenderTicks(tb, "|TM:", ActiveTimers, map, items, item);
                RenderTicks(tb, "|RM:", ActiveReminders, map, items, item);
                if (RepeatingTickCounts.Count > 0)
                {
                    tb.Append("|FT:");
                    items.Clear();
                    foreach (var (t, n) in RepeatingTickCounts)
                    {
                        item.Clear();
                        item.Append(t.IsReminder ? "rm:" : "tm:").Append(t.ActorName).Append(':');
                        AppendString(item, t.Key, map);
                        item.Append(':').Append(t.Name).Append('=').Append(n);
                        items.Add(item.ToString());
                    }
                    AppendSorted(tb, items);
                }
                if (SuspendedTurns.Count > 0)
                {
                    tb.Append("|ST:");
                    items.Clear();
                    foreach (var s in SuspendedTurns)
                    {
                        item.Clear();
                        var env = s.Session.Envelope;
                        item.Append(s.Session.Actor.Name).Append(':');
                        AppendString(item, s.Session.EntityKey, map);
                        item.Append(':').Append(env.Sender).Append(':').Append(env.MsgType);
                        AppendMap(item, env.Payload, map);
                        item.Append(s.PendingKind).Append(':').Append(s.PendingName).Append('@').Append(s.Corr);
                        s.Session.DescribeContinuation(item, blockId, (b, v) => AppendValue(b, v, map));
                        // A lasso reuses the same resume indices on every iteration, so it must close in order.
                        if (preserveSuspensionOrder) tb.Append(item).Append(';');
                        else items.Add(item.ToString());
                    }
                    if (!preserveSuspensionOrder) AppendSorted(tb, items);
                }
                if (WorldCounts.Count > 0)
                {
                    tb.Append("|W:");
                    items.Clear();
                    foreach (var (group, count) in WorldCounts)
                    {
                        item.Clear();
                        item.Append(group.Declaration).Append('@');
                        foreach (var key in group.Keys) AppendString(item, key, map);
                        item.Append('=').Append(count);
                        items.Add(item.ToString());
                    }
                    AppendSorted(tb, items);
                }
                if (Escalations.Count > 0)
                {
                    tb.Append("|E:");
                    items.Clear();
                    foreach (var e in Escalations)
                    {
                        item.Clear();
                        item.Append(e.Role).Append(':');
                        AppendString(item, e.Key, map);
                        items.Add(item.ToString());
                    }
                    AppendSorted(tb, items);
                }
                if (Tunables.Count > 0)
                {
                    tb.Append("|TN:");
                    items.Clear();
                    foreach (var (tk, tv) in Tunables)
                        items.Add($"{tk}={tv.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}");
                    AppendSorted(tb, items);
                }
                if (map is null) _tailRendered = tb.ToString();
                sb.Append(tb);
            }
            // SpendClosed only annotates trace events on the path that reached this state, so it isn't part of the key.
            if (!_tallies.IsEmpty || !_finished.IsEmpty)
            {
                sb.Append("|Spend:");
                items.Clear();
                foreach (var (id, t) in _tallies) items.Add($"{id}={RenderTally(t)}");
                foreach (var t in _finished) items.Add($"done={RenderTally(t)}");
                AppendSorted(sb, items);
            }
            if (PendingResponses.Count != 0 || Prerequisites.Count != 0)
            {
                items.Clear();
                foreach (var (slot, remaining) in PendingResponses)
                    items.Add($"R:{slot.Property}:{remaining}:{slot.Key.Length}:{slot.Key}");
                foreach (var slot in Prerequisites)
                    items.Add($"P:{slot.Property}:{slot.Key.Length}:{slot.Key}");
                sb.Append("|Monitors:");
                AppendSorted(sb, items);
            }
        }

        private static string RenderTally(CorrTally t) =>
            $"{t.Steps}:{t.CostUsd.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}:{t.Tokens}";

        private static void RenderTicks(StringBuilder sb, string tag, ImmutableHashSet<ScheduledTick> ticks, Func<string, string>? map, List<string> items, StringBuilder item)
        {
            if (ticks.Count == 0) return;
            sb.Append(tag);
            items.Clear();
            foreach (var t in ticks)
            {
                item.Clear();
                item.Append(t.ActorName).Append(':');
                AppendString(item, t.Key, map);
                item.Append(':').Append(t.Name).Append(t.IsRepeating ? ":1" : ":0").Append('@').Append(t.Corr);
                items.Add(item.ToString());
            }
            AppendSorted(sb, items);
        }

        public string Summarize()
        {
            var parts = new List<string>();
            foreach (var (an, byKey) in ActorStates)
            {
                foreach (var (k, inst) in byKey)
                {
                    var fstr = string.Join(", ", inst.Fields.Select(kv =>
                        kv.Value is IEnumerable<string> hs
                            ? $"{kv.Key}={{{string.Join(",", hs)}}}"
                            : kv.Value is ISet<object?> ? $"{kv.Key}={TraceValue.Format(kv.Value)}"
                            : $"{kv.Key}={kv.Value}"));
                    var ledger = inst.EffectLedger is null ? "" : $" effects={FormatValue(inst.EffectLedger)}";
                    parts.Add($"{an}[{k}]({fstr}){ledger}");
                }
            }
            if (Escalations.Count > 0)
                parts.Add($"Escalated={{{string.Join(",", Escalations.Select(e => $"{e.Role}:{e.Key}"))}}}");
            return string.Join(" | ", parts);
        }
    }

    private static string RenderMessageCore(StringBuilder item, MsgEnvelope m, Func<string, string>? map)
    {
        item.Append(m.Sender).Append("->").Append(m.Target).Append(':').Append(m.MsgType);
        AppendMap(item, m.Payload, map);
        return item.ToString();
    }

    [ThreadStatic] private static List<string>? s_items;
    [ThreadStatic] private static StringBuilder? s_item;

    private static void AppendSorted(StringBuilder sb, List<string> items)
    {
        items.Sort(StringComparer.Ordinal);
        foreach (var s in items) sb.Append(s).Append(';');
    }

    private static void AppendString(StringBuilder sb, string s, Func<string, string>? map)
    {
        var v = map is null ? s : map(s);
        sb.Append('"');
        foreach (var c in v)
        {
            if (c is '"' or '\\') sb.Append('\\');
            sb.Append(c);
        }
        sb.Append('"');
    }

    private static void AppendMap(StringBuilder sb, IEnumerable<KeyValuePair<string, object?>> map, Func<string, string>? rename)
    {
        sb.Append('(');
        foreach (var kv in map.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            sb.Append(kv.Key).Append('=');
            AppendValue(sb, kv.Value, rename);
            sb.Append(',');
        }
        sb.Append(')');
    }

    /// <summary>Canonical, order-independent, culture-invariant rendering of a state value.</summary>
    private static void AppendValue(StringBuilder sb, object? v, Func<string, string>? map)
    {
        switch (v)
        {
            case null: sb.Append("null"); break;
            case string str: AppendString(sb, str, map); break;
            case bool b: sb.Append(b ? "true" : "false"); break;
            // Runtime numeric types behave differently (int arithmetic is checked, double isn't), so they render apart.
            case int i: sb.Append(i.ToString(System.Globalization.CultureInfo.InvariantCulture)); break;
            case double d: sb.Append(d.ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append('d'); break;
            case float f: sb.Append(f.ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append('f'); break;
            case long l: sb.Append(l.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('L'); break;
            case decimal m: sb.Append(m.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('m'); break;
            case ISet<object?> set:
            {
                var items = new List<string>(set.Count);
                var item = new StringBuilder();
                foreach (var member in set)
                {
                    AppendValue(item.Clear(), member, map);
                    items.Add(item.ToString());
                }
                sb.Append('{');
                AppendSorted(sb, items);
                sb.Append('}');
                break;
            }
            case IEnumerable<string> set:
            {
                var items = set.Select(x => map is null || x is null ? x : map(x)).ToList();
                items.Sort(StringComparer.Ordinal);
                sb.Append('[');
                foreach (var x in items) { AppendValue(sb, x, null); sb.Append(','); }
                sb.Append(']');
                break;
            }
            case IReadOnlyDictionary<string, object?> dict: AppendMap(sb, dict, map); break;
            case IDictionary<string, object?> dict2: AppendMap(sb, dict2, map); break;
            case IFormattable fmt: sb.Append(fmt.ToString(null, System.Globalization.CultureInfo.InvariantCulture)); break;
            case System.Collections.IEnumerable seq:
                sb.Append('<');
                foreach (var x in seq) { AppendValue(sb, x, map); sb.Append(','); }
                sb.Append('>');
                break;
            default: sb.Append(v.ToString() ?? "null"); break;
        }
    }

    /// <summary>
    /// 128-bit state fingerprint. Visited-set membership compares fingerprints instead of full renderings, so two distinct
    /// states would only merge on a 128-bit collision (probability about n²/2¹²⁹ for n states).
    /// </summary>
    private readonly record struct Fp128(ulong Hi, ulong Lo)
    {
        public static Fp128 Of(StringBuilder sb)
        {
            ulong h1 = 0x9E3779B97F4A7C15UL, h2 = 0xC2B2AE3D27D4EB4FUL;
            foreach (var chunk in sb.GetChunks())
            {
                foreach (var c in chunk.Span)
                {
                    h1 = (h1 ^ c) * 0x100000001B3UL;
                    h1 = (h1 << 29) | (h1 >> 35);
                    h2 = (h2 ^ (c * 0x9FB21C651E98DF25UL)) * 0xFF51AFD7ED558CCDUL;
                    h2 = (h2 << 31) | (h2 >> 33);
                }
            }
            h1 ^= (ulong)sb.Length;
            h2 ^= (ulong)sb.Length * 0x87C37B91114253D5UL;
            return new Fp128(Mix(h1 + h2), Mix(h2 ^ (h1 * 0x4CF5AD432745937FUL)));
        }

        private static ulong Mix(ulong k)
        {
            k ^= k >> 33;
            k *= 0xFF51AFD7ED558CCDUL;
            k ^= k >> 33;
            k *= 0xC4CEB9FE1A85EC53UL;
            k ^= k >> 33;
            return k;
        }

        public int CompareTo(Fp128 o) => Hi != o.Hi ? Hi.CompareTo(o.Hi) : Lo.CompareTo(o.Lo);
    }
}
