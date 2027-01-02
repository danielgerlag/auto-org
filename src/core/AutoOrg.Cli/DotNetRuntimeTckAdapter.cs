using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.CompilerServices;
using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;
using AutoOrg.Visualizer;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

[assembly: InternalsVisibleTo("AutoOrg.Tests")]

namespace AutoOrg.Cli;

/// <summary>
/// Built-in .NET 10 (`AutoOrg.Core` + `AutoOrg.Runtime` + `AutoOrg.Runtime.Foundry`) reference adapter
/// for `aorg certify --builtin dotnet`.
/// </summary>
public partial class DotNetRuntimeTckAdapter : IRuntimeTckAdapter
{
    internal sealed class PausableTimeProvider : TimeProvider
    {
        private readonly object _lock = new();
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        private long? _startedAt;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
                return _startedAt is { } start ? _now + TimeProvider.System.GetElapsedTime(start) : _now;
        }

        public void Resume()
        {
            lock (_lock)
                _startedAt ??= TimeProvider.System.GetTimestamp();
        }

        public void Pause()
        {
            lock (_lock)
            {
                if (_startedAt is not { } start) return;
                _now += TimeProvider.System.GetElapsedTime(start);
                _startedAt = null;
            }
        }
    }

    public async Task<TckResponse> InvokeAsync(string op, JsonObject p, CancellationToken ct = default)
    {
        try
        {
            return op switch
            {
                "hello" => new TckResponse(true, new JsonObject
                {
                    ["runtime"] = "dotnet-maf-runtime/10.0",
                    ["protocolVersion"] = RuntimeCertificationHarness.ProtocolVersion,
                    ["runtimeVersion"] = Environment.Version.ToString(),
                    ["scenarioStorage"] = "memory",
                    ["capabilities"] = new JsonArray("bundle", "kernel", "hot_swap", "crash_recovery", "memory", "bindings", "crypto", "shadow", "topology", "budget", "migration", "actor_features", "ingress_inbox", "internal_delivery", "sandboxes", "runtime_events", "run_scenario", "run_model", "handoff_postgres")
                }),
                "run_recovery" => await RecoveryAsync(p, ct),
                "verify_bundle" => HandleVerifyBundle(p),
                "step_turn" => HandleStepTurn(p),
                "hot_swap" => await HandleHotSwapAsync(p, ct).ConfigureAwait(false),
                "recover_outbox" => await HandleRecoverOutboxAsync(p, ct).ConfigureAwait(false),
                "memory_test" => await HandleMemoryTestAsync(p, ct).ConfigureAwait(false),
                "validate_bindings" => HandleValidateBindings(p),
                "verify_crypto" => HandleVerifyCrypto(p),
                "shadow_turn" => await HandleShadowTurnAsync(p, ct).ConfigureAwait(false),
                "build_topology" => HandleBuildTopology(p),
                "budget_test" => await HandleRuntimeEventsTestAsync(p, ct, includeBudgets: true).ConfigureAwait(false),
                "migrate_test" => await HandleMigrateTestAsync(p, ct).ConfigureAwait(false),
                "memory_upgrade_test" => await HandleMemoryUpgradeTestAsync(p, ct).ConfigureAwait(false),
                "actor_features_test" => await HandleActorFeaturesTestAsync(p, ct).ConfigureAwait(false),
                "ingress_lane" => HandleIngressLane(p),
                "inbox_codec" => new TckResponse(true, new JsonObject { ["serialized"] = InboxEntryCodec.Serialize(InboxEntryCodec.Parse(p["entry"]!.ToJsonString())) }),
                "inbox_receipt_id" => HandleInboxReceiptId(p),
                "inbox_admit" => await HandleInboxAdmitAsync(p, ct).ConfigureAwait(false),
                "inbox_drain_step" => await HandleInboxDrainStepAsync(p, ct).ConfigureAwait(false),
                "inbox_status" => await HandleInboxStatusAsync(p, ct).ConfigureAwait(false),
                "internal_delivery_test" => await HandleInternalDeliveryTestAsync(p, ct).ConfigureAwait(false),
                "runtime_events_test" => await HandleRuntimeEventsTestAsync(p, ct).ConfigureAwait(false),
                "run_model" => await RunModelAsync(p, ct).ConfigureAwait(false),
                "run_scenario" => await new Scenario(p).RunAsync(ct).ConfigureAwait(false),
                "workspace_lock_test" => await HandleWorkspaceLockTestAsync(p, ct).ConfigureAwait(false),
                "workspace_binding_test" => await HandleWorkspaceBindingTestAsync(p).ConfigureAwait(false),
                "sandbox_acquire" => await HandleSandboxAcquireAsync(p, ct).ConfigureAwait(false),
                "sandbox_op" => await HandleSandboxOpAsync(p, ct).ConfigureAwait(false),
                "sandbox_snapshot" => await HandleSandboxSnapshotAsync(p, ct).ConfigureAwait(false),
                "sandbox_proxy_check" => await HandleSandboxProxyCheckAsync(p, ct).ConfigureAwait(false),
                "sandbox_destroy" => await HandleSandboxDestroyAsync(p, ct).ConfigureAwait(false),
                _ => new TckResponse(false, null, "UNSUPPORTED_OP", $"Unsupported TCK op '{op}'")
            };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new TckResponse(false, null, ErrorCode(op, ex), ex.Message);
        }
    }

    // These validators expose text, not reason enums. Unknown diagnostics must fail closed.
    private static string ErrorCode(string op, Exception ex)
    {
        var message = ex.Message;
        if (op == "verify_bundle" && ex is OrgBundleIntegrityException)
        {
            if (message.StartsWith("OrgBundle contract_sha256 mismatch", StringComparison.Ordinal)) return "CONTRACT_HASH_MISMATCH";
            if (message.StartsWith("OrgBundle law_sha256 mismatch", StringComparison.Ordinal)) return "INVALID_LAW_HASH";
            if (message.Contains("signature: attestation carries no signed certificate envelope")) return "SIGNATURE_REQUIRED";
            if (message.Contains("signature: no DSSE signature verifies against a trusted proof key")) return "UNTRUSTED_SIGNATURE";
            if (message.Contains("ir_sha256 mismatch")) return "CERTIFICATE_IR_MISMATCH";
            if (message.Contains("vacuous proof:")) return "VACUOUS_PROOF";
            if (message.Contains("decision table(s) lack a universal proof (skipped)")) return "SKIPPED_DECISIONS";
        }
        if (op == "hot_swap" && ex is OrgBundleIntegrityException && message.StartsWith("Hot-swap rejected: contract_sha256 changed", StringComparison.Ordinal))
            return "CONTRACT_CHANGED";
        if (op == "inbox_codec" && ex is InvalidDataException && message.StartsWith("Unsupported inbox entry schema", StringComparison.Ordinal))
            return "UNKNOWN_INBOX_SCHEMA";
        if (op == "validate_bindings" && ex is OrgBindingsValidationException)
        {
            if (message.Contains("violates proven bounds")) return "TUNABLE_RANGE";
            if (message.Contains("[shadow].sample_rate must")) return "SHADOW_SAMPLE_RATE";
            if (message.Contains("[threads].ttl_hours must")) return "THREAD_TTL";
            if (message.Contains(".sandbox_profile ") && message.Contains("is not defined under")) return "UNKNOWN_SANDBOX_PROFILE";
            if (message.Contains("].egress must")) return "SANDBOX_EGRESS";
            if (message.Contains("Unknown key ") && message.Contains(" in [delivery].")) return "UNKNOWN_DELIVERY_KEY";
            if (message.Contains("[delivery].receiver_wait_ms must")) return "DELIVERY_RECEIVER_WAIT";
            if (message.Contains("[delivery].failure_backoff_sec must")) return "DELIVERY_BACKOFF";
            if (message.Contains("[delivery].failure_window_hours must")) return "DELIVERY_WINDOW";
            if (message.Contains("[delivery].failure_max_attempts must")) return "DELIVERY_ATTEMPTS";
        }
        return "ADAPTER_ERROR";
    }

    // Durable-inbox TCK sessions (Suite 12): each owns an engine and an in-memory inbox.
    private readonly Dictionary<string, (OrgFabricEngine Engine, IngressInbox Inbox)> _inboxSessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (AgentSandboxManager Manager, OrgBindingsConfig Config)> _sandboxManagers = new(StringComparer.Ordinal);

    public async ValueTask DisposeAsync()
    {
        foreach (var (engine, inbox) in _inboxSessions.Values)
        {
            await inbox.DisposeAsync().ConfigureAwait(false);
            await engine.DisposeAsync().ConfigureAwait(false);
        }
        _inboxSessions.Clear();
        foreach (var (mgr, _) in _sandboxManagers.Values)
            await mgr.DisposeAsync().ConfigureAwait(false);
        _sandboxManagers.Clear();
    }

    private (AgentSandboxManager Manager, OrgBindingsConfig Config) GetOrCreateSandboxManager(string bindingsPath, string? hostNode = null)
    {
        var full = Path.GetFullPath(bindingsPath);
        if (_sandboxManagers.TryGetValue(full, out var existing))
            return existing;
        var parsed = OrgBindingsLoader.LoadFile(full);
        var baseDir = Path.GetDirectoryName(full);
        var threads = AgentThreadStoreFactory.Create(parsed.Threads, baseDir);
        var files = FileStoreFactory.Create(parsed.Files, baseDir);
        var mgr = AgentSandboxManager.TryCreate(parsed.Sandboxes, baseDir, threads, files, hostNode)
            ?? throw new InvalidOperationException("Bindings file has no [sandboxes] section.");
        _sandboxManagers[full] = (mgr, parsed);
        return (mgr, parsed);
    }

    private async Task<TckResponse> HandleSandboxAcquireAsync(JsonObject p, CancellationToken ct)
    {
        var bindingsPath = p["bindingsPath"]!.GetValue<string>();
        var agentName = p["agentName"]!.GetValue<string>();
        var threadKey = p["threadKey"]!.GetValue<string>();
        var hostNode = p["hostNode"]?.GetValue<string>();
        var (mgr, parsed) = GetOrCreateSandboxManager(bindingsPath, hostNode);
        var profileName = parsed.AgentSandboxBindings[agentName].SandboxProfile!;
        var profile = mgr.TryGetProfile(profileName)!;
        var acq = await mgr.AcquireAsync(agentName, threadKey, profile, ct).ConfigureAwait(false);
        return new TckResponse(true, new JsonObject
        {
            ["sandboxId"] = acq.Lease.SandboxId,
            ["created"] = acq.Created,
            ["hydrated"] = acq.Hydrated,
            ["migrationCount"] = acq.Lease.MigrationCount
        });
    }

    private async Task<TckResponse> HandleSandboxOpAsync(JsonObject p, CancellationToken ct)
    {
        var bindingsPath = p["bindingsPath"]!.GetValue<string>();
        var agentName = p["agentName"]!.GetValue<string>();
        var threadKey = p["threadKey"]!.GetValue<string>();
        var action = p["action"]!.GetValue<string>();
        var (mgr, parsed) = GetOrCreateSandboxManager(bindingsPath);
        var profileName = parsed.AgentSandboxBindings[agentName].SandboxProfile!;
        var profile = mgr.TryGetProfile(profileName)!;
        var acq = await mgr.AcquireAsync(agentName, threadKey, profile, ct).ConfigureAwait(false);
        try
        {
            switch (action)
            {
                case "write":
                    await acq.Sandbox.WriteFileTextAsync(p["path"]!.GetValue<string>(), p["content"]!.GetValue<string>(), ct).ConfigureAwait(false);
                    return new TckResponse(true, new JsonObject { ["ok"] = true });
                case "read":
                    var text = await acq.Sandbox.ReadFileTextAsync(p["path"]!.GetValue<string>(), ct: ct).ConfigureAwait(false);
                    return new TckResponse(true, new JsonObject { ["ok"] = true, ["content"] = text });
                case "list":
                    var entries = await acq.Sandbox.ListFilesAsync(p["path"]?.GetValue<string>() ?? ".", ct).ConfigureAwait(false);
                    return new TckResponse(true, new JsonObject { ["ok"] = true, ["count"] = entries.Count });
                case "exec":
                    var res = await acq.Sandbox.ExecAsync(new SandboxExecRequest(p["cmd"]!.GetValue<string>()), ct).ConfigureAwait(false);
                    return new TckResponse(true, new JsonObject { ["ok"] = true, ["exitCode"] = res.ExitCode, ["stdout"] = res.Stdout, ["stderr"] = res.Stderr });
                default:
                    return new TckResponse(false, null, "UNSUPPORTED_ACTION", $"Unknown sandbox action '{action}'.");
            }
        }
        catch (SandboxException ex)
        {
            return new TckResponse(true, new JsonObject { ["ok"] = false, ["errorCode"] = JsonNamingPolicy.SnakeCaseUpper.ConvertName(ex.Code.ToString()), ["message"] = ex.Message });
        }
    }

    private async Task<TckResponse> HandleSandboxSnapshotAsync(JsonObject p, CancellationToken ct)
    {
        var (mgr, _) = GetOrCreateSandboxManager(p["bindingsPath"]!.GetValue<string>());
        var lease = await mgr.SnapshotAsync(p["agentName"]!.GetValue<string>(), p["threadKey"]!.GetValue<string>(), ct).ConfigureAwait(false);
        return new TckResponse(true, new JsonObject
        {
            ["snapshotId"] = lease?.SnapshotId ?? "",
            ["archiveFileId"] = lease?.WorkspaceArchiveFileId ?? ""
        });
    }

    private async Task<TckResponse> HandleSandboxProxyCheckAsync(JsonObject p, CancellationToken ct)
    {
        var bindingsPath = p["bindingsPath"]!.GetValue<string>();
        var agentName = p["agentName"]!.GetValue<string>();
        var threadKey = p["threadKey"]!.GetValue<string>();
        var targetUrl = p["targetUrl"]!.GetValue<string>();
        var secretEnvName = p["secretEnvName"]!.GetValue<string>();
        var secretValue = p["secretValue"]!.GetValue<string>();

        var prevSecret = Environment.GetEnvironmentVariable(secretEnvName);
        Environment.SetEnvironmentVariable(secretEnvName, secretValue);
        try
        {
            var (mgr, parsed) = GetOrCreateSandboxManager(bindingsPath);
            var profileName = parsed.AgentSandboxBindings[agentName].SandboxProfile!;
            var profile = mgr.TryGetProfile(profileName)!;
            var acq = await mgr.AcquireAsync(agentName, threadKey, profile, ct).ConfigureAwait(false);

            // Confirm host secret is scrubbed from sandbox process env.
            var checkCmd = OperatingSystem.IsWindows() ? $"if defined {secretEnvName} (exit /b 1) else (exit /b 0)" : $"test -z \"${{{secretEnvName}:-}}\"";
            var envRes = await acq.Sandbox.ExecAsync(new SandboxExecRequest(checkCmd), ct).ConfigureAwait(false);

            // Send HTTP request through the host-side EgressProxy using the sandbox's HTTP_PROXY URL.
            var proxy = mgr.EgressProxy ?? throw new InvalidOperationException("EgressProxy not initialized.");
            var leaseTok = proxy.RegisterLease(agentName, threadKey, profile);
            try
            {
                var webProxy = new System.Net.WebProxy($"http://127.0.0.1:{proxy.Port}")
                {
                    Credentials = new System.Net.NetworkCredential("aorg", leaseTok)
                };
                using var handler = new SocketsHttpHandler { Proxy = webProxy, UseProxy = true, PreAuthenticate = true };
                using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
                using var resp = await http.GetAsync(targetUrl, ct).ConfigureAwait(false);
                return new TckResponse(true, new JsonObject
                {
                    ["statusCode"] = (int)resp.StatusCode,
                    ["envExitCode"] = envRes.ExitCode
                });
            }
            finally
            {
                proxy.RevokeLease(leaseTok);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretEnvName, prevSecret);
        }
    }

    private async Task<TckResponse> HandleSandboxDestroyAsync(JsonObject p, CancellationToken ct)
    {
        var (mgr, _) = GetOrCreateSandboxManager(p["bindingsPath"]!.GetValue<string>());
        var purge = p["purge"]?.GetValue<bool>() ?? false;
        var destroyed = await mgr.DestroyAsync(p["agentName"]!.GetValue<string>(), p["threadKey"]!.GetValue<string>(), purge, ct).ConfigureAwait(false);
        return new TckResponse(true, new JsonObject { ["destroyed"] = destroyed });
    }

    private static Dictionary<string, object?> UnwrapPayload(JsonNode? node)
    {
        using var doc = JsonDocument.Parse(node?.ToJsonString() ?? "{}");
        return doc.RootElement.EnumerateObject().ToDictionary(x => x.Name, x => InboxEntryCodec.UnwrapValue(x.Value), StringComparer.Ordinal);
    }

    private static TckResponse HandleIngressLane(JsonObject p)
    {
        var bundle = OrgBundle.FromManifestJson(p["bundle"]!.ToJsonString(), ProofPolicy.UnsafeUnverified);
        try
        {
            return new TckResponse(true, new JsonObject
            {
                ["lane"] = IngressLane.For(bundle.Spec, p["target"]!.GetValue<string>(), UnwrapPayload(p["payload"]),
                    p["envelopeId"]!.GetValue<string>(), p["correlationId"]!.GetValue<string>())
            });
        }
        catch (ArgumentException ex) when (ex.ParamName == "target")
        {
            return new TckResponse(false, null, "UNKNOWN_TARGET", ex.Message);
        }
    }

    private static TckResponse HandleInboxReceiptId(JsonObject p)
    {
        var secret = Convert.FromBase64String(p["secretBase64"]!.GetValue<string>());
        var mac = System.Security.Cryptography.HMACSHA256.HashData(secret, System.Text.Encoding.UTF8.GetBytes(
            IngressLane.EncodeLengthPrefixed(IngressInbox.ReceiptDomain, p["scope"]!.GetValue<string>(), p["envelopeId"]!.GetValue<string>())));
        var receiptId = IngressInbox.ReceiptPrefix + Convert.ToHexString(mac.AsSpan(0, 16)).ToLowerInvariant();
        return new TckResponse(true, new JsonObject { ["receiptId"] = receiptId, ["receiptIdSha256"] = IngressInbox.HashReceipt(receiptId) });
    }

    private IngressInbox InboxSession(JsonObject p)
    {
        var session = p["session"]!.GetValue<string>();
        if (_inboxSessions.TryGetValue(session, out var existing)) return existing.Inbox;
        var bundle = OrgBundle.FromManifestJson(p["bundle"]!.ToJsonString(), ProofPolicy.DevBfs);
        var cfg = OrgRuntimeConfig.FromBindingsFile(p["bindingsPath"]!.GetValue<string>(), bundle.Spec);
        var engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [], new AutoRespondRoleTaskHandler());
        var inbox = new IngressInbox(engine, new InMemoryInboxStore(), cfg.IngressBinding, podId: "tck");
        _inboxSessions[session] = (engine, inbox);
        return inbox;
    }

    private async Task<TckResponse> HandleInboxAdmitAsync(JsonObject p, CancellationToken ct)
    {
        var inbox = InboxSession(p);
        var e = p["envelope"]!.AsObject();
        var env = new OrgEnvelope(e["envelopeId"]!.GetValue<string>(), e["correlationId"]!.GetValue<string>(), e["sender"]!.GetValue<string>(),
            e["target"]!.GetValue<string>(), e["msgType"]!.GetValue<string>(), UnwrapPayload(e["payload"]));
        try
        {
            var admitted = await inbox.AdmitAsync(new IngressSubmission(env, p["bodySha256"]!.GetValue<string>(), "tck"), ct).ConfigureAwait(false);
            return new TckResponse(true, new JsonObject
            {
                ["decision"] = admitted.Duplicate ? "duplicate" : "admitted",
                ["receiptId"] = admitted.ReceiptId,
                ["lanePosition"] = admitted.LanePosition,
                ["laneKey"] = admitted.Entry.LaneKey,
                ["status"] = admitted.Entry.Status
            });
        }
        catch (IngressRejectedException ex)
        {
            return new TckResponse(true, new JsonObject
            {
                ["decision"] = ex.Code == IngressRejectedException.IdempotencyConflict ? "conflict" : ex.Code,
                ["statusCode"] = ex.StatusCode,
                ["code"] = ex.Code,
                ["retryAfter"] = ex.RetryAfterSeconds
            });
        }
    }

    private async Task<TckResponse> HandleInboxDrainStepAsync(JsonObject p, CancellationToken ct)
    {
        var inbox = _inboxSessions[p["session"]!.GetValue<string>()].Inbox;
        inbox.Start();
        var timeout = TimeSpan.FromMilliseconds(p["timeoutMs"]?.GetValue<int>() ?? 10_000);
        var entries = new JsonArray();
        foreach (var id in p["envelopeIds"]!.AsArray().Select(x => x!.GetValue<string>()))
        {
            var entry = await inbox.WaitForTerminalAsync(id, timeout, ct).ConfigureAwait(false);
            entries.Add(new JsonObject { ["envelopeId"] = id, ["status"] = entry?.Status, ["outcome"] = entry?.Outcome, ["attempts"] = entry?.Attempts });
        }
        return new TckResponse(true, new JsonObject { ["entries"] = entries });
    }

    private async Task<TckResponse> HandleInboxStatusAsync(JsonObject p, CancellationToken ct)
    {
        var inbox = _inboxSessions[p["session"]!.GetValue<string>()].Inbox;
        var receiptId = p["receiptId"]?.GetValue<string>() ?? "";
        var entry = await inbox.FindByReceiptAsync(receiptId, ct).ConfigureAwait(false);
        if (entry is null) return new TckResponse(true, new JsonObject { ["found"] = false });
        var receipt = JsonSerializer.SerializeToNode(await inbox.ReceiptAsync(entry, receiptId, ct).ConfigureAwait(false))!.AsObject();
        receipt["found"] = true;
        return new TckResponse(true, receipt);
    }

    private static ProofPolicy ParsePolicy(string? s) => (s ?? "dev_bfs").Trim().ToLowerInvariant() switch
    {
        "unsafe_unverified" => ProofPolicy.UnsafeUnverified,
        "strict_formal" => ProofPolicy.StrictFormal,
        _ => ProofPolicy.DevBfs
    };

    private static TckResponse HandleVerifyBundle(JsonObject p)
    {
        var json = p["bundle"]!.ToJsonString();
        var policy = ParsePolicy(p["proofPolicy"]?.GetValue<string>());
        var keys = (p["trustedKeys"]?.AsArray() ?? [])
            .Select(k => ProofVerificationKey.FromPem(k!.GetValue<string>()))
            .ToList();
        var trust = new ProofTrustOptions { TrustedKeys = keys };
        if (p["reverify"]?.GetValue<bool>() == true) trust = trust.WithReverification();
        var b = OrgBundle.FromManifestJson(json, policy, trust);
        return new TckResponse(true, new JsonObject
        {
            ["contractSha256"] = b.ContractSha256,
            ["lawSha256"] = b.LawSha256
        });
    }

    private static TckResponse HandleStepTurn(JsonObject p)
    {
        var bundle = OrgBundle.FromManifestJson(p["bundle"]!.ToJsonString(), ProofPolicy.UnsafeUnverified);
        var actorName = p["actorName"]!.GetValue<string>();
        var key = p["key"]!.GetValue<string>();
        var actor = bundle.Spec.Actors.First(a => a.Name == actorName);

        var tunables = p["tunables"]?.AsObject()?.ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<double>(), StringComparer.Ordinal);
        var kernel = new OrgStepKernel(bundle.Spec, tunables);

        ActorInstanceState state;
        try
        {
            state = p["state"] is JsonObject stObj ? DeserializeState(stObj, actor) : ActorInstanceState.CreateInitial(actor);
        }
        catch (InvalidOperationException ex)
        {
            return new TckResponse(true, new JsonObject { ["outcome"] = "contract_violation", ["errorCode"] = "EVAL_ERROR", ["detail"] = ex.Message });
        }

        var envObj = p["envelope"]!.AsObject();
        var payload = DeserializeMap(envObj["payload"]?.AsObject());
        var env = new OrgEnvelope(
            envObj["envelopeId"]!.GetValue<string>(),
            envObj["correlationId"]!.GetValue<string>(),
            envObj["sender"]!.GetValue<string>(),
            envObj["target"]!.GetValue<string>(),
            envObj["msgType"]!.GetValue<string>(),
            payload,
            envObj["rootEnvelopeId"]?.GetValue<string>());

        OrgStepKernel.TurnSession session;
        try
        {
            session = kernel.BeginTurn(actor, key, state, env);
        }
        catch (OrgAclDeniedException ex)
        {
            return new TckResponse(true, new JsonObject { ["outcome"] = "acl_denied", ["detail"] = ex.Message });
        }

        var effs = p["effectResults"]?.AsArray();
        int effIdx = 0;
        var step = session.Advance();
        while (step is NeedPreCommitEffect need)
        {
            object? val = effs is not null && effIdx < effs.Count ? UnwrapNode(effs[effIdx++]) : null;
            step = session.Resume(need.ContinuationId, val);
        }

        return step switch
        {
            DuplicateEnvelopeIgnored => new TckResponse(true, new JsonObject { ["outcome"] = "duplicate" }),
            GuardBlocked gb => new TckResponse(true, new JsonObject { ["outcome"] = "guard_blocked", ["detail"] = gb.Detail }),
            Stashed st => new TckResponse(true, new JsonObject { ["outcome"] = "stashed", ["state"] = SerializeState(st.UpdatedState) }),
            ContractViolation cv => new TckResponse(true, new JsonObject { ["outcome"] = "contract_violation", ["errorCode"] = cv.Code, ["detail"] = cv.Detail }),
            Committed c => new TckResponse(true, new JsonObject
            {
                ["outcome"] = "committed",
                ["state"] = SerializeState(c.NewState),
                ["decisionsEvaluated"] = new JsonArray(c.DecisionsEvaluated.Select(d => (JsonNode)new JsonObject
                {
                    ["decision"] = d.DecisionName,
                    ["result"] = d.ResultSummary
                }).ToArray()),
                ["outbox"] = new JsonArray(c.Outbox.Select(SerializeOutbox).ToArray()),
                ["unstashed"] = new JsonArray(c.UnstashedToReplay.Select(SerializeEnvelope).ToArray())
            }),
            _ => new TckResponse(false, null, "UNKNOWN_OUTCOME", step.GetType().Name)
        };
    }

    private static JsonNode? ToolCalls(RecordingMockToolAdapter tool) =>
        JsonSerializer.SerializeToNode(tool.Calls.Select(c => new
        {
            tool = tool.ToolName, op = c.Op, args = c.Args, idempotencyKey = c.Ctx.IdempotencyKey
        }));

    internal virtual void Swap(OrgFabricEngine engine, OrgBundle next) => engine.HotSwapBundle(next);

    private async Task<TckResponse> HandleHotSwapAsync(JsonObject p, CancellationToken ct)
    {
        var policy = ParsePolicy(p["proofPolicy"]?.GetValue<string>());
        var baseBundle = OrgBundle.FromManifestJson(p["baseBundle"]!.ToJsonString(), policy);
        var nextBundle = OrgBundle.FromManifestJson(p["nextBundle"]!.ToJsonString(), policy);
        var bindingsPath = p["bindingsPath"]!.GetValue<string>();
        var cfg = OrgRuntimeConfig.FromBindingsFile(bindingsPath, baseBundle.Spec);

        var ledgerMock = new RecordingMockToolAdapter(baseBundle.Spec.Tools.First(t => t.Name == "LedgerApi"));
        var otherTools = baseBundle.Spec.Tools.Where(t => t.Name != "LedgerApi").Select(t => (IOrgToolAdapter)new RecordingMockToolAdapter(t));
        await using var engine = new OrgFabricEngine(
            baseBundle, policy, cfg, [ledgerMock, .. otherTools], new AutoRespondRoleTaskHandler(),
            externDispatcher: new SimpleClampExtern());

        var pre = p["preSwapEnvelope"]!.AsObject();
        var corr = pre["correlationId"]!.GetValue<string>();
        await engine.SubmitExternalAsync(
            corr,
            pre["sender"]!.GetValue<string>(),
            pre["target"]!.GetValue<string>(),
            pre["msgType"]!.GetValue<string>(),
            DeserializeMap(pre["payload"]?.AsObject()),
            pre["envelopeId"]!.GetValue<string>(),
            ct).ConfigureAwait(false);

        Swap(engine, nextBundle);
        var state = JsonSerializer.SerializeToNode(engine.GetActorState(pre["target"]!.ToString(), corr));

        // Verify live actor state persisted across hot-swap: re-submitting duplicate envelopeId must dedup!
        int beforeLog = engine.FlightLog.Count;
        await engine.SubmitExternalAsync(
            corr,
            pre["sender"]!.GetValue<string>(),
            pre["target"]!.GetValue<string>(),
            pre["msgType"]!.GetValue<string>(),
            DeserializeMap(pre["payload"]?.AsObject()),
            pre["envelopeId"]!.GetValue<string>(),
            ct).ConfigureAwait(false);
        var replay = JsonSerializer.SerializeToNode(engine.FlightLog.Skip(beforeLog), JsonSerializerOptions.Web);

        if (p["postSwapEnvelope"] is JsonObject post)
        {
            await engine.SubmitExternalAsync(
                post["correlationId"]!.GetValue<string>(),
                post["sender"]!.GetValue<string>(),
                post["target"]!.GetValue<string>(),
                post["msgType"]!.GetValue<string>(),
                DeserializeMap(post["payload"]?.AsObject()),
                post["envelopeId"]!.GetValue<string>(),
                ct).ConfigureAwait(false);
        }

        return new TckResponse(true, new JsonObject
        {
            ["lawSha256"] = engine.ActiveBundle.LawSha256,
            ["state"] = state,
            ["replayEvents"] = replay,
            ["toolCalls"] = ToolCalls(ledgerMock)
        });
    }

    protected virtual OrgFabricEngine CreateEventsEngine(OrgBundle bundle, OrgRuntimeConfig cfg, IEnumerable<IOrgToolAdapter> tools)
        => new(bundle, ProofPolicy.DevBfs, cfg, tools, new AutoRespondRoleTaskHandler(), externDispatcher: new SimpleClampExtern())
        {
            OnErrorLog = _ => { }
        };

    private async Task<TckResponse> HandleRuntimeEventsTestAsync(JsonObject p, CancellationToken ct, bool includeBudgets = false)
    {
        var bundle = OrgBundle.FromManifestJson(p["bundle"]!.ToJsonString(), ProofPolicy.DevBfs);
        var cfg = OrgRuntimeConfig.FromBindingsFile(p["bindingsPath"]!.GetValue<string>(), bundle.Spec);
        var calls = new ConcurrentQueue<JsonNode>();
        var tools = bundle.Spec.Tools.Select(t => new ProbeTool(t.Name, calls, new RecordingMockToolAdapter(t, recordCalls: false)));
        await using var engine = CreateEventsEngine(bundle, cfg, tools);
        if (p["outboxMaxAttempts"] is { } maxAttempts) engine.OutboxRetry = new() { MaxAttempts = maxAttempts.GetValue<int>(), BackoffMin = TimeSpan.Zero, BackoffMax = TimeSpan.Zero };

        var errors = new JsonArray();
        async Task SubmitAsync(JsonNode? envelopes)
        {
            foreach (var e in (envelopes?.AsArray() ?? []).Select(n => n!.AsObject()))
            {
                try
                {
                    await engine.SubmitExternalAsync(
                        e["correlationId"]!.GetValue<string>(), e["sender"]!.GetValue<string>(), e["target"]!.GetValue<string>(),
                        e["msgType"]!.GetValue<string>(), DeserializeMap(e["payload"]?.AsObject()), e["envelopeId"]!.GetValue<string>(), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    errors.Add(new JsonObject { ["envelopeId"] = e["envelopeId"]!.DeepClone(), ["type"] = ex.GetType().Name });
                }
            }
        }
        await SubmitAsync(p["envelopes"]).ConfigureAwait(false);
        if (p["hotSwap"]?.GetValue<bool>() == true)
            engine.HotSwapBundle(p["hotSwapBundle"] is { } next ? OrgBundle.FromManifestJson(next.ToJsonString(), ProofPolicy.DevBfs) : bundle);
        await SubmitAsync(p["envelopesAfterHotSwap"]).ConfigureAwait(false);

        var actors = bundle.Spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
        var batches = (await engine.ActorStore.LoadAllAsync(actors, ct).ConfigureAwait(false)).SelectMany(e => e.PendingBatches).ToList();
        var result = new JsonObject
        {
            ["events"] = JsonSerializer.SerializeToNode(engine.FlightLog, JsonSerializerOptions.Web),
            ["escalations"] = JsonSerializer.SerializeToNode(engine.Escalations),
            ["batches"] = JsonSerializer.SerializeToNode(batches.Select(b => new
                { b.BatchId, b.InputEnvelopeId, b.CorrelationId, b.Attempts, b.Dead, b.DeliveredThrough }), JsonSerializerOptions.Web),
            ["errors"] = errors,
            ["outputs"] = JsonSerializer.SerializeToNode(engine.GetExternalOutputs().Select(o => new
                { o.EnvelopeId, o.CorrelationId, o.Sender, o.MsgType, o.Payload }), JsonSerializerOptions.Web),
            ["toolCalls"] = new JsonArray(calls.ToArray())
        };
        if (includeBudgets)
            result["budgets"] = JsonSerializer.SerializeToNode(p["envelopes"]!.AsArray()
                .Select(e => e!["correlationId"]!.GetValue<string>()).Distinct().Select(engine.Budgets.GetSnapshot)
                .Select(s => new { s.CorrelationId, s.TotalUsd, s.ReservedUsd, s.TotalTokens }),
                JsonSerializerOptions.Web);
        return new TckResponse(true, result);
    }

    /// <summary>Runs one envelope while "another replica" holds a workspace, and reports whether it waited and what it locked.</summary>
    private static async Task<TckResponse> HandleWorkspaceLockTestAsync(JsonObject p, CancellationToken ct)
    {
        var bundle = OrgBundle.FromManifestJson(p["bundle"]!.ToJsonString(), ProofPolicy.DevBfs);
        var cfg = OrgRuntimeConfig.FromBindingsFile(p["bindingsPath"]!.GetValue<string>(), bundle.Spec);
        var recorder = new LockingThreadStore();
        // The in-memory store has only the locks that every store without its own gets.
        IAgentThreadStore threads = p["store"]?.GetValue<string>() == "in_memory" ? new InMemoryAgentThreadStore() : recorder;
        await using var engine = new OrgFabricEngine(
            bundle, ProofPolicy.DevBfs, cfg, [], new AutoRespondRoleTaskHandler(), threadStore: threads);
        var e = p["envelope"]!.AsObject();
        Task submitted;
        bool finishedWhileHeld;
        await using (await threads.AcquireDistributedLockAsync(p["lock"]!["owner"]!.GetValue<string>(), p["lock"]!["key"]!.GetValue<string>(), ct).ConfigureAwait(false))
        {
            recorder.Acquired.Clear();
            submitted = engine.SubmitExternalAsync(
                e["correlationId"]!.GetValue<string>(), e["sender"]!.GetValue<string>(), e["target"]!.GetValue<string>(),
                e["msgType"]!.GetValue<string>(), DeserializeMap(e["payload"]?.AsObject()), e["envelopeId"]!.GetValue<string>(), ct);
            finishedWhileHeld = await Task.WhenAny(submitted, Task.Delay(1000, ct)).ConfigureAwait(false) == submitted;
        }
        await submitted.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        return new TckResponse(true, new JsonObject
        {
            ["finishedWhileHeld"] = finishedWhileHeld,
            ["locks"] = new JsonArray(recorder.Acquired.Select(name => (JsonNode)name).ToArray())
        });
    }

    /// <summary>Starts an engine with these bindings, and upgrades it when there is a next bundle. Reports which step refused them.</summary>
    private static async Task<TckResponse> HandleWorkspaceBindingTestAsync(JsonObject p)
    {
        var bundle = OrgBundle.FromManifestJson(p["bundle"]!.ToJsonString(), ProofPolicy.DevBfs);
        TckResponse Report(string? refusedAt, string? message, string? law)
            => new(true, new JsonObject { ["refusedAt"] = refusedAt, ["message"] = message, ["lawSha256"] = law });
        OrgFabricEngine engine;
        try
        {
            var cfg = OrgRuntimeConfig.FromBindingsFile(p["bindingsPath"]!.GetValue<string>(), bundle.Spec);
            engine = new OrgFabricEngine(bundle, ProofPolicy.DevBfs, cfg, [], new AutoRespondRoleTaskHandler());
        }
        catch (OrgBindingsValidationException ex) { return Report("start", ex.Message, null); }
        await using (engine)
        {
            try
            {
                if (p["nextBundle"] is { } next) engine.HotSwapBundle(OrgBundle.FromManifestJson(next.ToJsonString(), ProofPolicy.DevBfs));
            }
            catch (OrgBindingsValidationException ex) { return Report("upgrade", ex.Message, engine.ActiveBundle.LawSha256); }
            return Report(null, null, engine.ActiveBundle.LawSha256);
        }
    }

    /// <summary>An in-memory store with real locks. They are not reentrant, as when each replica opens its own database session.</summary>
    private sealed class LockingThreadStore : IAgentThreadStore
    {
        private readonly InMemoryAgentThreadStore _inner = new();
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
        public ConcurrentQueue<string> Acquired { get; } = new();
        public string BackendDescription => _inner.BackendDescription;
        public Task<JsonElement?> LoadAsync(string agentName, string threadKey, CancellationToken ct = default) => _inner.LoadAsync(agentName, threadKey, ct);
        public Task SaveAsync(string agentName, string threadKey, JsonElement session, CancellationToken ct = default) => _inner.SaveAsync(agentName, threadKey, session, ct);
        public IReadOnlyList<string> ListThreadKeys(string agentName) => _inner.ListThreadKeys(agentName);
        public Task DeleteAsync(string agentName, string threadKey, CancellationToken ct = default) => _inner.DeleteAsync(agentName, threadKey, ct);

        public async Task<IAsyncDisposable> AcquireDistributedLockAsync(string agentName, string threadKey, CancellationToken ct = default)
        {
            var name = $"{agentName}/{threadKey}";
            var gate = _locks.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            Acquired.Enqueue(name);
            return new Releaser(gate);
        }

        private sealed class Releaser(SemaphoreSlim gate) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                gate.Release();
                return ValueTask.CompletedTask;
            }
        }
    }

    protected virtual IActorStateStore CreateRecoveryStore(OrgRuntimeConfig config)
        => ActorStateStoreFactory.Create(config.ActorBinding, config.BaseDirectory);

    private sealed class ProbeTool(string name, ConcurrentQueue<JsonNode> calls, IOrgToolAdapter? mock = null) : IOrgToolAdapter
    {
        public string ToolName => name;

        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            var call = new JsonObject
            {
                ["tool"] = name, ["op"] = opName, ["idempotencyKey"] = ctx.IdempotencyKey,
                ["args"] = JsonSerializer.SerializeToNode(args)
            };
            if (mock is not null) call["correlationId"] = ctx.CorrelationId;
            calls.Enqueue(call);
            return mock?.InvokeAsync(opName, ctx, args, ct) ?? Task.FromResult<object?>("ok");
        }
    }

    private async Task<TckResponse> HandleRecoverOutboxAsync(JsonObject p, CancellationToken ct)
    {
        var bundle = OrgBundle.FromManifestJson(p["bundle"]!.ToJsonString(), ProofPolicy.DevBfs);
        var bindingsPath = p["bindingsPath"]!.GetValue<string>();
        var cfg = OrgRuntimeConfig.FromBindingsFile(bindingsPath, bundle.Spec);

        OrgFabricEngine Start(ConcurrentQueue<JsonNode> calls) => new(bundle, ProofPolicy.DevBfs, cfg,
            [.. bundle.Spec.Tools.Select(t => new ProbeTool(t.Name, calls))], new AutoRespondRoleTaskHandler(),
            externDispatcher: new SimpleClampExtern(), actorStateStore: CreateRecoveryStore(cfg));
        var calls = new ConcurrentQueue<JsonNode>();
        int recovered;
        string[] pending;
        await using (var engine = Start(calls))
        {
            recovered = await engine.RecoverPendingOutboxesAsync(ct).ConfigureAwait(false);
            var actorsMap = bundle.Spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);
            var entriesAfter = await engine.ActorStore.LoadAllAsync(actorsMap, ct).ConfigureAwait(false);
            pending = entriesAfter.SelectMany(e => e.PendingBatches).Select(b => b.BatchId).ToArray();
        }

        var restartCalls = new ConcurrentQueue<JsonNode>();
        await using var restarted = Start(restartCalls);
        int again = await restarted.RecoverPendingOutboxesAsync(ct).ConfigureAwait(false);
        await restarted.SubmitExternalAsync("REC-1", "Client", "GateActor", "ContextReady",
            new Dictionary<string, object?> { ["req_id"] = "REC-1" }, "env-precrash-1", ct).ConfigureAwait(false);

        return new TckResponse(true, new JsonObject
        {
            ["recoveredCount"] = recovered,
            ["toolCalls"] = new JsonArray(calls.ToArray()),
            ["restartRecoveredCount"] = again,
            ["restartToolCalls"] = new JsonArray(restartCalls.ToArray()),
            ["replayEvents"] = JsonSerializer.SerializeToNode(restarted.FlightLog, JsonSerializerOptions.Web),
            ["pendingBatchIds"] = JsonSerializer.SerializeToNode(pending)
        });
    }

    private static TckResponse HandleValidateBindings(JsonObject p)
    {
        var bundle = OrgBundle.FromManifestJson(p["bundle"]!.ToJsonString(), ProofPolicy.DevBfs);
        var bindingsPath = p["bindingsPath"]!.GetValue<string>();
        var cfg = OrgBindingsLoader.LoadFile(bindingsPath);
        OrgBindingsLoader.ValidateAgainstSpec(cfg, bundle.Spec);
        return new TckResponse(true, new JsonObject { ["valid"] = true });
    }

    private static TckResponse HandleVerifyCrypto(JsonObject p)
    {
        var mode = p["mode"]!.GetValue<string>();
        if (mode == "ingress")
        {
            var error = SignedRoleTaskVerifier.IngressSignatureError(
                p["secret"]!.GetValue<string>(),
                p["method"]!.GetValue<string>(),
                p["path"]!.GetValue<string>(),
                p["sender"]!.GetValue<string>(),
                p["correlationId"]?.GetValue<string>(),
                p["idempotencyKey"]!.GetValue<string>(),
                p["timestamp"]!.GetValue<string>(),
                System.Text.Encoding.UTF8.GetBytes(p["rawBody"]!.GetValue<string>()),
                p["signature"]!.GetValue<string>());
            return error is null ? new(true, new JsonObject { ["valid"] = true }) : new(false, null, error, error);
        }
        if (mode == "role_task")
        {
            var principals = p["allowedPrincipals"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            var roleName = p["roleName"]!.GetValue<string>();
            var verifier = new SignedRoleTaskVerifier(
                p["orgName"]!.GetValue<string>(),
                p["secret"]!.GetValue<string>(),
                new Dictionary<string, IEnumerable<string>> { [roleName] = principals });
            var sub = new SignedRoleTaskResponse(
                p["correlationId"]!.GetValue<string>(),
                p["actorName"]!.GetValue<string>(),
                p["actorKey"]!.GetValue<string>(),
                roleName,
                p["taskName"]!.GetValue<string>(),
                p["boundHash"]?.GetValue<string>() ?? "",
                p["taskId"]!.GetValue<string>(),
                p["principalId"]!.GetValue<string>(),
                new Dictionary<string, object?>(StringComparer.Ordinal),
                p["responseSha256"]!.GetValue<string>(),
                p["expiresAtUnix"]!.GetValue<long>(),
                p["signatureHex"]!.GetValue<string>(),
                "tck");
            if (verifier.TryVerify(sub, out var error)) return new(true, new JsonObject { ["valid"] = true });
            var code = error switch
            {
                "Cryptographic role task response signature verification failed." => "INVALID_SIGNATURE",
                _ when error?.Contains("is not authorized for role") == true => "PRINCIPAL_DENIED",
                _ => "ADAPTER_ERROR"
            };
            return new(false, null, code, error);
        }
        return new TckResponse(false, null, "BAD_MODE", mode);
    }

    private async Task<TckResponse> HandleShadowTurnAsync(JsonObject p, CancellationToken ct)
    {
        var bundle = OrgBundle.FromManifestJson(p["bundle"]!.ToJsonString(), ProofPolicy.DevBfs);
        var bindingsPath = p["bindingsPath"]!.GetValue<string>();
        var cfg = OrgRuntimeConfig.FromBindingsFile(bindingsPath, bundle.Spec);

        var ledgerMock = new RecordingMockToolAdapter(bundle.Spec.Tools.First(t => t.Name == "LedgerApi"));
        var lookup = new RecordingMockToolAdapter(bundle.Spec.Tools.First(t => t.Name == "LookupApi"));
        var records = await RunShadowAsync(bundle, cfg, [ledgerMock, lookup], p["envelopes"]!.AsArray(), ct);
        return new TckResponse(true, new JsonObject
        {
            ["toolCalls"] = ToolCalls(ledgerMock),
            ["lookupCalls"] = ToolCalls(lookup),
            ["records"] = JsonSerializer.SerializeToNode(records)
        });
    }

    internal virtual async Task<IReadOnlyList<ShadowComparisonRecord>> RunShadowAsync(
        OrgBundle bundle, OrgRuntimeConfig cfg, IOrgToolAdapter[] tools, JsonArray envelopes, CancellationToken ct)
    {
        await using var engine = new OrgFabricEngine(
            bundle, ProofPolicy.DevBfs, cfg, tools, new AutoRespondRoleTaskHandler(),
            externDispatcher: new SimpleClampExtern());

        foreach (var item in envelopes)
        {
            var eo = item!.AsObject();
            await engine.SubmitExternalAsync(
                eo["correlationId"]!.GetValue<string>(),
                eo["sender"]!.GetValue<string>(),
                eo["target"]!.GetValue<string>(),
                eo["msgType"]!.GetValue<string>(),
                DeserializeMap(eo["payload"]?.AsObject()),
                eo["envelopeId"]!.GetValue<string>(),
                ct).ConfigureAwait(false);
        }

        return engine.ShadowRunner?.Records ?? [];
    }

    private static TckResponse HandleBuildTopology(JsonObject p)
    {
        var bundle = OrgBundle.FromManifestJson(p["bundle"]!.ToJsonString(), ProofPolicy.DevBfs);
        var cfg = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding>(),
            new Dictionary<string, DecisionTierBinding>(),
            OrgRuntimeConfig.Section("foundry", ("endpoint", "https://localhost.invalid")));
        var topo = OrgTopologyBuilder.BuildTopology(bundle.Spec, cfg, null);
        var node = JsonSerializer.SerializeToNode(topo, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!.AsObject();
        return new TckResponse(true, node);
    }

    private static async Task<TckResponse> HandleMigrateTestAsync(JsonObject p, CancellationToken ct)
    {
        var b1 = OrgBundle.FromManifestJson(p["v1Bundle"]!.ToJsonString(), ProofPolicy.DevBfs);
        var b2 = OrgBundle.FromManifestJson(p["v2Bundle"]!.ToJsonString(), ProofPolicy.DevBfs);
        var cfg = OrgRuntimeConfig.FromBindingsFile(p["bindingsPath"]!.GetValue<string>(), b1.Spec);
        var policyStr = p["policy"]?.GetValue<string>() ?? "migrate_in_place";
        var policy = policyStr == "drain_in_flight" ? UpgradePolicy.DrainInFlight : UpgradePolicy.MigrateInPlace;

        var tools = b1.Spec.Tools.Select(t => (IOrgToolAdapter)new RecordingMockToolAdapter(t)).ToList();
        await using var engine = new OrgFabricEngine(
            b1, ProofPolicy.DevBfs, cfg, tools, new AutoRespondRoleTaskHandler(),
            externDispatcher: new SimpleClampExtern());

        await engine.SubmitExternalAsync("R1", "Client", "GateActor", "ContextReady",
            new Dictionary<string, object?> { ["req_id"] = "R1" }, "env-r1-ctx", ct).ConfigureAwait(false);
        await engine.SubmitExternalAsync("R1", "Client", "GateActor", "WorkItem",
            new Dictionary<string, object?> { ["req_id"] = "R1", ["amount"] = 600, ["score"] = 0.75, ["flags"] = "" }, "env-r1-work", ct).ConfigureAwait(false);

        await engine.UpgradeBundleAsync(b2, policy, ct).ConfigureAwait(false);

        if (policy == UpgradePolicy.MigrateInPlace)
        {
            var st = engine.GetActorState("GateActor", "R1");
            return new TckResponse(true, new JsonObject
            {
                ["R1"] = JsonSerializer.SerializeToNode(st)
            });
        }
        else
        {
            // Existing key R1 stays pinned on v1 schema (has settled_amount); new key R2 runs on v2 schema (has migrated_amount)
            await engine.SubmitExternalAsync("R2", "Client", "GateActor", "ContextReady",
                new Dictionary<string, object?> { ["req_id"] = "R2" }, "env-r2-ctx", ct).ConfigureAwait(false);
            await engine.SubmitExternalAsync("R2", "Client", "GateActor", "WorkItem",
                new Dictionary<string, object?> { ["req_id"] = "R2", ["amount"] = 450, ["score"] = 0.75, ["flags"] = "" }, "env-r2-work", ct).ConfigureAwait(false);
            var st1 = engine.GetActorState("GateActor", "R1");
            var st2 = engine.GetActorState("GateActor", "R2");
            return new TckResponse(true, new JsonObject
            {
                ["R1"] = JsonSerializer.SerializeToNode(st1),
                ["R2"] = JsonSerializer.SerializeToNode(st2)
            });
        }
    }

    private static async Task<TckResponse> HandleMemoryUpgradeTestAsync(JsonObject p, CancellationToken ct)
    {
        var bundle = OrgBundle.FromManifestJson(p["bundle"]!.ToJsonString(), ProofPolicy.DevBfs);
        var next = OrgBundle.FromManifestJson(p["nextBundle"]!.ToJsonString(), ProofPolicy.DevBfs);
        var cfg = OrgRuntimeConfig.FromBindingsFile(p["bindingsPath"]!.GetValue<string>(), bundle.Spec);
        var policy = p["policy"]!.GetValue<string>() == "drain_in_flight" ? UpgradePolicy.DrainInFlight : UpgradePolicy.MigrateInPlace;
        var ledger = new RecordingMockToolAdapter(bundle.Spec.Tools.First(t => t.Name == "LedgerApi"));
        var others = bundle.Spec.Tools.Where(t => t.Name != "LedgerApi").Select(t => (IOrgToolAdapter)new RecordingMockToolAdapter(t));
        await using var engine = new OrgFabricEngine(
            bundle, ProofPolicy.DevBfs, cfg, [ledger, .. others], new AutoRespondRoleTaskHandler(), externDispatcher: new SimpleClampExtern());
        var memory = engine.Memory;
        MemoryGroupBinding[] workerGroups = [new("OpsReadOnly", null)];

        Task ReadyAsync(string key) => engine.SubmitExternalAsync(key, "Client", "GateActor", "ContextReady",
            new Dictionary<string, object?> { ["req_id"] = key }, $"{key}-ready", ct);
        Task WorkAsync(string key) => engine.SubmitExternalAsync(key, "Client", "GateActor", "WorkItem",
            new Dictionary<string, object?> { ["req_id"] = key, ["amount"] = 100, ["score"] = 0.2, ["flags"] = "" }, $"{key}-work", ct);

        memory.SeedCanonical("SharedPlaybook", "canon-1");
        await ReadyAsync("R1").ConfigureAwait(false);
        await WorkAsync("R1").ConfigureAwait(false);
        await ReadyAsync("R2").ConfigureAwait(false);
        var appendsBefore = memory.PeekCanonical("AuditTrail");
        var callsBefore = ToolCalls(ledger);

        await engine.UpgradeBundleAsync(next, policy, ct).ConfigureAwait(false);

        // R2 started before the upgrade, so a drain keeps it on the old law. R3 is new.
        await ReadyAsync("R3").ConfigureAwait(false);
        var deniedKeys = new JsonArray();
        foreach (var key in new[] { "R2", "R3" })
        {
            try { await WorkAsync(key).ConfigureAwait(false); }
            catch (MemoryAccessDeniedException) { deniedKeys.Add(key); }
        }

        var revokedRead = ObserveAccess(() => memory.ReadCanonical("WorkerAgent", workerGroups, "SharedPlaybook"));
        memory.WriteCanonical("WorkerAgent", workerGroups, "FieldNotes", "k", "v");
        var entries = await engine.ActorStore.LoadAllAsync(next.Spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal), ct).ConfigureAwait(false);

        return new TckResponse(true, new JsonObject
        {
            ["appendsBefore"] = JsonSerializer.SerializeToNode(appendsBefore),
            ["appendsAfter"] = JsonSerializer.SerializeToNode(memory.PeekCanonical("AuditTrail")),
            ["callsBefore"] = callsBefore,
            ["callsAfter"] = ToolCalls(ledger),
            ["deniedKeys"] = deniedKeys,
            ["deadKeys"] = JsonSerializer.SerializeToNode(entries.SelectMany(e => e.PendingBatches.Where(b => b.Dead).Select(_ => e.Key)).Order()),
            ["revokedRead"] = revokedRead,
            ["retained"] = JsonSerializer.SerializeToNode(memory.PeekCanonical("SharedPlaybook")),
            ["fieldNotes"] = JsonSerializer.SerializeToNode(memory.ReadCanonical("WorkerAgent", workerGroups, "FieldNotes"))
        });
    }

    private sealed class SimpleClampExtern : IOrgExternDispatcher
    {
        public Task<object?> InvokeAsync(string externName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            var amt = args.TryGetValue("amount", out var v) ? Convert.ToInt32(v) : 0;
            return Task.FromResult<object?>(Math.Max(0, amt));
        }
    }

    private static JsonObject SerializeState(ActorInstanceState st)
    {
        var fields = new JsonObject();
        foreach (var (k, v) in st.Fields)
        {
            var node = JsonSerializer.SerializeToNode(OrgValueTypes.JsonProjection(v));
            fields[k] = v is HashSet<string> or HashSet<object?> ? new JsonObject { ["__set__"] = node } : node;
        }
        var state = new JsonObject
        {
            ["fields"] = fields,
            ["processedIds"] = new JsonArray(st.ProcessedEnvelopeIds.OrderBy(x => x).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
            ["stashed"] = new JsonArray(st.StashedEnvelopes.Select(SerializeEnvelope).ToArray())
        };
        if (st.EffectLedger.Count > 0) state["effectLedger"] = JsonSerializer.SerializeToNode(st.EffectLedger.Order(StringComparer.Ordinal));
        return state;
    }

    private static ActorInstanceState DeserializeState(JsonObject obj, ActorDecl actor)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (obj["fields"] is JsonObject fo)
        {
            foreach (var (k, v) in fo)
            {
                if (v is JsonObject vo && vo["__set__"] is JsonArray sa)
                    fields[k] = sa.Select(UnwrapNode).ToList();
                else
                    fields[k] = UnwrapNode(v);
            }
        }
        var proc = (obj["processedIds"]?.AsArray()?.Select(x => x!.GetValue<string>()) ?? []).ToHashSet(StringComparer.Ordinal);
        var stashed = new List<OrgEnvelope>();
        if (obj["stashed"] is JsonArray stArr)
        {
            foreach (var item in stArr)
            {
                var eo = item!.AsObject();
                stashed.Add(new OrgEnvelope(
                    eo["envelopeId"]!.GetValue<string>(),
                    eo["correlationId"]!.GetValue<string>(),
                    eo["sender"]!.GetValue<string>(),
                    eo["target"]!.GetValue<string>(),
                    eo["msgType"]!.GetValue<string>(),
                    DeserializeMap(eo["payload"]?.AsObject()),
                    eo["rootEnvelopeId"]?.GetValue<string>()));
            }
        }
        return new ActorInstanceState(OrgValueTypes.CoerceFields(fields, actor.StateFields), proc, stashed,
            obj["effectLedger"]?.AsArray().Select(x => x!.GetValue<string>()).ToHashSet(StringComparer.Ordinal));
    }

    private static JsonNode SerializeEnvelope(OrgEnvelope e)
    {
        var obj = new JsonObject
        {
            ["envelopeId"] = e.EnvelopeId,
            ["correlationId"] = e.CorrelationId,
            ["sender"] = e.Sender,
            ["target"] = e.Target,
            ["msgType"] = e.MsgType,
            ["payload"] = JsonSerializer.SerializeToNode(e.Payload)
        };
        if (e.RootEnvelopeId is not null) obj["rootEnvelopeId"] = e.RootEnvelopeId;
        return obj;
    }

    internal virtual IOrgToolAdapter BindAuditTool(IOrgToolAdapter tool) => tool;
    internal virtual IActorStateStore BindActorStore(IActorStateStore store) => store;

    private async Task<TckResponse> HandleActorFeaturesTestAsync(JsonObject p, CancellationToken ct)
    {
        var bundle = OrgBundle.FromManifestJson(p["bundle"]!.ToJsonString(), ProofPolicy.DevBfs);
        var bindingsPath = p["bindingsPath"]!.GetValue<string>();
        var cfg = OrgRuntimeConfig.FromBindingsFile(bindingsPath, bundle.Spec);

        var barrierTool = new ReentrantBarrierToolAdapter(bundle.Spec.Tools.First(t => t.Name == "SlowApi"));
        var auditTool = new RecordingMockToolAdapter(bundle.Spec.Tools.First(t => t.Name == "EchoAudit"));
        var baseStore = ActorStateStoreFactory.Create(cfg.ActorBinding, cfg.BaseDirectory);
        var spyStore = new SpyPersistActorStateStore(BindActorStore(baseStore));
        JsonObject duplicateRace;

        int statelessOutputVal = -1;
        int timerHits, reminderHits, cancelledTimerHits, cancelledRemHits, restartedTimerHits, rescheduledTimerHits;
        JsonNode? fanInState, afterInvalid, afterOverflow;
        var rejectedInts = new JsonArray();
        string? overflowError = null;
        JsonNode? overflowCodes, beforeReplay, afterReplay;
        string[] completionOrder;
        var clock = new PausableTimeProvider();

        await using (var engine = new OrgFabricEngine(
            bundle, ProofPolicy.DevBfs, cfg, [barrierTool, BindAuditTool(auditTool)], new AutoRespondRoleTaskHandler(), actorStateStore: spyStore, timeProvider: clock))
        {
            engine.StartReminderScheduler();

            // 1. Stateless actor: computes output without persisting to ActorStore
            await engine.SubmitExternalAsync("E1", "Client", "StatelessEcho", "EchoReq",
                DeserializeMap(p["echoPayload"]!.AsObject()), "env-echo-1", ct).ConfigureAwait(false);
            var extOut = engine.GetExternalOutputs("E1").FirstOrDefault();
            if (extOut is not null && extOut.Payload.TryGetValue("final_val", out var fv) && fv is not null)
                statelessOutputVal = Convert.ToInt32(fv);

            // 2. Reentrant actor: "fast" interleaves while "slow" is blocked inside SlowApi.inspect
            var slowTask = engine.SubmitExternalAsync("W1-slow", "Client", "ConcurrentAcc", "CheckWork",
                new Dictionary<string, object?> { ["work_id"] = "W1", ["tag"] = "slow" }, "env-w-slow", ct);
            await barrierTool.SlowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

            await engine.SubmitExternalAsync("W1-fast", "Client", "ConcurrentAcc", "CheckWork",
                new Dictionary<string, object?> { ["work_id"] = "W1", ["tag"] = "fast" }, "env-w-fast", ct).ConfigureAwait(false);

            barrierTool.ReleaseSlow.TrySetResult();
            await slowTask.ConfigureAwait(false);
            completionOrder = barrierTool.CompletionOrder.ToArray();
            beforeReplay = JsonSerializer.SerializeToNode(engine.GetActorState("ConcurrentAcc", "W1"));

            // Re-submit env-w-fast -> must still be deduplicated after RebaseState!
            await engine.SubmitExternalAsync("W1-fast", "Client", "ConcurrentAcc", "CheckWork",
                new Dictionary<string, object?> { ["work_id"] = "W1", ["tag"] = "fast" }, "env-w-fast", ct).ConfigureAwait(false);
            afterReplay = JsonSerializer.SerializeToNode(engine.GetActorState("ConcurrentAcc", "W1"));

            Task Copy() => engine.SubmitExternalAsync("W2", "Client", "ConcurrentAcc", "CheckWork",
                new Dictionary<string, object?> { ["work_id"] = "W2", ["tag"] = "copy" }, "env-w-copy", ct);
            var first = Copy();
            await barrierTool.CopyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            try { await Copy(); }
            finally { barrierTool.ReleaseCopy.TrySetResult(); }
            await first;
            duplicateRace = new JsonObject
            {
                ["order"] = JsonSerializer.SerializeToNode(barrierTool.CopyOrder),
                ["commits"] = JsonSerializer.SerializeToNode(spyStore.CopyCommits),
                ["state"] = JsonSerializer.SerializeToNode(engine.GetActorState("ConcurrentAcc", "W2")),
                ["outputs"] = JsonSerializer.SerializeToNode(engine.GetExternalOutputs("W2").Select(o => o.Payload))
            };

            JsonNode? SinkState() => JsonSerializer.SerializeToNode(engine.GetActorState("Sink", "S"));
            foreach (var item in p["fanIn"]!.AsArray())
            {
                var payload = DeserializeMap(item!.AsObject());
                await engine.SubmitExternalAsync($"forward-{payload["src"]}", "Client", "Producer", "Forward", payload, "first", ct).ConfigureAwait(false);
            }
            fanInState = SinkState();

            Task Increment(string id, object amount) => engine.SubmitExternalAsync(id, "Client", "Sink", "Increment",
                new Dictionary<string, object?> { ["sink"] = "S", ["amount"] = amount }, id, ct);
            foreach (var value in p["invalidInts"]!.AsArray())
            {
                try { await Increment($"invalid-{value}", value!.GetValue<long>()).ConfigureAwait(false); }
                catch (OrgValueTypeException ex) when (ex.MsgType == "Increment" && ex.Field == "amount") { rejectedInts.Add(value!.DeepClone()); }
            }
            afterInvalid = SinkState();
            try { await Increment("overflow", p["overflow"]!.GetValue<int>()).ConfigureAwait(false); }
            catch (OrgSecurityViolationException) { overflowError = "CONTRACT_VIOLATION"; }
            overflowCodes = JsonSerializer.SerializeToNode(engine.FlightLog.Where(e => e.CorrelationId == "overflow"
                && e.Principal == "Sink[S]" && e.EventKind == "CONTRACT_VIOLATION").Select(e => e.Detail.Split(':')[0]));
            afterOverflow = SinkState();

            // Schedule the live control last so both cancelled deadlines pass before disposal.
            await engine.SubmitExternalAsync("TK2", "Client", "WatchActor", "OpenTicket",
                new Dictionary<string, object?> { ["ticket_id"] = "TK2" }, "env-tk2-open", ct).ConfigureAwait(false);
            await engine.SubmitExternalAsync("TK2", "Client", "WatchActor", "CloseTicket",
                new Dictionary<string, object?> { ["ticket_id"] = "TK2" }, "env-tk2-close", ct).ConfigureAwait(false);
            await engine.SubmitExternalAsync("TK1", "Client", "WatchActor", "OpenTicket",
                new Dictionary<string, object?> { ["ticket_id"] = "TK1" }, "env-tk1-open", ct).ConfigureAwait(false);
            clock.Resume();

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                var tk1 = engine.GetActorState("WatchActor", "TK1");
                if (tk1 is not null && Convert.ToInt32(tk1["timer_hits"]) >= 1 && Convert.ToInt32(tk1["reminder_hits"]) >= 1) break;
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
            timerHits = Convert.ToInt32(engine.GetActorState("WatchActor", "TK1")?["timer_hits"] ?? 0);
            reminderHits = Convert.ToInt32(engine.GetActorState("WatchActor", "TK1")?["reminder_hits"] ?? 0);
            cancelledTimerHits = Convert.ToInt32(engine.GetActorState("WatchActor", "TK2")?["timer_hits"] ?? -1);
            cancelledRemHits = Convert.ToInt32(engine.GetActorState("WatchActor", "TK2")?["reminder_hits"] ?? -1);

            // Schedule durable reminder on TK3, then immediately dispose engine BEFORE it fires!
            clock.Pause();
            await engine.SubmitExternalAsync("TK3", "Client", "WatchActor", "OpenTicket",
                new Dictionary<string, object?> { ["ticket_id"] = "TK3" }, "env-tk3-open", ct).ConfigureAwait(false);
        }

        // 4. Restart a fresh engine against the same json_dir bindings -> TK3's reminder must survive & fire!
        int restartedRemHits = 0, rescheduledRemHits = 0;
        await using (var restarted = new OrgFabricEngine(
            bundle, ProofPolicy.DevBfs, cfg, [barrierTool, auditTool], new AutoRespondRoleTaskHandler(), timeProvider: clock))
        {
            restarted.StartReminderScheduler();
            clock.Resume();
            var deadline2 = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline2)
            {
                var tk3 = restarted.GetActorState("WatchActor", "TK3");
                if (tk3 is not null && Convert.ToInt32(tk3["reminder_hits"]) >= 1) break;
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
            restartedRemHits = Convert.ToInt32(restarted.GetActorState("WatchActor", "TK3")?["reminder_hits"] ?? 0);
            restartedTimerHits = Convert.ToInt32(restarted.GetActorState("WatchActor", "TK3")?["timer_hits"] ?? -1);

            // Re-schedule one-shot reminder on TK3 -> must fire a 2nd time (schedule_id prevents dedup collision!)
            await restarted.SubmitExternalAsync("TK3-reopen", "Client", "WatchActor", "OpenTicket",
                new Dictionary<string, object?> { ["ticket_id"] = "TK3" }, "env-tk3-reopen", ct).ConfigureAwait(false);
            var deadline3 = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline3)
            {
                var tk3 = restarted.GetActorState("WatchActor", "TK3");
                if (tk3 is not null && Convert.ToInt32(tk3["reminder_hits"]) >= 2 && Convert.ToInt32(tk3["timer_hits"]) >= 1) break;
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
            rescheduledRemHits = Convert.ToInt32(restarted.GetActorState("WatchActor", "TK3")?["reminder_hits"] ?? 0);
            rescheduledTimerHits = Convert.ToInt32(restarted.GetActorState("WatchActor", "TK3")?["timer_hits"] ?? -1);
        }

        return new TckResponse(true, new JsonObject
        {
            ["writtenActors"] = JsonSerializer.SerializeToNode(spyStore.WrittenActors.Distinct().Order(StringComparer.Ordinal)),
            ["toolCalls"] = ToolCalls(auditTool),
            ["statelessOutputVal"] = statelessOutputVal,
            ["reentrantCompletionOrder"] = new JsonArray(completionOrder.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
            ["beforeReplay"] = beforeReplay,
            ["afterReplay"] = afterReplay,
            ["duplicateRace"] = duplicateRace,
            ["fanInState"] = fanInState,
            ["rejectedInts"] = rejectedInts,
            ["afterInvalid"] = afterInvalid,
            ["overflowError"] = overflowError,
            ["overflowCodes"] = overflowCodes,
            ["afterOverflow"] = afterOverflow,
            ["reminderHits"] = reminderHits,
            ["restartedTimerHits"] = restartedTimerHits,
            ["rescheduledTimerHits"] = rescheduledTimerHits,
            ["timerHits"] = timerHits,
            ["cancelledTimerHits"] = cancelledTimerHits,
            ["restartedReminderHits"] = restartedRemHits,
            ["cancelledReminderHits"] = cancelledRemHits,
            ["rescheduledReminderHits"] = rescheduledRemHits
        });
    }

    private sealed class ReentrantBarrierToolAdapter(ToolDecl decl) : IOrgToolAdapter
    {
        public string ToolName => decl.Name;
        public EffectKind Effect => decl.Effect;
        public TaskCompletionSource SlowStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSlow { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CopyStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseCopy { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> CopyOrder { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<string> CompletionOrder { get; } = new();

        public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            var tag = args.TryGetValue("tag", out var tv) ? tv?.ToString() ?? "" : "";
            if (tag == "copy")
            {
                if (CopyStarted.Task.IsCompleted) CopyOrder.Enqueue("second");
                else
                {
                    CopyOrder.Enqueue("started");
                    CopyStarted.SetResult();
                    await ReleaseCopy.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    CopyOrder.Enqueue("released");
                }
            }
            if (tag == "slow")
            {
                SlowStarted.TrySetResult();
                await ReleaseSlow.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            CompletionOrder.Enqueue(tag);
            return $"ok:{tag}";
        }
    }

    private sealed class SpyPersistActorStateStore(IActorStateStore inner) : IActorStateStore
    {
        public System.Collections.Concurrent.ConcurrentBag<string> WrittenActors { get; } = [];
        public ConcurrentQueue<object?> CopyCommits { get; } = new();
        public bool IsDistributed => inner.IsDistributed;
        public string Capabilities => inner.Capabilities;
        public Task<IAsyncDisposable> AcquireDistributedLockAsync(string actorName, string key, CancellationToken ct = default) => inner.AcquireDistributedLockAsync(actorName, key, ct);
        public async Task<IActorTurn> OpenTurnAsync(string actorName, string key, CancellationToken ct = default)
            => new SpyTurn(this, actorName, key, await inner.OpenTurnAsync(actorName, key, ct));
        private sealed class SpyTurn(SpyPersistActorStateStore spy, string actorName, string key, IActorTurn turn) : IActorTurn
        {
            public Task CommitAsync(ActorInstanceState state, ActorDeliveryBatch? batch, CancellationToken ct)
            {
                spy.WrittenActors.Add(actorName);
                if (actorName == "ConcurrentAcc" && key == "W2") spy.CopyCommits.Enqueue(state.Fields["completed"]);
                return turn.CommitAsync(state, batch, ct);
            }
            public ValueTask DisposeAsync() => turn.DisposeAsync();
        }
        public Task<IReadOnlyList<ActorPersistedEntry>> LoadAllAsync(IReadOnlyDictionary<string, ActorDecl> actors, CancellationToken ct = default) => inner.LoadAllAsync(actors, ct);
        public Task<ActorPersistedEntry?> LoadOneAsync(string actorName, string key, ActorDecl actor, CancellationToken ct = default) => inner.LoadOneAsync(actorName, key, actor, ct);
        public Task<IReadOnlyList<ActorPersistedEntry>> LoadStalePendingOutboxesAsync(IReadOnlyDictionary<string, ActorDecl> actors, TimeSpan minAge, CancellationToken ct = default) => inner.LoadStalePendingOutboxesAsync(actors, minAge, ct);
        public Task<ActorDeliveryBatch?> LoadPendingBatchAsync(string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default) => inner.LoadPendingBatchAsync(actorName, key, actor, batchId, ct);
        public Task<ActorDeliveryBatch?> LoadToolBatchHeadAsync(string actorName, string key, ActorDecl actor, string batchId, CancellationToken ct = default) => inner.LoadToolBatchHeadAsync(actorName, key, actor, batchId, ct);
        public Task<OutboxBacklogStats> GetPendingOutboxStatsAsync(string? actorPrefix = null, CancellationToken ct = default) => inner.GetPendingOutboxStatsAsync(actorPrefix, ct);
        public Task CommitAsync(string actorName, string key, ActorInstanceState state, ActorDeliveryBatch? batch = null, CancellationToken ct = default)
        {
            WrittenActors.Add(actorName);
            return inner.CommitAsync(actorName, key, state, batch, ct);
        }
        public Task AcknowledgeAsync(string actorName, string key, string batchId, CancellationToken ct = default)
        {
            WrittenActors.Add(actorName);
            return inner.AcknowledgeAsync(actorName, key, batchId, ct);
        }
        public Task<bool> TryAcknowledgeBatchAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
        {
            WrittenActors.Add(actorName);
            return inner.TryAcknowledgeBatchAsync(actorName, key, batchId, owner, ct);
        }
        public Task<ActorDeliveryBatch?> RecordBatchFailureAsync(string actorName, string key, string batchId, BatchFailure failure, CancellationToken ct = default)
        {
            WrittenActors.Add(actorName);
            return inner.RecordBatchFailureAsync(actorName, key, batchId, failure, ct);
        }
        public Task<ActorDeliveryBatch?> RecordClaimedBatchFailureAsync(string actorName, string key, string batchId, string owner, BatchFailure failure, CancellationToken ct = default)
        {
            WrittenActors.Add(actorName);
            return inner.RecordClaimedBatchFailureAsync(actorName, key, batchId, owner, failure, ct);
        }
        public Task<bool> RequeueClaimedBatchAsync(string actorName, string key, string batchId, string owner, bool dead, bool restartWindow, int deliveredThrough, CancellationToken ct = default)
        {
            WrittenActors.Add(actorName);
            return inner.RequeueClaimedBatchAsync(actorName, key, batchId, owner, dead, restartWindow, deliveredThrough, ct);
        }
        public Task<bool> TryClaimBatchAsync(string actorName, string key, string batchId, string owner, TimeSpan lease, CancellationToken ct = default)
            => inner.TryClaimBatchAsync(actorName, key, batchId, owner, lease, ct);
        public Task ReleaseBatchClaimAsync(string actorName, string key, string batchId, string owner, CancellationToken ct = default)
            => inner.ReleaseBatchClaimAsync(actorName, key, batchId, owner, ct);
        public Task<bool> TryCheckpointBatchAsync(string actorName, string key, string batchId, string owner, int deliveredThrough, CancellationToken ct = default)
        {
            WrittenActors.Add(actorName);
            return inner.TryCheckpointBatchAsync(actorName, key, batchId, owner, deliveredThrough, ct);
        }
    }

    private sealed class AdjustableTime : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public void Advance(double seconds) => _now += TimeSpan.FromSeconds(seconds);
        public override DateTimeOffset GetUtcNow() => _now;
    }

    /// <summary>Answers call n with the nth HTTP status, and the last one from then on. 200 succeeds, 0 is a refused connection and -1 an unknown error.</summary>
    private sealed class FailingLedger(int[] answers, TimeProvider time) : IOrgToolAdapter
    {
        private readonly DateTimeOffset _started = time.GetUtcNow();
        public string ToolName => "Ledger";
        private JsonArray _calls = [];
        private int _attempt;
        public JsonArray DrainCalls()
        {
            var calls = _calls;
            _calls = [];
            return calls;
        }
        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            _calls.Add(new JsonObject
            {
                ["n"] = JsonSerializer.SerializeToNode(args.GetValueOrDefault("n")),
                ["idempotencyKey"] = ctx.IdempotencyKey,
                ["elapsedSec"] = (time.GetUtcNow() - _started).TotalSeconds
            });
            return answers[Math.Min(++_attempt, answers.Length) - 1] switch
            {
                200 => Task.FromResult<object?>("ok"),
                0 => throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused),
                -1 => throw new InvalidOperationException("unknown"),
                var status => throw new HttpRequestException($"returned {status}", null, (System.Net.HttpStatusCode)status)
            };
        }
    }

    protected virtual OrgFabricEngine CreateRetryEngine(OrgBundle bundle, OrgRuntimeConfig cfg, IOrgToolAdapter ledger,
        IActorStateStore store, TimeProvider time)
        => new(bundle, ProofPolicy.UnsafeUnverified, cfg, [ledger], new AutoRespondRoleTaskHandler(),
            actorStateStore: store, timeProvider: time) { OnErrorLog = _ => { } };

    protected virtual OrgFabricEngine CreateDeliveryEngine(OrgBundle bundle, OrgRuntimeConfig cfg)
        => new(bundle, ProofPolicy.UnsafeUnverified, cfg, [], new AutoRespondRoleTaskHandler());

    private async Task<TckResponse> HandleInternalDeliveryTestAsync(JsonObject p, CancellationToken ct)
    {
        var scenario = p["scenario"]!.GetValue<string>();
        var bundle = OrgBundle.FromManifestJson(p["bundle"]!.ToJsonString(), ProofPolicy.UnsafeUnverified);
        var actorsMap = bundle.Spec.Actors.ToDictionary(a => a.Name, StringComparer.Ordinal);

        async Task<JsonArray> PendingAsync(OrgFabricEngine engine) => new((await engine.ActorStore.LoadAllAsync(actorsMap, ct)
            .ConfigureAwait(false)).SelectMany(e => e.PendingBatches).Select(b => (JsonNode)b.BatchId).ToArray());

        if (scenario == "fenced_cursor")
        {
            var store = new InMemoryActorStateStore();
            var sender = actorsMap["Sender"];
            var state = ActorInstanceState.CreateInitial(sender);
            var env = new OrgEnvelope("env-1", "corr-1", "Client", "Sender", "Start", new Dictionary<string, object?> { ["id"] = "A", ["n"] = 1 });
            var batch = ActorStateCodec.Materialize(
                bundle.Spec.Name, sender, "A", env, bundle.LawSha256, sender.MemoryGroups, state,
                [new AppendMemoryOutbox("AuditLog", "sent-A"), new EmitMessageOutbox("Receiver", "Hop", new Dictionary<string, object?> { ["id"] = "A", ["n"] = 1 })],
                []);
            var serialized = ActorStateCodec.SerializeEntry(new("Sender", "A", state, [batch]));

            await store.CommitAsync("Sender", "A", state, batch, ct).ConfigureAwait(false);
            AssertClaim(await store.TryClaimBatchAsync("Sender", "A", batch.BatchId, "owner-1", TimeSpan.FromSeconds(30), ct).ConfigureAwait(false));
            bool fencedWriteAccepted = await store.TryCheckpointBatchAsync("Sender", "A", batch.BatchId, "owner-1", 1, ct).ConfigureAwait(false);
            bool staleWriteAccepted = await store.TryCheckpointBatchAsync("Sender", "A", batch.BatchId, "owner-stale", 2, ct).ConfigureAwait(false);
            var reloaded = await store.LoadOneAsync("Sender", "A", sender, ct).ConfigureAwait(false);

            return new TckResponse(true, new JsonObject
            {
                ["initialBatch"] = JsonNode.Parse(serialized)!["pending_batches"]![0]!.DeepClone(),
                ["fencedWriteAccepted"] = fencedWriteAccepted,
                ["staleWriteAccepted"] = staleWriteAccepted,
                ["persistedBatch"] = JsonNode.Parse(ActorStateCodec.SerializeEntry(reloaded!))!["pending_batches"]![0]!.DeepClone(),
            });
        }

        if (scenario == "checkpoint_defer_memory_once")
        {
            var delivery = new DeliveryBindingEntry(
                ReceiverWaitMs: 20,
                RetryBackoffMinMs: 20,
                RetryBackoffMaxMs: 100,
                Targets: new Dictionary<string, DeliveryTargetEntry>(StringComparer.Ordinal) { ["Receiver"] = new(MaxConcurrency: 1) });
            var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(), DeliveryBinding: delivery);
            await using var engine = CreateDeliveryEngine(bundle, cfg);

            var heldPermit = await engine.InternalDelivery.AcquireTargetPermitOrDeferAsync("Receiver", isInternal: false, isRetry: false, ct).ConfigureAwait(false);
            int? cursor;
            try
            {
                await engine.SubmitExternalAsync("c-defer", "Client", "Sender", "Start",
                    new Dictionary<string, object?> { ["id"] = "A", ["n"] = 1 }, "env-defer-1", ct).ConfigureAwait(false);
                cursor = (await engine.ActorStore.LoadOneAsync("Sender", "A", actorsMap["Sender"], ct).ConfigureAwait(false))
                    ?.PendingBatches.SingleOrDefault()?.DeliveredThrough;
            }
            finally
            {
                heldPermit?.Dispose();
            }

            await engine.InternalDelivery.WaitForDeferredDeliveriesAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            return new TckResponse(true, new JsonObject
            {
                ["deferredCount"] = engine.InternalDelivery.DeferredCount,
                ["cursorWhileBusy"] = cursor,
                ["memoryAppends"] = JsonSerializer.SerializeToNode(engine.Memory.PeekCanonical("AuditLog")),
                ["receiverHits"] = Convert.ToInt32(engine.GetActorState("Receiver", "A")?["hits"] ?? 0),
                ["pendingBatchIds"] = await PendingAsync(engine).ConfigureAwait(false),
            });
        }

        if (scenario == "max_hops_cycle")
        {
            var delivery = new DeliveryBindingEntry(MaxHops: 3);
            var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(), DeliveryBinding: delivery);
            await using var engine = CreateDeliveryEngine(bundle, cfg);

            await engine.SubmitExternalAsync("c-hops", "Client", "Ping", "Start",
                new Dictionary<string, object?> { ["id"] = "A", ["n"] = 1 }, "env-hops-1", ct).ConfigureAwait(false);
            await engine.InternalDelivery.WaitForDeferredDeliveriesAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            return new TckResponse(true, new JsonObject
            {
                ["events"] = JsonSerializer.SerializeToNode(engine.FlightLog, JsonSerializerOptions.Web),
                ["pingHits"] = Convert.ToInt32(engine.GetActorState("Ping", "A")?["hits"] ?? 0),
                ["pongHits"] = Convert.ToInt32(engine.GetActorState("Pong", "A")?["hits"] ?? 0),
                ["pendingBatchIds"] = await PendingAsync(engine).ConfigureAwait(false),
            });
        }

        if (scenario == "contended_cycle_no_deadlock")
        {
            var delivery = new DeliveryBindingEntry(
                ReceiverWaitMs: 20,
                MaxWaitersPerKey: 2,
                MaxHops: 4,
                RetryBackoffMinMs: 10,
                RetryBackoffMaxMs: 80,
                Targets: new Dictionary<string, DeliveryTargetEntry>(StringComparer.Ordinal)
                {
                    ["Ping"] = new(MaxConcurrency: 1),
                    ["Pong"] = new(MaxConcurrency: 1),
                });
            var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(), DeliveryBinding: delivery);
            await using var engine = CreateDeliveryEngine(bundle, cfg);

            var tasks = Enumerable.Range(0, 6).Select(i =>
                engine.SubmitExternalAsync($"c-cyc-{i}", "Client", "Ping", "Start",
                    new Dictionary<string, object?> { ["id"] = "A", ["n"] = i }, $"env-cyc-{i}", ct));
            await Task.WhenAll(tasks).ConfigureAwait(false);
            await engine.InternalDelivery.WaitForDeferredDeliveriesAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            return new TckResponse(true, new JsonObject
            {
                ["pingHits"] = Convert.ToInt32(engine.GetActorState("Ping", "A")?["hits"] ?? 0),
                ["pongHits"] = Convert.ToInt32(engine.GetActorState("Pong", "A")?["hits"] ?? 0),
                ["pendingBatchIds"] = await PendingAsync(engine).ConfigureAwait(false),
            });
        }

        if (scenario == "stateless_busy_receiver")
        {
            var delivery = new DeliveryBindingEntry(
                ReceiverWaitMs: 20,
                RetryBackoffMinMs: 20,
                RetryBackoffMaxMs: 100,
                Targets: new Dictionary<string, DeliveryTargetEntry>(StringComparer.Ordinal) { ["Receiver"] = new(MaxConcurrency: 1) });
            var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(), DeliveryBinding: delivery);
            await using var engine = CreateDeliveryEngine(bundle, cfg);

            var heldPermit = await engine.InternalDelivery.AcquireTargetPermitOrDeferAsync("Receiver", isInternal: false, isRetry: false, ct).ConfigureAwait(false);
            Task submitted;
            try
            {
                submitted = engine.SubmitExternalAsync("c-relay", "Client", "Front", "Relay", new Dictionary<string, object?> { ["id"] = "A" }, "env-relay-1", ct);
                await Task.Delay(300, ct).ConfigureAwait(false);
            }
            finally
            {
                heldPermit?.Dispose();
            }
            await submitted.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            await engine.InternalDelivery.WaitForDeferredDeliveriesAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            return new TckResponse(true, new JsonObject
            {
                ["deferredCount"] = engine.InternalDelivery.DeferredCount,
                ["memoryAppends"] = JsonSerializer.SerializeToNode(engine.Memory.PeekCanonical("AuditLog")),
                ["receiverHits"] = Convert.ToInt32(engine.GetActorState("Receiver", "A")?["hits"] ?? 0),
                ["pendingBatchIds"] = await PendingAsync(engine).ConfigureAwait(false),
            });
        }

        if (scenario == "busy_stateless_actor")
        {
            var delivery = new DeliveryBindingEntry(
                ReceiverWaitMs: 20,
                RetryBackoffMinMs: 20,
                RetryBackoffMaxMs: 100,
                Targets: new Dictionary<string, DeliveryTargetEntry>(StringComparer.Ordinal) { ["Relayer"] = new(MaxConcurrency: 1) });
            var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(), DeliveryBinding: delivery);
            await using var engine = CreateDeliveryEngine(bundle, cfg);

            JsonNode? appendsWhileBusy;
            using (await engine.InternalDelivery.AcquireTargetPermitOrDeferAsync("Relayer", isInternal: false, isRetry: false, ct).ConfigureAwait(false))
            {
                await engine.SubmitExternalAsync("c-busy", "Client", "Front", "Relay", new Dictionary<string, object?> { ["id"] = "A" }, "env-busy-1", ct)
                    .WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                appendsWhileBusy = JsonSerializer.SerializeToNode(engine.Memory.PeekCanonical("AuditLog"));
            }
            await engine.InternalDelivery.WaitForDeferredDeliveriesAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            return new TckResponse(true, new JsonObject
            {
                ["deferredCount"] = engine.InternalDelivery.DeferredCount,
                ["memoryAppendsWhileBusy"] = appendsWhileBusy,
                ["memoryAppends"] = JsonSerializer.SerializeToNode(engine.Memory.PeekCanonical("AuditLog")),
                ["receiverHits"] = Convert.ToInt32(engine.GetActorState("Receiver", "A")?["hits"] ?? 0),
                ["pendingBatchIds"] = await PendingAsync(engine).ConfigureAwait(false),
            });
        }

        if (scenario == "failed_deliveries")
        {
            var time = new AdjustableTime();
            var store = new InMemoryActorStateStore();
            var answers = p["answers"]!.AsArray().Select(a => a!.GetValue<int>()).ToArray();
            var ledger = new FailingLedger(answers, time);
            var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
            var outputOnly = p["outputOnly"]?.GetValue<bool>() == true;
            var outputAttempts = new JsonArray();
            var started = time.GetUtcNow();
            OrgFabricEngine Start()
            {
                var host = CreateRetryEngine(bundle, cfg, ledger, store, time);
                if (outputOnly)
                    host.DeliverExternalOutput += (_, _) =>
                    {
                        outputAttempts.Add((time.GetUtcNow() - started).TotalSeconds);
                        throw new HttpRequestException("Unavailable", null, System.Net.HttpStatusCode.ServiceUnavailable);
                    };
                return host;
            }
            var engine = Start();
            var warnings = new List<FlightEvent>();
            void RecordWarnings() => warnings.AddRange(engine.FlightLog.Where(e => e.EventKind == "OUTBOX_BATCH_RETRYING"));
            try
            {
                try
                {
                    await engine.SubmitExternalAsync("c-fail", "Client", "Payer", "Start",
                        new Dictionary<string, object?> { ["id"] = "A", ["n"] = outputOnly ? 0 : 1 }, "env-fail-1", ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { }

                var steps = new JsonArray();
                async Task ReportAsync(string? change = null)
                {
                    var batches = (await store.LoadAllAsync(actorsMap, ct).ConfigureAwait(false)).SelectMany(e => e.PendingBatches).ToArray();
                    var batch = batches.FirstOrDefault();
                    steps.Add(new JsonObject
                    {
                        ["toolCalls"] = ledger.DrainCalls(),
                        ["pendingBatchIds"] = new JsonArray([.. batches.Select(b => (JsonNode)b.BatchId)]),
                        ["batchId"] = batch?.BatchId,
                        ["dead"] = batch?.Dead ?? false,
                        ["attempts"] = batch?.Attempts ?? 0,
                        ["deliveredThrough"] = batch?.DeliveredThrough ?? 0,
                        ["nextInSec"] = batch?.NextAttemptAtUtc is { } next ? (next - time.GetUtcNow()).TotalSeconds : null,
                        ["change"] = change
                    });
                }

                await ReportAsync().ConfigureAwait(false);
                foreach (var step in p["steps"]!.AsArray())
                {
                    string? change = null;
                    time.Advance(step!["advanceSec"]?.GetValue<double>() ?? 0);
                    if (step["restart"]?.GetValue<bool>() == true)
                    {
                        RecordWarnings();
                        await engine.DisposeAsync().ConfigureAwait(false);
                        engine = Start();
                    }
                    if (step["followUp"]?.GetValue<bool>() == true)
                        await engine.SubmitExternalAsync("c-follow", "Client", "Payer", "Start",
                            new Dictionary<string, object?> { ["id"] = "A", ["n"] = 3 }, "env-fail-2", ct).ConfigureAwait(false);
                    if (step["operator"]?.GetValue<string>() is { } operation)
                    {
                        var id = (await store.LoadAllAsync(actorsMap, ct).ConfigureAwait(false)).SelectMany(e => e.PendingBatches).Single().BatchId;
                        var result = operation switch
                        {
                            "retry" => await engine.RetryOutboxBatchNowAsync(id, ct: ct).ConfigureAwait(false),
                            "stop" => await engine.StopRetryingOutboxBatchAsync(id, ct: ct).ConfigureAwait(false),
                            "requeue" => await engine.RequeueDeadOutboxBatchAsync(id, confirmed: false, ct: ct).ConfigureAwait(false),
                            "requeue_confirmed" => await engine.RequeueDeadOutboxBatchAsync(id, confirmed: true, ct: ct).ConfigureAwait(false),
                            _ => throw new ArgumentException($"Unknown operation '{operation}'.")
                        };
                        change = JsonNamingPolicy.SnakeCaseLower.ConvertName(result.Change.ToString());
                    }
                    for (var i = 0; i < (step["recoveries"]?.GetValue<int>() ?? 1); i++)
                    {
                        if (i > 0) time.Advance(step["everySec"]!.GetValue<double>());
                        await engine.RecoverPendingOutboxesAsync(ct, isolateFailures: true).ConfigureAwait(false);
                    }
                    await ReportAsync(change).ConfigureAwait(false);
                }
                RecordWarnings();
                return new TckResponse(true, new JsonObject
                {
                    ["steps"] = steps,
                    ["outputAttempts"] = outputAttempts,
                    ["warnings"] = JsonSerializer.SerializeToNode(warnings, JsonSerializerOptions.Web)
                });
            }
            finally { await engine.DisposeAsync().ConfigureAwait(false); }
        }

        if (scenario == "hops_after_role_answer")
        {
            var cfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>(), DeliveryBinding: new DeliveryBindingEntry(MaxHops: 2));
            await using var engine = CreateDeliveryEngine(bundle, cfg);

            await engine.SubmitExternalAsync("c-answer", "Client", "Front", "Review", new Dictionary<string, object?> { ["id"] = "A" }, "env-answer-1", ct).ConfigureAwait(false);
            return new TckResponse(true, new JsonObject
            {
                ["events"] = JsonSerializer.SerializeToNode(engine.FlightLog, JsonSerializerOptions.Web),
                ["rounds"] = Convert.ToInt32(engine.GetActorState("Front", "A")?["rounds"] ?? 0),
                ["pendingBatchIds"] = await PendingAsync(engine).ConfigureAwait(false),
            });
        }

        return new TckResponse(false, null, "UNKNOWN_SCENARIO", $"Unknown internal_delivery_test scenario '{scenario}'");

        static void AssertClaim(bool ok)
        {
            if (!ok) throw new InvalidOperationException("Expected TryClaimBatchAsync to succeed.");
        }
    }

    private static JsonNode SerializeOutbox(OutboxEffect eff) => eff switch
    {
        InvokeIrreversibleToolOutbox irr => new JsonObject { ["kind"] = "irreversible_tool", ["tool"] = irr.ToolName, ["op"] = irr.OpName, ["idempotencyKey"] = irr.IdempotencyKey, ["args"] = JsonSerializer.SerializeToNode(irr.NamedArgs) },
        EmitMessageOutbox em => new JsonObject { ["kind"] = "emit", ["target"] = em.Target, ["msgType"] = em.MsgType },
        RoleTaskOutbox rt => new JsonObject { ["kind"] = "assign_role_task", ["role"] = rt.RoleName, ["task"] = rt.TaskName, ["boundHash"] = rt.BoundHash },
        AppendMemoryOutbox am => new JsonObject { ["kind"] = "append_memory", ["memory"] = am.MemoryName, ["entry"] = am.Entry },
        CurateMemoryOutbox cm => new JsonObject { ["kind"] = "curate_memory", ["memory"] = cm.MemoryName, ["entry"] = cm.Entry },
        EscalateOutbox esc => new JsonObject { ["kind"] = "escalate", ["role"] = esc.RoleName, ["reason"] = esc.Reason },
        ScheduleTimerOutbox st => new JsonObject { ["kind"] = "schedule_timer", ["timerName"] = st.TimerName, ["afterDuration"] = st.AfterDuration, ["everyDuration"] = st.EveryDuration },
        CancelTimerOutbox ct => new JsonObject { ["kind"] = "cancel_timer", ["timerName"] = ct.TimerName },
        ScheduleReminderOutbox sr => new JsonObject { ["kind"] = "schedule_reminder", ["reminderName"] = sr.ReminderName, ["afterDuration"] = sr.AfterDuration, ["everyDuration"] = sr.EveryDuration },
        CancelReminderOutbox cr => new JsonObject { ["kind"] = "cancel_reminder", ["reminderName"] = cr.ReminderName },
        _ => new JsonObject { ["kind"] = eff.GetType().Name }
    };

    private static Dictionary<string, object?> DeserializeMap(JsonObject? obj)
    {
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (obj is null) return dict;
        foreach (var (k, v) in obj) dict[k] = UnwrapNode(v);
        return dict;
    }

    private static object? UnwrapNode(JsonNode? n) => n switch
    {
        null => null,
        JsonValue jv when jv.TryGetValue<bool>(out var b) => b,
        JsonValue jv when jv.TryGetValue<int>(out var i) => i,
        JsonValue jv when jv.TryGetValue<long>(out var l) => l,
        JsonValue jv when jv.TryGetValue<double>(out var d) => d,
        JsonValue jv when jv.TryGetValue<string>(out var s) => s,
        JsonArray ja => ja.Select(UnwrapNode).ToList(),
        JsonObject jo => DeserializeMap(jo),
        _ => n.ToJsonString()
    };
}
