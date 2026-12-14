using System.Collections.Concurrent;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Visualizer;

namespace AutoOrg.Cli;

/// <summary>
/// Automatically derives representative dispatch scenarios straight from any `.aorg` spec's
/// `verify { world_emit ... bounds { ... } }` block — zero hard-coded domain examples!
/// </summary>
public static class WorldScenarioDeriver
{
    public static IReadOnlyList<VisualizerScenario> DeriveFromSpec(OrgSpec spec, int maxScenarios = 6)
    {
        var scenarios = new List<VisualizerScenario>();
        var enums = spec.Enums.ToDictionary(e => e.Name, e => e.Values, StringComparer.Ordinal);
        var msgs = spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);

        var verify = spec.Verifications.FirstOrDefault();
        if (verify is null) return scenarios;

        foreach (var ext in verify.ExternalEmits)
        {
            if (!msgs.TryGetValue(ext.MsgType, out var mdecl)) continue;

            // Build Cartesian combinations across bounded non-Id fields (capped cleanly)
            var fieldChoices = new List<(FieldDecl Field, List<object?> Values)>();
            foreach (var f in mdecl.Fields)
            {
                if (f.TypeName == "Id")
                {
                    fieldChoices.Add((f, ["ID-1"]));
                }
                else if (verify.Bounds.TryGetValue(f.Name, out var byField))
                {
                    fieldChoices.Add((f, byField.Cast<object?>().ToList()));
                }
                else if (verify.Bounds.TryGetValue(f.TypeName, out var byType))
                {
                    fieldChoices.Add((f, byType.Cast<object?>().ToList()));
                }
                else if (f.TypeName == "Bool")
                {
                    fieldChoices.Add((f, [false, true]));
                }
                else if (enums.TryGetValue(f.TypeName, out var evals))
                {
                    fieldChoices.Add((f, evals.Cast<object?>().ToList()));
                }
                else
                {
                    fieldChoices.Add((f, [$"Sample {f.Name} for {ext.MsgType}"]));
                }
            }

            var combos = new List<Dictionary<string, object?>> { new(StringComparer.Ordinal) };
            foreach (var (field, vals) in fieldChoices)
            {
                var next = new List<Dictionary<string, object?>>();
                foreach (var partial in combos)
                {
                    foreach (var v in vals)
                    {
                        next.Add(new Dictionary<string, object?>(partial, StringComparer.Ordinal) { [field.Name] = v });
                        if (next.Count >= maxScenarios) break;
                    }
                    if (next.Count >= maxScenarios) break;
                }
                combos = next;
            }

            int n = 0;
            foreach (var payload in combos)
            {
                n++;
                var nonIdSummary = string.Join(", ", mdecl.Fields
                    .Where(f => f.TypeName != "Id")
                    .Select(f => $"{f.Name}={payload[f.Name]}"));
                var title = string.IsNullOrEmpty(nonIdSummary) ? $"{ext.MsgType} #{n}" : $"{ext.MsgType} ({nonIdSummary})";
                if (title.Length > 44) title = title[..43] + "…";

                scenarios.Add(new VisualizerScenario(
                    Id: $"{ext.MsgType[..Math.Min(6, ext.MsgType.Length)].ToUpperInvariant()}-{n}",
                    Title: title,
                    Description: $"{ext.ExternalName} -> {ext.TargetActor}: {ext.MsgType}({nonIdSummary})",
                    ExternalSender: ext.ExternalName,
                    TargetActor: ext.TargetActor,
                    MsgType: ext.MsgType,
                    Payload: payload));

                if (scenarios.Count >= maxScenarios) return scenarios;
            }
        }

        return scenarios;
    }
}
