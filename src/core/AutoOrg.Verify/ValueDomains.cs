using System.Globalization;
using System.Runtime.CompilerServices;
using AutoOrg.Core;

namespace AutoOrg.Verify;

/// <summary>
/// Auto-derives finite representative domains for every nondeterministic input the verifiers enumerate
/// (message payload fields, judge outputs, extern and tool returns).
/// <para>
/// A dataflow pass over the whole spec (handlers, decisions, invariants, temporals, extern `ensures`) groups values
/// that flow into each other (assignments, emit arguments, decision arguments, judge outputs, comparisons, arithmetic)
/// into equivalence classes and collects every literal and tunable endpoint each class is compared against.
/// Domains include the constants and representatives of the regions between them. Joint predicates and arithmetic
/// remain approximations, not universal proofs. Comparisons between two values with a
/// constant offset (`a > b + 5`) add the points where their difference (or sum) crosses it, `abs` comparisons add both
/// signs of the boundary, and `size`/`len`/`count` comparisons add strings of each compared length and its neighbours.
/// Values listed in `verify.bounds` are merged in for every field type (they can add representatives but never remove
/// derived ones or Bool/enum/Hash values); only `Id` key universes and extern/tool results use bounds as-is.
/// `AutoDomains: {false}` restores the legacy "bounds only" behavior for explicitly bounded fields.
/// </para>
/// </summary>
public sealed class ValueDomains
{
    public const string AutoDomainsBound = "AutoDomains";
    public const string ActorKeysBoundPrefix = VerifyDecl.ActorKeysBoundPrefix;
    public static string ActorKeysBound(string actorName) => $"{ActorKeysBoundPrefix}{actorName}";

    internal static bool UsesAutoDomains(VerifyDecl verify) =>
        !(verify.Bounds.TryGetValue(AutoDomainsBound, out var ad) && ad.Count > 0 && !ExprEvaluator.ToBool(ad[0]));

    private static readonly ConditionalWeakTable<OrgSpec, ConditionalWeakTable<VerifyDecl, ValueDomains>> Cache = new();

    public static ValueDomains For(OrgSpec spec, VerifyDecl verify) =>
        Cache.GetValue(spec, _ => new ConditionalWeakTable<VerifyDecl, ValueDomains>())
            .GetValue(verify, v => new ValueDomains(spec, v));

    private readonly OrgSpec _spec;
    private readonly VerifyDecl _verify;
    private readonly Dictionary<string, string> _parent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SortedSet<double>> _nums = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SortedSet<string>> _strs = new(StringComparer.Ordinal);
    // Literals that only flow into a class (assignments, emit args, defaults). They matter only when the class is
    // compared against another class, because then equality between the two can hinge on them.
    private readonly Dictionary<string, SortedSet<double>> _flowNums = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SortedSet<string>> _flowStrs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SortedSet<double>> _tunableDefaults = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _comparisonCounts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _relational = new(StringComparer.Ordinal);
    private readonly HashSet<string> _comparedValues = new(StringComparer.Ordinal);
    private readonly HashSet<string> _setFields = new(StringComparer.Ordinal);
    // Collections tested for membership of a non-literal value (`m.x in m.tags`), and values compared with `==`/`!=`
    // (which make list order observable); resolve with Find.
    private readonly HashSet<string> _valueMembership = new(StringComparer.Ordinal);
    private readonly HashSet<string> _equalityOperands = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<int>> _checkedEdges = new(StringComparer.Ordinal);
    // Per relational class: constant differences `d` (from `x op y + d`) and sums `s` (from `x op -y + s`) between two
    // of its members, which its domain must straddle (see ConstsOf).
    private readonly Dictionary<string, SortedSet<double>> _diffs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SortedSet<double>> _sums = new(StringComparer.Ordinal);
    // Per class root: the class of its `size`/`len`/`count`, whose constants become string lengths.
    private readonly Dictionary<string, string> _lenClass = new(StringComparer.Ordinal);
    private readonly HashSet<string> _equality = new(StringComparer.Ordinal);
    private readonly HashSet<string> _approx = new(StringComparer.Ordinal);
    // Constructs that made a class approximate (class key at the time, description); resolve with Find.
    private readonly List<(string Class, string Construct)> _gapSites = [];
    private readonly Dictionary<(string Decision, string Param), SortedSet<string>> _paramJudges = new();
    private readonly Dictionary<string, DecisionDecl> _decisions;
    private readonly Dictionary<string, string> _derived = new(StringComparer.Ordinal);
    private readonly List<string> _notes = [];
    private readonly List<string> _approximations = [];
    private readonly object _lock = new();

    /// <summary>True unless the verify block sets `AutoDomains: {false}`.</summary>
    public bool AutoDerive { get; }

    /// <summary>
    /// Whether any expression reads a `.status` member. When nothing does, judge cells with `status = "Uncertain"` are
    /// indistinguishable from the matching `Ok` cells and can be skipped.
    /// </summary>
    public bool JudgeStatusObserved { get; private set; }

    /// <summary>Human-readable approximation notes produced while deriving domains.</summary>
    public IReadOnlyList<string> Notes { get { lock (_lock) return _notes.ToList(); } }

    /// <summary>Domain approximation notes (excluding the `AutoDomains disabled` notice, which is recorded separately).</summary>
    public IReadOnlyList<string> ApproximationNotes { get { lock (_lock) return _approximations.ToList(); } }

    /// <summary>Whether a warning message is a domain approximation note produced by <see cref="ValueDomains"/>.</summary>
    public static bool IsApproximationNote(string warning) =>
        warning.StartsWith("Domain for '", StringComparison.Ordinal)
        || warning.StartsWith("Collection size for '", StringComparison.Ordinal)
        || warning.StartsWith("Set cardinality for '", StringComparison.Ordinal)
        || warning.StartsWith("Not enough distinct elements for a size-", StringComparison.Ordinal)
        || warning.StartsWith("Not enough distinct length-", StringComparison.Ordinal);

    /// <summary>Every domain handed out so far, keyed by its origin (e.g. `msg:Order.amount`).</summary>
    public IReadOnlyDictionary<string, string> DerivedDomains
    {
        get { lock (_lock) return new Dictionary<string, string>(_derived, StringComparer.Ordinal); }
    }

    private ValueDomains(OrgSpec spec, VerifyDecl verify)
    {
        _spec = spec;
        _verify = verify;
        _decisions = spec.Decisions.ToDictionary(d => d.Name, StringComparer.Ordinal);
        AutoDerive = UsesAutoDomains(verify);
        if (!AutoDerive)
            _notes.Add("AutoDomains disabled: explicitly bounded fields use only the listed `bounds` values, so the result only holds for those values.");
        Analyze();
    }

    // ---------------------------------------------------------------- public domain queries

    private readonly Dictionary<string, object> _memo = new(StringComparer.Ordinal);

    private T Memo<T>(string key, Func<T> compute) where T : class
    {
        lock (_lock)
        {
            if (_memo.TryGetValue(key, out var hit)) return (T)hit;
            var v = compute();
            _memo[key] = v;
            return v;
        }
    }

    public IReadOnlyList<object> MessageFieldDomain(MsgDecl msg, FieldDecl f, string? targetActor = null) =>
        Memo($"msg|{msg.Name}|{f.Name}|{f.TypeName}|{targetActor ?? ""}", () => ComputeMessageFieldDomain(msg, f, targetActor));

    public IReadOnlyList<object> RoleTaskFieldDomain(RoleTaskDecl task, RoleTaskResponseFieldDecl f) =>
        Memo($"rt|{task.Name}|{f.Name}|{f.TypeName}", () =>
        {
            var synthetic = new FieldDecl(f.Name, f.TypeName);
            var qualifiedBound = UserBound($"{task.Name}.{f.Name}");
            var baseDomain = ComputeMessageFieldDomain(new MsgDecl(task.Name, [synthetic]), synthetic, null);
            if (qualifiedBound is not { Count: > 0 }) return baseDomain;
            if (!AutoDerive) return qualifiedBound;
            var merged = new List<object>(baseDomain);
            foreach (var v in qualifiedBound)
                if (!merged.Any(x => Equals(x, v))) merged.Add(v);
            return merged;
        });

    public IReadOnlyList<double> TunableDomain(string decisionName, int index, TunableExpr tunable) =>
        Memo($"tun|{decisionName}|{index}", () => ComputeTunableDomain(decisionName, index, tunable));

    public IReadOnlyList<object> ExternReturnDomain(ExternFnDecl? ext, string fnName) =>
        Memo($"ext|{fnName}", () => ComputeExternReturnDomain(ext, fnName));

    public IReadOnlyList<object> ToolReturnDomain(string toolName, string opName, string returnType) =>
        Memo($"tool|{toolName}|{opName}|{returnType}", () => ComputeToolReturnDomain(toolName, opName, returnType));

    /// <summary>
    /// Representative probabilities for a judge output (`question` or `question.confidence`): exact thresholds
    /// reachable through dataflow, intervening regions and any additional tolerant equality cells.
    /// </summary>
    public IReadOnlyList<double> JudgeProbabilitySamples(string judgeName, string path, string legacyMemberName) =>
        Memo($"judge|{judgeName}|{path}|{legacyMemberName}", () => ComputeJudgeProbabilitySamples(judgeName, path, legacyMemberName));

    private IReadOnlyList<object> ComputeMessageFieldDomain(MsgDecl msg, FieldDecl f, string? targetActor)
    {
        var key = $"msg:{msg.Name}.{f.Name}";
        if (ExplicitActorKeyBound(f, targetActor) is { Count: > 0 } explicitKeys)
        {
            Record($"{key}->{targetActor}", explicitKeys);
            return explicitKeys;
        }
        var byName = UserBound(f.Name);
        // `Msg.field` bounds add values to one message's field only (and are how `--refine-domains` records its values).
        var byField = UserBound(QualifiedBound(msg.Name, f.Name));

        IReadOnlyList<object>? Scalar(string type)
        {
            var byType = UserBound(type);
            var user = Concat(Concat(byName, byType), byField);
            switch (type)
            {
                case "Int" or "Int64" or "Float" or "Double" or "Decimal":
                    return Numeric(key, type, user);
                case "Str":
                    return Strings(key, user, $"{f.Name}_val");
                case "Id":
                    // `Id` bounds are the verified key universe (same default as the TLA+ emitter's `Ids` constant).
                    return byName ?? byType ?? ["K1"];
            }
            // Like numeric and string bounds, bounds on Bool/enum/Hash fields add values but never remove any.
            if (!AutoDerive && user.Count > 0) return user;
            IReadOnlyList<object>? full = type == "Bool" ? [false, true] : TypeValues(type);
            return full is null ? null : Merge(full, user);
        }

        var result = Composite(key, f.TypeName, Scalar);
        if (result is null)
        {
            // Values listed for the field are explored as given; without them there is no value of the right type to try.
            var listed = Concat(Concat(byName, UserBound(f.TypeName)), byField);
            if (listed.Count == 0)
                throw Unsupported($"message field {msg.Name}.{f.Name}", f.TypeName, $"`{f.Name}: {{...}}`");
            result = listed;
        }
        Record(key, result);
        return result;
    }

