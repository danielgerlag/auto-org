using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AutoOrg.Core;

/// <summary>Checks evaluated irreversible intents against the final draft, before state and outbox become visible.</summary>
internal sealed class EffectContracts
{
    private readonly OrgSpec _spec;
    private readonly ILookup<(string Tool, string Op), EffectAssertion> _rules;
    private readonly HashSet<string> _approvalActors;
    private readonly Dictionary<(string Tool, string Op), ToolOpDecl> _operations;
    private readonly Dictionary<string, RoleTaskDecl> _roleTasks;
    private readonly Dictionary<string, HashSet<string>> _escalatedFrom;

    public EffectContracts(OrgSpec spec)
    {
        if (ProofReferenceBinder.Analyze(spec).FirstOrDefault() is { } error)
            throw new InvalidOperationException(error.ToString());
        _spec = spec;
        var effects = spec.Verifications.SelectMany(v => v.EffectList).ToList();
        _rules = effects.ToLookup(e => (e.ToolName, e.OpName));
        _approvalActors = effects.Where(e => AorgSyntax.ContainsApproval(e.Predicate)).Select(e => e.ActorName).ToHashSet(StringComparer.Ordinal);
        _operations = _rules.ToDictionary(g => g.Key, g => spec.Tools.Single(t => t.Name == g.Key.Tool)
            .OpDecls.Single(o => o.Name == g.Key.Op));
        _roleTasks = spec.RoleTaskDecls.ToDictionary(t => t.Name, StringComparer.Ordinal);
        _escalatedFrom = BuildEscalationAncestors(spec.Roles);
    }

