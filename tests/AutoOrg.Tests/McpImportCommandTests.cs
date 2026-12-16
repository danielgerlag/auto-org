using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AutoOrg.Cli;
using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Tests;

public class McpImportCommandTests
{
    [Fact]
    public void Generator_SplitsByAnnotations_MapsTypes_SanitizesIdentifiers_AndParsesAsAorgLib()
    {
        static JsonElement Schema(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }

        var catalog = new McpServerCatalog(
            ServerName: "github-mcp",
            ServerVersion: "2.1.0",
            Tools:
            [
                new McpToolDescriptor(
                    Name: "get-issue",
                    Description: "Fetch an issue\nwith details",
                    InputSchema: Schema("""
                        {
                          "type": "object",
                          "properties": {
                            "repo": { "type": "string" },
                            "number": { "type": "integer" },
                            "include_comments": { "type": "boolean" },
                            "labels": { "type": "array", "items": { "type": "string" } },
                            "from": { "type": ["string", "null"] },
                            "cursor": { "anyOf": [{ "type": "integer" }, { "type": "null" }] },
                            "meta": { "type": "object" }
                          },
                          "required": ["repo", "number", "from"]
                        }
                        """),
                    Annotations: new McpToolAnnotations(ReadOnlyHint: true)),
                new McpToolDescriptor(
                    Name: "create_comment",
                    Description: "Post a comment",
                    InputSchema: Schema("""
                        {
                          "type": "object",
                          "properties": {
                            "body": { "type": "string" },
                            "score": { "type": "number" }
                          },
                          "required": ["body", "score"]
                        }
                        """),
                    Annotations: null),
                new McpToolDescriptor(
                    Name: "delete-repo",
                    Description: "Permanently delete a repository",
                    InputSchema: Schema("""
                        {
                          "type": "object",
                          "properties": {
                            "repo": { "type": "string" }
                          },
                          "required": ["repo"]
                        }
                        """),
                    Annotations: new McpToolAnnotations(DestructiveHint: true))
            ]);

        var sourceBinding = new ToolBindingEntry(
            Backend: "mcp",
            Transport: "http",
            Url: "https://mcp.example.com/v1",
            TimeoutSeconds: 45,
            Headers: new Dictionary<string, string> { ["Authorization"] = "Bearer ${MCP_TOKEN}" });

        var res = McpAorgGenerator.Generate(catalog, sourceBinding, new McpImportOptions(BaseName: "GitHub"));

        Assert.Equal(3, res.TotalServerTools);
        Assert.Equal(3, res.ImportedOps);
        Assert.Equal(3, res.Tools.Count);

        Assert.Equal("GitHubRead", res.Tools[0].Name);
        Assert.Equal(EffectKind.ReadOnly, res.Tools[0].Effect);
        Assert.Equal("get-issue", res.Tools[0].OpMap["get_issue"]);

        Assert.Equal("GitHubMutate", res.Tools[1].Name);
        Assert.Equal(EffectKind.SandboxedMutating, res.Tools[1].Effect);
        Assert.Empty(res.Tools[1].OpMap);

        Assert.Equal("GitHubIrreversible", res.Tools[2].Name);
        Assert.Equal(EffectKind.ExternalIrreversible, res.Tools[2].Effect);
        Assert.Equal("delete-repo", res.Tools[2].OpMap["delete_repo"]);

        Assert.Contains("lib GitHubTools version \"1.0.0\" {", res.AorgSource);
        Assert.Contains("op get_issue(repo: Str, number: Int, include_comments: Option<Bool>, labels: Option<List<Str>>, from_arg: Option<Str>, cursor: Option<Int>, meta: Option<Str>) -> Str", res.AorgSource);
        Assert.Contains("op create_comment(body: Str, score: Float) -> Str", res.AorgSource);
        Assert.Contains("op delete_repo(repo: Str) -> Str", res.AorgSource);

        // Verify generated `.aorg` lib imports and parses cleanly in AorgParser
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-mcp-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var libPath = Path.Combine(dir, "github-tools.aorg");
            var orgPath = Path.Combine(dir, "main.aorg");
            File.WriteAllText(libPath, res.AorgSource);
            File.WriteAllText(orgPath, """
                import "./github-tools.aorg"
                org Consumer version "1.0.0" {
                  msg Ping(id: Id)
                }
                """);

            var parsed = AorgParser.ParseFile(orgPath);
            Assert.Equal(3, parsed.Tools.Count);
            Assert.Contains(parsed.Tools, t => t.Name == "GitHubRead" && t.Effect == EffectKind.ReadOnly);
            Assert.Contains(parsed.Tools, t => t.Name == "GitHubMutate" && t.Effect == EffectKind.SandboxedMutating);
            Assert.Contains(parsed.Tools, t => t.Name == "GitHubIrreversible" && t.Effect == EffectKind.ExternalIrreversible);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }

