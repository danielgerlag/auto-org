namespace AutoOrg.Core;

public enum UpgradePolicy
{
    /// <summary>Transform live persisted actor states in place using declarative `migrate` rules (or defaults) and swap kernels immediately.</summary>
    MigrateInPlace,
    /// <summary>Keep draining existing in-flight actor instances on the prior kernel while routing all new actor keys to the upgraded bundle.</summary>
    DrainInFlight
}

public sealed record BundleDiffClassification(
    string Classification, // "NO_SEMANTIC_CHANGE" | "HOT_SWAP_SAFE" | "MIGRATION_SAFE" | "REDEPLOY_REQUIRED"
    string Detail);

/// <summary>
/// Declarative actor state migrator for zero-downtime `law_sha256` upgrades across `.NET` MAF and Orleans runtimes.
/// </summary>
public static class StateMigrator
{
    public static BundleDiffClassification ClassifyUpgrade(OrgSpec oldSpec, OrgSpec newSpec)
    {
        var (oldC, oldL) = OrgBundle.ComputeHashes(oldSpec);
        var (newC, newL) = OrgBundle.ComputeHashes(newSpec);
        if (oldC == newC && oldL == newL)
            return new("NO_SEMANTIC_CHANGE", "contract_sha256 and law_sha256 are identical.");
        if (oldC != newC)
            return new("REDEPLOY_REQUIRED", "contract_sha256 changed (messages/tools/enums/externs modified); full redeploy required.");

        var newActorsByName = newSpec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        var removedStateful = oldSpec.Actors
            .Where(oa => oa.StateFields.Count > 0 && !newActorsByName.ContainsKey(oa.Name))
            .Select(oa => oa.Name)
            .ToList();
        if (removedStateful.Count > 0)
            return new("REDEPLOY_REQUIRED", $"Stateful actor(s) removed or renamed without persistence mapping: [{string.Join(", ", removedStateful)}].");

        bool stateSchemaChanged = HasActorStateSchemaChanged(oldSpec, newSpec);
        if (!stateSchemaChanged)
            return new("HOT_SWAP_SAFE", "contract_sha256 unchanged and actor state schemas compatible; direct hot-swap safe.");

        var migErrors = StaticAnalyzer.Analyze(newSpec).Where(d => d.Code == "AORG025" && d.Severity == "ERROR").ToList();
        if (migErrors.Count > 0)
            return new("REDEPLOY_REQUIRED", $"Invalid migrate declaration (AORG025): {migErrors[0].Message}");

        var mig = newSpec.Migrations.FirstOrDefault(m => string.Equals(m.FromVersion, oldSpec.Version, StringComparison.Ordinal));
        if (mig is null)
            return new("REDEPLOY_REQUIRED", $"Actor state schema changed without a `migrate from \"{oldSpec.Version}\"` block.");

        var coverageError = ValidateMigrationCoverage(oldSpec, newSpec, mig);
        if (coverageError is not null)
            return new("REDEPLOY_REQUIRED", coverageError);

        return new("MIGRATION_SAFE", $"Actor state schema evolved from v{oldSpec.Version} -> v{newSpec.Version} with verified `migrate from \"{oldSpec.Version}\"` plan.");
    }

    public static bool HasActorStateSchemaChanged(OrgSpec oldSpec, OrgSpec newSpec)
    {
        var oldActors = oldSpec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        var newActors = newSpec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        foreach (var oa in oldSpec.Actors)
        {
            if (oa.StateFields.Count > 0 && !newActors.ContainsKey(oa.Name))
                return true;
        }
        foreach (var na in newSpec.Actors)
        {
            if (!oldActors.TryGetValue(na.Name, out var oa)) continue;
            var oldFields = oa.StateFields.ToDictionary(f => f.Name, f => f.TypeName, StringComparer.Ordinal);
            var newFields = na.StateFields.ToDictionary(f => f.Name, f => f.TypeName, StringComparer.Ordinal);
            if (oldFields.Count != newFields.Count) return true;
            foreach (var (k, v) in newFields)
                if (!oldFields.TryGetValue(k, out var ov) || ov != v) return true;
        }
        return false;
    }

