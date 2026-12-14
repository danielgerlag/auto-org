using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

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
            "Hash" => "mock_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{toolDecl.Name}.{opName}({argsText})")))[..8],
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
