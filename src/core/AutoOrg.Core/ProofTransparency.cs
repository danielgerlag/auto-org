using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoOrg.Core;

/// <summary>
/// Inclusion proof against a signed tree head (RFC 6962 Merkle tree, Rekor-shaped <c>verification.inclusionProof</c>).
/// <c>Checkpoint</c> is a signed note: <c>origin\nsize\nbase64(root)\n[extra lines]\n\n— name base64(keyhint‖sig)\n</c>.
/// </summary>
public sealed record ProofInclusionProof(long LogIndex, string RootHash, long TreeSize, IReadOnlyList<string> Hashes, string Checkpoint);

/// <summary>
/// A transparency-log entry for a signed proof certificate, carried outside the DSSE envelope in
/// <c>attestation.transparency</c>. Self-verifying: <c>Body</c> (base64) must be a <c>dsse</c> entry whose
/// <c>spec.payloadHash</c> is the SHA-256 of the envelope payload, and the inclusion proof must reach a checkpoint
/// signed by a trusted log key whose SPKI SHA-256 is <c>LogId</c>.
/// </summary>
public sealed record ProofTransparencyEntry(string LogId, long LogIndex, long IntegratedTime, string Body, ProofInclusionProof InclusionProof);

public sealed record ProofTransparencyVerification(string LogId, long LogIndex, long TreeSize, string Origin);

public static class ProofTransparency
{
    public const string EntryKind = "dsse";
    public const string EntryApiVersion = "0.0.1";
    private const string SignatureDash = "\u2014 ";

    public static byte[] LeafHash(byte[] body) => SHA256.HashData([0, .. body]);

    private static byte[] NodeHash(byte[] left, byte[] right) => SHA256.HashData([1, .. left, .. right]);

    /// <summary>Canonical Rekor-style <c>dsse</c> entry body binding a DSSE envelope's payload and signatures.</summary>
    public static byte[] EntryBody(DsseEnvelope envelope)
    {
        var payload = Convert.FromBase64String(envelope.Payload);
        var envelopeJson = JsonSerializer.SerializeToUtf8Bytes(envelope, ProofSigning.JsonOptions);
        var body = new JsonObject
        {
            ["apiVersion"] = EntryApiVersion,
            ["kind"] = EntryKind,
            ["spec"] = new JsonObject
            {
                ["envelopeHash"] = new JsonObject { ["algorithm"] = "sha256", ["value"] = Hex(SHA256.HashData(envelopeJson)) },
                ["payloadHash"] = new JsonObject { ["algorithm"] = "sha256", ["value"] = Hex(SHA256.HashData(payload)) },
                ["signatures"] = new JsonArray(envelope.Signatures.Select(s => (JsonNode)new JsonObject
                {
                    ["keyid"] = s.Keyid, ["signature"] = s.Sig
                }).ToArray())
            }
        };
        using var doc = JsonDocument.Parse(body.ToJsonString());
        return Encoding.UTF8.GetBytes(CanonicalJson.Serialize(doc.RootElement));
    }

    /// <summary>RFC 6962 Merkle tree hash of the given leaf hashes.</summary>
    public static byte[] RootHash(IReadOnlyList<byte[]> leaves) => leaves.Count == 0 ? SHA256.HashData([]) : Mth(leaves, 0, leaves.Count);

    private static byte[] Mth(IReadOnlyList<byte[]> leaves, int start, int count)
    {
        if (count == 1) return leaves[start];
        var k = LargestPowerOfTwoBelow(count);
        return NodeHash(Mth(leaves, start, k), Mth(leaves, start + k, count - k));
    }

    /// <summary>RFC 6962 audit path for leaf <paramref name="index"/>.</summary>
    public static IReadOnlyList<byte[]> InclusionPath(IReadOnlyList<byte[]> leaves, int index)
    {
        var path = new List<byte[]>();
        Path(leaves, 0, leaves.Count, index, path);
        return path;
    }

    private static void Path(IReadOnlyList<byte[]> leaves, int start, int count, int index, List<byte[]> path)
    {
        if (count <= 1) return;
        var k = LargestPowerOfTwoBelow(count);
        if (index < k)
        {
            Path(leaves, start, k, index, path);
            path.Add(Mth(leaves, start + k, count - k));
        }
        else
        {
            Path(leaves, start + k, count - k, index - k, path);
            path.Add(Mth(leaves, start, k));
        }
    }

    private static int LargestPowerOfTwoBelow(int n)
    {
        int k = 1;
        while (k << 1 < n) k <<= 1;
        return k;
    }