    private IReadOnlyList<object> ComputeExternReturnDomain(ExternFnDecl? ext, string fnName)
    {
        var key = $"extret:{fnName}";
        // Bounds on an extern/tool return state the external system's contract (like `ensures`), so they are used as-is.
        var type = ext?.ReturnType ?? "Str";
        var result = UserBound(fnName) ?? Composite(key, type, t => ResultScalar(key, t, [], "extern_ok"))
            ?? throw Unsupported($"extern {fnName} result", type, $"`{fnName}: {{...}}`");
        Record(key, result);
        return result;
    }

    private IReadOnlyList<object> ComputeToolReturnDomain(string toolName, string opName, string returnType)
    {
        var key = $"toolret:{toolName}.{opName}";
        var result = UserBound(opName) ?? Composite(key, returnType, t => ResultScalar(key, t, ["Passed", "Failed"], $"{opName}_other"))
            ?? throw Unsupported($"tool {toolName}.{opName} result", returnType, $"`{opName}: {{...}}`");
        Record(key, result);
        return result;
    }

    /// <summary>Values of a scalar external result (or collection element) type; null for a type without a finite domain.</summary>
    private IReadOnlyList<object>? ResultScalar(string key, string type, IReadOnlyList<object> strings, string otherValue) => type switch
    {
        "Int" or "Int64" or "Float" or "Double" or "Decimal" => Numeric(key, type, []),
        "Bool" => [false, true],
        "Str" => Strings(key, strings, otherValue),
        _ => TypeValues(type)
    };

    private static OrgModelChecker.ExpansionException Unsupported(string subject, string type, string bound) =>
        new($"The {subject} has type `{type}`, which the bounded checker cannot enumerate. List its values in `bounds` ({bound}) to check them.", "Unsupported");

    private static List<object> Merge(IReadOnlyList<object> full, IReadOnlyList<object> user)
    {
        var merged = full.ToList();
        foreach (var u in user)
            if (!merged.Any(m => Equals(m, u) || string.Equals(m?.ToString(), u.ToString(), StringComparison.Ordinal))) merged.Add(u);
        return merged;
    }

    /// <summary>
    /// The domain of a possibly optional or collection type: `T?`/`Option&lt;T&gt;` adds null to the values of `T`, and
    /// `Set&lt;T&gt;`/`List&lt;T&gt;` builds collections (in the runtime representation) from the element values
    /// <paramref name="scalar"/> gives for `T`. Null when some part of the type has no finite domain.
    /// </summary>
    private IReadOnlyList<object>? Composite(string key, string type, Func<string, IReadOnlyList<object>?> scalar)
    {
        type = type.Trim();
        if (OrgFile.IsOptionalType(type))
        {
            if (Composite(key, OrgFile.UnwrapOptionalType(type), scalar) is not { } inner) return null;
            return inner.Contains(null!) ? inner : [.. inner, null!];
        }
        if (OrgFile.IsFileListType(type))
        {
            // Lists of distinct synthetic files at every compared size (`size(m.files) == 2`).
            if (scalar(type) is not { } files) return null;
            var sized = ComparedSizes(key).Select(n => (object)Enumerable.Range(1, n).Select(i => (object?)OrgFile.Synthetic(i)).ToList());
            return [.. files, .. sized];
        }
        if (CollectionElement(type) is not { } element) return scalar(type);
        // Nested collections and optional elements have no runtime coercion the checker could mirror.
        if (OrgFile.IsOptionalType(element) || CollectionElement(element) is not null || OrgFile.IsFileListType(element)) return null;
        return scalar(element) is { } elements ? Collections(key, type, element, elements) : null;
    }

    /// <summary>Whether a (possibly optional) type is `Set&lt;T&gt;` or `List&lt;T&gt;`.</summary>
    private static bool IsCollectionType(string? type) =>
        type is not null && CollectionElement(OrgFile.UnwrapOptionalType(type).Trim()) is not null;

    /// <summary>The element type of `Set&lt;T&gt;` or `List&lt;T&gt;`, else null.</summary>
    private static string? CollectionElement(string type)
    {
        foreach (var generic in new[] { "Set<", "List<" })
            if (type.Length > generic.Length + 1 && type.StartsWith(generic, StringComparison.Ordinal) && type[^1] == '>')
                return type[generic.Length..^1].Trim();
        return null;
    }

    /// <summary>Most fresh elements a collection domain generates to reach a compared size.</summary>
    private const int MaxCollectionSize = 256;

    /// <summary>Most members whose every combination (2^n subsets) a collection domain enumerates.</summary>
    internal const int MaxCollectionSubsetMembers = 8;

    /// <summary>Most collections one collection domain may contain.</summary>
    internal const int MaxCollectionCandidates = 4096;

    /// <summary>
    /// Representative collections over <paramref name="elements"/>: the empty collection, a singleton of every element,
    /// every subset of the compared members (`"admin" in m.tags && "user" in m.tags`; for Bool, enum and other finite
    /// element types small enough, every subset of all values), and each of those subsets filled up to every size the
    /// spec compares (`size(m.tags) == 2`) and its neighbours. Sets are filled with distinct other elements; lists may
    /// also repeat elements. A membership test of another value makes every element a member, and a list compared with
    /// `==`/`!=` also gets every ordering and member sequence. A domain whose subsets or collections exceed the
    /// exploration limits fails closed.
    /// </summary>
    private IReadOnlyList<object> Collections(string key, string type, string elementType, IReadOnlyList<object> elements)
    {
        var root = Find(key);
        bool isSet = type.StartsWith("Set<", StringComparison.Ordinal);
        string Canon(object? v) => v switch
        {
            null => "",
            IFormattable fmt => fmt.ToString(null, CultureInfo.InvariantCulture),
            _ => v.ToString() ?? ""
        };
        var distinct = new List<object>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in elements)
            if (e is not null && seen.Add(Canon(e))) distinct.Add(e);

        var (nums, strs) = ConstsOf(key);
        bool IsCompared(object e) => e is string s ? strs.Contains(s) : ExprEvaluator.IsNumeric(e) && nums.Contains(ExprEvaluator.ToDouble(e));
        bool unbounded = elementType is "Int" or "Int64" or "Float" or "Double" or "Decimal" or "Str";
        // Members of finite element types (Bool, enums) are not always recorded as compared (`true in m.flags`), so
        // their combinations are enumerated outright when there are few enough. A membership test of another value
        // (`m.x in m.tags`) can hold for any element, so then every element value is a member.
        bool valueMembership = _valueMembership.Any(k => Find(k) == root);
        var members = (!unbounded && distinct.Count <= MaxCollectionSubsetMembers) || valueMembership
            ? distinct.ToList()
            : distinct.Where(IsCompared).ToList();
        if (members.Count > MaxCollectionSubsetMembers)
            throw new OrgModelChecker.ExpansionException(
                valueMembership
                    ? $"The collection '{key}' ({type}) is tested for membership of other values, so all {members.Count} of its element values are combined; enumerating their combinations exceeds the limit of {MaxCollectionSubsetMembers}. Bound the element values in `bounds` to check it."
                    : $"The collection '{key}' ({type}) is compared against {members.Count} distinct members; enumerating their combinations exceeds the limit of {MaxCollectionSubsetMembers}. Compare fewer members or split the collection to check it.",
                "Unsupported");
        var memberKeys = members.Select(Canon).ToHashSet(StringComparer.Ordinal);
        var others = distinct.Where(e => !memberKeys.Contains(Canon(e))).ToList();

        var sizes = ComparedSizes(key);

        // Extra distinct non-member elements when the element domain is smaller than a compared size.
        int extra = 0;
        object? Fresh()
        {
            while (unbounded && extra < 4 * MaxCollectionSize)
            {
                object candidate = elementType switch
                {
                    "Int" or "Int64" => (object)(int)(1_000_000 + extra),
                    "Float" or "Double" or "Decimal" => 1_000_000.5 + extra,
                    _ => $"{key[(key.LastIndexOf('.') + 1)..]}_{extra}"
                };
                extra++;
                if (seen.Add(Canon(candidate))) return candidate;
            }
            return null;
        }
        // Fills `subset` to `n` elements without adding another member, so its membership pattern is kept.
        List<object>? Fill(List<object> subset, int n)
        {
            var items = subset.ToList();
            for (int i = 0; items.Count < n; i++)
            {
                if (i < others.Count) items.Add(others[i]);
                else if (Fresh() is { } f) { others.Add(f); items.Add(f); }
                else if (!isSet && subset.Count > 0) items.Add(subset[(items.Count - subset.Count) % subset.Count]);
                else if (!isSet && others.Count > 0) items.Add(others[(items.Count - subset.Count) % others.Count]);
                else return null;
            }
            return items;
        }

        var subsets = new List<List<object>>();
        for (int mask = 0; mask < 1 << members.Count; mask++)
            subsets.Add(members.Where((_, j) => (mask & (1 << j)) != 0).ToList());
        // `m.tags != {"admin"}` observes elements beyond the members, so each subset is also tried with one non-member.
        bool equality = _equalityOperands.Any(k => Find(k) == root && IsCollectionClass(k));
        if ((long)subsets.Count * (sizes.Count * (isSet ? 1 : 2) + (equality ? 2 : 1)) + distinct.Count > MaxCollectionCandidates)
            throw new OrgModelChecker.ExpansionException(
                $"The collection '{key}' ({type}) needs {subsets.Count} member combinations at {sizes.Count + 1} sizes, more than the limit of {MaxCollectionCandidates} collections. Compare fewer members or sizes to check it.",
                "Unsupported");

        var candidates = new List<List<object>> { new() };
        candidates.AddRange(distinct.Select(e => new List<object> { e }));
        candidates.AddRange(subsets);
        if (equality)
            foreach (var subset in subsets)
                if (Fill(subset, subset.Count + 1) is { } extended) candidates.Add(extended);
        foreach (var n in sizes)
            foreach (var subset in subsets.Where(s => s.Count < n))
            {
                if (Fill(subset, n) is { } filled) candidates.Add(filled);
                else if (unbounded)
                    AddNote($"Not enough distinct elements for a size-{n} collection in '{key}'. Add explicit bounds.");
                // A list may also reach the size by repeating only its members (`["admin", "user", "admin"]`).
                if (!isSet && subset.Count > 0)
                    candidates.Add(Enumerable.Range(0, n).Select(i => subset[i % subset.Count]).ToList());
            }

