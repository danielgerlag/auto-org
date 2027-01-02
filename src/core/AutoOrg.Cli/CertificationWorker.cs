using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using AutoOrg.Verify;

namespace AutoOrg.Cli;

internal static class CertificationWorker
{
    internal const string Command = "--internal-certification-worker";

    internal static StdioRuntimeTckAdapter Start(TimeSpan? timeout = null) => new(Self(Command), timeout: timeout);

    internal static string[] Self(string command)
    {
        // A test host is not the CLI. Apphosts (including single-file builds) can relaunch themselves.
        var cli = typeof(CertificationWorker).Assembly;
        var host = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate CLI host.");
        string[] args = Assembly.GetEntryAssembly() != cli
            ? ["dotnet", Path.Combine(AppContext.BaseDirectory, "aorg.dll"), command]
            : Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? [host, Environment.GetCommandLineArgs()[0], command]
                : [host, command];
        return args;
    }

    internal static async Task<int> RunAsync()
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        var output = Console.Out;
        Console.SetOut(Console.Error);
        await using var adapter = new DotNetRuntimeTckAdapter();
        while (await Console.In.ReadLineAsync() is { } line)
        {
            var request = JsonNode.Parse(line)!;
            var response = await adapter.InvokeAsync(request["op"]!.GetValue<string>(), request["params"]!.AsObject());
            var reply = new JsonObject { ["id"] = request["id"]!.DeepClone(), ["ok"] = response.Ok };
            if (response.Ok) reply["result"] = response.Result?.DeepClone();
            else reply["error"] = new JsonObject { ["code"] = response.ErrorCode, ["message"] = response.ErrorMessage };
            await output.WriteLineAsync(reply.ToJsonString());
        }
        return 0;
    }
}
