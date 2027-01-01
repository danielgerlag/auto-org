using System.Security.Cryptography;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Orleans;
using AutoOrg.Verify;
using Orleans;

namespace AutoOrg.Server;

internal partial class OrleansCertificationAdapter
{
    private async Task<object> RecoveryAsync(CancellationToken ct)
    {
        const string source = """
            org Recovery version "1.0.0"
              msg Work(id: Id)
              msg Arm(id: Id)
              irreversible tool Ledger { post(step: Str) -> Str }
              actor Desk[id: Id] {
                state { hits: Int = 0 ticks: Int = 0 }
                on w: Work from Client {
                  hits = hits + 1
                  call Ledger.post("first")
                  call Ledger.post("second")
                }
                on a: Arm from Client { reminder wake after 1h }
                on reminder wake { ticks = ticks + 1 }
              }
            """;
        var ledger = new Tool("Ledger");
        await using var silo = await StartAsync(Build(source), ct, tools: [ledger]);
        var grain = silo.Grain();
        // ReceiveEnvelopeAsync would leave a background flush racing the stranded Work turn.
        await grain.CommitEnvelopeAsync(Input("Arm", "arm"));
        await grain.FlushPendingOutboxAsync();
        const string name = "aorg1:wake";
        var registered = await silo.Reminders.ReadRow(grain.GetGrainId(), name);
        // Lose the handoff between durable commit and dispatch.
        await grain.CommitEnvelopeAsync(Input("Work", "work"));
        int before = (await grain.InspectStateAsync()).PendingOutbox.Count;
        await silo.DeactivateAsync();
        int callsBeforeReactivation = ledger.Calls.Count;
        const string outbox = OrgActorGrainBase.OutboxPendingReminder;
        var pending = await silo.Reminders.ReadRow(grain.GetGrainId(), outbox);
        if (pending is not null)
        {
            await grain.AsReference<IRemindable>().ReceiveReminder(outbox,
                new Orleans.Runtime.TickStatus(DateTime.UtcNow, pending.Period, DateTime.UtcNow));
            await UntilAsync(async () => (await grain.InspectStateAsync()).PendingOutbox.Count == 0
                && await silo.Reminders.ReadRow(grain.GetGrainId(), outbox) is null, "outbox drain and reminder removal");
        }
        var outboxWake = new { registered = pending is not null, calls = ledger.Calls.Count,
            remaining = await silo.Reminders.ReadRow(grain.GetGrainId(), outbox) is not null };
        await silo.DeactivateAsync();
        await grain.AsReference<IRemindable>().ReceiveReminder(name,
            new Orleans.Runtime.TickStatus(DateTime.UtcNow, TimeSpan.FromHours(1), DateTime.UtcNow));
        await UntilAsync(async () => (await grain.InspectStateAsync()).PendingOutbox.Count == 0, "activation drain");
        var recovered = await grain.InspectStateAsync();
        var calls = ledger.Calls.ToArray();
        string outcome = await grain.ReceiveEnvelopeAsync(Input("Work", "work"));
        await grain.FlushPendingOutboxAsync();
        var state = await grain.InspectStateAsync();
        return new
        {
            outboxWake,
            duplicate = new { outcome, hits = state.FieldsJson["hits"], calls = ledger.Calls.Count - calls.Length },
            keys = calls.OrderBy(c => c.Value, StringComparer.Ordinal).Select(c => c.Key),
            recovery = new { before, callsBeforeReactivation, delivered = calls.Select(c => c.Value), pending = recovered.PendingOutbox.Count, dead = recovered.DeadOutbox.Count },
            reminder = new { registered = registered is not null, ticks = state.FieldsJson["ticks"], remaining = await silo.Reminders.ReadRow(grain.GetGrainId(), name) is not null }
        };
    }

