using System.Text.Json.Serialization;

namespace AutoOrg.Core;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EffectKind { Pure, ReadOnly, SandboxedMutating, ExternalIrreversible }
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MemoryKind { Kv, Log, Semantic, Graph, Artifact }

public sealed record FieldDecl(string Name, string TypeName);
public sealed record EnumDecl(string Name, IReadOnlyList<string> Values);
public sealed record MsgDecl(string Name, IReadOnlyList<FieldDecl> Fields);
public sealed record ToolOpDecl(string Name, IReadOnlyList<FieldDecl> Params, string ReturnType);
public sealed record ToolDecl(string Name, EffectKind Effect, IReadOnlyList<ToolOpDecl> OpDecls, double CostUsd = 0.0)
{
    [JsonIgnore]
    public IReadOnlyList<string> Ops => OpDecls.Select(o => o.Name).ToList();
}
public sealed record ExternFnDecl(string Name, IReadOnlyList<FieldDecl> Params, string ReturnType, Expr? Ensures);
public sealed record MemoryDecl(string Name, MemoryKind Kind, string Classification);

public sealed record MemoryGroupDecl(
    string Name,
    IReadOnlyDictionary<string, HashSet<string>> Grants); // StoreName -> {"read", "propose", ...}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(NoulQuestion), "noul")]
[JsonDerivedType(typeof(ChoiceQuestion), "choice")]
[JsonDerivedType(typeof(ScoreQuestion), "score")]
public abstract record JudgeQuestion(string Name);
public sealed record NoulQuestion(string Name, string Prompt) : JudgeQuestion(Name);
public sealed record ChoiceQuestion(string Name, IReadOnlyDictionary<string, string> Options) : JudgeQuestion(Name);
public sealed record ScoreQuestion(string Name, IReadOnlyList<string> Levels) : JudgeQuestion(Name);

public sealed record JudgeDecl(
    string Name,
    IReadOnlyList<FieldDecl> Params,
    string DecisionTier,
    IReadOnlyList<JudgeQuestion> Questions);

public sealed record DecisionRow(Expr Condition, Expr Result);
public sealed record UtilityTerm(double Weight, Expr ValueExpr, double MinVal, double MaxVal);
public sealed record UtilitySpec(IReadOnlyList<Expr> HardConstraints, IReadOnlyList<UtilityTerm> Terms);
public sealed record ProtocolSpec(
    string ProtocolKind, // "daci" | "signoff" | "consent" | "quorum_vote"
    string? ApproversDecisionName,
    IReadOnlyList<string> StaticApprovers,
    IReadOnlyList<string> Vetoers,
    IReadOnlyList<string> Consults);

public sealed record DecisionDecl(
    string Name,
    IReadOnlyList<FieldDecl> Params,
    string ReturnType,
    string HitPolicy, // "unique" | "first" | "collect" | "utility" | "protocol"
    IReadOnlyList<DecisionRow> Rows,
    UtilitySpec? Utility = null,
    ProtocolSpec? Protocol = null)
{
    public IEnumerable<string> UniversalObligations()
    {
        if (HitPolicy is "unique" or "first") yield return "UniversalCompleteness";
        if (HitPolicy == "unique") yield return "UniversalMutualExclusion";
    }

    public bool HasJudgmentParameter() =>
        Params.Any(p => p.TypeName == "Judgment" || p.TypeName.StartsWith("Judgment<", StringComparison.Ordinal));

    public bool HasStructuralProof(string obligation) => obligation switch
    {
        "UniversalCompleteness" => Rows.Any(r => r.Condition is LiteralExpr { Value: true }),
        "UniversalMutualExclusion" => Rows.Count <= 1,
        _ => false
    };
}

public sealed record RoleDecl(
    string Name,
    string TimeoutAction, // "expire" | "escalate"
    string? EscalateTarget,
    string? SlaDuration = null);

public sealed record RoleTaskResponseFieldDecl(
    string Name,
    string TypeName,
    bool IsOptional = false,
    Expr? DefaultValue = null);

