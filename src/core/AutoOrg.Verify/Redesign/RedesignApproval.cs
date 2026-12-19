using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Verify.Redesign;

/// <summary>
/// The statement a human approver signs (DSSE, ECDSA P-256 via <see cref="ProofSigning"/>). It binds the approval to the
/// exact proposal digest, candidate source digest and baseline source digest that were reviewed, for a bounded time.
/// </summary>
public sealed record RedesignApprovalStatement(
    string Schema,
    string ProposalSha256,
    string CandidateSha256,
    string BaselineSha256,
    string OrgName,
    string Role,
    string Approver,
    string ApprovedAt,
    string ExpiresAt,
    IReadOnlyList<string> Changes)
{
    public const string SchemaV1 = "autoorg.redesign.approval/v1";
    public const string PayloadType = "application/vnd.autoorg.redesign-approval+json";
}

public sealed record RedesignPromotionRequest(
    string SpecPath,
    RedesignProposal Proposal,
    DsseEnvelope? Approval,
    IReadOnlyDictionary<string, IReadOnlyList<ProofVerificationKey>> TrustedApprovers,
    string? OutPath = null,
    string? SpacePath = null,
    string? TracePath = null,
    string? LabelsPath = null,
    string? BindingsPath = null,
    DateTimeOffset? Now = null,
    Action<string>? Progress = null);

public sealed record RedesignPromotionReceipt(
    string OrgName,
    string ProposalSha256,
    string CandidateSha256,
    string WrittenTo,
    string Approver,
    string Role,
    string ApprovalKeyId,
    IReadOnlyList<RedesignChange> Changes);

/// <summary>Approval and promotion of a <see cref="RedesignProposal"/>. Every check fails closed.</summary>
public static class RedesignApproval
{
    public static readonly TimeSpan MaxValidity = TimeSpan.FromDays(30);
    public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        WriteIndented = true,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    public static RedesignProposal LoadProposal(string path)
    {
        RedesignProposal? p;
        try { p = JsonSerializer.Deserialize<RedesignProposal>(File.ReadAllText(path), Json); }
        catch (JsonException ex) { throw new RedesignException($"Malformed proposal {path}: {ex.Message}"); }
        if (p is null || p.Schema != RedesignProposal.SchemaV1)
            throw new RedesignException($"{path} is not a {RedesignProposal.SchemaV1} proposal.");
        if (RedesignEngine.Sha256Hex(p.CandidateSource) != p.CandidateSha256)
            throw new RedesignException("Proposal is internally inconsistent: candidateSource does not match candidateSha256 (tampered?).");
        return p;
    }

