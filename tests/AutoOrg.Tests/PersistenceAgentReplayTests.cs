using AutoOrg.Core;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Npgsql;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>A redelivered message gets what the agent already emitted for it, also from a new process on a real database.</summary>
public sealed class PersistenceAgentReplayTests
{
    private const string Source = """
        org AgentReplay version "1.0.0"
          msg Ask(id: Id, body: Str)
          msg Question(id: Id, body: Str)
          msg Answer(id: Id, text: Str)
          role Lead sla 1h timeout expire
          actor Desk[id: Id] {
            state { asked: Int = 0 }
            on a: Ask from Client { asked = asked + 1 emit Question(a.id, a.body) -> Helper }
          }
          actor Inbox[id: Id] {
            state { answers: Int = 0 text: Str = "" }
            on a: Answer from Helper { answers = answers + 1 text = a.text }
          }
          agent Helper[id] {
            model "m" turns 3
            receives Question
            emits Answer -> Inbox
            escalates Lead
            "Answer."
          }
        """;

    private static readonly OrgBundle Bundle = OrgBundle.Build(AorgParser.Parse(Source), Source);

    [PersistenceProviderFact]
    public async Task PostgresRedeliverySendsTheSavedMessagesFromANewProcess()
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("AUTOORG_PERSISTENCE_POSTGRES")
            ?? throw new InvalidOperationException("Required provider configuration AUTOORG_PERSISTENCE_POSTGRES is unavailable."));
        await using var admin = new NpgsqlConnection(settings.ConnectionString);
        await admin.OpenAsync();
        // A schema of its own, so that other contracts' rows can't be recovered here.
        var schema = "replay_" + Guid.NewGuid().ToString("N");
        await ExecuteAsync(admin, $"CREATE SCHEMA {schema}");
        settings.SearchPath = schema;
        try
        {
            var model = new Model();
            var delivered = new List<string>();
            await using (var first = Engine(settings.ConnectionString, model, delivered))
            {
                await Assert.ThrowsAsync<IOException>(() => first.SubmitExternalAsync("run", "Client", "Desk", "Ask",
                    new Dictionary<string, object?> { ["id"] = "A", ["body"] = "help" }, "ask-1"));
                Assert.Single(await PendingAsync(first));
            }

            await using var restarted = Engine(settings.ConnectionString, model, delivered);
            await restarted.RecoverPendingOutboxesAsync();

            Assert.Equal(1, model.Runs);
            Assert.Equal(2, delivered.Count);
            var answer = Assert.Single(delivered.Distinct());
            var inbox = (await restarted.ActorStore.LoadOneAsync("Inbox", "A", Bundle.Spec.Actors.Single(a => a.Name == "Inbox")))!.State;
            Assert.Equal((1, "answer 1"), (inbox.Fields["answers"], inbox.Fields["text"]));
            Assert.Equal(answer, Assert.Single(inbox.ProcessedEnvelopeIds));
            Assert.Single(restarted.FlightLog, e => e.EventKind == "AGENT_DUPLICATE_IGNORED");
            Assert.Empty(await PendingAsync(restarted));
        }
        finally { await ExecuteAsync(admin, $"DROP SCHEMA {schema} CASCADE"); }
    }

    /// <summary>Records the envelope id of each attempt to deliver an answer in <paramref name="delivered"/>. The first one fails.</summary>
    private static OrgFabricEngine Engine(string connection, Model model, List<string> delivered)
    {
        var config = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding> { ["m"] = new("stub", "chat_completions") }, new Dictionary<string, DecisionTierBinding>());
        var engine = new OrgFabricEngine(Bundle, ProofPolicy.UnsafeUnverified, config, [], new AutoRespondRoleTaskHandler(),
            actorStateStore: new PostgresActorStateStore(connection), threadStore: new PostgresAgentThreadStore(connection)) { OutboxRetry = OutboxRetryTests.WithoutWaiting(maxAttempts: 8) };
        engine.RegisterExternalAgent("Helper", shell => new ChatClientAgent(model.For(shell), name: shell.AgentName));
        engine.ClusterActorForwarder = (request, _) =>
        {
            if (request.ActorName != "Inbox") return Task.FromResult<ActorForwardResult?>(null);
            delivered.Add(request.Envelope.EnvelopeId);
            return delivered.Count == 1 ? throw new IOException("receiver down") : Task.FromResult<ActorForwardResult?>(null);
        };
        return engine;
    }

    private static async Task<List<ActorDeliveryBatch>> PendingAsync(OrgFabricEngine engine)
        => (await engine.ActorStore.LoadAllAsync(Bundle.Spec.Actors.ToDictionary(a => a.Name))).SelectMany(e => e.PendingBatches).ToList();

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Emits one answer per run, and counts the runs of every engine that uses it.</summary>
    private sealed class Model
    {
        public int Runs { get; private set; }

        public IChatClient For(AgentCapabilityShell shell) => new Client(this, shell);

        private sealed class Client(Model model, AgentCapabilityShell shell) : IChatClient
        {
            public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            {
                model.Runs++;
                await shell.BoundTools.OfType<AIFunction>().Single(t => t.Name == "emit_Answer_to_Inbox").InvokeAsync(
                    new AIFunctionArguments(new Dictionary<string, object?> { ["id"] = "A", ["text"] = $"answer {model.Runs}" }), cancellationToken);
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"));
            }
            public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();
            public object? GetService(Type serviceType, object? serviceKey = null) => null;
            public void Dispose() { }
        }
    }
}