    private static Dictionary<string, HashSet<string>> BuildEscalationAncestors(IReadOnlyList<RoleDecl> roles)
    {
        var next = roles.Where(r => r.TimeoutAction == "escalate" && !string.IsNullOrWhiteSpace(r.EscalateTarget))
            .ToDictionary(r => r.Name, r => r.EscalateTarget!, StringComparer.Ordinal);
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var r in roles)
        {
            var cur = r.Name;
            var visited = new HashSet<string>(StringComparer.Ordinal) { cur };
            while (next.TryGetValue(cur, out var tgt) && visited.Add(tgt))
            {
                if (!map.TryGetValue(tgt, out var srcs)) map[tgt] = srcs = new HashSet<string>(StringComparer.Ordinal);
                srcs.Add(r.Name);
                cur = tgt;
            }
        }
        return map;
    }

    public static string Hash(IReadOnlyList<object?> args)
    {
        if (args.FirstOrDefault() is not string operation)
            throw new InvalidOperationException("effect_hash requires the operation name followed by its arguments.");
        var values = args.Skip(1).Select(value => value switch
        {
            string s => "s:" + s,
            int i => "i:" + i.ToString(CultureInfo.InvariantCulture),
            bool b => b ? "b:true" : "b:false",
            _ => throw new InvalidOperationException("effect_hash requires string, Int or Bool arguments.")
        });
        var canonical = IngressLane.EncodeLengthPrefixed(["autoorg.effect.v1", operation, .. values]);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    internal sealed class Environment(IReadOnlyDictionary<string, object?> args, IReadOnlySet<string>? approvedRoles)
        : Dictionary<string, object?>(args, StringComparer.Ordinal)
    {
        public bool ApprovedBy(object? role) => role is string name && approvedRoles is not null && approvedRoles.Contains(name);
    }

    public ContractViolation? Check(ActorDecl actor, string key, OrgEnvelope envelope, ActorInstanceState draft,
        IReadOnlyList<OutboxEffect> outbox, Action<EffectAssertion, bool>? observer)
    {
        var ledger = draft.EffectLedger;
        var grants = _approvalActors.Contains(actor.Name);
        var grantHash = envelope.Payload.GetValueOrDefault("hash") as string;
        string? matchedGate = null;
        string? matchedGateRole = null;
        bool granted = false;
        if (grants && !string.IsNullOrEmpty(grantHash)
            && _roleTasks.TryGetValue(envelope.MsgType, out var taskDecl)
            && envelope.Target == actor.Name
            && envelope.Payload.GetValueOrDefault("role") as string == envelope.Sender
            && envelope.Payload.GetValueOrDefault(actor.KeyBy!.Name) as string == key)
        {
            var directGate = $"gate:{envelope.Sender}:{taskDecl.Name}:{grantHash}";
            if (ledger.Contains(directGate))
            {
                matchedGate = directGate;
                matchedGateRole = envelope.Sender;
            }
            else if (_escalatedFrom.TryGetValue(envelope.Sender, out var ancestors))
            {
                foreach (var srcRole in ancestors)
                {
                    var ancGate = $"gate:{srcRole}:{taskDecl.Name}:{grantHash}";
                    if (ledger.Contains(ancGate)) { matchedGate = ancGate; matchedGateRole = srcRole; break; }
                }
            }
            if (matchedGate is not null && taskDecl.AuthorizesWhen is not null)
                granted = RoleTaskCodec.EvaluatesAuthorizesWhen(_spec, taskDecl, envelope.Payload);
        }
        List<(EffectAssertion Rule, bool Triggered)>? observations = observer is null ? null : [];
        foreach (var call in outbox.OfType<InvokeIrreversibleToolOutbox>())
        {
            var target = (call.ToolName, call.OpName);
            if (!_operations.TryGetValue(target, out var op)) continue;
            var operation = $"{call.ToolName}.{call.OpName}";
            var args = call.NamedArgs;
            var reserved = false;
            foreach (var rule in _rules[target])
            {
                // Only a refuted property is a counterexample. Malformed intents and evaluation
                // errors still abort the turn but cannot earn a mutation kill.
                ContractViolation Fail(string reason, bool invalid = false) => new("EFFECT_VIOLATION",
                    $"{rule.Name}: {actor.Name}[{key}] {operation}({string.Join(", ", args.Select(a => $"{a.Key}={a.Value}"))}): {reason}; turn rolled back.")
                    { EffectName = invalid ? null : rule.Name };

                if (actor.Name != rule.ActorName) return Fail($"expected writer {rule.ActorName}", invalid: true);
                if (args.Count != op.Params.Count || op.Params.Any(p => !ValidArgument(p.TypeName, args.GetValueOrDefault(p.Name))))
                    return Fail("arguments do not match the operation signature", invalid: true);
                bool triggered = true;
                if (rule.KeyArgument is { } by)
                {
                    // Only one writer, and its partition is exactly the business key. Multiple rules
                    // over one record must not count it as multiple committed occurrences.
                    if (args[by] as string != key) return Fail($"business key '{by}' differs from the actor key");
                    if (!reserved && !ledger.Add($"once:{operation}")) return Fail($"at_most_once by {by}");
                    reserved = true;
                }
                else
                {
                    var approved = granted && args.GetValueOrDefault(actor.KeyBy!.Name) as string == key &&
                        Hash([operation, .. rule.Arguments.Select(a => args[a])]) == grantHash;
                    HashSet<string>? approvedRoles = approved
                        ? (matchedGateRole is not null && matchedGateRole != envelope.Sender
                            ? new HashSet<string>(StringComparer.Ordinal) { envelope.Sender, matchedGateRole }
                            : new HashSet<string>(StringComparer.Ordinal) { envelope.Sender })
                        : null;
                    var env = new Environment(args, approvedRoles) { ["state"] = draft.Fields };
                    try
                    {
                        var predicate = rule.Predicate!;
                        if (predicate is BinaryExpr { Op: "implies" } implication)
                        {
                            triggered = ExprEvaluator.ToBool(ExprEvaluator.Evaluate(implication.Left, env));
                            predicate = implication.Right;
                        }
                        if (triggered)
                        {
                            if (ExprEvaluator.Evaluate(predicate, env) is not bool holds)
                                return Fail("effect predicate did not return Bool", invalid: true);
                            if (!holds) return Fail("effect predicate did not hold");
                        }
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or OverflowException)
                    {
                        return Fail(ex.Message, invalid: true);
                    }
                }
                observations?.Add((rule, triggered));
            }
        }
        if (matchedGate is not null) ledger.Remove(matchedGate);
        if (grants)
            foreach (var request in outbox.OfType<RoleTaskOutbox>())
                if (!string.IsNullOrEmpty(request.BoundHash) && _roleTasks.TryGetValue(request.TaskName, out var reqTask) && reqTask.AuthorizesWhen is not null)
                    ledger.Add($"gate:{request.RoleName}:{request.TaskName}:{request.BoundHash}");
        if (observations is not null)
            foreach (var (rule, triggered) in observations) observer!(rule, triggered);
        return null;
    }

    private static bool ValidArgument(string typeName, object? value) => typeName switch
    {
        "Id" or "Str" or "Hash" => value is string,
        "Int" => value is int,
        "Bool" => value is bool,
        _ => false
    };
}
