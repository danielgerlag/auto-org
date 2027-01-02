using System.Net;
using System.Net.Sockets;
using AutoOrg.Runtime.Maf;
using System.Text;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Server;
using Microsoft.Extensions.AI;

namespace AutoOrg.Tests;

public sealed class DesktopConnectionsTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"connections-{Guid.NewGuid():N}")).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static readonly OrgSpec WithAgent = AorgParser.Parse("""
        org Sample version "1.0.0"
        msg Ask(id: Id)
        msg Told(id: Id)
        role Lead sla 1h timeout expire
        agent Helper {
          model "careful" turns 2
          receives Ask
          emits Told -> External
          escalates Lead
          "Answer."
        }
        """);

    // ---------------------------------------------------------------- secrets

    [Fact]
    public void Keychain_never_puts_a_value_in_an_argument_and_leaves_nothing_of_a_longer_one()
    {
        var items = new Dictionary<string, string>(StringComparer.Ordinal);
        var arguments = new List<string>();
        (int, string, string) Security(string command, IReadOnlyList<string> args, string? input)
        {
            Assert.Equal("/usr/bin/security", command);
            arguments.AddRange(args);
            var words = input is null ? args : input.TrimEnd('\n').Split(' ');
            string After(string flag) => words[words.ToList().IndexOf(flag) + 1];
            switch (words[0])
            {
                case "add-generic-password":
                    Assert.True(input!.Length < 4096, "security -i reads lines of 4 KB");
                    items[After("-a")] = After("-w");
                    return (0, "", "");
                case "find-generic-password":
                    return items.TryGetValue(After("-a"), out var found) ? (0, found + "\n", "") : (44, "", "not found");
                default:
                    return items.Remove(After("-a")) ? (0, "", "") : (44, "", "not found");
            }
        }
        var store = new KeychainSecretStore("aorg", Security);
        var secret = "käy \"quoted\"\n" + new string('x', 9000);
        store.Set("key", secret);
        Assert.Equal(secret, store.Get("key"));
        Assert.True(items.Count > 1);
        store.Set("key", "short-value");
        Assert.Equal("short-value", store.Get("key"));
        Assert.Single(items);
        store.Delete("key");
        Assert.Null(store.Get("key"));
        Assert.Empty(items);
        Assert.DoesNotContain(arguments, a => a.Contains("short") || a.Contains(Convert.ToBase64String("short-value"u8)));
    }

    [Fact]
    public void Keyring_uses_stdin_and_falls_back_to_a_reported_private_file()
    {
        var file = new FileSecretStore(Path.Combine(_dir, "values.json"));
        var kept = new Dictionary<string, string>();
        var works = new KeyringSecretStore("aorg", file, (_, args, input) =>
        {
            Assert.DoesNotContain("some-long-value", args);
            if (args[0] == "store") kept[args[^1]] = input!;
            return args[0] == "lookup" && kept.TryGetValue(args[^1], out var value) ? (0, value, "") : (0, "", "");
        });
        works.Set("key", "some-long-value");
        Assert.Equal("some-long-value", works.Get("key"));
        Assert.Null(works.Warning);

        var missing = new KeyringSecretStore("aorg", file, (_, _, _) => throw new System.ComponentModel.Win32Exception(2));
        missing.Set("key", "some-long-value");
        Assert.Equal("some-long-value", missing.Get("key"));
        Assert.Contains("No desktop keyring", missing.Warning);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_dir, "values.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_replaced_or_removed_secret_is_not_left_in_an_unfinished_save(bool remove)
    {
        var path = Path.Combine(_dir, "values.json");
        var store = new FileSecretStore(path);
        store.Set("key", "first-long-value");
        var partial = $"{path}.{Guid.NewGuid():N}.tmp";
        File.Copy(path, partial);
        var other = Path.Combine(_dir, $"other.json.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(other, "being saved");

        if (remove) store.Delete("key");
        else store.Set("key", "second-long-value");
        Assert.False(File.Exists(partial));
        Assert.True(File.Exists(other));
        Assert.Equal(remove ? null : "second-long-value", store.Get("key"));

        // A keyring that took over the value leaves none in the file, but an earlier save can still hold it.
        File.WriteAllText(partial, "first-long-value");
        store.Delete("missing");
        Assert.False(File.Exists(partial));
    }

    [Fact]
    public void A_keyring_is_not_changed_when_an_unfinished_save_cannot_be_removed()
    {
        if (!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess) return; // root can delete anything
        var path = Path.Combine(_dir, "values.json");
        var partial = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(partial, "first-long-value");
        var calls = new List<string>();
        var store = new KeyringSecretStore("aorg", new FileSecretStore(path), (_, args, _) => { calls.Add(args[0]); return (0, "second-long-value", ""); });
        using (var open = OperatingSystem.IsWindows() ? new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                var refused = Record.Exception(() => store.Set("key", "second-long-value"));
                Assert.True(refused is IOException or UnauthorizedAccessException, $"{refused}");
            }
            finally { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        }
        Assert.Empty(calls);
        store.Set("key", "second-long-value");
        Assert.Contains("store", calls);
        Assert.False(File.Exists(partial));
    }

    [Fact]
    public void Vault_lists_names_only_and_hides_the_hosts_own()
    {
        var redactor = new SecretRedactor();
        var store = new FileSecretStore(Path.Combine(_dir, "values.json"));
        var vault = new SecretVault(store, new FileHostStore(_dir), redactor);
        vault.Set("mail", "first-long-value");
        vault.Set("model.key", "host-long-value");
        Assert.Equal(["mail"], vault.List().Select(s => s.Name));
        Assert.DoesNotContain("long-value", File.ReadAllText(Path.Combine(_dir, "secrets.json")));
        Assert.Empty(DesktopProfile.SecretNames("x = \"${secret:model.key}\""));
        Assert.Equal("a [secret] b", redactor.Redact("a first-long-value b"));
        foreach (var (name, value) in new[] { ("a.b", "long-enough"), ("", "long-enough"), ("ok", "short"), ("../x", "long-enough") })
            Assert.Throws<ArgumentException>(() => SecretVault.Validate(name, value));

        var restarted = new SecretVault(store, new FileHostStore(_dir), new SecretRedactor());
        Assert.Equal("first-long-value", restarted.Find("mail"));
        restarted.RemoveAll();
        Assert.Null(store.Get("mail"));
        Assert.Null(store.Get("model.key"));
    }

    [Fact]
    public void A_taken_port_is_recognized_however_the_system_reports_it()
    {
        var taken = new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.AddressAlreadyInUse);
        Assert.True(DesktopHost.IsPortTaken(taken));
        Assert.True(DesktopHost.IsPortTaken(new IOException("Failed to bind", new Microsoft.AspNetCore.Connections.AddressInUseException("in use", taken))));
        Assert.False(DesktopHost.IsPortTaken(new IOException("Disk full")));
    }

    [Fact]
    public void Replacing_a_secret_always_moves_its_time_forward()
    {
        var vault = new SecretVault(new FileSecretStore(Path.Combine(_dir, "values.json")), new FileHostStore(_dir), new SecretRedactor());
        var last = DateTimeOffset.MinValue;
        for (var i = 0; i < 200; i++)
        {
            vault.Set("key", $"value-number-{i}");
            var now = vault.UpdatedAt("key")!.Value;
            Assert.True(now > last);
            last = now;
        }
    }

    [Fact]
    public void A_model_failure_keeps_its_status_when_a_secret_is_masked()
    {
        var redactor = new SecretRedactor();
        redactor.Add("model-key-1", "model");
        var limited = redactor.Redact(new System.ClientModel.ClientResultException("model-key-1 is over its limit",
            new StubResponse(429, new() { ["Retry-After"] = "7", ["x-echo"] = "model-key-1" })));
        Assert.Equal("[secret] is over its limit", limited.Message);
        Assert.DoesNotContain("model-key-1", limited.ToString(), StringComparison.Ordinal);
        Assert.Null(limited.InnerException);
        var kept = Assert.IsAssignableFrom<AutoOrg.Runtime.Maf.ITransientModelError>(limited);
        Assert.Equal((429, true, TimeSpan.FromSeconds(7)), (kept.StatusCode, kept.IsTransient, kept.RetryAfter));

        var rejected = Assert.IsAssignableFrom<AutoOrg.Runtime.Maf.ITransientModelError>(redactor.Redact(
            new System.ClientModel.ClientResultException("model-key-1 is not valid", new StubResponse(401, []))));
        Assert.Equal((401, false, (TimeSpan?)null), (rejected.StatusCode, rejected.IsTransient, rejected.RetryAfter));

        var throttled = Assert.IsAssignableFrom<AutoOrg.Runtime.Maf.ITransientModelError>(redactor.Redact(
            new AutoOrg.Runtime.Bedrock.BedrockConverseException("Throttling-model-key-1", "model-key-1 is over its limit", contentFiltered: false, isTransient: true)));
        Assert.Equal(("Throttling-[secret]", true), (throttled.ErrorCode, throttled.IsTransient));
        Assert.DoesNotContain("model-key-1", throttled.ToString(), StringComparison.Ordinal);
    }

    private sealed class StubResponse(int status, Dictionary<string, string> headers) : System.ClientModel.Primitives.PipelineResponse
    {
        public override int Status => status;
        public override string ReasonPhrase => "";
        public override Stream? ContentStream { get; set; }
        public override BinaryData Content => BinaryData.FromString("");
        protected override System.ClientModel.Primitives.PipelineResponseHeaders HeadersCore { get; } = new StubHeaders(headers);
        public override BinaryData BufferContent(CancellationToken cancellationToken = default) => Content;
        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Content);
        public override void Dispose() { }
    }

    private sealed class StubHeaders(Dictionary<string, string> headers) : System.ClientModel.Primitives.PipelineResponseHeaders
    {
        public override IEnumerator<KeyValuePair<string, string>> GetEnumerator() => headers.GetEnumerator();
        public override bool TryGetValue(string name, out string? value) => headers.TryGetValue(name, out value);
        public override bool TryGetValues(string name, out IEnumerable<string>? values)
        {
            values = headers.TryGetValue(name, out var value) ? [value] : null;
            return values is not null;
        }
    }

    [Fact]
    public void An_organization_masks_only_the_secrets_it_uses()
    {
        var redactor = new SecretRedactor();
        var own = redactor.For(new HashSet<string> { "bank" });
        redactor.Add("not approved", "planted");
        redactor.Add("bank-key-1", "bank");
        Assert.Equal("[secret]: not approved", own.Redact("bank-key-1: not approved"));
        for (var i = 0; i < 1000; i++) redactor.Add($"flooding-{i}", "planted");
        redactor.Add("bank-key-2", "bank");
        Assert.Equal("[secret] [secret]", own.Redact("bank-key-1 bank-key-2"));
        Assert.Equal("[secret]", redactor.Redact("bank-key-1"));
    }

    [Fact]
    public void A_secret_in_the_key_of_a_tool_call_is_masked()
    {
        var redactor = new SecretRedactor();
        redactor.Add("bank:private/key%77");
        Assert.Equal("Desk:Gate:[secret]:m1:1", redactor.Redact($"Desk:Gate:{OrgStepKernel.EscapeKeyPart("bank:private/key%77")}:m1:1"));
    }

    [Fact]
    public async Task Answers_hide_a_secret_split_over_writes_and_keep_their_length()
    {
        const string secret = "sk-secret-value";
        var redactor = new SecretRedactor();
        redactor.Add(secret);
        var text = $"a sk- b {secret} c sk-secret sk-sec{secret}!sk-secret-valu";
        foreach (var size in new[] { 1, 3, 7, 1000 })
        {
            var sent = new MemoryStream();
            await using (var stream = redactor.WrapResponse(sent))
            {
                foreach (var chunk in Encoding.UTF8.GetBytes(text).Chunk(size)) await stream.WriteAsync(chunk);
                await stream.FinishAsync();
            }
            Assert.Equal(text.Replace(secret, new string('*', secret.Length)), Encoding.UTF8.GetString(sent.ToArray()));
        }
    }

    [Fact]
    public async Task A_failing_tool_loses_the_secret_but_keeps_the_status_that_decides_retries()
    {
        var redactor = new SecretRedactor();
        redactor.Add("very-secret-value");
        var tool = new RedactedTool(new Failing(new HttpRequestException("503 for Bearer very-secret-value", null, HttpStatusCode.ServiceUnavailable)), redactor);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => tool.InvokeAsync("op", new OrgCallContext("c", "Desk"), new Dictionary<string, object?>()));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.DoesNotContain("very-secret-value", error.ToString());
    }

    private sealed class Failing(Exception error) : IOrgToolAdapter
    {
        public string ToolName => "T";
        public Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default) => throw error;
    }

    [Fact]
    public void A_draft_never_gets_a_model_harness_with_its_own_tools()
    {
        var profile = new DesktopProfile(Path.Combine(_dir, "home"), 47999, _ => "resolved");
        const string bindings = """
            [models.tiers.careful]
            provider = "copilot_sdk"
            deployment = "any"
            allow_builtin_tools = ["bash"]
            [models.tiers.plain]
            provider = "bedrock"
            deployment = "any"
            allow_builtin_tools = ["bash"]
            """;
        var draft = new OrgDeploymentRecord("sample", 1, "active", "Sample", "1", "", "", "", "", bindings, DateTimeOffset.UtcNow) { ToolMode = OrgDeploymentRecord.DraftMode };
        var tiers = profile.EffectiveBindings(draft, WithAgent).ModelTiers;
        Assert.DoesNotContain("careful", tiers.Keys);
        Assert.Null(tiers["plain"].AllowBuiltinTools);
        Assert.Equal("copilot_sdk", profile.EffectiveBindings(draft with { ToolMode = OrgDeploymentRecord.LiveMode }, WithAgent).ModelTiers["careful"].Provider);
    }

    // ---------------------------------------------------------------- spending

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public int Hours { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.CreateCustomTimeZone($"t{Hours}", TimeSpan.FromHours(Hours), null, null);
    }

    [Fact]
    public async Task Making_more_drafts_does_not_buy_more_spending()
    {
        var store = new FileHostStore(_dir);
        var meter = new SpendMeter(store, TimeProvider.System);
        foreach (var org in new[] { "d1", "d2" }) (await meter.ReserveAsync(org, "1", 2m, default, draft: true)).Settle(2m);
        var running = await meter.ReserveAsync("d3", "1", 1m, default, draft: true);
        var waits = meter.ReserveAsync("d4", "1", 1m, default, draft: true);
        Assert.False(waits.IsCompleted);
        running.Settle(1m);
        await Assert.ThrowsAsync<SpendLimitException>(() => waits);

        var restarted = new SpendMeter(store, TimeProvider.System);
        await Assert.ThrowsAsync<SpendLimitException>(() => restarted.ReserveAsync("d5", "1", 0.5m, default, draft: true));
        Assert.True(restarted.For("d5", "1", draft: true).Reached);
        (await restarted.ReserveAsync("live", "1", 2m, default)).Settle(2m);
        restarted.SetLimit("d5", "1", 10m);
        (await restarted.ReserveAsync("d5", "1", 6m, default, draft: true)).Settle(6m);
    }

    [Fact]
    public async Task Spending_resets_with_the_local_day_and_an_interrupted_call_counts()
    {
        var time = new Clock { Now = new(2026, 3, 1, 22, 0, 0, TimeSpan.Zero), Hours = 1 };
        var store = new FileHostStore(_dir);
        var meter = new SpendMeter(store, time);
        (await meter.ReserveAsync("a", "1", 1.5m, default)).Settle(0.4m);
        var late = await meter.ReserveAsync("a", "1", 1.5m, default);
        Assert.Equal(1.9m, meter.For("a", "1").TodayUsd);
        await Assert.ThrowsAsync<SpendLimitException>(() => meter.ReserveAsync("a", "1", 1.7m, default));
        Assert.False(meter.For("b", "1").Reached);

        // As after a crash: the call may have been billed.
        var restarted = new SpendMeter(store, time);
        Assert.Equal((1.9m, true), (restarted.For("a", "1").TodayUsd, restarted.For("a", "1").Reached));

        time.Now += TimeSpan.FromHours(1.5);
        Assert.Equal((0m, false), (meter.For("a", "1").TodayUsd, meter.For("a", "1").Reached));
        late.Settle(1m);
        Assert.Equal(0m, meter.For("a", "1").TodayUsd);
        Assert.Equal(0m, new SpendMeter(store, time).For("a", "1").TodayUsd);

        time.Hours = -8;
        (await meter.ReserveAsync("a", "1", 1m, default)).Settle(1m);
        Assert.Equal(1m, new SpendMeter(store, time).For("a", "1").TodayUsd);
    }

    [Fact]
    public async Task A_call_waits_for_the_ones_running_and_never_passes_the_limit()
    {
        var meter = new SpendMeter(new FileHostStore(_dir), TimeProvider.System);
        meter.SetLimit("a", "1", 1m);
        var first = await meter.ReserveAsync("a", "1", 0.8m, default);
        var second = meter.ReserveAsync("a", "1", 0.8m, default);
        Assert.False(second.IsCompleted);
        first.Settle(0.1m);
        (await second.WaitAsync(TimeSpan.FromSeconds(5))).Settle(null);
        Assert.Equal(0.9m, meter.For("a", "1").TodayUsd);
        await Assert.ThrowsAsync<SpendLimitException>(() => meter.ReserveAsync("a", "1", 0.2m, default));
        Assert.Equal(SpendMeter.DefaultDailyUsd, meter.LimitFor("a", "2"));
    }

    [Fact]
    public void Prices_count_cache_writes_long_inputs_and_skip_unknown_ones()
    {
        var prices = ModelPrices.Parse("""
            {"data":[
              {"id":"a","pricing":{"prompt":"0.000002","completion":"0.00001","input_cache_write":"0.0000025","request":"0.01",
                "overrides":[{"min_prompt_tokens":1000,"prompt":"0.000004","completion":"0.000015"}]}},
              {"id":"routed","pricing":{"prompt":"-1","completion":"-1"}}]}
            """);
        Assert.Equal(["a"], prices.Keys);
        Assert.Equal(0.01m + (100 * 2.5m + 100 * 10m) / 1_000_000, prices["a"].Cost(100, 100, 1));
        Assert.Equal(0.01m + (1000 * 4m + 100 * 15m) / 1_000_000, prices["a"].Cost(1000, 100, 1));
    }

    [Fact]
    public async Task An_unknown_price_is_high_and_bindings_can_only_raise_it()
    {
        var prices = new ModelPrices(() => new ModelConnection("api_key", "https://x.example", "mine", null, default, 1, 2), "http://127.0.0.1:9/");
        Assert.Equal(ModelPrices.Assumed, await prices.ForAsync("foundry", "m", 0.001, 0.001, default));
        Assert.Equal(99, (await prices.ForAsync("foundry", "m", 0, 99, default)).Output);
        // An organization's own account isn't billed at the price someone gave the shared connection.
        Assert.Equal(ModelPrices.Assumed, await prices.ForAsync("openrouter", "mine", 0, 0, default, new Dictionary<string, string> { ["api_key"] = "own" }));
        Assert.Equal((1m, 2m, true), await prices.ForAsync("openrouter", "mine", 0, 0, default) is var own ? (own.Input, own.Output, own.Known) : default);
    }

    [Fact]
    public void The_most_a_request_can_be_covers_everything_sent()
    {
        ChatMessage[] messages =
        [
            new(ChatRole.User, "héllo"),
            new(ChatRole.Assistant, [new FunctionCallContent("1", "f", new Dictionary<string, object?> { ["x"] = new string('y', 500) })]),
            new(ChatRole.Tool, [new FunctionResultContent("1", new string('z', 700)), new DataContent(new byte[10], "image/png")])
        ];
        var bare = MeteredModelDriver.MostInputTokens([], null);
        Assert.True(MeteredModelDriver.MostInputTokens(messages, new ChatOptions { Instructions = new string('i', 300) }) - bare > 6 + 500 + 700 + 16_000 + 300);
    }

    // ---------------------------------------------------------------- model

    [Fact]
    public void The_connection_fills_in_tiers_but_never_mixes_its_key_into_other_settings()
    {
        var model = Connected(new ModelConnection(ModelConnections.OpenRouter, "https://openrouter.ai/api/v1", "agent-model", "judge-model", default));
        OrgRuntimeConfig Config(string toml) => OrgRuntimeConfig.FromParsed(model.ApplyTo(OrgBindingsLoader.Parse(toml), WithAgent), WithAgent, null);

        var plain = Config("");
        Assert.True(plain.TryResolveModelTier("careful", out var tier));
        Assert.Equal(("openrouter", "agent-model"), (tier.Provider, tier.Deployment));
        Assert.Equal("the-connected-key", plain.ProviderValue("openrouter", "api_key"));

        var elsewhere = Config("[openrouter]\nendpoint = \"https://elsewhere.example\"\n");
        Assert.Null(elsewhere.ProviderValue("openrouter", "api_key"));

        var own = Config("[models.tiers.careful]\nprovider = \"openrouter\"\ndeployment = \"chosen\"\n");
        Assert.True(own.TryResolveModelTier("careful", out tier));
        Assert.Equal("chosen", tier.Deployment);
        Assert.True(own.TryResolveModelTier("other", out tier));
        Assert.Equal("agent-model", tier.Deployment);

        var fallback = Config("[models.tiers.default]\nprovider = \"foundry\"\ndeployment = \"house\"\n");
        Assert.True(fallback.TryResolveModelTier("careful", out tier));
        Assert.Equal("house", tier.Deployment);
        Assert.False(model.ServesOrg(WithAgent, OrgBindingsLoader.Parse("[models.tiers.default]\nprovider = \"foundry\"\ndeployment = \"house\"\n")));
        Assert.True(model.ServesOrg(WithAgent, null));

        Assert.Contains("can't be limited", model.ProblemFor(WithAgent, Config("[models.tiers.careful]\nprovider = \"copilot_sdk\"\ndeployment = \"x\"\n")));
    }

    private class ExampleDriver(string endpoint) : IModelKeyConnectionProvider
    {
        public string Name => "example";
        public string DefaultEndpoint => endpoint;
        public ModelKeyForm KeyForm => new("Example", "small", "judge");
        public HttpRequestMessage Probe(string address, bool defaultService) => new(HttpMethod.Get, address + "/models");
        public IOrgModelDriver Create(OrgRuntimeConfig config) => throw new NotSupportedException();
        public IOrgModelDriver Create(OrgRuntimeConfig config, HttpClient outbound) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Plugin_key_form_obeys_host_policy_and_uses_the_registered_endpoint()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var endpoint = $"http://{server.LocalEndpoint}";
        var plugins = new AutoOrg.Plugin.Abstractions.ServerProviders();
        plugins.RegisterModel(new ExampleDriver(endpoint));
        var store = new FileHostStore(_dir);
        var vault = new SecretVault(new FileSecretStore(Path.Combine(_dir, "keys.json")), store, new SecretRedactor());
        ModelConnections Connections(string exports) => new(store, vault, endpoint, OutboundHttp.ForDesktop,
            false, plugins, HostedPluginPolicy.Create(plugins, exports));
        var request = new ModelConnectionRequest("example", "example-test-key", "https://ignored.example", null, null, null, null);
        var denied = Connections("none");
        Assert.Empty(denied.KeyForms);
        await Assert.ThrowsAsync<OrgBindingsValidationException>(() => denied.ConnectAsync(request, _ => throw new Exception(), default));
        var allowed = Connections("model:example");
        Assert.Single(allowed.KeyForms);
        Assert.False(allowed.OffersOpenRouter);
        Assert.True(allowed.ServesOrg(WithAgent, OrgBindingsLoader.Parse("[models.tiers.careful]\nprovider = \"example\"\ndeployment = \"chosen\"")));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var connect = allowed.ConnectAsync(request, save =>
        {
            Assert.Null(allowed.Current);
            save();
            return Task.CompletedTask;
        }, limit.Token);
        using var client = await server.AcceptTcpClientAsync(limit.Token);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream);
        Assert.Equal("GET /models HTTP/1.1", await reader.ReadLineAsync(limit.Token));
        while (await reader.ReadLineAsync(limit.Token) is { Length: > 0 }) { }
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), limit.Token);
        await connect;
        var saved = Connections("model:example").Current!;
        Assert.Equal(("example", "Example", endpoint, "small", "judge"),
            (saved.Driver, saved.Label, saved.Endpoint, saved.AgentModel, saved.JudgeModel));
        Assert.Equal("example-test-key", allowed.ApplyTo(OrgBindingsLoader.Parse(""), WithAgent).Providers["example"]["api_key"]);
        Assert.False(denied.ApplyTo(OrgBindingsLoader.Parse(""), WithAgent).Providers.ContainsKey("example"));
    }

    private sealed class ConfiguredDriver(string endpoint, ModelKeyHeader header = ModelKeyHeader.XApiKey)
        : ExampleDriver(endpoint), IModelConfiguredConnectionProvider
    {
        public string? ProbeOrigin { get; init; }
        public ModelKeyHeader KeyHeader => header;
        public IReadOnlyList<ModelConnectionSetting> Settings { get; init; } =
            [new("region", "Region", ["east", "west"]), new("deployment", "Deployment", ["main", "backup"])];
        public HttpRequestMessage Probe(string address, IReadOnlyDictionary<string, string> settings)
        {
            Assert.Equal(2, settings.Count);
            return new(HttpMethod.Get, $"{ProbeOrigin ?? address}/{settings["region"]}/{settings["deployment"]}");
        }
    }

    private ModelConnections Configured(ConfiguredDriver driver)
    {
        var plugins = new AutoOrg.Plugin.Abstractions.ServerProviders();
        plugins.RegisterModel(driver);
        var store = new FileHostStore(_dir);
        var vault = new SecretVault(new FileSecretStore(Path.Combine(_dir, "keys.json")), store, new SecretRedactor());
        return new(store, vault, "http://localhost:1", OutboundHttp.ForDesktop, false, plugins,
            HostedPluginPolicy.Create(plugins, "model:example"));
    }

    [Theory]
    [InlineData(ModelKeyHeader.Bearer, "Authorization: Bearer example-test-key")]
    [InlineData(ModelKeyHeader.ApiKey, "api-key: example-test-key")]
    [InlineData(ModelKeyHeader.XApiKey, "x-api-key: example-test-key")]
    [InlineData(ModelKeyHeader.SubscriptionKey, "Ocp-Apim-Subscription-Key: example-test-key")]
    public async Task Configured_connection_probes_and_restores_only_selected_public_settings(ModelKeyHeader header, string expected)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var endpoint = $"http://{server.LocalEndpoint}";
        var driver = new ConfiguredDriver(endpoint, header);
        var connections = Configured(driver);
        var settings = new Dictionary<string, string> { ["region"] = "west", ["deployment"] = "main" };
        var request = new ModelConnectionRequest("example", "example-test-key", null, null, null, null, null, settings);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var connect = connections.ConnectAsync(request, save =>
        {
            Assert.Null(connections.Current);
            save();
            return Task.CompletedTask;
        }, limit.Token);
        using var client = await server.AcceptTcpClientAsync(limit.Token);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream);
        Assert.Equal("GET /west/main HTTP/1.1", await reader.ReadLineAsync(limit.Token));
        var headers = new List<string>();
        while (await reader.ReadLineAsync(limit.Token) is { Length: > 0 } line) headers.Add(line);
        Assert.Equal(expected, Assert.Single(headers, line => line.Contains("example-test-key")), ignoreCase: true);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), limit.Token);
        await connect;

        var restored = Configured(driver);
        Assert.DoesNotContain("example-test-key", File.ReadAllText(Path.Combine(_dir, "model.json")));
        Assert.DoesNotContain("example-test-key", System.Text.Json.JsonSerializer.Serialize(restored.KeyForms));
        var config = restored.ApplyTo(OrgBindingsLoader.Parse(""), WithAgent);
        Assert.Equal("example-test-key", config.Providers["example"]["api_key"]);
        Assert.Equal("west", config.Providers["example"]["region"]);
        Assert.Equal("main", config.Providers["example"]["deployment"]);
        var own = OrgBindingsLoader.Parse("") with
        {
            Providers = new Dictionary<string, IReadOnlyDictionary<string, string>>
            {
                ["example"] = new Dictionary<string, string> { ["endpoint"] = "https://own.example" }
            }
        };
        Assert.Single(restored.ApplyTo(own, WithAgent).Providers["example"]);
        var changed = Configured(new ConfiguredDriver(endpoint, header) { Settings = [] });
        Assert.False(changed.ApplyTo(OrgBindingsLoader.Parse(""), WithAgent).Providers.ContainsKey("example"));
    }

    [Fact]
    public async Task Configured_connection_rejects_undeclared_missing_or_invalid_selections_before_probing()
    {
        const string endpoint = "https://example.com";
        Assert.Throws<InvalidOperationException>(() => Configured(new ConfiguredDriver(endpoint)
            { Settings = [new("endpoint", "URL", [endpoint])] }));
        var connection = Configured(new ConfiguredDriver(endpoint));
        foreach (var settings in new Dictionary<string, string>[]
        {
            new() { ["region"] = "west" },
            new() { ["region"] = "unknown", ["deployment"] = "main" },
            new() { ["region"] = "west", ["deployment"] = "main", ["api_key"] = "unregistered" }
        })
        {
            var request = new ModelConnectionRequest("example", "example-test-key", null, null, null, null, null, settings);
            await Assert.ThrowsAsync<ArgumentException>(() => connection.ConnectAsync(request, _ => throw new Exception(), default));
        }
        Assert.Null(connection.Current);
    }

    [Fact]
    public async Task Configured_probe_must_stay_at_the_registered_origin()
    {
        var connection = Configured(new ConfiguredDriver("https://example.com") { ProbeOrigin = "https://other.example" });
        var request = new ModelConnectionRequest("example", "example-test-key", null, null, null, null, null,
            new Dictionary<string, string> { ["region"] = "east", ["deployment"] = "main" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => connection.ConnectAsync(request, _ => throw new Exception(), default));
        Assert.Null(connection.Current);
    }

    [Fact]
    public void Changing_a_connection_setting_changes_the_approval_stamp()
    {
        var profile = new DesktopProfile(_dir, 47999, null, new FileSecretStore(Path.Combine(_dir, "keys.json")));
        var org = new OrgDeploymentRecord("org", 1, "active", "Example", "1", "", "", "", "", null, default);
        string Stamp(string region)
        {
            profile.Owner.Store.Update<ModelConnection>("model", _ => new("example", "https://example.com", "small", null,
                default, Settings: new Dictionary<string, string> { ["region"] = region }));
            return profile.Owner.Connections.ApprovalStamp(org, WithAgent);
        }
        Assert.NotEqual(Stamp("west"), Stamp("east"));
    }

    private ModelConnections Connected(ModelConnection connection)
    {
        DesktopFiles.WritePrivateJson(Path.Combine(_dir, "model.json"), connection);
        var vault = new SecretVault(new FileSecretStore(Path.Combine(_dir, "values.json")), new FileHostStore(_dir), new SecretRedactor());
        vault.Set(ModelConnections.SecretName, "the-connected-key");
        return new ModelConnections(new FileHostStore(_dir), vault, "http://localhost:1", OutboundHttp.ForDesktop, testing: false);
    }

    // ---------------------------------------------------------------- outside addresses

    [Theory]
    [InlineData("169.254.169.254", true)]
    [InlineData("::ffff:169.254.169.254", true)]
    [InlineData("64:ff9b::a9fe:a9fe", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd00:ec2::254", true)]
    [InlineData("100.100.100.200", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("::", true)]
    [InlineData("224.0.0.1", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("192.168.1.10", false)]
    [InlineData("93.184.215.14", false)]
    public void Internal_addresses_are_blocked(string address, bool blocked) => Assert.Equal(blocked, OutboundHttp.IsBlocked(IPAddress.Parse(address)));

    [Theory]
    [InlineData("https://example.com/mcp", true)]
    [InlineData("http://localhost:8080/mcp", true)]
    [InlineData("http://127.0.0.1/mcp", true)]
    [InlineData("http://example.com/mcp", false)]
    [InlineData("http://192.168.1.10/mcp", false)]
    [InlineData("https://2852039166/mcp", false)]
    [InlineData("https://name:pass@example.com/", false)]
    [InlineData("ftp://example.com/", false)]
    public void Only_encrypted_or_local_addresses_are_used(string url, bool allowed)
    {
        var error = Record.Exception(() => OutboundHttp.ForDesktop.Check(new Uri(url)));
        Assert.Equal(allowed, error is null);
    }

    [Fact]
    public void Without_a_templates_folder_there_are_none() => Assert.Empty(DesktopTemplates.Load(typeof(DesktopConnectionsTests).Assembly));
}
