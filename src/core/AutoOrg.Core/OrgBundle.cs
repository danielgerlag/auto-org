using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutoOrg.Core;

public enum ProofPolicy
{
    UnsafeUnverified,
    DevBfs,
    StrictFormal
}

/// <summary>
/// Proof attestation carried by an <see cref="OrgBundle"/>. The positional fields are an unsigned summary that only
/// <see cref="ProofPolicy.DevBfs"/> trusts. <see cref="ProofPolicy.StrictFormal"/> ignores them and trusts only a
/// <see cref="Envelope"/> signed by a trusted key, or a certificate re-derived by a local verifier on load.
/// </summary>
public sealed record ProofAttestation(
    string Tier, // "dev_bfs" | "strict_formal" (unsigned claim)
    bool Passed,
    int ExploredStates,
    int TransitionsExplored,
    IReadOnlyList<string> PropertiesProved,
    string VerifierVersion)
{
    /// <summary>Readable, unsigned copy of the certificate. Informational; never trusted under StrictFormal.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProofCertificate? Certificate { get; init; }

    /// <summary>DSSE envelope whose signed in-toto payload carries the certificate.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DsseEnvelope? Envelope { get; init; }

    /// <summary>Optional transparency-log inclusion proof for <see cref="Envelope"/>; self-verifying against trusted log keys.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProofTransparencyEntry? Transparency { get; init; }

    public static ProofAttestation FromCertificate(ProofCertificate certificate, DsseEnvelope? envelope = null)
        => new(
            certificate.Tier,
            certificate.Passed,
            certificate.Coverage.ExploredStates,
            certificate.Coverage.TransitionsExplored,
            certificate.Properties
                .Where(p => p.IsBoundedClaim && p.Result == ProofPropertyResults.Proved)
                .Select(p => p.Name).Distinct(StringComparer.Ordinal).ToList(),
            $"{certificate.Verifier.Tool}/{certificate.Verifier.Version}+{certificate.Engine}")
        {
            Certificate = certificate,
            Envelope = envelope
        };
}

public sealed class OrgBundleIntegrityException(string message) : Exception(message);

/// <summary>Evidence actually accepted under StrictFormal, not the manifest's unsigned certificate copy.</summary>
public abstract record AcceptedProof(ProofCertificate Certificate)
{
    public sealed record Signed(ProofCertificate Certificate, string KeyId) : AcceptedProof(Certificate);
    public sealed record Reverified(ProofCertificate Certificate, string? SignatureFailure) : AcceptedProof(Certificate);

    /// <summary>Evidence, transparency, advisory and runtime-conformance checks admission performed.</summary>
    public ProofAdmissionDetails Admission { get; init; } = new();

    /// <summary><see cref="ProofTiers.CheckedFormal"/> when the loader checked every validated unbounded proof, else the certificate tier.</summary>
    public string Tier => Admission.Evidence?.CheckedFormal == true ? ProofTiers.CheckedFormal : Certificate.Tier;
}

