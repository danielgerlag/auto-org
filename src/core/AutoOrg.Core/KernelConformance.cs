using System.Globalization;
using System.Text.Json;

namespace AutoOrg.Core;

/// <summary>
/// Runtime binding: golden conformance vectors (the `aorg conformance` shape) replayed through the executing
/// <see cref="OrgStepKernel"/>. A certificate records the vectors with the verifier kernel's outputs; admission replays
/// their inputs on the runtime's own kernel and requires the same canonical digest. Each vector drives one handler with
/// one sample payload, so a match is evidence of kernel parity on those inputs, not semantic equivalence.
/// </summary>
public static class KernelConformance
{
    public const string KernelId = "aorg-step-kernel";

    private static readonly string[] InputFields = ["name", "actorName", "entityKey", "envelope", "mockJudgeResult"];

    /// <summary>Replays the inputs of <paramref name="vectors"/> and returns normalized vectors with this kernel's outputs.</summary>
    public static IReadOnlyList<JsonElement> Run(OrgSpec spec, IReadOnlyList<JsonElement> vectors)
    {
        var kernel = new OrgStepKernel(spec);
        return vectors.Select(v => RunOne(spec, kernel, v)).ToList();
    }

    public static string Digest(IReadOnlyList<JsonElement> vectors)
    {
        using var doc = JsonDocument.Parse("[" + string.Join(",", vectors.Select(v => v.GetRawText())) + "]");
        return CanonicalJson.Sha256(doc.RootElement);
    }

    public static ProofRuntimeBinding Bind(OrgSpec spec, IReadOnlyList<JsonElement> inputs)
    {
        var vectors = Run(spec, inputs);
        return new ProofRuntimeBinding(ProofRuntimeBinding.SuiteV1, KernelId, Digest(vectors), vectors);
    }