public sealed record RoleTaskDecl(
    string Name,
    IReadOnlyList<FieldDecl> Params,
    string Prompt,
    IReadOnlyList<RoleTaskResponseFieldDecl> ResponseFields,
    Expr? AuthorizesWhen = null);

public sealed record StateFieldDecl(string Name, string TypeName, Expr DefaultValue);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(RequireStmt), "require")]
[JsonDerivedType(typeof(StashUntilStmt), "stash_until")]
[JsonDerivedType(typeof(AssignStmt), "assign")]
[JsonDerivedType(typeof(LetJudgeStmt), "let_judge")]
[JsonDerivedType(typeof(LetDecideStmt), "let_decide")]
[JsonDerivedType(typeof(LetExternStmt), "let_extern")]
[JsonDerivedType(typeof(LetCallStmt), "let_call")]
[JsonDerivedType(typeof(AppendMemoryStmt), "append_memory")]
[JsonDerivedType(typeof(CurateMemoryStmt), "curate_memory")]
[JsonDerivedType(typeof(EmitStmt), "emit")]
[JsonDerivedType(typeof(AssignRoleTaskStmt), "assign_role_task")]
[JsonDerivedType(typeof(EscalateStmt), "escalate")]
[JsonDerivedType(typeof(IfStmt), "if")]
[JsonDerivedType(typeof(ScheduleTimerStmt), "schedule_timer")]
[JsonDerivedType(typeof(CancelTimerStmt), "cancel_timer")]
[JsonDerivedType(typeof(ScheduleReminderStmt), "schedule_reminder")]
[JsonDerivedType(typeof(CancelReminderStmt), "cancel_reminder")]
public abstract record ActorStmt;
public sealed record RequireStmt(Expr Condition) : ActorStmt;
public sealed record StashUntilStmt(Expr Condition) : ActorStmt;
public sealed record AssignStmt(string TargetField, Expr Value, bool SetAdd = false) : ActorStmt;
public sealed record LetJudgeStmt(string VarName, string JudgeName, IReadOnlyList<Expr> Args) : ActorStmt;
public sealed record LetDecideStmt(string VarName, string DecisionName, IReadOnlyList<Expr> Args) : ActorStmt;
public sealed record LetExternStmt(string VarName, string ExternName, IReadOnlyList<Expr> Args) : ActorStmt;
public sealed record LetCallStmt(string? VarName, string ToolName, string OpName, IReadOnlyList<Expr> Args) : ActorStmt;
public sealed record AppendMemoryStmt(string MemoryName, Expr EntryExpr) : ActorStmt;
public sealed record CurateMemoryStmt(string MemoryName, Expr EntryExpr) : ActorStmt;
public sealed record EmitStmt(string MsgType, IReadOnlyList<Expr> Args, IReadOnlyList<string> Targets) : ActorStmt;
public sealed record AssignRoleTaskStmt(
    string TaskName,
    IReadOnlyList<Expr> Args,
    Expr RolesExpr,
    Expr? PayloadHashExpr = null) : ActorStmt;
public sealed record EscalateStmt(string RoleName, string Reason) : ActorStmt;
public sealed record IfStmt(Expr Condition, IReadOnlyList<ActorStmt> ThenBranch, IReadOnlyList<ActorStmt> ElseBranch) : ActorStmt;
public sealed record ScheduleTimerStmt(string TimerName, string AfterDuration, string? EveryDuration = null) : ActorStmt;
public sealed record CancelTimerStmt(string TimerName) : ActorStmt;
public sealed record ScheduleReminderStmt(string ReminderName, string AfterDuration, string? EveryDuration = null) : ActorStmt;
public sealed record CancelReminderStmt(string ReminderName) : ActorStmt;

public sealed record ActorHandler(
    string ParamName,
    string MsgType,
    IReadOnlyList<string> AllowedSources,
    IReadOnlyList<ActorStmt> Body,
    string HandlerKind = "message", // "message" | "timer" | "reminder"
    bool IsReentrant = false);

