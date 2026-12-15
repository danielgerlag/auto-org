#:project ../src/core/AutoOrg.Runtime/AutoOrg.Runtime.csproj
#:project ../src/maf/AutoOrg.Runtime.Maf/AutoOrg.Runtime.Maf.csproj
#:project ../src/maf/AutoOrg.Persistence.Postgres/AutoOrg.Persistence.Postgres.csproj

using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

// .NET side of scripts/verify_inbox_interop.py: `admit` seeds the shared Postgres inbox for Python to dispatch;
// `dispatch` drains what Python admitted. Both runtimes use one bundle, one scope, and one receipt secret.
AppContext.SetSwitch("System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault", true);
if (args.Length != 2 || args[0] is not ("admit" or "dispatch"))
    throw new ArgumentException("Expected: admit|dispatch <directory>");
var phase = args[0];
var directory = args[1];
var connection = Environment.GetEnvironmentVariable("AUTOORG_PERSISTENCE_POSTGRES")
    ?? throw new InvalidOperationException("AUTOORG_PERSISTENCE_POSTGRES is required.");
const string source = """
    org InboxInteropOrg version "1.0.0" {
      msg Ping(id: Id, n: Int)
      msg Pong(id: Id, hits: Int)
      actor Counter keyed_by(id: Id) {
        state { hits: Int = 0 }
        on p: Ping from Client {
          hits = hits + 1
          emit Pong(p.id, hits) -> External
        }
      }
    }
    """;

var bundle = OrgBundle.Build(AorgParser.Parse(source), source, new ProofAttestation("dev_bfs", true, 1, 1, [], "interop"));
var bindings = Path.Combine(directory, "aorg.toml");
if (phase == "admit")
{
    File.WriteAllText(Path.Combine(directory, "bundle.json"), bundle.ToManifestJson());
    File.WriteAllText(bindings, "[ingress]\ninbox = \"on\"\n");
}
var config = OrgRuntimeConfig.FromBindingsFile(bindings, bundle.Spec);
await using var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, config, [], new AutoApproveHumanHandler());
using var store = new PostgresInboxStore(connection);
await using var inbox = new IngressInbox(engine, store, config.IngressBinding, podId: "dotnet-pod");

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static string Hits(IReadOnlyList<InboxOutput> outputs) => string.Join(",", outputs.Select(o => o.Payload["hits"]));

async Task<string> Admit(string id, string key)
{
    var env = new OrgEnvelope(id, $"c-{id}", "Client", "Counter", "Ping", new Dictionary<string, object?> { ["id"] = key, ["n"] = 1 });
    var admitted = await inbox.AdmitAsync(new IngressSubmission(env, InboxEntryCodec.Sha256Hex($"body-{id}"), "dotnet-pod"));
    return admitted.ReceiptId;
}

var receiptsFile = Path.Combine(directory, "receipts.json");
if (phase == "admit")
{
    var receipts = new JsonObject();
    foreach (var (id, key) in new[] { ("D-1", "K"), ("D-2", "K"), ("D-3", "L") })
        receipts[id] = await Admit(id, key);
    Require((await store.LanePositionAsync(inbox.Scope, "D-2")) == 1, "D-2 should wait behind D-1");
    File.WriteAllText(receiptsFile, receipts.ToJsonString());
    Console.WriteLine($".NET inbox interop admit: {receipts.Count} entries queued for Python.");
    return;
}

var python = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "python-receipts.json")))!.AsObject();
foreach (var (id, receipt) in python)
{
    var entry = await inbox.FindByReceiptAsync(receipt!.GetValue<string>());
    Require(entry?.EnvelopeId == id && entry.Status == InboxStatus.Queued, $"Python receipt for {id} did not resolve to a queued entry");
}
Require(await Admit("P-1", "M") == python["P-1"]!.GetValue<string>(), "Receipt ids differ between runtimes");
inbox.Start();
var hits = new List<string>();
foreach (var id in new[] { "P-1", "P-2", "P-3" })
{
    var done = await inbox.WaitForTerminalAsync(id, TimeSpan.FromSeconds(30));
    Require(done is { Status: InboxStatus.Completed, Outcome: InboxOutcome.Committed, OutputsComplete: true },
        $"{id} ended {done?.Status}/{done?.Outcome}");
    hits.Add(Hits(await inbox.OutputsForAsync(done!)));
}
Require(string.Join(";", hits) == "1;2;1", $"Python-admitted lanes did not drain FIFO exactly once: {string.Join(";", hits)}");
var stale = await store.GetAsync(inbox.Scope, "D-2");
Require(stale is { Status: InboxStatus.Completed, ExecutedPod: "python-pod" }, $"D-2 written by Python reads back as {stale?.Status}/{stale?.ExecutedPod}");
Console.WriteLine(".NET inbox interop dispatch: drained 3 Python-admitted entries in FIFO order.");
