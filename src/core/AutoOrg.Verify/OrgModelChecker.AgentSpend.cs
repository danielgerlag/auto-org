using AutoOrg.Core;

namespace AutoOrg.Verify;

public static partial class OrgModelChecker
{
    internal readonly record struct AgentSpend(decimal Total, int Calls, int Parent, string Tool, ToolOpDecl? Op)
    {
        public double Usd => (double)Total;
    }

    // Breadth-first by call count: for equal totals only the shortest witness is needed. Tool identity and
    // order aren't observed, and every continuation of a longer witness also fits after the shortest one.
    // An activation that emits keeps one turn for the emit, so it makes at most `turns - 1` priced calls; one that
    // escalates instead may spend every turn on them (<paramref name="maxCalls"/> = `turns`).
    internal static List<AgentSpend> AgentToolSpends(AgentDecl agent, OrgSpec spec, int maxStates, int? maxCalls = null)
    {
        int callLimit = maxCalls ?? agent.MaxTurns - 1;
        const int maxChoices = 10_000, maxExtensions = 1_000_000;
        var limit = Math.Min(maxStates, maxChoices);
        var spends = new List<AgentSpend> { new(0, 0, -1, "", null) };
        if (callLimit <= 0 || agent.Tools.Count == 0) return spends;

        // Add prices exactly, not as binary doubles. Rounding a price before summing could erase a
        // reachable charge, so refuse prices outside the checker's six-decimal cost model.
        var prices = new Dictionary<decimal, (string Tool, ToolOpDecl Op)>();
        foreach (var binding in agent.Tools)
        {
            var tool = spec.Tools.FirstOrDefault(t => t.Name == binding.ToolName);
            if (tool is null || tool.CostUsd <= 0) continue;
            var op = tool.OpDecls.FirstOrDefault(o => binding.AllowedOps is null || binding.AllowedOps.Contains(o.Name));
            if (op is null) continue;
            if (!double.IsFinite(tool.CostUsd) || tool.CostUsd >= (double)decimal.MaxValue
                || Math.Round(tool.CostUsd, 6) != tool.CostUsd || (double)(decimal)tool.CostUsd != tool.CostUsd)
                throw new ExpansionException($"Agent '{agent.Name}' tool '{tool.Name}' cost cannot be represented exactly at six decimal places.", "Unsupported");
            prices.TryAdd((decimal)tool.CostUsd, (tool.Name, op));
        }

        var seen = new HashSet<decimal> { 0 };
        int extensions = 0;
        for (int i = 0; i < spends.Count && spends[i].Calls < callLimit; i++)
        {
            var parent = spends[i];
            foreach (var (price, call) in prices)
            {
                if (++extensions > maxExtensions)
                    throw new ExpansionException($"Agent '{agent.Name}' tool spend exceeded {maxExtensions} price combinations.");
                if (price > decimal.MaxValue - parent.Total)
                    throw new ExpansionException($"Agent '{agent.Name}' tool spend is outside the supported numeric range.", "Unsupported");
                decimal total = parent.Total + price;
                if (total - price != parent.Total || total - parent.Total != price
                    || (double)total >= (double)decimal.MaxValue || (decimal)(double)total != total)
                    throw new ExpansionException($"Agent '{agent.Name}' tool spend cannot be represented exactly.", "Unsupported");
                if (!seen.Add(total)) continue;
                if (spends.Count >= limit)
                    throw new ExpansionException($"Agent '{agent.Name}' tool spend exceeded {limit} distinct totals.");
                spends.Add(new(total, parent.Calls + 1, i, call.Tool, call.Op));
            }
        }
        return spends;
    }

    /// <summary>Reconstruct a shortest legal sequence of priced calls for a recorded emit, including older traces.</summary>
    public static IReadOnlyList<(string Tool, ToolOpDecl Op)>? ResolveAgentToolSpend(AgentDecl agent, OrgSpec spec, double usd, bool escalation = false)
    {
        List<AgentSpend> spends;
        try { spends = AgentToolSpends(agent, spec, int.MaxValue, escalation ? agent.MaxTurns : null); }
        catch (ExpansionException) { return null; }
        int i = spends.FindIndex(s => s.Usd == usd);
        if (i < 0) return null;
        var calls = new List<(string Tool, ToolOpDecl Op)>();
        for (; i > 0; i = spends[i].Parent)
            calls.Add((spends[i].Tool, spends[i].Op!));
        calls.Reverse();
        return calls;
    }
}