public sealed record ActorDecl(
    string Name,
    FieldDecl? KeyBy,
    IReadOnlyList<StateFieldDecl> StateFields,
    IReadOnlyList<string> MemoryGroups,
    IReadOnlyList<ActorHandler> Handlers,
    bool IsStateless = false,
    bool IsReentrant = false);

public static class DurationParser
{
    public static bool TryParse(string? raw, out TimeSpan result)
    {
        result = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s.EndsWith("ms", StringComparison.OrdinalIgnoreCase))
        {
            if (int.TryParse(s[..^2], out var ms) && ms > 0)
            {
                result = TimeSpan.FromMilliseconds(ms);
                return true;
            }
            return false;
        }
        if (s.Length < 2) return false;
        char unit = char.ToLowerInvariant(s[^1]);
        if (!int.TryParse(s[..^1], out var n) || n <= 0) return false;
        switch (unit)
        {
            case 's': result = TimeSpan.FromSeconds(n); return true;
            case 'm': result = TimeSpan.FromMinutes(n); return true;
            case 'h': result = TimeSpan.FromHours(n); return true;
            case 'd': result = TimeSpan.FromDays(n); return true;
            default: return false;
        }
    }

    public static TimeSpan Parse(string raw)
        => TryParse(raw, out var ts) ? ts : throw new FormatException($"Invalid duration literal '{raw}'. Expected e.g. 500ms, 5s, 10m, 24h, 7d.");
}

public sealed record ToolBinding(string ToolName, IReadOnlyList<string>? AllowedOps);
public sealed record MemoryGroupBinding(string GroupName, IReadOnlyList<string>? AttenuatedPerms);
public sealed record AgentEmitRoute(string MsgType, IReadOnlyList<string> Targets);
public sealed record ImportDecl(string Path, string? Alias = null);
public sealed record SkillDecl(
    string Name,
    string SourcePath,
    string? Description = null,
    string? ResolvedContent = null,
    string? ContentSha256 = null);

public sealed record AgentDecl(
    string Name,
    string ModelTier,
    int MaxTurns,
    IReadOnlyList<MemoryGroupBinding> MemoryGroups,
    IReadOnlyList<ToolBinding> Tools,
    IReadOnlyList<string> Decisions,
    IReadOnlyList<string> Receives,
    IReadOnlyList<AgentEmitRoute> Emits,
    string EscalatesToRole,
    string Directive,
    IReadOnlyList<MemoryDecl>? PrivateMemories = null,
    string? ThreadByField = null,
    int? MaxTokens = null,
    IReadOnlyList<string>? Skills = null)
{
    [JsonIgnore]
    public IReadOnlyList<MemoryDecl> PrivateMemoryDecls => PrivateMemories ?? [];
    [JsonIgnore]
    public IReadOnlyList<string> SkillNames => Skills ?? [];
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(DenyAgentToolRule), "deny_agent_tool")]
[JsonDerivedType(typeof(DenyClassificationExternalRule), "deny_classification_external")]
public abstract record PolicyRule;
public sealed record DenyAgentToolRule(string ToolName) : PolicyRule;
public sealed record DenyClassificationExternalRule(string Classification) : PolicyRule;

public sealed record PolicyDecl(string Name, IReadOnlyList<PolicyRule> Rules);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AssuranceDecl(
    [property: JsonRequired] string Name,
    [property: JsonRequired] bool UnboundedSafety,
    [property: JsonRequired] bool VerifiedLiveness,
    [property: JsonRequired] bool ProtectedIrreversibleEffects,
    [property: JsonRequired] bool NoVacuity,
    [property: JsonRequired] int? MutationScore);

public sealed record ExternalEmitSpec(string ExternalName, string MsgType, string TargetActor)
{
    // Omitted and explicitly fair inputs retain the original IR and proof digests.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Optional { get; init; }
}
public sealed record NamedAssertion(string Name, string QuantifierVar, string TargetCollection, Expr Predicate);
public sealed record EffectAssertion(string Name, string ToolName, string OpName, string ActorName,
    IReadOnlyList<string> Arguments, Expr? Predicate, string? KeyArgument);
