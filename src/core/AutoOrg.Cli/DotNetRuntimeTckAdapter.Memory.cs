using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AutoOrg.Cli;

public partial class DotNetRuntimeTckAdapter
{
    protected virtual OrgFabricEngine CreateMemoryEngine(OrgBundle bundle, OrgRuntimeConfig config, IOrgModelDriver model)
        => new(bundle, ProofPolicy.DevBfs, config, [], new AutoRespondRoleTaskHandler(), modelDrivers: [model]);

    private static string ObserveAccess(Action attempt)
    {
        try { attempt(); return "allowed"; }
        catch (MemoryAccessDeniedException) { return "MEMORY_ACCESS_DENIED"; }
    }

    private static JsonNode Playbook(ScopedMemoryBroker memory) => JsonSerializer.SerializeToNode(new
    {
        canonical = memory.PeekCanonical("SharedPlaybook"),
        staged = memory.PeekStaged("SharedPlaybook").Select(s => new { proposedBy = s.ProposedBy, entry = s.Entry })
    })!;

    private async Task<TckResponse> HandleMemoryTestAsync(JsonObject p, CancellationToken ct)
    {
        var bundle = OrgBundle.FromManifestJson(p["bundle"]!.ToJsonString(), ProofPolicy.DevBfs);
        var config = OrgRuntimeConfig.FromBindingsFile(p["bindingsPath"]!.GetValue<string>(), bundle.Spec);
        var model = new MemoryDriver();
        var evidence = new JsonObject();
        Task Submit(OrgFabricEngine engine, string target, string note) => engine.SubmitExternalAsync(
            $"{target}-{note}", "Client", target, "RecordNote", new() { ["id"] = target, ["note"] = note }, $"{target}-{note}", ct);

        await using (var first = CreateMemoryEngine(bundle, config, model))
        {
            var memory = first.Memory;
            memory.SeedKeyValue("SharedPlaybook", "seed", "canon-1");
            await Submit(first, "WorkerAgent", "write");
            evidence["proposed"] = Playbook(memory);
            await Submit(first, "OtherAgent", "write");
            await Submit(first, "WorkerAgent", "read");
            await Submit(first, "OtherAgent", "read");
            evidence["workerPrompt"] = model.Prompts["WorkerAgent"];
            evidence["otherPrompt"] = model.Prompts["OtherAgent"];
            evidence["otherTools"] = JsonSerializer.SerializeToNode(model.OtherTools);
            evidence["crossRead"] = ObserveAccess(() => memory.ReadPrivate("OtherAgent", "WorkerAgent", "scratch"));
            evidence["crossWrite"] = ObserveAccess(() => memory.WritePrivate("OtherAgent", "WorkerAgent", "scratch", "k", "evil"));
            evidence["workerPrivate"] = JsonSerializer.SerializeToNode(memory.ReadPrivate("WorkerAgent", "WorkerAgent", "scratch"));
            evidence["otherPrivate"] = JsonSerializer.SerializeToNode(memory.ReadPrivate("OtherAgent", "OtherAgent", "scratch"));
            var reader = bundle.Spec.Agents.Single(a => a.Name == "OtherAgent");
            evidence["sharedWrite"] = ObserveAccess(() => memory.WriteCanonical(reader.Name, reader.MemoryGroups, "SharedPlaybook", "seed", "evil"));
        }

        await using var second = CreateMemoryEngine(bundle, config, new MemoryDriver());
        evidence["reopened"] = Playbook(second.Memory);
        await Submit(second, "Editor", "prop-b");
        evidence["curated"] = Playbook(second.Memory);
        evidence["audit"] = JsonSerializer.SerializeToNode(second.Memory.PeekCanonical("AuditTrail"));
        try
        {
            await Submit(second, "Reader", "evil");
            evidence["deniedAppend"] = "delivered";
        }
        catch (MemoryAccessDeniedException) { evidence["deniedAppend"] = "MEMORY_ACCESS_DENIED"; }
        evidence["auditAfter"] = JsonSerializer.SerializeToNode(second.Memory.PeekCanonical("AuditTrail"));
        return new TckResponse(true, evidence);
    }

    private sealed class MemoryDriver : IOrgModelDriver
    {
        public Dictionary<string, string> Prompts { get; } = [];
        public string[] OtherTools { get; private set; } = [];
        public string Name => "scripted";
        public void Validate(OrgRuntimeConfig config) { }
        public IChatClient? TryCreateChatClient(ModelTierBinding tier) => null;
        public bool HandlesJudge(DecisionTierBinding tier) => false;
        public Task<JudgeExecutionResult> EvaluateJudgeAsync(JudgeDecl judge, IReadOnlyList<object?> evidence, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Func<string, string, float[]?>? TryCreateEmbedder() => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<PreparedModelAgent> PrepareAgentAsync(ModelAgentRequest request)
        {
            var name = request.Agent.Name;
            bool write = !Prompts.ContainsKey(name);
            Prompts[name] = request.Instructions;
            if (name == "OtherAgent") OtherTools = request.Tools.Select(t => t.Name).ToArray();
            var client = new MemoryClient(name, write);
            var agent = new ChatClientAgent(request.Wrap(client), instructions: request.Instructions, name: name, tools: request.Tools);
            return Task.FromResult(new PreparedModelAgent { Agent = agent, RunToken = request.CancellationToken });
        }
    }

    private sealed class MemoryClient(string name, bool write) : IChatClient
    {
        private int _step;
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            FunctionCallContent? call = (write, name, ++_step) switch
            {
                (true, _, 1) => new("private", "private_write_scratch", new Dictionary<string, object?>
                    { ["key"] = "k", ["value"] = name == "WorkerAgent" ? "worker-secret" : "other-secret" }),
                (true, "WorkerAgent", 2 or 3) => new($"proposal-{_step}", "propose_memory_SharedPlaybook",
                    new Dictionary<string, object?> { ["lesson"] = _step == 2 ? "prop-a" : "prop-b" }),
                _ => null
            };
            return Task.FromResult(new ChatResponse(call is null
                ? new ChatMessage(ChatRole.Assistant, "done") : new ChatMessage(ChatRole.Assistant, [call])));
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
