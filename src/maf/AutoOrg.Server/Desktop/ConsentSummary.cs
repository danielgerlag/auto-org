using AutoOrg.Core;
using AutoOrg.Verify;

namespace AutoOrg.Server;

/// <summary>Plain-language facts for a consent page, derived from the org's declarations and bindings.</summary>
internal static class ConsentSummary
{
    /// <summary>Tools and externs the org declares that nothing is bound to.</summary>
    public static IReadOnlyList<string> Unconnected(OrgSpec spec, OrgBindingsConfig? bindings)
        => spec.Tools.Select(t => t.Name).Where(n => bindings?.ToolBindings.ContainsKey(n) != true)
            .Concat(spec.ExternFunctions.Select(e => e.Name).Where(n => bindings?.ExternBindings.ContainsKey(n) != true))
            .ToList();

    public static List<ProposalPoint> ForGoLive(OrgSpec spec, OrgBindingsConfig bindings, string? bindingsToml)
    {
        var points = new List<ProposalPoint>();
        foreach (var tool in spec.Tools.OrderByDescending(t => t.Effect == EffectKind.ExternalIrreversible))
        {
            var target = bindings.ToolBindings.TryGetValue(tool.Name, out var b) ? Describe(b) : "nothing";
            points.Add(tool.Effect switch
            {
                EffectKind.ExternalIrreversible => new("danger", $"{tool.Name} can take actions that can't be undone ({string.Join(", ", tool.Ops)}).", target),
                EffectKind.SandboxedMutating => new("warning", $"{tool.Name} can change things ({string.Join(", ", tool.Ops)}).", target),
                _ => new("info", $"{tool.Name} can read ({string.Join(", ", tool.Ops)}).", target)
            });
        }
        foreach (var (name, ext) in bindings.ExternBindings) points.Add(new("warning", $"{name} runs outside the organization.", ext.Backend));
        if (spec.Tools.Any(t => t.Effect == EffectKind.ExternalIrreversible))
            points.Add(spec.Roles.Count > 0
                ? new("info", $"People who can be asked to decide: {string.Join(", ", spec.Roles.Select(r => r.Name))}.")
                : new("danger", "Nobody is asked before those actions run. This organization has no human roles."));
        if (spec.Agents.Count > 0)
            points.Add(new("info", $"AI agents taking part: {string.Join(", ", spec.Agents.Select(a => a.Name))}."));
        if (DesktopProfile.SecretNames(bindingsToml) is { Count: > 0 } secrets)
            points.Add(new("warning", $"It can use these stored secrets: {string.Join(", ", secrets)}."));
        points.Add(Rules(spec) is { Count: > 0 } rules
            ? new("info", $"Checked rules: {string.Join(", ", rules)}.")
            : new("danger", "No rules were checked. Nothing proves when its tools may run."));
        return points;
    }

    public static List<ProposalPoint> ForChange(OrgSpec current, OrgSpec next, string? currentBindings, string? nextBindings, CancellationToken ct)
    {
        var points = new List<ProposalPoint>();
        if ((currentBindings ?? "") != (nextBindings ?? ""))
            points.Add(new("danger", "Changes what its tools connect to.", LineChanges(currentBindings ?? "", nextBindings ?? "")));

        var impact = PolicyImpactAnalyzer.Analyze(current, next, new PolicyImpactOptions { MaxStates = 50_000 }, ct);
        foreach (var g in impact.Guarantees.Where(g => g.Status == ImpactStatus.Confirmed))
            points.Add(new("danger",
                g.Declaration == "withdrawn" && g.CandidateResult != "violated"
                    ? $"Drops the rule {g.Name}."
                    : $"Breaks the rule {g.Name}.",
                Plain($"{g.BaselineText}\n{g.Detail}")));
        foreach (var g in impact.Guarantees.Where(g => g.Status is ImpactStatus.Potential or ImpactStatus.Unsupported))
            points.Add(new("warning", $"May weaken the rule {g.Name}.", Plain(g.Detail)));
        foreach (var f in impact.Findings)
            points.Add(new(f.Category is "approval-gate" or "permission" or "effect-guard" ? "danger" : "warning", Plain(f.Title), Plain(f.Detail)));
        if (points.Count == 0) points.Add(new("warning", "Changes its rules or wording. No weakened rule was found, within the limits of the check."));
        return points;
    }

    /// <summary>The impact report compares a "baseline" with a "candidate"; an owner compares what runs now with what was asked for.</summary>
    private static string Plain(string text) => text.Replace("`", "").Replace("re-checked below from the baseline", "checked against the new version")
        .Replace("The baseline", "The current version").Replace("the baseline", "the current version")
        .Replace("The candidate", "The new version").Replace("the candidate", "the new version");

    /// <summary>The names of every rule the model checker checks.</summary>
    public static IReadOnlyList<string> Rules(OrgSpec spec)
        => spec.Verifications.SelectMany(v => v.Invariants.Select(i => i.Name)
                .Concat(v.Temporals.Select(t => t.Name)).Concat(v.EffectList.Select(e => e.Name))
                .Concat((v.Responses ?? []).Select(r => r.Name)).Concat((v.Precedences ?? []).Select(p => p.Name)))
            .Distinct(StringComparer.Ordinal).ToList();

    private static string Describe(ToolBindingEntry b) => b.Backend switch
    {
        _ when !string.IsNullOrWhiteSpace(b.Url) => $"Connects to {b.Url}",
        _ when !string.IsNullOrWhiteSpace(b.Command) => $"Runs on this computer: {string.Join(' ', new[] { b.Command }.Concat(b.Args ?? []))}",
        _ => b.Backend
    };

    private static string LineChanges(string before, string after)
    {
        var old = before.Split('\n').Select(l => l.TrimEnd()).ToList();
        var now = after.Split('\n').Select(l => l.TrimEnd()).ToList();
        return string.Join('\n', old.Except(now).Select(l => "- " + l).Concat(now.Except(old).Select(l => "+ " + l)));
    }
}
