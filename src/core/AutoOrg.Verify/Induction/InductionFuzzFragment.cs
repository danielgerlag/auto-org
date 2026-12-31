using AutoOrg.Core;

namespace AutoOrg.Verify.Induction;

public static class InductionFuzzFragment
{
    public static IReadOnlyList<string> OutsideReasons(OrgSpec spec) => InductionFragment.OutsideReasons(spec);

    /// <summary>Why <paramref name="obligation"/>'s cone of influence lies outside the fragment; null when its subject is unknown or not eligible.</summary>
    public static IReadOnlyList<string>? OutsideReasons(OrgSpec spec, InductionObligation obligation)
    {
        IReadOnlyList<string>? roots;
        if (obligation.Kind == "invariant")
        {
            roots = [obligation.Subject.Split('.', 2)[0]];
        }
        else if (obligation.Kind == "effect")
        {
            var match = spec.Verifications
                .SelectMany(v => v.EffectList.Select(e => (Verify: v.Name, Effect: e)))
                .FirstOrDefault(x => $"{x.Verify}.{x.Effect.Name}" == obligation.Subject);
            roots = match.Effect is null ? null : InductionFragment.Roots(spec, "effect", match.Verify, match.Effect.Name);
        }
        else
        {
            roots = InductionFragment.Roots(spec, obligation.Kind, "", obligation.Subject);
        }
        return roots is null ? null : InductionFragment.OutsideReasons(spec, roots);
    }

    /// <summary>Whether a proved obligation of <paramref name="spec"/> is covered by the differential fuzzer.</summary>
    public static bool Covers(OrgSpec spec, InductionObligation obligation) =>
        obligation.Kind is "invariant" or "guarantee" or "assumption" or "effect" && OutsideReasons(spec, obligation) is { Count: 0 };
}
