using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Foundry;
using MiniSoftwareFactory.Contracts;

namespace MiniSoftwareFactory;

/// <summary>
/// Plane 3 (Developer-Owned Leaf Layer):
/// Isolated per-task C# workspace + real `dotnet run` self-test compiler/executor.
/// Implements the Plane 2 Roslyn-generated interfaces (`IWorkspaceSandboxTool`, `ICISuiteRunnerTool`,
/// `IProdDeployerTool`) with ZERO stringly-typed dictionaries or magic argument indices!
/// </summary>
public sealed class DotNetWorkspaceManager
{
    private readonly string _rootDir;
    public ConcurrentDictionary<string, string> DeployedByIdempotencyKey { get; } = new(StringComparer.Ordinal);
    public IEnumerable<string> DeployedHashes => DeployedByIdempotencyKey.Values.Distinct(StringComparer.Ordinal);

    public DotNetWorkspaceManager(string rootDir)
    {
        _rootDir = rootDir;
        Directory.CreateDirectory(_rootDir);
    }

    public string GetTaskDir(string corrId)
    {
        var safe = new string(corrId.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        var dir = Path.Combine(_rootDir, safe);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string ComputeWorkspaceHash(string corrId)
    {
        var solPath = Path.Combine(GetTaskDir(corrId), "Solution.cs");
        if (!File.Exists(solPath)) return "EMPTY_WORKSPACE";
        var bytes = File.ReadAllBytes(solPath);
        return Convert.ToHexString(SHA256.HashData(bytes))[..12].ToLowerInvariant();
    }
}

public sealed class WorkspaceSandboxTool(DotNetWorkspaceManager workspaces) : IWorkspaceSandboxTool
{
    public Task<string> ReadCodeAsync(OrgCallContext ctx, string path, CancellationToken ct = default)
    {
        var fullPath = ResolveSafePath(ctx.CorrelationId, path);
        if (!File.Exists(fullPath)) return Task.FromResult("ERROR: File does not exist yet.");
        return Task.FromResult(File.ReadAllText(fullPath, Encoding.UTF8));
    }

    public Task<string> WriteCodeAsync(OrgCallContext ctx, string path, string content, CancellationToken ct = default)
    {
        var fullPath = ResolveSafePath(ctx.CorrelationId, path);
        File.WriteAllText(fullPath, content, Encoding.UTF8);
        return Task.FromResult($"Wrote {content.Length} chars to {Path.GetFileName(fullPath)}. sha256_12={workspaces.ComputeWorkspaceHash(ctx.CorrelationId)}");
    }

    public Task<string> ComputeHashAsync(OrgCallContext ctx, CancellationToken ct = default)
        => Task.FromResult(workspaces.ComputeWorkspaceHash(ctx.CorrelationId));

    private string ResolveSafePath(string corrId, string path)
    {
        var dir = workspaces.GetTaskDir(corrId);
        var rel = Path.GetFileName(string.IsNullOrWhiteSpace(path) ? "Solution.cs" : path);
        return Path.Combine(dir, rel);
    }
}

public sealed class CISuiteRunnerTool(DotNetWorkspaceManager workspaces) : ICISuiteRunnerTool
{
    public async Task<string> RunDotnetTestsAsync(OrgCallContext ctx, string diffHash, CancellationToken ct = default)
    {
        var actualHash = workspaces.ComputeWorkspaceHash(ctx.CorrelationId);
        if (actualHash == "EMPTY_WORKSPACE")
            return "Failed: Workspace contains no Solution.cs";
        if (!string.Equals(diffHash, actualHash, StringComparison.OrdinalIgnoreCase))
            return $"Failed: Submitted diff_hash '{diffHash}' did not match actual workspace hash '{actualHash}'";

        var dir = workspaces.GetTaskDir(ctx.CorrelationId);
        var csprojPath = Path.Combine(dir, "SandboxHarness.csproj");
        var entryPath = Path.Combine(dir, "HarnessEntry.cs");

        await File.WriteAllTextAsync(csprojPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <TreatWarningsAsErrors>false</TreatWarningsAsErrors>
              </PropertyGroup>
            </Project>
            """, ct);

        await File.WriteAllTextAsync(entryPath, """
            Solution.RunSelfTests();
            Console.WriteLine("ALL_SELF_TESTS_PASSED");
            """, ct);

        var psi = new ProcessStartInfo("dotnet", "run --nologo -v quiet")
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync(ct);
        var stderr = await proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);

        if (proc.ExitCode == 0 && stdout.Contains("ALL_SELF_TESTS_PASSED", StringComparison.Ordinal))
            return "Passed";

        var combinedErr = (stderr + "\n" + stdout).Trim();
        if (combinedErr.Length > 900) combinedErr = combinedErr[..900] + "...";
        return $"Failed: dotnet test harness exit={proc.ExitCode}: {combinedErr}";
    }
}

public sealed class ProdDeployerTool(DotNetWorkspaceManager workspaces) : IProdDeployerTool
{
    public Task<string> DeployProdAsync(OrgCallContext ctx, string diffHash, CancellationToken ct = default)
    {
        // Idempotent external_irreversible Outbox execution keyed by deterministic OrgStepKernel IdempotencyKey!
        var key = ctx.IdempotencyKey ?? $"{ctx.CorrelationId}:{diffHash}";
        if (!workspaces.DeployedByIdempotencyKey.TryAdd(key, diffHash))
            return Task.FromResult($"Idempotent replay ignored for {diffHash} (key={key})");

        return Task.FromResult($"Deployed {diffHash} to Prod (idempotencyKey={key})");
    }
}

public sealed class SimulatedTechLeadHandler(DotNetWorkspaceManager workspaces) : IRoleTaskHandler
{
    public Task<RoleTaskResponse> AssignRoleTaskAsync(RoleTaskRequest request, CancellationToken ct = default)
    {
        var actualHash = workspaces.ComputeWorkspaceHash(request.CorrelationId);
        bool matches = string.Equals(actualHash, request.BoundHash, StringComparison.OrdinalIgnoreCase);
        return Task.FromResult(new RoleTaskResponse(
            new Dictionary<string, object?>
            {
                ["approved"] = matches,
                ["reason"] = matches
                    ? $"Verified cryptographic diff_hash={actualHash} & security posture"
                    : "Hash mismatch at role task gate",
            },
            "danielgerlag@microsoft.com",
            Reason: matches ? $"Verified diff_hash={actualHash}" : "Hash mismatch"));
    }
}