        var result = new List<object>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        void Add(List<object> items)
        {
            var canon = items.Select(Canon).ToList();
            if (isSet) canon.Sort(StringComparer.Ordinal);
            // Length-prefixed, so the empty collection and `{""}` have different keys.
            if (!keys.Add(string.Concat(canon.Select(s => $"{s.Length}:{s};")))) return;
            if (result.Count >= MaxCollectionCandidates)
                throw new OrgModelChecker.ExpansionException(
                    $"The list '{key}' ({type}) is compared with `==`/`!=`, so the order of its elements matters; enumerating its orderings exceeds the limit of {MaxCollectionCandidates} collections. Compare fewer members or sizes, or bound the list in `bounds`, to check it.",
                    "Unsupported");
            result.Add(OrgValueTypes.Coerce(items.Cast<object?>().ToList(), type)!);
        }
        foreach (var items in candidates) Add(items);

        // `==`/`!=` compares lists positionally, so a list compared that way gets every ordering of its candidates and
        // every sequence (with repetition) of its members, and one non-member, up to the compared sizes.
        bool ordered = !isSet && equality;
        if (ordered)
        {
            foreach (var items in candidates)
                foreach (var ordering in Orderings(items, Canon))
                    Add(ordering);
            var alphabet = members.Concat(others.Take(1)).ToList();
            var lengths = new SortedSet<int>(sizes);
            for (int n = 0; n <= members.Count; n++) lengths.Add(n);
            foreach (var n in lengths)
            {
                if (alphabet.Count == 0 && n > 0) break;
                var digits = new int[n];
                while (true)
                {
                    Add(digits.Select(d => alphabet[d]).ToList());
                    int i = n - 1;
                    while (i >= 0 && ++digits[i] == alphabet.Count) digits[i--] = 0;
                    if (i < 0) break;
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Collection sizes of at least 2 the spec compares <paramref name="key"/>'s cardinality with (and their neighbours),
    /// through the collection's fields and local/state aliases of it (`let xs = m.tags`).
    /// </summary>
    private SortedSet<int> ComparedSizes(string key)
    {
        var root = Find(key);
        var sizes = new SortedSet<int>();
        var allCardKeys = _parent.Keys.Where(k => k.StartsWith("card:", StringComparison.Ordinal)).ToList();
        var cardKeys = allCardKeys.Where(k => Find(k[5..]) == root).ToList();
        foreach (var cardKey in cardKeys)
        {
            var cardConsts = ConstsOf(cardKey).Nums;
            foreach (var c in cardConsts)
                for (var n = (long)Math.Floor(c) - 1; n <= (long)Math.Ceiling(c) + 1; n++)
                    if (n >= 2 && n <= MaxCollectionSize) sizes.Add((int)n);
                    else if (n > MaxCollectionSize)
                        AddNote($"Collection size for '{key}' is compared against {c}; automatic generation is limited to {MaxCollectionSize} elements. Add explicit bounds.");
            // `size(m.a) != size(m.b)`: compared cardinalities need as many distinct sizes as compared collections.
            var cardRoot = Find(cardKey);
            if (_relational.Contains(cardRoot))
            {
                int width = allCardKeys.Count(k => Find(k) == cardRoot);
                var top = Math.Min(MaxCollectionSize, (cardConsts.Count > 0 ? Math.Max(0, (long)Math.Ceiling(cardConsts.Max)) : 0) + width);
                for (var n = 2; n <= top; n++) sizes.Add(n);
            }
        }
        return sizes;
    }

    /// <summary>Whether a value class key can hold a collection: a collection field or result, a local or a state field.</summary>
    private bool IsCollectionClass(string key) =>
        _setFields.Contains(key) || key.StartsWith("local:", StringComparison.Ordinal) || key.StartsWith("state:", StringComparison.Ordinal);

    /// <summary>Every distinct ordering of <paramref name="items"/>, in lexicographic order of their canonical keys.</summary>
    private static IEnumerable<List<object>> Orderings(List<object> items, Func<object?, string> canon)
    {
        var arr = items.OrderBy(canon, StringComparer.Ordinal).ToArray();
        var keys = arr.Select(canon).ToArray();
        while (true)
        {
            yield return arr.ToList();
            int i = keys.Length - 2;
            while (i >= 0 && string.CompareOrdinal(keys[i], keys[i + 1]) >= 0) i--;
            if (i < 0) yield break;
            int j = keys.Length - 1;
            while (string.CompareOrdinal(keys[j], keys[i]) <= 0) j--;
            (arr[i], arr[j]) = (arr[j], arr[i]);
            (keys[i], keys[j]) = (keys[j], keys[i]);
            Array.Reverse(arr, i + 1, arr.Length - i - 1);
            Array.Reverse(keys, i + 1, keys.Length - i - 1);
        }
    }

    /// <summary>
    /// Every value of an enum, `Hash` (`H1`, `H2` plus `Hash` bounds) or `Id` (the verified key universe) type, for
    /// external results the runtime may receive; null for other types.
    /// </summary>
    private IReadOnlyList<object>? TypeValues(string type)
    {
        if (_spec.Enums.FirstOrDefault(e => e.Name == type) is { Values.Count: > 0 } en) return en.Values.Cast<object>().ToList();
        if (type == "Hash")
        {
            var merged = new List<object> { "H1", "H2" };
            foreach (var u in UserBound("Hash") ?? [])
                if (!merged.Any(m => string.Equals(m.ToString(), u.ToString(), StringComparison.Ordinal))) merged.Add(u);
            return merged;
        }
        if (OrgFile.IsFileType(type))
            return [OrgFile.Synthetic(1), OrgFile.Synthetic(2)];
        if (OrgFile.IsFileListType(type))
            return [new List<object?>(), new List<object?> { OrgFile.Synthetic(1) }];
        return type == "Id" ? UserBound("Id") ?? ["K1"] : null;
    }

    private IReadOnlyList<double> ComputeJudgeProbabilitySamples(string judgeName, string path, string legacyMemberName)
    {
        var consts = new SortedSet<double>();
        foreach (var c in OrgModelChecker.CollectProbabilityCuts(legacyMemberName, _spec)) consts.Add(c);
        // Thresholds reach the judge output through dataflow too (e.g. a state field compared with it), so read the
        // class constants including flowed literals of relational classes.
        var key = $"judge:{judgeName}.{path}";
        var thresholds = ConstsOf(key).Nums;
        if (_tunableDefaults.TryGetValue(Find(key), out var defaults)) thresholds.UnionWith(defaults);
        foreach (var c in thresholds)
            if (c is >= 0.0 and <= 1.0) consts.Add(c);

        var cuts = new SortedSet<double>(consts) { 0.0, 1.0 };
        var sorted = cuts.ToList();
        var samples = new SortedSet<double>();
        for (int i = 0; i + 1 < sorted.Count; i++)
        {
            // Full precision: a rounded midpoint can fall on a cut (e.g. between 0.999999 and 1.0).
            var mid = sorted[i] + (sorted[i + 1] - sorted[i]) / 2.0;
            if (mid > sorted[i] && mid < sorted[i + 1]) samples.Add(mid);
        }
        // The judge and its threshold vary independently. Even a tunable cut needs an exact judge sample.
        samples.UnionWith(consts);
        if (samples.Count < 2) samples.UnionWith([0.02, 0.50, 0.98]);
        if (_equality.Contains(Find(key)))
            NumericPartition.Complete(samples, thresholds.Union(consts), true, 0, 1);
        var result = samples.ToList();
        Record(key, result.Cast<object>().ToList());
        return result;
    }

    // ---------------------------------------------------------------- domain construction

    /// <summary>The `bounds` name that adds values to one message (or role task response) field.</summary>
    public static string QualifiedBound(string message, string field) => $"{message}.{field}";

    /// <summary>The union-find class of a domain key (e.g. `msg:Order.amount`, `state:Wallet.balance`).</summary>
    internal string ClassOf(string key) { lock (_lock) return Find(key); }

    private IReadOnlyList<object>? UserBound(string name) =>
        _verify.Bounds.TryGetValue(name, out var vals) && vals.Count > 0 ? vals : null;

    private IReadOnlyList<double> ComputeTunableDomain(string decisionName, int index, TunableExpr tunable)
    {
        var key = $"tun:{decisionName}#{index}";
        var root = Find(key);
        var pts = new SortedSet<double> { tunable.MinVal, tunable.MaxVal };
        var thresholds = ConstsOf(key).Nums;

        // Include every constant and flowed literal in this tunable's equivalence class that lies in (min, max),
        // plus any user bounds on message fields in the same class, so cross-call splits are never missed.
        foreach (var c in thresholds)
            if (c > tunable.MinVal && c < tunable.MaxVal) pts.Add(c);
        if (_flowNums.TryGetValue(root, out var fnums))
            foreach (var c in fnums)
                if (c > tunable.MinVal && c < tunable.MaxVal) pts.Add(c);
        var qualified = new SortedSet<double>();
        foreach (var msg in _spec.Messages)
        {
            foreach (var f in msg.Fields)
            {
                if (f.TypeName is not ("Int" or "Int64" or "Float" or "Double" or "Decimal")) continue;
                if (Find($"msg:{msg.Name}.{f.Name}") != root) continue;
                void Cut(IReadOnlyList<object>? bound, SortedSet<double> into)
                {
                    foreach (var u in bound ?? [])
                    {
                        if (!ExprEvaluator.IsNumeric(u)) continue;
                        var d = ExprEvaluator.ToDouble(u);
                        if (d > tunable.MinVal && d < tunable.MaxVal) into.Add(d);
                    }
                }
                Cut(UserBound(f.Name), pts);
                Cut(UserBound(f.TypeName), pts);
                Cut(UserBound(QualifiedBound(msg.Name, f.Name)), qualified);
            }
        }

        // `Msg.field` bounds (and so `--refine-domains`) only add cuts: keep every representative of the domain without them.
        var reps = TunableRepresentatives(root, tunable, thresholds, pts);
        if (!qualified.IsSubsetOf(pts))
            reps.UnionWith(TunableRepresentatives(root, tunable, thresholds, new SortedSet<double>(pts.Union(qualified))));

        var result = reps.ToList();
        Record(key, result.Cast<object>().ToList());
        return result;
    }

    private SortedSet<double> TunableRepresentatives(string root, TunableExpr tunable, SortedSet<double> thresholds, SortedSet<double> pts)
    {
        var p = pts.ToList();
        var reps = new SortedSet<double>(pts);
        for (int i = 0; i + 1 < p.Count; i++)
        {
            var mid = InteriorSample(root, p[i], p[i + 1]);
            if (mid > p[i] && mid < p[i + 1]) reps.Add(mid);
        }
        reps.Add(tunable.DefaultVal);
        if (_equality.Contains(root) && tunable.MinVal <= tunable.MaxVal)
            NumericPartition.Complete(reps, thresholds.Union(pts), true, tunable.MinVal, tunable.MaxVal);
        return reps;
    }

    private IReadOnlyList<object>? ExplicitActorKeyBound(FieldDecl f, string? targetActor)
    {
        if (_verify.ExplicitKeyBound(_spec, f, targetActor) is not { } name) return null;
        var result = new List<object>();
        foreach (var raw in _verify.Bounds[name])
        {
            var coerced = CoerceKeyValue(raw, f.TypeName);
            if (!result.Any(existing => Equals(existing, coerced)))
                result.Add(coerced);
        }
        return result;
    }

    private static object CoerceKeyValue(object raw, string typeName) => typeName switch
    {
        "Int" or "Int64" or "Float" or "Double" or "Decimal" when ExprEvaluator.IsNumeric(raw) =>
            OrgValueTypes.Coerce(raw, typeName)!,
        "Bool" => ExprEvaluator.ToBool(raw),
        _ => raw.ToString() ?? ""
    };

    private static List<object> Concat(IReadOnlyList<object>? a, IReadOnlyList<object>? b) =>
        (a ?? []).Concat(b ?? []).ToList();

    // For an isolated ordered comparison the default can represent its open cell. With
    // other comparisons, two inputs inside that cell may need to straddle the default.
    private double InteriorSample(string root, double lo, double hi) =>
        _tunableDefaults.TryGetValue(root, out var defaults) && defaults.Count == 1 && defaults.Min > lo && defaults.Min < hi
            ? defaults.Min
            : lo + (hi - lo) / 2.0;

    /// <summary>Constants that split a class's value space (compared literals, plus flowed literals when relational).</summary>
    private (SortedSet<double> Nums, SortedSet<string> Strs) ConstsOf(string key)
    {
        var root = Find(key);
        var nums = new SortedSet<double>(_nums.GetValueOrDefault(root) ?? []);
        var strs = new SortedSet<string>(_strs.GetValueOrDefault(root) ?? [], StringComparer.Ordinal);
        if (_relational.Contains(root))
        {
            nums.UnionWith(_flowNums.GetValueOrDefault(root) ?? []);
            strs.UnionWith(_flowStrs.GetValueOrDefault(root) ?? []);
        }
        // `x op y + d` (or `x op -y + s`) flips where x - y == d (or x + y == s). With y at any constant (or 0) of the
        // class, x == c + d (or s - c) is that boundary; Numeric then adds a representative on each side of it.
        var diffs = _diffs.GetValueOrDefault(root);
        var sums = _sums.GetValueOrDefault(root);
        if (_tunableDefaults.TryGetValue(root, out var defaults)
            && (_comparisonCounts.GetValueOrDefault(root) != 1 || _approx.Contains(root)))
            nums.UnionWith(defaults);
        if (diffs is not null || sums is not null)
        {
            var anchors = new SortedSet<double>(nums) { 0.0 };
            foreach (var c in anchors)
            {
                foreach (var d in diffs ?? []) nums.Add(c + d);
                foreach (var s in sums ?? []) nums.Add(s - c);
            }
            nums.UnionWith(anchors);
        }
        return (nums, strs);
    }

    /// <summary>String lengths compared through `size`/`len`/`count`. Set sizes have their own class.</summary>
    private SortedSet<double> LengthConstsOf(string key) =>
        _lenClass.TryGetValue(Find(key), out var lenKey) ? ConstsOf(lenKey).Nums : [];

    // Distinct values may have to coexist in the same open interval (e.g. a < b < c).
    private int RegionWidth(string root) => Math.Max(1, _comparedValues.Count(k => Find(k) == root));

    private IReadOnlyList<object> Numeric(string key, string type, IReadOnlyList<object> user)
    {
        if (!AutoDerive && user.Count > 0) return user;
        var root = Find(key);
        var consts = ConstsOf(key).Nums;

        var vals = new List<object>();
        int width = RegionWidth(root);
        if (type is "Int" or "Int64")
        {
            long min = type == "Int" ? int.MinValue : long.MinValue;
            long max = type == "Int" ? int.MaxValue : long.MaxValue;
            long Clamp(double d) => d <= min ? min : d >= max ? max : (long)d;
            if (_tunableDefaults.TryGetValue(root, out var defaults)) consts.UnionWith(defaults);
            var pts = new SortedSet<long>();
            foreach (var c in consts)
            {
                pts.Add(Clamp(Math.Floor(c)));
                pts.Add(Clamp(Math.Ceiling(c)));
                // Above 2^53 consecutive Int64 inputs can compare equal after ToDouble.
                if (type == "Int64" && Math.Abs(c) >= (1L << 53))
                {
                    pts.Add(Clamp(Math.BitDecrement(c)));
                    pts.Add(Clamp(Math.BitIncrement(c)));
                }
            }
            var reps = new SortedSet<long>();
            if (pts.Count == 0)
                for (int i = 0; i < Math.Max(2, width); i++) reps.Add(i);
            else
            {
                var p = pts.ToList();
                for (int j = 1; j <= width && p[0] >= min + j; j++) reps.Add(p[0] - j);
                for (int i = 0; i < p.Count; i++)
                {
                    reps.Add(p[i]);
                    for (int j = 1; j <= width && p[i] <= max - j; j++)
                    {
                        if (i + 1 < p.Count && p[i] + j >= p[i + 1]) break;
                        reps.Add(p[i] + j);
                    }
                    // For complementary boundaries x + y == c, the two inputs may
                    // need opposite sides of their respective cuts.
                    if (_sums.ContainsKey(root) && p[i] > min) reps.Add(p[i] - 1);
                }
            }
            var wide = new List<object>();
            foreach (var u in user)
            {
                if (!ExprEvaluator.IsNumeric(u)) continue;
                var value = OrgValueTypes.Coerce(u, type);
                if (value is int n) reps.Add(n);
                else if (type == "Int64" && value is long l) reps.Add(l);
                // A listed value beyond int32 is kept as is: the runtime rejects such a payload, which the checker reports.
                else if (!wide.Contains(u)) wide.Add(u);
            }
            vals.AddRange(reps.Select(r => r is >= int.MinValue and <= int.MaxValue ? (object)(int)r : r));
            if (_checkedEdges.TryGetValue(root, out var edges))
                foreach (var edge in edges.Order()) if (!reps.Contains(edge)) vals.Add(edge);
            vals.AddRange(wide);
        }
        else
        {
            var reps = new SortedSet<double>();
            if (consts.Count == 0)
                for (int i = 0; i < Math.Max(2, width); i++) reps.Add(i);
            else
            {
                // Full precision throughout: rounding a representative can move it onto (or past) a constant, e.g. the
                // midpoint of 0 and 0.0000001.
                var p = consts.ToList();
                var lo = p[0];
                var hi = p[^1];
                for (int j = 0; j < width; j++)
                {
                    lo = Below(lo) ?? lo;
                    hi = Above(hi) ?? hi;
                    reps.Add(lo);
                    reps.Add(hi);
                }
                for (int i = 0; i < p.Count; i++)
                {
                    reps.Add(p[i]);
                    if (i + 1 == p.Count) break;
                    var mid = InteriorSample(root, p[i], p[i + 1]);
                    if (mid > p[i] && mid < p[i + 1]) reps.Add(mid);
                    for (int j = 1; j < width; j++)
                    {
                        mid = p[i] + (mid - p[i]) / 2;
                        if (mid > p[i] && mid < p[i + 1]) reps.Add(mid);
                    }
                }
            }
            if (_equality.Contains(root) && consts.Count > 0)
                NumericPartition.Complete(reps, consts, true);
            foreach (var u in user)
                if (ExprEvaluator.IsNumeric(u)) reps.Add(ExprEvaluator.ToDouble(u));
            vals.AddRange(reps.Select(r => (object)r));
        }
        if (_approx.Contains(root)) AddNote(GapOf(key, type, vals)!.Note);
        return vals;
    }

    // ---------------------------------------------------------------- domain gaps (static detector)

    /// <summary>
    /// Why a numeric domain is approximate: the constructs (accumulation into state, joint sums or comparisons of
    /// several values, constant offsets, `abs`/`min`/`max`) through which its class reaches a comparison. The partition
    /// rule (specs/tla/proofs/NumericPartition.tla) only covers one scalar compared with constants, so boundaries of
    /// these constructs need not lie between the representatives. <paramref name="Suggested"/> are cheap candidates
    /// (differences and half-differences of the class's constants) not already in the domain.
    /// </summary>
    public sealed record DomainGap(string Key, IReadOnlyList<string> Constructs, IReadOnlyList<object> Suggested, string Note);

    /// <summary>The gap of a numeric domain key that flows through arithmetic, or null when the domain is exact.</summary>
    public DomainGap? GapOf(string key, string type, IReadOnlyList<object> domain)
    {
        lock (_lock)
        {
            var root = Find(key);
            if (!_approx.Contains(root)) return null;
            var constructs = _gapSites.Where(g => Find(g.Class) == root).Select(g => g.Construct).Distinct(StringComparer.Ordinal).ToList();

            var anchors = new SortedSet<double>(ConstsOf(key).Nums);
            anchors.UnionWith(_flowNums.GetValueOrDefault(root) ?? []);
            anchors.UnionWith(_tunableDefaults.GetValueOrDefault(root) ?? []);
            var present = domain.Where(ExprEvaluator.IsNumeric).Select(ExprEvaluator.ToDouble).ToHashSet();
            bool integral = type is "Int" or "Int64";
            var suggested = new SortedSet<double>(Comparer<double>.Create((a, b) =>
                Math.Abs(a).CompareTo(Math.Abs(b)) is var c && c != 0 ? c : b.CompareTo(a)));
            foreach (var a in anchors)
                foreach (var b in anchors)
                {
                    if (a <= b) continue;
                    foreach (var d in new[] { a - b, (a - b) / 2 })
                        if (double.IsFinite(d) && !present.Contains(d) && (!integral || (double.IsInteger(d) && d is >= int.MinValue and <= int.MaxValue)))
                            suggested.Add(d);
                }
            var values = suggested.Take(4).Select(d => integral ? (object)(int)d : d).ToList();

            var why = constructs.Count == 0 ? "" : $" ({string.Join("; ", constructs.Take(3))}{(constructs.Count > 3 ? "; ..." : "")})";
            var note = $"Domain for '{key}' flows through arithmetic{why}; its boundary representatives are approximate.";
            if (key.StartsWith("msg:", StringComparison.Ordinal))
            {
                var bound = key["msg:".Length..];
                note += values.Count > 0
                    ? $" Candidate values: `{bound}: {{{string.Join(", ", values.Select(FormatValue))}}}` in `bounds`, or run `aorg verify --refine-domains` to search the exact boundaries with SMT."
                    : $" Add `{bound}: {{...}}` values in `bounds` for critical sums/differences, or run `aorg verify --refine-domains` to search the exact boundaries with SMT.";
            }
            else note += " Add `bounds` values for critical sums/differences if they matter.";
            return new(key, constructs, values, note);
        }
    }

    /// <summary>A value as `.aorg` bound syntax (doubles without exponents, which the tokenizer does not accept).</summary>
    public static string FormatValue(object v) => v switch
    {
        double d when double.IsFinite(d) => Induction.AorgExprPrinter.FormatDouble(d),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? ""
    };

    private IReadOnlyList<object> Strings(string key, IReadOnlyList<object> user, string otherValue)
    {
        if (!AutoDerive && user.Count > 0) return user;
        var consts = ConstsOf(key).Strs;
        var set = new SortedSet<string>(consts, StringComparer.Ordinal);
        foreach (var u in user) set.Add(u.ToString() ?? "");
        var lengths = LengthConstsOf(key);
        var root = Find(key);
        var width = RegionWidth(root);
        foreach (var field in _setFields.Where(f => Find(f) == root))
        {
            var sizes = ConstsOf($"card:{field}").Nums;
            if (sizes.Count == 0) continue;
            var needed = Math.Floor(sizes.Max) + 1;
            const int maxFresh = 256;
            if (needed > maxFresh)
                AddNote($"Set cardinality for '{key}' needs {needed} distinct values; automatic generation is limited to {maxFresh}. Add explicit bounds.");
            if (needed > width) width = (int)Math.Min(needed, maxFresh);
        }
        if (lengths.Count > 0)
        {
            // Equal lengths do not imply equal strings. Preserve enough distinct alternatives
            // at each nonempty length, even if a compared literal already has that length.
            set.Add("");
            foreach (var k in lengths)
                for (var n = (long)Math.Floor(k) - 1; n <= (long)Math.Ceiling(k) + 1; n++)
                    if (n is > 0 and <= MaxDerivedStringLength)
                    {
                        int remaining = width;
                        foreach (var candidate in FreshStrings((int)n, consts))
                        {
                            set.Add(candidate);
                            if (--remaining == 0) break;
                        }
                        if (remaining > 0) AddNote($"Not enough distinct length-{n} representatives for '{key}'. Add explicit bounds.");
                    }
            if (lengths.Any(k => k > MaxDerivedStringLength))
                AddNote($"Domain for '{key}' is compared against a length above {MaxDerivedStringLength}; longer strings were not tried.");
        }
        if (_relational.Contains(root))
        {
            // Values compared with each other need shared "other" values so both equal and unequal pairs exist.
            set.Add(Absent(SharedOtherA, set));
            set.Add(Absent(SharedOtherB, set));
            for (int i = 2; i < width; i++) set.Add(Absent($"str_{i}", set));
        }
        else if (set.All(consts.Contains))
        {
            // Always keep one value that no comparison in the spec singles out ("any other string").
            set.Add(Absent(otherValue, set));
        }
        // Compared literals (including "" for non_empty) may all be rejected by a
        // guard. They are boundary cases, not fresh values for building a set.
        for (int i = 0; set.Count - consts.Count < width; i++) set.Add($"str_{i}");
        return set.Cast<object>().ToList();
    }

    internal static IEnumerable<string> FreshStrings(int length, ISet<string> excluded)
    {
        const string alphabet = "xabcdefghijklmnopqrstuvwyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        foreach (var ch in alphabet)
        {
            var value = new string(ch, length);
            if (!excluded.Contains(value)) yield return value;
        }
    }

    /// <summary>A value below <paramref name="c"/> (c - 0.01, or the next double down when that is absorbed); null at -max.</summary>
    private static double? Below(double c) => c - 0.01 < c ? c - 0.01 : Math.BitDecrement(c) is var d && double.IsFinite(d) ? d : null;

    /// <summary>A value above <paramref name="c"/> (c + 0.01, or the next double up when that is absorbed); null at +max.</summary>
    private static double? Above(double c) => c + 0.01 > c && double.IsFinite(c + 0.01) ? c + 0.01 : Math.BitIncrement(c) is var u && double.IsFinite(u) ? u : null;

    /// <summary>
    /// <paramref name="preferred"/>, or the first of `preferred_2`, `preferred_3`, ... that is not in
    /// <paramref name="taken"/>: a placeholder that equals a compared literal would not be "any other string".
    /// </summary>
    private static string Absent(string preferred, ISet<string> taken)
    {
        var candidate = preferred;
        for (int i = 2; taken.Contains(candidate); i++) candidate = $"{preferred}_{i}";
        return candidate;
    }

    internal const int MaxDerivedStringLength = 100_000;
    private const string SharedOtherA = "str_a";
    private const string SharedOtherB = "str_b";

    private void Record(string key, IReadOnlyList<object> values)
    {
        static string RenderVal(object? v) => v switch
        {
            string { Length: > 24 } str => $"\"{str[..8]}...\"(len={str.Length})",
            string str => $"\"{str}\"",
            IReadOnlyDictionary<string, object?> d when d.TryGetValue("id", out var fid) && d.ContainsKey("sha256")
                => $"File({fid}, {d.GetValueOrDefault("media_type")}, {d.GetValueOrDefault("size_bytes")}B)",
            System.Collections.IList list => "[" + string.Join(", ", list.Cast<object?>().Select(RenderVal)) + "]",
            IEnumerable<string> set => "Set(" + string.Join(", ", set.OrderBy(s => s, StringComparer.Ordinal).Select(RenderVal)) + ")",
            ISet<object?> set => "Set(" + string.Join(", ", set.Select(RenderVal).Order(StringComparer.Ordinal)) + ")",
            IFormattable fmt => fmt.ToString(null, CultureInfo.InvariantCulture),
            _ => v?.ToString() ?? "null"
        };
        var rendered = "{" + string.Join(", ", values.Select(RenderVal)) + "}";
        lock (_lock) _derived[key] = rendered;
    }

    private void AddNote(string note)
    {
        lock (_lock)
        {
            if (!_notes.Contains(note)) _notes.Add(note);
            if (!_approximations.Contains(note)) _approximations.Add(note);
        }
    }

    // ---------------------------------------------------------------- union-find

    private string Find(string k)
    {
        if (!_parent.TryGetValue(k, out var p)) { _parent[k] = k; return k; }
        if (p == k) return k;
        var r = Find(p);
        _parent[k] = r;
        return r;
    }

    private void Union(string a, string b)
    {
        var ra = Find(a);
        var rb = Find(b);
        if (ra == rb) return;
        // Deterministic root choice keeps derived domains stable across runs.
        if (string.CompareOrdinal(ra, rb) > 0) (ra, rb) = (rb, ra);
        _parent[rb] = ra;
        if (_nums.Remove(rb, out var nb)) { if (!_nums.TryGetValue(ra, out var na)) _nums[ra] = nb; else na.UnionWith(nb); }
        if (_strs.Remove(rb, out var sb)) { if (!_strs.TryGetValue(ra, out var sa)) _strs[ra] = sb; else sa.UnionWith(sb); }
        if (_flowNums.Remove(rb, out var fnb)) { if (!_flowNums.TryGetValue(ra, out var fna)) _flowNums[ra] = fnb; else fna.UnionWith(fnb); }
        if (_tunableDefaults.Remove(rb, out var tb)) { if (!_tunableDefaults.TryGetValue(ra, out var ta)) _tunableDefaults[ra] = tb; else ta.UnionWith(tb); }
        if (_comparisonCounts.Remove(rb, out var count)) _comparisonCounts[ra] = _comparisonCounts.GetValueOrDefault(ra) + count;
        if (_flowStrs.Remove(rb, out var fsb)) { if (!_flowStrs.TryGetValue(ra, out var fsa)) _flowStrs[ra] = fsb; else fsa.UnionWith(fsb); }
        if (_approx.Remove(rb)) _approx.Add(ra);
        if (_relational.Remove(rb)) _relational.Add(ra);
        if (_equality.Remove(rb)) _equality.Add(ra);
        if (_checkedEdges.Remove(rb, out var edges))
        {
            if (_checkedEdges.TryGetValue(ra, out var existing)) existing.UnionWith(edges);
            else _checkedEdges[ra] = edges;
        }
        if (_diffs.Remove(rb, out var db)) { if (!_diffs.TryGetValue(ra, out var da)) _diffs[ra] = db; else da.UnionWith(db); }
        if (_sums.Remove(rb, out var smb)) { if (!_sums.TryGetValue(ra, out var sma)) _sums[ra] = smb; else sma.UnionWith(smb); }
        if (_lenClass.Remove(rb, out var lb))
        {
            if (_lenClass.TryGetValue(ra, out var la)) Union(la, lb);
            else _lenClass[ra] = lb;
        }
    }

    private string LenClass(string cls)
    {
        var root = Find(cls);
        if (!_lenClass.TryGetValue(root, out var k)) _lenClass[root] = k = $"len:{root}";
        return k;
    }

    private static void AddTo(Dictionary<string, SortedSet<double>> map, string root, double v)
    {
        if (!map.TryGetValue(root, out var set)) map[root] = set = [];
        set.Add(v);
    }

    private void UnionAll(IEnumerable<string> classes)
    {
        string? first = null;
        foreach (var c in classes)
        {
            if (first is null) { first = c; Find(c); }
            else Union(first, c);
        }
    }

    /// <summary>Records the class value at which `info` (a signed, offset view of the class) equals the constant `k`.</summary>
    private void AddSolved(string cls, object k, Info info, double offset)
    {
        if (ExprEvaluator.IsNumeric(k))
        {
            var kv = ExprEvaluator.ToDouble(k);
            if (!info.Abs) { AddConst(cls, info.Solve(kv, offset)); return; }
            // `|±x + o| + outer == k` holds at `±x + o == ±(k - outer)`.
            foreach (var outer in info.AbsOuter)
            {
                AddConst(cls, info.Solve(kv - outer, offset));
                AddConst(cls, info.Solve(outer - kv, offset));
            }
        }
        else AddConst(cls, k);
    }

    /// <summary>
    /// Records a constant compared by `in`/`subset_of`. The runtime compares members by their string form
    /// (`true in m.tags` matches "True"), so a non-string constant is also kept as that string, and a numeric string as a number.
    /// </summary>
    private void AddMembershipConst(string cls, object? value)
    {
        AddConst(cls, value);
        if (value is not (null or string) && Convert.ToString(value) is { } s) AddConst(cls, s);
        // `"7" in m.tags` matches the integer element 7, so a numeric string is also a numeric constant.
        else if (value is string str && double.TryParse(str, NumberStyles.Float, CultureInfo.CurrentCulture, out var number))
            AddConst(cls, double.IsInteger(number) && Math.Abs(number) <= long.MaxValue ? (object)(long)number : number);
    }

    private void AddConst(string cls, object? value, double offset = 0.0, bool flow = false)
    {
        var root = Find(cls);
        var strs = flow ? _flowStrs : _strs;
        var nums = flow ? _flowNums : _nums;
        switch (value)
        {
            case bool:
            case null:
                break;
            case string s:
                if (!strs.TryGetValue(root, out var ss)) strs[root] = ss = new SortedSet<string>(StringComparer.Ordinal);
                ss.Add(s);
                break;
            default:
                if (!ExprEvaluator.IsNumeric(value)) break;
                if (!nums.TryGetValue(root, out var ns)) nums[root] = ns = [];
                ns.Add(ExprEvaluator.ToDouble(value) - offset);
                break;
        }
    }

    // ---------------------------------------------------------------- dataflow analysis

    private sealed class Ctx
    {
        public string? Actor;
        public string? HandlerKey;
        public string? MsgParam;
        public string? MsgType;
        public string? KeyField;
        public HashSet<string> StateFields = new(StringComparer.Ordinal);
        public Dictionary<string, string> Locals = new(StringComparer.Ordinal);
        public Dictionary<string, string> JudgeLocals = new(StringComparer.Ordinal);
        public string? Decision;
        public HashSet<string> DecisionParams = new(StringComparer.Ordinal);
        public Dictionary<TunableExpr, string>? TunableKeys;
        public string? QuantVar;
        public string? QuantActor;
        public Dictionary<string, Info>? EffectArguments;
        public string? Extern;
        public HashSet<string> ExternParams = new(StringComparer.Ordinal);
    }

    private sealed class Info
    {
        public List<string> Classes { get; } = [];
        public List<object> Consts { get; } = [];
        // The expression's value is `(Negated ? -c : c) + offset` for a class value `c`; when `Abs`, it is instead
        // `|(Negated ? -c : c) + offset| + outer` for an `outer` in AbsOuter.
        public List<double> Offsets { get; set; } = [0.0];
        public bool Negated { get; set; }
        public bool Abs { get; set; }
        public List<double> AbsOuter { get; set; } = [0.0];
        public bool Approx { get; set; }

        /// <summary>Class value at which this expression equals <paramref name="k"/>.</summary>
        public double Solve(double k, double offset) => Negated ? offset - k : k - offset;
    }

    private void Analyze()
    {
        foreach (var actor in _spec.Actors)
            foreach (var f in actor.StateFields.Where(f => f.TypeName.StartsWith("Set<", StringComparison.Ordinal)))
                _setFields.Add($"state:{actor.Name}.{f.Name}");
        // Generated message collections take their sizes from `size(m.field)` comparisons.
        foreach (var msg in _spec.Messages)
            foreach (var f in msg.Fields.Where(f => IsCollectionType(f.TypeName)))
                _setFields.Add($"msg:{msg.Name}.{f.Name}");
        foreach (var rt in _spec.RoleTaskDecls)
            foreach (var rf in rt.ResponseFields.Where(f => IsCollectionType(f.TypeName)))
                _setFields.Add($"msg:{rt.Name}.{rf.Name}");
        // So do collection results of externs and tools (`size(xs) == 2` after `let xs = lookup(...)`).
        foreach (var ext in _spec.ExternFunctions.Where(e => IsCollectionType(e.ReturnType)))
            _setFields.Add($"extret:{ext.Name}");
        foreach (var tool in _spec.Tools)
            foreach (var op in tool.OpDecls.Where(o => IsCollectionType(o.ReturnType)))
                _setFields.Add($"toolret:{tool.Name}.{op.Name}");
        foreach (var actor in _spec.Actors)
        {
            foreach (var sf in actor.StateFields)
                foreach (var k in Collect(sf.DefaultValue, new Ctx()).Consts)
                    AddConst($"state:{actor.Name}.{sf.Name}", k, flow: true);

            for (int hi = 0; hi < actor.Handlers.Count; hi++)
            {
                var h = actor.Handlers[hi];
                var ctx = new Ctx
                {
                    Actor = actor.Name,
                    HandlerKey = $"{actor.Name}#{hi}",
                    MsgParam = h.ParamName,
                    MsgType = h.MsgType,
                    KeyField = actor.KeyBy?.Name,
                    StateFields = actor.StateFields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal)
                };
                AnalyzeStmts(h.Body, ctx);
            }
        }

        var utilityTerms = new List<(DecisionDecl Dec, UtilityTerm Term, Info Info)>();
        foreach (var dec in _spec.Decisions)
        {
            var tunExprs = dec.Utility is not null
                ? dec.Utility.HardConstraints.Concat(dec.Utility.Terms.Select(t => t.ValueExpr))
                : dec.Rows.SelectMany(r => new[] { r.Condition, r.Result });
            var tunKeys = new Dictionary<TunableExpr, string>(ReferenceEqualityComparer.Instance);
            int tunIdx = 0;
            foreach (var t in tunExprs.SelectMany(ExprEvaluator.TunablesInEvaluationOrder))
                tunKeys[t] = $"tun:{dec.Name}#{tunIdx++}";

            var ctx = new Ctx
            {
                Decision = dec.Name,
                DecisionParams = dec.Params.Select(p => p.Name).ToHashSet(StringComparer.Ordinal),
                TunableKeys = tunKeys
            };
            foreach (var row in dec.Rows)
            {
                Walk(row.Condition, ctx);
                Flow($"dres:{dec.Name}", Collect(row.Result, ctx), () => $"decision {dec.Name} => {Print(row.Result)}");
            }
            if (dec.Utility is not null)
            {
                foreach (var hc in dec.Utility.HardConstraints) Walk(hc, ctx);
                foreach (var term in dec.Utility.Terms)
                {
                    var info = Collect(term.ValueExpr, ctx);
                    foreach (var cls in info.Classes)
                    {
                        AddConst(cls, term.MinVal);
                        AddConst(cls, term.MaxVal);
                    }
                    utilityTerms.Add((dec, term, info));
                }
            }
        }

        var actorNames = _spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        foreach (var a in _verify.Invariants.Concat(_verify.Temporals))
        {
            var ctx = new Ctx { QuantVar = a.QuantifierVar, QuantActor = actorNames.ContainsKey(a.TargetCollection) ? a.TargetCollection : null };
            Walk(a.Predicate, ctx);
        }
        foreach (var a in _verify.Responses ?? [])
        {
            var ctx = new Ctx { QuantVar = a.QuantifierVar, QuantActor = a.TargetCollection };
            Walk(a.Trigger, ctx);
            Walk(a.Response, ctx);
        }
        foreach (var p in _verify.Precedences ?? [])
        foreach (var field in p.Matching)
        {
            var left = $"msg:{p.Message}.{field}";
            Union(left, $"msg:{p.Prerequisite}.{field}");
            _relational.Add(Find(left));
        }

        foreach (var ext in _spec.ExternFunctions)
        {
            if (ext.Ensures is null) continue;
            var ctx = new Ctx { Extern = ext.Name, ExternParams = ext.Params.Select(p => p.Name).ToHashSet(StringComparer.Ordinal) };
            Walk(ext.Ensures, ctx);
        }

        foreach (var rt in _spec.RoleTaskDecls)
        {
            if (rt.AuthorizesWhen is null) continue;
            var ctx = new Ctx();
            foreach (var rf in rt.ResponseFields)
                ctx.Locals[rf.Name] = $"msg:{rt.Name}.{rf.Name}";
            Walk(rt.AuthorizesWhen, ctx);
        }

        AnalyzeUtilityThresholds(utilityTerms);
    }

    /// <summary>Most other terms whose weight corners are combined when inverting a utility threshold.</summary>
    private const int MaxUtilityCornerTerms = 4;

    /// <summary>
    /// Utility scores are `sum(weight * clamp((x - min) / (max - min), 0, 1))`, so a comparison of a score with
    /// a threshold `t` does not reach the term inputs through dataflow. For each compared threshold the input of a
    /// term is solved with the other terms at their extremes (`x = min + (t - c) / weight * (max - min)`); the input
    /// classes are approximate because the other terms can take any contribution in between.
    /// </summary>
    private void AnalyzeUtilityThresholds(List<(DecisionDecl Dec, UtilityTerm Term, Info Info)> utilityTerms)
    {
        foreach (var group in utilityTerms.GroupBy(t => t.Dec.Name, StringComparer.Ordinal))
        {
            var resKey = $"dres:{group.Key}";
            var thresholds = ConstsOf(resKey).Nums;
            if (thresholds.Count == 0 && _comparisonCounts.GetValueOrDefault(Find(resKey)) == 0) continue;
            var terms = group.ToList();
            for (int i = 0; i < terms.Count; i++)
            {
                var (dec, term, info) = terms[i];
                foreach (var cls in info.Classes)
                    MarkApprox(cls, "utility", () => $"{dec.Name} utility term {Print(term.ValueExpr)}");
                var span = term.MaxVal - term.MinVal;
                if (term.Weight == 0 || span <= 0 || info.Classes.Distinct().Count() != 1 || info.Approx || info.Abs) continue;
                var others = terms.Where((_, j) => j != i).Select(t => t.Term.Weight).ToList();
                var corners = new SortedSet<double> { 0.0 };
                if (others.Count <= MaxUtilityCornerTerms)
                    for (int mask = 1; mask < 1 << others.Count; mask++)
                        corners.Add(others.Where((_, j) => (mask & (1 << j)) != 0).Sum());
                else
                {
                    corners.Add(others.Where(w => w > 0).Sum());
                    corners.Add(others.Where(w => w < 0).Sum());
                }
                var cls0 = info.Classes[0];
                foreach (var t in thresholds)
                    foreach (var c in corners)
                    {
                        var r = (t - c) / term.Weight;
                        if (r < 0 || r > 1 || !double.IsFinite(r)) continue;
                        var raw = term.MinVal + r * span;
                        foreach (var o in info.Offsets) AddConst(cls0, info.Solve(raw, o));
                    }
            }
        }
    }

    private void AnalyzeStmts(IReadOnlyList<ActorStmt> stmts, Ctx c)
    {
        foreach (var s in stmts)
        {
            switch (s)
            {
                case RequireStmt r: Walk(r.Condition, c); break;
                case StashUntilStmt su: Walk(su.Condition, c); break;
                case AssignStmt a:
                {
                    string target;
                    if (c.StateFields.Contains(a.TargetField)) target = $"state:{c.Actor}.{a.TargetField}";
                    else
                    {
                        c.JudgeLocals.Remove(a.TargetField);
                        if (!c.Locals.TryGetValue(a.TargetField, out target!))
                            c.Locals[a.TargetField] = target = $"local:{c.HandlerKey}.{a.TargetField}";
                    }
                    Walk(a.Value, c);
                    Flow(target, Collect(a.Value, c), () => $"{a.TargetField} = {Print(a.Value)}");
                    break;
                }
                case LetJudgeStmt lj:
                    foreach (var arg in lj.Args) Walk(arg, c);
                    c.Locals.Remove(lj.VarName);
                    c.JudgeLocals[lj.VarName] = lj.JudgeName;
                    break;
                case LetDecideStmt ld:
                {
                    if (_decisions.TryGetValue(ld.DecisionName, out var dec))
                    {
                        for (int i = 0; i < dec.Params.Count && i < ld.Args.Count; i++)
                        {
                            var arg = ld.Args[i];
                            var pname = dec.Params[i].Name;
                            if (arg is IdentExpr id && c.JudgeLocals.TryGetValue(id.Name, out var jn))
                            {
                                if (!_paramJudges.TryGetValue((dec.Name, pname), out var set))
                                    _paramJudges[(dec.Name, pname)] = set = new SortedSet<string>(StringComparer.Ordinal);
                                set.Add(jn);
                            }
                            else
                            {
                                Walk(arg, c);
                                Flow($"dparam:{dec.Name}.{pname}", Collect(arg, c), () => $"decide {dec.Name}({pname}: {Print(arg)})");
                            }
                        }
                    }
                    c.JudgeLocals.Remove(ld.VarName);
                    c.Locals[ld.VarName] = $"dres:{ld.DecisionName}";
                    break;
                }
                case LetExternStmt le:
                {
                    var ext = _spec.ExternFunctions.FirstOrDefault(f => f.Name == le.ExternName);
                    for (int i = 0; i < le.Args.Count; i++)
                    {
                        Walk(le.Args[i], c);
                        if (ext is not null && i < ext.Params.Count)
                            Flow($"extparam:{ext.Name}.{ext.Params[i].Name}", Collect(le.Args[i], c), () => $"extern {ext.Name}({ext.Params[i].Name}: {Print(le.Args[i])})");
                    }
                    c.JudgeLocals.Remove(le.VarName);
                    c.Locals[le.VarName] = $"extret:{le.ExternName}";
                    break;
                }
                case LetCallStmt lc:
                    foreach (var arg in lc.Args) Walk(arg, c);
                    foreach (var effect in _verify.EffectList)
                    {
                        if (effect.Predicate is null || effect.ActorName != c.Actor || effect.ToolName != lc.ToolName || effect.OpName != lc.OpName)
                            continue;
                        // Keep the actual argument's offset: `amount > 100` on `pay(id, p.value + 5)` splits p.value at 95.
                        var args = new Dictionary<string, Info>(StringComparer.Ordinal);
                        for (int i = 0; i < effect.Arguments.Count && i < lc.Args.Count; i++)
                            args[effect.Arguments[i]] = Collect(lc.Args[i], c);
                        Walk(effect.Predicate, new Ctx { QuantVar = "state", QuantActor = c.Actor, EffectArguments = args });
                    }
                    if (lc.VarName is not null)
                    {
                        c.JudgeLocals.Remove(lc.VarName);
                        c.Locals[lc.VarName] = $"toolret:{lc.ToolName}.{lc.OpName}";
                    }
                    break;
                case EmitStmt em:
                {
                    var mdecl = _spec.Messages.FirstOrDefault(m => m.Name == em.MsgType);
                    // External sinks do not feed values back into the model. Keep evaluating
                    // their arguments and preserve flows observed by precedence monitors.
                    bool delivered = em.Targets.Any(t => t != "External");
                    for (int i = 0; i < em.Args.Count; i++)
                    {
                        Walk(em.Args[i], c);
                        if (mdecl is null || i >= mdecl.Fields.Count) continue;
                        var field = mdecl.Fields[i].Name;
                        if (delivered || _verify.Precedences?.Any(p =>
                            (p.Message == em.MsgType || p.Prerequisite == em.MsgType) && p.Matching.Contains(field)) == true)
                            Flow($"msg:{mdecl.Name}.{field}", Collect(em.Args[i], c), () => $"emit {mdecl.Name}({field}: {Print(em.Args[i])})");
                    }
                    break;
                }
                case AssignRoleTaskStmt rt:
                    foreach (var arg in rt.Args) Walk(arg, c);
                    Walk(rt.RolesExpr, c);
                    if (rt.PayloadHashExpr is not null) Walk(rt.PayloadHashExpr, c);
                    break;
                case AppendMemoryStmt am: Walk(am.EntryExpr, c); break;
                case CurateMemoryStmt cm: Walk(cm.EntryExpr, c); break;
                case IfStmt ifs:
                    Walk(ifs.Condition, c);
                    AnalyzeStmts(ifs.ThenBranch, c);
                    AnalyzeStmts(ifs.ElseBranch, c);
                    break;
            }
        }
    }

    /// <summary>`target = value`: the target's class joins the value's classes and inherits literal constants.</summary>
    private void Flow(string target, Info value, Func<string>? describe = null)
    {
        // `s = s + x` makes the reachable values of `s` sums of inputs over turns.
        bool accumulates = target.StartsWith("state:", StringComparison.Ordinal) && value.Classes.Any(cls => Find(cls) == Find(target));
        Find(target);
        foreach (var cls in value.Classes) Union(target, cls);
        if (value.Classes.Count == 0)
            foreach (var k in value.Consts) AddConst(target, k, flow: true);
        if (value.Approx || value.Negated || value.Abs || value.Offsets.Any(o => o != 0.0))
        {
            var kind = accumulates ? "accumulation" : value.Abs ? "abs" : value.Classes.Distinct().Count() > 1 ? "joint" : "offset";
            MarkApprox(target, kind, describe);
        }
    }

    private static string Print(Expr e) => Induction.AorgExprPrinter.Print(e);

    /// <summary>Records that a class's domain is approximate, and the construct that made it so.</summary>
    private void MarkApprox(string cls, string kind, Func<string>? describe)
    {
        _approx.Add(Find(cls));
        if (describe is not null) _gapSites.Add((cls, $"{kind} `{describe()}`"));
    }

    private List<string> Resolve(Expr e, Ctx c)
    {
        var members = new List<string>();
        var cur = e;
        while (cur is MemberExpr m)
        {
            members.Insert(0, m.Member);
            cur = m.Target;
        }
        if (cur is not IdentExpr id) return [];
        var root = id.Name;
        string Suffix(int skip) => string.Concat(members.Skip(skip).Select(x => "." + x));

        if (c.MsgParam is not null && root == c.MsgParam)
            return members.Count == 0 ? [] : [$"msg:{c.MsgType}.{members[0]}{Suffix(1)}"];
        if (c.JudgeLocals.TryGetValue(root, out var judge))
            return members.Count == 0 ? [] : [$"judge:{judge}.{members[0]}{Suffix(1)}"];
        if (c.Locals.TryGetValue(root, out var local))
            return [local + Suffix(0)];
        if (c.QuantVar is not null && root == c.QuantVar)
            return members.Count == 0 || c.QuantActor is null ? [] : [$"state:{c.QuantActor}.{members[0]}{Suffix(1)}"];
        if (c.Actor is not null && c.StateFields.Contains(root))
            return [$"state:{c.Actor}.{root}{Suffix(0)}"];
        if (c.Decision is not null && c.DecisionParams.Contains(root))
        {
            if (members.Count > 0 && _paramJudges.TryGetValue((c.Decision, root), out var judges))
                return judges.Select(j => $"judge:{j}.{members[0]}{Suffix(1)}").ToList();
            return [$"dparam:{c.Decision}.{root}{Suffix(0)}"];
        }
        if (c.Extern is not null)
        {
            if (root == "result") return [$"extret:{c.Extern}{Suffix(0)}"];
            if (c.ExternParams.Contains(root)) return [$"extparam:{c.Extern}.{root}{Suffix(0)}"];
        }
        return [];
    }

    private static bool IsComparison(string op) => op is "<" or "<=" or ">" or ">=" or "==" or "!=";

    /// <summary>Value-flow summary of an expression: which classes it carries and which literal constants it contains.</summary>
    private Info Collect(Expr e, Ctx c, bool orderedThreshold = false)
    {
        var info = new Info();
        switch (e)
        {
            case LiteralExpr lit:
                if (lit.Value is not null) info.Consts.Add(lit.Value);
                break;
            case TunableExpr t:
                info.Consts.Add(t.MinVal);
                info.Consts.Add(t.MaxVal);
                if (c.TunableKeys?.TryGetValue(t, out var tk) == true)
                {
                    info.Classes.Add(tk);
                    if (orderedThreshold && t.MinVal < t.DefaultVal && t.DefaultVal < t.MaxVal)
                        AddTo(_tunableDefaults, Find(tk), t.DefaultVal);
                    else
                        info.Consts.Add(t.DefaultVal);
                    foreach (var v in info.Consts) AddConst(tk, v, flow: true);
                }
                else info.Consts.Add(t.DefaultVal);
                break;
            case IdentExpr arg when c.EffectArguments?.TryGetValue(arg.Name, out var actual) == true:
                return actual;
            case IdentExpr or MemberExpr:
            {
                if (e is MemberExpr { Member: "status" }) JudgeStatusObserved = true;
                var classes = Resolve(e, c);
                if (classes.Count > 0) info.Classes.AddRange(classes);
                else if (e is IdentExpr id && id.Name != c.KeyField && !c.JudgeLocals.ContainsKey(id.Name))
                    info.Consts.Add(id.Name); // bare enum/role symbol
                break;
            }
            case UnaryExpr { Op: "-" } neg:
            {
                var inner = Collect(neg.Operand, c);
                info.Classes.AddRange(inner.Classes);
                info.Consts.AddRange(inner.Consts.Select(k => ExprEvaluator.IsNumeric(k) ? -ExprEvaluator.ToDouble(k) : k));
                info.Negated = !inner.Negated;
                info.Offsets = inner.Offsets.Select(o => -o).ToList();
                info.Approx = inner.Approx || inner.Abs;
                break;
            }
            case UnaryExpr u:
                Walk(u.Operand, c);
                break;
            case BinaryExpr { Op: "+" or "-" } b:
            {
                var l = Collect(b.Left, c);
                var r = Collect(b.Right, c);
                UnionAll(l.Classes.Concat(r.Classes));
                info.Classes.AddRange(l.Classes);
                info.Classes.AddRange(r.Classes);
                var lNums = l.Consts.Where(ExprEvaluator.IsNumeric).Select(ExprEvaluator.ToDouble).ToList();
                var rNums = r.Consts.Where(ExprEvaluator.IsNumeric).Select(ExprEvaluator.ToDouble).ToList();
                double sign = b.Op == "+" ? 1.0 : -1.0;
                if (l.Abs && !l.Approx && r.Classes.Count == 0 && rNums.Count > 0)
                {
                    // |±x + o| ± k
                    info.Negated = l.Negated;
                    info.Offsets = l.Offsets;
                    info.Abs = true;
                    info.AbsOuter = l.AbsOuter.SelectMany(o => rNums.Select(k => o + sign * k)).Distinct().ToList();
                    break;
                }
                if (r.Abs && !r.Approx && b.Op == "+" && l.Classes.Count == 0 && lNums.Count > 0)
                {
                    // k + |±x + o|
                    info.Negated = r.Negated;
                    info.Offsets = r.Offsets;
                    info.Abs = true;
                    info.AbsOuter = r.AbsOuter.SelectMany(o => lNums.Select(k => o + k)).Distinct().ToList();
                    break;
                }
                if (l.Classes.Count > 0 && r.Classes.Count == 0 && rNums.Count > 0)
                {
                    // (±x + o) ± k
                    info.Negated = l.Negated;
                    info.Offsets = l.Offsets.SelectMany(o => rNums.Select(k => o + sign * k)).Distinct().ToList();
                }
                else if (r.Classes.Count > 0 && l.Classes.Count == 0 && lNums.Count > 0)
                {
                    // k + (±x + o)  or  k - (±x + o)
                    info.Negated = b.Op == "+" ? r.Negated : !r.Negated;
                    info.Offsets = r.Offsets.SelectMany(o => lNums.Select(k => k + sign * o)).Distinct().ToList();
                }
                else if (l.Classes.Count == 0 && r.Classes.Count == 0)
                    info.Consts.AddRange(lNums.SelectMany(x => rNums.Select(y => (object)(x + sign * y))));
                else
                    info.Approx = true;
                info.Approx |= l.Approx || r.Approx || l.Abs || r.Abs;
                break;
            }
            case BinaryExpr b:
                Walk(b, c);
                break;
            case CallExpr call:
            {
                var args = call.Args.Select(a => Collect(a, c)).ToList();
                foreach (var a in call.Args) Walk(a, c);
                switch (call.FuncName)
                {
                    case "abs" when args.Count == 1:
                    {
                        var inner = args[0];
                        info.Classes.AddRange(inner.Classes);
                        info.Negated = inner.Negated;
                        info.Offsets = inner.Offsets;
                        info.Abs = inner.Classes.Count > 0;
                        info.Approx = inner.Approx || inner.Abs;
                        if (inner.Classes.Count == 0)
                            info.Consts.AddRange(inner.Consts.Select(k => ExprEvaluator.IsNumeric(k) ? Math.Abs(ExprEvaluator.ToDouble(k)) : k));
                        break;
                    }
                    case "min" or "max" or "abs":
                    {
                        // Each argument is `±x + o` for its class x; min/max equals one argument, so a constant
                        // compared with the result (or a constant argument where min/max switches) is solved through
                        // every argument's sign and offset.
                        var classArgs = args.Where(a => a.Classes.Count > 0).ToList();
                        var classes = classArgs.SelectMany(a => a.Classes).ToList();
                        UnionAll(classes);
                        var constArgs = args.Where(a => a.Classes.Count == 0).SelectMany(a => a.Consts).ToList();
                        foreach (var a in classArgs)
                            foreach (var cls in a.Classes)
                                foreach (var k in constArgs)
                                {
                                    if (!ExprEvaluator.IsNumeric(k)) { AddConst(cls, k); continue; }
                                    foreach (var o in a.Offsets) AddConst(cls, a.Solve(ExprEvaluator.ToDouble(k), o));
                                }
                        info.Classes.AddRange(classes);
                        if (classes.Count == 0) info.Consts.AddRange(constArgs);
                        bool sameSign = classArgs.Select(a => a.Negated).Distinct().Count() <= 1;
                        if (classArgs.Count > 0 && sameSign)
                        {
                            info.Negated = classArgs[0].Negated;
                            info.Offsets = classArgs.SelectMany(a => a.Offsets).Distinct().ToList();
                        }
                        // Mixed signs keep only the unnegated solution of a compared constant.
                        info.Approx = call.FuncName == "abs" || args.Any(a => a.Approx || a.Abs) || !sameSign;
                        break;
                    }
                    case "size" or "len" or "count" when args.Count == 1:
                        // Set elements flow into the set's class; do not mistake cardinality for element length. A
                        // local or state value may alias a collection (`let xs = m.tags`), so it gets both classes.
                        foreach (var cls in args[0].Classes)
                        {
                            if (IsCollectionClass(cls)) info.Classes.Add($"card:{cls}");
                            if (!_setFields.Contains(cls)) info.Classes.Add(LenClass(cls));
                        }
                        if (args[0].Classes.Count == 0)
                            info.Consts.AddRange(args[0].Consts.OfType<string>().Select(s => (object)s.Length));
                        break;
                    case "is_empty" or "non_empty" or "not_empty":
                        foreach (var cls in args.SelectMany(a => a.Classes)) AddConst(cls, "");
                        break;
                }
                break;
            }
            case SetLiteralExpr set:
                foreach (var el in set.Elements)
                {
                    var ei = Collect(el, c);
                    info.Classes.AddRange(ei.Classes);
                    info.Consts.AddRange(ei.Consts);
                }
                break;
        }
        return info;
    }

    private void RecordSum(Expr expr, Info sum, Info threshold)
    {
        if (expr is not BinaryExpr { Op: "+", Left: IdentExpr or MemberExpr, Right: IdentExpr or MemberExpr } ||
            sum.Classes.Count != 2 || threshold.Classes.Count != 0) return;
        var root = Find(sum.Classes[0]);
        foreach (var value in threshold.Consts.Where(ExprEvaluator.IsNumeric))
        {
            var total = ExprEvaluator.ToDouble(value);
            AddTo(_sums, root, total);
            AddConst(root, total / 2);
        }
    }

    /// <summary>Visits every comparison inside a boolean/value expression and records its constants per class.</summary>
    private void Walk(Expr e, Ctx c)
    {
        switch (e)
        {
            case BinaryExpr b when IsComparison(b.Op):
            {
                bool ordered = b.Op is "<" or "<=" or ">" or ">=";
                var l = Collect(b.Left, c, ordered && b.Right is IdentExpr);
                var r = Collect(b.Right, c, ordered && b.Left is IdentExpr);
                RecordSum(b.Left, l, r);
                RecordSum(b.Right, r, l);
                // An affine comparison of a field with itself has no ordinary threshold at
                // which the result changes, but evaluating the offset can still overflow.
                foreach (var cls in l.Classes.Intersect(r.Classes))
                {
                    foreach (var offset in l.Offsets.Concat(r.Offsets).Where(o => o != 0 && double.IsInteger(o)))
                    {
                        var root = Find(cls);
                        if (!_checkedEdges.TryGetValue(root, out var edges)) _checkedEdges[root] = edges = [];
                        edges.Add(offset > 0 ? int.MaxValue : int.MinValue);
                    }
                }

                UnionAll(l.Classes.Concat(r.Classes));
                if (l.Classes.Concat(r.Classes).FirstOrDefault() is { } compared)
                {
                    var root = Find(compared);
                    _comparisonCounts[root] = _comparisonCounts.GetValueOrDefault(root) + 1;
                    if (b.Op is "==" or "!=") _equality.Add(root);
                }
                if (b.Op is "==" or "!=") _equalityOperands.UnionWith(l.Classes.Concat(r.Classes));
                if (l.Classes.Count > 0 && r.Classes.Count > 0)
                {
                    var root = Find(l.Classes[0]);
                    _relational.Add(root);
                    if (b.Left is IdentExpr or MemberExpr && b.Right is IdentExpr or MemberExpr)
                        _comparedValues.UnionWith(l.Classes.Concat(r.Classes));
                    if (l.Abs || r.Abs) MarkApprox(root, "abs", () => Print(b));
                    else if (!l.Approx && !r.Approx)
                    {
                        // (±x + lo) op (±y + ro): the comparison flips where x - y (same signs) or x + y (opposite
                        // signs) crosses a constant, which the domain must straddle.
                        foreach (var lo in l.Offsets)
                            foreach (var ro in r.Offsets)
                            {
                                var k = l.Negated ? lo - ro : ro - lo;
                                if (l.Negated != r.Negated) AddTo(_sums, root, k);
                                else if (k != 0.0) AddTo(_diffs, root, k);
                            }
                    }
                }
                foreach (var cls in l.Classes)
                    foreach (var k in r.Consts)
                        foreach (var o in l.Offsets) AddSolved(cls, k, l, o);
                foreach (var cls in r.Classes)
                    foreach (var k in l.Consts)
                        foreach (var o in r.Offsets) AddSolved(cls, k, r, o);
                if ((l.Approx || r.Approx) && l.Classes.Concat(r.Classes).FirstOrDefault() is { } any)
                    MarkApprox(any, l.Abs || r.Abs ? "abs" : l.Classes.Concat(r.Classes).Select(Find).Distinct().Count() > 1 ? "joint" : "arithmetic", () => Print(b));
                break;
            }
            case BinaryExpr { Op: "in" or "subset_of" } b:
            {
                var l = Collect(b.Left, c);
                var r = Collect(b.Right, c);
                // Element and collection values share a domain: literals added to the set must be tried as elements.
                UnionAll(l.Classes.Concat(r.Classes));
                if (l.Classes.Count > 0 && r.Classes.Count > 0)
                {
                    _relational.Add(Find(l.Classes[0]));
                    if (b.Op == "in") _valueMembership.UnionWith(r.Classes);
                    // `a subset_of b` depends on which values each side holds together, so both enumerate combinations.
                    else _valueMembership.UnionWith(l.Classes.Concat(r.Classes));
                }
                foreach (var cls in l.Classes)
                    foreach (var k in r.Consts) AddMembershipConst(cls, k);
                foreach (var cls in r.Classes)
                    foreach (var k in l.Consts) AddMembershipConst(cls, k);
                break;
            }
            case BinaryExpr { Op: "+" or "-" }:
                Collect(e, c);
                break;
            case BinaryExpr b:
                Walk(b.Left, c);
                Walk(b.Right, c);
                break;
            case UnaryExpr u:
                Walk(u.Operand, c);
                break;
            case CallExpr:
                Collect(e, c);
                break;
            case SetLiteralExpr set:
                foreach (var el in set.Elements) Walk(el, c);
                break;
            case MemberExpr { Member: "status" }:
                JudgeStatusObserved = true;
                break;
        }
    }
}
