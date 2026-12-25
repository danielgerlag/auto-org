using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify;

/// <summary>
/// The spec uses a construct the TLA+ translation cannot represent exactly (e.g. a number outside TLC's 32-bit integers
/// or not a whole number of milli-units). The emitter refuses rather than emit a module that disagrees with the BFS checker.
/// </summary>
public sealed class TlaEmitException(string message) : InvalidOperationException(message);

/// <summary>
/// Compiles any `.aorg` specification + `verify` block into a complete, TLC-runnable TLA+ module and `.cfg` file.
/// Translates `decision` tables (including tunable ranges and partial tables), `judge` equivalence cells
/// (using exact milli-unit threshold partitioning across decisions &amp; handlers), keyed &amp; singleton `actor` handlers
/// (with SSA locals, TLA+ keyword escaping, repeating timers/reminders, and reentrant suspend/resume rebasing),
/// demonic nondeterministic `agent` transitions (with MaxAgentSteps &amp; budget caps), per-payload `input` clauses,
/// human `role` approvals/SLA escalation chains, safety invariants, and temporal liveness properties.
/// </summary>
public static class TlaEmitter
{
    private const int CentsScale = 100;

    /// <summary>
    /// Per-spec TLA+ representation of `Float` values: the coarsest exact integer scale `2^a * 5^b` for the spec's
    /// floats, stored as a single 32-bit integer when values fit with arithmetic headroom or as a canonical
    /// <c>&lt;&lt;hi, lo&gt;&gt;</c> pair (with <c>0 &lt;= lo &lt; PairRadix</c>) when range or precision exceeds 32 bits.
    /// </summary>
    private sealed record FloatEncoding(long Scale, bool UsePairs, long OddScale, long RoundingMargin = 0)
    {
        public const long PairRadix = 1_000_000_000L; // 10^9: 2 * PairRadix <= int.MaxValue
        public const long MaxSingleIntScale = 1_000_000_000L;
        public const long MaxPairScale = 1_000_000_000_000L; // 10^12
        public static readonly FloatEncoding Default = new(1000, false, 125, 0);

        /// <summary>Integer tolerance for `==` matching ExprEvaluator.ValuesEqual (`|a - b| &lt; 1e-9`).</summary>
        public long EqTolerance => Scale / 1_000_000_000L;
        public bool HasNonDyadic => OddScale > 1;
        public bool HasFloatRoundingRisk => HasNonDyadic || RoundingMargin > 0;
        public string Zero => UsePairs ? "<<0, 0>>" : "0";

        public long? ScaleOf(VType t) => t.Kind switch
        {
            VKind.Int => 1,
            VKind.Cents => CentsScale,
            VKind.Fix => Scale,
            _ => null
        };

        public string FormatScaled(decimal scaled, string what)
        {
            if (!UsePairs)
                return CheckTlcInt(scaled, what).ToString(CultureInfo.InvariantCulture);
            return FormatPair(scaled, what);
        }

        public static string FormatPair(decimal scaled, string what)
        {
            decimal hiDec = Math.Floor(scaled / PairRadix);
            // TLC cannot parse the literal -2147483648, so keep hi within (int.MinValue + 1)..int.MaxValue.
            if (hiDec < int.MinValue + 1 || hiDec > int.MaxValue)
                throw new TlaEmitException($"{what} is {scaled} in the TLA+ encoding, outside TLC's 32-bit integers ({int.MinValue}..{int.MaxValue}); the TLA+ backend cannot check this spec. Use the BFS checker.");
            long hi = (long)hiDec;
            long lo = (long)(scaled - hiDec * PairRadix);
            if (lo < 0) { hi--; lo += PairRadix; }
            if (lo >= PairRadix) { hi++; lo -= PairRadix; }
            if (hi < int.MinValue + 1 || hi > int.MaxValue)
                throw new TlaEmitException($"{what} is {scaled} in the TLA+ encoding, outside TLC's 32-bit integers ({int.MinValue}..{int.MaxValue}); the TLA+ backend cannot check this spec. Use the BFS checker.");
            return $"<<{hi.ToString(CultureInfo.InvariantCulture)}, {lo.ToString(CultureInfo.InvariantCulture)}>>";
        }

        public string FormatExact(double d, string what)
        {
            if (double.IsNaN(d) || double.IsInfinity(d))
                throw new TlaEmitException($"{what} {FormatNumber(d)} is not a finite number.");
            if (!TryToExactDecimal(d, out var dec))
                throw new TlaEmitException($"{what} {FormatNumber(d)} cannot be converted to an exact decimal without losing precision; it cannot be represented exactly. Use the BFS checker.");
            decimal scaled;
            try { scaled = dec * Scale; }
            catch (OverflowException)
            {
                throw new TlaEmitException($"{what} {FormatNumber(d)} is outside TLC's 32-bit integers; the TLA+ backend cannot check this spec. Use the BFS checker.");
            }
            if (scaled != decimal.Truncate(scaled))
                throw new TlaEmitException($"{what} {FormatNumber(d)} is not a multiple of {FormatNumber(1.0 / Scale)}, the TLA+ backend's precision; it cannot be represented exactly. Use the BFS checker.");
            return FormatScaled(scaled, $"{what} {FormatNumber(d)}");
        }

        public string Add(string l, string r) => UsePairs ? $"_ao_FAdd({l}, {r})" : $"({l} + {r})";
        public string Sub(string l, string r) => UsePairs ? $"_ao_FSub({l}, {r})" : $"({l} - {r})";
        public string Neg(string x) => UsePairs ? $"_ao_FNeg({x})" : $"(-({x}))";
        public string Abs(string x) => UsePairs ? $"_ao_FAbs({x})" : $"(IF {x} < 0 THEN -({x}) ELSE {x})";

        public string Cmp(string op, string l, string r)
        {
            if (!UsePairs) return $"({l} {MapOp(op)} {r})";
            return op switch
            {
                "<" => $"_ao_FLt({l}, {r})",
                "<=" => $"_ao_FLe({l}, {r})",
                ">" => $"_ao_FLt({r}, {l})",
                ">=" => $"_ao_FLe({r}, {l})",
                "==" => EqTolerance >= 1 ? $"_ao_FEq({l}, {r})" : $"({l} = {r})",
                "!=" => EqTolerance >= 1 ? $"~_ao_FEq({l}, {r})" : $"({l} # {r})",
                _ => $"({l} {MapOp(op)} {r})"
            };
        }

        public string? DyadicPred(string x)
        {
            if (!HasNonDyadic) return "TRUE";
            if (!UsePairs) return $"(({x}) % {OddScale} = 0)";
            // PairRadix = 2^9 * 5^9, so when OddScale <= 5^9, (hi * PairRadix + lo) % OddScale = lo % OddScale.
            return PairRadix % OddScale == 0 ? $"(({x})[2] % {OddScale} = 0)" : null;
        }

        public void EmitHelpers(StringBuilder sb)
        {
            if (!UsePairs) return;
            sb.AppendLine($@"\* --- Extended-range Float helpers (<<hi, lo>> = (hi * {PairRadix} + lo) / {Scale}, 0 <= lo < {PairRadix}) ---");
            sb.AppendLine($"_ao_FRadix == {PairRadix}");
            sb.AppendLine("_ao_FAdd(a, b) == LET s == a[2] + b[2] IN IF s >= _ao_FRadix THEN <<a[1] + b[1] + 1, s - _ao_FRadix>> ELSE <<a[1] + b[1], s>>");
            sb.AppendLine("_ao_FSub(a, b) == LET d == a[2] - b[2] IN IF d < 0 THEN <<a[1] - b[1] - 1, d + _ao_FRadix>> ELSE <<a[1] - b[1], d>>");
            sb.AppendLine("_ao_FNeg(a) == IF a[2] = 0 THEN <<-a[1], 0>> ELSE <<-a[1] - 1, _ao_FRadix - a[2]>>");
            sb.AppendLine("_ao_FAbs(a) == IF a[1] < 0 THEN _ao_FNeg(a) ELSE a");
            sb.AppendLine("_ao_FLt(a, b) == (a[1] < b[1]) \\/ (a[1] = b[1] /\\ a[2] < b[2])");
            sb.AppendLine("_ao_FLe(a, b) == (a[1] < b[1]) \\/ (a[1] = b[1] /\\ a[2] <= b[2])");
            if (EqTolerance >= 1)
            {
                var tol = FormatPair(EqTolerance, "equality tolerance");
                var eqMsg = Quote(EqBoundaryMsg);
                sb.AppendLine($"_ao_FEq(a, b) == LET d == _ao_FAbs(_ao_FSub(a, b)) IN IF _ao_FLt(d, {tol}) THEN TRUE ELSE IF d = {tol} THEN Assert(FALSE, {eqMsg}) ELSE FALSE");
            }
            if (Scale <= PairRadix)
                sb.AppendLine($"_ao_FOfInt(x) == <<x \\div {PairRadix / Scale}, (x % {PairRadix / Scale}) * {Scale}>>");
            else
                sb.AppendLine($"_ao_FOfInt(x) == <<x * {Scale / PairRadix}, 0>>");
            if (Scale % CentsScale == 0)
            {
                long f = Scale / CentsScale;
                if (f <= PairRadix && PairRadix % f == 0)
                {
                    sb.AppendLine($"_ao_FOfCents(x) == <<x \\div {PairRadix / f}, (x % {PairRadix / f}) * {f}>>");
                }
                else
                {
                    // Exact gcd-reduced quotient/remainder preserving both limbs for positive and negative x.
                    long q = f / PairRadix;
                    long rem = f % PairRadix;
                    if (rem == 0)
                        sb.AppendLine($"_ao_FOfCents(x) == <<x * {q}, 0>>");
                    else
                    {
                        long g = Gcd(rem, PairRadix);
                        long rn = rem / g, rd = PairRadix / g;
                        var prod = rn == 1 ? "x" : $"(x * {rn})";
                        var hiTerm = q == 0 ? $"({prod} \\div {rd})" : q == 1 ? $"(x + ({prod} \\div {rd}))" : $"(x * {q} + ({prod} \\div {rd}))";
                        sb.AppendLine($"_ao_FOfCents(x) == <<{hiTerm}, ({prod} % {rd}) * {g}>>");
                    }
                }
            }
            sb.AppendLine();
        }
    }

    private static readonly HashSet<string> ReservedTlaIds = new(StringComparer.Ordinal)
    {
        // TLA+ keywords & built-ins
        "ASSUME", "ASSUMPTION", "AXIOM", "BOOLEAN", "BY", "CASE", "CHOOSE", "CONSTANT", "CONSTANTS",
        "COROLLARY", "DEF", "DEFINE", "DEFS", "DOMAIN", "ELSE", "ENABLED", "EXCEPT", "EXTENDS",
        "FALSE", "HAVE", "HIDE", "IF", "IN", "INSTANCE", "LAMBDA", "LEMMA", "LET", "LOCAL",
        "MODULE", "NEW", "OBVIOUS", "OMITTED", "ONLY", "OTHER", "PICK", "PROOF", "PROPOSITION",
        "PROVE", "QED", "RECURSIVE", "SF", "STATE", "STRING", "SUBSET", "SUFFICES", "TAKE",
        "TEMPORAL", "THEOREM", "THEN", "TRUE", "UNCHANGED", "UNION", "USE", "VARIABLE", "VARIABLES",
        "WF", "WITH", "WITNESS", "ACTION",
        // Top-level emitter variables & constants
        "Init", "Next", "Spec", "vars", "Ids", "Hashes", "MaxAgentSteps", "MaxMailboxes", "MaxRepeatTicks",
        "mailboxes", "stashed", "roleTasks", "escalated", "worldFired", "agentSteps", "SuspensionLimitExceeded",
        "correlationCostCents", "correlationTokens", "stepParity", "suspended", "tunables", "TunableSpace",
        "Fairness", "PendingMessages", "PendingCount", "DropTicks", "DropTickSet", "MailboxLimitExceeded", "ApplyOutbox",
        "EmptyMailboxes", "EmptyOutbox", "AddMailboxes", "SuspendedCount", "pendingCount",
        "contractViolation", "ContractViolation", NullValue,
        // Operators from the standard Bags module
        "IsABag", "BagToSet", "SetToBag", "BagIn", "EmptyBag", "BagUnion", "SubBag", "BagOfAll", "BagCardinality", "CopiesIn"
    };

    /// <summary>A TLA+ bag holding one copy of each message expression.</summary>
    private static string BagOf(IEnumerable<string> msgs) =>
        string.Join(" (+) ", msgs.Select(m => $"SetToBag({{{m}}})"));

    private static string AddToBag(string bag, IEnumerable<string> msgs) => $"({bag} (+) {BagOf(msgs)})";

    private static string RemoveOneCopy(string bag, string msg) => $"({bag} (-) SetToBag({{{msg}}}))";

    private sealed record MailChannel(string FieldName, string PayloadSnowcatType, bool IsTick, string? MsgType, string? RoleTaskActor);

    /// <param name="corr">The request (correlation) the message belongs to, when spend is tallied per correlation.</param>
    private static string MsgEnvelope(string src, string dst, string type, string key, string payload, bool snowcatTyped, string? corr = null) =>
        snowcatTyped
            ? $"[src |-> {src}, dst |-> {dst}, type |-> {type}, key |-> {key}, turn |-> 0, toolCalls |-> 0{CorrField(corr)}, payload |-> {payload}]"
            : $"[src |-> {src}, dst |-> {dst}, type |-> {type}, key |-> {key}, toolCalls |-> 0{CorrField(corr)}, payload |-> {payload}]";

    private static string CorrField(string? corr) => corr is null ? "" : $", corr |-> {corr}";

    /// <summary>The correlation a turn's spend and messages belong to (a LET name bound by every turn step).</summary>
    private const string TurnCorr = "_ao_corr";

    /// <summary>Spend of correlation <c>c</c> in a per-correlation tally (0 before it spends anything).</summary>
    private static string Spent(string tally, string corr) => $"_ao_Sp({tally}, {corr})";

    private static string TypedBagOf(IEnumerable<string> msgs) =>
        msgs.Select(m => $"_ao_BagSingle({m})").Aggregate((acc, x) => $"_ao_BagAdd({acc}, {x})");

    private static string AddToMailbox(string mbExpr, string? channelField, IEnumerable<string> msgs, bool snowcatTyped) =>
        snowcatTyped ? $"[{mbExpr} EXCEPT !.{channelField} = _ao_BagAdd(@, {TypedBagOf(msgs)})]" : AddToBag(mbExpr, msgs);

    private static string RemoveFromMailbox(string mbExpr, string? channelField, string msgExpr, bool snowcatTyped) =>
        snowcatTyped ? $"[{mbExpr} EXCEPT !.{channelField} = _ao_BagRemoveOne(@, {msgExpr})]" : RemoveOneCopy(mbExpr, msgExpr);

    private static string SnowcatFieldType(string typeName, bool floatPairs = false) =>
        SnowcatVType(TypeOfDecl(typeName), floatPairs);

    private static string SnowcatVType(VType t, bool floatPairs = false) => t.Kind switch
    {
        VKind.Bool => "Bool",
        VKind.Int or VKind.Cents => "Int",
        VKind.Fix => floatPairs ? "<<Int, Int>>" : "Int",
        VKind.Str => "Str",
        VKind.Set => "Set(Str)",
        VKind.Seq => $"Seq({SnowcatVType(t.Element ?? VType.Str, floatPairs)})",
        VKind.Record when t.Fields is not null && t.Fields.Count > 0 =>
            "[" + string.Join(", ", t.Fields.Select(kv => $"{SafeId(kv.Key)}: {SnowcatVType(kv.Value, floatPairs)}")) + "]",
        VKind.Record => "[_empty: Bool]",
        _ => "Str"
    };

    private static string SnowcatRecType(IEnumerable<string> fieldNames, Func<string, VType> typeOf, bool floatPairs = false)
    {
        var list = fieldNames.ToList();
        return list.Count == 0
            ? "[_empty: Bool]"
            : "[" + string.Join(", ", list.Select(n => $"{SafeId(n)}: {SnowcatVType(typeOf(n), floatPairs)}")) + "]";
    }

    private static string MsgChannelField(string msgName) => $"c_msg_{SafeId(msgName)}";
    private static string RoleTaskChannelField(string actorName, string taskName) => $"c_rt_{SafeId(actorName)}_{SafeId(taskName)}";
    private static string RoleTaskTimeoutChannelField(string actorName, string taskName) => $"c_rtto_{SafeId(actorName)}_{SafeId(taskName)}";
    private const string TickChannelField = "c_tick";

    private static bool ContainsTimerOrReminder(IEnumerable<ActorStmt> stmts) => stmts.Any(s => s switch
    {
        ScheduleTimerStmt or ScheduleReminderStmt or CancelTimerStmt or CancelReminderStmt => true,
        IfStmt ifs => ContainsTimerOrReminder(ifs.ThenBranch) || ContainsTimerOrReminder(ifs.ElseBranch),
        _ => false
    });