    private static string? ValidateMigrationCoverage(OrgSpec oldSpec, OrgSpec newSpec, MigrateDecl mig)
    {
        var oldActors = oldSpec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        var rulesByActor = mig.ActorRules.ToDictionary(r => r.ActorName, StringComparer.Ordinal);

        foreach (var na in newSpec.Actors)
        {
            if (!oldActors.TryGetValue(na.Name, out var oa)) continue;
            var oldFields = oa.StateFields.ToDictionary(f => f.Name, f => f.TypeName, StringComparer.Ordinal);
            var newFields = na.StateFields.ToDictionary(f => f.Name, f => f.TypeName, StringComparer.Ordinal);

            bool actorChanged = oldFields.Count != newFields.Count
                || newFields.Any(kv => !oldFields.TryGetValue(kv.Key, out var ov) || ov != kv.Value);
            if (!actorChanged) continue;

            if (!rulesByActor.TryGetValue(na.Name, out var rule) || rule.Ops.Count == 0)
                return $"Actor '{na.Name}' state schema changed, but `migrate from \"{mig.FromVersion}\"` has no migration rules for it.";

            var mappedSources = rule.Ops.Where(o => o.Kind == "map" && o.SourceField is not null).Select(o => o.SourceField!).ToHashSet(StringComparer.Ordinal);
            var droppedFields = rule.Ops.Where(o => o.Kind == "drop").Select(o => o.TargetField).ToHashSet(StringComparer.Ordinal);
            var handledTargets = rule.Ops.Where(o => o.Kind is "map" or "init").Select(o => o.TargetField).ToHashSet(StringComparer.Ordinal);

            foreach (var op in rule.Ops)
            {
                if (op.Kind == "map" && (op.SourceField is null || !oldFields.ContainsKey(op.SourceField)))
                    return $"migrate actor '{na.Name}' maps from undeclared v{mig.FromVersion} source field '{op.SourceField}'.";
                if (op.Kind == "drop" && !oldFields.ContainsKey(op.TargetField))
                    return $"migrate actor '{na.Name}' drops field '{op.TargetField}' that did not exist in v{mig.FromVersion}.";
            }

            foreach (var (oldName, oldType) in oldFields)
            {
                if (!newFields.TryGetValue(oldName, out var newType))
                {
                    if (!mappedSources.Contains(oldName) && !droppedFields.Contains(oldName))
                        return $"migrate actor '{na.Name}' omits handling for removed v{mig.FromVersion} field '{oldName}' (expected `map` or `drop`).";
                }
                else if (newType != oldType && !handledTargets.Contains(oldName))
                {
                    return $"migrate actor '{na.Name}' changes type of '{oldName}' ({oldType} -> {newType}) without an explicit `init` or `map`.";
                }
            }
        }
        return null;
    }

    public static ActorInstanceState MigrateActorState(
        ActorDecl targetActor,
        ActorInstanceState oldState,
        MigrateDecl? migration)
    {
        var nextFields = new Dictionary<string, object?>(StringComparer.Ordinal);
        var rule = migration?.ActorRules.FirstOrDefault(r => string.Equals(r.ActorName, targetActor.Name, StringComparison.Ordinal));
        var dropped = rule is not null
            ? rule.Ops.Where(o => o.Kind == "drop").Select(o => o.TargetField).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var mappedFrom = rule is not null
            ? rule.Ops.Where(o => o.Kind == "map" && o.SourceField is not null).ToDictionary(o => o.TargetField, o => o.SourceField!, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        var inited = rule is not null
            ? rule.Ops.Where(o => o.Kind == "init" && o.InitExpr is not null).ToDictionary(o => o.TargetField, o => o.InitExpr!, StringComparer.Ordinal)
            : new Dictionary<string, Expr>(StringComparer.Ordinal);

        foreach (var sf in targetActor.StateFields)
        {
            if (mappedFrom.TryGetValue(sf.Name, out var srcName) && oldState.Fields.TryGetValue(srcName, out var mv))
            {
                nextFields[sf.Name] = CloneValue(mv);
            }
            else if (inited.TryGetValue(sf.Name, out var initExpr))
            {
                nextFields[sf.Name] = ExprEvaluator.Evaluate(initExpr, oldState.Fields);
            }
            else if (!dropped.Contains(sf.Name) && oldState.Fields.TryGetValue(sf.Name, out var existing))
            {
                nextFields[sf.Name] = CloneValue(existing);
            }
            else
            {
                nextFields[sf.Name] = ExprEvaluator.Evaluate(sf.DefaultValue, new Dictionary<string, object?>(StringComparer.Ordinal));
            }
        }

        return new ActorInstanceState(
            OrgValueTypes.CoerceFields(nextFields, targetActor.StateFields),
            new HashSet<string>(oldState.ProcessedEnvelopeIds, StringComparer.Ordinal),
            oldState.StashedEnvelopes.ToList(),
            new HashSet<string>(oldState.EffectLedger, StringComparer.Ordinal));
    }

    private static object? CloneValue(object? v) => v is HashSet<string> hs ? new HashSet<string>(hs, StringComparer.Ordinal) : v;
}
