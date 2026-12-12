using System.Diagnostics;
using System.Text.Json;
using AutoOrg.Core;

namespace AutoOrg.Runtime.Foundry;

/// <summary>
/// Built-in zero-dependency W3C OpenTelemetry ActivitySource for auto-org runtime spans:
/// `org.turn`, `org.judge`, `org.agent`, `org.outbox`, `org.human_gate`.
/// Wire any OTel SDK exporter (or `AutoOrg.Telemetry.Otlp`) to subscribe to `ActivitySourceName`.
/// </summary>
public static class OrgTelemetry
{
    public const string ActivitySourceName = "AutoOrg.Runtime";
    public static readonly ActivitySource Source = new(ActivitySourceName, "0.1.0");
}

/// <summary>
/// Thread-safe append-only JSONL flight trace recorder producing files directly compatible
/// with `aorg replay &lt;bundle.orgir.json&gt; &lt;trace.jsonl&gt;` for deterministic offline replay.
/// </summary>
public sealed class JsonlReplayRecorder
{
    private readonly string _path;
    private readonly object _lock = new();

    public string FilePath => _path;

    public JsonlReplayRecorder(string filePath)
    {
        _path = Path.GetFullPath(filePath);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
    }

    public void RecordActorTurn(OrgEnvelope env, IReadOnlyList<object?> effectResults)
    {
        var line = JsonSerializer.Serialize(new
        {
            envelopeId = env.EnvelopeId,
            correlationId = env.CorrelationId,
            sender = env.Sender,
            target = env.Target,
            msgType = env.MsgType,
            payload = env.Payload,
            effectResults
        });
        lock (_lock)
        {
            File.AppendAllText(_path, line + Environment.NewLine);
        }
    }
}
