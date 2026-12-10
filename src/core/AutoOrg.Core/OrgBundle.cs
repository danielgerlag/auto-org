using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AutoOrg.Core;

public enum ProofPolicy
{
    UnsafeUnverified,
    DevBfs,
    StrictFormal
}

public sealed record ProofAttestation(
    string Tier, // "dev_bfs" | "strict_formal"
    bool Passed,
    int ExploredStates,
    int TransitionsExplored,
    IReadOnlyList<string> PropertiesProved,
    string VerifierVersion);

public sealed class OrgBundleIntegrityException(string message) : Exception(message);

public sealed record OrgBundle(
    OrgSpec Spec,
    string RawSource,
    string ContractSha256,
    string LawSha256,
    ProofAttestation? Attestation)
{
    public static OrgBundle Build(OrgSpec spec, string rawSource, ProofAttestation? attestation = null)
    {
        var (contractHash, lawHash) = ComputeHashes(spec);
        return new OrgBundle(spec, rawSource, contractHash, lawHash, attestation);
    }

    public static (string ContractSha256, string LawSha256) ComputeHashes(OrgSpec spec)
    {
        var contractCanonical = new StringBuilder();
        contractCanonical.Append("ORG:").AppendLine(spec.Name);
        foreach (var e in spec.Enums.OrderBy(x => x.Name, StringComparer.Ordinal))
            contractCanonical.Append("ENUM:").Append(e.Name).Append('=').AppendLine(string.Join(",", e.Values));
        foreach (var m in spec.Messages.OrderBy(x => x.Name, StringComparer.Ordinal))
            contractCanonical.Append("MSG:").Append(m.Name).Append('(')
                .Append(string.Join(",", m.Fields.Select(f => $"{f.Name}:{f.TypeName}"))).AppendLine(")");
        foreach (var t in spec.Tools.OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            contractCanonical.Append("TOOL:").Append(t.Name).Append(':').Append(t.Effect).Append('{');
            foreach (var op in t.OpDecls.OrderBy(o => o.Name, StringComparer.Ordinal))
                contractCanonical.Append(op.Name).Append('(')
                    .Append(string.Join(",", op.Params.Select(p => $"{p.Name}:{p.TypeName}")))
                    .Append(")->").Append(op.ReturnType).Append(';');
            contractCanonical.AppendLine("}");
        }
        foreach (var fn in spec.ExternFunctions.OrderBy(x => x.Name, StringComparer.Ordinal))
            contractCanonical.Append("EXTERN:").Append(fn.Name).Append('(')
                .Append(string.Join(",", fn.Params.Select(p => $"{p.Name}:{p.TypeName}")))
                .Append(")->").AppendLine(fn.ReturnType);

        var lawCanonical = new StringBuilder();
        lawCanonical.Append("VERSION:").AppendLine(spec.Version);
        foreach (var m in spec.Memories.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("MEM:").Append(m.Name).Append(':').Append(m.Kind).Append(':').AppendLine(m.Classification);
        foreach (var g in spec.MemoryGroups.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("MGRP:").Append(g.Name).Append('{')
                .Append(string.Join(";", g.Grants.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => $"{kv.Key}:{string.Join("|", kv.Value.OrderBy(p => p, StringComparer.Ordinal))}")))
                .AppendLine("}");
        foreach (var j in spec.Judges.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("JUDGE:").Append(j.Name).Append(':').Append(j.DecisionTier).Append(':')
                .AppendLine(string.Join(",", j.Questions.Select(q => q.ToString())));
        foreach (var d in spec.Decisions.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("DEC:").Append(d.Name).Append(':').Append(d.HitPolicy).Append(':')
                .AppendLine(string.Join(";", d.Rows.Select(r => $"{r.Condition}=>{r.Result}")));
        foreach (var r in spec.Roles.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("ROLE:").Append(r.Name).Append(':').Append(r.TimeoutAction).Append(':').AppendLine(r.EscalateTarget ?? "");
        foreach (var a in spec.Actors.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("ACTOR:").Append(a.Name).Append(':').Append(a.KeyBy?.ToString() ?? "")
                .Append(':').Append(string.Join(",", a.StateFields.Select(sf => sf.ToString())))
                .Append(':').AppendLine(string.Join(";", a.Handlers.Select(h => $"{h.MsgType}<-{string.Join("|", h.AllowedSources)}:{string.Join(",", h.Body)}")));
        foreach (var ag in spec.Agents.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("AGENT:").Append(ag.Name).Append(':').Append(ag.ModelTier).Append(':').Append(ag.MaxTurns)
                .Append(':').Append(ag.ThreadByField ?? "")
                .Append(':').Append(string.Join(",", ag.Tools.Select(t => $"{t.ToolName}({string.Join(",", t.AllowedOps ?? [])})")))
                .Append(':').Append(string.Join(",", ag.Emits.Select(e => $"{e.MsgType}->{string.Join("|", e.Targets)}")))
                .Append(':').AppendLine(ag.Directive);
        foreach (var p in spec.Policies.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("POL:").Append(p.Name).Append(':').AppendLine(string.Join(",", p.Rules));
        foreach (var fn in spec.ExternFunctions.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("ENSURES:").Append(fn.Name).Append(':').AppendLine(fn.Ensures?.ToString() ?? "");
        foreach (var v in spec.Verifications.OrderBy(x => x.Name, StringComparer.Ordinal))
            lawCanonical.Append("VER:").Append(v.Name).Append(':')
                .Append(string.Join(";", v.Invariants.Select(i => $"{i.Name}:{i.Predicate}")))
                .Append('|').AppendLine(string.Join(";", v.Temporals.Select(t => $"{t.Name}:{t.Predicate}")));

        return (Sha256Hex(contractCanonical.ToString()), Sha256Hex(lawCanonical.ToString()));
    }

    public void VerifyIntegrity(ProofPolicy policy)
    {
        var (expectedContract, expectedLaw) = ComputeHashes(Spec);
        if (!string.Equals(ContractSha256, expectedContract, StringComparison.Ordinal))
            throw new OrgBundleIntegrityException(
                $"OrgBundle contract_sha256 mismatch for '{Spec.Name}': expected {expectedContract}, got {ContractSha256}.");
        if (!string.Equals(LawSha256, expectedLaw, StringComparison.Ordinal))
            throw new OrgBundleIntegrityException(
                $"OrgBundle law_sha256 mismatch for '{Spec.Name}': expected {expectedLaw}, got {LawSha256}.");

        var staticErrors = StaticAnalyzer.Analyze(Spec).Where(d => d.Severity == "ERROR").ToList();
        if (staticErrors.Count > 0)
            throw new OrgBundleIntegrityException(
                $"OrgBundle '{Spec.Name}' failed static checks: {string.Join("; ", staticErrors.Select(e => $"{e.Code}:{e.Message}"))}");

        if (policy == ProofPolicy.UnsafeUnverified) return;

        if (Attestation is null || !Attestation.Passed)
            throw new OrgBundleIntegrityException(
                $"OrgBundle '{Spec.Name}' rejected under ProofPolicy.{policy}: missing or failed proof attestation.");

        if (policy == ProofPolicy.StrictFormal && !string.Equals(Attestation.Tier, "strict_formal", StringComparison.Ordinal))
            throw new OrgBundleIntegrityException(
                $"OrgBundle '{Spec.Name}' rejected under ProofPolicy.StrictFormal: attestation tier is '{Attestation.Tier}' (requires external TLC/Apalache + Z3 'strict_formal').");
    }

    public bool CanHotSwapFrom(OrgBundle current, ProofPolicy policy, out string reason)
    {
        try
        {
            VerifyIntegrity(policy);
        }
        catch (OrgBundleIntegrityException ex)
        {
            reason = ex.Message;
            return false;
        }

        if (!string.Equals(ContractSha256, current.ContractSha256, StringComparison.Ordinal))
        {
            reason = $"Hot-swap rejected: contract_sha256 changed ({current.ContractSha256[..12]} -> {ContractSha256[..12]}). Redeploy Plane 3 adapters.";
            return false;
        }

        reason = "Compatible contract_sha256 and verified law_sha256.";
        return true;
    }

    public string ToManifestJson()
    {
        var dto = new OrgBundleDiskDto(
            BundleVersion: "1.0",
            OrgName: Spec.Name,
            OrgVersion: Spec.Version,
            ContractSha256: ContractSha256,
            LawSha256: LawSha256,
            Attestation: Attestation,
            Ir: Spec,
            RawSource: RawSource);

        return JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }

    public static OrgBundle FromManifestJson(string json, ProofPolicy policy)
    {
        var dto = JsonSerializer.Deserialize<OrgBundleDiskDto>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                  ?? throw new OrgBundleIntegrityException("Invalid OrgBundle manifest JSON.");
        var spec = AorgParser.Parse(dto.RawSource);
        var bundle = new OrgBundle(spec, dto.RawSource, dto.ContractSha256, dto.LawSha256, dto.Attestation);
        bundle.VerifyIntegrity(policy);
        return bundle;
    }

    private sealed record OrgBundleDiskDto(
        string BundleVersion,
        string OrgName,
        string OrgVersion,
        string ContractSha256,
        string LawSha256,
        ProofAttestation? Attestation,
        OrgSpec Ir,
        string RawSource);

    private static string Sha256Hex(string input)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
}