    /// <summary>Errors when the executing kernel does not reproduce <paramref name="binding"/>.</summary>
    public static IReadOnlyList<string> Check(OrgSpec spec, ProofRuntimeBinding? binding, out int matched)
    {
        matched = 0;
        if (binding is null) return ["certificate has no runtime conformance binding"];
        if (binding.Suite != ProofRuntimeBinding.SuiteV1) return [$"unsupported runtime conformance suite '{binding.Suite}'"];
        var recorded = binding.Vectors ?? [];
        try
        {
            if (Digest(recorded) != binding.VectorsSha256) return ["runtime conformance vectors do not match their digest"];
            var covered = recorded.Select(v => (Actor: v.GetProperty("actorName").GetString(),
                Msg: v.GetProperty("envelope").GetProperty("msgType").GetString())).ToHashSet();
            var missing = MessageHandlers(spec).Where(h => !covered.Contains(h)).Select(h => $"{h.Actor}.{h.Msg}").ToList();
            if (missing.Count > 0) return [$"no conformance vector for handler(s) {string.Join(", ", missing)}"];
            var actual = Run(spec, recorded);
            var errors = new List<string>();
            for (int i = 0; i < recorded.Count; i++)
            {
                using var a = JsonDocument.Parse(actual[i].GetRawText());
                if (CanonicalJson.Serialize(a.RootElement) == CanonicalJson.Serialize(recorded[i])) matched++;
                else errors.Add($"kernel diverges on vector '{Name(recorded[i])}'");
            }
            if (errors.Count == 0 && Digest(actual) != binding.VectorsSha256)
                errors.Add("executing kernel's conformance digest differs from the certificate");
            return errors;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
        {
            return [$"runtime conformance vectors are malformed: {ex.Message}"];
        }
    }

    /// <summary>Handlers the golden vectors must cover: one per message handler whose message is declared.</summary>
    private static IEnumerable<(string? Actor, string? Msg)> MessageHandlers(OrgSpec spec)
        => spec.Actors.SelectMany(a => a.Handlers
            .Where(h => h.HandlerKind == "message" && spec.Messages.Any(m => m.Name == h.MsgType))
            .Select(h => ((string?)a.Name, (string?)h.MsgType)));

    private static string Name(JsonElement v) =>
        v.ValueKind == JsonValueKind.Object && v.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "?";

    private static JsonElement RunOne(OrgSpec spec, OrgStepKernel kernel, JsonElement vector)
    {
        if (vector.ValueKind != JsonValueKind.Object) throw new FormatException("conformance vector must be an object");
        var actorName = vector.GetProperty("actorName").GetString()!;
        var actor = spec.Actors.FirstOrDefault(a => a.Name == actorName)
            ?? throw new FormatException($"conformance vector names unknown actor '{actorName}'");
        var envEl = vector.GetProperty("envelope");
        var payload = Clr(envEl.GetProperty("payload")) as Dictionary<string, object?>
            ?? throw new FormatException("conformance envelope payload must be an object");
        var env = new OrgEnvelope(
            envEl.GetProperty("envelopeId").GetString()!,
            envEl.GetProperty("correlationId").GetString()!,
            envEl.GetProperty("sender").GetString()!,
            envEl.GetProperty("target").GetString()!,
            envEl.GetProperty("msgType").GetString()!,
            payload);
        var judge = vector.TryGetProperty("mockJudgeResult", out var j) ? Clr(j) : null;
        var initial = ActorInstanceState.CreateInitial(actor);

        string outcome;
        Dictionary<string, object?> fields;
        List<string> keys = [];
        try
        {
            var session = kernel.BeginTurn(actor, vector.GetProperty("entityKey").GetString()!, initial, env);
            var step = session.Advance();
            while (step is NeedPreCommitEffect need)
                step = session.Resume(need.ContinuationId, need.Effect is EvalJudgeEffect ? judge : session.SamplePendingResult("Passed"));
            (outcome, fields) = step switch
            {
                Committed c => ("committed", c.NewState.SnapshotForSerialization()),
                GuardBlocked => ("guard_blocked", initial.SnapshotForSerialization()),
                Stashed s => ("stashed", s.UpdatedState.SnapshotForSerialization()),
                DuplicateEnvelopeIgnored => ("duplicate", initial.SnapshotForSerialization()),
                ContractViolation => ("contract_violation", initial.SnapshotForSerialization()),
                _ => ("unknown", initial.SnapshotForSerialization())
            };
            if (step is Committed committed)
                keys = committed.Outbox.OfType<InvokeIrreversibleToolOutbox>().Select(i => i.IdempotencyKey).ToList();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            (outcome, fields) = ("error", initial.SnapshotForSerialization());
        }

        var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            foreach (var name in InputFields)
            {
                w.WritePropertyName(name);
                if (vector.TryGetProperty(name, out var input)) input.WriteTo(w);
                else w.WriteNullValue();
            }
            w.WriteString("expectedOutcome", outcome);
            w.WritePropertyName("expectedFields");
            w.WriteStartObject();
            foreach (var (field, value) in fields.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                w.WritePropertyName(field);
                var isSet = actor.StateFields.FirstOrDefault(f => f.Name == field)?.TypeName.StartsWith("Set<", StringComparison.Ordinal) == true;
                WriteValue(w, isSet && value is IEnumerable<object?> set ? OrgValueTypes.OrderedMembers(set) : value, numeric: true);
            }
            w.WriteEndObject();
            w.WritePropertyName("expectedIrreversibleIdempotencyKeys");
            w.WriteStartArray();
            foreach (var k in keys) w.WriteStringValue(k);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        using var doc = JsonDocument.Parse(buffer.ToArray());
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Writes a runtime value. Inputs keep their type (doubles always carry a fraction or exponent). Outputs are compared
    /// by value (<paramref name="numeric"/>): runtimes may box an Int result as a whole-number double, so an integral
    /// number within ±2^53 is written as an integer.
    /// </summary>
    internal static void WriteValue(Utf8JsonWriter w, object? value, bool numeric = false)
    {
        switch (value)
        {
            case null: w.WriteNullValue(); break;
            case bool b: w.WriteBooleanValue(b); break;
            case string s: w.WriteStringValue(s); break;
            case int or long or short or byte or sbyte or ushort or uint:
                w.WriteRawValue(Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)); break;
            case double or float or decimal:
            {
                var d = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (!double.IsFinite(d)) throw new FormatException("non-finite value in conformance vector");
                if (numeric && d == Math.Floor(d) && Math.Abs(d) <= 9007199254740992d)
                {
                    w.WriteRawValue(((long)d).ToString(CultureInfo.InvariantCulture));
                    break;
                }
                var text = d.ToString("R", CultureInfo.InvariantCulture);
                w.WriteRawValue(text.IndexOfAny(['.', 'E', 'e']) < 0 ? text + ".0" : text);
                break;
            }
            case JsonElement je: je.WriteTo(w); break;
            case IDictionary<string, object?> map:
                w.WriteStartObject();
                foreach (var (k, v) in map.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    w.WritePropertyName(k);
                    WriteValue(w, v, numeric);
                }
                w.WriteEndObject();
                break;
            case ISet<object?> or ISet<string> when numeric:
                WriteValue(w, OrgValueTypes.OrderedMembers((IEnumerable<object?>)value), numeric);
                break;
            case System.Collections.IEnumerable items:
                w.WriteStartArray();
                foreach (var item in items) WriteValue(w, item, numeric);
                w.WriteEndArray();
                break;
            default: w.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture)); break;
        }
    }

    private static object? Clr(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        // Box each branch: a numeric conditional would otherwise widen JSON integers to double.
        JsonValueKind.Number => e.GetRawText().IndexOfAny(['.', 'e', 'E']) >= 0 ? (object)e.GetDouble()
            : e.TryGetInt32(out var i) ? (object)i : e.TryGetInt64(out var l) ? (object)l : (object)e.GetDouble(),
        JsonValueKind.Array => e.EnumerateArray().Select(Clr).ToList(),
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => Clr(p.Value), StringComparer.Ordinal),
        _ => null
    };

    /// <summary>Serializes vectors produced by an exporter into elements with runtime number types preserved.</summary>
    public static JsonElement ToElement(IDictionary<string, object?> vector)
    {
        var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer)) WriteValue(w, vector);
        using var doc = JsonDocument.Parse(buffer.ToArray());
        return doc.RootElement.Clone();
    }
}