    /// <summary>RFC 9162 §2.1.3.2 inclusion proof verification.</summary>
    public static bool VerifyInclusion(long index, long size, byte[] leafHash, IReadOnlyList<byte[]> proof, byte[] root)
    {
        if (index < 0 || index >= size) return false;
        long fn = index, sn = size - 1;
        var r = leafHash;
        foreach (var p in proof)
        {
            if (p.Length != 32 || sn == 0) return false;
            if ((fn & 1) == 1 || fn == sn)
            {
                r = NodeHash(p, r);
                if ((fn & 1) == 0)
                    while ((fn & 1) == 0 && fn != 0) { fn >>= 1; sn >>= 1; }
            }
            else
            {
                r = NodeHash(r, p);
            }
            fn >>= 1;
            sn >>= 1;
        }
        return sn == 0 && CryptographicOperations.FixedTimeEquals(r, root);
    }

    /// <summary>Signs a checkpoint note for (<paramref name="origin"/>, size, root) with a log key.</summary>
    public static string SignCheckpoint(string origin, long size, byte[] root, ECDsa logKey)
    {
        if (origin.Contains('\n') || string.IsNullOrWhiteSpace(origin)) throw new ArgumentException("Invalid log origin.", nameof(origin));
        var text = $"{origin}\n{size}\n{Convert.ToBase64String(root)}\n";
        var sig = logKey.SignData(Encoding.UTF8.GetBytes(text), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        var hint = Convert.FromHexString(ProofSigning.KeyId(logKey))[..4];
        return $"{text}\n{SignatureDash}{origin} {Convert.ToBase64String([.. hint, .. sig])}\n";
    }

    /// <summary>
    /// Verifies <paramref name="entry"/> for the DSSE <paramref name="payload"/> against trusted log keys. Returns null and
    /// an error when the entry does not prove the payload was logged.
    /// </summary>
    public static ProofTransparencyVerification? Verify(ProofTransparencyEntry? entry, byte[] payload,
        IReadOnlyList<ProofVerificationKey> logKeys, out string error)
    {
        error = "";
        if (entry?.InclusionProof is not { } proof) { error = "no transparency-log entry"; return null; }
        if (logKeys.Count == 0) { error = "no trusted transparency-log keys are configured"; return null; }
        var key = logKeys.FirstOrDefault(k => string.Equals(k.KeyId, entry.LogId?.ToLowerInvariant(), StringComparison.Ordinal));
        if (key is null) { error = $"log id '{entry.LogId}' is not a trusted transparency log"; return null; }

        byte[] body;
        try { body = Convert.FromBase64String(entry.Body ?? ""); }
        catch (FormatException) { error = "entry body is not valid base64"; return null; }
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            static bool Is(JsonElement e, string value) => e.ValueKind == JsonValueKind.String && e.GetString() == value;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("kind", out var kind) || !Is(kind, EntryKind) ||
                !root.TryGetProperty("spec", out var spec) || spec.ValueKind != JsonValueKind.Object ||
                !spec.TryGetProperty("payloadHash", out var ph) || ph.ValueKind != JsonValueKind.Object ||
                !ph.TryGetProperty("algorithm", out var alg) || !Is(alg, "sha256") ||
                !ph.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.String)
            {
                error = "entry body is not a dsse entry with a sha256 payloadHash";
                return null;
            }
            if (!string.Equals(value.GetString(), Hex(SHA256.HashData(payload)), StringComparison.OrdinalIgnoreCase))
            {
                error = "entry body does not record this certificate's DSSE payload";
                return null;
            }
        }
        catch (JsonException) { error = "entry body is not JSON"; return null; }

        if (proof.LogIndex != entry.LogIndex) { error = "inclusion proof is for a different log index"; return null; }
        byte[] rootHash;
        List<byte[]> hashes;
        try
        {
            rootHash = Convert.FromHexString(proof.RootHash ?? "");
            hashes = (proof.Hashes ?? []).Select(h => Convert.FromHexString(h ?? "")).ToList();
        }
        catch (FormatException) { error = "inclusion proof hashes are not hex"; return null; }
        if (rootHash.Length != 32 || !VerifyInclusion(proof.LogIndex, proof.TreeSize, LeafHash(body), hashes, rootHash))
        {
            error = "inclusion proof does not reach the recorded root";
            return null;
        }

