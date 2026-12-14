using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public static partial class OrgModelChecker
{
    private sealed class ReductionPlan
    {
        /// <summary>Non-identity renamings of interchangeable `Id` values (symmetry reduction), or null when off.</summary>
        public List<Func<string, string>>? Renamings { get; set; }
        public PartialOrderReduction? Por { get; set; }
        public List<string> Applied { get; } = [];
    }

    private static ReductionPlan PlanReductions(CheckerContext ctx) => new();

    private sealed class PartialOrderReduction
    {
        public HashSet<Successor>? Select(CheckerContext ctx, ReductionPlan plan, WorldState curr, List<Successor> successors, StateGraph graph, StringBuilder sb) => null;
    }
}
