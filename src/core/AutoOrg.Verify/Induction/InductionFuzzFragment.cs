using AutoOrg.Core;

namespace AutoOrg.Verify.Induction;

public static class InductionFuzzFragment
{
    public static IReadOnlyList<string> OutsideReasons(OrgSpec spec) => InductionFragment.OutsideReasons(spec);

    /// <summary>Whether a proved obligation of <paramref name="spec"/> is covered by the differential fuzzer.</summary>
    public static bool Covers(OrgSpec spec, InductionObligation obligation, IReadOnlyList<string>? outsideReasons = null) =>
        obligation.Kind is "invariant" or "guarantee" or "assumption" && (outsideReasons ?? OutsideReasons(spec)).Count == 0;
}