        var note = ParseCheckpoint(proof.Checkpoint ?? "", key, out error);
        if (note is null) return null;
        if (note.Value.Size != proof.TreeSize || !CryptographicOperations.FixedTimeEquals(note.Value.Root, rootHash))
        {
            error = "checkpoint does not sign the inclusion proof's tree head";
            return null;
        }
        return new ProofTransparencyVerification(key.KeyId, entry.LogIndex, proof.TreeSize, note.Value.Origin);
    }

    private static (string Origin, long Size, byte[] Root)? ParseCheckpoint(string checkpoint, ProofVerificationKey key, out string error)
    {
        error = "checkpoint is malformed";
        var split = checkpoint.IndexOf("\n\n", StringComparison.Ordinal);
        if (split < 0) return null;
        var text = checkpoint[..(split + 1)];
        var lines = text.Split('\n');
        if (lines.Length < 4 || !long.TryParse(lines[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var size))
            return null;
        byte[] root;
        try { root = Convert.FromBase64String(lines[2]); }
        catch (FormatException) { return null; }
        var hint = Convert.FromHexString(key.KeyId)[..4];
        foreach (var line in checkpoint[(split + 2)..].Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.StartsWith(SignatureDash, StringComparison.Ordinal)) continue;
            var space = line.LastIndexOf(' ');
            byte[] raw;
            try { raw = Convert.FromBase64String(line[(space + 1)..]); }
            catch (FormatException) { continue; }
            if (raw.Length <= 4 || !raw.AsSpan(0, 4).SequenceEqual(hint)) continue;
            if (key.Key.VerifyData(Encoding.UTF8.GetBytes(text), raw[4..], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                return (lines[0], size, root);
        }
        error = "checkpoint is not signed by the trusted log key";
        return null;
    }

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);
}

/// <summary>
/// A minimal append-only transparency log on the local file system, for offline and air-gapped deployments. Entries are
/// stored as <c>entries/&lt;index&gt;.body</c>; every append returns an inclusion proof against a freshly signed checkpoint.
/// It proves inclusion in a signed tree head, not consistency between heads: monitors must compare checkpoints.
/// </summary>
public sealed class LocalTransparencyLog
{
    private readonly string _dir;
    private readonly ECDsa _key;
    private readonly string _origin;

    private LocalTransparencyLog(string dir, ECDsa key, string origin)
    {
        _dir = dir;
        _key = key;
        _origin = origin;
    }

    public string PublicKeyPem => _key.ExportSubjectPublicKeyInfoPem();
    public string LogId => ProofSigning.KeyId(_key);

    public static LocalTransparencyLog Init(string dir, string origin)
    {
        if (File.Exists(Path.Combine(dir, "log.key.pem"))) throw new IOException($"A transparency log already exists in {dir}.");
        Directory.CreateDirectory(Path.Combine(dir, "entries"));
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        File.WriteAllText(Path.Combine(dir, "log.key.pem"), key.ExportPkcs8PrivateKeyPem());
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(dir, "log.key.pem"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(Path.Combine(dir, "log.pub.pem"), key.ExportSubjectPublicKeyInfoPem());
        File.WriteAllText(Path.Combine(dir, "origin"), origin);
        return new LocalTransparencyLog(dir, key, origin);
    }

    public static LocalTransparencyLog Open(string dir)
    {
        var key = ProofSigning.LoadPrivateKeyPem(File.ReadAllText(Path.Combine(dir, "log.key.pem")));
        return new LocalTransparencyLog(dir, key, File.ReadAllText(Path.Combine(dir, "origin")).Trim());
    }

    public ProofTransparencyEntry Append(DsseEnvelope envelope)
    {
        var entries = Path.Combine(_dir, "entries");
        using var lockFile = new FileStream(Path.Combine(_dir, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var bodies = Directory.GetFiles(entries, "*.body").OrderBy(f => f, StringComparer.Ordinal).Select(File.ReadAllBytes).ToList();
        var body = ProofTransparency.EntryBody(envelope);
        int index = bodies.Count;
        File.WriteAllBytes(Path.Combine(entries, $"{index:D12}.body"), body);
        bodies.Add(body);
        var leaves = bodies.Select(ProofTransparency.LeafHash).ToList();
        var root = ProofTransparency.RootHash(leaves);
        var proof = new ProofInclusionProof(index, Convert.ToHexStringLower(root), leaves.Count,
            ProofTransparency.InclusionPath(leaves, index).Select(Convert.ToHexStringLower).ToList(),
            ProofTransparency.SignCheckpoint(_origin, leaves.Count, root, _key));
        return new ProofTransparencyEntry(LogId, index, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Convert.ToBase64String(body), proof);
    }
}
