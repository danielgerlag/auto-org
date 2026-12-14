using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AutoOrg.Core;

namespace AutoOrg.Runtime;

/// <summary>
/// Domain-agnostic recording stub for any `.aorg` `tool` declaration (`--mock-tools`).
/// Logs every invocation (including post-commit Outbox `IdempotencyKey`) and returns a typed default.
/// Call recording can be disabled for long-running hosts that never inspect <see cref="Calls"/>.
/// </summary>
public sealed class RecordingMockToolAdapter(ToolDecl toolDecl, bool recordCalls = true) : IOrgToolAdapter
{
    public string ToolName => toolDecl.Name;

    /// <summary>Whether each invocation is retained in <see cref="Calls"/>.</summary>
    public bool RecordsCalls => recordCalls;
    public ConcurrentBag<(string Op, OrgCallContext Ctx, IReadOnlyDictionary<string, object?> Args)> Calls { get; } = [];

    public Task<object?> InvokeAsync(
        string opName,
        OrgCallContext ctx,
        IReadOnlyDictionary<string, object?> args,
        CancellationToken ct = default)
    {
        if (recordCalls)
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
/// Resolves the <see cref="OrgSpec"/> a mock consults. Hosts that upgrade bundles in place
/// supply the engine's active spec so mocks follow reloads and upgrades.
/// </summary>
public interface IOrgSpecSource
{
    OrgSpec CurrentSpec { get; }
}

internal sealed class FixedOrgSpecSource(OrgSpec spec) : IOrgSpecSource
{
    public OrgSpec CurrentSpec => spec;
}

/// <summary>
/// Domain-agnostic mock dispatcher for `.aorg` `extern fn ... ensures` hooks (`--mock-tools`).
/// Picks a deterministic candidate value from `verify.bounds` or scalar defaults that satisfies `ensures`.
/// Declarations and bounds are read from the spec source on every invocation, so in-place bundle
/// upgrades that change `ensures` or `verify.bounds` take effect immediately.
/// </summary>
public sealed class ContractSatisfyingMockExternDispatcher : IOrgExternDispatcher
{
    private readonly IOrgSpecSource _specSource;

    public ContractSatisfyingMockExternDispatcher(OrgSpec spec) : this(new FixedOrgSpecSource(spec))
    {
    }

    public ContractSatisfyingMockExternDispatcher(IOrgSpecSource specSource)
    {
        _specSource = specSource ?? throw new ArgumentNullException(nameof(specSource));
    }

    public Task<object?> InvokeAsync(
        string externName,
        OrgCallContext ctx,
        IReadOnlyDictionary<string, object?> args,
        CancellationToken ct = default)
    {
        var spec = _specSource.CurrentSpec;
        var decl = spec.ExternFunctions.FirstOrDefault(f => string.Equals(f.Name, externName, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Undeclared extern fn '{externName}'.");
        var bounds = spec.Verifications.FirstOrDefault()?.Bounds;

        var candidates = new List<object?>();
        if (bounds is not null && bounds.TryGetValue(externName, out var bvals))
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