public sealed record ResponseRanking(string Field, string FairDelivery);
public sealed record ResponseAssertion(string Name, string QuantifierVar, string TargetCollection, Expr Trigger, Expr Response, int? WithinSteps)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResponseRanking? Ranking { get; init; }
}
public sealed record PrecedenceAssertion(string Name, string Message, string Prerequisite, IReadOnlyList<string> Matching);

public sealed record ConservationTerm(string Owner, string Field, bool InTransit)
{
    public override string ToString() => $"{(InTransit ? "in_transit" : "sum")}({Owner}.{Field})";
}

public sealed record ConservationDecl(string Name, IReadOnlyList<ConservationTerm> Left, IReadOnlyList<ConservationTerm> Right)
{
    public const string RequiresInduction = "Conservation claims require `aorg prove` or `--backend induction`.";
    public const string EffectsUnsupported = "Conservation does not model committed effect contracts or their rollback conditions.";

    public override string ToString() => $"{string.Join(" + ", Left)} == {string.Join(" + ", Right)}";
}

/// <summary>One `variable in Actor` binder of a <see cref="KeyRelationDecl"/>.</summary>
public sealed record KeyBinder(string Variable, string Actor);

/// <summary>
/// `invariant N: always forall a in A, b in B same key: P`: for every correlation key, the instances of the bound actors at
/// that key (field defaults before an instance exists) satisfy <c>P</c>. Inside <c>P</c>, <c>in_flight(M)</c> counts the
/// pending envelopes of message <c>M</c> that a bound actor emitted to a bound actor at the same key, and
/// <c>in_flight(M.f)</c> sums their <c>Int</c> field <c>f</c> (mathematical integers). Discharged only by induction.
/// </summary>
public sealed record KeyRelationDecl(string Name, IReadOnlyList<KeyBinder> Binders, Expr Predicate)
{
    public const string RequiresInduction = "Same-key relational invariants (`forall ... same key`) require `aorg prove` or `--backend induction`.";
    public const string InFlight = "in_flight";

    public override string ToString() =>
        $"forall {string.Join(", ", Binders.Select(b => $"{b.Variable} in {b.Actor}"))} same key";
}

