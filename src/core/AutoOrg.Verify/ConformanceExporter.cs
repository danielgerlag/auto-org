using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Verify;

public sealed record ConformanceStepVector(
    string Name,
    string ActorName,
    string EntityKey,
    OrgEnvelope Envelope,
    Dictionary<string, object?>? MockJudgeResult,
    string ExpectedOutcome, // "committed" | "duplicate" | "guard_blocked" | "stashed" | "contract_violation"
    Dictionary<string, object?> ExpectedFields,
    IReadOnlyList<string> ExpectedIrreversibleIdempotencyKeys);

public sealed record GoldenConformanceSuite(
    string OrgName,
    string ContractSha256,
    string LawSha256,
    IReadOnlyList<ConformanceStepVector> Vectors);

/// <summary>
/// Exports deterministic golden conformance vectors directly from the .NET `OrgStepKernel`
/// so sibling runtimes (Python/LangGraph, future Go/Rust) can prove bit-for-bit semantic parity in CI.
/// </summary>
public static class ConformanceExporter
{
    public static GoldenConformanceSuite GenerateForSpec(OrgBundle bundle)
    {
        var kernel = new OrgStepKernel(bundle.Spec);
        var vectors = new List<ConformanceStepVector>();

        foreach (var actor in bundle.Spec.Actors)
        {
            foreach (var handler in actor.Handlers)
            {
                var src = handler.AllowedSources.FirstOrDefault() ?? "World";
                var mdecl = bundle.Spec.Messages.FirstOrDefault(m => m.Name == handler.MsgType);
                if (mdecl is null) continue;

                var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var f in mdecl.Fields)
                {
                    payload[f.Name] = f.TypeName switch
                    {
                        "Int" => 40,
                        "Bool" => true,
                        "Float" => 0.5,
                        "Id" => "CONF-1",
                        "Hash" => "h123456",
                        _ => "sample"
                    };
                }

                var key = actor.KeyBy is not null && payload.TryGetValue(actor.KeyBy.Name, out var kv) ? kv!.ToString()! : "CONF-1";
                var initial = ActorInstanceState.CreateInitial(actor);
                var env = new OrgEnvelope($"conf_{actor.Name}_{handler.MsgType}_1", key, src, actor.Name, handler.MsgType, payload);

                var session = kernel.BeginTurn(actor, key, initial, env);
                var step = session.Advance();
                Dictionary<string, object?>? mockJudge = null;

                while (step is NeedPreCommitEffect need)
                {
                    object? val;
                    if (need.Effect is EvalJudgeEffect je)
                    {
                        var jdecl = bundle.Spec.Judges.First(j => j.Name == je.JudgeName);
                        mockJudge = new Dictionary<string, object?>(StringComparer.Ordinal) { ["status"] = "Ok" };
                        foreach (var q in jdecl.Questions)
                        {
                            mockJudge[q.Name] = q switch
                            {
                                NoulQuestion => 0.05,
                                ChoiceQuestion cq => new Dictionary<string, object?>(StringComparer.Ordinal) { ["value"] = cq.Options.Keys.First(), ["confidence"] = 0.95 },
                                ScoreQuestion => new Dictionary<string, object?>(StringComparer.Ordinal) { ["score"] = 1.0, ["confidence"] = 0.95 },
                                _ => 0.0
                            };
                        }
                        val = mockJudge;
                    }
                    else
                    {
                        val = session.SamplePendingResult("Passed");
                    }
                    step = session.Resume(need.ContinuationId, val);
                }

                var (outcomeName, fieldsSnap, idemKeys) = step switch
                {
                    Committed c => ("committed", c.NewState.SnapshotForSerialization(),
                        c.Outbox.OfType<InvokeIrreversibleToolOutbox>().Select(i => i.IdempotencyKey).ToList()),
                    GuardBlocked => ("guard_blocked", initial.SnapshotForSerialization(), new List<string>()),
                    Stashed s => ("stashed", s.UpdatedState.SnapshotForSerialization(), new List<string>()),
                    DuplicateEnvelopeIgnored => ("duplicate", initial.SnapshotForSerialization(), new List<string>()),
                    ContractViolation => ("contract_violation", initial.SnapshotForSerialization(), new List<string>()),
                    _ => ("unknown", initial.SnapshotForSerialization(), new List<string>())
                };

                vectors.Add(new ConformanceStepVector(
                    Name: $"{actor.Name}_on_{handler.MsgType}",
                    ActorName: actor.Name,
                    EntityKey: key,
                    Envelope: env,
                    MockJudgeResult: mockJudge,
                    ExpectedOutcome: outcomeName,
                    ExpectedFields: fieldsSnap,
                    ExpectedIrreversibleIdempotencyKeys: idemKeys));
            }
        }

        return new GoldenConformanceSuite(bundle.Spec.Name, bundle.ContractSha256, bundle.LawSha256, vectors);
    }

    public static string ToJson(GoldenConformanceSuite suite)
        => JsonSerializer.Serialize(suite, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
}
