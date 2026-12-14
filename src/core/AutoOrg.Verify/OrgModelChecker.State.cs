using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public static partial class OrgModelChecker
{
    private sealed record MsgEnvelope(string Sender, string Target, string MsgType, Dictionary<string, object?> Payload, int AgentTurn = 0);
    private sealed record PendingApproval(string ActorName, string Key, string RoleName, string BoundHash);
    private sealed record ScheduledTick(string ActorName, string Key, string Name, bool IsRepeating);
    private sealed record TickCounter(bool IsReminder, string ActorName, string Key, string Name);
    private sealed record Escalation(string Role, string Key);

    /// <summary>A reentrant actor turn parked at a pre-commit effect while other turns interleave.</summary>
    private sealed record SuspendedTurn(OrgStepKernel.TurnSession Session, NeedPreCommitEffect Pending, string PendingKind, string PendingName);

    /// <summary>A `world_emit` input that already fired: which declaration, the key group it counts against, its payload.</summary>
    private sealed class FiredInput : IEquatable<FiredInput>
    {
        public int Ext { get; }
        public string Group { get; }
        public Dictionary<string, object?> Payload { get; }
        private readonly string _tag;

        public FiredInput(int ext, string group, Dictionary<string, object?> payload)
        {
            Ext = ext;
            Group = group;
            Payload = payload;
            var sb = new StringBuilder();
            AppendMap(sb, payload, null);
            _tag = sb.ToString();
        }

        public bool Equals(FiredInput? other) => other is not null && other.Ext == Ext && other._tag == _tag;
        public override bool Equals(object? obj) => Equals(obj as FiredInput);
        public override int GetHashCode() => HashCode.Combine(Ext, _tag);
    }

    /// <summary>
    /// One explored world state. Actor field dictionaries are never mutated once stored here (a turn commits a new
    /// dictionary), so <see cref="Clone"/> can share them between states.
    /// </summary>
    private sealed partial class WorldState
    {
        // ActorName -> Key -> Field -> Value
        public Dictionary<string, Dictionary<string, Dictionary<string, object?>>> ActorStates { get; init; } = new(StringComparer.Ordinal);
        public List<MsgEnvelope> Mailbox { get; init; } = [];
        public List<PendingApproval> Approvals { get; init; } = [];
        public HashSet<ScheduledTick> ActiveTimers { get; init; } = [];
        public HashSet<ScheduledTick> ActiveReminders { get; init; } = [];
        public Dictionary<TickCounter, int> RepeatingTickCounts { get; init; } = [];
        public List<SuspendedTurn> SuspendedTurns { get; init; } = [];
        public HashSet<FiredInput> FiredWorldInputs { get; init; } = [];
        public HashSet<Escalation> Escalations { get; init; } = [];
        public int AgentStepCount { get; set; }
        public double CorrelationCostUsd { get; set; }
        public int CorrelationTokens { get; set; }

        /// <summary>Messages waiting to be processed; an agent activation that is still emitting is not one of them.</summary>
        public int PendingCount
        {
            get
            {
                int n = 0;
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
            var actorsCopy = new Dictionary<string, Dictionary<string, Dictionary<string, object?>>>(ActorStates.Count, StringComparer.Ordinal);
            foreach (var (an, byKey) in ActorStates)
                actorsCopy[an] = new Dictionary<string, Dictionary<string, object?>>(byKey, StringComparer.Ordinal);
            return new WorldState
            {
                ActorStates = actorsCopy,
                Mailbox = new List<MsgEnvelope>(Mailbox),
                Approvals = new List<PendingApproval>(Approvals),
                ActiveTimers = new HashSet<ScheduledTick>(ActiveTimers),
                ActiveReminders = new HashSet<ScheduledTick>(ActiveReminders),
                RepeatingTickCounts = new Dictionary<TickCounter, int>(RepeatingTickCounts),
                SuspendedTurns = new List<SuspendedTurn>(SuspendedTurns),
                FiredWorldInputs = new HashSet<FiredInput>(FiredWorldInputs),
                Escalations = new HashSet<Escalation>(Escalations),
                AgentStepCount = AgentStepCount,
                CorrelationCostUsd = CorrelationCostUsd,
                CorrelationTokens = CorrelationTokens
            };
        }

        /// <summary>
        /// Canonical rendering of the state. <paramref name="map"/> renames string values (symmetry reduction renames
        /// interchangeable `Id` values); everything order-independent (mailbox multiset, instances, sets) is sorted after
        /// renaming so renamed states render identically.
        /// </summary>
        public void Render(StringBuilder sb, Func<string, string>? map, Func<IReadOnlyList<ActorStmt>, int> blockId)
        {
            var items = new List<string>();
            var item = new StringBuilder();
            foreach (var an in ActorStates.Keys.OrderBy(x => x, StringComparer.Ordinal))
            {
                sb.Append(an).Append('{');
                items.Clear();
                foreach (var (k, fields) in ActorStates[an])
                {
                    item.Clear();
                    AppendString(item, k, map);
                    item.Append(':');
                    AppendMap(item, fields, map);
                    items.Add(item.ToString());
                }
                AppendSorted(sb, items);
                sb.Append('}');
            }

            sb.Append("|M:");
            items.Clear();
            foreach (var m in Mailbox)
            {
                item.Clear();
                item.Append(m.Sender).Append("->").Append(m.Target).Append(':').Append(m.MsgType);
                AppendMap(item, m.Payload, map);
                if (m.AgentTurn > 0) item.Append('#').Append(m.AgentTurn);
                items.Add(item.ToString());
            }
            AppendSorted(sb, items);

            if (Approvals.Count > 0)
            {
                sb.Append("|A:");
                items.Clear();
                foreach (var a in Approvals)
                {
                    item.Clear();
                    item.Append(a.ActorName).Append(':');
                    AppendString(item, a.Key, map);
                    item.Append(':').Append(a.RoleName).Append(':');
                    AppendString(item, a.BoundHash, map);
                    items.Add(item.ToString());
                }
                AppendSorted(sb, items);
            }
            RenderTicks(sb, "|TM:", ActiveTimers, map, items, item);
            RenderTicks(sb, "|RM:", ActiveReminders, map, items, item);
            if (RepeatingTickCounts.Count > 0)
            {
                sb.Append("|FT:");
                items.Clear();
                foreach (var (t, n) in RepeatingTickCounts)
                {
                    item.Clear();
                    item.Append(t.IsReminder ? "rm:" : "tm:").Append(t.ActorName).Append(':');
                    AppendString(item, t.Key, map);
                    item.Append(':').Append(t.Name).Append('=').Append(n);
                    items.Add(item.ToString());
                }
                AppendSorted(sb, items);
            }
            if (SuspendedTurns.Count > 0)
            {
                sb.Append("|ST:");
                items.Clear();
                foreach (var s in SuspendedTurns)
                {
                    item.Clear();
                    var env = s.Session.Envelope;
                    item.Append(s.Session.Actor.Name).Append(':');
                    AppendString(item, s.Session.EntityKey, map);
                    item.Append(':').Append(env.Sender).Append(':').Append(env.MsgType);
                    AppendMap(item, env.Payload, map);
                    item.Append(s.PendingKind).Append(':').Append(s.PendingName);
                    s.Session.DescribeContinuation(item, blockId, (b, v) => AppendValue(b, v, map));
                    items.Add(item.ToString());
                }
                AppendSorted(sb, items);
            }
            if (FiredWorldInputs.Count > 0)
            {
                sb.Append("|W:");
                items.Clear();
                foreach (var f in FiredWorldInputs)
                {
                    item.Clear();
                    item.Append(f.Ext).Append('@');
                    AppendString(item, f.Group, map);
                    AppendMap(item, f.Payload, map);
                    items.Add(item.ToString());
                }
                AppendSorted(sb, items);
            }
            if (Escalations.Count > 0)
            {
                sb.Append("|E:");
                items.Clear();
                foreach (var e in Escalations)
                {
                    item.Clear();
                    item.Append(e.Role).Append(':');
                    AppendString(item, e.Key, map);
                    items.Add(item.ToString());
                }
                AppendSorted(sb, items);
            }
            sb.Append("|S:").Append(AgentStepCount);
            sb.Append("|C:").Append(CorrelationCostUsd.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append("|T:").Append(CorrelationTokens);
        }

        private static void RenderTicks(StringBuilder sb, string tag, HashSet<ScheduledTick> ticks, Func<string, string>? map, List<string> items, StringBuilder item)
        {
            if (ticks.Count == 0) return;
            sb.Append(tag);
            items.Clear();
            foreach (var t in ticks)
            {
                item.Clear();
                item.Append(t.ActorName).Append(':');
                AppendString(item, t.Key, map);
                item.Append(':').Append(t.Name).Append(t.IsRepeating ? ":1" : ":0");
                items.Add(item.ToString());
            }
            AppendSorted(sb, items);
        }

        public string Summarize()
        {
            var parts = new List<string>();
            foreach (var (an, byKey) in ActorStates)
            {
                foreach (var (k, fields) in byKey)
                {
                    var fstr = string.Join(", ", fields.Select(kv =>
                        kv.Value is IEnumerable<string> hs
                            ? $"{kv.Key}={{{string.Join(",", hs)}}}"
                            : $"{kv.Key}={kv.Value}"));
                    parts.Add($"{an}[{k}]({fstr})");
                }
            }
            if (Escalations.Count > 0)
                parts.Add($"Escalated={{{string.Join(",", Escalations.Select(e => $"{e.Role}:{e.Key}"))}}}");
            return string.Join(" | ", parts);
        }
    }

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
            case double d: sb.Append(d.ToString("R", System.Globalization.CultureInfo.InvariantCulture)); break;
            case float f: sb.Append(f.ToString("R", System.Globalization.CultureInfo.InvariantCulture)); break;
            case IEnumerable<string> set:
            {
                var items = set.Select(x => map is null ? x : map(x)).ToList();
                items.Sort(StringComparer.Ordinal);
                sb.Append('[');
                foreach (var x in items) { AppendString(sb, x, null); sb.Append(','); }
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