    private async Task<object> UpgradeAsync(CancellationToken ct)
    {
        static string Source(string version, int step, string permissions) => $$"""
            org Upgrade version "{{version}}"
              msg Write(id: Id, note: Str)
              msg Seen(id: Id)
              memory Trail: log Internal
              group Clerks { Trail: {{permissions}} }
              actor Desk[id: Id] {
                memory Clerks
                state { hits: Int = 0 }
                on w: Write from Client {
                  hits = hits + {{step}}
                  append Trail(w.note)
                  emit Seen(w.id) -> External
                }
              }
            """;
        static OrleansEnvelopeDto Write(string note)
        {
            var input = Input("Write", note);
            input.PayloadJson["note"] = $"\"{note}\"";
            return input;
        }
        await using var silo = await StartAsync(Build(Source("1.0.0", 1, "append | read")), ct);
        var grain = silo.Grain();
        await grain.ReceiveEnvelopeAsync(Write("before"));
        await grain.FlushPendingOutboxAsync();
        string previous = (await grain.InspectStateAsync()).FieldsJson["hits"];
        bool migrated = await grain.MigrateStateAsync(Build(Source("2.0.0", 2, "read")).ToManifestJson());
        await silo.DeactivateAsync();
        string duplicate = await grain.ReceiveEnvelopeAsync(Write("before"));
        await grain.ReceiveEnvelopeAsync(Write("after"));
        await grain.FlushPendingOutboxAsync();
        var state = await grain.InspectStateAsync();
        return new
        {
            migration = new { migrated, previous, current = state.FieldsJson["hits"], duplicate },
            memory = new { entries = silo.Engine.Memory.PeekCanonical("Trail"), dead = state.DeadOutbox.Select(i => i.Kind),
                outputs = silo.Engine.GetExternalOutputs().Select(o => o.CorrelationId) }
        };
    }

