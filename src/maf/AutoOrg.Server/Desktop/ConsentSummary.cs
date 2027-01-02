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

    /// <summary>What no organization may be when its tools act for real, however it got here. Null when nothing is wrong.</summary>
    public static string? NotForLive(OrgSpec spec, OrgBindingsConfig? bindings)
    {
        try { EventSubscriptions.Check(spec, bindings); }
        catch (OrgBindingsValidationException ex) { return ex.Message; }
        return StaticAnalyzer.Analyze(spec).FirstOrDefault(d => d.Code == SpecCheck.AgentHoldsIrreversibleTool) is { } exposed ? exposed.Message
            : Unconnected(spec, bindings) is { Count: > 0 } missing
                ? $"{string.Join(", ", missing)} {(missing.Count == 1 ? "isn't" : "aren't")} connected to anything. Add a binding for each, then try again."
                : null;
    }

    public static List<ProposalPoint> ForGoLive(OrgSpec spec, OrgBindingsConfig bindings, string? bindingsToml)
    {
        var points = new List<ProposalPoint>();
        foreach (var tool in spec.Tools.OrderByDescending(t => t.Effect == EffectKind.ExternalIrreversible))
        {
            var target = bindings.ToolBindings.TryGetValue(tool.Name, out var b) ? Describe(b) : "nothing";
            points.Add(tool.Effect switch
            {
                EffectKind.ExternalIrreversible => new("danger", $"{tool.Name} can take actions that can't be undone ({string.Join(", ", tool.Ops)}).",
                    $"{target}\n{string.Join('\n', tool.Ops.Select(op => ApprovalRule(spec, tool.Name, op)))}"),
                EffectKind.SandboxedMutating => new("warning", $"{tool.Name} is described as making changes that can be undone ({string.Join(", ", tool.Ops)}). That isn't checked.", target),
                _ => new("warning", $"{tool.Name} is described as only reading ({string.Join(", ", tool.Ops)}). That isn't checked, and it can run without asking anyone.", target)
            });
        }
        foreach (var (name, memory) in bindings.MemoryBindings)
            points.Add(new("warning", $"Stores {name} using {memory.Backend}.",
                "This provider can read and write the organization's live memory."));
        foreach (var provider in bindings.ModelTiers.Values.Select(t => t.Provider)
                     .Concat(bindings.DecisionTiers.Values.Select(t => t.Provider)).Distinct(StringComparer.OrdinalIgnoreCase))
            points.Add(new("info", $"Sends model requests to {provider}."));
        foreach (var connection in bindings.Messaging.Connections.Values)
            points.Add(new("warning", $"Connects to {connection.Provider} for messages on {connection.Name}.",
                "This organization can receive messages or publish outputs without further approval."));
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
        _ when !string.IsNullOrWhiteSpace(b.Command) => $"Runs on this computer: {string.Join(' ', new[] { b.Command }.Concat(b.Args ?? []))}{string.Concat((b.Env ?? new Dictionary<string, string>()).Select(v => $"\n{v.Key} = {v.Value}"))}",
        _ => b.Backend
    };

    /// <summary>What has been proven about asking a person first. Silence here would read as "it asks".</summary>
    private static string ApprovalRule(OrgSpec spec, string tool, string op)
    {
        var rules = spec.Verifications.SelectMany(v => v.EffectList).Where(e => e.ToolName == tool && e.OpName == op)
            .Select(e => e.Predicate is null ? "" : AorgSyntax.Print(e.Predicate)).Where(text => text.Contains("approved_by(", StringComparison.Ordinal)).ToList();
        return rules.Count > 0
            ? $"{op} asks a person first when: {string.Join("; ", rules)}"
            : $"{op}: no checked rule makes it ask a person first.";
    }

    private const int DiffLimit = 4_000;

    /// <summary>Removed and added lines in order, with a line of context. Moves show as both.</summary>
    internal static string LineChanges(string before, string after)
    {
        // Only the line ending every parser agrees on. Anything else is a character that differs, and is shown.
        var old = before.Replace("\r\n", "\n").Split('\n');
        var now = after.Replace("\r\n", "\n").Split('\n');
        var same = 0;
        while (same < old.Length && same < now.Length && old[same] == now[same]) same++;
        var end = 0;
        while (end < old.Length - same && end < now.Length - same && old[^(end + 1)] == now[^(end + 1)]) end++;
        (old, now) = (old[same..^end], now[same..^end]);
        if (old.Length > DiffLimit || now.Length > DiffLimit)
            throw new InvalidOperationException("This changes too many lines to show the owner what is different. Make it in smaller steps.");
        var common = new int[old.Length + 1, now.Length + 1];
        for (var i = old.Length - 1; i >= 0; i--)
            for (var j = now.Length - 1; j >= 0; j--)
                common[i, j] = old[i] == now[j] ? common[i + 1, j + 1] + 1 : Math.Max(common[i + 1, j], common[i, j + 1]);

        var lines = new List<(char Kind, string Text)>();
        for (int i = 0, j = 0; i < old.Length || j < now.Length;)
        {
            if (i < old.Length && j < now.Length && old[i] == now[j]) { lines.Add((' ', old[i])); i++; j++; }
            else if (j == now.Length || (i < old.Length && common[i + 1, j] >= common[i, j + 1])) lines.Add(('-', old[i++]));
            else lines.Add(('+', now[j++]));
        }
        bool Changed(int i) => i >= 0 && i < lines.Count && lines[i].Kind != ' ';
        var shown = new List<string>();
        var skipped = false;
        for (var i = 0; i < lines.Count; i++)
        {
            if (!Changed(i) && !Changed(i - 1) && !Changed(i + 1)) { skipped = true; continue; }
            if (skipped && shown.Count > 0) shown.Add("...");
            skipped = false;
            shown.Add($"{lines[i].Kind} {lines[i].Text}");
        }
        return string.Join('\n', shown);
    }
}