public sealed record VerifyDecl(
    string Name,
    IReadOnlyDictionary<string, IReadOnlyList<object>> Bounds,
    IReadOnlyList<ExternalEmitSpec> ExternalEmits,
    IReadOnlyList<NamedAssertion> Invariants,
    IReadOnlyList<NamedAssertion> Temporals,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<EffectAssertion>? Effects = null)
{
    [JsonIgnore]
    public IReadOnlyList<EffectAssertion> EffectList => Effects ?? [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ConservationDecl>? Conservations { get; init; }
    [JsonIgnore]
    public IReadOnlyList<ConservationDecl> ConservationClaims => Conservations ?? [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<KeyRelationDecl>? KeyRelations { get; init; }
    [JsonIgnore]
    public IReadOnlyList<KeyRelationDecl> KeyRelationClaims => KeyRelations ?? [];

    /// <summary>For callers that separately discharge or explicitly report the induction-only claims.</summary>
    public VerifyDecl BoundedPart() => ConservationClaims.Count == 0 && KeyRelationClaims.Count == 0
        ? this : this with { Conservations = null, KeyRelations = null };
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ResponseAssertion>? Responses { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PrecedenceAssertion>? Precedences { get; init; }
    [JsonIgnore]
    public bool HasMonitors => Responses is { Count: > 0 } || Precedences is { Count: > 0 };
    [JsonIgnore]
    public bool ChecksFairCycles => Temporals.Count > 0 || Responses?.Any(r => r.WithinSteps is null) == true;

    public const string FairDeliveryPerKeyBound = "FairDeliveryPerKey";
    [JsonIgnore]
    public bool FairDeliveryPerKey => ChecksFairCycles && Bounds.TryGetValue(FairDeliveryPerKeyBound, out var values) && values is [true];

    // Actor emits supply their own payloads. Only world and agent routes enumerate domains.
    internal IEnumerable<(string MsgType, string Target)> InputRoutes(OrgSpec spec) =>
        ExternalEmits.Select(e => (e.MsgType, e.TargetActor))
            .Concat(spec.Agents.SelectMany(a => a.Emits).SelectMany(e => e.Targets.Select(t => (e.MsgType, t))))
            .Distinct();

    internal const string ActorKeysBoundPrefix = "Keys_";

    internal string? ExplicitKeyBound(OrgSpec spec, FieldDecl field, string? target)
    {
        if (target is null || spec.Actors.FirstOrDefault(a => a.Name == target)?.KeyBy != field) return null;
        var name = ActorKeysBoundPrefix + target;
        return Bounds.TryGetValue(name, out var values) && values.Count > 0 ? name : null;
    }

    internal IEnumerable<(string Kind, string Name)> BoundedClaims() =>
        Invariants.Select(i => ("invariant", i.Name))
            .Concat(Temporals.Select(t => ("temporal", t.Name)))
            .Concat(EffectList.Select(e => ("effect", e.Name)))
            .Concat((Responses ?? []).Select(r => ("response", r.Name)))
            .Concat((Precedences ?? []).Select(p => ("precedence", p.Name)));
}

public sealed record LearnDecl(
    string Name,
    IReadOnlyList<string> Targets,
    string FrozenEvaluatorPath,
    bool EvaluatorIsFrozen,
    string Metric,
    double StepSize = 0.05,
    string? RequireApprovalRole = null);

public sealed record BudgetDecl(
    string Name,
    double? MaxUsdPerCorrelation = null,
    int? MaxTokensPerCorrelation = null,
    int? MaxLatencyMs = null,
    string OnExceededAction = "halt",
    string? EscalateRole = null);

public sealed record DomainDecl(
    string Name,
    IReadOnlyList<string> ExportsMsgs,
    IReadOnlyList<string> ImportsMsgs,
    IReadOnlyList<string> ExportsMemories,
    IReadOnlyList<string> Actors,
    IReadOnlyList<string> Agents,
    IReadOnlyList<string> Assumes,
    IReadOnlyList<string> Guarantees,
    string? SourcePath = null,
    IReadOnlyList<DomainContract>? Contracts = null)
{
    [JsonIgnore]
    public IReadOnlyList<DomainContract> ContractList => Contracts ?? [];
}

/// <summary>
/// Assume/guarantee message contract: `guarantee Name: forall m in Msg: P` (proven for every `Msg` the domain emits)
/// or `assume Name: forall m in Msg: P` (constrains imported `Msg` payloads; must be entailed by peer guarantees).
/// </summary>
public sealed record DomainContract(string Kind, string Name, string QuantifierVar, string MsgType, Expr Predicate)
{
    public const string GuaranteeKind = "guarantee";
    public const string AssumeKind = "assume";
}

public sealed record WorldFieldDist(
    string FieldName,
    string Kind, // "uniform" | "normal" | "choice" | "const"
    double ParamA = 0,
    double ParamB = 0,
    IReadOnlyList<string>? Choices = null);

public sealed record WorldProfileDecl(
    string ExternalName,
    string MsgType,
    string TargetActor,
    IReadOnlyList<WorldFieldDist> Fields);

public sealed record WorldDecl(
    string Name,
    int Arrivals,
    int Seed,
    IReadOnlyList<WorldProfileDecl> Profiles,
    double JudgeLatencyMeanMs = 120.0,
    double JudgeLatencyStdMs = 30.0,
    IReadOnlyDictionary<string, double>? RoleTaskRates = null,
    double RoleTaskLatencyMeanMin = 15.0);

public sealed record ActorFieldMigration(
    string Kind, // "map" | "init" | "drop"
    string TargetField,
    string? SourceField = null,
    Expr? InitExpr = null);

public sealed record ActorMigrationRule(
    string ActorName,
    IReadOnlyList<ActorFieldMigration> Ops);

public sealed record MigrateDecl(
    string FromVersion,
    IReadOnlyList<ActorMigrationRule> ActorRules);

public sealed record OrgSpec(
    string Name,
    string Version,
    IReadOnlyList<EnumDecl> Enums,
    IReadOnlyList<MsgDecl> Messages,
    IReadOnlyList<ToolDecl> Tools,
    IReadOnlyList<MemoryDecl> Memories,
    IReadOnlyList<MemoryGroupDecl> MemoryGroups,
    IReadOnlyList<JudgeDecl> Judges,
    IReadOnlyList<DecisionDecl> Decisions,
    IReadOnlyList<RoleDecl> Roles,
    IReadOnlyList<ActorDecl> Actors,
    IReadOnlyList<AgentDecl> Agents,
    IReadOnlyList<PolicyDecl> Policies,
    IReadOnlyList<VerifyDecl> Verifications,
    IReadOnlyList<ExternFnDecl>? ExternFns = null,
    IReadOnlyList<SkillDecl>? Skills = null,
    IReadOnlyList<ImportDecl>? Imports = null,
    IReadOnlyList<LearnDecl>? LearnDecls = null,
    IReadOnlyList<BudgetDecl>? BudgetDecls = null,
    IReadOnlyList<DomainDecl>? DomainDecls = null,
    IReadOnlyList<WorldDecl>? WorldDecls = null,
    IReadOnlyList<MigrateDecl>? MigrateDecls = null,
    IReadOnlyList<RoleTaskDecl>? RoleTasks = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AssuranceDecl? Assurance { get; init; }

    [JsonIgnore]
    public IReadOnlyList<ExternFnDecl> ExternFunctions => ExternFns ?? [];
    [JsonIgnore]
    public IReadOnlyList<RoleTaskDecl> RoleTaskDecls => RoleTasks ?? [];
    [JsonIgnore]
    public IReadOnlyList<SkillDecl> SkillDecls => Skills ?? [];
    [JsonIgnore]
    public IReadOnlyList<ImportDecl> ImportDecls => Imports ?? [];
    [JsonIgnore]
    public IReadOnlyList<LearnDecl> LearnLoops => LearnDecls ?? [];
    [JsonIgnore]
    public IReadOnlyList<BudgetDecl> Budgets => BudgetDecls ?? [];
    [JsonIgnore]
    public IReadOnlyList<DomainDecl> Domains => DomainDecls ?? [];
    [JsonIgnore]
    public IReadOnlyList<WorldDecl> Worlds => WorldDecls ?? [];
    [JsonIgnore]
    public IReadOnlyList<MigrateDecl> Migrations => MigrateDecls ?? [];
}

// --- Expressions ---
[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(LiteralExpr), "lit")]
[JsonDerivedType(typeof(TunableExpr), "tunable")]
[JsonDerivedType(typeof(IdentExpr), "ident")]
[JsonDerivedType(typeof(MemberExpr), "member")]
[JsonDerivedType(typeof(SetLiteralExpr), "set")]
[JsonDerivedType(typeof(UnaryExpr), "unary")]
[JsonDerivedType(typeof(BinaryExpr), "binary")]
[JsonDerivedType(typeof(CallExpr), "call")]
public abstract record Expr;
public sealed record LiteralExpr(object? Value) : Expr;
public sealed record TunableExpr(double DefaultVal, double MinVal, double MaxVal) : Expr;
public sealed record IdentExpr(string Name) : Expr;
public sealed record MemberExpr(Expr Target, string Member) : Expr;
public sealed record SetLiteralExpr(IReadOnlyList<Expr> Elements) : Expr;
public sealed record UnaryExpr(string Op, Expr Operand) : Expr;
public sealed record BinaryExpr(string Op, Expr Left, Expr Right) : Expr;
public sealed record CallExpr(string FuncName, IReadOnlyList<Expr> Args) : Expr;
