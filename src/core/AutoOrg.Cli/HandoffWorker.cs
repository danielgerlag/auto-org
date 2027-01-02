using AutoOrg.Core;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using System.Text.Json;

namespace AutoOrg.Cli;

internal static class HandoffWorker
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is ["hello"])
        {
            Console.WriteLine("handoff-v1/postgres");
            return 0;
        }
        const string source = """
            org Handoff version "1.0"
              msg Pay(id: Id)
              msg Paid(id: Id)
              irreversible tool Bank { transfer(n: Int) -> Str }
              actor Desk[id: Id] {
                state { count: Int = 0 }
                on p: Pay from Client {
                  count = count + 1
                  call Bank.transfer(1)
                  call Bank.transfer(2)
                  emit Paid(p.id) -> External
                }
              }
            """;
        var bundle = OrgBundle.Build(AorgParser.Parse(source), source);
        if (args[0] == "bundle")
        {
            File.WriteAllText("desk.json", bundle.ToManifestJson());
            return 0;
        }
        var connection = Environment.GetEnvironmentVariable("AUTOORG_PERSISTENCE_POSTGRES")!;
        await using (var pg = new Npgsql.NpgsqlConnection(connection))
        {
            await pg.OpenAsync();
            await using var cmd = new Npgsql.NpgsqlCommand("select current_schema()", pg);
            if (await cmd.ExecuteScalarAsync() is not string schema || schema != Environment.GetEnvironmentVariable("AORG_HANDOFF_SCHEMA"))
                throw new InvalidOperationException("Expected the disposable handoff schema.");
        }
        var store = new PostgresActorStateStore(connection);
        var key = args[1];
        await using var engine = new OrgFabricEngine(bundle, ProofPolicy.UnsafeUnverified,
            new(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>()),
            [new Bank()], new AutoRespondRoleTaskHandler(), actorStateStore: store)
            { OutboxLeaseDuration = TimeSpan.FromSeconds(3) };
        File.WriteAllText("lease-" + args[0], engine.OutboxLeaseOwner);
        if (args[0] == "recover")
        {
            await engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.Zero);
        }
        else
        {
            try
            {
                await engine.SubmitExternalAsync(key, "Client", "Desk", "Pay", new() { ["id"] = key }, "input-" + key,
                    receiverCommitOnly: args[0] == "commit");
            }
            catch (Exception) when (args[0] == "partial" && File.Exists("failed")) { }
            if (args[0] != "duplicate")
            {
                File.WriteAllText("barrier", args[0]);
                await Task.Delay(Timeout.Infinite);
            }
        }
        return 0;
    }

    // The supervisor owns the idempotent receiver. It can withhold a response
    // after recording an application, then kill this process before checkpoint.
    sealed class Bank : IOrgToolAdapter
    {
        public string ToolName => "Bank";
        public async Task<object?> InvokeAsync(string op, OrgCallContext context, IReadOnlyDictionary<string, object?> args,
            CancellationToken ct = default)
        {
            File.AppendAllText("requests.jsonl", JsonSerializer.Serialize(new
                { n = args["n"], key = context.IdempotencyKey, pid = Environment.ProcessId }) + "\n");
            return await Console.In.ReadLineAsync(ct) switch
            {
                "ok" => "ok",
                "fail" => throw new TimeoutException("Lost response"),
                _ => throw new IOException("Receiver closed")
            };
        }
    }
}