        // Verify generated TOML bindings parse cleanly via OrgBindingsLoader
        var parsedBindings = OrgBindingsLoader.Parse(res.BindingsToml, new Dictionary<string, string> { ["MCP_TOKEN"] = "secret" });
        Assert.Equal(3, parsedBindings.ToolBindings.Count);
        var readBinding = parsedBindings.ToolBindings["GitHubRead"];
        Assert.Equal("mcp", readBinding.Backend);
        Assert.Equal("http", readBinding.Transport);
        Assert.Equal("https://mcp.example.com/v1", readBinding.Url);
        Assert.Equal(45, readBinding.TimeoutSeconds);
        Assert.Equal("Bearer secret", readBinding.Headers!["Authorization"]);
        Assert.Equal("get-issue", readBinding.OpMap!["get_issue"]);
    }

    [Fact]
    public void Generator_SingleTool_ForcedEffect_Snippet_AndFilters()
    {
        var catalog = new McpServerCatalog(
            "demo",
            "1.0.0",
            [
                new McpToolDescriptor("list_items", null, null, new McpToolAnnotations(ReadOnlyHint: true)),
                new McpToolDescriptor("list_users", null, null, new McpToolAnnotations(ReadOnlyHint: true)),
                new McpToolDescriptor("delete_item", null, null, new McpToolAnnotations(DestructiveHint: true))
            ]);

        var binding = new ToolBindingEntry("mcp", "stdio", Command: "demo-mcp");

        var filtered = McpAorgGenerator.Generate(catalog, binding, new McpImportOptions(
            BaseName: "Demo",
            Snippet: true,
            SingleTool: true,
            ForcedEffect: EffectKind.Pure,
            Include: ["list_*"],
            Exclude: ["list_users"]));

        Assert.Single(filtered.Tools);
        Assert.Equal("Demo", filtered.Tools[0].Name);
        Assert.Equal(EffectKind.Pure, filtered.Tools[0].Effect);
        Assert.Single(filtered.Tools[0].Ops);
        Assert.Equal("list_items", filtered.Tools[0].Ops[0].AorgName);
        Assert.DoesNotContain("lib ", filtered.AorgSource);
        Assert.Contains("tool Demo {", filtered.AorgSource);
    }

    [Fact]
    public async Task Cli_McpImport_HttpServer_PaginatesAndWritesAorgAndBindings()
    {
        await using var server = await TestHttpMcpServer.StartAsync(expectedAuthHeader: "Bearer test-secret");

        var dir = Path.Combine(Path.GetTempPath(), $"aorg-mcp-http-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var outAorg = Path.Combine(dir, "bank-tools.aorg");
            var outToml = Path.Combine(dir, "bank-tools.toml");

            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var exit = await AorgCliRunner.RunAsync(
                [
                    "mcp", "import",
                    "--url", server.EndpointUrl,
                    "--header", "Authorization: Bearer test-secret",
                    "--name", "Bank",
                    "-o", outAorg,
                    "--emit-bindings", outToml
                ],
                stdout, stderr);

            Assert.Equal(0, exit);
            Assert.Equal("", stderr.ToString());
            Assert.True(File.Exists(outAorg));
            Assert.True(File.Exists(outToml));

            var aorgText = await File.ReadAllTextAsync(outAorg);
            Assert.Contains("tool BankRead {", aorgText);
            Assert.Contains("op get_balance(account_id: Str) -> Str", aorgText);
            Assert.Contains("tool BankIrreversible {", aorgText);
            Assert.Contains("op wire_transfer(account_id: Str, amount_cents: Int) -> Str", aorgText);

            var tomlCfg = OrgBindingsLoader.LoadFile(outToml);
            Assert.Contains("BankRead", tomlCfg.ToolBindings.Keys);
            Assert.Contains("BankIrreversible", tomlCfg.ToolBindings.Keys);
            Assert.Equal("wire-transfer", tomlCfg.ToolBindings["BankIrreversible"].OpMap!["wire_transfer"]);
            Assert.Equal("Bearer test-secret", tomlCfg.ToolBindings["BankRead"].Headers!["Authorization"]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Cli_McpImport_FromMcpJson_AndFromBindingsToml_AndJsonOutput()
    {
        await using var server = await TestHttpMcpServer.StartAsync(expectedAuthHeader: null);

        var dir = Path.Combine(Path.GetTempPath(), $"aorg-mcp-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // 1. --mcp-json with VS Code `servers` format
            var mcpJsonPath = Path.Combine(dir, "mcp.json");
            await File.WriteAllTextAsync(mcpJsonPath, $$"""
                {
                  "servers": {
                    "treasury-api": {
                      "url": "{{server.EndpointUrl}}"
                    }
                  }
                }
                """);

            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var exit = await AorgCliRunner.RunAsync(
                ["mcp", "import", "--mcp-json", mcpJsonPath, "--json"],
                stdout, stderr);

            Assert.Equal(0, exit);
            using (var doc = JsonDocument.Parse(stdout.ToString()))
            {
                Assert.Equal("test-http-mcp", doc.RootElement.GetProperty("serverName").GetString());
                Assert.Equal(2, doc.RootElement.GetProperty("importedOps").GetInt32());
                Assert.Contains("lib TreasuryApiTools", doc.RootElement.GetProperty("aorg").GetString());
            }

            // 2. --bindings <toml> --tool <Name>
            var bindingsPath = Path.Combine(dir, "aorg.dev.toml");
            await File.WriteAllTextAsync(bindingsPath, $"""
                [tools.ExistingBank]
                backend = "mcp"
                transport = "http"
                url = "{server.EndpointUrl}"
                timeout_sec = 15
                """);

            stdout = new StringWriter();
            stderr = new StringWriter();
            exit = await AorgCliRunner.RunAsync(
                ["mcp", "import", "--bindings", bindingsPath, "--tool", "ExistingBank", "--single"],
                stdout, stderr);

            Assert.Equal(0, exit);
            Assert.Contains("tool ExistingBank {", stdout.ToString());
            Assert.Contains("op get_balance(account_id: Str) -> Str", stdout.ToString());
            Assert.Contains("op wire_transfer(account_id: Str, amount_cents: Int) -> Str", stdout.ToString());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Cli_McpImport_BindingsAndMcpJson_PreserveEnvPlaceholders_AndTimeout()
    {
        const string envVar = "AORG_TEST_MCP_TOKEN";
        const string secret = "super-secret-value-123";
        var prior = Environment.GetEnvironmentVariable(envVar);
        Environment.SetEnvironmentVariable(envVar, secret);

        await using var server = await TestHttpMcpServer.StartAsync(expectedAuthHeader: $"Bearer {secret}");
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-mcp-sec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // 1. --bindings must expand env vars for live RPC, but keep ${VAR} and timeout_sec in emitted TOML
            var inBindings = Path.Combine(dir, "in.toml");
            var outBindings = Path.Combine(dir, "out.toml");
            await File.WriteAllTextAsync(inBindings, $$"""
                [tools.SecureBank]
                backend = "mcp"
                transport = "http"
                url = "{{server.EndpointUrl}}"
                header.Authorization = "Bearer ${{{envVar}}}"
                timeout_sec = 77
                """);

            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var exit = await AorgCliRunner.RunAsync(
                ["mcp", "import", "--bindings", inBindings, "--tool", "SecureBank", "--emit-bindings", outBindings],
                stdout, stderr);

            Assert.Equal(0, exit);
            var emittedFromBindings = await File.ReadAllTextAsync(outBindings);
            Assert.Contains($"Bearer ${{{envVar}}}", emittedFromBindings);
            Assert.Contains("timeout_sec = 77", emittedFromBindings);
            Assert.DoesNotContain(secret, emittedFromBindings);

            // 2. --mcp-json must expand ${env:VAR} for live RPC, and normalize to ${VAR} in emitted TOML
            var mcpJson = Path.Combine(dir, "mcp.json");
            var outJsonBindings = Path.Combine(dir, "out-json.toml");
            await File.WriteAllTextAsync(mcpJson, $$"""
                {
                  "mcpServers": {
                    "secure-bank": {
                      "url": "{{server.EndpointUrl}}",
                      "headers": {
                        "Authorization": "Bearer ${env:{{envVar}}}"
                      }
                    }
                  }
                }
                """);

            stdout = new StringWriter();
            stderr = new StringWriter();
            exit = await AorgCliRunner.RunAsync(
                ["mcp", "import", "--mcp-json", mcpJson, "--emit-bindings", outJsonBindings],
                stdout, stderr);

            Assert.Equal(0, exit);
            var emittedFromJson = await File.ReadAllTextAsync(outJsonBindings);
            Assert.Contains($"Bearer ${{{envVar}}}", emittedFromJson);
            Assert.DoesNotContain(secret, emittedFromJson);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVar, prior);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Cli_McpImport_HttpServer_SseWithTrailingEvents_AndInitializeError()
    {
        await using var sseServer = await TestHttpMcpServer.StartAsync(expectedAuthHeader: null, useSse: true);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await AorgCliRunner.RunAsync(
            ["mcp", "import", "--url", sseServer.EndpointUrl, "--name", "SseBank"],
            stdout, stderr);

        Assert.Equal(0, exit);
        Assert.Contains("op get_balance(account_id: Str) -> Str", stdout.ToString());
        Assert.True(sseServer.ReceivedInitializedNotification);

        await using var errServer = await TestHttpMcpServer.StartAsync(expectedAuthHeader: null, failInitialize: true);
        stdout = new StringWriter();
        stderr = new StringWriter();
        exit = await AorgCliRunner.RunAsync(
            ["mcp", "import", "--url", errServer.EndpointUrl, "--name", "ErrBank"],
            stdout, stderr);

        Assert.Equal(1, exit);
        Assert.Contains("initialize error", stderr.ToString());
    }

    [Fact]
    public async Task Cli_McpImport_StdioServer_IntrospectsRealProcess()
    {
        var python = FindPythonExecutable();
        if (python is null) return;

        var repoRoot = FindRepoRoot();
        var scriptPath = Path.Combine(repoRoot, "infra", "mcp-servers", "stdio_mcp_server.py");
        Assert.True(File.Exists(scriptPath), $"Expected test stdio MCP server at {scriptPath}");

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await AorgCliRunner.RunAsync(
            ["mcp", "import", "--name", "Catalog", "--", python, scriptPath],
            stdout, stderr);

        Assert.Equal(0, exit);
        Assert.Equal("", stderr.ToString());
        var output = stdout.ToString();
        Assert.Contains("lib CatalogTools version \"1.0.0\" {", output);
        Assert.Contains("tool Catalog {", output);
        Assert.Contains("op lookup_catalog(sku: Str) -> Str", output);
    }

    private static string? FindPythonExecutable()
    {
        foreach (var candidate in new[] { "python3", "python" })
        {
            try
            {
                using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(candidate, "--version")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                });
                if (p is not null && p.WaitForExit(3000) && p.ExitCode == 0)
                    return candidate;
            }
            catch { }
        }
        return null;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "infra", "mcp-servers", "stdio_mcp_server.py")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing infra/mcp-servers/stdio_mcp_server.py.");
    }

    private sealed class TestHttpMcpServer : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        public string EndpointUrl { get; }
        public bool ReceivedInitializedNotification { get; private set; }

        private TestHttpMcpServer(HttpListener listener, string endpointUrl, string? expectedAuthHeader, bool useSse, bool failInitialize)
        {
            _listener = listener;
            EndpointUrl = endpointUrl;
            _loop = Task.Run(() => ServeAsync(expectedAuthHeader, useSse, failInitialize));
        }

        public static Task<TestHttpMcpServer> StartAsync(string? expectedAuthHeader, bool useSse = false, bool failInitialize = false)
        {
            using var sock = new TcpListener(IPAddress.Loopback, 0);
            sock.Start();
            var port = ((IPEndPoint)sock.LocalEndpoint).Port;
            sock.Stop();

            var prefix = $"http://127.0.0.1:{port}/";
            var listener = new HttpListener();
            listener.Prefixes.Add(prefix);
            listener.Start();
            return Task.FromResult(new TestHttpMcpServer(listener, $"{prefix}mcp", expectedAuthHeader, useSse, failInitialize));
        }

        private async Task ServeAsync(string? expectedAuthHeader, bool useSse, bool failInitialize)
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
                catch { break; }

                try
                {
                    if (expectedAuthHeader is not null && ctx.Request.Headers["Authorization"] != expectedAuthHeader)
                    {
                        ctx.Response.StatusCode = 401;
                        ctx.Response.Close();
                        continue;
                    }

                    using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    var body = await reader.ReadToEndAsync().ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    var method = root.GetProperty("method").GetString();

                    if (method == "notifications/initialized")
                    {
                        ReceivedInitializedNotification = true;
                        ctx.Response.StatusCode = 202;
                        ctx.Response.Close();
                        continue;
                    }

                    var id = root.GetProperty("id").GetInt32();

                    object response;
                    if (method == "initialize")
                    {
                        ctx.Response.Headers["Mcp-Session-Id"] = "sess-test-1";
                        response = failInitialize
                            ? new
                            {
                                jsonrpc = "2.0",
                                id,
                                error = new { code = -32600, message = "Unsupported protocol version" }
                            }
                            : new
                            {
                                jsonrpc = "2.0",
                                id,
                                result = new
                                {
                                    protocolVersion = "2024-11-05",
                                    capabilities = new { tools = new { } },
                                    serverInfo = new { name = "test-http-mcp", version = "1.2.3" }
                                }
                            };
                    }
                    else if (method == "tools/list")
                    {
                        string? cursor = root.TryGetProperty("params", out var p)
                            && p.ValueKind == JsonValueKind.Object
                            && p.TryGetProperty("cursor", out var c)
                            && c.ValueKind == JsonValueKind.String
                            ? c.GetString()
                            : null;

                        if (cursor is null)
                        {
                            response = new
                            {
                                jsonrpc = "2.0",
                                id,
                                result = new
                                {
                                    tools = new object[]
                                    {
                                        new
                                        {
                                            name = "get_balance",
                                            description = "Read account balance",
                                            annotations = new { readOnlyHint = true },
                                            inputSchema = new
                                            {
                                                type = "object",
                                                properties = new { account_id = new { type = "string" } },
                                                required = new[] { "account_id" }
                                            }
                                        }
                                    },
                                    nextCursor = "page-2"
                                }
                            };
                        }
                        else
                        {
                            response = new
                            {
                                jsonrpc = "2.0",
                                id,
                                result = new
                                {
                                    tools = new object[]
                                    {
                                        new
                                        {
                                            name = "wire-transfer",
                                            description = "Send irreversible wire transfer",
                                            annotations = new { destructiveHint = true },
                                            inputSchema = new
                                            {
                                                type = "object",
                                                properties = new
                                                {
                                                    account_id = new { type = "string" },
                                                    amount_cents = new { type = "integer" }
                                                },
                                                required = new[] { "account_id", "amount_cents" }
                                            }
                                        }
                                    }
                                }
                            };
                        }
                    }
                    else
                    {
                        response = new { jsonrpc = "2.0", id, result = new { } };
                    }

                    if (useSse)
                    {
                        var jsonStr = JsonSerializer.Serialize(response);
                        var sse = $"event: message\ndata: {jsonStr}\n\nevent: message\ndata: {{\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\"}}\n\ndata: [DONE]\n\n";
                        var sseBytes = Encoding.UTF8.GetBytes(sse);
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "text/event-stream";
                        ctx.Response.ContentLength64 = sseBytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(sseBytes).ConfigureAwait(false);
                        ctx.Response.Close();
                    }
                    else
                    {
                        var json = JsonSerializer.SerializeToUtf8Bytes(response);
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "application/json";
                        ctx.Response.ContentLength64 = json.Length;
                        await ctx.Response.OutputStream.WriteAsync(json).ConfigureAwait(false);
                        ctx.Response.Close();
                    }
                }
                catch
                {
                    try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); _listener.Close(); } catch { }
            try { await _loop.ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }
}
