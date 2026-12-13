using System.Collections.Concurrent;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Visualizer;

namespace AutoOrg.Cli;

/// <summary>
/// Domain-agnostic recording stub for any `.aorg` `tool` declaration (`--mock-tools`).
/// Logs every invocation (including post-commit Outbox `IdempotencyKey`) and returns a typed default.
/// </summary>
public sealed class RecordingMockToolAdapter(ToolDecl toolDecl) : IOrgToolAdapter
{
    public string ToolName => toolDecl.Name;
    public ConcurrentBag<(string Op, OrgCallContext Ctx, IReadOnlyDictionary<string, object?> Args)> Calls { get; } = [];

    public Task<object?> InvokeAsync(
        string opName,
        OrgCallContext ctx,
        IReadOnlyDictionary<string, object?> args,
        CancellationToken ct = default)
    {
        Calls.Add((opName, ctx, args));
        var op = toolDecl.OpDecls.FirstOrDefault(o => o.Name == opName);
        var argsText = string.Join(", ", args.Select(kv => $"{kv.Key}={kv.Value}"));
        var idemSuffix = ctx.IdempotencyKey is not null ? $", idem={ctx.IdempotencyKey}" : "";

        object result = op?.ReturnType switch
        {
            "Int" => 0,
            "Bool" => true,
            "Float" => 0.0,
            "Hash" => $"mock_{Math.Abs(argsText.GetHashCode()):x8}",
            _ => $"MOCK_OK({toolDecl.Name}.{opName}({argsText}){idemSuffix})"
        };
        return Task.FromResult<object?>(result);
    }
}

/// <summary>
/// Domain-agnostic mock dispatcher for `.aorg` `extern fn ... ensures` hooks (`--mock-tools`).
/// Picks a deterministic candidate value from `verify.bounds` or scalar defaults that satisfies `ensures`.
/// </summary>
public sealed class ContractSatisfyingMockExternDispatcher(OrgSpec spec) : IOrgExternDispatcher
{
    private readonly Dictionary<string, ExternFnDecl> _externs = spec.ExternFunctions.ToDictionary(f => f.Name, StringComparer.Ordinal);
    private readonly IReadOnlyDictionary<string, IReadOnlyList<object>> _bounds =
        spec.Verifications.FirstOrDefault()?.Bounds ?? new Dictionary<string, IReadOnlyList<object>>(StringComparer.Ordinal);

    public Task<object?> InvokeAsync(
        string externName,
        OrgCallContext ctx,
        IReadOnlyDictionary<string, object?> args,
        CancellationToken ct = default)
    {
        if (!_externs.TryGetValue(externName, out var decl))
            throw new InvalidOperationException($"Undeclared extern fn '{externName}'.");

        var candidates = new List<object?>();
        if (_bounds.TryGetValue(externName, out var bvals))
            candidates.AddRange(bvals);

        candidates.AddRange(decl.ReturnType switch
        {
            "Int" => [0, 1, 10, 50],
            "Bool" => [true, false],
            "Float" => [0.5, 0.0, 1.0],
            _ => ["mock_extern_ok"]
        });

        foreach (var cand in candidates)
        {
            if (decl.Ensures is null)
                return Task.FromResult(cand);

            var env = new Dictionary<string, object?>(args, StringComparer.Ordinal) { ["result"] = cand };
            if (ExprEvaluator.ToBool(ExprEvaluator.Evaluate(decl.Ensures, env)))
                return Task.FromResult(cand);
        }

        return Task.FromResult(candidates[0]);
    }
}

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