    private async Task<object> PolicyAsync(CancellationToken ct)
    {
        const string source = """
            org Policy version "1.0.0"
              msg Work(id: Id)
              irreversible tool Ledger { post(id: Id) -> Str }
              actor Desk[id: Id] {
                state { count: Int = 0 }
                on w: Work from Client { count = 1 call Ledger.post(w.id) }
                on reminder wake { count = 2 }
              }
              verify Safety {
                bounds { Id: {"K"} max_mailboxes: 3 max_agent_steps: 0 }
                input Client: Work -> Desk
                invariant Bounded: forall d in Desk: d.count <= 2
              }
            """;
        var unsigned = Build(source);
        var storage = Storage();
        var ledger = new Tool("Ledger");
        await using (var dev = await StartAsync(unsigned, ct, tools: [ledger], storage: storage))
        {
            var stored = dev.Grain("stored");
            await stored.MigrateStateAsync(unsigned.ToManifestJson());
            await stored.CommitEnvelopeAsync(Input("Work", "stored", "stored"));
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var certificate = ProofCertifier.Certify(unsigned.Spec).Certificate ?? throw new InvalidOperationException("No proof for the repair bundle");
        var signed = ProofCertifier.Seal(unsigned.Spec, source, certificate, key);
        var trust = new ProofTrustOptions { TrustedKeys = [ProofVerificationKey.FromPem(key.ExportSubjectPublicKeyInfoPem())] };
        string Start(OrgBundle bundle, ProofTrustOptions keys)
        {
            try { Settings(bundle, Defaults, ProofPolicy.StrictFormal, keys, TimeProvider.System); return "accepted"; }
            catch (OrgBundleIntegrityException ex) { return ex.GetType().Name; }
        }
        var startup = new { unsigned = Start(unsigned, trust), untrusted = Start(signed, ProofTrustOptions.None) };
        await using var strict = await StartAsync(signed, ct, tools: [ledger], storage: storage, policy: ProofPolicy.StrictFormal, trust: trust);
        var grain = strict.Grain("stored");
        static async Task<string> ObserveAsync(Func<Task> action)
        {
            try { await action(); return "accepted"; }
            catch (Exception ex) when (ex is ActorBundleRejectedException or OrgBundleIntegrityException) { return ex.GetType().Name; }
        }
        var refused = new
        {
            migration = await ObserveAsync(() => strict.Grain().MigrateStateAsync(unsigned.ToManifestJson())),
            turn = await ObserveAsync(() => grain.ReceiveEnvelopeAsync(Input("Work", "new", "stored"))),
            flush = await ObserveAsync(() => grain.FlushPendingOutboxAsync()),
            reminder = await ObserveAsync(() => grain.TriggerReminderForTestAsync("aorg1:wake"))
        };
        await grain.TriggerReminderForTestAsync(OrgActorGrainBase.OutboxPendingReminder);
        var held = (await grain.InspectStateAsync()).PendingOutbox.Select(i => $"{i.TurnEnvelopeId}:{i.Kind}:{i.Attempts}").ToArray();
        int calls = ledger.Calls.Count;
        await grain.MigrateStateAsync(signed.ToManifestJson());
        await grain.FlushPendingOutboxAsync();
        return new { startup, refused, held = new { held, calls, released = ledger.Calls.Select(c => c.Value), pending = (await grain.InspectStateAsync()).PendingOutbox.Count } };
    }

    private async Task<object> DecisionsAsync(CancellationToken ct)
    {
        const string handler = """
            on s: Score from Client {
              let hit = call Lookup.peek(s.id)
              emit Routed(s.id, Route(s.risk)) -> External
            }
            """;
        const string source = $$"""
            org Decisions version "1.0.0"
              msg Score(id: Id, risk: Float)
              msg Routed(id: Id, route: Str)
              readonly tool Lookup { peek(id: Id) -> Str }
              decision Route(risk: Float) -> Str first { risk >= tunable(0.80, 0.50..0.90) => "Review" else => "Auto" }
              actor Desk[id: Id] { state { open: Bool = false } {{handler}} }
              reentrant actor Queue[id: Id] { state { open: Bool = false } {{handler}} }
              stateless actor Relay { {{handler}} }
            """;
        var dir = Directory.CreateTempSubdirectory("aorg-grain-profile-");
        try
        {
            var replay = Path.Combine(dir.FullName, "replay.jsonl");
            var candidate = Path.Combine(dir.FullName, "candidate.toml");
            var bindings = Path.Combine(dir.FullName, "bindings.toml");
            await File.WriteAllTextAsync(candidate, "[tunables]\n\"Route#0\" = 0.8\n", ct);
            await File.WriteAllTextAsync(bindings, "[tunables]\n\"Route#0\" = 0.6\n", ct);
            var bundle = Build(source);
            var config = OrgRuntimeConfig.FromBindingsFile(bindings, bundle.Spec) with
            {
                ShadowBinding = new ShadowBindingEntry(TunablesFile: candidate),
                TelemetryBinding = new TelemetryBindingEntry(ReplayLogPath: replay)
            };
            var lookup = new Tool("Lookup");
            await using var silo = await StartAsync(bundle, ct, config, [lookup]);
            foreach (var actor in bundle.Spec.Actors)
            {
                var input = Input("Score", actor.Name, actor.Name, actor.Name);
                input.PayloadJson["risk"] = "0.7";
                await OrleansOrgRouter.DeliverAsync(silo.Grains, actor, actor.Name, input);
                if (!actor.IsStateless) await OrleansOrgRouter.GetStatefulActor(silo.Grains, actor, actor.Name).FlushPendingOutboxAsync();
            }
            var outputs = silo.Engine.GetExternalOutputs();
            var records = File.Exists(replay)
                ? CounterfactualComparer.ParseTrace(await File.ReadAllTextAsync(replay, ct)).Records
                : null;
            return new
            {
                routes = outputs.Select(o => $"{o.CorrelationId}:{o.Payload["route"]}").ToArray(),
                shadow = new { divergences = silo.Engine.ShadowRunner?.Records.Where(r => r.Diverged).Select(r => r.EnvelopeId).ToArray(),
                    calls = lookup.Calls.Select(c => c.Value).ToArray(), outputs = outputs.Count },
                recording = records?.Select(r => $"{r.EnvelopeId}:{r.Target}:{string.Join(",", r.EffectResults ?? [])}").ToArray()
            };
        }
        finally { dir.Delete(recursive: true); }
    }
}