    private static List<MsgDecl> PossibleInboundMsgTypes(OrgSpec spec, VerifyDecl verify, string targetName)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var we in verify.ExternalEmits)
            if (we.TargetActor == targetName) names.Add(we.MsgType);
        void Walk(IEnumerable<ActorStmt> stmts)
        {
            foreach (var s in stmts)
            {
                if (s is EmitStmt em && em.Targets.Contains(targetName)) names.Add(em.MsgType);
                else if (s is IfStmt ifs) { Walk(ifs.ThenBranch); Walk(ifs.ElseBranch); }
            }
        }
        foreach (var a in spec.Actors)
            foreach (var h in a.Handlers)
                Walk(h.Body);
        foreach (var ag in spec.Agents)
            foreach (var route in ag.Emits)
                if (route.Targets.Contains(targetName)) names.Add(route.MsgType);
        return spec.Messages.Where(m => names.Contains(m.Name)).ToList();
    }

    /// <summary>
    /// The inferred correlation key an agent escalation marks, not the mailbox routing key.
    /// </summary>
    private static string AgentEscalationKeyExpr(IEnumerable<MsgDecl> msgs)
    {
        var fallback = Quote(OrgStepKernel.GlobalCorrelationKey);
        var arms = new List<string>();
        foreach (var msg in msgs)
        {
            if (OrgStepKernel.CorrelationKeyField(msg) is not { } field) continue;
            var label = Quote(PayloadId(field, msg.Fields.First(f => f.Name == field).TypeName));
            var access = $"_ao_msg.payload[{label}]";
            var key = $"IF {label} \\in DOMAIN _ao_msg.payload THEN (IF {access} \\notin {{\"\", {NullValue}}} THEN {access} ELSE {fallback}) ELSE {fallback}";
            arms.Add($"_ao_msg.type = {Quote(msg.Name)} -> {key}");
        }
        return arms.Count == 0 ? fallback : $"(CASE {string.Join(" [] ", arms)} [] OTHER -> {fallback})";
    }

    /// <summary>
    /// The instance an actor message addresses, by the runtime rule (<see cref="OrgStepKernel.ResolveEntityKey"/>):
    /// the string form of the payload's actor key field, else <see cref="OrgStepKernel.SingletonKey"/>.
    /// </summary>
    private static string RuntimeKeyExpr(ActorDecl actor, MsgDecl? msg, IReadOnlyDictionary<string, string> payloadFieldExprs)
    {
        if (actor.KeyBy is null || !payloadFieldExprs.TryGetValue(actor.KeyBy.Name, out var k))
            return Quote(OrgStepKernel.SingletonKey);
        var typeName = msg?.Fields.FirstOrDefault(f => f.Name == actor.KeyBy.Name)?.TypeName ?? actor.KeyBy.TypeName;
        // A null key (an absent optional field) routes to the singleton instance, as in the kernel.
        if (k == NullValue) return Quote(OrgStepKernel.SingletonKey);
        var type = TypeOfDecl(typeName);
        var converted = type.Kind switch
        {
            VKind.Int => $"ToString({k})",
            // The runtime keys by `value.ToString()`, which TLA+ cannot reproduce for scaled floats or booleans.
            VKind.Fix or VKind.Bool => throw new TlaEmitException(
                $"actor '{actor.Name}' is addressed by the {typeName} field '{actor.KeyBy.Name}' of '{msg?.Name}'; the TLA+ backend only supports Id, Str, enum and Int instance keys."),
            _ => k
        };
        bool literal = k.StartsWith('"') || k.All(c => char.IsAsciiDigit(c) || c == '-');
        return literal ? converted : $"(IF {IsNullTest(k, type)} THEN {Quote(OrgStepKernel.SingletonKey)} ELSE {converted})";
    }

    private static string RoleTaskPayloadRecord(ActorDecl actor, RoleTaskDecl task, Dictionary<string, string> respFields)
    {
        var entries = new List<string>
        {
            $"{PayloadId(actor.KeyBy?.Name ?? "task_id", VType.Str)} |-> _ao_pa.key",
            $"{PayloadId("role", VType.Str)} |-> _ao_pa.role",
            $"{PayloadId("principal", VType.Str)} |-> (\"role:\" \\o _ao_pa.role)",
            $"{PayloadId("hash", VType.Str)} |-> _ao_pa.hash"
        };
        foreach (var rf in task.ResponseFields)
            entries.Add($"{PayloadId(rf.Name, rf.TypeName)} |-> {respFields[rf.Name]}");
        return "[" + string.Join(", ", entries) + "]";
    }

    private static string RoleTaskTimeoutPayloadRecord(ActorDecl actor, string taskName) =>
        $"[{PayloadId(actor.KeyBy?.Name ?? "task_id", VType.Str)} |-> _ao_pa.key, {PayloadId("role", VType.Str)} |-> _ao_pa.role, {PayloadId("task", VType.Str)} |-> {Quote(taskName)}, {PayloadId("hash", VType.Str)} |-> _ao_pa.hash]";

    // Payload field names that hold values of different TLA+ types in different messages (set per emitted module).
    // TLC cannot compare a record field holding a string with one holding a number, even inside otherwise different
    // messages, so these fields get a type suffix (`v__Int`, `v__Str`, with more underscores when that name is already
    // declared); the trace parser maps them back through <see cref="MangledPayloadNames"/>.
    [ThreadStatic] private static PayloadNaming? payloadNaming;

    // Whether null is the TLC model value `AoNull` (false in Snowcat-typed modules, where it is "").
    [ThreadStatic] private static bool nullIsModelValue;

    private sealed record PayloadNaming(HashSet<string> Conflicts, Dictionary<(string Id, string Tag), string> Names, HashSet<string> Used);

    private static string TypeTag(VType t) => t.Kind switch
    {
        VKind.Seq => "Seq" + TypeTag(t.Element ?? VType.Unknown),
        VKind.Fix => "Float",
        _ => t.Kind.ToString()
    };

    /// <summary>The TLA+ name of message (or role-task response) payload field <paramref name="name"/> of type <paramref name="type"/>.</summary>
    private static string PayloadId(string name, VType type)
    {
        var id = SafeId(name);
        if (payloadNaming is not { } n || !n.Conflicts.Contains(id)) return id;
        var tag = TypeTag(type);
        if (!n.Names.TryGetValue((id, tag), out var mangled))
            n.Names[(id, tag)] = mangled = AllocatePayloadName(id, tag, n.Used);
        return mangled;
    }

    private static string PayloadId(string name, string typeName) => PayloadId(name, TypeOfDecl(typeName));

    private static string AllocatePayloadName(string id, string tag, HashSet<string> used)
    {
        var sep = "__";
        while (used.Contains(id + sep + tag)) sep += "_";
        used.Add(id + sep + tag);
        return id + sep + tag;
    }

    private static PayloadNaming CollectPayloadNaming(OrgSpec spec)
    {
        var tags = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        void Note(string name, VType t)
        {
            var id = SafeId(name);
            if (!tags.TryGetValue(id, out var set)) tags[id] = set = new SortedSet<string>(StringComparer.Ordinal);
            set.Add(TypeTag(t));
        }
        foreach (var m in spec.Messages)
            foreach (var fd in m.Fields) Note(fd.Name, TypeOfDecl(fd.TypeName));
        foreach (var a in spec.Actors)
            Note(a.KeyBy?.Name ?? "task_id", VType.Str);
        foreach (var n in new[] { "role", "principal", "hash", "task" }) Note(n, VType.Str);
        foreach (var rt in spec.RoleTaskDecls)
            foreach (var rf in rt.ResponseFields) Note(rf.Name, TypeOfDecl(rf.TypeName));
        // Tick payloads keep their plain `tick`/`rep` names, so same-named message fields always get a suffix.
        Note("tick", VType.Int); Note("tick", VType.Unknown);
        Note("rep", VType.Bool); Note("rep", VType.Unknown);
        // Generated names must not collide with any declared payload field (or each other).
        var used = new HashSet<string>(tags.Keys, StringComparer.Ordinal);
        var conflicts = tags.Where(kv => kv.Value.Count > 1).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
        var names = new Dictionary<(string, string), string>();
        foreach (var id in conflicts.Order(StringComparer.Ordinal))
            foreach (var tag in tags[id])
                names[(id, tag)] = AllocatePayloadName(id, tag, used);
        return new PayloadNaming(conflicts, names, used);
    }

    /// <summary>The generated TLA+ payload field names of <paramref name="spec"/>, each mapped to its field's TLA+ id.</summary>
    internal static IReadOnlyDictionary<string, string> MangledPayloadNames(OrgSpec spec) =>
        CollectPayloadNaming(spec).Names.ToDictionary(kv => kv.Value, kv => kv.Key.Id, StringComparer.Ordinal);

    /// <summary>
    /// The frame condition closing every step: variables not in <paramref name="modified"/> stay unchanged, and
    /// `stepParity` (when present) flips.
    /// </summary>
    private static string UnchangedClause(IReadOnlyList<string> allVars, IEnumerable<string> modified)
    {
        var modSet = new HashSet<string>(modified, StringComparer.Ordinal) { "stepParity" };
        var kept = allVars.Where(v => !modSet.Contains(v)).ToList();
        var parity = allVars.Contains("stepParity") ? "/\\ stepParity' = 1 - stepParity " : "";
        return kept.Count > 0 ? $"{parity}/\\ UNCHANGED <<{string.Join(", ", kept)}>>" : parity.Length > 0 ? parity.TrimEnd() : "/\\ TRUE";
    }

    /// <summary>Whether handler <paramref name="h"/> accepts `_ao_msg` (its type, from an allowed source; `*` allows any).</summary>
    private static string HandlerAccepts(ActorHandler h) =>
        h.AllowedSources.Contains("*")
            ? $"(_ao_msg.type = {Quote(h.MsgType)})"
            : $"(_ao_msg.type = {Quote(h.MsgType)} /\\ _ao_msg.src \\in {{{string.Join(", ", h.AllowedSources.Select(Quote))}}})";

    /// <summary>Whether `_ao_msg` runs handler <paramref name="hi"/>: the kernel routes it to the first handler that accepts it.</summary>
    private static string HandlerSelected(ActorDecl actor, int hi)
    {
        var h = actor.Handlers[hi];
        var earlier = actor.Handlers.Take(hi).Where(e => e.MsgType == h.MsgType).Select(HandlerAccepts).ToList();
        return earlier.Count == 0 ? HandlerAccepts(h) : $"({HandlerAccepts(h)} /\\ ~({string.Join(" \\/ ", earlier)}))";
    }

    private static IEnumerable<string> AssignedRoleTaskNames(IEnumerable<ActorStmt> stmts)
    {
        foreach (var s in stmts)
        {
            if (s is AssignRoleTaskStmt rt) yield return rt.TaskName;
            else if (s is IfStmt ifs)
            {
                foreach (var n in AssignedRoleTaskNames(ifs.ThenBranch)) yield return n;
                foreach (var n in AssignedRoleTaskNames(ifs.ElseBranch)) yield return n;
            }
        }
    }

    /// <summary>
    /// A name as the ASCII identifier characters TLA+ accepts: other ASCII characters become <c>_</c> and non-ASCII
    /// ones <c>_uXXXX_</c>, so distinct non-ASCII names stay distinct. For use inside a prefixed identifier.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex EscapeShaped = new("_u[0-9A-F]{4,}_", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static string IdPart(string name)
    {
        // Characters other than ASCII letters, digits and `_` (such as the `.` of an imported name) become `_uXXXX_`.
        // So that no other name can produce the same text, a name with an escape (or a literal escape-shaped run)
        // also escapes each `_` that precedes a `u`; names made of identifier characters keep their spelling.
        static bool Plain(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
        bool escapeUnderscores = !name.All(Plain) || EscapeShaped.IsMatch(name);
        var sb = new StringBuilder(name.Length);
        for (int i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c == '_' && escapeUnderscores && i + 1 < name.Length && name[i + 1] == 'u') sb.Append("_u005F_");
            else if (Plain(c)) sb.Append(c);
            else sb.Append("_u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture)).Append('_');
        }
        return sb.ToString();
    }

    internal static string SafeId(string name)
    {
        var clean = IdPart(name);
        // `WF_` and `SF_` start a fairness operator, not an identifier. A name that already starts with `u_` gets
        // the prefix too, so a prefixed name never equals a declared one.
        if (string.IsNullOrEmpty(clean) || char.IsDigit(clean[0]) || ReservedTlaIds.Contains(clean)
            || clean.StartsWith("_ao_", StringComparison.Ordinal) || clean.StartsWith("u_", StringComparison.Ordinal)
            || clean.StartsWith("WF_", StringComparison.Ordinal) || clean.StartsWith("SF_", StringComparison.Ordinal))
            return "u_" + clean;
        return clean;
    }

    /// <summary>
    /// How the TLA+ module represents a value, so mixed arithmetic and comparisons can be rescaled and string/set
    /// builtins dispatched statically. Numbers are integers in TLA+: Int as is, Float in milli-units, cost in cents.
    /// </summary>
    private enum VKind { Unknown, Bool, Int, Cents, Fix, Str, Set, Seq, Record }

    private sealed record VType(VKind Kind, IReadOnlyDictionary<string, VType>? Fields = null, VType? Element = null)
    {
        /// <summary>A message or role-task response payload, whose fields are named by <see cref="PayloadId(string, VType)"/>.</summary>
        public bool IsPayload { get; init; }

        public static readonly VType Unknown = new(VKind.Unknown);
        public static readonly VType Bool = new(VKind.Bool);
        public static readonly VType Int = new(VKind.Int);
        public static readonly VType Cents = new(VKind.Cents);
        public static readonly VType Fix = new(VKind.Fix);
        public static readonly VType Str = new(VKind.Str);
        public static readonly VType Set = new(VKind.Set);
        public static VType Seq(VType element) => new(VKind.Seq, Element: element);
        public static readonly VType FileRecord = Record([
            new("id", Str),
            new("sha256", Str),
            new("media_type", Str),
            new("filename", Str),
            new("size_bytes", Int)
        ]);

        public bool IsNumeric => Kind is VKind.Int or VKind.Cents or VKind.Fix;

        public VType Member(string name) => Fields is not null && Fields.TryGetValue(name, out var t) ? t : Unknown;

        public static VType Record(IEnumerable<KeyValuePair<string, VType>> fields) =>
            new(VKind.Record, fields.GroupBy(f => f.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.Ordinal));

        public override string ToString() => Kind switch { VKind.Fix => "Float", VKind.Cents => "cost", _ => Kind.ToString() };

        public bool Equals(VType? other) =>
            other is not null && Kind == other.Kind
            && (Fields is null ? other.Fields is null
                : other.Fields is not null && Fields.Count == other.Fields.Count
                  && Fields.All(f => other.Fields.TryGetValue(f.Key, out var o) && f.Value.Equals(o)));

        public override int GetHashCode() => HashCode.Combine(Kind, Fields?.Count ?? -1);
    }

    /// <summary>A plain field write (the rebased value is the turn's draft value) or set additions only (merged into the fresh value).</summary>
    private sealed record FieldWrite(bool Plain, string? Adds);

    /// <summary>One actor handler being translated.</summary>
    private sealed record TurnInfo(
        ActorDecl Actor,
        int HandlerIdx,
        string ParamName,
        VType ParamType,
        HashSet<string> StateFields,
        IReadOnlyDictionary<string, VType> StateTypes,
        bool CanYield,
        string? Channel);

    /// <summary>
    /// The symbolic state along one path through a turn (TLA+ LET names). <c>Mb</c>/<c>Ap</c>/<c>Es</c> have the turn's
    /// outbox applied for the commit; <c>BaseMb</c> is the mailbox a guard-blocked or suspended turn leaves behind.
    /// For a turn that may suspend, <c>Ob</c> also records its outbox so a resumed turn can apply it when it commits,
    /// and <c>Writes</c> tracks what the kernel's <see cref="OrgStepKernel.TurnSession.RebaseState"/> re-applies.
    /// Pre-commit tool spend is charged whenever the turn ends; irreversible calls (the outbox) only on commit.
    /// </summary>
    private sealed record TurnPath(
        string St,
        string Mb,
        string Ap,
        string Es,
        string? Su,
        string? Ob,
        string BaseMb,
        int PreCents,
        string IrrBase,
        int IrrCents,
        ImmutableDictionary<string, string> Aliases,
        ImmutableDictionary<string, VType> LocalTypes,
        ImmutableDictionary<string, FieldWrite> Writes,
        ImmutableHashSet<string> DirtyLocals,
        string? Pc = null,
        string? BasePc = null);

    private sealed record YieldResumeSpec(
        TurnInfo Turn,
        int YieldId,
        IReadOnlyList<ActorStmt> RemainingStmts,
        ActorStmt YieldStmt,
        IReadOnlyList<string> CapturedLocals,
        ImmutableDictionary<string, VType> LocalTypes,
        IReadOnlyList<string> CapturedExternArgNames,
        ImmutableDictionary<string, VType> ExternArgTypes,
        ImmutableDictionary<string, FieldWrite> Writes,
        ImmutableHashSet<string> DirtyLocals);

    /// <summary>Spec-wide lookups shared by every handler translation.</summary>
    private sealed class EmitEnv
    {
        public required OrgSpec Spec { get; init; }
        public required VerifyDecl Verify { get; init; }
        public required HashSet<string> RoleNames { get; init; }
        public required HashSet<string> EnumValues { get; init; }
        public required Dictionary<string, MsgDecl> MsgByName { get; init; }
        public required Dictionary<string, ActorDecl> ActorByName { get; init; }
        public required Dictionary<string, JudgeDecl> JudgeByName { get; init; }
        public required Dictionary<string, ToolDecl> ToolByName { get; init; }
        public required Dictionary<string, ExternFnDecl> ExternByName { get; init; }
        public required Dictionary<string, DecisionDecl> DecisionByName { get; init; }
        public required List<string> AllVars { get; init; }
        public required ISet<double> SpecConstants { get; init; }
        public required ITlaValueDomains Domains { get; init; }
        public bool SnowcatTyped { get; init; }
        public required FloatEncoding FloatEnc { get; init; }
        public required Dictionary<string, HashSet<string>> DirtyFloatFields { get; init; }
        public required FloatRoundingFlow Rounding { get; init; }
        public int MaxRepeatTicks { get; init; }
        /// <summary>Whether spend is tallied per correlation (some agent or priced tool can spend), as in the BFS checker.</summary>
        public bool TrackCorr { get; init; }
        public List<YieldResumeSpec> ResumeSpecs { get; } = [];
        private int _counter;
        public int Next() => ++_counter;
    }

    /// <summary>The derived domains the BFS checker explores (<see cref="ValueDomains"/>).</summary>
    private sealed class DerivedDomains(ValueDomains d) : ITlaValueDomains
    {
        public IReadOnlyList<object> MessageFieldDomain(MsgDecl msg, FieldDecl f, string? targetActor = null) => d.MessageFieldDomain(msg, f, targetActor);
        public IReadOnlyList<object> RoleTaskFieldDomain(RoleTaskDecl task, RoleTaskResponseFieldDecl f) => d.RoleTaskFieldDomain(task, f);
        public IReadOnlyList<object> ExternReturnDomain(ExternFnDecl? ext, string fnName) => d.ExternReturnDomain(ext, fnName);
        public IReadOnlyList<object> ToolReturnDomain(string toolName, string opName, string returnType) => d.ToolReturnDomain(toolName, opName, returnType);
        public IReadOnlyList<double> JudgeProbabilitySamples(string judgeName, string path, string legacyMemberName) =>
            d.JudgeProbabilitySamples(judgeName, path, legacyMemberName);
        public IReadOnlyList<double> TunableDomain(string decisionName, int index, TunableExpr tunable) =>
            d.TunableDomain(decisionName, index, tunable);
    }

    /// <param name="domains">
    /// The values enumerated for payloads, judge outputs and extern/tool results: by default the BFS checker's derived
    /// domains; <see cref="BruteForceDomains"/> for an independent oracle.
    /// </param>
    /// <param name="snowcatTyped">
    /// When true, emits per-message-type bag mailboxes, a top-level <c>turn: Int</c> envelope field (instead of patching
    /// <c>_ao_turn</c> into payloads with <c>:&gt;</c>/<c>@@</c>), per-yield-point typed <c>suspended</c> sets, and
    /// Snowcat <c>\* @type:</c> annotations on every <c>VARIABLE</c> so Apalache's Snowcat type checker accepts the module
    /// while remaining valid for TLC.
    /// </param>
    public static string EmitTlaModule(OrgSpec spec, VerifyDecl verify, ITlaValueDomains? domains = null, bool snowcatTyped = false)
    {
        var (saved, savedNull) = (payloadNaming, nullIsModelValue);
        payloadNaming = snowcatTyped ? null : CollectPayloadNaming(spec);
        nullIsModelValue = !snowcatTyped;
        try { return EmitTlaModuleCore(spec, verify, domains, snowcatTyped); }
        finally { (payloadNaming, nullIsModelValue) = (saved, savedNull); }
    }

    private static string EmitTlaModuleCore(OrgSpec spec, VerifyDecl verify, ITlaValueDomains? domains, bool snowcatTyped)
    {
        CheckProofReferences(spec, verify);
        domains ??= new DerivedDomains(ValueDomains.For(spec, verify));
        var headerSb = new StringBuilder();
        var sb = new StringBuilder();
        var roleNames = spec.Roles.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        var enumValues = spec.Enums.SelectMany(e => e.Values).ToHashSet(StringComparer.Ordinal);
        var msgByName = spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        var actorByName = spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        var judgeByName = spec.Judges.ToDictionary(j => j.Name, StringComparer.Ordinal);
        var toolByName = spec.Tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var externByName = spec.ExternFunctions.ToDictionary(e => e.Name, StringComparer.Ordinal);
        var decisionByName = spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        var activeTunables = OrgModelChecker.CollectActiveDecisionTunables(spec);
        var tunableFieldByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int ti = 0; ti < activeTunables.Count; ti++)
            tunableFieldByKey[activeTunables[ti].Key] = $"_t_{ti}";
        bool hasTunables = activeTunables.Count > 0;
        var floatEnc = ChooseFloatEncoding(spec, verify, domains);
        var rounding = CollectFloatRounding(spec);
        var dirtyFloatFields = rounding.StateFields;
        var judgmentParamTypes = CollectJudgmentParamTypes(spec, judgeByName);

        int maxAgentSteps = ExtractIntBound(verify, "MaxAgentSteps", VerificationDefaults.MaxAgentSteps);
        int maxMailboxes = ExtractIntBound(verify, "MaxMailboxes", VerificationDefaults.MaxMailboxes);
        int maxRepeatTicks = ExtractIntBound(verify, "MaxRepeatTicks", VerificationDefaults.MaxRepeatTicks);
        bool trackCorr = spec.Agents.Count > 0 || spec.Tools.Any(t => t.CostUsd != 0);
        var idValues = ExtractSetValues(verify, "Id", ["\"K1\""], "Id");
        var hashValues = ExtractSetValues(verify, "Hash", ["\"H1\"", "\"H2\""], "Hash");

        bool hasReentrant = spec.Actors.Any(a => a.IsReentrant || a.Handlers.Any(h => h.IsReentrant));
        bool hasStash = spec.Actors.SelectMany(a => a.Handlers).Any(h => StaticAnalyzer.FlattenStmts(h.Body).Any(s => s is StashUntilStmt));
        string pending = hasStash ? "PendingCount(mailboxes (+) stashed)" : "PendingCount(mailboxes)";
        // Every step flips `stepParity`, so a step that leaves the org state unchanged (e.g. a handler that consumes a
        // message and re-emits an identical one) still counts as its fairness class being taken, as in the BFS checker.
        bool useStepParity = verify.Temporals.Count > 0;
        var roleTaskByName = spec.RoleTaskDecls.ToDictionary(rt => rt.Name, StringComparer.Ordinal);
        var assignedPairs = spec.Actors
            .SelectMany(a => a.Handlers.SelectMany(h => AssignedRoleTaskNames(h.Body))
                .Distinct(StringComparer.Ordinal)
                .Where(roleTaskByName.ContainsKey)
                .Select(tn => (Actor: a, Task: roleTaskByName[tn])))
            .ToList();
        bool hasTicks = spec.Actors.Any(a => a.Handlers.Any(h => h.HandlerKind is "timer" or "reminder" || ContainsTimerOrReminder(h.Body)));

        var channels = new List<MailChannel>();
        if (snowcatTyped)
        {
            foreach (var m in spec.Messages)
            {
                var pType = m.Fields.Count == 0
                    ? "[_empty: Bool]"
                    : "[" + string.Join(", ", m.Fields.Select(f => $"{SafeId(f.Name)}: {SnowcatFieldType(f.TypeName, floatEnc.UsePairs)}")) + "]";
                channels.Add(new MailChannel(MsgChannelField(m.Name), pType, IsTick: false, MsgType: m.Name, RoleTaskActor: null));
            }
            foreach (var (a, rt) in assignedPairs)
            {
                var fieldTypes = new List<string>
                {
                    $"{SafeId(a.KeyBy?.Name ?? "task_id")}: Str",
                    $"{SafeId("role")}: Str",
                    $"{SafeId("principal")}: Str",
                    $"{SafeId("hash")}: Str"
                };
                foreach (var rf in rt.ResponseFields)
                    fieldTypes.Add($"{SafeId(rf.Name)}: {SnowcatFieldType(rf.TypeName, floatEnc.UsePairs)}");
                channels.Add(new MailChannel(RoleTaskChannelField(a.Name, rt.Name), "[" + string.Join(", ", fieldTypes) + "]", IsTick: false, MsgType: rt.Name, RoleTaskActor: a.Name));
                var timeoutType = OrgStepKernel.RoleTaskTimeoutMsgType(rt.Name);
                if (a.Handlers.Any(h => h.HandlerKind == "role_task_timeout" && h.MsgType == timeoutType))
                {
                    var tpType = $"[{SafeId(a.KeyBy?.Name ?? "task_id")}: Str, {SafeId("role")}: Str, {SafeId("task")}: Str, {SafeId("hash")}: Str]";
                    channels.Add(new MailChannel(RoleTaskTimeoutChannelField(a.Name, rt.Name), tpType, IsTick: false, MsgType: timeoutType, RoleTaskActor: a.Name));
                }
            }
            if (hasTicks)
                channels.Add(new MailChannel(TickChannelField, "[tick: Int, rep: Bool]", IsTick: true, MsgType: null, RoleTaskActor: null));
            if (channels.Count == 0)
                channels.Add(new MailChannel("c_empty", "[_empty: Bool]", IsTick: true, MsgType: null, RoleTaskActor: null));
        }

        headerSb.AppendLine($"---- MODULE {spec.Name}_{verify.Name} ----");
        headerSb.AppendLine(snowcatTyped
            ? "EXTENDS Integers, Sequences, FiniteSets, TLC"
            : "EXTENDS Integers, Sequences, FiniteSets, Bags, TLC");
        headerSb.AppendLine();
        // `null` is a TLC model value: distinct from (and comparable with) every string, number and boolean. A
        // Snowcat-typed module has no untyped values; there null is a reserved string (see ReplaceNullOutsideStrings),
        // which only string slots can hold, so `_ao_IsNullStr` is the only null test it can make.
        if (!snowcatTyped)
        {
            headerSb.AppendLine($"CONSTANT {NullValue}");
            headerSb.AppendLine($"_ao_IsNull(x) == x = {NullValue}");
            headerSb.AppendLine("_ao_IsNullStr(x) == _ao_IsNull(x)");
        }
        else
        {
            headerSb.AppendLine("_ao_IsNull(x) == FALSE");
            headerSb.AppendLine($"_ao_IsNullStr(x) == x = {NullValue}");
        }
        headerSb.AppendLine();

        headerSb.AppendLine($"Ids == {{{string.Join(", ", idValues)}}}");
        headerSb.AppendLine($"Hashes == {{{string.Join(", ", hashValues)}}}");
        headerSb.AppendLine($"MaxAgentSteps == {maxAgentSteps}");
        headerSb.AppendLine($"MaxMailboxes == {maxMailboxes}");
        headerSb.AppendLine($"MaxRepeatTicks == {maxRepeatTicks}");
        headerSb.AppendLine();
        if (trackCorr)
        {
            // Spend is tallied per request (correlation), like the runtime and the BFS checker; a tally holds every
            // request that has spent anything.
            headerSb.AppendLine(@"\* --- Per-correlation spend tallies ---");
            headerSb.AppendLine("_ao_Sp(f, c) == IF c \\in DOMAIN f THEN f[c] ELSE 0");
            headerSb.AppendLine("_ao_Add(f, c, n) == IF n = 0 THEN f ELSE [_ao_x \\in DOMAIN f \\cup {c} |-> _ao_Sp(f, _ao_x) + (IF _ao_x = c THEN n ELSE 0)]");
            headerSb.AppendLine();
        }

        if (snowcatTyped)
        {
            headerSb.AppendLine(@"\* --- Typed Per-Message-Type Mailbox (pure TLA+ function-bag helpers) ---");
            headerSb.AppendLine("_ao_EmptyBag == [x \\in {} |-> 0]");
            headerSb.AppendLine("_ao_BagSingle(m) == [x \\in {m} |-> 1]");
            headerSb.AppendLine("_ao_BagAdd(B1, B2) == [e \\in (DOMAIN B1) \\cup (DOMAIN B2) |-> (IF e \\in DOMAIN B1 THEN B1[e] ELSE 0) + (IF e \\in DOMAIN B2 THEN B2[e] ELSE 0)]");
            headerSb.AppendLine("_ao_BagRemoveOne(B, m) == [e \\in {k \\in DOMAIN B : IF k = m THEN B[k] > 1 ELSE B[k] > 0} |-> IF e = m THEN B[e] - 1 ELSE B[e]]");
            headerSb.AppendLine("EmptyMailboxes == [" + string.Join(", ", channels.Select(c => $"{c.FieldName} |-> _ao_EmptyBag")) + "]");
            headerSb.AppendLine(hasTicks
                ? $"DropTicks(B, d, k, t) == [B EXCEPT !.{TickChannelField} = [_ao_m \\in {{_ao_x \\in DOMAIN @ : ~(_ao_x.dst = d /\\ _ao_x.key = k /\\ _ao_x.type = t)}} |-> @[_ao_m]]]"
                : "DropTicks(B, d, k, t) == B");
            if (hasReentrant || hasStash)
                headerSb.AppendLine("AddMailboxes(M1, M2) == [" + string.Join(", ", channels.Select(c => $"{c.FieldName} |-> _ao_BagAdd(M1.{c.FieldName}, M2.{c.FieldName})")) + "]");
            if (hasReentrant)
            {
                headerSb.AppendLine(hasTicks
                    ? $"DropTickSet(B, d, k, ts) == [B EXCEPT !.{TickChannelField} = [_ao_m \\in {{_ao_x \\in DOMAIN @ : ~(_ao_x.dst = d /\\ _ao_x.key = k /\\ _ao_x.type \\in ts)}} |-> @[_ao_m]]]"
                    : "DropTickSet(B, d, k, ts) == B");
                headerSb.AppendLine("EmptyOutbox == [mb |-> EmptyMailboxes, drops |-> {}, ap |-> _ao_EmptyBag, esc |-> FALSE, pc |-> 0]");
                headerSb.AppendLine("ApplyOutbox(w, d, k, ob) ==");
                headerSb.AppendLine("  [mb |-> AddMailboxes(DropTickSet(w.mb, d, k, ob.drops), ob.mb),");
                headerSb.AppendLine("   ap |-> _ao_BagAdd(w.ap, ob.ap),");
                headerSb.AppendLine("   es |-> IF ob.esc THEN w.es \\cup {k} ELSE w.es,");
                headerSb.AppendLine("   pc |-> w.pc + ob.pc]");
            }
            headerSb.AppendLine();
        }
        else
        {
            // `mailboxes` is a bag (multiset) of [src, dst, type, key, payload] records, so identical in-flight messages stay distinct.
            // Pending messages exclude in-progress agent activations (`_ao_turn`) and timer/reminder ticks, which the BFS checker
            // keeps outside its mailbox.
            headerSb.AppendLine(@"\* --- Mailbox (bag of [src, dst, type, key, payload]) helpers ---");
            headerSb.AppendLine($"PendingMessages(B) == [_ao_m \\in {{_ao_x \\in DOMAIN B : \"_ao_turn\" \\notin DOMAIN _ao_x.payload /\\ _ao_x.src \\notin {{{Quote(OrgStepKernel.TimerSender)}, {Quote(OrgStepKernel.ReminderSender)}}}}} |-> B[_ao_m]]");
            headerSb.AppendLine("PendingCount(B) == BagCardinality(PendingMessages(B))");
            headerSb.AppendLine("DropTicks(B, d, k, t) == [_ao_m \\in {_ao_x \\in DOMAIN B : ~(_ao_x.dst = d /\\ _ao_x.key = k /\\ _ao_x.type = t)} |-> B[_ao_m]]");
            if (hasReentrant)
            {
                // A suspended turn's outbox is applied when the resumed turn commits, like the kernel's ApplyOutbox.
                headerSb.AppendLine("RECURSIVE ApplyOutbox(_, _, _)");
                headerSb.AppendLine("ApplyOutbox(w, k, ops) ==");
                headerSb.AppendLine("  IF ops = <<>> THEN w ELSE");
                headerSb.AppendLine("  LET o == Head(ops)");
                headerSb.AppendLine("      w2 == CASE o.op = \"add\" -> [w EXCEPT !.mb = @ (+) o.bag]");
                headerSb.AppendLine("              [] o.op = \"drop\" -> [w EXCEPT !.mb = DropTicks(@, o.dst, k, o.type)]");
                headerSb.AppendLine("              [] o.op = \"appr\" -> [w EXCEPT !.ap = @ (+) SetToBag(o.set)]");
                headerSb.AppendLine("              [] OTHER -> [w EXCEPT !.es = @ \\cup {k}]");
                headerSb.AppendLine("  IN ApplyOutbox(w2, k, Tail(ops))");
            }
            headerSb.AppendLine();
        }
        if (hasStash)
        {
            headerSb.AppendLine(@"_ao_StashPart(B, d, k, release) == [m \in {x \in DOMAIN B : (x.dst = d /\ x.key = k) = release} |-> B[m]]");
            headerSb.AppendLine("_ao_SelectStash(B, d, k, release) == " + (snowcatTyped
                ? "[" + string.Join(", ", channels.Select(c => $"{c.FieldName} |-> _ao_StashPart(B.{c.FieldName}, d, k, release)")) + "]"
                : "_ao_StashPart(B, d, k, release)"));
        }
        floatEnc.EmitHelpers(headerSb);

        var vars = new List<string> { "mailboxes", "roleTasks", "escalated", "worldFired", "agentSteps", "correlationCostCents", "correlationTokens" };
        if (snowcatTyped) vars.Add("pendingCount");
        if (hasTunables) vars.Add("tunables");
        if (hasReentrant) vars.Add("suspended");
        if (hasStash) vars.Add("stashed");
        if (useStepParity) vars.Add("stepParity");
        if (TracksContractViolations(spec)) vars.Add(ContractViolationVar);
        foreach (var a in spec.Actors)
            vars.Add($"actor_{a.Name}");

        if (hasTunables)
        {
            var tFields = activeTunables.Select((at, idx) =>
            {
                var vals = ScaleDomain(domains.TunableDomain(at.DecisionName, at.Index, at.Expr), floatEnc, $"tunable {at.Key}", spec, verify).Distinct();
                return $"_t_{idx}: {{{string.Join(", ", vals)}}}";
            });
            sb.AppendLine($"TunableSpace == [{string.Join(", ", tFields)}]");
            sb.AppendLine();
        }
        string FormatUnchanged(params string[] omitted) => UnchangedClause(vars, omitted);

        sb.AppendLine($@"\* --- Pure Deterministic Decision Operators (floats/probabilities scaled *{floatEnc.Scale}{(floatEnc.UsePairs ? ", pair-encoded" : "")}) ---");
        // `protocol` decisions call their approver decision, which TLA+ requires to be defined first.
        foreach (var d in spec.Decisions.OrderBy(x => x.HitPolicy == "protocol" ? 1 : 0))
        {
            var decTunables = CollectDecisionTunables(d);
            var paramAliases = d.Params.ToDictionary(p => p.Name, p => SafeId(p.Name), StringComparer.Ordinal);
            var paramTypes = d.Params.ToDictionary(p => p.Name, p => judgmentParamTypes.TryGetValue((d.Name, p.Name), out var jt) ? jt : TypeOfDecl(p.TypeName), StringComparer.Ordinal);
            var dirtyParams = rounding.DecisionParams.TryGetValue(d.Name, out var dps) ? dps.ToImmutableHashSet(StringComparer.Ordinal) : null;
            var ps = string.Join(", ", d.Params.Select(p => SafeId(p.Name)));
            Func<string> MakeTunableResolver()
            {
                int tunIdx = 0;
                return () =>
                {
                    int cur = tunIdx++;
                    if (tunableFieldByKey.TryGetValue($"{d.Name}#{cur}", out var tf))
                        return $"tunables.{tf}";
                    return floatEnc.FormatExact(decTunables[cur].DefaultVal, "tunable default");
                };
            }
            var ctx = new ExprRenderContext(roleNames, enumValues, LocalAliases: paramAliases, NextTunableParam: MakeTunableResolver(), Types: paramTypes, FloatEnc: floatEnc, DirtyLocals: dirtyParams);
            sb.AppendLine($"Decision_{IdPart(d.Name)}({ps}) ==");
            sb.AppendLine("  " + RenderDecisionBody(d, ctx, decisionByName));
            sb.AppendLine();
            if (d.HitPolicy == "unique")
            {
                var matchCtx = new ExprRenderContext(roleNames, enumValues, LocalAliases: paramAliases, NextTunableParam: MakeTunableResolver(), Types: paramTypes, FloatEnc: floatEnc, DirtyLocals: dirtyParams);
                sb.AppendLine($"DecisionMatches_{IdPart(d.Name)}({ps}) ==");
                sb.AppendLine("  " + RenderDecisionMatchCount(d, matchCtx));
                sb.AppendLine();
            }
        }

        sb.AppendLine($@"\* --- Neural Judge Equivalence-Interval Abstractions (probabilities scaled 0..{floatEnc.Scale}) ---");
        List<string> ScaledSamples(string judgeName, string path, string legacy) =>
            ScaleDomain(domains.JudgeProbabilitySamples(judgeName, path, legacy), floatEnc, $"judge {judgeName}.{path}", spec, verify);
        foreach (var j in spec.Judges)
        {
            sb.AppendLine($"Judge_{IdPart(j.Name)}_Cells ==");
            var fields = new List<string> { $"status: {{{string.Join(", ", OrgModelChecker.JudgeStatusesFor(spec, verify).Select(Quote))}}}" };
            foreach (var q in j.Questions)
            {
                var qid = SafeId(q.Name);
                switch (q)
                {
                    case NoulQuestion nq:
                    {
                        var pts = ScaledSamples(j.Name, nq.Name, nq.Name);
                        fields.Add($"{qid}: {{{string.Join(", ", pts)}}}");
                        break;
                    }
                    case ChoiceQuestion cq:
                        var confCuts = ScaledSamples(j.Name, $"{cq.Name}.confidence", "confidence");
                        fields.Add($"{qid}: [value: {{{string.Join(", ", cq.Options.Keys.Select(Quote))}}}, confidence: {{{string.Join(", ", confCuts)}}}]");
                        break;
                    case ScoreQuestion sq:
                        var scoreConfCuts = ScaledSamples(j.Name, $"{sq.Name}.confidence", "confidence");
                        fields.Add($"{qid}: [score: 0..{Math.Max(0, sq.Levels.Count - 1)}, confidence: {{{string.Join(", ", scoreConfCuts)}}}]");
                        break;
                    default:
                        fields.Add($"{qid}: BOOLEAN");
                        break;
                }
            }
            sb.AppendLine("  [" + string.Join(", ", fields) + "]");
            sb.AppendLine();
        }

        sb.AppendLine(@"\* --- Actor Instances (created on first use, like the BFS checker and the runtime) ---");
        foreach (var a in spec.Actors)
        {
            var initKeys = a.KeyBy is null
                ? [OrgStepKernel.SingletonKey]
                : OrgModelChecker.ResolveBoundedActorKeys(a, verify, msgByName);
            sb.AppendLine($"InitKeys_{a.Name} == {{{string.Join(", ", initKeys.Select(Quote))}}}");
            var initCtx = new ExprRenderContext(roleNames, enumValues, FloatEnc: floatEnc);
            var fields = a.StateFields.Count > 0
                ? string.Join(", ", a.StateFields.Select(sf => $"{SafeId(sf.Name)} |-> {RenderAs(sf.DefaultValue, TypeOfDecl(sf.TypeName), initCtx, $"default of {a.Name}.{sf.Name}")}"))
                : "_dummy |-> TRUE";
            sb.AppendLine($"InitState_{a.Name} == [{fields}]");
            sb.AppendLine($"ActorAt_{a.Name}(k) == IF k \\in DOMAIN actor_{a.Name} THEN actor_{a.Name}[k] ELSE InitState_{a.Name}");
            sb.AppendLine($"EnsureInst_{a.Name}(k) == IF k \\in DOMAIN actor_{a.Name} THEN actor_{a.Name} ELSE (k :> InitState_{a.Name}) @@ actor_{a.Name}");
        }
        sb.AppendLine();

        var nextDisjuncts = new List<string>();
        var worldFairnessClasses = new List<List<string>>();
        sb.AppendLine(@"\* --- World External Input Steps (repeatable payloads; one counter per declaration and key) ---");
        int maxWorldPerKey = OrgModelChecker.IntBound(verify, OrgModelChecker.MaxWorldInputsPerKeyBound, OrgModelChecker.DefaultMaxWorldInputsPerKey);
        int worldInputId = 0;
        int worldGroupCount = 0;
        for (int wi = 0; wi < verify.ExternalEmits.Count; wi++)
        {
            var we = verify.ExternalEmits[wi];
            var mdecl = msgByName[we.MsgType];
            var targetActor = actorByName.GetValueOrDefault(we.TargetActor);

            var payloads = EnumerateTlaPayloads(mdecl, verify, spec, domains, floatEnc, we.TargetActor);
            var groupIds = new Dictionary<string, int>(StringComparer.Ordinal);
            // Optional declarations still contribute every step to Next, but none to Fairness.
            var worldClass = new List<string>();
            if (!we.Optional) worldFairnessClasses.Add(worldClass);
            foreach (var pl in payloads)
            {
                var keyExpr = targetActor is not null ? RuntimeKeyExpr(targetActor, mdecl, pl) : Quote(OrgStepKernel.SingletonKey);
                // Same grouping as the BFS checker: the target actor's key, else the payload's Id fields.
                var group = targetActor is not null
                    ? keyExpr
                    : string.Join(",", mdecl.Fields.Where(f => f.TypeName == "Id").Select(f => pl[f.Name]));
                if (!groupIds.TryGetValue(group, out int groupId))
                    groupIds[group] = groupId = ++worldGroupCount;

                var stepName = $"World_{worldInputId++}_{SafeId(we.ExternalName)}_{SafeId(we.MsgType)}_Step";
                nextDisjuncts.Add(stepName);
                worldClass.Add(stepName);

                var payloadStr = mdecl.Fields.Count == 0
                    ? "[_empty |-> TRUE]"
                    : "[" + string.Join(", ", mdecl.Fields.Select(f => $"{PayloadId(f.Name, f.TypeName)} |-> {pl[f.Name]}")) + "]";

                sb.AppendLine($"{stepName} ==");
                sb.AppendLine($"  /\\ worldFired[{groupId}] < {maxWorldPerKey}");
                sb.AppendLine(snowcatTyped ? "  /\\ pendingCount < MaxMailboxes" : $"  /\\ {pending} < MaxMailboxes");
                sb.AppendLine($"  /\\ worldFired' = [worldFired EXCEPT ![{groupId}] = @ + 1]");
                // Each world input starts a new request; its id is unique per declaration group and firing.
                var worldEnvMsg = MsgEnvelope(Quote(we.ExternalName), Quote(we.TargetActor), Quote(we.MsgType), keyExpr, payloadStr, snowcatTyped,
                    trackCorr ? $"{(groupId - 1) * maxWorldPerKey + 1} + worldFired[{groupId}]" : null);
                sb.AppendLine($"  /\\ mailboxes' = {AddToMailbox("mailboxes", snowcatTyped ? MsgChannelField(we.MsgType) : null, [worldEnvMsg], snowcatTyped)}");
                if (snowcatTyped)
                {
                    sb.AppendLine("  /\\ pendingCount' = pendingCount + 1");
                    sb.AppendLine($"  {FormatUnchanged("worldFired", "mailboxes", "pendingCount")}");
                }
                else
                {
                    sb.AppendLine($"  {FormatUnchanged("worldFired", "mailboxes")}");
                }
                sb.AppendLine();
            }
        }

        var env = new EmitEnv
        {
            Spec = spec,
            Verify = verify,
            RoleNames = roleNames,
            EnumValues = enumValues,
            MsgByName = msgByName,
            ActorByName = actorByName,
            JudgeByName = judgeByName,
            ToolByName = toolByName,
            ExternByName = externByName,
            DecisionByName = decisionByName,
            AllVars = vars,
            SpecConstants = SpecNumericConstants(spec, verify),
            Domains = domains,
            SnowcatTyped = snowcatTyped,
            FloatEnc = floatEnc,
            DirtyFloatFields = dirtyFloatFields,
            Rounding = rounding,
            MaxRepeatTicks = maxRepeatTicks,
            TrackCorr = trackCorr
        };

        sb.AppendLine(@"\* --- Deterministic Actor Handler Steps ---");
        // Fairness class handler(A,i): the handler's delivery step plus all of its resume steps.
        var handlerFairnessClasses = new Dictionary<(string Actor, int Handler), List<string>>();
        foreach (var a in spec.Actors)
        {
            var stateFieldSet = a.StateFields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            var stateTypes = a.StateFields.ToDictionary(f => f.Name, f => TypeOfDecl(f.TypeName), StringComparer.Ordinal);
            for (int hi = 0; hi < a.Handlers.Count; hi++)
            {
                var h = a.Handlers[hi];
                var safeMsgId = string.Concat(h.MsgType.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_'));
                var stepName = $"Actor_{a.Name}_H{hi}_{safeMsgId}_Step";
                nextDisjuncts.Add(stepName);
                handlerFairnessClasses[(a.Name, hi)] = [stepName];

                var paramAlias = $"_ao_p_{SafeId(h.ParamName)}";

                string RenderHandlerForChannel(string? chField, VType paramType, string outerIndent)
                {
                    var turn = new TurnInfo(a, hi, h.ParamName, paramType, stateFieldSet, stateTypes,
                        hasReentrant && (a.IsReentrant || h.IsReentrant), chField);
                    var hsb = new StringBuilder();
                    var mbDomain = chField is not null ? $"mailboxes.{chField}" : "mailboxes";
                    hsb.AppendLine($"{outerIndent}\\E _ao_msg \\in DOMAIN {mbDomain} :");
                    hsb.AppendLine($"{outerIndent}  /\\ _ao_msg.dst = {Quote(a.Name)}");
                    hsb.AppendLine($"{outerIndent}  /\\ {HandlerSelected(a, hi)}");

                    // The consumed message leaves the mailbox whatever the turn does. A repeating tick pre-enqueues its next tick
                    // (cancel_timer/cancel_reminder in the body removes it); a repeating timer's next tick may also be lost.
                    var consumed = RemoveFromMailbox("mailboxes", chField, "_ao_msg", snowcatTyped);
                    var nextTick = chField is not null
                        ? $"[mailboxes EXCEPT !.{chField} = IF _ao_msg.payload.rep /\\ _ao_msg.payload.tick < MaxRepeatTicks THEN _ao_BagAdd(_ao_BagRemoveOne(@, _ao_msg), _ao_BagSingle([_ao_msg EXCEPT !.payload.tick = @ + 1])) ELSE _ao_BagRemoveOne(@, _ao_msg)]"
                        : $"IF _ao_msg.payload.rep /\\ _ao_msg.payload.tick < MaxRepeatTicks THEN {AddToBag(consumed, ["[_ao_msg EXCEPT !.payload.tick = @ + 1]"])} ELSE {consumed}";
                    string[] baseMailboxes = h.HandlerKind switch
                    {
                        "timer" => [nextTick, consumed],
                        "reminder" => [nextTick],
                        _ => [consumed]
                    };
                    bool isTickHandler = h.HandlerKind is "timer" or "reminder";

                    string Delivery(string mb0, string indent)
                    {
                        var pcBase = !snowcatTyped ? null : isTickHandler ? "pendingCount" : "_ao_pcB";
                        var path = new TurnPath(
                            St: "_ao_st0", Mb: "_ao_mbB", Ap: "roleTasks", Es: "escalated",
                            Su: hasReentrant ? "_ao_su0" : null,
                            Ob: turn.CanYield ? (snowcatTyped ? "EmptyOutbox" : "<<>>") : null,
                            BaseMb: "_ao_mbB",
                            PreCents: 0, IrrBase: "0", IrrCents: 0,
                            Aliases: ImmutableDictionary.Create<string, string>(StringComparer.Ordinal).Add(h.ParamName, paramAlias),
                            LocalTypes: ImmutableDictionary.Create<string, VType>(StringComparer.Ordinal).Add(h.ParamName, turn.ParamType),
                            Writes: ImmutableDictionary.Create<string, FieldWrite>(StringComparer.Ordinal),
                            DirtyLocals: ImmutableHashSet.Create<string>(StringComparer.Ordinal),
                            Pc: pcBase,
                            BasePc: pcBase);
                        var lets = new StringBuilder();
                        lets.AppendLine($"{indent}LET _ao_key == _ao_msg.key");
                        if (trackCorr) lets.AppendLine($"{indent}    {TurnCorr} == _ao_msg.corr");
                        lets.AppendLine($"{indent}    {paramAlias} == _ao_msg.payload");
                        lets.AppendLine($"{indent}    _ao_st0 == ActorAt_{a.Name}(_ao_key)");
                        lets.AppendLine($"{indent}    _ao_mbB == {mb0}");
                        if (snowcatTyped && !isTickHandler) lets.AppendLine($"{indent}    _ao_pcB == pendingCount - 1");
                        if (hasReentrant) lets.AppendLine($"{indent}    _ao_su0 == suspended");
                        lets.AppendLine($"{indent}IN");
                        lets.Append(RenderStmts(env, turn, h.Body, 0, path, indent + "  "));
                        return lets.ToString();
                    }

                    var ind = outerIndent + "     ";
                    if (baseMailboxes.Length == 1)
                    {
                        hsb.AppendLine($"{outerIndent}  /\\ {Delivery(baseMailboxes[0], ind).TrimStart()}");
                    }
                    else
                    {
                        hsb.AppendLine($"{outerIndent}  /\\ {Disj(ind, Delivery(baseMailboxes[0], ind + "      "), Delivery(baseMailboxes[1], ind + "      ")).TrimStart()}");
                    }
                    return hsb.ToString().TrimEnd();
                }

                sb.AppendLine($"{stepName} ==");
                if (!snowcatTyped)
                {
                    sb.AppendLine(RenderHandlerForChannel(null, HandlerParamType(h, a, msgByName, roleTaskByName), "  "));
                }
                else
                {
                    var matching = new List<(string Field, VType ParamType)>();
                    if (h.HandlerKind is "timer" or "reminder")
                    {
                        if (hasTicks)
                            matching.Add((TickChannelField, VType.Record([new("tick", VType.Int), new("rep", VType.Bool)])));
                    }
                    else if (h.HandlerKind == "role_task_timeout")
                    {
                        var tName = h.MsgType.StartsWith(OrgStepKernel.RoleTaskTimeoutSender + ":", StringComparison.Ordinal)
                            ? h.MsgType[(OrgStepKernel.RoleTaskTimeoutSender.Length + 1)..]
                            : h.MsgType;
                        if (assignedPairs.Any(p => p.Actor.Name == a.Name && p.Task.Name == tName))
                            matching.Add((RoleTaskTimeoutChannelField(a.Name, tName),
                                VType.Record([new(a.KeyBy?.Name ?? "task_id", VType.Str), new("role", VType.Str), new("task", VType.Str), new("hash", VType.Str)])));
                    }
                    else if (roleTaskByName.TryGetValue(h.MsgType, out var rtDecl))
                    {
                        if (assignedPairs.Any(p => p.Actor.Name == a.Name && p.Task.Name == rtDecl.Name))
                        {
                            var fields = new List<KeyValuePair<string, VType>>
                            {
                                new(a.KeyBy?.Name ?? "task_id", VType.Str),
                                new("role", VType.Str),
                                new("principal", VType.Str),
                                new("hash", VType.Str)
                            };
                            foreach (var rf in rtDecl.ResponseFields) fields.Add(new(rf.Name, TypeOfDecl(rf.TypeName)));
                            matching.Add((RoleTaskChannelField(a.Name, rtDecl.Name), VType.Record(fields)));
                        }
                    }
                    else if (msgByName.TryGetValue(h.MsgType, out var m))
                    {
                        matching.Add((MsgChannelField(m.Name), VType.Record(m.Fields.Select(f => new KeyValuePair<string, VType>(f.Name, TypeOfDecl(f.TypeName))))));
                    }

                    if (matching.Count == 0)
                        sb.AppendLine("  FALSE");
                    else if (matching.Count == 1)
                        sb.AppendLine(RenderHandlerForChannel(matching[0].Field, matching[0].ParamType, "  "));
                    else
                        sb.AppendLine("  \\/ " + string.Join("\n  \\/ ", matching.Select(m => "(\n" + RenderHandlerForChannel(m.Field, m.ParamType, "      ") + "\n     )")));
                }
                sb.AppendLine();
            }
        }

        // Drop steps: the runtime's routing ACL discards a message addressed to an actor that none of its handlers accept.
        var dropSteps = new List<string>();
        sb.AppendLine(@"\* --- Unhandled Message Drop Steps ---");
        foreach (var a in spec.Actors)
        {
            var stepName = $"Unhandled_{a.Name}_Step";
            nextDisjuncts.Add(stepName);
            dropSteps.Add(stepName);
            sb.AppendLine($"{stepName} ==");
            if (!snowcatTyped)
            {
                var accepted = a.Handlers.Count == 0 ? "FALSE" : string.Join(" \\/ ", a.Handlers.Select(HandlerAccepts));
                sb.AppendLine("  \\E _ao_msg \\in DOMAIN mailboxes :");
                sb.AppendLine($"    /\\ _ao_msg.dst = {Quote(a.Name)}");
                sb.AppendLine($"    /\\ _ao_msg.src \\notin {{{Quote(OrgStepKernel.TimerSender)}, {Quote(OrgStepKernel.ReminderSender)}}}");
                sb.AppendLine($"    /\\ ~({accepted})");
                sb.AppendLine($"    /\\ mailboxes' = {RemoveOneCopy("mailboxes", "_ao_msg")}");
                sb.AppendLine($"    {FormatUnchanged("mailboxes")}");
            }
            else
            {
                var dropBranches = new List<string>();
                foreach (var ch in channels.Where(c => !c.IsTick && c.MsgType is not null))
                {
                    if (ch.RoleTaskActor is not null && ch.RoleTaskActor != a.Name) continue;
                    var matchingHandlers = a.Handlers.Where(h => h.MsgType == ch.MsgType).ToList();
                    if (matchingHandlers.Any(h => h.AllowedSources.Contains("*"))) continue;
                    var allowed = matchingHandlers.SelectMany(h => h.AllowedSources).Distinct(StringComparer.Ordinal).ToList();
                    var b = new StringBuilder();
                    b.AppendLine($"(\\E _ao_msg \\in DOMAIN mailboxes.{ch.FieldName} :");
                    b.AppendLine($"      /\\ _ao_msg.dst = {Quote(a.Name)}");
                    if (allowed.Count > 0)
                        b.AppendLine($"      /\\ _ao_msg.src \\notin {{{string.Join(", ", allowed.Select(Quote))}}}");
                    b.AppendLine($"      /\\ mailboxes' = {RemoveFromMailbox("mailboxes", ch.FieldName, "_ao_msg", snowcatTyped: true)}");
                    b.AppendLine("      /\\ pendingCount' = pendingCount - 1");
                    b.Append($"      {FormatUnchanged("mailboxes", "pendingCount")})");
                    dropBranches.Add(b.ToString());
                }
                sb.AppendLine(dropBranches.Count == 0 ? "  FALSE" : "  \\/ " + string.Join("\n  \\/ ", dropBranches));
            }
            sb.AppendLine();
        }

        // Resume steps. A resumed turn may suspend again, adding resume specs while this loop runs; each yield consumes a
        // statement, so this terminates.
        var resumeSpecs = env.ResumeSpecs;
        if (resumeSpecs.Count > 0)
            sb.AppendLine(@"\* --- Reentrant Actor Turn Resume Steps (rebased like OrgStepKernel.RebaseState) ---");
        for (int ri = 0; ri < resumeSpecs.Count; ri++)
        {
            var rs = resumeSpecs[ri];
            var turn = rs.Turn;
            var actorName = turn.Actor.Name;
            var stepName = $"Actor_{actorName}_H{turn.HandlerIdx}_Resume{rs.YieldId}_Step";
            nextDisjuncts.Add(stepName);
            handlerFairnessClasses[(actorName, turn.HandlerIdx)].Add(stepName);

            var paramAlias = $"_ao_p_{SafeId(turn.ParamName)}";
            var aliases = ImmutableDictionary.Create<string, string>(StringComparer.Ordinal).Add(turn.ParamName, paramAlias);
            var lets = new StringBuilder();
            foreach (var locName in rs.CapturedLocals)
            {
                var alias = $"_ao_l_{SafeId(locName)}_{env.Next()}";
                aliases = aliases.SetItem(locName, alias);
                lets.AppendLine($"           {alias} == _ao_s.locals.{SafeId(locName)}");
            }

            // RebaseState: the turn's plain writes overwrite the latest committed value; its set additions merge into it.
            var rebaseParts = rs.Writes.OrderBy(w => w.Key, StringComparer.Ordinal).Select(w =>
            {
                var fid = SafeId(w.Key);
                return w.Value.Plain ? $"!.{fid} = _ao_s.wr.{fid}" : $"!.{fid} = @ \\cup _ao_s.sa.{fid}";
            }).ToList();
            var rebased = rebaseParts.Count == 0 ? "_ao_fresh" : $"[_ao_fresh EXCEPT {string.Join(", ", rebaseParts)}]";

            sb.AppendLine($"{stepName} ==");
            if (snowcatTyped)
            {
                sb.AppendLine($"  \\E _ao_s \\in suspended.y{rs.YieldId} :");
                sb.AppendLine("    /\\ LET _ao_key == _ao_s.key");
                if (trackCorr) sb.AppendLine($"           {TurnCorr} == _ao_s.corr");
                if (hasStash) sb.AppendLine("           _ao_msg == _ao_s.envelope");
                sb.AppendLine($"           {paramAlias} == _ao_s.payload");
                sb.AppendLine($"           _ao_fresh == ActorAt_{actorName}(_ao_key)");
                sb.AppendLine($"           _ao_st0 == {rebased}");
                sb.AppendLine($"           _ao_su0 == [suspended EXCEPT !.y{rs.YieldId} = @ \\ {{_ao_s}}]");
                sb.AppendLine($"           _ao_w0 == ApplyOutbox([mb |-> mailboxes, ap |-> roleTasks, es |-> escalated, pc |-> pendingCount], {Quote(actorName)}, _ao_key, _ao_s.ob)");
                sb.Append(lets);
                sb.AppendLine("       IN");
            }
            else
            {
                sb.AppendLine("  \\E _ao_s \\in suspended :");
                sb.AppendLine($"    /\\ _ao_s.actor = {Quote(actorName)}");
                sb.AppendLine($"    /\\ _ao_s.hid = {turn.HandlerIdx}");
                sb.AppendLine($"    /\\ _ao_s.yid = {rs.YieldId}");
                sb.AppendLine("    /\\ LET _ao_key == _ao_s.key");
                if (trackCorr) sb.AppendLine($"           {TurnCorr} == _ao_s.corr");
                if (hasStash) sb.AppendLine("           _ao_msg == _ao_s.envelope");
                sb.AppendLine($"           {paramAlias} == _ao_s.payload");
                sb.AppendLine($"           _ao_fresh == ActorAt_{actorName}(_ao_key)");
                sb.AppendLine($"           _ao_st0 == {rebased}");
                sb.AppendLine("           _ao_su0 == suspended \\ {_ao_s}");
                sb.AppendLine("           _ao_w0 == ApplyOutbox([mb |-> mailboxes, ap |-> roleTasks, es |-> escalated], _ao_key, _ao_s.ob)");
                sb.Append(lets);
                sb.AppendLine("       IN");
            }

            // Resumed turns start with no pre-commit spend (it was charged when the turn suspended) and owe the
            // irreversible calls staged before the suspension.
            var path = new TurnPath(
                St: "_ao_st0", Mb: "_ao_w0.mb", Ap: "_ao_w0.ap", Es: "_ao_w0.es",
                Su: "_ao_su0", Ob: "_ao_s.ob", BaseMb: "mailboxes",
                PreCents: 0, IrrBase: "_ao_s.irr", IrrCents: 0,
                Aliases: aliases, LocalTypes: rs.LocalTypes.SetItem(turn.ParamName, turn.ParamType), Writes: rs.Writes,
                DirtyLocals: rs.DirtyLocals,
                Pc: snowcatTyped ? "_ao_w0.pc" : null,
                BasePc: snowcatTyped ? "pendingCount" : null);
            sb.AppendLine(RenderResumeBody(env, rs, path, "       "));
            sb.AppendLine();
        }

        sb.AppendLine(@"\* --- Demonic Nondeterministic Agent Abstractions ---");
        int agentStepCostCents = verify.Bounds.TryGetValue("AgentStepCostUsd", out var acv) && acv.Count > 0
            ? ToCents(Convert.ToDouble(acv[0], CultureInfo.InvariantCulture), "AgentStepCostUsd")
            : 25;
        int agentStepTokens = verify.Bounds.TryGetValue("AgentStepTokens", out var atv) && atv.Count > 0
            ? Convert.ToInt32(atv[0], CultureInfo.InvariantCulture)
            : 1000;

        // Agents imply per-correlation tallies: an activation's steps, cost and budgets are its own request's.
        const string agentCorr = "_ao_msg.corr";
        string agentStepsOf = Spent("agentSteps", agentCorr);
        // Budgets in declaration order: the first one the next step would exceed applies its own action.
        var budgetChecks = new List<(string Ok, bool Escalates)>();
        foreach (var b in spec.Budgets)
        {
            var guards = new List<string>();
            if (b.MaxUsdPerCorrelation is double mu)
                guards.Add($"{Spent("correlationCostCents", agentCorr)} + {agentStepCostCents} <= {ToCents(mu, "max_usd_per_correlation")}");
            if (b.MaxTokensPerCorrelation is int mt)
                guards.Add($"{Spent("correlationTokens", agentCorr)} + {agentStepTokens} <= {mt}");
            if (guards.Count == 0) continue;
            bool escalates = string.Equals(b.OnExceededAction, "escalate", StringComparison.OrdinalIgnoreCase) && b.EscalateRole is not null;
            budgetChecks.Add(("(" + string.Join(" /\\ ", guards) + ")", escalates));
        }
        string budgetOkExpr = budgetChecks.Count > 0 ? string.Join(" /\\ ", budgetChecks.Select(c => c.Ok)) : "TRUE";
        string ChargeAgentStep(string extraCents, string indent) =>
            $"{indent}/\\ agentSteps' = _ao_Add(agentSteps, {agentCorr}, 1)\n" +
            $"{indent}/\\ correlationCostCents' = _ao_Add(correlationCostCents, {agentCorr}, {agentStepCostCents}{extraCents})\n" +
            $"{indent}/\\ correlationTokens' = _ao_Add(correlationTokens, {agentCorr}, {agentStepTokens})";
        string consumedAgentMsg = RemoveOneCopy("mailboxes", "_ao_msg");
        string agentEscKey = AgentEscalationKeyExpr(msgByName.Values);

        foreach (var ag in spec.Agents)
        {
            var stepName = $"Agent_{IdPart(ag.Name)}_Step";
            nextDisjuncts.Add(stepName);

            bool pinKeys = !(verify.Bounds.TryGetValue(OrgModelChecker.AgentKeyPinningBound, out var pk) && pk.Count > 0 && !ExprEvaluator.ToBool(pk[0]));
            var spendSet = $"Agent_{IdPart(ag.Name)}_Spends";
            List<OrgModelChecker.AgentSpend> spends;
            try { spends = maxAgentSteps > 0 ? OrgModelChecker.AgentToolSpends(ag, spec, OrgModelChecker.IntBound(verify, "MaxStates", int.MaxValue)) : []; }
            catch (OrgModelChecker.ExpansionException ex) { throw new TlaEmitException(ex.Message); }
            bool priced = spends.Count > 1;
            if (priced)
            {
                var choices = spends.Select(s => $"[cents |-> {ToCents(s.Usd, $"tool spend of agent {ag.Name}")}, calls |-> {s.Calls}]");
                sb.AppendLine($"{spendSet} == {{{string.Join(", ", choices)}}}");
            }
            // A paid escalation (the activation never emitted) may follow up to `turns` priced tool calls.
            var escSpendSet = $"Agent_{IdPart(ag.Name)}_EscalationSpends";
            List<OrgModelChecker.AgentSpend> escSpends;
            try { escSpends = OrgModelChecker.AgentToolSpends(ag, spec, OrgModelChecker.IntBound(verify, "MaxStates", int.MaxValue), ag.MaxTurns).Where(s => s.Calls <= Math.Max(ag.MaxTurns, 0)).ToList(); }
            catch (OrgModelChecker.ExpansionException ex) { throw new TlaEmitException(ex.Message); }
            bool escalationPriced = escSpends.Count > 1 || escSpends.Any(s => s.Usd != 0);
            if (escalationPriced)
            {
                var choices = escSpends.Select(s => $"[cents |-> {ToCents(s.Usd, $"tool spend of agent {ag.Name}")}]").Distinct();
                sb.AppendLine($"{escSpendSet} == {{{string.Join(", ", choices)}}}");
            }
            int maxEmits = OrgModelChecker.IntBound(verify, OrgModelChecker.MaxAgentEmitsPerActivationBound, OrgModelChecker.DefaultMaxAgentEmitsPerActivation);

            string RenderAgentBody(MsgDecl? inMsg, string indent)
            {
                var asb = new StringBuilder();
                string? inCh = inMsg is not null ? MsgChannelField(inMsg.Name) : null;
                string mbDom = inCh is not null ? $"mailboxes.{inCh}" : "mailboxes";
                string consumedMsg = RemoveFromMailbox("mailboxes", inCh, "_ao_msg", snowcatTyped);
                string escKey;
                if (inMsg is null)
                {
                    escKey = agentEscKey;
                }
                else if (OrgStepKernel.CorrelationKeyField(inMsg) is { } cf)
                {
                    var inField = inMsg.Fields.FirstOrDefault(f => f.Name == cf);
                    var ft = inField is not null ? TypeOfDecl(inField.TypeName) : VType.Str;
                    var access = $"_ao_msg.payload.{PayloadId(cf, ft)}";
                    escKey = ft.Kind == VKind.Str
                        ? $"(IF {access} \\notin {{\"\", {NullValue}}} THEN {access} ELSE {Quote(OrgStepKernel.GlobalCorrelationKey)})"
                        : ToStr(access, ft, $"correlation key of {inMsg.Name}");
                }
                else
                {
                    escKey = Quote(OrgStepKernel.GlobalCorrelationKey);
                }

                string pcConsume = "(IF _ao_msg.turn = 0 THEN 1 ELSE 0)";

                asb.AppendLine($"{indent}\\E _ao_msg \\in DOMAIN {mbDom} :");
                asb.AppendLine($"{indent}  /\\ _ao_msg.dst = {Quote(ag.Name)}");
                // Disjunct 1: MaxAgentSteps reached -> escalate!
                asb.AppendLine($"{indent}  /\\ (\\/ (/\\ {agentStepsOf} >= MaxAgentSteps");
                asb.AppendLine($"{indent}          /\\ escalated' = escalated \\cup {{{escKey}}}");
                asb.AppendLine($"{indent}          /\\ mailboxes' = {consumedMsg}");
                if (snowcatTyped)
                {
                    asb.AppendLine($"{indent}          /\\ pendingCount' = pendingCount - {pcConsume}");
                    asb.AppendLine($"{indent}          {FormatUnchanged("escalated", "mailboxes", "pendingCount")})");
                }
                else
                {
                    asb.AppendLine($"{indent}          {FormatUnchanged("escalated", "mailboxes")})");
                }

                // Disjunct 2: the first budget the next step would exceed -> its own escalate or halt.
                for (int bi = 0; bi < budgetChecks.Count; bi++)
                {
                    var exceeded = string.Concat(budgetChecks.Take(bi).Select(c => $" /\\ {c.Ok}")) + $" /\\ ~{budgetChecks[bi].Ok}";
                    asb.AppendLine($"{indent}      \\/ (/\\ {agentStepsOf} < MaxAgentSteps{exceeded}");
                    asb.AppendLine($"{indent}          /\\ mailboxes' = {consumedMsg}");
                    if (snowcatTyped)
                        asb.AppendLine($"{indent}          /\\ pendingCount' = pendingCount - {pcConsume}");
                    if (budgetChecks[bi].Escalates)
                    {
                        asb.AppendLine($"{indent}          /\\ escalated' = escalated \\cup {{{escKey}}}");
                        asb.AppendLine($"{indent}          {(snowcatTyped ? FormatUnchanged("escalated", "mailboxes", "pendingCount") : FormatUnchanged("escalated", "mailboxes"))})");
                    }
                    else
                    {
                        asb.AppendLine($"{indent}          {(snowcatTyped ? FormatUnchanged("mailboxes", "pendingCount") : FormatUnchanged("mailboxes"))})");
                    }
                }

                // Both emits and priced calls consume the same activation's turn budget.
                string turnExpr = snowcatTyped
                    ? "_ao_msg.turn"
                    : "(IF \"_ao_turn\" \\in DOMAIN _ao_msg.payload THEN _ao_msg.payload[\"_ao_turn\"] ELSE 0)";

                // Disjunct 3: Normal demonic agent step within step & budget caps. Escalating is a paid model call when
                // the activation never emitted (it may also have spent its turns on priced tools first); after an
                // emit it only ends the activation.
                asb.AppendLine($"{indent}      \\/ (/\\ {agentStepsOf} < MaxAgentSteps{(budgetChecks.Count > 0 ? $" /\\ {budgetOkExpr}" : "")}");
                string escUnchanged(params string[] extra) => snowcatTyped
                    ? FormatUnchanged(["escalated", "mailboxes", "pendingCount", .. extra])
                    : FormatUnchanged(["escalated", "mailboxes", .. extra]);
                asb.AppendLine($"{indent}          /\\ (\\/ (/\\ {turnExpr} = 0");
                if (escalationPriced) asb.AppendLine($"{indent}                  /\\ \\E _ao_ec \\in {escSpendSet} :");
                var escInd = escalationPriced ? $"{indent}                       " : $"{indent}                  ";
                asb.AppendLine($"{escInd}/\\ escalated' = escalated \\cup {{{escKey}}}");
                asb.AppendLine($"{escInd}/\\ mailboxes' = {consumedMsg}");
                if (snowcatTyped) asb.AppendLine($"{escInd}/\\ pendingCount' = pendingCount - {pcConsume}");
                asb.AppendLine(ChargeAgentStep(escalationPriced ? " + _ao_ec.cents" : "", escInd));
                asb.AppendLine($"{escInd}{escUnchanged("agentSteps", "correlationCostCents", "correlationTokens")})");
                asb.AppendLine($"{indent}              \\/ (/\\ {turnExpr} > 0");
                asb.AppendLine($"{indent}                  /\\ escalated' = escalated \\cup {{{escKey}}}");
                asb.AppendLine($"{indent}                  /\\ mailboxes' = {consumedMsg}");
                if (snowcatTyped) asb.AppendLine($"{indent}                  /\\ pendingCount' = pendingCount - {pcConsume}");
                asb.AppendLine($"{indent}                  {escUnchanged()})");
                string turnsUsed = priced ? $"{turnExpr} + _ao_msg.toolCalls + _ao_tc.calls + 1" : $"{turnExpr} + 1";
                string updateCalls = priced ? ", !.toolCalls = @ + _ao_tc.calls" : "";
                string continued = snowcatTyped
                    ? $"[_ao_msg EXCEPT !.turn = @ + 1{updateCalls}]"
                    : $"[_ao_msg EXCEPT !.payload = (\"_ao_turn\" :> {turnExpr} + 1) @@ _ao_msg.payload{updateCalls}]";

                foreach (var route in ag.Emits)
                {
                    var mdecl = msgByName[route.MsgType];
                    foreach (var tgt in route.Targets)
                    {
                        // Same choices as the BFS checker: optional priced tool spend, and whether the activation keeps going
                        // after this emit (`_ao_cont`, only while another agent step remains).
                        var quantifiers = new List<string>();
                        if (priced) quantifiers.Add($"_ao_tc \\in {spendSet}");
                        quantifiers.Add("_ao_cont \\in BOOLEAN");
                        string remaining = snowcatTyped
                            ? $"(IF _ao_cont THEN [mailboxes EXCEPT !.{inCh} = _ao_BagAdd(_ao_BagRemoveOne(@, _ao_msg), _ao_BagSingle({continued}))] ELSE {consumedMsg})"
                            : $"(IF _ao_cont THEN {AddToBag(consumedMsg, [continued])} ELSE {consumedMsg})";
                        string mailboxUpdate;

                        if (tgt == "External")
                        {
                            mailboxUpdate = remaining;
                        }
                        else
                        {
                            var tgtActor = actorByName.GetValueOrDefault(tgt);
                            var fieldExprs = new List<(string Name, string Expr)>();
                            foreach (var f in mdecl.Fields)
                            {
                                var dom = DomainForField(mdecl, f, verify, spec, domains, floatEnc, tgt);
                                var sid = PayloadId(f.Name, VType.Str);
                                var qv = $"_ao_v_{SafeId(f.Name)}";
                                if (f.TypeName == "Id" && pinKeys)
                                {
                                    if (!snowcatTyped)
                                    {
                                        // The BFS checker pins the raw inbound value; a number in an Id slot would mix types in TLC.
                                        if (PossibleInboundMsgTypes(spec, verify, ag.Name).Select(m => (m, fd: m.Fields.FirstOrDefault(x => x.Name == f.Name)))
                                                .FirstOrDefault(p => p.fd is not null && TypeOfDecl(p.fd.TypeName).Kind != VKind.Str) is { fd: { } badField } bad)
                                            throw new TlaEmitException(
                                                $"agent '{ag.Name}' pins outbound Id field '{mdecl.Name}.{f.Name}' from non-string inbound field '{bad.m.Name}.{badField.Name}' ({badField.TypeName}); TLA+ cannot represent it exactly; use the BFS checker");
                                        // Correlation-key pinning: a same-named inbound field fixes the value; otherwise it is free.
                                        quantifiers.Add($"{qv} \\in (IF \"{sid}\" \\in DOMAIN _ao_msg.payload /\\ _ao_msg.payload.{sid} \\notin {{\"\", {NullValue}}} THEN {{_ao_msg.payload.{sid}}} ELSE {{{string.Join(", ", dom)}}})");
                                        fieldExprs.Add((f.Name, qv));
                                    }
                                    else if (inMsg?.Fields.FirstOrDefault(x => x.Name == f.Name) is { } inField)
                                    {
                                        var inType = TypeOfDecl(inField.TypeName);
                                        if (inType.Kind == VKind.Str)
                                        {
                                            quantifiers.Add($"{qv} \\in (IF _ao_msg.payload.{sid} \\notin {{\"\", {NullValue}}} THEN {{_ao_msg.payload.{sid}}} ELSE {{{string.Join(", ", dom)}}})");
                                            fieldExprs.Add((f.Name, qv));
                                        }
                                        else
                                        {
                                            throw new TlaEmitException(
                                                $"agent '{ag.Name}' pins outbound Id field '{mdecl.Name}.{f.Name}' from non-string inbound field '{inMsg.Name}.{inField.Name}' ({inField.TypeName}); the Snowcat-typed TLA+ backend only supports string/Id correlation-key pinning.");
                                        }
                                    }
                                    else if (dom.Count == 1)
                                    {
                                        fieldExprs.Add((f.Name, dom[0]));
                                    }
                                    else
                                    {
                                        quantifiers.Add($"{qv} \\in {{{string.Join(", ", dom)}}}");
                                        fieldExprs.Add((f.Name, qv));
                                    }
                                }
                                else if (dom.Count == 1)
                                {
                                    fieldExprs.Add((f.Name, dom[0]));
                                }
                                else
                                {
                                    quantifiers.Add($"{qv} \\in {{{string.Join(", ", dom)}}}");
                                    fieldExprs.Add((f.Name, qv));
                                }
                            }

                            var keyExpr = tgtActor is not null
                                ? RuntimeKeyExpr(tgtActor, mdecl, fieldExprs.ToDictionary(fe => fe.Name, fe => fe.Expr, StringComparer.Ordinal))
                                : Quote(OrgStepKernel.SingletonKey);
                            var pStr = fieldExprs.Count == 0 ? "[_empty |-> TRUE]" : "[" + string.Join(", ", fieldExprs.Select(fe => $"{PayloadId(fe.Name, mdecl.Fields.First(x => x.Name == fe.Name).TypeName)} |-> {fe.Expr}")) + "]";
                            var newMsg = MsgEnvelope(Quote(ag.Name), Quote(tgt), Quote(route.MsgType), keyExpr, pStr, snowcatTyped, agentCorr);
                            if (snowcatTyped)
                            {
                                var outCh = MsgChannelField(route.MsgType);
                                mailboxUpdate = outCh == inCh
                                    ? $"(IF _ao_cont THEN [mailboxes EXCEPT !.{inCh} = _ao_BagAdd(_ao_BagAdd(_ao_BagRemoveOne(@, _ao_msg), _ao_BagSingle({continued})), _ao_BagSingle({newMsg}))] ELSE [mailboxes EXCEPT !.{inCh} = _ao_BagAdd(_ao_BagRemoveOne(@, _ao_msg), _ao_BagSingle({newMsg}))])"
                                    : $"(IF _ao_cont THEN [mailboxes EXCEPT !.{inCh} = _ao_BagAdd(_ao_BagRemoveOne(@, _ao_msg), _ao_BagSingle({continued})), !.{outCh} = _ao_BagAdd(@, _ao_BagSingle({newMsg}))] ELSE [mailboxes EXCEPT !.{inCh} = _ao_BagRemoveOne(@, _ao_msg), !.{outCh} = _ao_BagAdd(@, _ao_BagSingle({newMsg}))])";
                            }
                            else
                            {
                                mailboxUpdate = AddToBag(remaining, [newMsg]);
                            }
                        }

                        asb.AppendLine($"{indent}              \\/ (\\E {string.Join(", ", quantifiers)} :");
                        asb.AppendLine($"{indent}                    /\\ {turnsUsed} <= {ag.MaxTurns}");
                        asb.AppendLine($"{indent}                    /\\ (_ao_cont => ({agentStepsOf} + 1 < MaxAgentSteps /\\ {turnExpr} + 1 < {maxEmits} /\\ {turnsUsed} < {ag.MaxTurns}))");
                        asb.AppendLine(ChargeAgentStep(priced ? " + _ao_tc.cents" : "", $"{indent}                    "));
                        asb.AppendLine($"{indent}                    /\\ mailboxes' = {mailboxUpdate}");
                        if (snowcatTyped)
                        {
                            asb.AppendLine($"{indent}                    /\\ pendingCount' = pendingCount - {pcConsume}{(tgt == "External" ? "" : " + 1")}");
                            asb.AppendLine($"{indent}                    {FormatUnchanged("agentSteps", "correlationCostCents", "correlationTokens", "mailboxes", "pendingCount")})");
                        }
                        else
                        {
                            asb.AppendLine($"{indent}                    {FormatUnchanged("agentSteps", "correlationCostCents", "correlationTokens", "mailboxes")})");
                        }
                    }
                }
                asb.Append($"{indent}             )))");
                return asb.ToString();
            }

            sb.AppendLine($"{stepName} ==");
            if (!snowcatTyped)
            {
                sb.AppendLine(RenderAgentBody(null, "  "));
            }
            else
            {
                var inboundMsgs = PossibleInboundMsgTypes(spec, verify, ag.Name);
                if (inboundMsgs.Count == 0)
                    sb.AppendLine("  FALSE");
                else if (inboundMsgs.Count == 1)
                    sb.AppendLine(RenderAgentBody(inboundMsgs[0], "  "));
                else
                    sb.AppendLine("  \\/ " + string.Join("\n  \\/ ", inboundMsgs.Select(m => "(\n" + RenderAgentBody(m, "      ") + "\n     )")));
            }
            sb.AppendLine();
        }

        var roleFairness = new List<string>();
        if (assignedPairs.Count > 0)
        {
            nextDisjuncts.Add("Role_Task_Step");

            var escalatableRoles = spec.Roles
                .Where(r => r.TimeoutAction == "escalate" && !string.IsNullOrWhiteSpace(r.EscalateTarget))
                .ToList();

            List<Dictionary<string, string>> EnumerateTlaRoleTaskResponses(RoleTaskDecl rt)
            {
                var list = new List<Dictionary<string, string>> { new(StringComparer.Ordinal) };
                foreach (var rf in rt.ResponseFields)
                {
                    var dom = FormatDomain(Checked(() => domains.RoleTaskFieldDomain(rt, rf)), rf.TypeName, $"domain of {rt.Name}.{rf.Name}", spec, verify, floatEnc);
                    var next = new List<Dictionary<string, string>>();
                    foreach (var p in list)
                    {
                        foreach (var v in dom)
                        {
                            var copy = new Dictionary<string, string>(p, StringComparer.Ordinal) { [rf.Name] = v };
                            next.Add(copy);
                        }
                    }
                    list = next;
                }
                return list;
            }

            void AppendResolution(string? role)
            {
                var branches = new List<string>();
                foreach (var (aa, rt) in assignedPairs)
                {
                    foreach (var resp in EnumerateTlaRoleTaskResponses(rt))
                    {
                        var payloadRec = RoleTaskPayloadRecord(aa, rt, resp);
                        if (snowcatTyped)
                        {
                            var respMsg = MsgEnvelope("_ao_pa.role", "_ao_pa.actor", Quote(rt.Name), "_ao_pa.key", payloadRec, snowcatTyped: true, trackCorr ? "_ao_pa.corr" : null);
                            branches.Add(
                                $"(/\\ _ao_pa.actor = {Quote(aa.Name)} /\\ _ao_pa.task = {Quote(rt.Name)}\n" +
                                "            /\\ pendingCount < MaxMailboxes\n" +
                                "            /\\ roleTasks' = _ao_BagRemoveOne(roleTasks, _ao_pa)\n" +
                                $"            /\\ mailboxes' = {AddToMailbox("mailboxes", RoleTaskChannelField(aa.Name, rt.Name), [respMsg], snowcatTyped: true)}\n" +
                                "            /\\ pendingCount' = pendingCount + 1\n" +
                                $"            {FormatUnchanged("roleTasks", "mailboxes", "pendingCount")})");
                        }
                        else
                        {
                            branches.Add(
                                $"(/\\ _ao_pa.actor = {Quote(aa.Name)} /\\ _ao_pa.task = {Quote(rt.Name)}\n" +
                                $"            /\\ {pending} < MaxMailboxes\n" +
                                "            /\\ roleTasks' = roleTasks (-) SetToBag({_ao_pa})\n" +
                                $"            /\\ mailboxes' = {AddToBag("mailboxes", [$"[src |-> _ao_pa.role, dst |-> _ao_pa.actor, type |-> {Quote(rt.Name)}, key |-> _ao_pa.key{CorrField(trackCorr ? "_ao_pa.corr" : null)}, payload |-> {payloadRec}]"])}\n" +
                                $"            {FormatUnchanged("roleTasks", "mailboxes")})");
                        }
                    }
                }
                // Timeout/Escalation branch: honor `timeout escalate(TargetRole)` chains!
                foreach (var er in escalatableRoles)
                {
                    var escExpr = snowcatTyped
                        ? $"_ao_BagAdd(_ao_BagRemoveOne(roleTasks, _ao_pa), _ao_BagSingle([_ao_pa EXCEPT !.role = {Quote(er.EscalateTarget!)}]))"
                        : $"(roleTasks (-) SetToBag({{_ao_pa}})) (+) SetToBag({{[_ao_pa EXCEPT !.role = {Quote(er.EscalateTarget!)}]}}) ";
                    branches.Add(
                        $"(/\\ _ao_pa.role = {Quote(er.Name)}\n" +
                        $"            /\\ roleTasks' = {escExpr.TrimEnd()}\n" +
                        $"            {FormatUnchanged("roleTasks")})");
                }
                var nonEscGuard = escalatableRoles.Count > 0
                    ? $"_ao_pa.role \\notin {{{string.Join(", ", escalatableRoles.Select(r => Quote(r.Name)))}}}\n            /\\ "
                    : "";
                foreach (var (aa, rt) in assignedPairs)
                {
                    var timeoutMsgType = OrgStepKernel.RoleTaskTimeoutMsgType(rt.Name);
                    bool hasTimeoutHandler = aa.Handlers.Any(h => h.HandlerKind == "role_task_timeout" && h.MsgType == timeoutMsgType);
                    if (hasTimeoutHandler)
                    {
                        var tpRec = RoleTaskTimeoutPayloadRecord(aa, rt.Name);
                        if (snowcatTyped)
                        {
                            var toMsg = MsgEnvelope(Quote(OrgStepKernel.RoleTaskTimeoutSender), "_ao_pa.actor", Quote(timeoutMsgType), "_ao_pa.key", tpRec, snowcatTyped: true, trackCorr ? "_ao_pa.corr" : null);
                            branches.Add(
                                $"(/\\ {nonEscGuard}_ao_pa.actor = {Quote(aa.Name)} /\\ _ao_pa.task = {Quote(rt.Name)}\n" +
                                "            /\\ pendingCount < MaxMailboxes\n" +
                                "            /\\ roleTasks' = _ao_BagRemoveOne(roleTasks, _ao_pa)\n" +
                                $"            /\\ mailboxes' = {AddToMailbox("mailboxes", RoleTaskTimeoutChannelField(aa.Name, rt.Name), [toMsg], snowcatTyped: true)}\n" +
                                "            /\\ pendingCount' = pendingCount + 1\n" +
                                $"            {FormatUnchanged("roleTasks", "mailboxes", "pendingCount")})");
                        }
                        else
                        {
                            branches.Add(
                                $"(/\\ {nonEscGuard}_ao_pa.actor = {Quote(aa.Name)} /\\ _ao_pa.task = {Quote(rt.Name)}\n" +
                                $"            /\\ {pending} < MaxMailboxes\n" +
                                "            /\\ roleTasks' = roleTasks (-) SetToBag({_ao_pa})\n" +
                                $"            /\\ mailboxes' = {AddToBag("mailboxes", [$"[src |-> {Quote(OrgStepKernel.RoleTaskTimeoutSender)}, dst |-> _ao_pa.actor, type |-> {Quote(timeoutMsgType)}, key |-> _ao_pa.key{CorrField(trackCorr ? "_ao_pa.corr" : null)}, payload |-> {tpRec}]"])}\n" +
                                $"            {FormatUnchanged("roleTasks", "mailboxes")})");
                        }
                    }
                    else
                    {
                        var removeExpr = snowcatTyped ? "_ao_BagRemoveOne(roleTasks, _ao_pa)" : "roleTasks (-) SetToBag({_ao_pa})";
                        branches.Add(
                            $"(/\\ {nonEscGuard}_ao_pa.actor = {Quote(aa.Name)} /\\ _ao_pa.task = {Quote(rt.Name)}\n" +
                            $"            /\\ roleTasks' = {removeExpr}\n" +
                            "            /\\ escalated' = escalated \\cup {_ao_pa.key}\n" +
                            $"            {FormatUnchanged("roleTasks", "escalated")})");
                    }
                }

                sb.AppendLine("  \\E _ao_pa \\in DOMAIN roleTasks :");
                if (role is not null) sb.AppendLine($"    /\\ _ao_pa.role = {Quote(role)}");
                sb.AppendLine("    /\\ (\\/ " + string.Join("\n        \\/ ", branches) + ")");
                sb.AppendLine();
            }

            sb.AppendLine(@"\* --- Role Task Response & SLA Timeout/Escalation Steps ---");
            sb.AppendLine("Role_Task_Step ==");
            AppendResolution(null);
            // Fairness class role(R): resolve some pending role task currently assigned to R.
            foreach (var r in spec.Roles)
            {
                var opName = $"Role_Task_Role_{SafeId(r.Name)}";
                sb.AppendLine($"{opName} ==");
                AppendResolution(r.Name);
                roleFairness.Add(opName);
            }
        }

        sb.AppendLine(@"\* --- Specification (Init / Next / Fairness) ---");
        sb.AppendLine("Init ==");
        sb.AppendLine(snowcatTyped ? "  /\\ mailboxes = EmptyMailboxes" : "  /\\ mailboxes = EmptyBag");
        if (hasStash) sb.AppendLine(snowcatTyped ? "  /\\ stashed = EmptyMailboxes" : "  /\\ stashed = EmptyBag");
        sb.AppendLine(snowcatTyped ? "  /\\ roleTasks = _ao_EmptyBag" : "  /\\ roleTasks = EmptyBag");
        sb.AppendLine("  /\\ escalated = {}");
        sb.AppendLine($"  /\\ worldFired = [_ao_g \\in 1..{worldGroupCount} |-> 0]");
        var zeroTally = trackCorr ? "[_ao_c \\in {} |-> 0]" : "0";
        sb.AppendLine($"  /\\ agentSteps = {zeroTally}");
        sb.AppendLine($"  /\\ correlationCostCents = {zeroTally}");
        sb.AppendLine($"  /\\ correlationTokens = {zeroTally}");
        if (snowcatTyped) sb.AppendLine("  /\\ pendingCount = 0");
        if (hasTunables) sb.AppendLine("  /\\ tunables \\in TunableSpace");
        if (hasReentrant)
        {
            sb.AppendLine(snowcatTyped && env.ResumeSpecs.Count > 0
                ? "  /\\ suspended = [" + string.Join(", ", env.ResumeSpecs.Select(rs => $"y{rs.YieldId} |-> {{}}")) + "]"
                : "  /\\ suspended = {}");
        }
        if (useStepParity) sb.AppendLine("  /\\ stepParity = 0");
        if (TracksContractViolations(spec)) sb.AppendLine($"  /\\ {ContractViolationVar} = \"\"");
        foreach (var a in spec.Actors)
            sb.AppendLine($"  /\\ actor_{a.Name} = [_ao_k \\in InitKeys_{a.Name} |-> InitState_{a.Name}]");
        sb.AppendLine();

        sb.AppendLine("Next ==");
        sb.AppendLine(nextDisjuncts.Count > 0 ? "  \\/ " + string.Join("\n  \\/ ", nextDisjuncts) : "  UNCHANGED vars");
        sb.AppendLine();

        // Weak fairness per class, the same classes the BFS checker uses: handler(A,i) (delivery + resume steps), drop(A),
        // agent(G), role(R) and world(i) (all inputs of one fair `input`).
        var fairness = new List<string>();
        fairness.AddRange(handlerFairnessClasses.Values.Select(steps => $"WF_vars({string.Join(" \\/ ", steps)})"));
        fairness.AddRange(dropSteps.Select(step => $"WF_vars({step})"));
        fairness.AddRange(spec.Agents.Select(ag => $"WF_vars(Agent_{IdPart(ag.Name)}_Step)"));
        fairness.AddRange(roleFairness.Select(op => $"WF_vars({op})"));
        fairness.AddRange(worldFairnessClasses.Where(c => c.Count > 0).Select(steps => $"WF_vars({string.Join(" \\/ ", steps)})"));
        sb.AppendLine("Fairness ==");
        sb.AppendLine(fairness.Count > 0 ? "  /\\ " + string.Join("\n  /\\ ", fairness) : "  TRUE");
        sb.AppendLine();
        sb.AppendLine("Spec == Init /\\ [][Next]_vars /\\ Fairness");
        sb.AppendLine();

        sb.AppendLine(@"\* --- Safety Invariants & Temporal Properties ---");
        // An actor turn, timer, reminder, resume or agent emit that overflows the mailbox fails like the BFS checker's
        // MailboxLimitExceeded (world inputs and approvals are throttled instead, so they never overflow).
        sb.AppendLine("Inv_MailboxLimitExceeded ==");
        sb.AppendLine(snowcatTyped ? "  pendingCount <= MaxMailboxes" : $"  {pending} <= MaxMailboxes");
        if (hasReentrant)
        {
            var count = snowcatTyped && env.ResumeSpecs.Count > 0 ? "SuspendedCount(suspended)" : "Cardinality(suspended)";
            sb.AppendLine($"Inv_SuspensionLimitExceeded == {count} <= {OrgModelChecker.IntBound(verify, "MaxSuspendedTurns", VerificationDefaults.MaxSuspendedTurns)}");
        }
        sb.AppendLine();
        if (TracksContractViolations(spec))
        {
            // A turn the BFS checker reports as a ContractViolation (e.g. no extern result satisfies `ensures`).
            sb.AppendLine("Inv_ContractViolation ==");
            sb.AppendLine($"  {ContractViolationVar} = \"\"");
            sb.AppendLine();
        }
        if (trackCorr)
        {
            sb.AppendLine("_ao_Corrs == {0} \\cup DOMAIN agentSteps \\cup DOMAIN correlationCostCents \\cup DOMAIN correlationTokens");
            sb.AppendLine();
        }
        foreach (var inv in verify.Invariants)
        {
            sb.AppendLine($"Inv_{SafeId(inv.Name)} ==");
            if (string.Equals(inv.TargetCollection, "__global__", StringComparison.Ordinal))
            {
                var gCtx = new ExprRenderContext(roleNames, enumValues, IsGlobalInvariant: true, FloatEnc: floatEnc, GlobalCorr: trackCorr ? "_ao_gc" : null);
                // Each request's own spend must satisfy it (the zero tally stands for a request that hasn't spent yet).
                sb.AppendLine(trackCorr
                    ? $"  \\A _ao_gc \\in _ao_Corrs : {RenderCond(inv.Predicate, gCtx)}"
                    : $"  {RenderCond(inv.Predicate, gCtx)}");
            }
            else
            {
                sb.AppendLine($"  {RenderForAllInstances(inv.TargetCollection, inv.QuantifierVar, inv.Predicate, actorByName, roleNames, enumValues, floatEnc, dirtyFloatFields)}");
            }
            sb.AppendLine();
        }

        foreach (var tmp in verify.Temporals)
        {
            sb.AppendLine($"Prop_{SafeId(tmp.Name)} ==");
            if (string.Equals(tmp.TargetCollection, "__global__", StringComparison.Ordinal))
            {
                if (trackCorr && MentionsSpendTally(tmp.Predicate))
                    throw new TlaEmitException($"temporal property '{tmp.Name}' is over per-request spend, which the TLA+ backend cannot represent exactly for liveness; use the BFS checker");
                var gCtx = new ExprRenderContext(roleNames, enumValues, IsGlobalInvariant: true, FloatEnc: floatEnc);
                sb.AppendLine($"  <>({RenderCond(tmp.Predicate, gCtx)})");
            }
            else
            {
                sb.AppendLine($"  <>({RenderForAllInstances(tmp.TargetCollection, tmp.QuantifierVar, tmp.Predicate, actorByName, roleNames, enumValues, floatEnc, dirtyFloatFields)})");
            }
            sb.AppendLine();
        }

        sb.AppendLine("====");

        var varsSb = new StringBuilder();
        if (snowcatTyped)
        {
            var corrType = trackCorr ? ", corr: Int" : "";
            var roleTaskSnowcatType = $"[actor: Str, key: Str, role: Str, task: Str, hash: Str{corrType}]";
            var mailboxesSnowcatType = "[" + string.Join(", ", channels.Select(c =>
                $"{c.FieldName}: [src: Str, dst: Str, type: Str, key: Str, turn: Int, toolCalls: Int{corrType}, payload: {c.PayloadSnowcatType}] -> Int")) + "]";
            var outboxSnowcatType = $"[mb: {mailboxesSnowcatType}, drops: Set(Str), ap: {roleTaskSnowcatType} -> Int, esc: Bool, pc: Int]";

            if (hasReentrant && env.ResumeSpecs.Count > 0)
            {
                varsSb.AppendLine("SuspendedCount(S) == " + string.Join(" + ", env.ResumeSpecs.Select(rs => $"Cardinality(S.y{rs.YieldId})")));
                varsSb.AppendLine();
            }

            string SnowcatTypeForVar(string v)
            {
                if (v is "mailboxes" or "stashed") return mailboxesSnowcatType;
                if (v is "agentSteps" or "correlationCostCents" or "correlationTokens") return trackCorr ? "Int -> Int" : "Int";
                if (v is "stepParity" or "pendingCount") return "Int";
                if (v == ContractViolationVar) return "Str";
                if (v == "worldFired") return "Int -> Int";
                if (v == "escalated") return "Set(Str)";
                if (v == "roleTasks") return $"{roleTaskSnowcatType} -> Int";
                if (v == "tunables")
                {
                    var tType = floatEnc.UsePairs ? "<<Int, Int>>" : "Int";
                    return "[" + string.Join(", ", activeTunables.Select((_, idx) => $"_t_{idx}: {tType}")) + "]";
                }
                if (v == "suspended")
                {
                    if (env.ResumeSpecs.Count == 0) return "Set(Int)";
                    return "[" + string.Join(", ", env.ResumeSpecs.Select(rs =>
                    {
                        var plainWrites = rs.Writes.Where(w => w.Value.Plain).OrderBy(w => w.Key, StringComparer.Ordinal).Select(w => w.Key);
                        var setAddWrites = rs.Writes.Where(w => !w.Value.Plain).OrderBy(w => w.Key, StringComparer.Ordinal).Select(w => w.Key);
                        var elemFields = new List<string>
                        {
                            "key: Str",
                            "slot: Int",
                            $"payload: {SnowcatVType(rs.Turn.ParamType, floatEnc.UsePairs)}",
                            $"locals: {SnowcatRecType(rs.CapturedLocals, k => rs.LocalTypes.GetValueOrDefault(k, VType.Str), floatEnc.UsePairs)}",
                            $"wr: {SnowcatRecType(plainWrites, k => rs.Turn.StateTypes.GetValueOrDefault(k, VType.Str), floatEnc.UsePairs)}",
                            $"sa: {SnowcatRecType(setAddWrites, _ => VType.Set, floatEnc.UsePairs)}",
                            "irr: Int",
                            $"ob: {outboxSnowcatType}"
                        };
                        if (trackCorr) elemFields.Add("corr: Int");
                        if (hasStash)
                            elemFields.Add($"envelope: [src: Str, dst: Str, type: Str, key: Str, turn: Int, toolCalls: Int{corrType}, payload: {SnowcatVType(rs.Turn.ParamType, floatEnc.UsePairs)}]");
                        if (rs.CapturedExternArgNames.Count > 0)
                            elemFields.Add($"eargs: {SnowcatRecType(rs.CapturedExternArgNames, k => rs.ExternArgTypes.GetValueOrDefault(k, VType.Str), floatEnc.UsePairs)}");
                        return $"y{rs.YieldId}: Set([{string.Join(", ", elemFields)}])";
                    })) + "]";
                }
                if (v.StartsWith("actor_", StringComparison.Ordinal) && actorByName.TryGetValue(v["actor_".Length..], out var act))
                {
                    var stType = act.StateFields.Count == 0
                        ? "[_dummy: Bool]"
                        : "[" + string.Join(", ", act.StateFields.Select(sf => $"{SafeId(sf.Name)}: {SnowcatFieldType(sf.TypeName, floatEnc.UsePairs)}")) + "]";
                    return $"Str -> {stType}";
                }
                return "Str";
            }

            foreach (var v in vars)
            {
                varsSb.AppendLine($"\\* @type: {SnowcatTypeForVar(v)};");
                varsSb.AppendLine($"VARIABLE {v}");
            }
            varsSb.AppendLine("vars == <<" + string.Join(", ", vars) + ">>");
            varsSb.AppendLine();
        }
        else
        {
            varsSb.AppendLine("VARIABLES " + string.Join(", ", vars));
            varsSb.AppendLine("vars == <<" + string.Join(", ", vars) + ">>");
            varsSb.AppendLine();
        }

        headerSb.Append(varsSb);
        headerSb.Append(sb);
        var module = headerSb.ToString();
        return snowcatTyped ? ReplaceNullOutsideStrings(module) : module;
    }

    /// <summary>
    /// Replaces the <see cref="NullValue"/> token with a reserved string literal, leaving string literals untouched.
    /// Every string a module can produce is one of its literals, a number's digits, <c>"True"</c>/<c>"False"</c> or a
    /// <c>role:</c>-prefixed principal, so a string that equals none of its literals is a null distinct from them all.
    /// </summary>
    private static string ReplaceNullOutsideStrings(string module)
    {
        var literals = new HashSet<string>(StringComparer.Ordinal);
        ScanOutsideStrings(module, (_, _) => { }, (s, e) => literals.Add(module[(s + 1)..(e - 1)]));
        var sentinel = "_ao_null";
        while (literals.Contains(sentinel)) sentinel += "_";
        var token = new System.Text.RegularExpressions.Regex($@"\b{NullValue}\b");
        var result = new StringBuilder(module.Length);
        ScanOutsideStrings(module,
            (s, e) => result.Append(token.Replace(module[s..e], $"\"{sentinel}\"")),
            (s, e) => result.Append(module, s, e - s));
        return result.ToString();
    }

    /// <summary>Splits <paramref name="module"/> into code (comments included) and string-literal segments, in order.</summary>
    private static void ScanOutsideStrings(string module, Action<int, int> code, Action<int, int> literal)
    {
        int segStart = 0, i = 0;
        while (i < module.Length)
        {
            if (module[i] == '\\' && i + 1 < module.Length && module[i + 1] == '*')
            {
                // A line comment; a quote in it doesn't open a string.
                var eol = module.IndexOf('\n', i);
                i = eol < 0 ? module.Length : eol;
                continue;
            }
            if (module[i] != '"') { i++; continue; }
            code(segStart, i);
            int end = i + 1;
            while (end < module.Length && module[end] != '"')
                end += module[end] == '\\' ? 2 : 1;
            end = Math.Min(end + 1, module.Length);
            literal(i, end);
            i = segStart = end;
        }
        code(segStart, module.Length);
    }

    public static string EmitTlcConfig(OrgSpec spec, VerifyDecl verify, bool snowcatTyped = false)
    {
        CheckProofReferences(spec, verify);
        var sb = new StringBuilder();
        if (!snowcatTyped) sb.AppendLine($"CONSTANT {NullValue} = {NullValue}");
        sb.AppendLine("SPECIFICATION Spec");
        sb.AppendLine("INVARIANT Inv_MailboxLimitExceeded");
        if (spec.Actors.Any(a => a.IsReentrant || a.Handlers.Any(h => h.IsReentrant)))
            sb.AppendLine("INVARIANT Inv_SuspensionLimitExceeded");
        if (TracksContractViolations(spec)) sb.AppendLine("INVARIANT Inv_ContractViolation");
        foreach (var inv in verify.Invariants)
            sb.AppendLine($"INVARIANT Inv_{SafeId(inv.Name)}");
        foreach (var tmp in verify.Temporals)
            sb.AppendLine($"PROPERTY Prop_{SafeId(tmp.Name)}");
        return sb.ToString();
    }

    public static string EmitPreview(OrgSpec spec)
    {
        if (spec.Verifications.Any(v => v.ConservationClaims.Count > 0))
            return @"\* No TLA+ module: " + ConservationDecl.RequiresInduction;
        if (spec.Verifications.Any(v => v.KeyRelationClaims.Count > 0))
            return @"\* No TLA+ module: " + KeyRelationDecl.RequiresInduction;
        return spec.Verifications.FirstOrDefault() is { HasMonitors: false, FairDeliveryPerKey: false } first && !spec.Verifications.Any(v => v.EffectList.Count > 0)
            ? EmitTlaModule(spec, first) : "";
    }

    private static void CheckProofReferences(OrgSpec spec, VerifyDecl verify)
    {
        if (ProofReferenceBinder.Analyze(spec, verify).FirstOrDefault() is { } error)
            throw new TlaEmitException(error.ToString());
        if (verify.ConservationClaims.Count > 0) throw new TlaEmitException(ConservationDecl.RequiresInduction);
        if (verify.KeyRelationClaims.Count > 0) throw new TlaEmitException(KeyRelationDecl.RequiresInduction);
        if (verify.EffectList.Count > 0 || spec.Verifications.Any(v => v.EffectList.Count > 0))
            throw new TlaEmitException("TLA+ does not model committed effect contracts. Use the BFS backend.");
        if (verify.HasMonitors)
            throw new TlaEmitException($"Verify block '{verify.Name}' uses recurring response or message precedence, unsupported by the TLA+ backend. Use BFS.");
        if (verify.FairDeliveryPerKey)
            throw new TlaEmitException($"Verify block '{verify.Name}' uses {VerifyDecl.FairDeliveryPerKeyBound}. TLA+ cannot enumerate all dynamically addressed keys for fairness. Use BFS.");
    }

    private static string RenderForAllInstances(
        string actorName, string quantVar, Expr predicate, Dictionary<string, ActorDecl> actorByName,
        HashSet<string> roleNames, HashSet<string> enumValues, FloatEncoding floatEnc,
        Dictionary<string, HashSet<string>> dirtyFloatFields)
    {
        var actor = actorByName[actorName];
        var stateFields = actor.StateFields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        var instanceType = VType.Record(actor.StateFields.Select(f => new KeyValuePair<string, VType>(f.Name, TypeOfDecl(f.TypeName)))
            .Prepend(new KeyValuePair<string, VType>("escalated", VType.Bool)));
        var qAlias = $"_ao_q_{SafeId(quantVar)}";
        var ctx = new ExprRenderContext(roleNames, enumValues, QuantifierVar: quantVar, QuantifierAlias: qAlias, StateFields: stateFields,
            Types: new Dictionary<string, VType>(StringComparer.Ordinal) { [quantVar] = instanceType },
            FloatEnc: floatEnc, DirtyFloatFields: dirtyFloatFields.GetValueOrDefault(actorName));
        return $"\\A _ao_k \\in DOMAIN actor_{actorName} : LET {qAlias} == actor_{actorName}[_ao_k] IN {RenderCond(predicate, ctx)}";
    }

    private static VType HandlerParamType(ActorHandler h, ActorDecl actor, Dictionary<string, MsgDecl> msgByName, Dictionary<string, RoleTaskDecl> roleTaskByName)
    {
        if (h.HandlerKind is "timer" or "reminder")
            return VType.Record([new("tick", VType.Int), new("rep", VType.Bool)]);
        if (h.HandlerKind == "role_task_timeout")
            return VType.Record([new(actor.KeyBy?.Name ?? "task_id", VType.Str), new("role", VType.Str), new("task", VType.Str), new("hash", VType.Str)]) with { IsPayload = true };
        if (msgByName.TryGetValue(h.MsgType, out var m))
            return VType.Record(m.Fields.Select(f => new KeyValuePair<string, VType>(f.Name, TypeOfDecl(f.TypeName)))) with { IsPayload = true };
        if (roleTaskByName.TryGetValue(h.MsgType, out var rt))
        {
            var fields = new List<KeyValuePair<string, VType>>
            {
                new(actor.KeyBy?.Name ?? "task_id", VType.Str),
                new("role", VType.Str),
                new("principal", VType.Str),
                new("hash", VType.Str)
            };
            foreach (var rf in rt.ResponseFields) fields.Add(new(rf.Name, TypeOfDecl(rf.TypeName)));
            return VType.Record(fields) with { IsPayload = true };
        }
        return VType.Unknown;
    }

    private static VType JudgeResultType(JudgeDecl? judge) => judge is null
        ? VType.Unknown
        : VType.Record(judge.Questions.Select(q => new KeyValuePair<string, VType>(q.Name, q switch
            {
                NoulQuestion => VType.Fix,
                ChoiceQuestion => VType.Record([new("value", VType.Str), new("confidence", VType.Fix)]),
                ScoreQuestion => VType.Record([new("score", VType.Int), new("confidence", VType.Fix)]),
                _ => VType.Bool
            })).Prepend(new KeyValuePair<string, VType>("status", VType.Str)));

    /// <summary>
    /// The type of each `Judgment` decision parameter, taken from the judge whose result is passed at the call sites.
    /// A parameter that receives results from different judges (or values this can't trace) stays untyped, so numeric
    /// uses of its members are refused rather than compared unscaled.
    /// </summary>
    private static Dictionary<(string Decision, string Param), VType> CollectJudgmentParamTypes(OrgSpec spec, Dictionary<string, JudgeDecl> judgeByName)
    {
        var judges = new Dictionary<(string, string), HashSet<string?>>();
        var decByName = spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        foreach (var a in spec.Actors)
            foreach (var h in a.Handlers)
            {
                var flat = StaticAnalyzer.FlattenStmts(h.Body).ToList();
                var judgeOf = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var s in flat)
                    if (s is LetJudgeStmt lj)
                        judgeOf[lj.VarName] = judgeOf.TryGetValue(lj.VarName, out var prev) && prev != lj.JudgeName ? null : lj.JudgeName;
                foreach (var s in flat)
                {
                    if (s is not LetDecideStmt ld || !decByName.TryGetValue(ld.DecisionName, out var dec)) continue;
                    for (int i = 0; i < dec.Params.Count && i < ld.Args.Count; i++)
                    {
                        var pt = OrgFile.UnwrapOptionalType(dec.Params[i].TypeName);
                        if (pt != "Judgment" && !pt.StartsWith("Judgment<", StringComparison.Ordinal)) continue;
                        var key = (dec.Name, dec.Params[i].Name);
                        if (!judges.TryGetValue(key, out var set)) judges[key] = set = [];
                        set.Add(ld.Args[i] is IdentExpr id && judgeOf.TryGetValue(id.Name, out var jn) ? jn : null);
                    }
                }
            }
        var result = new Dictionary<(string, string), VType>();
        foreach (var (key, set) in judges)
            result[key] = set.Count == 1 && set.Single() is { } jn && judgeByName.TryGetValue(jn, out var jd) ? JudgeResultType(jd) : VType.Unknown;
        return result;
    }

    private static VType DecisionResultType(DecisionDecl? d) => d is null
        ? VType.Unknown
        : d.HitPolicy switch
        {
            "utility" => VType.Fix,
            "collect" or "protocol" => VType.Set,
            _ => TypeOfDecl(d.ReturnType)
        };

    private static ExprRenderContext PathCtx(EmitEnv env, TurnInfo t, TurnPath p)
    {
        var types = new Dictionary<string, VType>(t.StateTypes, StringComparer.Ordinal);
        foreach (var (k, v) in p.LocalTypes) types[k] = v;
        return new ExprRenderContext(env.RoleNames, env.EnumValues, StateVar: p.St, StateFields: t.StateFields,
            KeyField: t.Actor.KeyBy?.Name, LocalAliases: p.Aliases, Types: types,
            FloatEnc: env.FloatEnc, DirtyFloatFields: env.DirtyFloatFields.GetValueOrDefault(t.Actor.Name),
            DirtyLocals: p.DirtyLocals, MsgParam: t.ParamName,
            DirtyMsgFields: env.Rounding.MsgFields.GetValueOrDefault(t.Actor.Handlers[t.HandlerIdx].MsgType));
    }

    /// <summary>`correlationCostCents' = ...` for <paramref name="cents"/> plus a symbolic amount, or null when nothing is charged.</summary>
    private static string? CostUpdate(EmitEnv env, long cents, string? symbolic)
    {
        var parts = new List<string>();
        if (cents != 0) parts.Add(cents.ToString(CultureInfo.InvariantCulture));
        if (symbolic is not null and not "0") parts.Add(symbolic);
        if (parts.Count == 0) return null;
        return env.TrackCorr
            ? $"correlationCostCents' = _ao_Add(correlationCostCents, {TurnCorr}, {string.Join(" + ", parts)})"
            : $"correlationCostCents' = correlationCostCents + {string.Join(" + ", parts)}";
    }

    private static string IrrOwed(TurnPath p) =>
        p.IrrBase == "0" ? p.IrrCents.ToString(CultureInfo.InvariantCulture)
        : p.IrrCents == 0 ? p.IrrBase
        : $"{p.IrrBase} + {p.IrrCents.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>A bullet-aligned conjunction of <paramref name="items"/>, each prefixed with <c>/\</c> at <paramref name="indent"/>.</summary>
    private static string Conj(string indent, IEnumerable<string> items) =>
        string.Join("\n", items.Select(i => $"{indent}/\\ {i}"));

    /// <summary>The disjunction of two blocks already rendered at (at least) <paramref name="indent"/> plus four spaces.</summary>
    private static string Disj(string indent, string a, string b) =>
        $"{indent}(\\/ (\n{a}\n{indent}    )\n{indent} \\/ (\n{b}\n{indent}    ))";

    /// <summary>The turn commits: state, outbox and spend (pre-commit tools plus irreversible calls) take effect.</summary>
    private static string RenderCommit(EmitEnv env, TurnInfo t, TurnPath p, string indent)
    {
        var actorVar = $"actor_{t.Actor.Name}";
        var mod = new List<string> { actorVar, "mailboxes", "roleTasks", "escalated" };
        var mailbox = p.Mb;
        bool hasStash = env.AllVars.Contains("stashed");
        if (hasStash)
        {
            var released = $"_ao_SelectStash(stashed, {Quote(t.Actor.Name)}, _ao_key, TRUE)";
            mailbox = env.SnowcatTyped ? $"AddMailboxes({mailbox}, {released})" : $"({mailbox} (+) {released})";
        }
        var items = new List<string>
        {
            $"{actorVar}' = (_ao_key :> {p.St}) @@ {actorVar}",
            $"mailboxes' = {mailbox}",
            $"roleTasks' = {p.Ap}",
            $"escalated' = {p.Es}"
        };
        if (hasStash)
        {
            mod.Add("stashed");
            items.Add($"stashed' = _ao_SelectStash(stashed, {Quote(t.Actor.Name)}, _ao_key, FALSE)");
        }
        if (p.Pc is not null)
        {
            items.Add($"pendingCount' = {p.Pc}");
            mod.Add("pendingCount");
        }
        if (p.Su is not null)
        {
            items.Add($"suspended' = {p.Su}");
            mod.Add("suspended");
        }
        if (CostUpdate(env, p.PreCents + p.IrrCents, p.IrrBase) is { } cost)
        {
            items.Add(cost);
            mod.Add("correlationCostCents");
        }
        return Conj(indent, items) + "\n" + indent + UnchangedClause(env.AllVars, mod);
    }

    /// <summary>A failed `require` ends the turn as GuardBlocked: the outbox is discarded, pre-commit spend stays charged.</summary>
    private static string RenderBlocked(EmitEnv env, TurnInfo t, TurnPath p, string indent, bool stash = false)
    {
        var actorVar = $"actor_{t.Actor.Name}";
        var mod = new List<string> { actorVar, "mailboxes" };
        var items = new List<string> { $"{actorVar}' = EnsureInst_{t.Actor.Name}(_ao_key)", $"mailboxes' = {p.BaseMb}" };
        if (stash)
        {
            mod.Add("stashed");
            items.Add($"stashed' = {AddToMailbox("stashed", t.Channel, ["_ao_msg"], env.SnowcatTyped)}");
        }
        if (p.BasePc is not null)
        {
            items.Add($"pendingCount' = {p.BasePc}" + (stash ? " + 1" : ""));
            mod.Add("pendingCount");
        }
        if (p.Su is not null)
        {
            items.Add($"suspended' = {p.Su}");
            mod.Add("suspended");
        }
        if (CostUpdate(env, p.PreCents, null) is { } cost)
        {
            items.Add(cost);
            mod.Add("correlationCostCents");
        }
        return Conj(indent, items) + "\n" + indent + UnchangedClause(env.AllVars, mod);
    }

    /// <summary>
    /// The turn parks at a pre-commit effect. Nothing is committed: the
    /// record carries the draft writes and set additions <see cref="OrgStepKernel.TurnSession.RebaseState"/> re-applies,
    /// the staged outbox and the irreversible spend it owes. The pre-commit spend so far plus the pending call's is charged now.
    /// </summary>
    private static string RenderSuspend(EmitEnv env, TurnInfo t, IReadOnlyList<ActorStmt> stmts, int index, TurnPath p,
        int pendingCents, IReadOnlyList<string> externArgExprs, IReadOnlyList<string> externArgNames, IReadOnlyList<VType> externArgTypes, string indent)
    {
        var captured = p.Aliases.Keys.Where(k => k != t.ParamName).OrderBy(k => k, StringComparer.Ordinal).ToList();
        var localTypes = p.LocalTypes.RemoveRange(p.LocalTypes.Keys.Where(k => k != t.ParamName && !captured.Contains(k)));
        var extArgTypeMap = externArgNames.Zip(externArgTypes).ToImmutableDictionary(x => x.First, x => x.Second, StringComparer.Ordinal);
        var remaining = stmts.Skip(index + 1).ToList();
        // Equivalent continuations share a yield point, but several copies can be parked there at once.
        var dirtyLocals = p.DirtyLocals.Intersect(captured);
        var existing = env.ResumeSpecs.FirstOrDefault(rs =>
            rs.Turn == t && ReferenceEquals(rs.YieldStmt, stmts[index]) && rs.RemainingStmts.SequenceEqual(remaining, ReferenceEqualityComparer.Instance)
            && rs.CapturedLocals.SequenceEqual(captured) && rs.CapturedExternArgNames.SequenceEqual(externArgNames)
            && rs.LocalTypes.Count == localTypes.Count && rs.LocalTypes.All(kv => localTypes.TryGetValue(kv.Key, out var lt) && lt.Equals(kv.Value))
            && rs.Writes.Count == p.Writes.Count && rs.Writes.All(kv => p.Writes.TryGetValue(kv.Key, out var w) && w.Plain == kv.Value.Plain)
            && rs.DirtyLocals.SetEquals(dirtyLocals));
        int yid = existing?.YieldId ?? env.ResumeSpecs.Count;
        if (existing is null)
            env.ResumeSpecs.Add(new YieldResumeSpec(t, yid, remaining, stmts[index], captured, localTypes, externArgNames, extArgTypeMap, p.Writes, dirtyLocals));

        static string Rec(IEnumerable<(string Name, string Value)> fields)
        {
            var list = fields.ToList();
            return list.Count == 0 ? "[_empty |-> TRUE]" : "[" + string.Join(", ", list.Select(f => $"{SafeId(f.Name)} |-> {f.Value}")) + "]";
        }
        var parts = new List<string>();
        if (!env.SnowcatTyped)
        {
            parts.Add($"actor |-> {Quote(t.Actor.Name)}");
            parts.Add("key |-> _ao_key");
            parts.Add($"hid |-> {t.HandlerIdx}");
            parts.Add($"yid |-> {yid}");
        }
        else
        {
            parts.Add("key |-> _ao_key");
        }
        if (env.TrackCorr) parts.Add($"corr |-> {TurnCorr}");
        // A set of N records leaves at least one free slot in 0..N, even after out-of-order resumes.
        var parked = env.SnowcatTyped ? $"{p.Su}.y{yid}" : p.Su;
        parts.Add($"slot |-> CHOOSE _ao_i \\in 0..Cardinality({parked}) : \\A _ao_other \\in {parked} : _ao_other.slot # _ao_i");
        if (env.AllVars.Contains("stashed")) parts.Add("envelope |-> _ao_msg");
        parts.Add($"payload |-> {p.Aliases[t.ParamName]}");
        parts.Add($"locals |-> {Rec(captured.Select(k => (k, p.Aliases[k])))}");
        parts.Add($"wr |-> {Rec(p.Writes.Where(w => w.Value.Plain).OrderBy(w => w.Key, StringComparer.Ordinal).Select(w => (w.Key, $"{p.St}.{SafeId(w.Key)}")))}");
        parts.Add($"sa |-> {Rec(p.Writes.Where(w => !w.Value.Plain).OrderBy(w => w.Key, StringComparer.Ordinal).Select(w => (w.Key, w.Value.Adds!)))}");
        parts.Add($"irr |-> {IrrOwed(p)}");
        parts.Add($"ob |-> {p.Ob}");
        if (externArgExprs.Count > 0)
            parts.Add($"eargs |-> {Rec(externArgNames.Zip(externArgExprs))}");

        var actorVar = $"actor_{t.Actor.Name}";
        var mod = new List<string> { actorVar, "mailboxes", "suspended" };
        var items = new List<string>
        {
            env.SnowcatTyped
                ? $"suspended' = [{p.Su} EXCEPT !.y{yid} = @ \\cup {{[{string.Join(", ", parts)}]}}]"
                : $"suspended' = {p.Su} \\cup {{[{string.Join(", ", parts)}]}}",
            $"{actorVar}' = EnsureInst_{t.Actor.Name}(_ao_key)",
            $"mailboxes' = {p.BaseMb}"
        };
        if (p.BasePc is not null)
        {
            items.Add($"pendingCount' = {p.BasePc}");
            mod.Add("pendingCount");
        }
        if (CostUpdate(env, p.PreCents + pendingCents, null) is { } cost)
        {
            items.Add(cost);
            mod.Add("correlationCostCents");
        }
        return Conj(indent, items) + "\n" + indent + UnchangedClause(env.AllVars, mod);
    }

    /// <summary>
    /// <paramref name="atomic"/> (the effect resolved within this step, rendered at <paramref name="indent"/> plus six
    /// spaces), or additionally the turn suspending at it when it may yield.
    /// </summary>
    private static string Yieldable(EmitEnv env, TurnInfo t, IReadOnlyList<ActorStmt> stmts, int index, TurnPath p,
        int pendingCents, IReadOnlyList<string> externArgExprs, IReadOnlyList<string> externArgNames, IReadOnlyList<VType> externArgTypes, string atomic, string indent)
    {
        if (!t.CanYield || p.Su is null) return atomic;
        var susp = RenderSuspend(env, t, stmts, index, p, pendingCents, externArgExprs, externArgNames, externArgTypes, indent + "      ");
        return Disj(indent, atomic, susp);
    }

    private static string RenderStmts(EmitEnv env, TurnInfo t, IReadOnlyList<ActorStmt> stmts, int index, TurnPath p, string indent)
    {
        if (index >= stmts.Count) return RenderCommit(env, t, p, indent);
        var ctx = PathCtx(env, t, p);
        string Next(TurnPath np, string ind) => RenderStmts(env, t, stmts, index + 1, np, ind);
        string Fresh(string prefix) => $"{prefix}{env.Next()}";
        TurnPath WithOp(TurnPath np, string op) => np.Ob is null ? np : np with { Ob = $"{np.Ob} \\o <<{op}>>" };
        string yieldInd = t.CanYield && p.Su is not null ? indent + "      " : indent;

        // Cancels the actor's pending ticks of `type` (a schedule that may not fire at all does only this).
        string DropTicksOnly(string type)
        {
            var nextMb = Fresh("_ao_mb");
            if (env.SnowcatTyped)
            {
                var lets = new StringBuilder();
                lets.AppendLine($"{indent}LET {nextMb} == DropTicks({p.Mb}, {Quote(t.Actor.Name)}, _ao_key, {Quote(type)})");
                var np = p with { Mb = nextMb };
                if (p.Ob is not null)
                {
                    var nextOb = Fresh("_ao_ob");
                    lets.AppendLine($"{indent}    {nextOb} == [{p.Ob} EXCEPT !.drops = @ \\cup {{{Quote(type)}}}, !.mb = DropTicks(@, {Quote(t.Actor.Name)}, _ao_key, {Quote(type)})]");
                    np = np with { Ob = nextOb };
                }
                lets.AppendLine($"{indent}IN");
                lets.Append(Next(np, indent + "  "));
                return lets.ToString();
            }
            var drop = $"[op |-> \"drop\", dst |-> {Quote(t.Actor.Name)}, type |-> {Quote(type)}]";
            var npUntyped = WithOp(p with { Mb = nextMb }, drop);
            return $"{indent}LET {nextMb} == DropTicks({p.Mb}, {Quote(t.Actor.Name)}, _ao_key, {Quote(type)}) IN\n{Next(npUntyped, indent + "  ")}";
        }

        // A repeating tick counts against `max_repeat_ticks` from its first firing, so with 0 it never fires.
        switch (stmts[index])
        {
            case ScheduleTimerStmt { EveryDuration: not null } rst when env.MaxRepeatTicks <= 0:
                return DropTicksOnly(OrgStepKernel.TimerMsgType(rst.TimerName));
            case ScheduleReminderStmt { EveryDuration: not null } rsr when env.MaxRepeatTicks <= 0:
                return DropTicksOnly(OrgStepKernel.ReminderMsgType(rsr.ReminderName));
        }

        switch (stmts[index])
        {
            case RequireStmt req:
            {
                var cond = RenderCond(req.Condition, ctx);
                var rest = Next(p, indent + "  ");
                return $"{indent}(\\/ (({cond}) /\\\n{rest})\n{indent} \\/ (~({cond}) /\\\n{RenderBlocked(env, t, p, indent + "   ")}))";
            }

            case StashUntilStmt su:
            {
                var cond = RenderCond(su.Condition, ctx);
                return $"{indent}(\\/ (({cond}) /\\\n{Next(p, indent + "  ")})\n{indent} \\/ (~({cond}) /\\\n{RenderBlocked(env, t, p, indent + "   ", stash: true)}))";
            }

            case AssignStmt a when t.StateFields.Contains(a.TargetField):
            {
                var fid = SafeId(a.TargetField);
                var fieldType = t.StateTypes[a.TargetField];
                var nextSt = Fresh("_ao_st");
                string update;
                FieldWrite write;
                // The kernel adds to a set field; on any other field `+=` stores the value like a plain assignment.
                if (a.SetAdd && fieldType.Kind == VKind.Set)
                {
                    var elem = ToStr(RenderExpr(a.Value, ctx), TypeOf(a.Value, ctx), $"`{a.TargetField} += ...`");
                    update = $"[{p.St} EXCEPT !.{fid} = @ \\cup {{{elem}}}]";
                    var prev = p.Writes.GetValueOrDefault(a.TargetField);
                    write = prev is { Plain: true } ? prev : new FieldWrite(false, prev?.Adds is { } adds ? $"{adds} \\cup {{{elem}}}" : $"{{{elem}}}");
                }
                else
                {
                    update = $"[{p.St} EXCEPT !.{fid} = {RenderAs(a.Value, fieldType, ctx, $"assignment to {t.Actor.Name}.{a.TargetField}")}]";
                    write = new FieldWrite(true, null);
                }
                var np = p with { St = nextSt, Writes = p.Writes.SetItem(a.TargetField, write) };
                return $"{indent}LET {nextSt} == {update} IN\n{Next(np, indent + "  ")}";
            }

            case AssignStmt a:
            {
                // SSA-versioned local so `tmp = tmp + 5` never redefines an operator; track Float rounding provenance.
                var ssa = Fresh($"_ao_l_{SafeId(a.TargetField)}_");
                var rhs = RenderExpr(a.Value, ctx);
                var dirtyLocals = MayHaveFloatRounding(a.Value, ctx)
                    ? p.DirtyLocals.Add(a.TargetField)
                    : p.DirtyLocals.Remove(a.TargetField);
                var np = p with
                {
                    Aliases = p.Aliases.SetItem(a.TargetField, ssa),
                    LocalTypes = p.LocalTypes.SetItem(a.TargetField, TypeOf(a.Value, ctx)),
                    DirtyLocals = dirtyLocals
                };
                return $"{indent}LET {ssa} == {rhs} IN\n{Next(np, indent + "  ")}";
            }

            case LetJudgeStmt lj:
            {
                var ssa = Fresh($"_ao_l_{SafeId(lj.VarName)}_");
                var np = p with { Aliases = p.Aliases.SetItem(lj.VarName, ssa), LocalTypes = p.LocalTypes.SetItem(lj.VarName, JudgeResultType(env.JudgeByName.GetValueOrDefault(lj.JudgeName))) };
                var atomic = $"{yieldInd}\\E {ssa} \\in Judge_{IdPart(lj.JudgeName)}_Cells :\n{Next(np, yieldInd + "  ")}";
                return Yieldable(env, t, stmts, index, p, 0, [], [], [], atomic, indent);
            }

            case LetDecideStmt ld:
            {
                var ssa = Fresh($"_ao_l_{SafeId(ld.VarName)}_");
                var dec = env.DecisionByName.GetValueOrDefault(ld.DecisionName);
                var np = p with
                {
                    Aliases = p.Aliases.SetItem(ld.VarName, ssa),
                    LocalTypes = p.LocalTypes.SetItem(ld.VarName, DecisionResultType(dec)),
                    DirtyLocals = env.Rounding.DecisionResults.Contains(ld.DecisionName) ? p.DirtyLocals.Add(ld.VarName) : p.DirtyLocals.Remove(ld.VarName)
                };
                var argsList = ld.Args.Select((arg, i) => dec is not null && i < dec.Params.Count
                    ? RenderAs(arg, TypeOfDecl(dec.Params[i].TypeName), ctx, $"argument {dec.Params[i].Name} of decision {dec.Name}")
                    : RenderExpr(arg, ctx)).ToList();
                string? UniqueGuard(List<string> callArgs)
                {
                    if (dec is null) return null;
                    if (dec.HitPolicy == "unique")
                        return $"DecisionMatches_{IdPart(dec.Name)}({string.Join(", ", callArgs)}) = 1";
                    if (dec.HitPolicy == "protocol" && dec.Protocol?.ApproversDecisionName is { } innerName
                        && env.DecisionByName.TryGetValue(innerName, out var inner) && inner.HitPolicy == "unique")
                    {
                        var innerArgs = inner.Params.Select(ip =>
                        {
                            int idx = -1;
                            for (int pi = 0; pi < dec.Params.Count; pi++)
                                if (dec.Params[pi].Name == ip.Name) { idx = pi; break; }
                            return idx >= 0 && idx < callArgs.Count ? callArgs[idx] : NullValue;
                        });
                        return $"DecisionMatches_{IdPart(inner.Name)}({string.Join(", ", innerArgs)}) = 1";
                    }
                    return null;
                }
                if (UniqueGuard(argsList) is { } guard)
                    return $"{indent}IF {guard} THEN\n{indent}  LET {ssa} == Decision_{IdPart(ld.DecisionName)}({string.Join(", ", argsList)}) IN\n{Next(np, indent + "    ")}\n{indent}ELSE\n{RenderContractViolation(env, "EVAL_ERROR", indent + "  ")}";
                return $"{indent}LET {ssa} == Decision_{IdPart(ld.DecisionName)}({string.Join(", ", argsList)}) IN\n{Next(np, indent + "  ")}";
            }

            case LetExternStmt le:
            {
                var extDecl = env.ExternByName.GetValueOrDefault(le.ExternName);
                var retType = extDecl?.ReturnType ?? "Str";
                var ssa = Fresh($"_ao_l_{SafeId(le.VarName)}_");
                var np = p with { Aliases = p.Aliases.SetItem(le.VarName, ssa), LocalTypes = p.LocalTypes.SetItem(le.VarName, TypeOfDecl(retType)) };
                var argParamNames = extDecl is not null
                    ? extDecl.Params.Take(le.Args.Count).Select(prm => prm.Name).ToList()
                    : le.Args.Select((_, i) => $"arg{i}").ToList();
                var argTypes = le.Args.Select((arg, i) => extDecl is not null && i < extDecl.Params.Count
                    ? TypeOfDecl(extDecl.Params[i].TypeName)
                    : TypeOf(arg, ctx)).ToList();
                var renderedArgs = le.Args.Select((arg, i) => extDecl is not null && i < extDecl.Params.Count
                    ? RenderAs(arg, TypeOfDecl(extDecl.Params[i].TypeName), ctx, $"argument {extDecl.Params[i].Name} of extern {extDecl.Name}")
                    : RenderExpr(arg, ctx)).ToList();
                var args = argParamNames.Zip(renderedArgs).ToDictionary(x => x.First, x => x.Second, StringComparer.Ordinal);
                var atomic = RenderExternResult(env, extDecl, le.ExternName, ssa, args, ind => Next(np, ind), yieldInd);
                return Yieldable(env, t, stmts, index, p, 0, renderedArgs, argParamNames, argTypes, atomic, indent);
            }

            case LetCallStmt lc:
            {
                var toolDecl = env.ToolByName.GetValueOrDefault(lc.ToolName);
                int callCents = ToCents(toolDecl?.CostUsd ?? 0.0, $"cost_usd of tool {lc.ToolName}");
                // The kernel stages an irreversible call in the outbox (charged on commit only); every other call is a
                // pre-commit effect the turn may suspend at, charged whenever the turn ends.
                if (toolDecl?.Effect == EffectKind.ExternalIrreversible)
                {
                    var irrPath = p with { IrrCents = p.IrrCents + callCents };
                    if (lc.VarName is null) return Next(irrPath, indent);
                    var retTypeIrr = toolDecl.OpDecls.FirstOrDefault(o => o.Name == lc.OpName)?.ReturnType ?? "Str";
                    var domIrr = DomainForToolReturn(lc.ToolName, lc.OpName, retTypeIrr, env);
                    var ssaIrr = Fresh($"_ao_l_{SafeId(lc.VarName)}_");
                    var npIrr = irrPath with { Aliases = irrPath.Aliases.SetItem(lc.VarName, ssaIrr), LocalTypes = irrPath.LocalTypes.SetItem(lc.VarName, TypeOfDecl(retTypeIrr)) };
                    return $"{indent}\\E {ssaIrr} \\in {{{string.Join(", ", domIrr)}}} :\n{Next(npIrr, indent + "  ")}";
                }
                var spent = p with { PreCents = p.PreCents + callCents };
                if (lc.VarName is null)
                {
                    var restNoVar = Next(spent, yieldInd);
                    return Yieldable(env, t, stmts, index, p, callCents, [], [], [], restNoVar, indent);
                }
                var retType = toolDecl?.OpDecls.FirstOrDefault(o => o.Name == lc.OpName)?.ReturnType ?? "Str";
                var dom = DomainForToolReturn(lc.ToolName, lc.OpName, retType, env);
                var ssa = Fresh($"_ao_l_{SafeId(lc.VarName)}_");
                var np = spent with { Aliases = spent.Aliases.SetItem(lc.VarName, ssa), LocalTypes = spent.LocalTypes.SetItem(lc.VarName, TypeOfDecl(retType)) };
                var atomic = $"{yieldInd}\\E {ssa} \\in {{{string.Join(", ", dom)}}} :\n{Next(np, yieldInd + "  ")}";
                return Yieldable(env, t, stmts, index, p, callCents, [], [], [], atomic, indent);
            }

            case EmitStmt em:
            {
                var internalTargets = em.Targets.Where(tg => tg != "External").ToList();
                if (internalTargets.Count == 0) return Next(p, indent);

                var mdecl = env.MsgByName[em.MsgType];
                var argExprs = new Dictionary<string, string>(StringComparer.Ordinal);
                var payloadParts = new List<string>();
                for (int fi = 0; fi < mdecl.Fields.Count; fi++)
                {
                    var f = mdecl.Fields[fi];
                    string valExpr = NullValue;
                    if (fi < em.Args.Count)
                    {
                        valExpr = RenderAs(em.Args[fi], TypeOfDecl(f.TypeName), ctx, $"field {f.Name} of {em.MsgType}");
                        argExprs[f.Name] = valExpr;
                    }
                    payloadParts.Add($"{PayloadId(f.Name, f.TypeName)} |-> {valExpr}");
                }
                var pStr = payloadParts.Count == 0 ? "[_empty |-> TRUE]" : "[" + string.Join(", ", payloadParts) + "]";
                var addedMsgs = internalTargets.Select(tgt =>
                {
                    var kExpr = env.ActorByName.TryGetValue(tgt, out var tgtActor) ? RuntimeKeyExpr(tgtActor, mdecl, argExprs) : "_ao_key";
                    return MsgEnvelope(Quote(t.Actor.Name), Quote(tgt), Quote(em.MsgType), kExpr, pStr, env.SnowcatTyped, env.TrackCorr ? TurnCorr : null);
                }).ToList();
                var bag = Fresh("_ao_bg");
                var nextMb = Fresh("_ao_mb");
                if (env.SnowcatTyped)
                {
                    var chField = MsgChannelField(em.MsgType);
                    var nextPc = Fresh("_ao_pc");
                    var lets = new StringBuilder();
                    lets.AppendLine($"{indent}LET {bag} == {TypedBagOf(addedMsgs)}");
                    lets.AppendLine($"{indent}    {nextMb} == [{p.Mb} EXCEPT !.{chField} = _ao_BagAdd(@, {bag})]");
                    lets.AppendLine($"{indent}    {nextPc} == {p.Pc} + {internalTargets.Count}");
                    var np = p with { Mb = nextMb, Pc = nextPc };
                    if (p.Ob is not null)
                    {
                        var nextOb = Fresh("_ao_ob");
                        lets.AppendLine($"{indent}    {nextOb} == [{p.Ob} EXCEPT !.mb.{chField} = _ao_BagAdd(@, {bag}), !.pc = @ + {internalTargets.Count}]");
                        np = np with { Ob = nextOb };
                    }
                    lets.AppendLine($"{indent}IN");
                    lets.Append(Next(np, indent + "  "));
                    return lets.ToString();
                }
                else
                {
                    var np = WithOp(p with { Mb = nextMb }, $"[op |-> \"add\", bag |-> {bag}]");
                    return $"{indent}LET {bag} == {BagOf(addedMsgs)}\n{indent}    {nextMb} == {p.Mb} (+) {bag} IN\n{Next(np, indent + "  ")}";
                }
            }

            case AssignRoleTaskStmt rt:
            {
                // The kernel assigns one role_task per role: a set of roles, or a single role value.
                var rolesType = TypeOf(rt.RolesExpr, ctx);
                var rolesTla = RenderExpr(rt.RolesExpr, ctx);
                if (rolesType.Kind is not (VKind.Set or VKind.Unknown)) rolesTla = $"{{{ToStr(rolesTla, rolesType, "assign roles")}}}";
                var hashTla = rt.PayloadHashExpr is null
                    ? "\"\""
                    : ToStr(RenderExpr(rt.PayloadHashExpr, ctx), TypeOf(rt.PayloadHashExpr, ctx), "assign on_hash");
                var reqs = Fresh("_ao_rq");
                var roleVar = Fresh("_ao_r");
                var nextAp = Fresh("_ao_ap");
                if (env.SnowcatTyped)
                {
                    var reqBag = Fresh("_ao_rqb");
                    var lets = new StringBuilder();
                    lets.AppendLine($"{indent}LET {reqs} == {{[actor |-> {Quote(t.Actor.Name)}, key |-> _ao_key, role |-> {roleVar}, task |-> {Quote(rt.TaskName)}, hash |-> {hashTla}{(env.TrackCorr ? $", corr |-> {TurnCorr}" : "")}] : {roleVar} \\in {rolesTla}}}");
                    lets.AppendLine($"{indent}    {reqBag} == [_ao_e \\in {reqs} |-> 1]");
                    lets.AppendLine($"{indent}    {nextAp} == _ao_BagAdd({p.Ap}, {reqBag})");
                    var np = p with { Ap = nextAp };
                    if (p.Ob is not null)
                    {
                        var nextOb = Fresh("_ao_ob");
                        lets.AppendLine($"{indent}    {nextOb} == [{p.Ob} EXCEPT !.ap = _ao_BagAdd(@, {reqBag})]");
                        np = np with { Ob = nextOb };
                    }
                    lets.AppendLine($"{indent}IN");
                    lets.Append(Next(np, indent + "  "));
                    return lets.ToString();
                }
                var npUntyped = WithOp(p with { Ap = nextAp }, $"[op |-> \"appr\", set |-> {reqs}]");
                return $"{indent}LET {reqs} == {{[actor |-> {Quote(t.Actor.Name)}, key |-> _ao_key, role |-> {roleVar}, task |-> {Quote(rt.TaskName)}, hash |-> {hashTla}{(env.TrackCorr ? $", corr |-> {TurnCorr}" : "")}] : {roleVar} \\in {rolesTla}}}\n{indent}    {nextAp} == {p.Ap} (+) SetToBag({reqs}) IN\n{Next(npUntyped, indent + "  ")}";
            }

            case EscalateStmt:
            {
                var nextEs = Fresh("_ao_es");
                if (env.SnowcatTyped)
                {
                    var lets = new StringBuilder();
                    lets.AppendLine($"{indent}LET {nextEs} == {p.Es} \\cup {{_ao_key}}");
                    var np = p with { Es = nextEs };
                    if (p.Ob is not null)
                    {
                        var nextOb = Fresh("_ao_ob");
                        lets.AppendLine($"{indent}    {nextOb} == [{p.Ob} EXCEPT !.esc = TRUE]");
                        np = np with { Ob = nextOb };
                    }
                    lets.AppendLine($"{indent}IN");
                    lets.Append(Next(np, indent + "  "));
                    return lets.ToString();
                }
                var npUntyped = WithOp(p with { Es = nextEs }, "[op |-> \"esc\"]");
                return $"{indent}LET {nextEs} == {p.Es} \\cup {{_ao_key}} IN\n{Next(npUntyped, indent + "  ")}";
            }

            case ScheduleTimerStmt st:
            {
                var type = OrgStepKernel.TimerMsgType(st.TimerName);
                var tick = TickMsg(OrgStepKernel.TimerSender, t.Actor.Name, type, st.EveryDuration is not null, env.SnowcatTyped, env.TrackCorr);
                var stripped = $"DropTicks({p.Mb}, {Quote(t.Actor.Name)}, _ao_key, {Quote(type)})";
                var fireMb = Fresh("_ao_mb");
                var lostMb = Fresh("_ao_mb");
                var ind = indent + "      ";
                if (env.SnowcatTyped)
                {
                    var fireSb = new StringBuilder();
                    fireSb.AppendLine($"{ind}LET {fireMb} == {AddToMailbox(stripped, TickChannelField, [tick], snowcatTyped: true)}");
                    var fireNp = p with { Mb = fireMb };
                    if (p.Ob is not null)
                    {
                        var fireOb = Fresh("_ao_ob");
                        fireSb.AppendLine($"{ind}    {fireOb} == [{p.Ob} EXCEPT !.drops = @ \\cup {{{Quote(type)}}}, !.mb = [DropTicks(@, {Quote(t.Actor.Name)}, _ao_key, {Quote(type)}) EXCEPT !.{TickChannelField} = _ao_BagAdd(@, _ao_BagSingle({tick}))]]");
                        fireNp = fireNp with { Ob = fireOb };
                    }
                    fireSb.AppendLine($"{ind}IN");
                    fireSb.Append(Next(fireNp, ind + "  "));

                    var lostSb = new StringBuilder();
                    lostSb.AppendLine($"{ind}LET {lostMb} == {stripped}");
                    var lostNp = p with { Mb = lostMb };
                    if (p.Ob is not null)
                    {
                        var lostOb = Fresh("_ao_ob");
                        lostSb.AppendLine($"{ind}    {lostOb} == [{p.Ob} EXCEPT !.drops = @ \\cup {{{Quote(type)}}}, !.mb = DropTicks(@, {Quote(t.Actor.Name)}, _ao_key, {Quote(type)})]");
                        lostNp = lostNp with { Ob = lostOb };
                    }
                    lostSb.AppendLine($"{ind}IN");
                    lostSb.Append(Next(lostNp, ind + "  "));
                    return Disj(indent, fireSb.ToString(), lostSb.ToString());
                }
                var drop = $"[op |-> \"drop\", dst |-> {Quote(t.Actor.Name)}, type |-> {Quote(type)}]";
                var addOp = $"[op |-> \"add\", bag |-> {BagOf([tick])}]";
                var fire = $"{ind}LET {fireMb} == {AddToBag(stripped, [tick])} IN\n{Next(WithOp(WithOp(p with { Mb = fireMb }, drop), addOp), ind + "  ")}";
                var lost = $"{ind}LET {lostMb} == {stripped} IN\n{Next(WithOp(p with { Mb = lostMb }, drop), ind + "  ")}";
                // The ephemeral timer either stays scheduled or is lost (crash/deactivation) right away.
                return Disj(indent, fire, lost);
            }

            case ScheduleReminderStmt sr:
            {
                var type = OrgStepKernel.ReminderMsgType(sr.ReminderName);
                var tick = TickMsg(OrgStepKernel.ReminderSender, t.Actor.Name, type, sr.EveryDuration is not null, env.SnowcatTyped, env.TrackCorr);
                var nextMb = Fresh("_ao_mb");
                if (env.SnowcatTyped)
                {
                    var lets = new StringBuilder();
                    lets.AppendLine($"{indent}LET {nextMb} == {AddToMailbox($"DropTicks({p.Mb}, {Quote(t.Actor.Name)}, _ao_key, {Quote(type)})", TickChannelField, [tick], snowcatTyped: true)}");
                    var np = p with { Mb = nextMb };
                    if (p.Ob is not null)
                    {
                        var nextOb = Fresh("_ao_ob");
                        lets.AppendLine($"{indent}    {nextOb} == [{p.Ob} EXCEPT !.drops = @ \\cup {{{Quote(type)}}}, !.mb = [DropTicks(@, {Quote(t.Actor.Name)}, _ao_key, {Quote(type)}) EXCEPT !.{TickChannelField} = _ao_BagAdd(@, _ao_BagSingle({tick}))]]");
                        np = np with { Ob = nextOb };
                    }
                    lets.AppendLine($"{indent}IN");
                    lets.Append(Next(np, indent + "  "));
                    return lets.ToString();
                }
                var drop = $"[op |-> \"drop\", dst |-> {Quote(t.Actor.Name)}, type |-> {Quote(type)}]";
                var addOp = $"[op |-> \"add\", bag |-> {BagOf([tick])}]";
                var npUntyped = WithOp(WithOp(p with { Mb = nextMb }, drop), addOp);
                return $"{indent}LET {nextMb} == {AddToBag($"DropTicks({p.Mb}, {Quote(t.Actor.Name)}, _ao_key, {Quote(type)})", [tick])} IN\n{Next(npUntyped, indent + "  ")}";
            }

            case CancelTimerStmt or CancelReminderStmt:
            {
                var type = stmts[index] is CancelTimerStmt ct ? OrgStepKernel.TimerMsgType(ct.TimerName) : OrgStepKernel.ReminderMsgType(((CancelReminderStmt)stmts[index]).ReminderName);
                return DropTicksOnly(type);
            }

            case IfStmt ifs:
            {
                var tail = stmts.Skip(index + 1).ToList();
                var condTla = RenderCond(ifs.Condition, ctx);
                var thenTla = RenderStmts(env, t, ifs.ThenBranch.Concat(tail).ToList(), 0, p, indent + "  ");
                var elseTla = RenderStmts(env, t, ifs.ElseBranch.Concat(tail).ToList(), 0, p, indent + "  ");
                return $"{indent}IF {condTla} THEN\n{thenTla}\n{indent}ELSE\n{elseTla}";
            }

            default:
                return Next(p, indent);
        }
    }

    private static string TickMsg(string sender, string actorName, string type, bool repeating, bool snowcatTyped, bool trackCorr) =>
        MsgEnvelope(Quote(sender), Quote(actorName), Quote(type), "_ao_key", $"[tick |-> 1, rep |-> {(repeating ? "TRUE" : "FALSE")}]", snowcatTyped, trackCorr ? TurnCorr : null);

    private static string RenderEnsures(EmitEnv env, ExternFnDecl extDecl, string resultExpr, IReadOnlyDictionary<string, string> argExprs) =>
        RenderExpr(extDecl.Ensures!, EnsuresCtx(env, extDecl, resultExpr, argExprs));

    private static ExprRenderContext EnsuresCtx(EmitEnv env, ExternFnDecl extDecl, string resultExpr, IReadOnlyDictionary<string, string> argExprs)
    {
        var aliases = new Dictionary<string, string>(argExprs, StringComparer.Ordinal) { ["result"] = resultExpr };
        var types = extDecl.Params.ToDictionary(prm => prm.Name, prm => TypeOfDecl(prm.TypeName), StringComparer.Ordinal);
        types["result"] = TypeOfDecl(extDecl.ReturnType);
        return new ExprRenderContext(env.RoleNames, env.EnumValues, LocalAliases: aliases, Types: types, FloatEnc: env.FloatEnc, SkipRoundingGuard: true);
    }

    /// <summary>
    /// The extern's result bound to <paramref name="alias"/>, ranging over the BFS checker's candidates
    /// (<see cref="ExternCandidates"/>) that satisfy `ensures`. When none does, the step fails closed with
    /// ENSURES_UNSATISFIED, like the checker, instead of silently dropping the rest of the turn.
    /// </summary>
    private static string RenderExternResult(EmitEnv env, ExternFnDecl? extDecl, string fnName, string alias,
        IReadOnlyDictionary<string, string> args, Func<string, string> rest, string indent)
    {
        var cands = ExternCandidates(env, extDecl, fnName, args);
        if (extDecl?.Ensures is null)
            return $"{indent}\\E {alias} \\in {cands} :\n{rest(indent + "    ")}";
        var set = $"_ao_xc{env.Next()}";
        var witness = $"_ao_xw{env.Next()}";
        return $"{indent}LET {set} == {cands} IN\n" +
               $"{indent}IF \\E {witness} \\in {set} : {RenderEnsures(env, extDecl, witness, args)} THEN\n" +
               $"{indent}  \\E {alias} \\in {set} :\n" +
               $"{indent}    (({RenderEnsures(env, extDecl, alias, args)}) /\\\n{rest(indent + "      ")})\n" +
               $"{indent}ELSE\n{RenderContractViolation(env, "ENSURES_UNSATISFIED", indent + "  ")}";
    }

    /// <summary>A step into the failure state the always-checked <c>Inv_ContractViolation</c> rejects.</summary>
    private static string RenderContractViolation(EmitEnv env, string code, string indent) =>
        $"{indent}/\\ {ContractViolationVar}' = {Quote(code)}\n{indent}{UnchangedClause(env.AllVars, [ContractViolationVar])}";

    private const string ContractViolationVar = "contractViolation";

    /// <summary>Whether the module tracks <see cref="ContractViolationVar"/> (extern `ensures` or `table(unique)` can fail closed).</summary>
    private static bool TracksContractViolations(OrgSpec spec) =>
        spec.ExternFunctions.Any(e => e.Ensures is not null)
        || spec.Decisions.Any(d => d.HitPolicy == "unique");

    /// <summary>
    /// The TLA+ set of results the BFS checker tries for an extern (OrgModelChecker.ExternReturnCandidates): its domain
    /// plus, unless `bounds` lists its results, the results next to each point where an `ensures` comparison of `result`
    /// flips for the actual arguments (Int: the integers around it; Float: ±0.01; Str: the point itself).
    /// </summary>
    private static string ExternCandidates(EmitEnv env, ExternFnDecl? extDecl, string fnName, IReadOnlyDictionary<string, string> args)
    {
        var retType = extDecl?.ReturnType ?? "Str";
        var enc = env.FloatEnc;
        var sets = new List<string> { "{" + string.Join(", ", DomainForExternReturn(extDecl, fnName, retType, env)) + "}" };
        if (extDecl?.Ensures is null || (env.Verify.Bounds.TryGetValue(extDecl.Name, out var pinned) && pinned.Count > 0))
            return sets[0];
        var ctx = EnsuresCtx(env, extDecl, "_ao_unused_result", args);
        foreach (var (v, type) in EnsuresBoundaries(extDecl.Ensures, ctx))
        {
            switch (TypeOfDecl(retType).Kind)
            {
                case VKind.Int when enc.ScaleOf(type) is 1:
                    sets.Add($"{{{v} - 1, {v}, {v} + 1}}");
                    break;
                case VKind.Int when enc.ScaleOf(type) is long s:
                    if (type.Kind == VKind.Fix && enc.UsePairs)
                    {
                        if (FloatEncoding.PairRadix % s == 0)
                        {
                            long q = FloatEncoding.PairRadix / s;
                            var fl = $"((({v})[1] * {q}) + (({v})[2] \\div {s}))";
                            var ce = $"(IF (({v})[2] % {s}) = 0 THEN {fl} ELSE {fl} + 1)";
                            sets.Add($"({fl} - 1)..({ce} + 1)");
                        }
                        else
                        {
                            long m = s / FloatEncoding.PairRadix;
                            var fl = $"(({v})[1] \\div {m})";
                            var ce = $"(IF ((({v})[1] % {m}) = 0 /\\ (({v})[2] = 0)) THEN {fl} ELSE {fl} + 1)";
                            sets.Add($"({fl} - 1)..({ce} + 1)");
                        }
                    }
                    else
                    {
                        sets.Add($"(({v}) \\div {s} - 1)..(-((-({v})) \\div {s}) + 1)");
                    }
                    break;
                case VKind.Fix when enc.ScaleOf(type) is long s:
                {
                    if (enc.Scale % CentsScale != 0 || enc.Scale % s != 0)
                        throw new TlaEmitException($"the `ensures` of extern '{extDecl.Name}' compares its Float result with a {type} value, which the TLA+ backend cannot represent exactly.");
                    var x = RescaleRendered(v, type, enc.Scale, enc);
                    var step = enc.FormatScaled(enc.Scale / 100, "extern ensures step");
                    sets.Add($"{{{enc.Sub(x, step)}, {x}, {enc.Add(x, step)}}}");
                    break;
                }
                case VKind.Str when type.Kind == VKind.Str:
                    sets.Add($"{{{v}}}");
                    break;
            }
        }
        return "(" + string.Join(" \\cup ", sets) + ")";
    }

    /// <summary>For each comparison in <paramref name="ensures"/> with `result` on one side, the `result` value where it flips.</summary>
    private static IEnumerable<(string Value, VType Type)> EnsuresBoundaries(Expr ensures, ExprRenderContext ctx)
    {
        var enc = ctx.FloatEnc;
        static bool MentionsResult(Expr e) => e switch
        {
            IdentExpr id => id.Name == "result",
            MemberExpr m => MentionsResult(m.Target),
            UnaryExpr u => MentionsResult(u.Operand),
            BinaryExpr b => MentionsResult(b.Left) || MentionsResult(b.Right),
            CallExpr c => c.Args.Any(MentionsResult),
            SetLiteralExpr s => s.Elements.Any(MentionsResult),
            _ => false
        };

        string Neg(string value, VType type) => type.Kind == VKind.Fix && enc.UsePairs ? enc.Neg(value) : $"(-({value}))";

        // Values of `result` at which `side` (an affine/abs expression of it) equals `value`.
        IEnumerable<(string, VType)> Invert(Expr side, string value, VType type)
        {
            switch (side)
            {
                case IdentExpr { Name: "result" }:
                    yield return (value, type);
                    yield break;
                case UnaryExpr { Op: "-" } u when enc.ScaleOf(type) is not null:
                    foreach (var v in Invert(u.Operand, Neg(value, type), type)) yield return v;
                    yield break;
                case CallExpr { FuncName: "abs", Args.Count: 1 } c when enc.ScaleOf(type) is not null:
                    foreach (var v in Invert(c.Args[0], value, type)) yield return v;
                    foreach (var v in Invert(c.Args[0], Neg(value, type), type)) yield return v;
                    yield break;
                case BinaryExpr { Op: "+" or "-" } b when enc.ScaleOf(type) is long vs:
                {
                    bool left = MentionsResult(b.Left);
                    if (left == MentionsResult(b.Right)) yield break;
                    var other = left ? b.Right : b.Left;
                    var otherType = TypeOf(other, ctx);
                    if (enc.ScaleOf(otherType) is not long os) yield break;
                    var joined = Join(type, otherType, enc);
                    if (joined.Kind == VKind.Fix && enc.UsePairs)
                    {
                        var x = RescaleRendered(value, type, enc.Scale, enc);
                        var k = Rescale(other, otherType, enc.Scale, ctx);
                        var inner = b.Op == "+" ? enc.Sub(x, k) : left ? enc.Add(x, k) : enc.Sub(k, x);
                        foreach (var v in Invert(left ? b.Left : b.Right, inner, VType.Fix)) yield return v;
                        yield break;
                    }
                    long s = Lcm(vs, os);
                    var x2 = vs == s ? value : $"(({value}) * {s / vs})";
                    var k2 = Rescale(other, otherType, s, ctx);
                    var inner2 = b.Op == "+" ? $"({x2} - {k2})" : left ? $"({x2} + {k2})" : $"({k2} - {x2})";
                    foreach (var v in Invert(left ? b.Left : b.Right, inner2, joined)) yield return v;
                    yield break;
                }
            }
        }

        switch (ensures)
        {
            case BinaryExpr b when b.Op is "<" or "<=" or ">" or ">=" or "==" or "!=":
            {
                bool left = MentionsResult(b.Left);
                if (left == MentionsResult(b.Right)) yield break;
                var other = left ? b.Right : b.Left;
                foreach (var v in Invert(left ? b.Left : b.Right, RenderExpr(other, ctx), TypeOf(other, ctx))) yield return v;
                break;
            }
            case BinaryExpr b:
                foreach (var v in EnsuresBoundaries(b.Left, ctx)) yield return v;
                foreach (var v in EnsuresBoundaries(b.Right, ctx)) yield return v;
                break;
            case UnaryExpr u:
                foreach (var v in EnsuresBoundaries(u.Operand, ctx)) yield return v;
                break;
        }
    }

    /// <summary>The rest of a suspended turn once its pending effect resolves (the result is chosen in this step).</summary>
    private static string RenderResumeBody(EmitEnv env, YieldResumeSpec rs, TurnPath path, string indent)
    {
        var t = rs.Turn;
        var stmts = rs.RemainingStmts;
        TurnPath Bind(string var, VType type, out string alias)
        {
            alias = $"_ao_l_{SafeId(var)}_{env.Next()}";
            return path with { Aliases = path.Aliases.SetItem(var, alias), LocalTypes = path.LocalTypes.SetItem(var, type) };
        }

        switch (rs.YieldStmt)
        {
            case LetCallStmt { VarName: null }:
                return RenderStmts(env, t, stmts, 0, path, indent);
            case LetCallStmt lc:
            {
                var retType = env.ToolByName.GetValueOrDefault(lc.ToolName)?.OpDecls.FirstOrDefault(o => o.Name == lc.OpName)?.ReturnType ?? "Str";
                var dom = DomainForToolReturn(lc.ToolName, lc.OpName, retType, env);
                var np = Bind(lc.VarName!, TypeOfDecl(retType), out var alias);
                return $"{indent}\\E {alias} \\in {{{string.Join(", ", dom)}}} :\n{RenderStmts(env, t, stmts, 0, np, indent + "  ")}";
            }
            case LetExternStmt le:
            {
                var extDecl = env.ExternByName.GetValueOrDefault(le.ExternName);
                var np = Bind(le.VarName, TypeOfDecl(extDecl?.ReturnType ?? "Str"), out var alias);
                var args = rs.CapturedExternArgNames.ToDictionary(n => n, n => $"_ao_s.eargs.{SafeId(n)}", StringComparer.Ordinal);
                return RenderExternResult(env, extDecl, le.ExternName, alias, args, ind => RenderStmts(env, t, stmts, 0, np, ind), indent);
            }
            case LetJudgeStmt lj:
            {
                var np = Bind(lj.VarName, JudgeResultType(env.JudgeByName.GetValueOrDefault(lj.JudgeName)), out var alias);
                return $"{indent}\\E {alias} \\in Judge_{IdPart(lj.JudgeName)}_Cells :\n{RenderStmts(env, t, stmts, 0, np, indent + "  ")}";
            }
            default:
                return $"{indent}FALSE";
        }
    }

    /// <summary>A decision's tunables in the order <see cref="ExprEvaluator.EvaluateDecision"/> numbers them.</summary>
    private static List<TunableExpr> CollectDecisionTunables(DecisionDecl dec)
    {
        var exprs = new List<Expr>();
        foreach (var r in dec.Rows) { exprs.Add(r.Condition); exprs.Add(r.Result); }
        if (dec.Utility is not null)
        {
            exprs.AddRange(dec.Utility.HardConstraints);
            exprs.AddRange(dec.Utility.Terms.Select(t => t.ValueExpr));
        }
        return exprs.SelectMany(ExprEvaluator.TunablesInEvaluationOrder).ToList();
    }

    /// <summary>Decision body matching <see cref="ExprEvaluator.EvaluateDecision"/> for every hit policy.</summary>
    private static string RenderDecisionBody(
        DecisionDecl d,
        ExprRenderContext ctx,
        Dictionary<string, DecisionDecl> decisionByName)
    {
        if (d.HitPolicy == "utility" && d.Utility is not null)
            return RenderUtility(d, ctx);
        if (d.HitPolicy == "collect")
        {
            if (d.Rows.Count == 0) return "{}";
            return string.Join(" \\cup ", d.Rows.Select(r =>
            {
                var cond = RenderCond(r.Condition, ctx);
                var resType = TypeOf(r.Result, ctx);
                var res = RenderExpr(r.Result, ctx);
                var asSet = resType.Kind == VKind.Set ? res : $"{{{ToStr(res, resType, $"result of decision {d.Name}")}}}";
                return $"(IF {cond} THEN {asSet} ELSE {{}})";
            }));
        }
        if (d.HitPolicy == "protocol" && d.Protocol is not null)
        {
            if (d.Protocol.ApproversDecisionName is { } innerName && decisionByName.TryGetValue(innerName, out var inner))
            {
                var args = inner.Params.Select(p => d.Params.Any(op => op.Name == p.Name) ? SafeId(p.Name) : NullValue);
                return $"Decision_{IdPart(inner.Name)}({string.Join(", ", args)})";
            }
            return "{" + string.Join(", ", d.Protocol.StaticApprovers.Select(Quote)) + "}";
        }
        return d.Rows.Count == 0 ? NullValue : RenderDecisionRows(d, 0, ctx);
    }

    /// <summary>Number of rows matching in a `table(unique)` decision (must be exactly 1, else EVAL_ERROR).</summary>
    private static string RenderDecisionMatchCount(DecisionDecl d, ExprRenderContext ctx)
    {
        if (d.Rows.Count == 0) return "0";
        var terms = new List<string>(d.Rows.Count);
        foreach (var row in d.Rows)
        {
            var cond = RenderCond(row.Condition, ctx);
            // Match ExprEvaluator.EvaluateDecision's tunable numbering: skip tunables in row.Result.
            if (ctx.NextTunableParam is not null)
                foreach (var _ in ExprEvaluator.TunablesInEvaluationOrder(row.Result))
                    ctx.NextTunableParam();
            terms.Add($"(IF {cond} THEN 1 ELSE 0)");
        }
        return string.Join(" + ", terms);
    }

    private static string RenderDecisionRows(DecisionDecl d, int idx, ExprRenderContext ctx)
    {
        if (idx >= d.Rows.Count) return NullValue;
        var row = d.Rows[idx];
        // Conditions before results: tunable parameters are numbered in evaluation order.
        var cond = row.Condition is LiteralExpr { Value: true } && idx == d.Rows.Count - 1 ? null : RenderCond(row.Condition, ctx);
        var res = RenderAs(row.Result, TypeOfDecl(d.ReturnType), ctx, $"result of decision {d.Name}");
        if (cond is null) return res;
        return $"IF {cond} THEN {res} ELSE {RenderDecisionRows(d, idx + 1, ctx)}";
    }

    /// <summary>
    /// A `utility` decision's score at <see cref="FloatEncoding.Scale"/>, as <see cref="ExprEvaluator.EvaluateDecision"/>
    /// computes it: -1 when a hard constraint fails, else the sum of weight * clamp((raw - min) / (max - min), 0, 1).
    /// Each term is computed with integers; a term that is not a whole unit at the spec's scale has no exact TLA+
    /// representation, so TLC stops with an assertion naming it instead of rounding silently.
    /// </summary>
    private static string RenderUtility(DecisionDecl d, ExprRenderContext ctx)
    {
        var enc = ctx.FloatEnc;
        var u = d.Utility!;
        var constraints = u.HardConstraints.Select(c => $"({RenderExpr(c, ctx)})").ToList();
        var terms = new List<string>();
        for (int i = 0; i < u.Terms.Count; i++)
        {
            var term = u.Terms[i];
            var rawType = TypeOf(term.ValueExpr, ctx);
            if (enc.ScaleOf(rawType) is not long rawScale)
                throw new TlaEmitException($"utility term {i + 1} of decision '{d.Name}' is not a number the TLA+ backend can type ({rawType}).");
            var msg = Quote($"aorg: utility decision {d.Name} term {i + 1} is not a whole unit at the TLA+ scale, so TLA+ cannot represent it exactly; use the BFS checker");
            if (enc.UsePairs && rawType.Kind == VKind.Fix)
            {
                // Clamp pair-encoded raw into 0..span; when span fits in 32-bit int, the clamped offset is a single int.
                var rawPair = RenderExpr(term.ValueExpr, ctx);
                var minPair = enc.FormatExact(term.MinVal, $"utility range bound in decision {d.Name}");
                if (!TryToExactDecimal(term.MaxVal, out var maxD) || !TryToExactDecimal(term.MinVal, out var minD) || !TryToExactDecimal(term.Weight, out var weightD))
                    throw new TlaEmitException($"utility term {i + 1} of decision '{d.Name}' has a bound or weight that cannot be represented exactly; use the BFS checker.");
                decimal spanDec = maxD * enc.Scale - minD * enc.Scale;
                decimal weightDec = weightD * enc.Scale;
                if (spanDec != decimal.Truncate(spanDec) || weightDec != decimal.Truncate(weightDec))
                    throw new TlaEmitException($"utility term {i + 1} of decision '{d.Name}' is not a whole unit at the TLA+ scale; use the BFS checker.");
                if (spanDec <= 0 || weightDec == 0) { terms.Add(enc.Zero); continue; }
                if (spanDec > int.MaxValue || Math.Abs(weightDec) > int.MaxValue)
                    throw new TlaEmitException($"utility term {i + 1} of decision '{d.Name}' exceeds 32-bit integer arithmetic in TLA+; use the BFS checker.");
                long spanP = (long)spanDec;
                long weightP = (long)weightDec;
                var spanPair = FloatEncoding.FormatPair(spanDec, $"utility span in decision {d.Name}");
                var weightPair = FloatEncoding.FormatPair(weightDec, $"utility weight in decision {d.Name}");
                long gp = Gcd(Math.Abs(weightP), spanP);
                long ap = weightP / gp, qp = spanP / gp;
                var rp = $"_ao_ur{i}";
                var np = $"_ao_un{i}";
                var vp = $"_ao_uv{i}";
                terms.Add(
                    $"(LET {rp} == {enc.Sub(rawPair, minPair)} IN " +
                    $"IF {enc.Cmp("<=", rp, enc.Zero)} THEN {enc.Zero} " +
                    $"ELSE IF {enc.Cmp(">=", rp, spanPair)} THEN {weightPair} " +
                    $"ELSE LET {np} == {rp}[1] * _ao_FRadix + {rp}[2] IN " +
                    $"IF ({ap} * {np}) % {qp} = 0 THEN LET {vp} == ({ap} * {np}) \\div {qp} IN <<{vp} \\div _ao_FRadix, {vp} % _ao_FRadix>> " +
                    $"ELSE Assert(FALSE, {msg}))");
                continue;
            }
            // Work at the raw value's scale when the range bounds are exact there, else at Lcm(rawScale, enc.Scale).
            long scale = IsExactAt(term.MinVal, rawScale) && IsExactAt(term.MaxVal, rawScale) ? rawScale : Lcm(rawScale, enc.Scale);
            if (scale > int.MaxValue)
                throw new TlaEmitException($"utility term {i + 1} of decision '{d.Name}' needs scale {scale}, outside TLC's 32-bit integers; use the BFS checker.");
            var raw = Rescale(term.ValueExpr, rawType, scale, ctx);
            long min = ScaleExact(term.MinVal, scale, $"utility range bound in decision {d.Name}");
            long span = ScaleExact(term.MaxVal, scale, $"utility range bound in decision {d.Name}") - min;
            long weight = ScaleExact(term.Weight, enc.Scale, $"utility weight in decision {d.Name}");
            if (span <= 0 || weight == 0)
            {
                terms.Add(enc.Zero);
                continue;
            }
            // weight * n / span with n = clamp(raw - min, 0, span), reduced by gcd(weight, span) to keep TLC's ints small.
            long g = Gcd(Math.Abs(weight), span);
            long a = weight / g, q = span / g;
            var r = $"_ao_ur{i}";
            var n = $"(IF {r} < 0 THEN 0 ELSE IF {r} > {q * g} THEN {q * g} ELSE {r})";
            var val = $"({a} * {n}) \\div {q}";
            if (enc.UsePairs)
                val = $"<<({val}) \\div _ao_FRadix, ({val}) % _ao_FRadix>>";
            terms.Add($"(LET {r} == {raw} - {min} IN IF ({a} * {n}) % {q} = 0 THEN {val} ELSE Assert(FALSE, {msg}))");
        }
        var score = terms.Count == 0
            ? enc.Zero
            : terms.Aggregate((acc, t) => enc.Add(acc, t));
        // Runtime ExprEvaluator.EvaluateDecision returns Math.Round(score, 6). When the spec's Float scale is finer
        // than 6 decimal places, refuse any score that has digits beyond the 6th decimal place rather than diverge.
        long unit6 = enc.Scale / Gcd(enc.Scale, 1_000_000L);
        if (unit6 > 1 && terms.Count > 0)
        {
            var roundMsg = Quote($"aorg: utility decision {d.Name} score is finer than 6 decimals where runtime Math.Round(score, 6) rounds it; cannot represent it exactly; use the BFS checker");
            string exact6Pred;
            if (!enc.UsePairs)
                exact6Pred = $"(_ao_us % {unit6} = 0)";
            else if (unit6 <= FloatEncoding.PairRadix && FloatEncoding.PairRadix % unit6 == 0)
                exact6Pred = $"(_ao_us[2] % {unit6} = 0)";
            else if (unit6 > FloatEncoding.PairRadix && unit6 % FloatEncoding.PairRadix == 0)
                exact6Pred = $"(_ao_us[2] = 0 /\\ (_ao_us[1] % {unit6 / FloatEncoding.PairRadix} = 0))";
            else
                exact6Pred = "FALSE";
            score = $"(LET _ao_us == {score} IN IF {exact6Pred} THEN _ao_us ELSE Assert(FALSE, {roundMsg}))";
        }
        return constraints.Count == 0 ? score : $"IF {string.Join(" /\\ ", constraints)} THEN {score} ELSE {enc.FormatExact(-1.0, $"utility veto in decision {d.Name}")}";
    }

    private static long Gcd(long a, long b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return a;
    }

    private static long Lcm(long a, long b) => a == b ? a : (a / Gcd(a, b)) * b;

    private sealed record ExprRenderContext(
        HashSet<string> RoleNames,
        HashSet<string> EnumValues,
        string? StateVar = null,
        HashSet<string>? StateFields = null,
        string? KeyField = null,
        IReadOnlyDictionary<string, string>? LocalAliases = null,
        string? QuantifierVar = null,
        string? QuantifierAlias = null,
        bool IsGlobalInvariant = false,
        Func<string>? NextTunableParam = null,
        IReadOnlyDictionary<string, VType>? Types = null,
        FloatEncoding? FloatEnc = null,
        HashSet<string>? DirtyFloatFields = null,
        ImmutableHashSet<string>? DirtyLocals = null,
        bool SkipRoundingGuard = false,
        string? MsgParam = null,
        HashSet<string>? DirtyMsgFields = null,
        string? GlobalCorr = null)
    {
        public FloatEncoding FloatEnc { get; init; } = FloatEnc ?? FloatEncoding.Default;
    }

    // ---------------------------------------------------------------- typing

    /// <summary>The TLA+ representation of a value of a declared `.aorg` type.</summary>
    private static VType TypeOfDecl(string typeName)
    {
        var unwrapped = OrgFile.UnwrapOptionalType(typeName);
        return unwrapped switch
        {
            "Int" or "Int64" => VType.Int,
            "Float" or "Double" or "Decimal" => VType.Fix,
            "Bool" => VType.Bool,
            "File" => VType.FileRecord,
            _ when unwrapped == "Set" || unwrapped.StartsWith("Set<", StringComparison.Ordinal) => VType.Set,
            _ when unwrapped.Length > 6 && unwrapped.StartsWith("List<", StringComparison.Ordinal) && unwrapped[^1] == '>'
                => VType.Seq(TypeOfDecl(unwrapped[5..^1])),
            _ when unwrapped == "List" || unwrapped.StartsWith("List<", StringComparison.Ordinal) => VType.Seq(VType.Str),
            _ => VType.Str
        };
    }

    /// <summary>The representation <see cref="RenderExpr"/> produces for <paramref name="e"/> (never advances tunable numbering).</summary>
    private static VType TypeOf(Expr e, ExprRenderContext ctx) => e switch
    {
        LiteralExpr { Value: int or long } => VType.Int,
        LiteralExpr { Value: double or float } => VType.Fix,
        LiteralExpr { Value: string } => VType.Str,
        LiteralExpr { Value: bool } => VType.Bool,
        LiteralExpr => VType.Unknown,
        TunableExpr => VType.Fix,
        IdentExpr { Name: "correlation_cost" } when ctx.IsGlobalInvariant => VType.Cents,
        IdentExpr { Name: "correlation_tokens" or "agent_steps" } when ctx.IsGlobalInvariant => VType.Int,
        IdentExpr id => IdentType(id.Name, ctx),
        MemberExpr m when IsEscalatedMember(m, ctx) => VType.Bool,
        MemberExpr m => TypeOf(m.Target, ctx).Member(m.Member),
        SetLiteralExpr => VType.Set,
        UnaryExpr { Op: "-" } u => TypeOf(u.Operand, ctx),
        UnaryExpr => VType.Bool,
        BinaryExpr { Op: "+" or "-" } b => Join(TypeOf(b.Left, ctx), TypeOf(b.Right, ctx), ctx.FloatEnc),
        BinaryExpr => VType.Bool,
        CallExpr c => c.FuncName switch
        {
            "size" or "len" or "count" => VType.Int,
            "is_empty" or "non_empty" or "not_empty" => VType.Bool,
            "min" or "max" when c.Args.Count == 2 => Join(TypeOf(c.Args[0], ctx), TypeOf(c.Args[1], ctx), ctx.FloatEnc),
            "abs" when c.Args.Count == 1 => TypeOf(c.Args[0], ctx),
            _ => VType.Str
        },
        _ => VType.Unknown
    };

    /// <summary>Same resolution order as <see cref="RenderIdent"/>.</summary>
    private static VType IdentType(string name, ExprRenderContext ctx)
    {
        if (ctx.QuantifierVar is not null && name == ctx.QuantifierVar) return ctx.Types?.GetValueOrDefault(name) ?? VType.Unknown;
        if (ctx.KeyField is not null && name == ctx.KeyField) return VType.Str;
        if (ctx.LocalAliases is not null && ctx.LocalAliases.ContainsKey(name)) return ctx.Types?.GetValueOrDefault(name) ?? VType.Unknown;
        if (ctx.StateVar is not null && ctx.StateFields is not null && ctx.StateFields.Contains(name)) return ctx.Types?.GetValueOrDefault(name) ?? VType.Unknown;
        return VType.Str;
    }

    /// <summary>Mixed Int/Float arithmetic yields a Float in the evaluator; here, Fix whenever either side is Fix, else the finer scale.</summary>
    private static VType Join(VType a, VType b, FloatEncoding enc)
    {
        if (enc.ScaleOf(a) is not long sa || enc.ScaleOf(b) is not long sb) return VType.Unknown;
        if (a.Kind == VKind.Fix || b.Kind == VKind.Fix) return VType.Fix;
        return sa >= sb ? a : b;
    }

    private static bool IsEscalatedMember(MemberExpr m, ExprRenderContext ctx) =>
        m.Member == "escalated" && m.Target is IdentExpr qid && qid.Name == ctx.QuantifierVar
        && (ctx.StateFields is null || !ctx.StateFields.Contains("escalated"));

    /// <summary>Rescales an already-rendered expression of <paramref name="type"/> to <paramref name="scale"/> (or pair Fix when <paramref name="enc"/> uses pairs).</summary>
    private static string RescaleRendered(string rendered, VType type, long scale, FloatEncoding enc)
    {
        if (enc.ScaleOf(type) is not long from) return rendered;
        if (enc.UsePairs && scale == enc.Scale)
        {
            if (type.Kind == VKind.Fix) return rendered;
            if (type.Kind == VKind.Int) return $"_ao_FOfInt({rendered})";
            if (type.Kind == VKind.Cents && enc.Scale % CentsScale == 0) return $"_ao_FOfCents({rendered})";
            throw new TlaEmitException($"cannot convert a {type} value to pair-encoded Float at scale {scale} exactly.");
        }
        if (from == scale) return rendered;
        if (scale % from != 0)
            throw new TlaEmitException($"cannot convert a {type} value to {scale}-unit precision exactly.");
        return $"({rendered} * {scale / from})";
    }

    /// <summary><paramref name="e"/> (of representation <paramref name="type"/>) at <paramref name="scale"/> units; literals are scaled at emit time.</summary>
    private static string Rescale(Expr e, VType type, long scale, ExprRenderContext ctx)
    {
        var enc = ctx.FloatEnc;
        if (enc.ScaleOf(type) is not long from) return RenderExpr(e, ctx);
        if (enc.UsePairs && scale == enc.Scale)
        {
            if (type.Kind == VKind.Fix) return RenderExpr(e, ctx);
            if (e is LiteralExpr { Value: int or long } litPair)
                return enc.FormatScaled((decimal)Convert.ToInt64(litPair.Value, CultureInfo.InvariantCulture) * enc.Scale, $"integer literal {litPair.Value}");
            return RescaleRendered(RenderExpr(e, ctx), type, scale, enc);
        }
        if (from == scale) return RenderExpr(e, ctx);
        if (scale % from != 0)
            throw new TlaEmitException($"cannot convert a {type} value to {scale}-unit precision exactly.");
        long factor = scale / from;
        if (e is LiteralExpr { Value: int or long } lit)
            return IntLit(CheckTlcInt((decimal)Convert.ToInt64(lit.Value, CultureInfo.InvariantCulture) * factor, $"integer literal {lit.Value}"));
        return $"({RenderExpr(e, ctx)} * {factor})";
    }

    /// <summary>
    /// Renders <paramref name="e"/> for a slot declared as <paramref name="target"/>: an Int stored in a Float slot is
    /// scaled, so every value of the slot has one representation (the evaluator compares Int and Float numerically).
    /// </summary>
    private static string RenderAs(Expr e, VType target, ExprRenderContext ctx, string what)
    {
        var enc = ctx.FloatEnc;
        var src = TypeOf(e, ctx);
        // A null (optional or missing) number stays null in any slot instead of being scaled.
        string KeepNull(string converted) => nullIsModelValue && e is IdentExpr or MemberExpr
            ? $"(IF _ao_IsNull({RenderExpr(e, ctx)}) THEN {NullValue} ELSE {converted})"
            : converted;
        if (target.Kind == VKind.Fix && src.IsNumeric && src.Kind != VKind.Fix)
            return KeepNull(Rescale(e, src, enc.Scale, ctx));
        if (enc.ScaleOf(target) is long ts && enc.ScaleOf(src) is long ss && ss != ts)
        {
            if (ss > ts || target.Kind != VKind.Fix)
                throw new TlaEmitException($"{what} stores a {src} value in a {target} slot; the TLA+ backend cannot represent it exactly. Declare the slot as Float.");
            return KeepNull(Rescale(e, src, ts, ctx));
        }
        return RenderExpr(e, ctx);
    }

    /// <summary>The string the evaluator would use for a value of <paramref name="type"/> (`value.ToString()`).</summary>
    private static string ToStr(string rendered, VType type, string what) => type.Kind switch
    {
        VKind.Int => $"ToString({rendered})",
        VKind.Bool => $"(IF {rendered} THEN \"True\" ELSE \"False\")",
        VKind.Fix or VKind.Cents => throw new TlaEmitException($"{what} converts a {type} value to a string, which the TLA+ backend cannot reproduce exactly."),
        _ => rendered
    };

    private static string RenderExpr(Expr e, ExprRenderContext ctx) => e switch
    {
        LiteralExpr l => RenderLiteral(l.Value, ctx.FloatEnc),
        TunableExpr t => ctx.NextTunableParam is not null ? ctx.NextTunableParam() : ctx.FloatEnc.FormatExact(t.DefaultVal, "tunable default"),
        IdentExpr id when ctx.IsGlobalInvariant && id.Name == "correlation_cost" => ctx.GlobalCorr is { } gc ? Spent("correlationCostCents", gc) : "correlationCostCents",
        IdentExpr id when ctx.IsGlobalInvariant && id.Name == "correlation_tokens" => ctx.GlobalCorr is { } gc ? Spent("correlationTokens", gc) : "correlationTokens",
        IdentExpr id when ctx.IsGlobalInvariant && id.Name == "agent_steps" => ctx.GlobalCorr is { } gc ? Spent("agentSteps", gc) : "agentSteps",
        IdentExpr id => RenderIdent(id.Name, ctx),
        MemberExpr m when IsEscalatedMember(m, ctx) => "(_ao_k \\in escalated)",
        MemberExpr m => TypeOf(m.Target, ctx) is { IsPayload: true } pt
            ? $"{RenderExpr(m.Target, ctx)}.{PayloadId(m.Member, pt.Member(m.Member))}"
            : $"{RenderExpr(m.Target, ctx)}.{SafeId(m.Member)}",
        SetLiteralExpr s => RenderSetLiteral(s, ctx),
        UnaryExpr u => u.Op == "-"
            ? (TypeOf(u.Operand, ctx).Kind == VKind.Fix && ctx.FloatEnc.UsePairs ? ctx.FloatEnc.Neg(RenderExpr(u.Operand, ctx)) : $"(-({RenderExpr(u.Operand, ctx)}))")
            : $"~({RenderCond(u.Operand, ctx)})",
        BinaryExpr b => RenderBinary(b, ctx),
        CallExpr c => RenderCall(c, ctx),
        _ => "TRUE"
    };

    private static bool MentionsSpendTally(Expr e) => e switch
    {
        IdentExpr id => id.Name is "correlation_cost" or "correlation_tokens" or "agent_steps",
        BinaryExpr b => MentionsSpendTally(b.Left) || MentionsSpendTally(b.Right),
        UnaryExpr u => MentionsSpendTally(u.Operand),
        CallExpr c => c.Args.Any(MentionsSpendTally),
        MemberExpr m => MentionsSpendTally(m.Target),
        SetLiteralExpr s => s.Elements.Any(MentionsSpendTally),
        // Unknown expression shapes may hide a tally reference, so refuse them conservatively.
        LiteralExpr or TunableExpr => false,
        _ => true
    };

    // A local copied from the message parameter (`let copy = q`) holds the very same type instance (in both encodings).
    private static bool IsMsgAlias(string name, ExprRenderContext ctx) =>
        ctx.MsgParam is { } mp && ctx.Types is { } types && types.TryGetValue(name, out var at) && types.TryGetValue(mp, out var pt)
        && pt.Kind == VKind.Record && ReferenceEquals(at, pt);

    private static bool MayHaveFloatRounding(Expr e, ExprRenderContext ctx) => e switch
    {
        BinaryExpr { Op: "+" or "-" } b => TypeOf(b, ctx).Kind == VKind.Fix,
        UnaryExpr { Op: "-" } u => MayHaveFloatRounding(u.Operand, ctx),
        CallExpr { FuncName: "min" or "max" or "abs" } c => c.Args.Any(a => MayHaveFloatRounding(a, ctx)),
        IdentExpr id => (ctx.DirtyLocals is not null && ctx.DirtyLocals.Contains(id.Name))
            || (ctx.DirtyFloatFields is not null && ctx.DirtyFloatFields.Contains(id.Name)),
        MemberExpr { Target: IdentExpr mp } pm when ctx.MsgParam is not null && (mp.Name == ctx.MsgParam || IsMsgAlias(mp.Name, ctx))
            => ctx.DirtyMsgFields is not null && ctx.DirtyMsgFields.Contains(pm.Member),
        MemberExpr m => ctx.DirtyFloatFields is not null && m.Target is IdentExpr q && q.Name == ctx.QuantifierVar && ctx.DirtyFloatFields.Contains(m.Member),
        _ => false
    };

    private const string RoundingBoundaryMsg =
        "aorg: ordered Float comparison hit a boundary where IEEE double rounding may differ from TLA+ exact decimal; cannot represent it exactly; use the BFS checker";

    private const string EqBoundaryMsg =
        "aorg: Float equality comparison hit the 1e-9 tolerance boundary where IEEE double rounding may differ from TLA+ exact decimal; cannot represent it exactly; use the BFS checker";

    /// <summary>
    /// <paramref name="e"/> as a condition: an optional `Bool` may be null, which the kernel reads as false
    /// (`ToBool(null)`), so it is compared with TRUE instead of used directly.
    /// </summary>
    private static string RenderCond(Expr e, ExprRenderContext ctx) =>
        nullIsModelValue && e is IdentExpr or MemberExpr && TypeOf(e, ctx).Kind == VKind.Bool
            ? $"({RenderExpr(e, ctx)} = TRUE)"
            : RenderExpr(e, ctx);

    private static string RenderBinary(BinaryExpr b, ExprRenderContext ctx)
    {
        // An optional (or missing) value is the model value null, which the kernel treats as equal only to null;
        // rescaling, pair arithmetic or string conversion on it would stop TLC or misjudge it, so test it first.
        if (nullIsModelValue && b.Op is "==" or "!=" && NeedsNullGuard(TypeOf(b.Left, ctx), TypeOf(b.Right, ctx), ctx.FloatEnc))
        {
            var nullable = new[] { b.Left, b.Right }.Where(e => e is IdentExpr or MemberExpr).Select(e => $"_ao_IsNull({RenderExpr(e, ctx)})").ToList();
            if (nullable.Count > 0)
            {
                var whenNull = nullable.Count == 2 ? string.Join(" /\\ ", nullable) : "FALSE";
                var eq = $"(IF {string.Join(" \\/ ", nullable)} THEN {whenNull} ELSE {RenderBinaryCore(b with { Op = "==" }, ctx)})";
                return b.Op == "==" ? eq : $"~{eq}";
            }
        }
        return RenderBinaryCore(b, ctx);
    }

    // Numeric comparisons rescale both sides; a number or boolean compared with a string is converted to a string.
    private static bool NeedsNullGuard(VType lt, VType rt, FloatEncoding enc) =>
        (enc.ScaleOf(lt) is not null && enc.ScaleOf(rt) is not null)
        || ((lt.Kind == VKind.Str) != (rt.Kind == VKind.Str) && lt.Kind is VKind.Str or VKind.Int or VKind.Bool && rt.Kind is VKind.Str or VKind.Int or VKind.Bool);

    private static string RenderBinaryCore(BinaryExpr b, ExprRenderContext ctx)
    {
        var enc = ctx.FloatEnc;
        if (b.Op is "<" or "<=" or ">" or ">=" or "+" or "-" or "==" or "!=")
        {
            var lt = TypeOf(b.Left, ctx);
            var rt = TypeOf(b.Right, ctx);
            if (enc.ScaleOf(lt) is long ls && enc.ScaleOf(rt) is long rs)
            {
                bool isFix = lt.Kind == VKind.Fix || rt.Kind == VKind.Fix;
                if (isFix && enc.UsePairs)
                {
                    if (!ctx.SkipRoundingGuard && b.Op is "<" or "<=" or ">" or ">=" && enc.HasFloatRoundingRisk
                        && (MayHaveFloatRounding(b.Left, ctx) || MayHaveFloatRounding(b.Right, ctx)))
                        return RenderGuardedFloatCompare(b, lt, rt, enc.Scale, ctx);
                    var lx = Rescale(b.Left, lt, enc.Scale, ctx);
                    var rx = Rescale(b.Right, rt, enc.Scale, ctx);
                    if (!ctx.SkipRoundingGuard && b.Op is "==" or "!=" && enc.RoundingMargin > 0
                        && (MayHaveFloatRounding(b.Left, ctx) || MayHaveFloatRounding(b.Right, ctx)))
                    {
                        var hiBound = FloatEncoding.FormatPair((decimal)enc.EqTolerance + enc.RoundingMargin, "equality rounding bound");
                        var eqMsg = Quote(EqBoundaryMsg);
                        string eqExpr;
                        if (enc.EqTolerance > enc.RoundingMargin)
                        {
                            var loBound = FloatEncoding.FormatPair((decimal)enc.EqTolerance - enc.RoundingMargin, "equality rounding bound");
                            eqExpr = $"(LET _ao_d == _ao_FAbs(_ao_FSub({lx}, {rx})) IN IF _ao_FLt(_ao_d, {loBound}) THEN TRUE ELSE IF _ao_FLe(_ao_d, {hiBound}) THEN Assert(FALSE, {eqMsg}) ELSE FALSE)";
                        }
                        else
                        {
                            eqExpr = $"(LET _ao_d == _ao_FAbs(_ao_FSub({lx}, {rx})) IN IF _ao_FLe(_ao_d, {hiBound}) THEN Assert(FALSE, {eqMsg}) ELSE FALSE)";
                        }
                        return b.Op == "==" ? eqExpr : $"~{eqExpr}";
                    }
                    return b.Op switch
                    {
                        "+" => enc.Add(lx, rx),
                        "-" => enc.Sub(lx, rx),
                        _ => enc.Cmp(b.Op, lx, rx)
                    };
                }
                long s = Lcm(ls, rs);
                if (isFix && !ctx.SkipRoundingGuard && b.Op is "<" or "<=" or ">" or ">=" && enc.HasFloatRoundingRisk
                    && (MayHaveFloatRounding(b.Left, ctx) || MayHaveFloatRounding(b.Right, ctx)))
                    return RenderGuardedFloatCompare(b, lt, rt, s, ctx);
                var l = Rescale(b.Left, lt, s, ctx);
                var r = Rescale(b.Right, rt, s, ctx);
                if (isFix && b.Op is "==" or "!=" && s >= 1_000_000_000L)
                {
                    long tol = s / 1_000_000_000L;
                    var eqMsg = Quote(EqBoundaryMsg);
                    var eq = $"(LET _ao_d == (IF ({l}) - ({r}) < 0 THEN -(({l}) - ({r})) ELSE ({l}) - ({r})) IN IF _ao_d < {tol} THEN TRUE ELSE IF _ao_d = {tol} THEN Assert(FALSE, {eqMsg}) ELSE FALSE)";
                    return b.Op == "==" ? eq : $"~{eq}";
                }
                return $"({l} {MapOp(b.Op)} {r})";
            }
            // ValuesEqual compares a number or boolean with a string by its string form.
            if (b.Op is "==" or "!=" && (lt.Kind == VKind.Str) != (rt.Kind == VKind.Str) && lt.Kind is VKind.Str or VKind.Int or VKind.Bool && rt.Kind is VKind.Str or VKind.Int or VKind.Bool)
                return $"({ToStr(RenderExpr(b.Left, ctx), lt, "a comparison")} {MapOp(b.Op)} {ToStr(RenderExpr(b.Right, ctx), rt, "a comparison")})";
            // An untyped operand next to a number may be a scaled Float or judge probability; comparing it unscaled
            // would silently disagree with the kernel.
            if ((lt.Kind == VKind.Unknown && enc.ScaleOf(rt) is not null) || (rt.Kind == VKind.Unknown && enc.ScaleOf(lt) is not null)
                || (lt.Kind == VKind.Unknown && rt.Kind == VKind.Unknown && b.Op is "<" or "<=" or ">" or ">=" or "+" or "-" or "==" or "!="))
                throw new TlaEmitException($"`{b.Op}` on a value the TLA+ backend can't type; cannot represent it exactly; use the BFS checker");
        }
        // Lists are TLA+ sequences; membership and subset tests compare against their element set. The runtime compares
        // members by their string form, so elements are converted like the left operand of `in`.
        string AsSet(Expr e)
        {
            var rendered = RenderExpr(e, ctx);
            var type = TypeOf(e, ctx);
            if (type.Kind != VKind.Seq) return rendered;
            var element = ToStr($"({rendered})[_ao_si]", type.Element ?? VType.Str, "a list element");
            return $"{{{element} : _ao_si \\in DOMAIN ({rendered})}}";
        }
        if (b.Op == "in")
        {
            // The runtime tests a null member by the empty string.
            var left = b.Left is IdentExpr or MemberExpr
                ? $"(IF {IsNullTest(RenderExpr(b.Left, ctx), TypeOf(b.Left, ctx))} THEN \"\" ELSE {ToStr(RenderExpr(b.Left, ctx), TypeOf(b.Left, ctx), "an `in` test")})"
                : ToStr(RenderExpr(b.Left, ctx), TypeOf(b.Left, ctx), "an `in` test");
            return $"({left} \\in {AsSet(b.Right)})";
        }
        if (b.Op == "subset_of")
            return $"({AsSet(b.Left)} {MapOp(b.Op)} {AsSet(b.Right)})";
        if (b.Op is "&&" or "||" or "implies")
            return $"({RenderCond(b.Left, ctx)} {MapOp(b.Op)} {RenderCond(b.Right, ctx)})";
        return $"({RenderExpr(b.Left, ctx)} {MapOp(b.Op)} {RenderExpr(b.Right, ctx)})";
    }

    /// <summary>
    /// Guards an ordered Float comparison whose operand involves Float arithmetic when binary64 rounding can flip the
    /// result: at an exact decimal tie (for non-dyadic arithmetic) or within <see cref="FloatEncoding.RoundingMargin"/>
    /// (when operand magnitude exceeds 53-bit precision relative to the spec's scale), TLC stops with an assertion
    /// instead of silently disagreeing with BFS/runtime.
    /// </summary>
    private static string RenderGuardedFloatCompare(BinaryExpr b, VType lt, VType rt, long scale, ExprRenderContext ctx)
    {
        var enc = ctx.FloatEnc;
        var msg = Quote(RoundingBoundaryMsg);
        string NearTiePred() => enc.RoundingMargin > 0
            ? enc.Cmp("<=", enc.Abs(enc.Sub("_ao_cl", "_ao_cr")), enc.FormatScaled(enc.RoundingMargin, "rounding margin"))
            : "(_ao_cl = _ao_cr)";
        string RenderOneSideArith(BinaryExpr arith, Expr other, VType otherType, bool arithOnLeft)
        {
            var at0 = TypeOf(arith.Left, ctx);
            var at1 = TypeOf(arith.Right, ctx);
            var a0 = Rescale(arith.Left, at0, scale, ctx);
            var a1 = Rescale(arith.Right, at1, scale, ctx);
            var sum = arith.Op == "+" ? enc.Add("_ao_la", "_ao_lb") : enc.Sub("_ao_la", "_ao_lb");
            var ov = Rescale(other, otherType, scale, ctx);
            var cl = arithOnLeft ? sum : ov;
            var cr = arithOnLeft ? ov : sum;
            var zero = enc.Zero;
            var conds = new List<string> { NearTiePred(), $"_ao_la # {zero}", $"_ao_lb # {zero}" };
            if (arith.Op == "-") conds.Add("_ao_la # _ao_lb");
            // When RoundingMargin == 0, every dyadic sum fits within binary64's 53-bit significand exactly.
            if (enc.RoundingMargin == 0 && enc.DyadicPred("_ao_la") is { } d0 && enc.DyadicPred("_ao_lb") is { } d1)
                conds.Add($"~({d0} /\\ {d1})");
            var cmp = enc.Cmp(b.Op, "_ao_cl", "_ao_cr");
            return $"(LET _ao_la == {a0} _ao_lb == {a1} _ao_cl == {cl} _ao_cr == {cr} IN IF {string.Join(" /\\ ", conds)} THEN Assert(FALSE, {msg}) ELSE {cmp})";
        }
        if (b.Left is BinaryExpr { Op: "+" or "-" } lb && !MayHaveFloatRounding(b.Right, ctx)
            && !MayHaveFloatRounding(lb.Left, ctx) && !MayHaveFloatRounding(lb.Right, ctx)
            && enc.ScaleOf(TypeOf(lb.Left, ctx)) is not null && enc.ScaleOf(TypeOf(lb.Right, ctx)) is not null)
            return RenderOneSideArith(lb, b.Right, rt, arithOnLeft: true);
        if (b.Right is BinaryExpr { Op: "+" or "-" } rb && !MayHaveFloatRounding(b.Left, ctx)
            && !MayHaveFloatRounding(rb.Left, ctx) && !MayHaveFloatRounding(rb.Right, ctx)
            && enc.ScaleOf(TypeOf(rb.Left, ctx)) is not null && enc.ScaleOf(TypeOf(rb.Right, ctx)) is not null)
            return RenderOneSideArith(rb, b.Left, lt, arithOnLeft: false);
        var l = Rescale(b.Left, lt, scale, ctx);
        var r = Rescale(b.Right, rt, scale, ctx);
        return $"(LET _ao_cl == {l} _ao_cr == {r} IN IF {NearTiePred()} THEN Assert(FALSE, {msg}) ELSE {enc.Cmp(b.Op, "_ao_cl", "_ao_cr")})";
    }

    /// <summary>The null test for a value of <paramref name="type"/> (only strings can be null in a Snowcat-typed module).</summary>
    private static string IsNullTest(string rendered, VType type) =>
        type.Kind == VKind.Str ? $"_ao_IsNullStr({rendered})" : $"_ao_IsNull({rendered})";

    /// <summary>A set literal; like the runtime, it leaves out a null (optional or missing) element.</summary>
    private static string RenderSetLiteral(SetLiteralExpr s, ExprRenderContext ctx)
    {
        var fixedElems = new List<string>();
        var nullable = new List<string>();
        foreach (var x in s.Elements)
        {
            var rendered = RenderExpr(x, ctx);
            var str = ToStr(rendered, TypeOf(x, ctx), "a set element");
            if (x is IdentExpr or MemberExpr)
                nullable.Add($"(IF {IsNullTest(rendered, TypeOf(x, ctx))} THEN {{}} ELSE {{{str}}})");
            else
                fixedElems.Add(str);
        }
        var literal = "{" + string.Join(", ", fixedElems) + "}";
        return nullable.Count == 0 ? literal : "(" + string.Join(" \\cup ", [literal, .. nullable]) + ")";
    }

    private static string RenderCall(CallExpr c, ExprRenderContext ctx)
    {
        var enc = ctx.FloatEnc;
        var types = c.Args.Select(a => TypeOf(a, ctx)).ToList();
        if (c.FuncName is "min" or "max" && c.Args.Count == 2 && enc.ScaleOf(types[0]) is long s0 && enc.ScaleOf(types[1]) is long s1)
        {
            bool isFix = types[0].Kind == VKind.Fix || types[1].Kind == VKind.Fix;
            long s = isFix && enc.UsePairs ? enc.Scale : Lcm(s0, s1);
            var x = Rescale(c.Args[0], types[0], s, ctx);
            var y = Rescale(c.Args[1], types[1], s, ctx);
            var cond = isFix && enc.UsePairs ? (c.FuncName == "min" ? enc.Cmp("<=", x, y) : enc.Cmp(">=", x, y)) : (c.FuncName == "min" ? $"{x} <= {y}" : $"{x} >= {y}");
            return $"(IF {cond} THEN {x} ELSE {y})";
        }
        var args = c.Args.Select(a => RenderExpr(a, ctx)).ToList();
        // Strings, sets and other values (counted as 0 / never empty by the evaluator) need different operators; null
        // (an optional or missing value) has size 0 and is empty.
        string Size(int i) => types[i].Kind switch
        {
            VKind.Str => $"(IF _ao_IsNullStr({args[i]}) THEN 0 ELSE Len({args[i]}))",
            VKind.Seq => $"(IF _ao_IsNull({args[i]}) THEN 0 ELSE Len({args[i]}))",
            VKind.Int or VKind.Fix or VKind.Cents or VKind.Bool or VKind.Record => "0",
            _ => $"(IF _ao_IsNull({args[i]}) THEN 0 ELSE Cardinality({args[i]}))"
        };
        string IsEmpty(int i) => types[i].Kind switch
        {
            VKind.Str => $"(_ao_IsNullStr({args[i]}) \\/ {args[i]} = \"\")",
            VKind.Seq => $"(_ao_IsNull({args[i]}) \\/ {args[i]} = << >>)",
            VKind.Int or VKind.Fix or VKind.Cents or VKind.Bool or VKind.Record => $"_ao_IsNull({args[i]})",
            _ => $"(_ao_IsNull({args[i]}) \\/ {args[i]} = {{}})"
        };
        return c.FuncName switch
        {
            "size" or "len" or "count" when args.Count == 1 => Size(0),
            "is_empty" when args.Count > 0 => IsEmpty(0),
            "not_empty" or "non_empty" when args.Count > 0 => $"~{IsEmpty(0)}",
            "min" when args.Count == 2 => $"(IF {args[0]} <= {args[1]} THEN {args[0]} ELSE {args[1]})",
            "max" when args.Count == 2 => $"(IF {args[0]} >= {args[1]} THEN {args[0]} ELSE {args[1]})",
            "abs" when args.Count == 1 => types[0].Kind == VKind.Fix && enc.UsePairs ? enc.Abs(args[0]) : $"(IF {args[0]} < 0 THEN -({args[0]}) ELSE {args[0]})",
            _ => $"{SafeId(c.FuncName)}({string.Join(", ", args)})"
        };
    }

    private static string RenderIdent(string name, ExprRenderContext ctx)
    {
        if (ctx.QuantifierVar is not null && name == ctx.QuantifierVar) return ctx.QuantifierAlias ?? SafeId(name);
        if (ctx.KeyField is not null && name == ctx.KeyField) return "_ao_key";
        if (ctx.LocalAliases is not null && ctx.LocalAliases.TryGetValue(name, out var alias)) return alias;
        if (ctx.StateVar is not null && ctx.StateFields is not null && ctx.StateFields.Contains(name)) return $"{ctx.StateVar}.{SafeId(name)}";
        // The evaluator reads any other bare name (an enum or choice option, a role) as that string.
        return Quote(name);
    }

    // ---------------------------------------------------------------- exact numbers

    private static string FormatNumber(double d) => d.ToString("R", CultureInfo.InvariantCulture);

    private static long CheckTlcInt(decimal v, string what)
    {
        if (v < int.MinValue || v > int.MaxValue)
            throw new TlaEmitException($"{what} is {v} in the TLA+ encoding, outside TLC's 32-bit integers ({int.MinValue}..{int.MaxValue}); the TLA+ backend cannot check this spec. Use the BFS checker.");
        return (long)v;
    }

    /// <summary>
    /// Converts <paramref name="d"/> to its shortest round-trip <see cref="decimal"/> representation, preserving all
    /// 16-17 significant digits of binary64 (unlike <c>(decimal)d</c>, which truncates to 15 digits and collapses
    /// distinct values such as <c>1000000000000001.0</c> and <c>1000000000000000.0</c>). Returns false on overflow/underflow.
    /// </summary>
    private static bool TryToExactDecimal(double d, out decimal dec)
    {
        dec = 0m;
        if (double.IsNaN(d) || double.IsInfinity(d)) return false;
        if (!decimal.TryParse(d.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out dec))
            return false;
        return d == 0.0 || dec != 0m;
    }

    private static bool IsExactAt(double d, long scale)
    {
        if (!TryToExactDecimal(d, out var dec)) return false;
        try
        {
            var scaled = dec * scale;
            return scaled == decimal.Truncate(scaled);
        }
        catch (OverflowException) { return false; }
    }

    /// <summary>
    /// A spec constant in <paramref name="scale"/> units. Constants must be exact there: rounding one could merge or
    /// split comparisons the BFS checker evaluates on the exact value.
    /// </summary>
    private static long ScaleExact(double d, long scale, string what)
    {
        if (double.IsNaN(d) || double.IsInfinity(d))
            throw new TlaEmitException($"{what} {FormatNumber(d)} is not a finite number.");
        if (!TryToExactDecimal(d, out var dec))
            throw new TlaEmitException($"{what} {FormatNumber(d)} cannot be converted to an exact decimal without losing precision; it cannot be represented exactly. Use the BFS checker.");
        decimal scaled;
        try { scaled = dec * scale; }
        catch (OverflowException)
        {
            throw new TlaEmitException($"{what} {FormatNumber(d)} is outside TLC's 32-bit integers; the TLA+ backend cannot check this spec. Use the BFS checker.");
        }
        if (scaled != decimal.Truncate(scaled))
            throw new TlaEmitException($"{what} {FormatNumber(d)} is not a multiple of {FormatNumber(1.0 / scale)}, the TLA+ backend's precision; it cannot be represented exactly. Use the BFS checker.");
        return CheckTlcInt(scaled, $"{what} {FormatNumber(d)}");
    }

    private static int ToCents(double usd, string what) => (int)ScaleExact(usd, CentsScale, $"{what} (USD)");

    /// <summary>
    /// Representative values (derived domains, judge samples) formatted at <paramref name="enc"/>'s scale. They may be
    /// rounded, but never across an order or equality boundary or onto another representative.
    /// </summary>
    private static List<string> ScaleDomain(IEnumerable<double> values, FloatEncoding enc, string what, OrgSpec spec, VerifyDecl verify)
    {
        var constants = SpecNumericConstants(spec, verify);
        var seen = new Dictionary<decimal, double>();
        var ordered = new List<(decimal Scaled, string Rendered)>();
        foreach (var v in values)
        {
            if (double.IsNaN(v) || double.IsInfinity(v))
                throw new TlaEmitException($"{what} contains {FormatNumber(v)}, which is not a finite number.");
            if (!TryToExactDecimal(v, out var dec))
                throw new TlaEmitException($"{what} value {FormatNumber(v)} cannot be converted to an exact decimal without losing precision; the TLA+ backend cannot represent it exactly. Use the BFS checker.");
            decimal r;
            try { r = Math.Round(dec * enc.Scale); }
            catch (OverflowException)
            {
                throw new TlaEmitException($"{what} value {FormatNumber(v)} is outside TLC's 32-bit integers; the TLA+ backend cannot check this spec. Use the BFS checker.");
            }
            string rendered = enc.FormatScaled(r, $"{what} value {FormatNumber(v)}");
            if (!IsExactAt(v, enc.Scale))
            {
                var asNumber = (double)(r / enc.Scale);
                // A tolerance edge can be crossed even when the constant itself is outside [lo, hi].
                double lo = Math.Min(v, asNumber), hi = Math.Max(v, asNumber);
                if (constants.Any(c => c >= lo && c <= hi || ExprEvaluator.ValuesEqual(c, v) != ExprEvaluator.ValuesEqual(c, asNumber))
                    || (seen.TryGetValue(r, out var other) && other != v))
                    throw new TlaEmitException($"{what} value {FormatNumber(v)} is not a multiple of {FormatNumber(1.0 / enc.Scale)} and rounds onto {FormatNumber(asNumber)}, which the spec distinguishes from it; the TLA+ backend cannot represent it exactly. Use the BFS checker.");
            }
            else if (seen.TryGetValue(r, out var exactOther) && !IsExactAt(exactOther, enc.Scale))
            {
                throw new TlaEmitException($"{what} value {FormatNumber(exactOther)} rounds onto {FormatNumber(v)}; the TLA+ backend cannot represent it exactly. Use the BFS checker.");
            }
            if (seen.TryAdd(r, v))
                ordered.Add((r, rendered));
        }
        return ordered.OrderBy(x => x.Scaled).Select(x => x.Rendered).ToList();
    }

    private static bool TryExactDenom(double d, out int pow2, out int pow5)
    {
        pow2 = 0; pow5 = 0;
        if (!TryToExactDecimal(d, out var dec)) return false;
        int[] bits = decimal.GetBits(dec);
        int decScale = (bits[3] >> 16) & 0x7F;
        if (decScale == 0) return true;
        var mantissa = ((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
        if (mantissa.IsZero) return true;
        int p2 = decScale, p5 = decScale;
        while (p2 > 0 && (mantissa & 1) == 0) { mantissa >>= 1; p2--; }
        while (p5 > 0 && mantissa % 5 == 0) { mantissa /= 5; p5--; }
        pow2 = p2; pow5 = p5;
        return true;
    }

    private static long PowInt(long b, int exp)
    {
        long r = 1;
        for (int i = 0; i < exp; i++) r *= b;
        return r;
    }

    /// <summary>
    /// Chooses the coarsest exact `Float` scale `2^a * 5^b` for this spec, and switches to canonical `&lt;&lt;hi, lo&gt;&gt;`
    /// pair encoding when single 32-bit integers would lack range or arithmetic headroom.
    /// </summary>
    private static FloatEncoding ChooseFloatEncoding(OrgSpec spec, VerifyDecl verify, ITlaValueDomains domains)
    {
        var exactValues = new List<double>();
        var domainValues = new List<double>();
        double maxAbs = 0;
        bool needCentsMultiple = false;

        void NoteAbs(double v)
        {
            if (!double.IsNaN(v) && !double.IsInfinity(v))
                maxAbs = Math.Max(maxAbs, Math.Abs(v));
        }

        void WalkExpr(Expr? e)
        {
            switch (e)
            {
                case LiteralExpr { Value: double or float } l:
                    var dv = Convert.ToDouble(l.Value, CultureInfo.InvariantCulture);
                    exactValues.Add(dv);
                    NoteAbs(dv);
                    break;
                case TunableExpr t:
                    exactValues.Add(t.DefaultVal); exactValues.Add(t.MinVal); exactValues.Add(t.MaxVal);
                    NoteAbs(t.DefaultVal); NoteAbs(t.MinVal); NoteAbs(t.MaxVal);
                    break;
                case UnaryExpr u: WalkExpr(u.Operand); break;
                case BinaryExpr b:
                    WalkExpr(b.Left); WalkExpr(b.Right);
                    if (b.Left is LiteralExpr { Value: int or long } li && b.Right is LiteralExpr { Value: double or float })
                        NoteAbs(Convert.ToDouble(li.Value, CultureInfo.InvariantCulture));
                    if (b.Right is LiteralExpr { Value: int or long } ri && b.Left is LiteralExpr { Value: double or float })
                        NoteAbs(Convert.ToDouble(ri.Value, CultureInfo.InvariantCulture));
                    break;
                case CallExpr c: foreach (var a in c.Args) WalkExpr(a); break;
                case MemberExpr m: WalkExpr(m.Target); break;
                case SetLiteralExpr s: foreach (var x in s.Elements) WalkExpr(x); break;
            }
        }

        var msgByName = spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        var decByName = spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        var extByName = spec.ExternFunctions.ToDictionary(e => e.Name, StringComparer.Ordinal);
        var floatFieldNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in spec.Messages)
            foreach (var f in m.Fields)
                if (TypeOfDecl(f.TypeName).Kind == VKind.Fix) floatFieldNames.Add(f.Name);
        foreach (var e in spec.ExternFunctions)
            if (TypeOfDecl(e.ReturnType).Kind == VKind.Fix) floatFieldNames.Add(e.Name);
        foreach (var t in spec.Tools)
            foreach (var op in t.OpDecls)
                if (TypeOfDecl(op.ReturnType).Kind == VKind.Fix) floatFieldNames.Add(op.Name);
        foreach (var rt in spec.RoleTaskDecls)
            foreach (var rf in rt.ResponseFields)
                if (TypeOfDecl(rf.TypeName).Kind == VKind.Fix) floatFieldNames.Add(rf.Name);
        // `Msg.field` bounds: message names can themselves contain dots (library aliases).
        bool IsQualifiedFloat(string bound)
        {
            int dot = bound.LastIndexOf('.');
            if (dot <= 0) return false;
            var (owner, field) = (bound[..dot], bound[(dot + 1)..]);
            return spec.Messages.Any(m => m.Name == owner && m.Fields.Any(f => f.Name == field && TypeOfDecl(f.TypeName).Kind == VKind.Fix))
                || spec.RoleTaskDecls.Any(rt => rt.Name == owner && rt.ResponseFields.Any(f => f.Name == field && TypeOfDecl(f.TypeName).Kind == VKind.Fix));
        }

        void NoteIntPromoted(Expr e)
        {
            if (e is LiteralExpr { Value: int or long } l)
                NoteAbs(Convert.ToDouble(l.Value, CultureInfo.InvariantCulture));
            else if (e is UnaryExpr { Op: "-", Operand: LiteralExpr { Value: int or long } ul })
                NoteAbs(Convert.ToDouble(ul.Value, CultureInfo.InvariantCulture));
        }

        void WalkStmts(ActorDecl actor, IEnumerable<ActorStmt> stmts)
        {
            var floatState = actor.StateFields.Where(f => TypeOfDecl(f.TypeName).Kind == VKind.Fix).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var s in stmts)
            {
                switch (s)
                {
                    case RequireStmt r: WalkExpr(r.Condition); break;
                    case StashUntilStmt su: WalkExpr(su.Condition); break;
                    case AssignStmt a:
                        WalkExpr(a.Value);
                        if (floatState.Contains(a.TargetField)) NoteIntPromoted(a.Value);
                        break;
                    case LetJudgeStmt lj: foreach (var a in lj.Args) WalkExpr(a); break;
                    case LetDecideStmt ld:
                        for (int i = 0; i < ld.Args.Count; i++)
                        {
                            WalkExpr(ld.Args[i]);
                            if (decByName.TryGetValue(ld.DecisionName, out var dec) && i < dec.Params.Count && TypeOfDecl(dec.Params[i].TypeName).Kind == VKind.Fix)
                                NoteIntPromoted(ld.Args[i]);
                        }
                        break;
                    case LetExternStmt le:
                        for (int i = 0; i < le.Args.Count; i++)
                        {
                            WalkExpr(le.Args[i]);
                            if (extByName.TryGetValue(le.ExternName, out var ext) && i < ext.Params.Count && TypeOfDecl(ext.Params[i].TypeName).Kind == VKind.Fix)
                                NoteIntPromoted(le.Args[i]);
                        }
                        break;
                    case LetCallStmt lc: foreach (var a in lc.Args) WalkExpr(a); break;
                    case EmitStmt em:
                        for (int i = 0; i < em.Args.Count; i++)
                        {
                            WalkExpr(em.Args[i]);
                            if (msgByName.TryGetValue(em.MsgType, out var md) && i < md.Fields.Count && TypeOfDecl(md.Fields[i].TypeName).Kind == VKind.Fix)
                                NoteIntPromoted(em.Args[i]);
                        }
                        break;
                    case IfStmt ifs:
                        WalkExpr(ifs.Condition);
                        WalkStmts(actor, ifs.ThenBranch);
                        WalkStmts(actor, ifs.ElseBranch);
                        break;
                }
            }
        }

        foreach (var a in spec.Actors)
        {
            foreach (var sf in a.StateFields)
            {
                WalkExpr(sf.DefaultValue);
                if (TypeOfDecl(sf.TypeName).Kind == VKind.Fix) NoteIntPromoted(sf.DefaultValue);
            }
            foreach (var h in a.Handlers) WalkStmts(a, h.Body);
        }

        bool hasUtility = false;
        foreach (var d in spec.Decisions)
        {
            foreach (var r in d.Rows) { WalkExpr(r.Condition); WalkExpr(r.Result); }
            if (d.Utility is not null)
            {
                hasUtility = true;
                foreach (var c in d.Utility.HardConstraints) WalkExpr(c);
                foreach (var t in d.Utility.Terms)
                {
                    WalkExpr(t.ValueExpr);
                    exactValues.Add(t.Weight); exactValues.Add(t.MinVal); exactValues.Add(t.MaxVal);
                    NoteAbs(t.Weight); NoteAbs(t.MinVal); NoteAbs(t.MaxVal);
                }
            }
        }
        foreach (var e in spec.ExternFunctions)
        {
            WalkExpr(e.Ensures);
            if (TypeOfDecl(e.ReturnType).Kind == VKind.Fix)
            {
                if (e.Ensures is not null && (!verify.Bounds.TryGetValue(e.Name, out var pinned) || pinned.Count == 0))
                    needCentsMultiple = true;
                foreach (var v in domains.ExternReturnDomain(e, e.Name))
                    if (ExprEvaluator.IsNumeric(v)) { var d = ExprEvaluator.ToDouble(v); domainValues.Add(d); NoteAbs(d); }
            }
        }
        foreach (var t in spec.Tools)
            foreach (var op in t.OpDecls)
                if (TypeOfDecl(op.ReturnType).Kind == VKind.Fix)
                    foreach (var v in domains.ToolReturnDomain(t.Name, op.Name, op.ReturnType))
                        if (ExprEvaluator.IsNumeric(v)) { var d = ExprEvaluator.ToDouble(v); domainValues.Add(d); NoteAbs(d); }

        foreach (var p in verify.Invariants.Concat(verify.Temporals))
        {
            WalkExpr(p.Predicate);
            if (string.Equals(p.TargetCollection, "__global__", StringComparison.Ordinal))
                needCentsMultiple = true;
        }
        foreach (var (k, vals) in verify.Bounds)
        {
            bool isFloatBound = TypeOfDecl(k).Kind == VKind.Fix || floatFieldNames.Contains(k) || IsQualifiedFloat(k);
            foreach (var v in vals)
            {
                if (v is double or float)
                {
                    var d = ExprEvaluator.ToDouble(v);
                    exactValues.Add(d); NoteAbs(d);
                }
                else if (isFloatBound && ExprEvaluator.IsNumeric(v))
                {
                    var d = ExprEvaluator.ToDouble(v);
                    exactValues.Add(d); NoteAbs(d);
                }
            }
        }

        foreach (var (mn, target) in verify.InputRoutes(spec))
        {
            if (!msgByName.TryGetValue(mn, out var md)) continue;
            foreach (var f in md.Fields)
            {
                if (TypeOfDecl(f.TypeName).Kind != VKind.Fix) continue;
                foreach (var v in domains.MessageFieldDomain(md, f, target))
                    if (ExprEvaluator.IsNumeric(v)) { var d = ExprEvaluator.ToDouble(v); domainValues.Add(d); NoteAbs(d); }
            }
        }
        foreach (var rt in spec.RoleTaskDecls)
            foreach (var rf in rt.ResponseFields)
                if (TypeOfDecl(rf.TypeName).Kind == VKind.Fix)
                    foreach (var v in domains.RoleTaskFieldDomain(rt, rf))
                        if (ExprEvaluator.IsNumeric(v)) { var d = ExprEvaluator.ToDouble(v); domainValues.Add(d); NoteAbs(d); }
        foreach (var j in spec.Judges)
        {
            foreach (var q in j.Questions)
            {
                IEnumerable<double> samples = q switch
                {
                    NoulQuestion nq => domains.JudgeProbabilitySamples(j.Name, nq.Name, nq.Name),
                    ChoiceQuestion cq => domains.JudgeProbabilitySamples(j.Name, $"{cq.Name}.confidence", "confidence"),
                    ScoreQuestion sq => domains.JudgeProbabilitySamples(j.Name, $"{sq.Name}.confidence", "confidence"),
                    _ => []
                };
                foreach (var s in samples) { domainValues.Add(s); NoteAbs(s); }
            }
        }
        foreach (var t in OrgModelChecker.CollectActiveDecisionTunables(spec))
            foreach (var v in domains.TunableDomain(t.DecisionName, t.Index, t.Expr))
            {
                domainValues.Add(v);
                NoteAbs(v);
            }

        int maxPow2 = 0, maxPow5 = 0;
        if (hasUtility) { maxPow2 = Math.Max(maxPow2, 3); maxPow5 = Math.Max(maxPow5, 3); }
        if (needCentsMultiple) { maxPow2 = Math.Max(maxPow2, 2); maxPow5 = Math.Max(maxPow5, 2); }

        foreach (var v in exactValues)
        {
            if (TryExactDenom(v, out int p2, out int p5) && p2 <= 12 && p5 <= 12)
            {
                maxPow2 = Math.Max(maxPow2, p2);
                maxPow5 = Math.Max(maxPow5, p5);
            }
        }
        foreach (var v in domainValues)
        {
            if (TryExactDenom(v, out int p2, out int p5) && p2 <= 12 && p5 <= 12)
            {
                maxPow2 = Math.Max(maxPow2, p2);
                maxPow5 = Math.Max(maxPow5, p5);
            }
            else if (!double.IsNaN(v) && !double.IsInfinity(v))
            {
                // Derived domain midpoints (e.g. (0.999999 + 1.0) / 2 = 0.9999994999999999) may carry binary64
                // noise in the 16th digit; use the 15-digit decimal as a scale hint (ScaleDomain still checks exactness).
                try
                {
                    if (TryExactDenom((double)(decimal)v, out int hp2, out int hp5) && hp2 <= 12 && hp5 <= 12)
                    {
                        maxPow2 = Math.Max(maxPow2, hp2);
                        maxPow5 = Math.Max(maxPow5, hp5);
                    }
                }
                catch (OverflowException) { }
            }
        }

        long scale;
        try
        {
            checked { scale = PowInt(2, maxPow2) * PowInt(5, maxPow5); }
            if (scale > FloatEncoding.MaxPairScale) scale = FloatEncoding.MaxPairScale;
        }
        catch (OverflowException)
        {
            scale = FloatEncoding.MaxPairScale;
        }

        // Single 32-bit int mode when scale <= 10^9 and maxAbs * scale leaves 8x headroom for arithmetic.
        bool fitsSingle = scale <= FloatEncoding.MaxSingleIntScale;
        if (fitsSingle)
        {
            try { fitsSingle = TryToExactDecimal(maxAbs, out var maxDec) && maxDec * scale <= int.MaxValue / 8; }
            catch (OverflowException) { fitsSingle = false; }
        }
        if (fitsSingle)
            return new FloatEncoding(scale, UsePairs: false, OddScale: PowInt(5, maxPow5), RoundingMargin: 0);

        // Pair mode requires PairRadix % scale == 0 or scale % PairRadix == 0 for exact Int -> Pair conversion.
        int pairPow2 = maxPow2, pairPow5 = maxPow5;
        if (pairPow2 > 9 || pairPow5 > 9)
        {
            pairPow2 = Math.Max(pairPow2, 9);
            pairPow5 = Math.Max(pairPow5, 9);
        }
        long pairScale;
        try
        {
            checked { pairScale = PowInt(2, pairPow2) * PowInt(5, pairPow5); }
            if (pairScale > FloatEncoding.MaxPairScale) { pairScale = FloatEncoding.MaxPairScale; pairPow5 = 12; }
        }
        catch (OverflowException)
        {
            pairScale = FloatEncoding.MaxPairScale;
            pairPow5 = 12;
        }
        // Conservative binary64 rounding uncertainty in scaled units when maxAbs * pairScale approaches 2^52 (~4.5e15):
        // at 1e-14 (~45x ULP), any absorbed increment like `1e8 + 1e-9 <= 1e8` falls within the margin and is refused.
        long roundingMargin = 0;
        try
        {
            if (TryToExactDecimal(maxAbs, out var maxDec2))
            {
                decimal scaledMax = maxDec2 * pairScale;
                if (scaledMax >= 100_000_000_000_000m)
                    roundingMargin = (long)Math.Ceiling(scaledMax * 1e-14m);
            }
        }
        catch (OverflowException) { roundingMargin = 1; }
        return new FloatEncoding(pairScale, UsePairs: true, OddScale: PowInt(5, Math.Min(pairPow5, 12)), RoundingMargin: roundingMargin);
    }

    /// <summary>
    /// Where a `Float` value may carry binary64 rounding that TLA+'s exact decimals don't have: per-actor state fields,
    /// message fields, decision parameters and decision results that ever receive an expression involving `+` or `-`,
    /// directly or through locals, state fields, message fields, decision arguments or decision results (a fixpoint over
    /// the whole spec).
    /// </summary>
    private sealed record FloatRoundingFlow(
        Dictionary<string, HashSet<string>> StateFields,
        Dictionary<string, HashSet<string>> MsgFields,
        Dictionary<string, HashSet<string>> DecisionParams,
        HashSet<string> DecisionResults);

    private static FloatRoundingFlow CollectFloatRounding(OrgSpec spec)
    {
        static bool ContainsAddSub(Expr e) => e switch
        {
            BinaryExpr { Op: "+" or "-" } => true,
            BinaryExpr b => ContainsAddSub(b.Left) || ContainsAddSub(b.Right),
            UnaryExpr u => ContainsAddSub(u.Operand),
            CallExpr c => c.Args.Any(ContainsAddSub),
            _ => false
        };
        static bool MentionsAny(Expr e, HashSet<string> names, HashSet<string>? param, HashSet<string>? paramMembers) => e switch
        {
            IdentExpr id => names.Contains(id.Name),
            BinaryExpr b => MentionsAny(b.Left, names, param, paramMembers) || MentionsAny(b.Right, names, param, paramMembers),
            UnaryExpr u => MentionsAny(u.Operand, names, param, paramMembers),
            CallExpr c => c.Args.Any(a => MentionsAny(a, names, param, paramMembers)),
            MemberExpr { Target: IdentExpr t } m when param is not null && param.Contains(t.Name) => paramMembers is not null && paramMembers.Contains(m.Member),
            MemberExpr m => MentionsAny(m.Target, names, param, paramMembers),
            _ => false
        };
        // The message parameter and every local copied from it (`let copy = q`), flow-insensitively.
        static HashSet<string> MsgAliases(ActorHandler h)
        {
            var set = new HashSet<string>(StringComparer.Ordinal) { h.ParamName };
            bool grew;
            do
            {
                grew = false;
                void Walk(IEnumerable<ActorStmt> stmts)
                {
                    foreach (var st in stmts)
                    {
                        if (st is AssignStmt { Value: IdentExpr src } asn && set.Contains(src.Name)) grew |= set.Add(asn.TargetField);
                        else if (st is IfStmt ifs) { Walk(ifs.ThenBranch); Walk(ifs.ElseBranch); }
                    }
                }
                Walk(h.Body);
            } while (grew);
            return set;
        }
        static bool Add(Dictionary<string, HashSet<string>> map, string owner, string name)
        {
            if (!map.TryGetValue(owner, out var set)) map[owner] = set = new HashSet<string>(StringComparer.Ordinal);
            return set.Add(name);
        }

        var flow = new FloatRoundingFlow(new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        var msgByName = spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        var decByName = spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        bool changed;
        do
        {
            changed = false;
            foreach (var d in spec.Decisions)
            {
                if (TypeOfDecl(d.ReturnType).Kind != VKind.Fix) continue;
                var dirtyParams = flow.DecisionParams.GetValueOrDefault(d.Name) ?? [];
                bool resultDirty = d.Rows.Any(r => ContainsAddSub(r.Result) || MentionsAny(r.Result, dirtyParams, null, null))
                    || d.Utility is { } u && u.Terms.Any(t => ContainsAddSub(t.ValueExpr) || MentionsAny(t.ValueExpr, dirtyParams, null, null));
                if (resultDirty) changed |= flow.DecisionResults.Add(d.Name);
            }
            foreach (var a in spec.Actors)
            {
                var floatFields = a.StateFields.Where(f => TypeOfDecl(f.TypeName).Kind == VKind.Fix).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
                foreach (var h in a.Handlers)
                {
                    var paramMembers = flow.MsgFields.GetValueOrDefault(h.MsgType);
                    var dirtyState = flow.StateFields.GetValueOrDefault(a.Name) ?? [];
                    var msgAliases = MsgAliases(h);
                    bool Dirty(Expr e, HashSet<string> dirtyLocals) =>
                        ContainsAddSub(e) || MentionsAny(e, dirtyState, msgAliases, paramMembers) || MentionsAny(e, dirtyLocals, msgAliases, paramMembers);
                    void Scan(IEnumerable<ActorStmt> stmts, HashSet<string> dirtyLocals)
                    {
                        foreach (var s in stmts)
                        {
                            switch (s)
                            {
                                case AssignStmt asn:
                                {
                                    bool rhsDirty = Dirty(asn.Value, dirtyLocals);
                                    if (floatFields.Contains(asn.TargetField))
                                    {
                                        if (rhsDirty) changed |= Add(flow.StateFields, a.Name, asn.TargetField);
                                    }
                                    else if (!a.StateFields.Any(f => f.Name == asn.TargetField))
                                    {
                                        if (rhsDirty) dirtyLocals.Add(asn.TargetField);
                                        else dirtyLocals.Remove(asn.TargetField);
                                    }
                                    break;
                                }
                                case EmitStmt em when msgByName.TryGetValue(em.MsgType, out var md):
                                    for (int i = 0; i < em.Args.Count && i < md.Fields.Count; i++)
                                        if (TypeOfDecl(md.Fields[i].TypeName).Kind == VKind.Fix && Dirty(em.Args[i], dirtyLocals))
                                            changed |= Add(flow.MsgFields, md.Name, md.Fields[i].Name);
                                    break;
                                case LetDecideStmt ld when decByName.TryGetValue(ld.DecisionName, out var dec):
                                    for (int i = 0; i < ld.Args.Count && i < dec.Params.Count; i++)
                                        if (TypeOfDecl(dec.Params[i].TypeName).Kind == VKind.Fix && Dirty(ld.Args[i], dirtyLocals))
                                            changed |= Add(flow.DecisionParams, dec.Name, dec.Params[i].Name);
                                    if (flow.DecisionResults.Contains(dec.Name)) dirtyLocals.Add(ld.VarName);
                                    else dirtyLocals.Remove(ld.VarName);
                                    break;
                                case IfStmt ifs:
                                {
                                    var thenDirty = new HashSet<string>(dirtyLocals, StringComparer.Ordinal);
                                    var elseDirty = new HashSet<string>(dirtyLocals, StringComparer.Ordinal);
                                    Scan(ifs.ThenBranch, thenDirty);
                                    Scan(ifs.ElseBranch, elseDirty);
                                    dirtyLocals.UnionWith(thenDirty);
                                    dirtyLocals.UnionWith(elseDirty);
                                    break;
                                }
                            }
                        }
                    }
                    Scan(h.Body, new HashSet<string>(StringComparer.Ordinal));
                }
            }
        } while (changed);
        return flow;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<OrgSpec, System.Runtime.CompilerServices.ConditionalWeakTable<VerifyDecl, HashSet<double>>> ConstantsCache = new();

    /// <summary>Every numeric literal, tunable value and bound value in the spec (the values comparisons can single out).</summary>
    private static HashSet<double> SpecNumericConstants(OrgSpec spec, VerifyDecl verify) =>
        ConstantsCache.GetValue(spec, _ => new()).GetValue(verify, _ =>
        {
            var set = new HashSet<double>();
            void Walk(Expr? e)
            {
                switch (e)
                {
                    case LiteralExpr { Value: int or long or double or float } l: set.Add(Convert.ToDouble(l.Value, CultureInfo.InvariantCulture)); break;
                    case TunableExpr t: set.Add(t.DefaultVal); set.Add(t.MinVal); set.Add(t.MaxVal); break;
                    case UnaryExpr u: Walk(u.Operand); break;
                    case BinaryExpr b: Walk(b.Left); Walk(b.Right); break;
                    case CallExpr c: foreach (var a in c.Args) Walk(a); break;
                    case MemberExpr m: Walk(m.Target); break;
                    case SetLiteralExpr s: foreach (var x in s.Elements) Walk(x); break;
                }
            }
            void WalkStmts(IEnumerable<ActorStmt> stmts)
            {
                foreach (var s in stmts)
                {
                    switch (s)
                    {
                        case RequireStmt r: Walk(r.Condition); break;
                        case StashUntilStmt su: Walk(su.Condition); break;
                        case AssignStmt a: Walk(a.Value); break;
                        case LetJudgeStmt lj: lj.Args.ToList().ForEach(Walk); break;
                        case LetDecideStmt ld: ld.Args.ToList().ForEach(Walk); break;
                        case LetExternStmt le: le.Args.ToList().ForEach(Walk); break;
                        case LetCallStmt lc: lc.Args.ToList().ForEach(Walk); break;
                        case EmitStmt em: em.Args.ToList().ForEach(Walk); break;
                        case IfStmt ifs: Walk(ifs.Condition); WalkStmts(ifs.ThenBranch); WalkStmts(ifs.ElseBranch); break;
                    }
                }
            }
            foreach (var a in spec.Actors)
            {
                foreach (var sf in a.StateFields) Walk(sf.DefaultValue);
                foreach (var h in a.Handlers) WalkStmts(h.Body);
            }
            foreach (var d in spec.Decisions)
            {
                foreach (var r in d.Rows) { Walk(r.Condition); Walk(r.Result); }
                if (d.Utility is not null)
                {
                    d.Utility.HardConstraints.ToList().ForEach(Walk);
                    foreach (var t in d.Utility.Terms) { Walk(t.ValueExpr); set.Add(t.MinVal); set.Add(t.MaxVal); }
                }
            }
            foreach (var e in spec.ExternFunctions) Walk(e.Ensures);
            foreach (var p in verify.Invariants.Concat(verify.Temporals)) Walk(p.Predicate);
            foreach (var vals in verify.Bounds.Values)
                foreach (var v in vals)
                    if (ExprEvaluator.IsNumeric(v)) set.Add(ExprEvaluator.ToDouble(v));
            return set;
        });

    private static string RenderLiteral(object? value, FloatEncoding enc) => value switch
    {
        null => NullValue,
        bool b => b ? "TRUE" : "FALSE",
        string s => Quote(s),
        int i => IntLit(i),
        long l => IntLit(CheckTlcInt(l, $"integer literal {l}")),
        double d => enc.FormatExact(d, "Float literal"),
        _ => Quote(value.ToString() ?? "")
    };

    private static List<Dictionary<string, string>> EnumerateTlaPayloads(
        MsgDecl mdecl,
        VerifyDecl verify,
        OrgSpec spec,
        ITlaValueDomains domains,
        FloatEncoding enc,
        string? targetActor = null)
    {
        var list = new List<Dictionary<string, string>> { new(StringComparer.Ordinal) };
        foreach (var f in mdecl.Fields)
        {
            var dom = DomainForField(mdecl, f, verify, spec, domains, enc, targetActor);
            var next = new List<Dictionary<string, string>>();
            foreach (var partial in list)
            {
                foreach (var v in dom)
                {
                    var copy = new Dictionary<string, string>(partial, StringComparer.Ordinal) { [f.Name] = v };
                    next.Add(copy);
                }
            }
            list = next;
        }
        return list;
    }

    /// <summary>
    /// Payload field domain: by default the BFS checker's (derived values, with bounds on Bool/enum/Hash fields merged
    /// into the type's values; Id fields range over the verified key universe).
    /// </summary>
    private static List<string> DomainForField(MsgDecl msg, FieldDecl f, VerifyDecl verify, OrgSpec spec, ITlaValueDomains domains, FloatEncoding enc, string? targetActor = null) =>
        FormatDomain(Checked(() => domains.MessageFieldDomain(msg, f, targetActor)), f.TypeName, $"domain of {msg.Name}.{f.Name}", spec, verify, enc);

    private static List<string> DomainForToolReturn(string toolName, string opName, string returnType, EmitEnv env) =>
        FormatDomain(Checked(() => env.Domains.ToolReturnDomain(toolName, opName, returnType)), returnType, $"domain of {toolName}.{opName}", env.Spec, env.Verify, env.FloatEnc);

    private static List<string> DomainForExternReturn(ExternFnDecl? extDecl, string fnName, string returnType, EmitEnv env) =>
        FormatDomain(Checked(() => env.Domains.ExternReturnDomain(extDecl, fnName)), returnType, $"domain of {fnName}", env.Spec, env.Verify, env.FloatEnc);

    private static List<string> ExtractSetValues(VerifyDecl verify, string key, List<string> fallback, string typeName)
    {
        if (verify.Bounds.TryGetValue(key, out var vals) && vals.Count > 0)
            return vals.Select(v => FormatBoundValueForType(v, typeName, FloatEncoding.Default)).ToList();
        return fallback;
    }

    private static int ExtractIntBound(VerifyDecl verify, string key, int fallback)
    {
        if (verify.Bounds.TryGetValue(key, out var vals) && vals.Count > 0)
            return Convert.ToInt32(vals[0], CultureInfo.InvariantCulture);
        return fallback;
    }

    /// <summary>
    /// TLA+ literals for a value domain of a declared type: Float values at <paramref name="enc"/>'s scale (see
    /// <see cref="ScaleDomain"/>), Int values as is (a fractional value in an Int domain has no exact representation).
    /// </summary>
    /// <summary>A value domain, with a type the bounded checker cannot enumerate reported as an emission error.</summary>
    private static IReadOnlyList<object> Checked(Func<IReadOnlyList<object>> domain)
    {
        try { return domain(); }
        catch (OrgModelChecker.ExpansionException ex) { throw new TlaEmitException(ex.Message); }
    }

    private static List<string> FormatDomain(IEnumerable<object> values, string typeName, string what, OrgSpec spec, VerifyDecl verify, FloatEncoding enc)
    {
        // An absent optional field is null. Snowcat-typed modules have no untyped null: a string slot holds the
        // reserved null string, and any other slot cannot be absent, so such a domain is refused rather than narrowed.
        var all = values.ToList();
        var list = all.Where(v => v is not null).ToList();
        bool hasNull = all.Count > list.Count;
        if (hasNull && !nullIsModelValue && TypeOfDecl(typeName).Kind != VKind.Str)
            throw new TlaEmitException($"{what} includes null (an absent `{typeName}`), which a Snowcat-typed module can only represent for string values. Use the TLC backend (`--backend tlc`), which explores null.");
        var nulls = hasNull ? new List<string> { NullValue } : [];
        if (TypeOfDecl(typeName).Kind == VKind.Fix && list.All(ExprEvaluator.IsNumeric))
            return [.. ScaleDomain(list.Select(ExprEvaluator.ToDouble), enc, what, spec, verify), .. nulls];
        if (TypeOfDecl(typeName).Kind == VKind.Int)
            return [.. list.Select(v => v is double or float && ExprEvaluator.ToDouble(v) is var d && d != Math.Floor(d)
                ? throw new TlaEmitException($"{what} contains {FormatNumber(d)}, which is not an Int.")
                : FormatBoundValueForType(v, typeName, enc)), .. nulls];
        return [.. list.Select(v => FormatBoundValueForType(v, typeName, enc)), .. nulls];
    }

    private static string FormatBoundValueForType(object v, string typeName, FloatEncoding enc) => v switch
    {
        bool b => b ? "TRUE" : "FALSE",
        int or long when TypeOfDecl(typeName).Kind == VKind.Fix => enc.FormatExact(Convert.ToDouble(v, CultureInfo.InvariantCulture), "bound value"),
        // An Id, Str or enum slot holds strings: the runtime keys and compares a number there by its string form.
        int or long or double or float when typeName.Length > 0 && TypeOfDecl(typeName).Kind == VKind.Str => Quote(Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""),
        int or long => IntLit(CheckTlcInt(Convert.ToInt64(v, CultureInfo.InvariantCulture), $"bound value {v}")),
        double or float when TypeOfDecl(typeName).Kind == VKind.Int => IntLit(CheckTlcInt((decimal)Convert.ToDouble(v, CultureInfo.InvariantCulture), $"bound value {v}")),
        double or float => enc.FormatExact(Convert.ToDouble(v, CultureInfo.InvariantCulture), "bound value"),
        string s => Quote(s),
        IReadOnlyDictionary<string, object?> dict =>
            "[" + string.Join(", ", dict.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key} |-> {FormatBoundValueForType(kv.Value ?? "", "", enc)}")) + "]",
        System.Collections.IList seq =>
            "<<" + string.Join(", ", seq.Cast<object?>().Select(x => FormatBoundValueForType(x ?? "", "", enc))) + ">>",
        IEnumerable<string> set =>
            "{" + string.Join(", ", set.Order(StringComparer.Ordinal).Select(Quote)) + "}",
        _ => Quote(v.ToString() ?? "")
    };

    /// <summary>
    /// A TLA+ string literal holding exactly <paramref name="s"/> (modules are UTF-8, and TLC runs with UTF-8 file
    /// encoding, so non-ASCII characters keep their identity and length). A control character TLA+ has no escape for is
    /// refused rather than replaced.
    /// </summary>
    private static string Quote(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (var ch in s)
        {
            if (ch == '\\') sb.Append("\\\\");
            else if (ch == '"') sb.Append("\\\"");
            else if (ch == '\n') sb.Append("\\n");
            else if (ch == '\r') sb.Append("\\r");
            else if (ch == '\t') sb.Append("\\t");
            else if (ch == '\f') sb.Append("\\f");
            else if (ch < 32 || ch == 127)
                throw new TlaEmitException($"the string \"{s.Replace(ch.ToString(), $"\\u{(int)ch:X4}")}\" contains the control character U+{(int)ch:X4}, which a TLA+ string cannot hold; the TLA+ backend cannot represent it exactly. Use the BFS checker.");
            else sb.Append(ch);
        }
        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>The model value standing for null (it differs from every string, number and record).</summary>
    internal const string NullValue = "AoNull";

    /// <summary>An integer literal TLC can parse (it rejects <c>2147483648</c>, so <see cref="int.MinValue"/> is computed).</summary>
    private static string IntLit(long v) =>
        v == int.MinValue ? "(-2147483647 - 1)" : v.ToString(CultureInfo.InvariantCulture);

    private static string MapOp(string op) => op switch
    {
        "&&" => "/\\",
        "||" => "\\/",
        "==" => "=",
        "!=" => "#",
        "implies" => "=>",
        "in" => "\\in",
        "subset_of" => "\\subseteq",
        _ => op
    };
}