public sealed record OrgBundle(
    OrgSpec Spec,
    string RawSource,
    string ContractSha256,
    string LawSha256,
    ProofAttestation? Attestation)
{
    private const string LegacyBundleVersion = "1.0";
    private const string CurrentBundleVersion = "1.1";
    private string BundleVersion { get; init; } = CurrentBundleVersion;

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        NewLine = "\n", // identical manifests from Windows and Linux builds
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new FloatPreservingDoubleConverter() }
    };

    private static readonly JsonSerializerOptions ConservationIrOptions = new(ManifestJsonOptions)
    {
        Converters = { new CanonicalLiteralConverter() }
    };

    // Object-valued literals and bounds must have their .aorg runtime types before hashing.
    // JSON would otherwise erase the difference between checked Int32 and a boxed Int64.
    private sealed class CanonicalLiteralConverter : JsonConverter<object>
    {
        public override object Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException("Only used to write the conservation IR digest.");

        public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
        {
            if (value is not (int or double or string or bool))
                throw new OrgBundleIntegrityException($"Noncanonical conservation literal: {value.GetType().Name}.");
            JsonSerializer.Serialize(writer, value, value.GetType(), options);
        }
    }

    /// <summary>
    /// Writes every double with a fractional part or exponent (<c>2.0</c>, never <c>2</c>), so a `Float` literal reads back
    /// as a double in both runtimes (.NET <see cref="NormalizeSpec"/> and Python <c>json.loads</c> tell numbers apart by
    /// spelling). Without it `total: Float = 0.0` would start life as int 0 in a bundle-loaded runtime.
    /// </summary>
    private sealed class FloatPreservingDoubleConverter : JsonConverter<double>
    {
        public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetDouble();

        public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
        {
            if (!double.IsFinite(value)) throw new JsonException("Non-finite numbers cannot be written to an OrgBundle manifest.");
            var text = value.ToString("R", CultureInfo.InvariantCulture);
            if (text.IndexOfAny(['.', 'E', 'e']) < 0) text += ".0";
            writer.WriteRawValue(text, skipInputValidation: true);
        }
    }

    // Digests of the exact `ir` JSON a manifest carried, keyed by the OrgSpec instance parsed from it.
    private sealed record ManifestDigests(string Ir, string Abstraction);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<OrgSpec, ManifestDigests> ManifestIrDigests = new();

    public static OrgBundle Build(OrgSpec spec, string rawSource, ProofAttestation? attestation = null)
    {
        var (contractHash, lawHash) = ComputeHashes(spec);
        return new OrgBundle(spec, rawSource, contractHash, lawHash, attestation);
    }

    /// <summary>
    /// Contract and law hashes of <paramref name="spec"/> in the current bundle format.
    /// </summary>
    public static (string ContractSha256, string LawSha256) ComputeHashes(OrgSpec spec)
        => (ComputeContractSha256(spec), ComputeLawSha256(spec));

    private static string ComputeContractSha256(OrgSpec spec)
    {
        const char newline = '\n';
        var contractCanonical = new StringBuilder();
        contractCanonical.Append("ORG:").Append(spec.Name).Append(newline);
        foreach (var e in spec.Enums.OrderBy(x => x.Name, StringComparer.Ordinal))
            contractCanonical.Append("ENUM:").Append(e.Name).Append('=').Append(string.Join(",", e.Values)).Append(newline);
        foreach (var m in spec.Messages.OrderBy(x => x.Name, StringComparer.Ordinal))
            contractCanonical.Append("MSG:").Append(m.Name).Append('(')
                .Append(string.Join(",", m.Fields.Select(f => $"{f.Name}:{f.TypeName}"))).Append(")").Append(newline);
        foreach (var t in spec.Tools.OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            contractCanonical.Append("TOOL:").Append(t.Name).Append(':').Append(t.Effect).Append('{');
            foreach (var op in t.OpDecls.OrderBy(o => o.Name, StringComparer.Ordinal))
                contractCanonical.Append(op.Name).Append('(')
                    .Append(string.Join(",", op.Params.Select(p => $"{p.Name}:{p.TypeName}")))
                    .Append(")->").Append(op.ReturnType).Append(';');
            contractCanonical.Append("}").Append(newline);
        }
        foreach (var fn in spec.ExternFunctions.OrderBy(x => x.Name, StringComparer.Ordinal))
            contractCanonical.Append("EXTERN:").Append(fn.Name).Append('(')
                .Append(string.Join(",", fn.Params.Select(p => $"{p.Name}:{p.TypeName}")))
                .Append(")->").Append(fn.ReturnType).Append(newline);
        foreach (var rt in spec.RoleTaskDecls.OrderBy(x => x.Name, StringComparer.Ordinal))
            contractCanonical.Append("ROLETASK:").Append(rt.Name).Append('(')
                .Append(string.Join(",", rt.Params.Select(p => $"{p.Name}:{p.TypeName}")))
                .Append(")->{")
                .Append(string.Join(",", rt.ResponseFields.Select(f => $"{(f.IsOptional ? "?" : "")}{f.Name}:{f.TypeName}")))
                .Append("}").Append(newline);

        // Older readers must fail closed. A different IR also needs a fresh deployment: the proof starts
        // from defaults and an empty outbox, not the state and in-flight messages of an older program.
        if (spec.Verifications.Any(v => v.ConservationClaims.Count > 0))
            contractCanonical.Append("REQUIRES:conservation-v1:").Append(ComputeIrSha256(spec)).Append(newline);

        if (spec.Assurance is { } assurance)
        {
            // Changing the admission floor also requires a new deployment, not a law-only hot swap.
            var digest = CanonicalJson.Sha256(JsonSerializer.SerializeToElement(assurance, ManifestJsonOptions));
            contractCanonical.Append("ASSURANCE:").Append(digest).Append(newline);
        }
        return Sha256Hex(contractCanonical.ToString());
    }

    private static string ComputeLawSha256(OrgSpec spec)
    {
        // Keep this projection in sync with autoorg_core.bundle.compute_law_sha256.
        var ir = JsonSerializer.SerializeToElement(spec, ManifestJsonOptions);
        var law = Except(ir, "name", "enums", "messages", "imports", "worldDecls");
        Project(law, "tools", t => Except(t, "effect", "opDecls"));
        Project(law, "externFns", f => Except(f, "params", "returnType"));
        Project(law, "roleTasks", t =>
        {
            var task = Except(t, "params");
            Project(task, "responseFields", f => Except(f, "typeName", "isOptional"));
            return task;
        });
        Project(law, "domainDecls", d => Except(d, "sourcePath"));
        Project(law, "verifications", v => Except(v, "bounds", "externalEmits"));
        return CanonicalJson.Sha256(JsonSerializer.SerializeToElement(law));

        static Dictionary<string, object> Except(JsonElement element, params string[] excluded) =>
            element.EnumerateObject().Where(p => !excluded.Contains(p.Name, StringComparer.Ordinal))
                .ToDictionary(p => p.Name, p => (object)p.Value, StringComparer.Ordinal);

        static void Project(Dictionary<string, object> parent, string field, Func<JsonElement, object> project)
        {
            if (parent.TryGetValue(field, out var value) && value is JsonElement { ValueKind: JsonValueKind.Array } array)
                parent[field] = array.EnumerateArray().Select(project).ToArray();
        }
    }

    private static string ComputeLegacyLawSha256(OrgSpec spec)
    {
        const char newline = '\n';
        var lawCanonical = new StringBuilder();
        lawCanonical.Append("VERSION:").Append(spec.Version).Append(newline);
        if (spec.Assurance is { } assurance)
            lawCanonical.Append("ASSURANCE:").Append(CanonicalJson.Sha256(JsonSerializer.SerializeToElement(assurance, ManifestJsonOptions))).Append(newline);
        foreach (var m in spec.Memories.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("MEM:").Append(m.Name).Append(':').Append(m.Kind).Append(':').Append(m.Classification).Append(newline);
        foreach (var g in spec.MemoryGroups.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("MGRP:").Append(g.Name).Append('{')
                .Append(string.Join(";", g.Grants.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => $"{kv.Key}:{string.Join("|", kv.Value.OrderBy(p => p, StringComparer.Ordinal))}")))
                .Append("}").Append(newline);
        foreach (var j in spec.Judges.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("JUDGE:").Append(j.Name).Append(':').Append(j.DecisionTier).Append(':')
                .Append(string.Join(",", j.Questions.Select(LawCanonical.Question))).Append(newline);
        foreach (var d in spec.Decisions.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("DEC:").Append(d.Name).Append(':').Append(d.HitPolicy).Append(':')
                .Append(string.Join(";", d.Rows.Select(r => $"{LawCanonical.Expr(r.Condition)}=>{LawCanonical.Expr(r.Result)}"))).Append(newline);
        foreach (var r in spec.Roles.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("ROLE:").Append(r.Name).Append(':').Append(r.TimeoutAction).Append(':').Append(r.EscalateTarget ?? "").Append(newline);
        foreach (var rt in spec.RoleTaskDecls.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("ROLETASK:").Append(rt.Name).Append(':').Append(LawCanonical.StrValue(rt.Prompt)).Append(':')
                .Append(string.Join(",", rt.ResponseFields.Select(f => $"{(f.IsOptional ? "?" : "")}{f.Name}:{f.TypeName}={(f.DefaultValue is null ? "" : LawCanonical.Expr(f.DefaultValue))}")))
                .Append(':').Append(rt.AuthorizesWhen is null ? "" : LawCanonical.Expr(rt.AuthorizesWhen)).Append(newline);
        foreach (var a in spec.Actors.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("ACTOR:").Append(a.Name).Append(':').Append(a.KeyBy is null ? "" : LawCanonical.Field(a.KeyBy))
                .Append(a.IsStateless ? ":stateless" : "").Append(a.IsReentrant ? ":reentrant" : "")
                .Append(':').Append(string.Join(",", a.StateFields.Select(LawCanonical.StateField)))
                .Append(':').Append(string.Join(";", a.Handlers.Select(h => $"{(h.IsReentrant ? "reentrant:" : "")}{h.HandlerKind}:{h.MsgType}<-{string.Join("|", h.AllowedSources)}:{LawCanonical.Stmts(h.Body)}"))).Append(newline);
        foreach (var ag in spec.Agents.OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            lawCanonical.Append("AGENT:").Append(ag.Name).Append(':').Append(ag.ModelTier).Append(':').Append(ag.MaxTurns.ToString(CultureInfo.InvariantCulture));
            if (ag.MaxTokens is int mt) lawCanonical.Append(":tok=").Append(mt.ToString(CultureInfo.InvariantCulture));
            lawCanonical.Append(':').Append(ag.ThreadByField ?? "")
                .Append(':').Append(string.Join(",", ag.Tools.Select(t => $"{t.ToolName}({string.Join(",", t.AllowedOps ?? [])})")));
            if (ag.SkillNames.Count > 0)
                lawCanonical.Append(":skills=").Append(string.Join(",", ag.SkillNames.OrderBy(s => s, StringComparer.Ordinal)));
            lawCanonical.Append(':').Append(string.Join(",", ag.Emits.Select(e => $"{e.MsgType}->{string.Join("|", e.Targets)}")))
                .Append(':').Append(ag.Directive).Append(newline);
        }
        foreach (var sk in spec.SkillDecls.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("SKILL:").Append(sk.Name).Append(':').Append(sk.ContentSha256 ?? sk.SourcePath).Append(newline);
        foreach (var p in spec.Policies.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("POL:").Append(p.Name).Append(':').Append(string.Join(",", p.Rules.Select(LawCanonical.PolicyRule))).Append(newline);
        foreach (var fn in spec.ExternFunctions.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("ENSURES:").Append(fn.Name).Append(':').Append(fn.Ensures is null ? "" : LawCanonical.Expr(fn.Ensures)).Append(newline);
        foreach (var v in spec.Verifications.OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            lawCanonical.Append("VER:").Append(v.Name).Append(':')
                .Append(string.Join(";", v.Invariants.Select(i => $"{i.Name}:{LawCanonical.Expr(i.Predicate)}")))
                .Append('|').Append(string.Join(";", v.Temporals.Select(t => $"{t.Name}:{LawCanonical.Expr(t.Predicate)}"))).Append(newline);
            foreach (var claim in v.ConservationClaims)
                lawCanonical.Append("CONSERVATION:").Append(v.Name).Append(':').Append(claim.Name).Append(':').Append(claim).Append(newline);
            foreach (var relation in v.KeyRelationClaims)
                lawCanonical.Append("KEYREL:").Append(v.Name).Append(':').Append(relation.Name).Append(':').Append(relation)
                    .Append(':').Append(LawCanonical.Expr(relation.Predicate)).Append(newline);
            foreach (var e in v.EffectList)
                lawCanonical.Append("EFFECT:").Append(e.Name).Append(':').Append(e.ActorName).Append(':')
                    .Append(e.ToolName).Append('.').Append(e.OpName).Append('(').Append(string.Join(",", e.Arguments)).Append("):")
                    .Append(e.Predicate is null ? $"once:{e.KeyArgument}" : $"always:{LawCanonical.Expr(e.Predicate)}").Append(newline);
            foreach (var r in v.Responses ?? [])
            {
                lawCanonical.Append("RESPONSE:").Append(r.Name).Append(':').Append(r.QuantifierVar).Append(':').Append(r.TargetCollection)
                    .Append(':').Append(LawCanonical.Expr(r.Trigger)).Append(':').Append(LawCanonical.Expr(r.Response))
                    .Append(':').Append(r.WithinSteps?.ToString(CultureInfo.InvariantCulture));
                if (r.Ranking is { } rank)
                    lawCanonical.Append(":decreases:").Append(rank.Field).Append(":fair_delivery:").Append(rank.FairDelivery);
                lawCanonical.Append(newline);
            }
            foreach (var p in v.Precedences ?? [])
                lawCanonical.Append("PRECEDENCE:").Append(p.Name).Append(':').Append(p.Message).Append(':').Append(p.Prerequisite)
                    .Append(':').Append(string.Join(",", p.Matching)).Append(newline);
        }
        foreach (var l in spec.LearnLoops.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("LEARN:").Append(l.Name).Append(':')
                .Append(string.Join(",", l.Targets)).Append(':')
                .Append(l.EvaluatorIsFrozen ? "frozen" : "unfrozen").Append(':')
                .Append(l.FrozenEvaluatorPath).Append(':')
                .Append(l.Metric).Append(':')
                .Append(l.StepSize.ToString("R", CultureInfo.InvariantCulture)).Append(':')
                .Append(l.RequireApprovalRole ?? "").Append(newline);
        foreach (var b in spec.Budgets.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("BUDGET:").Append(b.Name).Append(':')
                .Append(b.MaxUsdPerCorrelation?.ToString("R", CultureInfo.InvariantCulture) ?? "").Append(':')
                .Append(b.MaxTokensPerCorrelation?.ToString(CultureInfo.InvariantCulture) ?? "").Append(':')
                .Append(b.MaxLatencyMs?.ToString(CultureInfo.InvariantCulture) ?? "").Append(':')
                .Append(b.OnExceededAction).Append(':')
                .Append(b.EscalateRole ?? "").Append(newline);
        foreach (var d in spec.Domains.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("DOM:").Append(d.Name).Append(':')
                .Append(string.Join(",", d.ExportsMsgs.OrderBy(x => x, StringComparer.Ordinal))).Append('|')
                .Append(string.Join(",", d.ImportsMsgs.OrderBy(x => x, StringComparer.Ordinal))).Append('|')
                .Append(string.Join(",", d.Assumes.OrderBy(x => x, StringComparer.Ordinal))).Append('|')
                .Append(string.Join(",", d.Guarantees.OrderBy(x => x, StringComparer.Ordinal)))
                .Append(d.ContractList.Count == 0 ? "" : "|" + string.Join(";", d.ContractList
                    .OrderBy(c => c.Kind, StringComparer.Ordinal).ThenBy(c => c.Name, StringComparer.Ordinal)
                    .Select(c => $"{c.Kind}:{c.Name}:{c.QuantifierVar}:{c.MsgType}:{LawCanonical.Expr(c.Predicate)}"))).Append(newline);
        foreach (var m in spec.Migrations.OrderBy(x => x.FromVersion, StringComparer.Ordinal))
            lawCanonical.Append("MIG:").Append(m.FromVersion).Append(':')
                .Append(string.Join(";", m.ActorRules.OrderBy(r => r.ActorName, StringComparer.Ordinal)
                    .Select(r => $"{r.ActorName}({string.Join(",", r.Ops.Select(o => $"{o.Kind}:{o.SourceField}->{o.TargetField}={(o.InitExpr is null ? "" : LawCanonical.Expr(o.InitExpr))}"))})"))).Append(newline);

        return Sha256Hex(lawCanonical.ToString());
    }

    /// <summary>Canonical SHA-256 of the spec's serialized IR (what a manifest's <c>ir</c> field carries).</summary>
    public static string ComputeIrSha256(OrgSpec spec) => CanonicalJson.Sha256(JsonSerializer.SerializeToElement(spec,
        spec.Verifications.Any(v => v.ConservationClaims.Count > 0) ? ConservationIrOptions : ManifestJsonOptions));

    /// <summary>Canonical SHA-256 of the spec's <c>verifications</c> (bounds, world emits, properties): the proof abstraction.</summary>
    public static string ComputeAbstractionSha256(OrgSpec spec)
        => CanonicalJson.Sha256(JsonSerializer.SerializeToElement(spec, ManifestJsonOptions).GetProperty("verifications"));

    /// <summary>IR and abstraction digests for this bundle: the manifest bytes it was loaded from when available.</summary>
    public (string IrSha256, string AbstractionSha256) GetProofDigests()
    {
        if (ManifestIrDigests.TryGetValue(Spec, out var d)) return (d.Ir, d.Abstraction);
        var el = JsonSerializer.SerializeToElement(Spec, ManifestJsonOptions);
        return (CanonicalJson.Sha256(el), CanonicalJson.Sha256(el.GetProperty("verifications")));
    }

    public void VerifyIntegrity(ProofPolicy policy) => VerifyIntegrity(policy, null);

    /// <summary>
    /// Verifies hashes, static checks, and the proof policy. Under <see cref="ProofPolicy.StrictFormal"/> the bundle is
    /// accepted only if (a) its attestation envelope is signed by a key in <paramref name="trust"/> and the signed
    /// certificate binds this exact contract, law, IR, and abstraction with zero strict-formal blockers, or (b) the
    /// trust options' re-verifier re-derives such a certificate from the spec. When <paramref name="trust"/> is null,
    /// <see cref="ProofTrustOptions.FromEnvironment"/> is used.
    /// </summary>
    public void VerifyIntegrity(ProofPolicy policy, ProofTrustOptions? trust)
        => CheckIntegrity(policy, trust);

    private AcceptedProof? CheckIntegrity(ProofPolicy policy, ProofTrustOptions? trust)
    {
        var expectedContract = ComputeContractSha256(Spec);
        if (!string.Equals(ContractSha256, expectedContract, StringComparison.Ordinal))
            throw new OrgBundleIntegrityException(
                $"OrgBundle contract_sha256 mismatch for '{Spec.Name}': expected {expectedContract}, got {ContractSha256}.");
        var expectedLaw = BundleVersion == LegacyBundleVersion ? ComputeLegacyLawSha256(Spec) : ComputeLawSha256(Spec);
        if (!string.Equals(LawSha256, expectedLaw, StringComparison.Ordinal))
            throw new OrgBundleIntegrityException(
                $"OrgBundle law_sha256 mismatch for '{Spec.Name}': expected {expectedLaw}, got {LawSha256}.");

        var staticErrors = StaticAnalyzer.Analyze(Spec).Where(d => d.Severity == "ERROR").ToList();
        if (staticErrors.Count > 0)
            throw new OrgBundleIntegrityException(
                $"OrgBundle '{Spec.Name}' failed static checks: {string.Join("; ", staticErrors.Select(e => $"{e.Code}:{e.Message}"))}");

        if (Spec.Assurance is not null) policy = ProofPolicy.StrictFormal;
        if (policy == ProofPolicy.UnsafeUnverified) return null;

        if (policy != ProofPolicy.StrictFormal && Attestation?.Certificate?.HasDuplicatePropertyResults() == true)
            throw new OrgBundleIntegrityException($"OrgBundle '{Spec.Name}' has duplicate property results; rebuild the certificate.");

        if (Spec.Assurance is not null && Spec.Verifications.Any(v => v.KeyRelationClaims.Count > 0))
            throw new OrgBundleIntegrityException(AssurancePolicy.KeyRelationsUnsupported);
        if (policy == ProofPolicy.StrictFormal && Spec.Verifications.Any(v => v.KeyRelationClaims.Count > 0))
            throw new OrgBundleIntegrityException("Same-key relational invariants are not eligible for strict_formal.");

        if (Spec.Verifications.Any(v => v.ConservationClaims.Count > 0))
        {
            if (Spec.Verifications.Any(v => v.EffectList.Count > 0))
                throw new OrgBundleIntegrityException(ConservationDecl.EffectsUnsupported);
            if (Spec.Assurance is not null)
                throw new OrgBundleIntegrityException(AssurancePolicy.ConservationUnsupported);
            if (policy == ProofPolicy.StrictFormal)
                throw new OrgBundleIntegrityException("Conservation is not eligible for strict_formal.");
            var (ir, abstraction) = GetProofDigests();
            if (Attestation?.Certificate is not { Passed: true } evidence ||
                evidence.IrSha256 != ir || evidence.AbstractionSha256 != abstraction ||
                evidence.Engines is null || evidence.Engines.Any(e => e is null) ||
                evidence.Properties is null || evidence.Properties.Any(p => p is null) ||
                evidence.Engines.Where(e => e.Name == "induction").ToArray() is not
                    [{ Completed: true, Passed: true, FuzzValidatedFragment: false }])
                throw new OrgBundleIntegrityException("Conservation needs an induction certificate for this exact IR.");
            var bounded = evidence.Properties.Where(p => p.IsBoundedClaim).ToArray();
            if (!evidence.Exhaustive || evidence.Coverage is not { Truncated: false } coverage ||
                evidence.Engines.Where(e => e.Name == "bfs").ToArray() is not [{ Completed: true, Passed: true, Exhaustive: true } bfs] ||
                coverage.VerifyBlocks != Spec.Verifications.Count || coverage.ExploredStates < 0 || coverage.TransitionsExplored < 0 ||
                coverage.ExploredStates != bfs.StatesExplored || coverage.TransitionsExplored != bfs.TransitionsExplored ||
                coverage.PropertiesChecked != bounded.Length ||
                coverage.PropertiesProved != bounded.Count(p => p.Result == ProofPropertyResults.Proved) ||
                !MatchesBoundedClaims(evidence) || bounded.Any(p => p.Engine != "bfs" ||
                    p.Scope is not (null or ProofScopes.Bounded) ||
                    p.Result is not (ProofPropertyResults.Proved or ProofPropertyResults.Vacuous)))
                throw new OrgBundleIntegrityException("Bounded property results do not match the verify claims in the IR.");
            if (!MatchesRankedClaims(evidence) || evidence.Properties.Any(p => p.Kind == "ranked_response" &&
                (!p.IsUnbounded || p.Engine != "induction" || p.TriggerCount is not null || p.HoldsInitially is not null ||
                 p is not ({ Result: ProofPropertyResults.Proved, InductionStatus: "Proved", FuzzValidated: false } or
                     { Result: ProofPropertyResults.Skipped, InductionStatus: "Unknown" or "Unsupported" or "NotInductive", FuzzValidated: null }))))
                throw new OrgBundleIntegrityException("Ranked response results do not match the verify claims in the IR.");
            var outstanding = Spec.Verifications.SelectMany(v => v.ConservationClaims.Select(c => (v.Name, c.Name))).ToHashSet();
            foreach (var proof in evidence.Properties.Where(p => p.Kind == "conservation"))
            {
                if (!outstanding.Remove((proof.Verify, proof.Name)) ||
                    proof is not { Engine: "induction", IsUnbounded: true, Result: ProofPropertyResults.Proved,
                        FuzzValidated: false, InductionStatus: "Proved", Ranking: null, TriggerCount: null, HoldsInitially: null })
                    throw new OrgBundleIntegrityException($"Invalid or duplicate conservation proof for {proof.Verify}.{proof.Name}.");
            }
            if (outstanding.Count > 0)
                throw new OrgBundleIntegrityException("Missing conservation proof for a declared claim.");
        }

        if (policy == ProofPolicy.StrictFormal)
        {
            ProofTrustOptions effective;
            try { effective = trust ?? ProofTrustOptions.FromEnvironment(); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or System.Security.Cryptography.CryptographicException or ArgumentException)
            {
                throw new OrgBundleIntegrityException($"OrgBundle '{Spec.Name}' rejected under ProofPolicy.StrictFormal: cannot load {ProofTrustOptions.TrustedKeysEnvVar}: {ex.Message}");
            }
            return VerifyStrictFormal(effective);
        }

        if (Attestation is null || !Attestation.Passed)
            throw new OrgBundleIntegrityException(
                $"OrgBundle '{Spec.Name}' rejected under ProofPolicy.{policy}: missing or failed proof attestation.");

        if (Attestation.Certificate is { } cert
            && (!string.Equals(cert.ContractSha256, ContractSha256, StringComparison.Ordinal)
                || !string.Equals(cert.LawSha256, LawSha256, StringComparison.Ordinal)))
            throw new OrgBundleIntegrityException(
                $"OrgBundle '{Spec.Name}' rejected under ProofPolicy.{policy}: the attestation certificate was issued for a different contract/law.");
        return null;
    }

    private AcceptedProof VerifyStrictFormal(ProofTrustOptions trust)
    {
        var reasons = new List<string>();

        if (trust.TrustedKeys.Count > 0 || Attestation?.Envelope is not null)
        {
            var signed = ProofSigning.TryOpen(Attestation?.Envelope, trust.TrustedKeys, out var sigError, out var keyId);
            if (signed is null)
            {
                reasons.Add($"signature: {sigError}");
            }
            else
            {
                var bindErrors = CertificateBindingErrors(signed, trust.MinVerifierVersion).ToList();
                ProofTransparencyVerification? logged = null;
                if (bindErrors.Count == 0 && (trust.RequireTransparency || trust.TransparencyLogKeys.Count > 0 && Attestation!.Transparency is not null))
                {
                    logged = ProofTransparency.Verify(Attestation!.Transparency, Convert.FromBase64String(Attestation.Envelope!.Payload),
                        trust.TransparencyLogKeys, out var logError);
                    if (logged is null) bindErrors.Add($"transparency log: {logError}");
                }
                var details = bindErrors.Count == 0 ? AdmissionChecks(signed, trust, bindErrors) : null;
                if (bindErrors.Count == 0) return new AcceptedProof.Signed(signed, keyId) { Admission = details! with { Transparency = logged } };
                reasons.Add($"signed certificate: {string.Join("; ", bindErrors)}");
            }
        }

        if (trust.Reverifier is { } reverify)
        {
            ProofCertificate? local = null;
            try { local = reverify(Spec); }
            catch (Exception ex) { reasons.Add($"re-verification failed: {ex.Message}"); }
            if (local is not null)
            {
                var bindErrors = ReverifiedCertificateErrors(local, trust.MinVerifierVersion).ToList();
                var details = bindErrors.Count == 0 ? AdmissionChecks(local, trust, bindErrors) : null;
                if (bindErrors.Count == 0) return new AcceptedProof.Reverified(local, reasons.FirstOrDefault()) { Admission = details! };
                reasons.Add($"re-verification: {string.Join("; ", bindErrors)}");
            }
        }

        if (reasons.Count == 0)
            reasons.Add("no trusted proof keys are configured and on-load re-verification is disabled");

        var remedy = trust.Reverifier is null
            ? "sign with `aorg build --sign-key` and trust the public key, or enable on-load re-verification."
            : "sign with `aorg build --sign-key` and trust the public key, or fix the blockers re-verification reported.";
        throw new OrgBundleIntegrityException(
            $"OrgBundle '{Spec.Name}' rejected under ProofPolicy.StrictFormal: {string.Join(" | ", reasons)}. " +
            $"Unsigned tier claims are never trusted; {remedy}");
    }

    /// <summary>
    /// Checks a certificate that already binds this bundle against the configured advisories, runtime conformance and
    /// evidence requirements. Appends failures to <paramref name="errors"/>.
    /// </summary>
    private ProofAdmissionDetails AdmissionChecks(ProofCertificate cert, ProofTrustOptions trust, List<string> errors)
    {
        int advisories = 0;
        if (trust.Advisories is { } list)
        {
            advisories = list.Advisories.Count;
            foreach (var a in list.Affecting(cert))
                errors.Add($"verifier {cert.Verifier?.Tool}/{cert.Verifier?.Version} is affected by soundness advisory {a.Id}: {a.Summary}");
        }

        int? matched = null;
        if (trust.RequireRuntimeConformance)
        {
            var conformance = KernelConformance.Check(Spec, cert.Runtime, out var n);
            if (conformance.Count == 0) matched = n;
            else errors.AddRange(conformance.Select(e => $"runtime conformance: {e}"));
        }

        ProofEvidenceReport? evidence = null;
        if (trust.EvidenceChecker is { } checker)
        {
            try { evidence = ProofEvidenceReport.Summarize(cert, checker(Spec, cert)); }
            catch (Exception ex)
            {
                evidence = ProofEvidenceReport.Summarize(cert, [new ProofEvidenceCheck("checker", Spec.Name, false, "error", [], ex.Message)]);
            }
        }
        if (trust.RequireCheckedEvidence)
        {
            if (trust.EvidenceChecker is null) errors.Add("checked_formal required but no proof evidence checker is configured");
            else if (evidence is { ValidatedClaims: 0 }) errors.Add("checked_formal requires at least one fuzz-validated unbounded proof");
            else if (evidence is { CheckedFormal: false } report)
                errors.Add($"checked_formal requires checked evidence for: {string.Join(", ", report.UncheckedValidatedClaims)}" +
                    (report.Obligations.FirstOrDefault(o => !o.Checked) is { } failed ? $" ({failed.Subject}: {failed.Detail})" : ""));
        }
        return new ProofAdmissionDetails { Evidence = evidence, RuntimeVectorsMatched = matched, AdvisoriesChecked = advisories };
    }

    /// <summary>Checks that a certificate proves exactly this bundle and supports `strict_formal`.</summary>
    public IReadOnlyList<string> CertificateBindingErrors(ProofCertificate cert) => CertificateBindingErrors(cert, null);

    /// <summary>Checks that a certificate proves exactly this bundle, meets <paramref name="minVerifierVersion"/>, and supports `strict_formal`.</summary>
    public IReadOnlyList<string> CertificateBindingErrors(ProofCertificate cert, string? minVerifierVersion)
    {
        var (ir, abstraction) = GetProofDigests();
        return BindingErrors(cert, ContractSha256, LawSha256, ir, abstraction, minVerifierVersion);
    }

    /// <summary>
    /// Checks a certificate the trusted re-verifier derived from <see cref="Spec"/> on load. It proves the spec that
    /// executes, whose serialized IR may differ from an older manifest (<c>0.0</c> for a double instead of <c>0</c>).
    /// </summary>
    private IReadOnlyList<string> ReverifiedCertificateErrors(ProofCertificate cert, string? minVerifierVersion)
    {
        var (contract, law) = ComputeHashes(Spec);
        return BindingErrors(cert, contract, law, ComputeIrSha256(Spec), ComputeAbstractionSha256(Spec), minVerifierVersion);
    }

    private IReadOnlyList<string> BindingErrors(
        ProofCertificate cert,
        string contractSha256,
        string lawSha256,
        string ir,
        string abstraction,
        string? minVerifierVersion)
    {
        var errors = new List<string>();
        if (Spec.Verifications.Any(v => v.ConservationClaims.Count > 0))
            errors.Add("Conservation is not eligible for strict_formal.");
        if (!string.Equals(cert.OrgName, Spec.Name, StringComparison.Ordinal)) errors.Add($"issued for org '{cert.OrgName}'");
        if (!string.Equals(cert.ContractSha256, contractSha256, StringComparison.Ordinal)) errors.Add("contract_sha256 mismatch");
        if (!string.Equals(cert.LawSha256, lawSha256, StringComparison.Ordinal)) errors.Add("law_sha256 mismatch");
        if (!string.Equals(cert.IrSha256, ir, StringComparison.Ordinal))
            errors.Add("ir_sha256 mismatch (IR was modified after proving)");
        if (!string.Equals(cert.AbstractionSha256, abstraction, StringComparison.Ordinal)) errors.Add("abstraction_sha256 mismatch (verify bounds changed)");
        if (!string.Equals(cert.Tier, ProofTiers.StrictFormal, StringComparison.Ordinal)) errors.Add($"tier is '{cert.Tier}'");
        if (!string.IsNullOrWhiteSpace(minVerifierVersion))
        {
            if (!ProofVerifierVersion.TryParse(minVerifierVersion, out var minVer))
                errors.Add($"invalid minimum verifier version '{minVerifierVersion}'");
            else if (!ProofVerifierVersion.TryParse(cert.Verifier?.Version, out var certVer))
                errors.Add($"verifier version '{cert.Verifier?.Version ?? ""}' is missing or not valid SemVer (minimum required: '{minVerifierVersion}')");
            else if (certVer.CompareTo(minVer) < 0)
                errors.Add($"verifier version '{cert.Verifier!.Version}' is older than minimum required '{minVerifierVersion}'");
        }
        foreach (var v in Spec.Verifications)
            foreach (var effect in v.EffectList)
                if (!(cert.Bounds ?? []).Any(b => b?.Verify == v.Name && b.EffectTriggers?.GetValueOrDefault(effect.Name) > 0) ||
                    !(cert.Properties ?? []).Any(p => p?.Verify == v.Name && p.Name == effect.Name && p.Kind == "effect"
                    && p.Scope == ProofScopes.Bounded && p.Engine == "bfs" && p.Result == ProofPropertyResults.Proved))
                    errors.Add($"missing bounded effect proof for {v.Name}.{effect.Name}");
        errors.AddRange(cert.StrictFormalBlockers());
        errors.AddRange(AssurancePolicy.Blockers(Spec, cert));
        if (!MatchesBoundedClaims(cert))
            errors.Add("bounded property results do not match the verify claims in the IR; rebuild the certificate");
        var decisions = Spec.Decisions.Where(d => d.HitPolicy is "unique" or "first").ToList();
        var expected = decisions.SelectMany(d => d.UniversalObligations().Select(o => $"{d.Name}.{o}"));
        var actual = (cert.Properties ?? []).Where(p => p?.Kind == "decision").Select(p => p.Name);
        if (cert.Coverage?.DecisionsTotal != decisions.Count ||
            !expected.Order(StringComparer.Ordinal).SequenceEqual(actual.Order(StringComparer.Ordinal)))
            errors.Add("missing or inconsistent universal decision evidence for the tables in the IR; rebuild the certificate");
        foreach (var d in decisions.Where(d => d.HasJudgmentParameter()))
            foreach (var obligation in d.UniversalObligations().Where(o => !d.HasStructuralProof(o)))
                errors.Add($"{d.Name}.{obligation}: unsupported Judgment obligation; bounded calls are not universal evidence");
        if (Spec.Verifications.Any(v => (v.Responses ?? []).Any(r => r is { Ranking: not null, WithinSteps: not null })))
            errors.Add("ranked responses cannot have step deadlines");
        if (((cert.Engines ?? []).Any(e => e is { Name: "induction", Completed: true }) ||
            (cert.Properties ?? []).Any(p => p?.Kind == "ranked_response")) && !MatchesRankedClaims(cert))
            errors.Add("ranked response results do not match the verify claims in the IR");
        return errors;
    }

    private bool MatchesRankedClaims(ProofCertificate cert)
    {
        var expected = Spec.Verifications.SelectMany(v => (v.Responses ?? [])
            .Where(r => r.Ranking is not null).Select(r => (v.Name, r.Name, r.Ranking)));
        var ranked = (cert.Properties ?? []).Where(p => p?.Kind == "ranked_response").Select(p => (p.Verify, p.Name, p.Ranking));
        return expected.CountBy(c => c).ToHashSet().SetEquals(ranked.CountBy(c => c));
    }

    private bool MatchesBoundedClaims(ProofCertificate cert)
    {
        // A signer could omit a result and lower the coverage totals and bounds to agree. Start from the IR.
        var claims = Spec.Verifications.SelectMany(v => v.BoundedClaims().Select(c => (v.Name, c.Kind, c.Name)));
        var results = (cert.Properties ?? [])
            .Where(p => p is { IsBoundedClaim: true })
            .Select(p => (p.Verify, p.Kind, p.Name));
        var bounds = (cert.Bounds ?? []).Where(b => b is not null).ToList();
        var listed = bounds.SelectMany(b => (b.Invariants ?? []).Select(n => (b.Verify, "invariant", n))
            .Concat((b.Temporals ?? []).Select(n => (b.Verify, "temporal", n))));
        return cert.Coverage?.VerifyBlocks == Spec.Verifications.Count &&
            Spec.Verifications.Select(v => v.Name).Order(StringComparer.Ordinal).SequenceEqual(bounds.Select(b => b.Verify).Order(StringComparer.Ordinal)) &&
            claims.Where(c => c.Kind is "invariant" or "temporal").CountBy(c => c).ToHashSet().SetEquals(listed.CountBy(c => c)) &&
            claims.CountBy(c => c).ToHashSet().SetEquals(results.CountBy(c => c));
    }

    public bool CanHotSwapFrom(OrgBundle current, ProofPolicy policy, out string reason)
        => CanHotSwapFrom(current, policy, null, out reason);

    public bool CanHotSwapFrom(OrgBundle current, ProofPolicy policy, ProofTrustOptions? trust, out string reason)
    {
        try
        {
            VerifyIntegrity(policy, trust);
        }

        catch (OrgBundleIntegrityException ex)
        {
            reason = ex.Message;
            return false;
        }
        return KeepsContractOf(current, out reason);
    }

    /// <summary>The second half of <see cref="CanHotSwapFrom(OrgBundle, ProofPolicy, ProofTrustOptions?, out string)"/>, for a bundle that is already verified.</summary>
    internal bool KeepsContractOf(OrgBundle current, out string reason)
    {
        // Compare against the contract actually running, not the one its manifest claims.
        var activeContract = ComputeContractSha256(current.Spec);
        if (!string.Equals(ContractSha256, activeContract, StringComparison.Ordinal))
        {
            reason = $"Hot-swap rejected: contract_sha256 changed ({activeContract[..12]} -> {ContractSha256[..12]}). Redeploy Plane 3 adapters.";
            return false;
        }

        reason = "Compatible contract_sha256 and verified law_sha256.";
        return true;
    }

    public string ToManifestJson()
    {
        var dto = new OrgBundleDiskDto(
            BundleVersion: BundleVersion,
            OrgName: Spec.Name,
            OrgVersion: Spec.Version,
            ContractSha256: ContractSha256,
            LawSha256: LawSha256,
            Attestation: Attestation,
            Ir: Spec,
            RawSource: RawSource);

        return JsonSerializer.Serialize(dto, ManifestJsonOptions);
    }

    public static OrgBundle FromManifestJson(string json, ProofPolicy policy) => FromManifestJson(json, policy, null);

    public static OrgBundle FromManifestJson(string json, ProofPolicy policy, ProofTrustOptions? trust)
        => FromManifestJson(json, policy, trust, out _);

    public static OrgBundle FromManifestJson(string json, ProofPolicy policy, ProofTrustOptions? trust, out AcceptedProof? accepted)
    {
        var bundle = ReadWithoutVerifying(json);
        accepted = bundle.CheckIntegrity(policy, trust);
        return bundle;
    }

    /// <summary>
    /// Parses a manifest without checking its hashes, its program or its proof. Never run the result: it only describes the
    /// state that a refused bundle left behind.
    /// </summary>
    internal static OrgBundle ReadWithoutVerifying(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new OrgBundleIntegrityException($"Invalid OrgBundle manifest JSON: {ex.Message}"); }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new OrgBundleIntegrityException("Invalid OrgBundle manifest JSON.");

            // Property matching is case-insensitive, so an ambiguous manifest could prove one `ir` and run another.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            JsonElement? irElement = null;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (!seen.Add(p.Name))
                    throw new OrgBundleIntegrityException($"OrgBundle manifest has duplicate property '{p.Name}'.");
                if (string.Equals(p.Name, "ir", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Object)
                    irElement = p.Value;
            }

            OrgBundleDiskDto dto;
            OrgSpec? normalizedIr;
            try
            {
                dto = doc.RootElement.Deserialize<OrgBundleDiskDto>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                      ?? throw new OrgBundleIntegrityException("Invalid OrgBundle manifest JSON.");
                normalizedIr = dto.Ir is null ? null : NormalizeSpec(dto.Ir);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or FormatException)
            {
                throw new OrgBundleIntegrityException($"Invalid OrgBundle manifest: {ex.Message}");
            }
            var version = dto.BundleVersion ?? LegacyBundleVersion;
            if (version is not (CurrentBundleVersion or LegacyBundleVersion))
                throw new OrgBundleIntegrityException($"Unsupported OrgBundle version '{version}'.");
            if (version == CurrentBundleVersion && normalizedIr is null)
                throw new OrgBundleIntegrityException($"OrgBundle version '{version}' requires structured IR.");
            if (normalizedIr is null && string.IsNullOrWhiteSpace(dto.RawSource))
                throw new OrgBundleIntegrityException("Invalid OrgBundle manifest: expected structured 'ir' or legacy 'rawSource'.");
            var spec = normalizedIr ?? AorgParser.Parse(dto.RawSource);

            if (dto.Ir is not null && irElement is { } ir)
            {
                try
                {
                    var abstraction = ir.TryGetProperty("verifications", out var v) ? CanonicalJson.Sha256(v) : CanonicalJson.Sha256(default);
                    if (spec.Assurance is not null && abstraction != ComputeAbstractionSha256(spec))
                        throw new OrgBundleIntegrityException("Assurance requires a supported verify declaration; the abstraction changed during loading.");
                    ManifestIrDigests.AddOrUpdate(spec, new ManifestDigests(CanonicalJson.Sha256(ir), abstraction));
                }
                catch (FormatException ex)
                {
                    throw new OrgBundleIntegrityException($"OrgBundle '{spec.Name}' IR is not canonicalizable: {ex.Message}");
                }
            }

            return new OrgBundle(spec, dto.RawSource, dto.ContractSha256, dto.LawSha256, dto.Attestation) { BundleVersion = version };
        }
    }

    private static bool IsFloatSpelling(string raw) => raw.IndexOfAny(['.', 'e', 'E']) >= 0;

    private static OrgSpec NormalizeSpec(OrgSpec s)
    {
        static void RequireDeclarations<T>(IReadOnlyList<T>? declarations, string name)
        {
            if (declarations is null || declarations.Any(d => d is null))
                throw new JsonException($"Expected IR '{name}' to be an array without null entries.");
        }

        RequireDeclarations(s.Enums, "enums");
        RequireDeclarations(s.Messages, "messages");
        RequireDeclarations(s.Tools, "tools");
        RequireDeclarations(s.Memories, "memories");
        RequireDeclarations(s.MemoryGroups, "memoryGroups");
        RequireDeclarations(s.Judges, "judges");
        RequireDeclarations(s.Decisions, "decisions");
        RequireDeclarations(s.Roles, "roles");
        RequireDeclarations(s.Actors, "actors");
        RequireDeclarations(s.Agents, "agents");
        RequireDeclarations(s.Policies, "policies");
        RequireDeclarations(s.Verifications, "verifications");
        foreach (var claim in s.Verifications.SelectMany(v => v.ConservationClaims))
        {
            if (claim is null || string.IsNullOrWhiteSpace(claim.Name) || claim.Left is null || claim.Right is null ||
                claim.Left.Concat(claim.Right).Any(t => t is null || string.IsNullOrWhiteSpace(t.Owner) || string.IsNullOrWhiteSpace(t.Field)))
                throw new JsonException("Invalid conservation claim: expected a name and two lists of field references.");
        }

        static object? Unwrap(object? v) => v is JsonElement je ? je.ValueKind switch
        {
            JsonValueKind.String => je.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            // The spelling carries the literal's type, exactly as Python's json.loads reads it: `2` is an Int, `2.0` / `2e0`
            // a Float (the manifest writer always spells doubles with a fraction or exponent). CanonicalJson and the law
            // hash keep the two apart too, so flipping one into the other is caught by the proof certificate binding.
            JsonValueKind.Number => IsFloatSpelling(je.GetRawText()) ? je.GetDouble()
                : je.TryGetInt32(out var i) ? (object)i : je.GetDouble(),
            _ => je.ToString()
        } : v;

        static Expr NormExpr(Expr e) => e switch
        {
            LiteralExpr l => new LiteralExpr(Unwrap(l.Value)),
            UnaryExpr u => new UnaryExpr(u.Op, NormExpr(u.Operand)),
            BinaryExpr b => new BinaryExpr(b.Op, NormExpr(b.Left), NormExpr(b.Right)),
            MemberExpr m => new MemberExpr(NormExpr(m.Target), m.Member),
            SetLiteralExpr sl => new SetLiteralExpr(sl.Elements.Select(NormExpr).ToList()),
            CallExpr c => new CallExpr(c.FuncName, c.Args.Select(NormExpr).ToList()),
            _ => e
        };

        static ActorStmt NormStmt(ActorStmt st) => st switch
        {
            RequireStmt r => new RequireStmt(NormExpr(r.Condition)),
            StashUntilStmt su => new StashUntilStmt(NormExpr(su.Condition)),
            AssignStmt a => new AssignStmt(a.TargetField, NormExpr(a.Value), a.SetAdd),
            LetJudgeStmt lj => new LetJudgeStmt(lj.VarName, lj.JudgeName, lj.Args.Select(NormExpr).ToList()),
            LetDecideStmt ld => new LetDecideStmt(ld.VarName, ld.DecisionName, ld.Args.Select(NormExpr).ToList()),
            LetExternStmt le => new LetExternStmt(le.VarName, le.ExternName, le.Args.Select(NormExpr).ToList()),
            LetCallStmt lc => new LetCallStmt(lc.VarName, lc.ToolName, lc.OpName, lc.Args.Select(NormExpr).ToList()),
            AppendMemoryStmt am => new AppendMemoryStmt(am.MemoryName, NormExpr(am.EntryExpr)),
            CurateMemoryStmt cm => new CurateMemoryStmt(cm.MemoryName, NormExpr(cm.EntryExpr)),
            EmitStmt em => new EmitStmt(em.MsgType, em.Args.Select(NormExpr).ToList(), em.Targets),
            AssignRoleTaskStmt rt => new AssignRoleTaskStmt(rt.TaskName, rt.Args.Select(NormExpr).ToList(), NormExpr(rt.RolesExpr), rt.PayloadHashExpr is null ? null : NormExpr(rt.PayloadHashExpr)),
            IfStmt i => new IfStmt(NormExpr(i.Condition), i.ThenBranch.Select(NormStmt).ToList(), i.ElseBranch.Select(NormStmt).ToList()),
            _ => st
        };

        return s with
        {
            Decisions = s.Decisions.Select(d => d with
            {
                Rows = d.Rows.Select(r => new DecisionRow(NormExpr(r.Condition), NormExpr(r.Result))).ToList(),
                Utility = d.Utility is null ? null : new UtilitySpec(
                    d.Utility.HardConstraints.Select(NormExpr).ToList(),
                    d.Utility.Terms.Select(t => t with { ValueExpr = NormExpr(t.ValueExpr) }).ToList())
            }).ToList(),
            Actors = s.Actors.Select(a => a with
            {
                StateFields = a.StateFields.Select(sf => sf with { DefaultValue = NormExpr(sf.DefaultValue) }).ToList(),
                Handlers = a.Handlers.Select(h => h with { Body = h.Body.Select(NormStmt).ToList() }).ToList()
            }).ToList(),
            Verifications = s.Verifications.Select(v => v with
            {
                Bounds = v.Bounds.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<object>)kv.Value.Select(x => Unwrap(x)!).ToList(), StringComparer.Ordinal),
                Invariants = v.Invariants.Select(inv => inv with { Predicate = NormExpr(inv.Predicate) }).ToList(),
                KeyRelations = v.KeyRelations?.Select(inv => inv with { Predicate = NormExpr(inv.Predicate) }).ToList(),
                Temporals = v.Temporals.Select(t => t with { Predicate = NormExpr(t.Predicate) }).ToList(),
                Effects = v.Effects?.Select(e => e with { Predicate = e.Predicate is null ? null : NormExpr(e.Predicate) }).ToList(),
                Responses = v.Responses?.Select(r => r with { Trigger = NormExpr(r.Trigger), Response = NormExpr(r.Response) }).ToList()
            }).ToList(),
            ExternFns = s.ExternFns?.Select(f => f with { Ensures = f.Ensures is null ? null : NormExpr(f.Ensures) }).ToList(),
            DomainDecls = s.DomainDecls?.Select(d => d with
            {
                Contracts = d.Contracts?.Select(c => c with { Predicate = NormExpr(c.Predicate) }).ToList()
            }).ToList(),
            MigrateDecls = s.MigrateDecls?.Select(m => m with
            {
                ActorRules = m.ActorRules.Select(r => r with
                {
                    Ops = r.Ops.Select(o => o with
                    {
                        InitExpr = o.InitExpr is null ? null : NormExpr(o.InitExpr)
                    }).ToList()
                }).ToList()
            }).ToList(),
            RoleTasks = s.RoleTasks?.Select(rt => rt with
            {
                ResponseFields = rt.ResponseFields.Select(rf => rf with
                {
                    DefaultValue = rf.DefaultValue is null ? null : NormExpr(rf.DefaultValue)
                }).ToList(),
                AuthorizesWhen = rt.AuthorizesWhen is null ? null : NormExpr(rt.AuthorizesWhen)
            }).ToList()
        };
    }

    private sealed record OrgBundleDiskDto(
        string? BundleVersion,
        string OrgName,
        string OrgVersion,
        string ContractSha256,
        string LawSha256,
        ProofAttestation? Attestation,
        OrgSpec Ir,
        string RawSource);

    private static string Sha256Hex(string input)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();

    /// <summary>
    /// Culture-invariant, fully recursive rendering of the law-relevant AST nodes. Record <c>ToString()</c> must not be
    /// used for hashing: it prints collection type names instead of elements and formats numbers with the current culture.
    /// </summary>
    internal static class LawCanonical
    {
        public static string Expr(Expr e) => e switch
        {
            LiteralExpr l => "lit(" + Value(l.Value) + ")",
            TunableExpr t => "tunable(" + Num(t.DefaultVal) + "," + Num(t.MinVal) + "," + Num(t.MaxVal) + ")",
            IdentExpr i => "id(" + Str(i.Name) + ")",
            MemberExpr m => "mem(" + Expr(m.Target) + "," + Str(m.Member) + ")",
            SetLiteralExpr sl => "set" + List(sl.Elements, Expr),
            UnaryExpr u => "un(" + Str(u.Op) + "," + Expr(u.Operand) + ")",
            BinaryExpr b => "bin(" + Str(b.Op) + "," + Expr(b.Left) + "," + Expr(b.Right) + ")",
            CallExpr c => "call(" + Str(c.FuncName) + "," + List(c.Args, Expr) + ")",
            _ => throw new NotSupportedException($"No canonical law encoding for expression type '{e.GetType().Name}'.")
        };

        public static string Stmts(IReadOnlyList<ActorStmt> body) => List(body, Stmt);

        public static string Stmt(ActorStmt st) => st switch
        {
            RequireStmt r => "require(" + Expr(r.Condition) + ")",
            StashUntilStmt su => "stash_until(" + Expr(su.Condition) + ")",
            AssignStmt a => "assign(" + Str(a.TargetField) + "," + Expr(a.Value) + "," + (a.SetAdd ? "add" : "set") + ")",
            LetJudgeStmt lj => "let_judge(" + Str(lj.VarName) + "," + Str(lj.JudgeName) + "," + List(lj.Args, Expr) + ")",
            LetDecideStmt ld => "let_decide(" + Str(ld.VarName) + "," + Str(ld.DecisionName) + "," + List(ld.Args, Expr) + ")",
            LetExternStmt le => "let_extern(" + Str(le.VarName) + "," + Str(le.ExternName) + "," + List(le.Args, Expr) + ")",
            LetCallStmt lc => "let_call(" + Str(lc.VarName) + "," + Str(lc.ToolName) + "," + Str(lc.OpName) + "," + List(lc.Args, Expr) + ")",
            AppendMemoryStmt am => "append_memory(" + Str(am.MemoryName) + "," + Expr(am.EntryExpr) + ")",
            CurateMemoryStmt cm => "curate_memory(" + Str(cm.MemoryName) + "," + Expr(cm.EntryExpr) + ")",
            EmitStmt em => "emit(" + Str(em.MsgType) + "," + List(em.Args, Expr) + "," + List(em.Targets, Str) + ")",
            AssignRoleTaskStmt rt => "assign_role_task(" + Str(rt.TaskName) + "," + List(rt.Args, Expr) + "," + Expr(rt.RolesExpr) + "," + (rt.PayloadHashExpr is null ? "null" : Expr(rt.PayloadHashExpr)) + ")",
            EscalateStmt es => "escalate(" + Str(es.RoleName) + "," + Str(es.Reason) + ")",
            IfStmt i => "if(" + Expr(i.Condition) + "," + Stmts(i.ThenBranch) + "," + Stmts(i.ElseBranch) + ")",
            ScheduleTimerStmt t => "schedule_timer(" + Str(t.TimerName) + "," + Str(t.AfterDuration) + "," + Str(t.EveryDuration) + ")",
            CancelTimerStmt ct => "cancel_timer(" + Str(ct.TimerName) + ")",
            ScheduleReminderStmt r => "schedule_reminder(" + Str(r.ReminderName) + "," + Str(r.AfterDuration) + "," + Str(r.EveryDuration) + ")",
            CancelReminderStmt cr => "cancel_reminder(" + Str(cr.ReminderName) + ")",
            _ => throw new NotSupportedException($"No canonical law encoding for statement type '{st.GetType().Name}'.")
        };

        public static string Field(FieldDecl f) => "field(" + Str(f.Name) + "," + Str(f.TypeName) + ")";

        public static string StateField(StateFieldDecl sf)
            => "state(" + Str(sf.Name) + "," + Str(sf.TypeName) + "," + Expr(sf.DefaultValue) + ")";

        public static string Question(JudgeQuestion q) => q switch
        {
            NoulQuestion n => "noul(" + Str(n.Name) + "," + Str(n.Prompt) + ")",
            ChoiceQuestion c => "choice(" + Str(c.Name) + "," + List(c.Options.ToList(), kv => Str(kv.Key) + ":" + Str(kv.Value)) + ")",
            ScoreQuestion s => "score(" + Str(s.Name) + "," + List(s.Levels, Str) + ")",
            _ => throw new NotSupportedException($"No canonical law encoding for judge question type '{q.GetType().Name}'.")
        };

        public static string PolicyRule(PolicyRule r) => r switch
        {
            DenyAgentToolRule d => "deny_agent_tool(" + Str(d.ToolName) + ")",
            DenyClassificationExternalRule d => "deny_classification_external(" + Str(d.Classification) + ")",
            _ => throw new NotSupportedException($"No canonical law encoding for policy rule type '{r.GetType().Name}'.")
        };

        private static string List<T>(IReadOnlyList<T> items, Func<T, string> render)
            => "[" + string.Join(",", items.Select(render)) + "]";

        public static string StrValue(string? s) => Str(s);
        private static string Str(string? s) => s is null ? "null" : JsonSerializer.Serialize(s);

        // Ints and Floats are different literals (int32 vs double arithmetic), so a whole-number Float renders with a
        // fraction (`5.0`) and never collides with the Int `5`. Manifests preserve the distinction (see NormalizeSpec).
        private static string Value(object? v) => v switch
        {
            null => "null",
            bool b => b ? "true" : "false",
            string s => Str(s),
            double d => FloatLiteral(d),
            float f => FloatLiteral(f),
            decimal m => m.ToString(CultureInfo.InvariantCulture),
            IConvertible c when IsInteger(c) => c.ToString(CultureInfo.InvariantCulture),
            _ => throw new NotSupportedException($"No canonical law encoding for literal type '{v.GetType().Name}'.")
        };

        private static bool IsInteger(IConvertible c) => c.GetTypeCode() is TypeCode.SByte or TypeCode.Byte or TypeCode.Int16
            or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64;

        private static string Num(double d) => d.ToString("R", CultureInfo.InvariantCulture);

        private static string FloatLiteral(double d)
        {
            var text = Num(d);
            return text.IndexOfAny(['.', 'E', 'e']) < 0 ? text + ".0" : text;
        }
    }
}
