using System.Globalization;
using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public static partial class OrgModelChecker
{
    /// <summary>
    /// Explored state graph. States are numbered in BFS order; each keeps a parent pointer and the step that first reached
    /// it instead of a copy of the whole trace. Only fair-cycle checks need edges and temporal truth values.
    /// </summary>
    private sealed class StateGraph(bool keepEdges)
    {
        public readonly record struct Edge(int To, int Class);

        public List<int> Parent { get; } = [];
        /// <summary>Fairness class of the step from the parent, used to re-find that step when replaying a trace.</summary>
        public List<int> ParentClass { get; } = [];
        public List<Fp128> Fp { get; } = [];
        public Dictionary<Fp128, int> Index { get; } = [];
        public bool KeepEdges { get; } = keepEdges;
        public List<List<Edge>> Edges { get; } = [];
        public List<ulong> Holds { get; } = [];
        public Dictionary<Slot, List<int>> Pending { get; } = [];
        /// <summary>States where a scope limit suppressed a step the runtime could take.</summary>
        public HashSet<int> LimitCut { get; } = [];

        public int Count => Parent.Count;

        public int Add(Fp128 fp, int parent, int parentClass)
        {
            int id = Parent.Count;
            Parent.Add(parent);
            ParentClass.Add(parentClass);
            Fp.Add(fp);
            Index[fp] = id;
            if (KeepEdges)
            {
                Edges.Add([]);
                Holds.Add(0);
            }
            return id;
        }

        public List<(int From, int To, int Class)> PathTo(int id)
        {
            var path = new List<(int, int, int)>();
            for (int i = id; i > 0; i = Parent[i])
                path.Add((Parent[i], i, ParentClass[i]));
            path.Reverse();
            return path;
        }
    }

    private static VerificationReport VerifyCore(OrgSpec spec, VerifyDecl verify, int maxStates, int? maxStatesCap,
        CoverageTracker coverage, Action<WorldState>? observe)
    {
        maxStates = IntBound(verify, "MaxStates", maxStates);
        if (maxStatesCap is int cap) maxStates = Math.Min(maxStates, cap);
        if (maxStates <= 0)
            return new VerificationReport(verify.Name, false, 0, 0, 0, $"StateLimitExceeded (maxStates={maxStates})", "StateLimitExceeded", null);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ctx = BuildContext(spec, verify, maxStates);
        ctx.Cov = coverage;
        // Discovery observes undeclared predicates. Preserve the original input domains, but don't
        // quotient away states that a new predicate might distinguish.
        var reductions = observe is null ? PlanReductions(ctx) : new ReductionPlan();
        WorldState initial;
        try { initial = BuildInitialState(spec, verify, ctx.Msgs); }
        catch (Exception ex) when (ex is OrgValueTypeException or InvalidOperationException or OverflowException)
        {
            return new(verify.Name, false, 0, 0, sw.ElapsedMilliseconds, $"EVAL_ERROR: {ex.Message}", "ContractViolation", null);
        }

        if (verify.Temporals.Count > 64)
            throw new NotSupportedException("At most 64 `temporal` properties per verify block are supported.");
        var graph = new StateGraph(verify.ChecksFairCycles);
        var initialFailure = verify.HasMonitors ? AdvanceMonitors(ctx, initial, null) : null;
        var sb = new StringBuilder(1024);
        graph.Add(Fingerprint(ctx, reductions, initial, sb), -1, -1);
        var queue = new Queue<(WorldState State, int Id)>();
        queue.Enqueue((initial, 0));

        int transitions = 0;
        double maxCost = 0.0;
        int maxTokens = 0, maxSteps = 0;

        VerificationReport Report(bool passed, string? property, string? kind, IReadOnlyList<VerificationStep>? trace, int? loopStart = null, IReadOnlyList<string>? extraWarnings = null, IReadOnlyDictionary<string, double>? tunables = null, int? propertyIndex = null)
        {
            sw.Stop();
            return new VerificationReport(verify.Name, passed, graph.Count, transitions, sw.ElapsedMilliseconds, property, kind, trace,
                maxCost, maxTokens, maxSteps, Warnings: extraWarnings, LoopStartIndex: loopStart, Reductions: reductions.Applied,
                CounterexampleTunables: tunables is { Count: > 0 } ? tunables : null)
            {
                ViolatedPropertyIndex = propertyIndex,
                Assumptions = DescribeAssumptions(verify),
                EffectiveLimits = new Dictionary<string, string>
                {
                    ["MaxStates"] = ctx.MaxStates.ToString(CultureInfo.InvariantCulture),
                    ["MaxMailboxes"] = ctx.MaxMailbox.ToString(CultureInfo.InvariantCulture),
                    ["MaxAgentSteps"] = ctx.MaxAgentSteps.ToString(CultureInfo.InvariantCulture),
                    ["MaxRepeatTicks"] = ctx.MaxRepeatTicks.ToString(CultureInfo.InvariantCulture),
                    ["MaxSuspendedTurns"] = ctx.MaxSuspendedTurns.ToString(CultureInfo.InvariantCulture),
                    [MaxWorldInputsPerKeyBound] = ctx.MaxWorldPerKey.ToString(CultureInfo.InvariantCulture),
                    [MaxAgentEmitsPerActivationBound] = ctx.MaxEmitsPerActivation.ToString(CultureInfo.InvariantCulture),
                    [AgentKeyPinningBound] = ctx.PinAgentKeys.ToString(),
                    ["AgentStepCostUsd"] = ctx.AgentStepCostUsd.ToString("R", CultureInfo.InvariantCulture),
                    ["AgentStepTokens"] = ctx.AgentStepTokens.ToString(CultureInfo.InvariantCulture)
                }
            };
        }

        VerificationReport MonitorReport(MonitorFailure failure, IReadOnlyList<VerificationStep> trace, int? loopStart = null, IReadOnlyDictionary<string, double>? tunables = null)
        {
            var why = ExplainMonitor(verify, failure, trace);
            return Report(false, why.Property, failure.Kind, trace, loopStart,
                [$"{why.Property}: {why.Instance}: {failure.Reason}."], tunables) with { MonitorViolation = why };
        }

        // Invariants are checked when a state is first reached (like TLC), so a violation at depth d is reported before any
        // failing transition out of a depth-d state: the counterexample stays a shortest one.
        ctx.Cov?.ObserveState(initial);
        observe?.Invoke(initial);
        if (FirstViolatedIndex(initial, verify.Invariants) is { } violatedInitially)
            return Report(false, verify.Invariants[violatedInitially].Name, "SafetyInvariant", [], propertyIndex: violatedInitially);
        if (initialFailure is not null) return MonitorReport(initialFailure, []);

        int layerEnd = 0;
        (int From, Successor Step)? failedEdge = null;
        while (queue.Count > 0 && graph.Count < maxStates)
        {
            var (curr, ci) = queue.Dequeue();
            if (ci > layerEnd)
            {
                if (failedEdge is not null) break;
                layerEnd = graph.Count - 1;
            }
            if (failedEdge is not null && curr.PendingResponses.Count == 0) continue;
            if (curr.CorrelationCostUsd > maxCost) maxCost = curr.CorrelationCostUsd;
            if (curr.CorrelationTokens > maxTokens) maxTokens = curr.CorrelationTokens;
            if (curr.AgentStepCount > maxSteps) maxSteps = curr.AgentStepCount;

            ctx.Cov?.ObserveState(curr);
            if (graph.KeepEdges)
            {
                ulong holds = 0;
                for (int t = 0; t < verify.Temporals.Count; t++)
                    if (FindAssertionViolation(curr, verify.Temporals[t]) is null) holds |= 1UL << t;
                graph.Holds[ci] = holds;
                foreach (var (slot, deadline) in curr.PendingResponses)
                {
                    if (deadline is not null) continue;
                    if (!graph.Pending.TryGetValue(slot, out var nodes)) graph.Pending.Add(slot, nodes = []);
                    nodes.Add(ci);
                }
            }

            List<Successor> successors;
            ctx.CutByLimit = false;
            try { successors = Expand(ctx, curr); }
            catch (ExpansionException ex) { return Report(false, ex.Message, ex.Kind, null); }
            // A stop here is shorter than a missed deadline on an edge out of this BFS layer.
            if (curr.PendingResponses.Count > 0 && successors.All(s => s.FairClass < 0 && s.Failure is null))
            {
                var (trace, tunables) = ReplayPath(ctx, reductions, graph, initial, graph.PathTo(ci));
                var reason = successors.Count == 0 ? "terminal state" : "only optional steps remain (world inputs or timer loss)";
                if (ctx.CutByLimit)
                    reason += "; a scope limit suppressed further steps (see the `Bound:` warnings), so the runtime could continue and this may be a false alarm. Raise the limit to check it";
                return MonitorReport(new(curr.PendingResponses.Keys.First(), "TemporalLiveness",
                    $"response still pending ({reason})"), trace, tunables: tunables);
            }
            if (ctx.CutByLimit && graph.KeepEdges) graph.LimitCut.Add(ci);
            if (failedEdge is not null) continue;
            foreach (var s in successors)
            {
                if (s.Failure is null && s.MonitorFailure is null) continue;
                transitions++;
                if (s.MonitorFailure is not null)
                {
                    failedEdge = (ci, s);
                    break;
                }
                if (s.FailureKind == "StateLimitExceeded")
                    return Report(false, s.Failure, s.FailureKind, null);
                ctx.Cov?.ObserveState(s.Next);
                var (trace, tunables) = ReplayPath(ctx, reductions, graph, initial, graph.PathTo(ci), s);
                // The binder requires effect names to be unique within this scenario.
                int? effectIndex = s.FailureKind == "EffectViolation"
                    ? Enumerable.Range(0, verify.EffectList.Count).Single(i => verify.EffectList[i].Name == s.Failure)
                    : null;
                return Report(false, s.Failure, s.FailureKind, trace, tunables: tunables, propertyIndex: effectIndex);
            }
            if (failedEdge is not null) continue;

            var chosen = reductions.Por is { } por ? por.Select(ctx, reductions, curr, successors, graph, sb) : null;
            foreach (var s in successors)
            {
                if (chosen is not null && !chosen.Contains(s)) continue;
                transitions++;
                var fp = Fingerprint(ctx, reductions, s.Next, sb);
                if (!graph.Index.TryGetValue(fp, out var ni))
                {
                    if (graph.Count >= maxStates)
                        return Report(false, $"StateLimitExceeded (maxStates={maxStates})", "StateLimitExceeded", null);
                    ni = graph.Add(fp, ci, s.FairClass);
                    observe?.Invoke(s.Next);
                    if (FirstViolatedIndex(s.Next, verify.Invariants) is { } violated)
                    {
                        ctx.Cov?.ObserveState(s.Next);
                        var (trace, tunables) = ReplayPath(ctx, reductions, graph, initial, graph.PathTo(ni));
                        return Report(false, verify.Invariants[violated].Name, "SafetyInvariant", trace, tunables: tunables, propertyIndex: violated);
                    }
                    queue.Enqueue((s.Next, ni));
                }
                if (graph.KeepEdges)
                    graph.Edges[ci].Add(new StateGraph.Edge(ni, s.FairClass));
            }
        }

        if (failedEdge is { } edge)
        {
            var (trace, tunables) = ReplayPath(ctx, reductions, graph, initial, graph.PathTo(edge.From), edge.Step);
            return MonitorReport(edge.Step.MonitorFailure!, trace, tunables: tunables);
        }

        // Fail closed if the state-space budget ran out before the queue drained.
        if (queue.Count > 0)
            return Report(false, $"StateLimitExceeded (maxStates={maxStates}, remaining={queue.Count})", "StateLimitExceeded", null);

        if (graph.KeepEdges)
        {
            ctx.Cov?.ObserveInitialTemporals(initial, graph.Holds[0]);
            for (int t = 0; t < verify.Temporals.Count; t++)
            {
                var witness = FindLivenessWitness(ctx, reductions, graph, initial, t);
                if (witness is not null)
                    return Report(false, verify.Temporals[t].Name, "TemporalLiveness", witness.Trace, witness.LoopStart, witness.Notes, witness.Tunables, propertyIndex: t);
            }
            if (FindPendingWitness(graph) is { } pending)
            {
                var (trace, tunables) = ReplayPath(ctx, reductions, graph, initial, pending.Path);
                return MonitorReport(pending.Failure, trace, pending.LoopStart, tunables);
            }
        }

        return Report(true, null, null, null);
    }

    private static VerificationStep MakeStep(Successor s) =>
        new(s.Principal, s.Action, s.Next.Summarize()) { Event = s.Event };

    private static Fp128 Fingerprint(CheckerContext ctx, ReductionPlan plan, WorldState state, StringBuilder sb)
    {
        bool preserveSuspensionOrder = ctx.Verify.ChecksFairCycles;
        sb.Clear();
        state.Render(sb, null, ctx.BlockId, preserveSuspensionOrder);
        var best = Fp128.Of(sb);
        if (plan.Renamings is { } renamings)
        {
            foreach (var map in renamings)
            {
                sb.Clear();
                state.Render(sb, map, ctx.BlockId, preserveSuspensionOrder);
                var fp = Fp128.Of(sb);
                if (fp.CompareTo(best) < 0) best = fp;
            }
        }
        return best;
    }

    private sealed record LivenessWitness(List<VerificationStep> Trace, int? LoopStart, List<string> Notes, IReadOnlyDictionary<string, double>? Tunables = null);

    /// <summary>
    /// `eventually P` fails iff some path keeps P false forever under weak fairness: either it reaches a state where no
    /// fairly scheduled step is enabled (it may stop there; lost timers are never forced), or it enters a
    /// cycle of P-false states in which every fairness class enabled throughout the cycle is also taken on it.
    /// </summary>
    private static LivenessWitness? FindLivenessWitness(CheckerContext ctx, ReductionPlan plan, StateGraph g, WorldState initial, int t)
    {
        bool Bad(int i) => (g.Holds[i] & (1UL << t)) == 0;
        if (!Bad(0)) return null;

        // P-false states reachable from the initial state through P-false states, with BFS parents for the prefix.
        var parent = new Dictionary<int, (int From, int Class)> { [0] = (-1, -1) };
        var order = new List<int> { 0 };
        for (int qi = 0; qi < order.Count; qi++)
        {
            int u = order[qi];
            foreach (var e in g.Edges[u])
            {
                if (!Bad(e.To) || parent.ContainsKey(e.To)) continue;
                parent[e.To] = (u, e.Class);
                order.Add(e.To);
            }
        }

        List<(int From, int To, int Class)> PrefixTo(int target)
        {
            var path = new List<(int, int, int)>();
            for (int v = target; v != 0; v = parent[v].From)
                path.Add((parent[v].From, v, parent[v].Class));
            path.Reverse();
            return path;
        }

        // Witness (a): the path may stop in a state with no fairly scheduled step enabled. Prefer a state where no
        // scope limit suppressed a step: there, the stop is real rather than an artifact of the bounds.
        foreach (var u in order.Where(u => !g.LimitCut.Contains(u)).Concat(order.Where(g.LimitCut.Contains)))
        {
            if (g.Edges[u].Any(e => e.Class >= 0)) continue;
            var (trace, tunables) = ReplayPath(ctx, plan, g, initial, PrefixTo(u));
            var note = g.Edges[u].Count == 0
                ? $"Liveness: the trace ends in a terminal state where `{ctx.Verify.Temporals[t].Name}` never holds."
                : $"Liveness: the trace may stop where `{ctx.Verify.Temporals[t].Name}` never holds: only optional steps remain (world inputs or timer loss).";
            var notes = new List<string> { note };
            if (g.LimitCut.Contains(u))
                notes.Add("Liveness: the trace stops only because a scope limit suppressed further steps (see the `Bound:` warnings); the runtime could continue, so this may be a false alarm. Raise the limit to check it.");
            return new LivenessWitness(trace, null, notes, tunables);
        }

        // Witness (b): a fair cycle of P-false states.
        var badSet = new HashSet<int>(order);
        foreach (var scc in StronglyConnectedComponents(order, u => g.Edges[u].Where(e => badSet.Contains(e.To)).Select(e => e.To)))
        {
            var members = new HashSet<int>(scc);
            bool nontrivial = scc.Count > 1 || g.Edges[scc[0]].Any(e => e.To == scc[0]);
            if (!nontrivial) continue;
            var loop = FairLoop(g, members, scc.OrderBy(n => order.IndexOf(n)).First());
            if (loop is null) continue;
            var prefix = PrefixTo(loop[0].From);
            var (trace, tunables) = ReplayPath(ctx, plan, g, initial, [.. prefix, .. loop]);
            var notes = new List<string>
            {
                $"Liveness: steps {prefix.Count + 1}-{trace.Count} repeat forever and `{ctx.Verify.Temporals[t].Name}` never holds (the loop respects all weak fairness assumptions)."
            };
            if (plan.Renamings is not null)
                notes.Add("Liveness: with symmetry reduction the loop returns to its first state up to a renaming of interchangeable `Id` values.");
            return new LivenessWitness(trace, prefix.Count, notes, tunables);
        }
        return null;
    }

    /// <summary>
    /// A closed walk from <paramref name="entry"/> inside the SCC that is weakly fair: for every class enabled somewhere in
    /// the SCC it either takes a step of that class or visits a state where it is disabled. Null if no such walk exists
    /// (some class is enabled in every state of the SCC but never taken inside it).
    /// </summary>
    private static List<(int From, int To, int Class)>? FairLoop(StateGraph g, HashSet<int> members, int entry)
    {
        // Class IDs can grow with newly reached keys. Use the sparse outgoing edges, including exits for
        // enabledness, but count only internal edges as taken on the loop.
        var somewhere = new HashSet<int>();
        var everywhere = g.Edges[entry].Select(e => e.Class).Where(c => c >= 0).ToHashSet();
        var taken = new HashSet<int>();
        var enabled = new HashSet<int>();
        foreach (int u in members)
        {
            enabled.Clear();
            foreach (var edge in g.Edges[u])
            {
                if (edge.Class < 0) continue;
                enabled.Add(edge.Class);
                if (members.Contains(edge.To)) taken.Add(edge.Class);
            }
            somewhere.UnionWith(enabled);
            everywhere.IntersectWith(enabled);
        }
        if (!everywhere.IsSubsetOf(taken)) return null;

        var loop = new List<(int From, int To, int Class)>();
        int cur = entry;
        foreach (int cls in somewhere.Order())
        {
            if (taken.Contains(cls))
            {
                var seg = PathWithin(g, members, cur, u => g.Edges[u].Any(e => e.Class == cls && members.Contains(e.To)));
                loop.AddRange(seg);
                cur = seg.Count > 0 ? seg[^1].To : cur;
                var edge = g.Edges[cur].First(e => e.Class == cls && members.Contains(e.To));
                loop.Add((cur, edge.To, cls));
                cur = edge.To;
            }
            else
            {
                var seg = PathWithin(g, members, cur, u => !g.Edges[u].Any(e => e.Class == cls));
                loop.AddRange(seg);
                if (seg.Count > 0) cur = seg[^1].To;
            }
        }
        if (cur != entry || loop.Count == 0)
        {
            // Close the walk: back to the entry, through at least one step.
            var back = loop.Count == 0
                ? PathWithin(g, members, cur, u => g.Edges[u].Any(e => e.To == entry), requireStep: false)
                : PathWithin(g, members, cur, u => u == entry);
            loop.AddRange(back);
            if (loop.Count == 0 || loop[^1].To != entry)
            {
                int last = loop.Count == 0 ? cur : loop[^1].To;
                var edge = g.Edges[last].First(e => e.To == entry);
                loop.Add((last, entry, edge.Class));
            }
        }
        return loop;
    }

    /// <summary>Shortest path inside <paramref name="members"/> from <paramref name="from"/> to a node satisfying <paramref name="goal"/>.</summary>
    private static List<(int From, int To, int Class)> PathWithin(StateGraph g, HashSet<int> members, int from, Func<int, bool> goal, bool requireStep = false)
    {
        if (!requireStep && goal(from)) return [];
        var prev = new Dictionary<int, (int From, int Class)> { [from] = (-1, -1) };
        var q = new Queue<int>();
        q.Enqueue(from);
        while (q.Count > 0)
        {
            int u = q.Dequeue();
            foreach (var e in g.Edges[u])
            {
                if (!members.Contains(e.To) || prev.ContainsKey(e.To)) continue;
                prev[e.To] = (u, e.Class);
                if (goal(e.To))
                {
                    var path = new List<(int, int, int)>();
                    for (int v = e.To; v != from; v = prev[v].From)
                        path.Add((prev[v].From, v, prev[v].Class));
                    path.Reverse();
                    return path;
                }
                q.Enqueue(e.To);
            }
        }
        throw new InvalidOperationException("Strongly connected component is not strongly connected.");
    }

    /// <summary>Iterative Tarjan over the given nodes; components are returned in reverse topological order.</summary>
    private static List<List<int>> StronglyConnectedComponents(IReadOnlyList<int> nodes, Func<int, IEnumerable<int>> successors)
    {
        var index = new Dictionary<int, int>();
        var low = new Dictionary<int, int>();
        var onStack = new HashSet<int>();
        var stack = new Stack<int>();
        var result = new List<List<int>>();
        int next = 0;
        foreach (var start in nodes)
        {
            if (index.ContainsKey(start)) continue;
            var call = new Stack<(int Node, IEnumerator<int> It)>();
            index[start] = low[start] = next++;
            stack.Push(start);
            onStack.Add(start);
            call.Push((start, successors(start).GetEnumerator()));
            while (call.Count > 0)
            {
                var (u, it) = call.Peek();
                if (it.MoveNext())
                {
                    int v = it.Current;
                    if (!index.ContainsKey(v))
                    {
                        index[v] = low[v] = next++;
                        stack.Push(v);
                        onStack.Add(v);
                        call.Push((v, successors(v).GetEnumerator()));
                    }
                    else if (onStack.Contains(v))
                    {
                        low[u] = Math.Min(low[u], index[v]);
                    }
                    continue;
                }
                call.Pop();
                if (low[u] == index[u])
                {
                    var comp = new List<int>();
                    int w;
                    do
                    {
                        w = stack.Pop();
                        onStack.Remove(w);
                        comp.Add(w);
                    } while (w != u);
                    result.Add(comp);
                }
                if (call.Count > 0)
                {
                    var p = call.Peek().Node;
                    low[p] = Math.Min(low[p], low[u]);
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Re-executes a path of state ids from the initial state to recover the concrete steps (states aren't stored).
    /// Each edge is matched by fingerprint and fairness class among the successors of the current concrete state.
    /// </summary>
    private static (List<VerificationStep> Steps, IReadOnlyDictionary<string, double> Tunables) ReplayPath(CheckerContext ctx, ReductionPlan plan, StateGraph g, WorldState initial, IEnumerable<(int From, int To, int Class)> path, Successor? failing = null)
    {
        var saved = ctx.Cov;
        ctx.Cov = null;
        ctx.RecordGuards = true;
        try
        {
            var sb = new StringBuilder(1024);
            var steps = new List<VerificationStep>();
            var allTunables = new Dictionary<string, double>(StringComparer.Ordinal);
            void CollectStepTunables(Successor s)
            {
                foreach (var (tk, tv) in s.Next.Tunables) allTunables[tk] = tv;
                var effects = s.Event switch
                {
                    ActorTurnEvent ate => ate.Effects,
                    ActorResumeEvent are => are.Effects,
                    TickEvent tke => tke.Effects,
                    _ => null
                };
                if (effects is not null)
                    foreach (var e in effects)
                        if (e.Tunables is not null)
                            foreach (var (tk, tv) in e.Tunables) allTunables[tk] = tv;
            }
            var cur = initial;
            foreach (var (_, to, cls) in path)
            {
                var target = g.Fp[to];
                var match = Expand(ctx, cur).FirstOrDefault(s => s.Failure is null && s.MonitorFailure is null && s.FairClass == cls && Fingerprint(ctx, plan, s.Next, sb) == target)
                    ?? throw new InvalidOperationException("Counterexample reconstruction diverged from the explored state graph.");
                CollectStepTunables(match);
                steps.Add(AttachTraceContext(MakeStep(match), cur, match.Next, match.Guards, ctx.Spec, ctx.Verify));
                cur = match.Next;
            }
            if (failing is not null)
            {
                // The failing transition itself, taken from the replayed state (a symmetric image of where it was found).
                var target = Fingerprint(ctx, plan, failing.Next, sb);
                var match = Expand(ctx, cur).FirstOrDefault(s => s.FailureKind == failing.FailureKind && s.MonitorFailure == failing.MonitorFailure
                    && (failing.FailureKind != "EffectViolation" || (s.Failure == failing.Failure && s.Action == failing.Action))
                    && (failing.MonitorFailure is null || s.FairClass == failing.FairClass) && Fingerprint(ctx, plan, s.Next, sb) == target)
                    ?? throw new InvalidOperationException("Counterexample reconstruction diverged from the explored state graph.");
                CollectStepTunables(match);
                steps.Add(AttachTraceContext(MakeStep(match), cur, match.Next, match.Guards, ctx.Spec, ctx.Verify));
                cur = match.Next;
            }
            return (steps, allTunables.Count > 0 ? allTunables : WorldState.EmptyTunables);
        }
        finally
        {
            ctx.Cov = saved;
            ctx.RecordGuards = false;
        }
    }
}
