using AutoOrg.Core;

namespace AutoOrg.Verify.Induction;

public static class InductionFuzzFragment
{
    public static IReadOnlyList<string> OutsideReasons(OrgSpec spec) => InductionFragment.OutsideReasons(spec);

    /// <summary>Why <paramref name="obligation"/>'s cone of influence lies outside the fragment; null when its subject is unknown.</summary>
    public static IReadOnlyList<string>? OutsideReasons(OrgSpec spec, InductionObligation obligation)
    {
        var roots = obligation.Kind == "invariant"
            ? [obligation.Subject.Split('.', 2)[0]]
            : InductionFragment.Roots(spec, obligation.Kind, "", obligation.Subject);
        return roots is null ? null : InductionFragment.OutsideReasons(spec, roots);
    }

    /// <summary>Whether a proved obligation of <paramref name="spec"/> is covered by the differential fuzzer.</summary>
    public static bool Covers(OrgSpec spec, InductionObligation obligation) =>
        obligation.Kind is "invariant" or "guarantee" or "assumption" && OutsideReasons(spec, obligation) is { Count: 0 };
}