    public static DsseEnvelope LoadApproval(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<DsseEnvelope>(File.ReadAllText(path), ProofSigning.JsonOptions)
                ?? throw new RedesignException($"{path} is empty.");
        }
        catch (JsonException ex) { throw new RedesignException($"Malformed approval {path}: {ex.Message}"); }
    }

    /// <summary>Signs an approval of <paramref name="proposal"/> as <paramref name="approver"/> acting in <paramref name="role"/>.</summary>
    public static DsseEnvelope Approve(RedesignProposal proposal, string approver, string role, ECDsa key, TimeSpan validity,
        DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(approver)) throw new RedesignException("An approver identity is required.");
        if (!string.Equals(role, proposal.ApprovalRole, StringComparison.Ordinal))
            throw new RedesignException($"This proposal requires approval from role {proposal.ApprovalRole}, not {role}.");
        if (SameIdentity(approver, proposal.ProposedBy))
            throw new RedesignException($"Self-approval refused: {approver} proposed this change.");
        if (validity <= TimeSpan.Zero || validity > MaxValidity)
            throw new RedesignException($"Approval validity must be positive and at most {MaxValidity.TotalDays:0} days.");
        if (RedesignEngine.Sha256Hex(proposal.CandidateSource) != proposal.CandidateSha256)
            throw new RedesignException("Proposal candidateSource does not match candidateSha256; refusing to sign.");
        var at = (now ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var statement = new RedesignApprovalStatement(
            RedesignApprovalStatement.SchemaV1,
            RedesignEngine.Digest(proposal),
            proposal.CandidateSha256,
            proposal.Inputs.Spec.Sha256,
            proposal.OrgName,
            role,
            approver.Trim(),
            at.ToString("O", CultureInfo.InvariantCulture),
            at.Add(validity).ToString("O", CultureInfo.InvariantCulture),
            proposal.Changes.Select(c => c.ToString()).ToList());
        return ProofSigning.SignPayload(RedesignApprovalStatement.PayloadType, JsonSerializer.SerializeToUtf8Bytes(statement, Json), key);
    }

    /// <summary>
    /// Verifies the approval against keys trusted for the proposal's approval role, then recomputes the whole proposal from
    /// the current inputs and writes the candidate only when it is byte-for-byte what was approved and the baseline has
    /// not changed in the meantime.
    /// </summary>
    public static RedesignPromotionReceipt Promote(RedesignPromotionRequest request)
    {
        var proposal = request.Proposal;
        if (RedesignEngine.Sha256Hex(proposal.CandidateSource) != proposal.CandidateSha256)
            throw new RedesignException("Proposal candidateSource does not match candidateSha256 (tampered?).");
        var digest = RedesignEngine.Digest(proposal);
        var (statement, keyId) = OpenApproval(request, proposal, digest);

        var specFull = Path.GetFullPath(request.SpecPath);
        if (!File.Exists(specFull)) throw new RedesignException($"Missing spec file: {specFull}");
        if (RedesignEngine.Sha256Hex(File.ReadAllBytes(specFull)) != proposal.Inputs.Spec.Sha256)
            throw new RedesignException("Stale proposal: the spec changed since it was proposed and approved. Propose and approve again.");

        var specDir = Path.GetDirectoryName(specFull)!;
        string Resolve(string? overridePath, string recorded) => overridePath ?? Path.GetFullPath(Path.Combine(specDir, recorded));
        request.Progress?.Invoke("Re-running the redesign search to reproduce the approved proposal...");
        var replay = RedesignEngine.Propose(new RedesignRequest(
            specFull,
            Resolve(request.SpacePath, proposal.Inputs.Space.Path),
            Resolve(request.TracePath, proposal.Inputs.Trace.Path),
            Resolve(request.LabelsPath, proposal.Inputs.Objective.Path),
            proposal.Inputs.Bindings is { } b ? Resolve(request.BindingsPath, b.Path) : request.BindingsPath,
            proposal.ProposedBy,
            request.Progress));
        if (replay.Proposal is null)
            throw new RedesignException("The current inputs no longer produce a proposal that passes every gate; nothing was promoted.");
        var recomputed = replay.Proposal with
        {
            Inputs = replay.Proposal.Inputs with
            {
                Spec = replay.Proposal.Inputs.Spec with { Path = proposal.Inputs.Spec.Path },
                Space = replay.Proposal.Inputs.Space with { Path = proposal.Inputs.Space.Path },
                Trace = replay.Proposal.Inputs.Trace with { Path = proposal.Inputs.Trace.Path },
                Objective = replay.Proposal.Inputs.Objective with { Path = proposal.Inputs.Objective.Path },
                Bindings = replay.Proposal.Inputs.Bindings is { } rb && proposal.Inputs.Bindings is { } pb ? rb with { Path = pb.Path } : replay.Proposal.Inputs.Bindings
            }
        };
        if (RedesignEngine.Digest(recomputed) != digest)
            throw new RedesignException(
                "The proposal does not match a fresh run over the pinned inputs (tampered proposal, or changed space, trace, objective or bindings).");

        var outFull = Path.GetFullPath(request.OutPath ?? specFull);
        var outDir = Path.GetDirectoryName(outFull)!;
        var inPlace = RedesignEngine.SamePath(outFull, specFull);
        if (!inPlace && File.Exists(outFull))
            throw new RedesignException($"Output already exists: {outFull}. Choose a new --out path.");
        if (!RedesignEngine.SamePath(outDir, specDir) &&
            OrgBundle.ComputeIrSha256(AorgParser.Parse(proposal.CandidateSource, outDir)) != proposal.CandidateIrSha256)
            throw new RedesignException("The approved source resolves to different declarations in the output directory.");
        var bytes = new UTF8Encoding(false).GetBytes(proposal.CandidateSource);
        Directory.CreateDirectory(outDir);
        // Serialize local promotions and re-check freshness after the (potentially long) search.
        using var promotionLock = new FileStream(outFull + ".redesign.lock", FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        var tmp = Path.Combine(outDir, Path.GetRandomFileName());
        try
        {
            using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                output.Write(bytes);
            if (RedesignEngine.Sha256Hex(File.ReadAllBytes(specFull)) != proposal.Inputs.Spec.Sha256)
                throw new RedesignException("Stale proposal: the spec changed during promotion.");
            OpenApproval(request, proposal, digest);
            File.Move(tmp, outFull, overwrite: inPlace);
        }
        finally { File.Delete(tmp); }
        if (RedesignEngine.Sha256Hex(File.ReadAllBytes(outFull)) != proposal.CandidateSha256)
            throw new RedesignException($"Post-write check failed for {outFull}.");

        return new RedesignPromotionReceipt(proposal.OrgName, digest, proposal.CandidateSha256, outFull, statement.Approver, statement.Role,
            keyId, proposal.Changes);
    }

    private static (RedesignApprovalStatement Statement, string KeyId) OpenApproval(RedesignPromotionRequest request, RedesignProposal proposal,
        string digest)
    {
        if (request.Approval is null) throw new RedesignException("Promotion requires a signed approval.");
        if (!request.TrustedApprovers.TryGetValue(proposal.ApprovalRole, out var keys) || keys.Count == 0)
            throw new RedesignException($"No approver keys are trusted for role {proposal.ApprovalRole}.");
        var payload = ProofSigning.VerifyEnvelope(request.Approval, RedesignApprovalStatement.PayloadType, keys, out var error, out var keyId)
            ?? throw new RedesignException($"Approval signature rejected: {error}.");

        RedesignApprovalStatement? s;
        try { s = JsonSerializer.Deserialize<RedesignApprovalStatement>(payload, Json); }
        catch (JsonException ex) { throw new RedesignException($"Signed approval is malformed: {ex.Message}"); }
        if (s is null || s.Schema != RedesignApprovalStatement.SchemaV1) throw new RedesignException("Signed payload is not a redesign approval.");
        if (s.ProposalSha256 != digest) throw new RedesignException("Approval is for a different proposal (proposal digest mismatch).");
        if (s.CandidateSha256 != proposal.CandidateSha256) throw new RedesignException("Approval is for a different candidate.");
        if (s.BaselineSha256 != proposal.Inputs.Spec.Sha256) throw new RedesignException("Approval is for a different baseline.");
        if (s.OrgName != proposal.OrgName) throw new RedesignException("Approval names a different org.");
        if (s.Role != proposal.ApprovalRole) throw new RedesignException($"Approval is in role {s.Role}; {proposal.ApprovalRole} is required.");
        if (string.IsNullOrWhiteSpace(s.Approver) || SameIdentity(s.Approver, proposal.ProposedBy))
            throw new RedesignException("Self-approval refused: the approver is the proposer.");
        if (!DateTimeOffset.TryParse(s.ApprovedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var approvedAt)
            || !DateTimeOffset.TryParse(s.ExpiresAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiresAt))
            throw new RedesignException("Approval timestamps are malformed.");
        var now = request.Now ?? DateTimeOffset.UtcNow;
        if (expiresAt <= approvedAt || expiresAt - approvedAt > MaxValidity) throw new RedesignException("Approval validity window is invalid.");
        if (approvedAt > now + ClockSkew) throw new RedesignException("Approval is dated in the future.");
        if (now >= expiresAt) throw new RedesignException($"Approval expired at {s.ExpiresAt}.");
        return (s, keyId);
    }

    private static bool SameIdentity(string a, string b) =>
        string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
