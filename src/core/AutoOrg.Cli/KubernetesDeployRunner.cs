using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AutoOrg.Cli;

public sealed record KubeProcessResult(int ExitCode, string Stdout, string Stderr);

public interface IKubeProcess
{
    /// <summary>
    /// Runs helm or kubectl. Output is captured, and also streamed to the writers when they are given. <paramref name="input"/>
    /// is what the program reads from its standard input; without it, the program shares ours.
    /// </summary>
    Task<KubeProcessResult> RunAsync(string executable, IReadOnlyList<string> args, TextWriter? stdout, TextWriter? stderr, CancellationToken ct, string? input = null);
}

/// <summary>
/// What to check after a rollout. <paramref name="Port"/> is the public service port. <paramref name="AdminPort"/> is the
/// admin service port when the server runs a separate admin listener, which then serves the admin routes.
/// </summary>
public sealed record KubeVerifyTarget(string Namespace, string Service, int Port, string AdminKey, int? ExpectedPeers, int? AdminPort = null);

public interface IKubeVerifier
{
    /// <summary>Checks the service through a port-forward. Returns false and writes the reason when a check fails.</summary>
    Task<bool> VerifyAsync(KubernetesDeployOptions options, string kubectl, KubeVerifyTarget target, TextWriter stdout, TextWriter stderr, CancellationToken ct);
}

public static partial class KubernetesDeployRunner
{
    private const string BT = "`";

    public static async Task<int> RunAsync(string[] args, bool forceDestroy, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        switch (KubernetesDeploy.Parse(args, forceDestroy))
        {
            case KubernetesDeployParseResult.Help:
                stdout.WriteLine(KubernetesDeploy.Usage);
                return 0;
            case KubernetesDeployParseResult.Error error:
                stderr.WriteLine($"error: {error.Message}");
                return 1;
            case KubernetesDeployParseResult.Ok ok:
                try
                {
                    return await ExecuteAsync(ApplyEnvironment(ok.Options), new SystemKubeProcess(), new PortForwardVerifier(), stdout, stderr, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or UnauthorizedAccessException)
                {
                    stderr.WriteLine($"error: {ex.Message}");
                    return 1;
                }
            default:
                stderr.WriteLine("error: Could not parse deploy arguments.");
                return 1;
        }
    }

    internal static KubernetesDeployOptions ApplyEnvironment(KubernetesDeployOptions options)
    {
        if (options.ModelProvider != "foundry")
            return options;
        return options with
        {
            FoundryEndpoint = options.FoundryEndpoint ?? Environment.GetEnvironmentVariable("FOUNDRY_ENDPOINT"),
            AzureTenantId = options.AzureTenantId ?? Environment.GetEnvironmentVariable("AZURE_TENANT_ID"),
            AzureClientId = options.AzureClientId ?? Environment.GetEnvironmentVariable("AZURE_CLIENT_ID"),
            AzureClientSecret = options.AzureClientSecret ?? Environment.GetEnvironmentVariable("AZURE_CLIENT_SECRET")
        };
    }

    [GeneratedRegex(@"v(\d+)\.(\d+)")]
    private static partial Regex HelmVersion();

    public static bool IsSupportedHelm(string versionOutput)
    {
        var match = HelmVersion().Match(versionOutput);
        if (!match.Success)
            return false;
        var major = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var minor = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        return major > 3 || major == 3 && minor >= 15;
    }

    public static async Task<int> ExecuteAsync(
        KubernetesDeployOptions options,
        IKubeProcess process,
        IKubeVerifier verifier,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        var helm = options.HelmPath ?? "helm";
        var kubectl = options.KubectlPath ?? "kubectl";

        string? orgContent = null;
        string? orgFileName = null;
        if (!options.Destroy && options.OrgPath is not null)
        {
            var prepared = await AwsDeployRunner.PrepareOrgAsync(options.OrgPath, stdout, stderr, ct).ConfigureAwait(false);
            if (prepared.ExitCode != 0)
                return prepared.ExitCode;
            orgContent = Encoding.UTF8.GetString(prepared.Bytes!);
            orgFileName = "org.orgir.json";
        }

        var version = await process.RunAsync(helm, ["version", "--short"], null, null, ct).ConfigureAwait(false);
        if (version.ExitCode != 0 || !IsSupportedHelm(version.Stdout))
        {
            stderr.WriteLine($"error: aorg deploy kubernetes needs Helm 3.15 or later ({helm} reported '{version.Stdout.Trim()}{version.Stderr.Trim()}'). Install it, or pass --helm with its path.");
            return 1;
        }

        var context = options.Context;
        if (context is null)
        {
            var current = await process.RunAsync(kubectl, KubernetesDeployPlanner.Kubectl(options, "config", "current-context"), null, null, ct).ConfigureAwait(false);
            if (current.ExitCode != 0 || string.IsNullOrWhiteSpace(current.Stdout))
            {
                stderr.WriteLine("error: No current kubeconfig context. Pass --context, or select one with " + BT + "kubectl config use-context" + BT + ".");
                return 1;
            }
            context = current.Stdout.Trim();
        }

        var nsResult = await process.RunAsync(kubectl, KubernetesDeployPlanner.Kubectl(options, "get", "namespace", options.Namespace, "-o", "json"), null, null, ct).ConfigureAwait(false);
        var namespaceExists = nsResult.ExitCode == 0;
        if (!namespaceExists && !nsResult.Stderr.Contains("NotFound", StringComparison.OrdinalIgnoreCase) && !nsResult.Stderr.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            stderr.WriteLine($"error: Could not reach the cluster in context {context}: {nsResult.Stderr.Trim()}");
            return 1;
        }
        var releaseExists = namespaceExists
            && (await process.RunAsync(helm, KubernetesDeployPlanner.Helm(options, "status", options.Release, "--namespace", options.Namespace), null, null, ct).ConfigureAwait(false)).ExitCode == 0;

        if (options.Destroy)
            return await DestroyAsync(options, process, helm, kubectl, context, namespaceExists, releaseExists, nsResult.Stdout, stdout, stderr, ct).ConfigureAwait(false);

        var plan = KubernetesDeployPlanner.Build(options, releaseExists, orgContent, orgFileName);
        var workDir = Path.Combine(Path.GetTempPath(), $"aorg-k8s-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            var chartDir = Path.Combine(workDir, "auto-org");
            var chartLabel = WriteChart(options.ChartDir, chartDir);
            stdout.Write(KubernetesDeployPlanner.Format(options, context, releaseExists, chartLabel, plan));

            string? defaultsFile = null;
            if (plan.Defaults.Count > 0)
            {
                defaultsFile = Path.Combine(workDir, "defaults.values.json");
                File.WriteAllText(defaultsFile, plan.Defaults.ToJsonString());
            }

            if (!options.DryRun && !namespaceExists)
            {
                var created = await process.RunAsync(kubectl, KubernetesDeployPlanner.Kubectl(options, "create", "namespace", options.Namespace), stdout, stderr, ct).ConfigureAwait(false);
                if (created.ExitCode != 0)
                    return created.ExitCode;
                var labeled = await process.RunAsync(kubectl, KubernetesDeployPlanner.Kubectl(options, "label", "namespace", options.Namespace,
                    $"{KubernetesDeploy.ManagedByLabel}={KubernetesDeploy.ManagedByValue}", $"{KubernetesDeploy.ReleaseLabel}={options.Release}"), null, stderr, ct).ConfigureAwait(false);
                if (labeled.ExitCode != 0)
                    return labeled.ExitCode;
            }

            var upgrade = KubernetesDeployPlanner.UpgradeArgs(options, chartDir, defaultsFile, releaseExists, namespaceExists);
            var result = await process.RunAsync(helm, upgrade, stdout, stderr, ct, input: plan.Flags.ToJsonString()).ConfigureAwait(false);
            if (result.ExitCode != 0)
                return result.ExitCode;
            if (options.DryRun)
            {
                stdout.WriteLine(namespaceExists
                    ? "dry-run: rendered against the cluster; nothing was installed."
                    : $"dry-run: namespace {options.Namespace} does not exist, so the chart was rendered without the cluster; nothing was created.");
                return 0;
            }

            var valuesResult = await process.RunAsync(helm, KubernetesDeployPlanner.Helm(options, "get", "values", options.Release, "--namespace", options.Namespace, "--all", "--output", "json"), null, null, ct).ConfigureAwait(false);
            if (valuesResult.ExitCode != 0)
            {
                stderr.WriteLine($"error: helm get values failed: {valuesResult.Stderr.Trim()}");
                return 1;
            }
            var values = JsonNode.Parse(valuesResult.Stdout) as JsonObject ?? new JsonObject();
            var fullName = FullName(options.Release, values);
            var secretName = NonEmpty((string?)values["secrets"]?["existingSecret"]) ?? fullName;
            var keyName = NonEmpty((string?)values["secrets"]?["adminApiKeyKey"]) ?? "admin-api-key";
            var servicePort = (int?)values["service"]?["port"] ?? 80;
            var adminPort = (bool?)values["server"]?["adminPort"]?["enabled"] == true ? (int?)values["server"]?["adminPort"]?["port"] ?? 8081 : (int?)null;

            if (!options.NoVerify)
            {
                var secret = await process.RunAsync(kubectl, KubernetesDeployPlanner.Kubectl(options, "get", "secret", secretName, "--namespace", options.Namespace, "-o", $"jsonpath={{.data.{keyName}}}"), null, null, ct).ConfigureAwait(false);
                if (secret.ExitCode != 0 || string.IsNullOrWhiteSpace(secret.Stdout))
                {
                    stderr.WriteLine($"error: Could not read {keyName} from Secret {secretName}.");
                    return 1;
                }
                var adminKey = Encoding.UTF8.GetString(Convert.FromBase64String(secret.Stdout.Trim()));
                var orleans = (string?)values["cluster"]?["mode"] == "orleans";
                var replicas = (int?)values["replicaCount"] ?? 1;
                var target = new KubeVerifyTarget(options.Namespace, fullName, servicePort, adminKey, orleans ? replicas : null, adminPort);
                if (!await verifier.VerifyAsync(options, kubectl, target, stdout, stderr, ct).ConfigureAwait(false))
                    return 1;
            }

            var ingressHost = (bool?)values["ingress"]?["enabled"] == true ? (string?)values["ingress"]?["hosts"]?[0]?["host"] : null;
            var tls = values["ingress"]?["tls"] is JsonArray { Count: > 0 };
            if (ingressHost is not null)
            {
                var baseUrl = $"{(tls ? "https" : "http")}://{ingressHost}";
                stdout.WriteLine($"App URL: {baseUrl}");
                stdout.WriteLine($"Mission Control URL: {baseUrl}/mission");
            }
            else
            {
                stdout.WriteLine($"App: kubectl port-forward -n {options.Namespace} svc/{fullName} 8080:{servicePort}  (then http://localhost:8080/mission)");
            }
            stdout.WriteLine($"Admin API key: kubectl get secret {secretName} -n {options.Namespace} -o jsonpath='{{.data.{keyName}}}' | base64 -d");
            return 0;
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { /* temp chart and defaults */ }
        }
    }

    private static async Task<int> DestroyAsync(
        KubernetesDeployOptions options,
        IKubeProcess process,
        string helm,
        string kubectl,
        string context,
        bool namespaceExists,
        bool releaseExists,
        string namespaceJson,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        var ownsNamespace = false;
        if (namespaceExists && JsonNode.Parse(namespaceJson)?["metadata"]?["labels"] is JsonObject labels)
        {
            ownsNamespace = (string?)labels[KubernetesDeploy.ManagedByLabel] == KubernetesDeploy.ManagedByValue
                && (string?)labels[KubernetesDeploy.ReleaseLabel] == options.Release;
        }
        if (!releaseExists && !ownsNamespace)
        {
            stderr.WriteLine($"error: No release '{options.Release}' in namespace {options.Namespace} (context {context}).");
            return 1;
        }

        var selector = $"app.kubernetes.io/instance={options.Release}";
        var pvcs = await process.RunAsync(kubectl, KubernetesDeployPlanner.Kubectl(options, "get", "pvc", "--namespace", options.Namespace, "-l", selector, "-o", "name"), null, null, ct).ConfigureAwait(false);
        var claims = pvcs.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        stdout.WriteLine($"context: {context}");
        stdout.WriteLine($"namespace: {options.Namespace}");
        stdout.WriteLine($"release: {options.Release}{(releaseExists ? "" : " (already uninstalled)")}");
        stdout.WriteLine(options.KeepVolumes ? $"volumes: keep {claims.Length}" : $"volumes: delete {claims.Length}{(claims.Length > 0 ? " (" + string.Join(", ", claims) + ")" : "")}");
        var keepSecrets = options.KeepVolumes && claims.Length > 0;
        if (keepSecrets)
            stdout.WriteLine("secrets: keep the bundled PostgreSQL password, so a reinstall of this release can open the retained data");

        if (options.DryRun)
        {
            if (ownsNamespace && !options.KeepVolumes)
                stdout.WriteLine($"dry-run: would delete namespace {options.Namespace} when no other release is in it.");
            stdout.WriteLine("dry-run: nothing was deleted.");
            return 0;
        }

        if (releaseExists)
        {
            var uninstall = await process.RunAsync(helm, KubernetesDeployPlanner.Helm(options, "uninstall", options.Release, "--namespace", options.Namespace, "--wait", "--timeout", options.Timeout), stdout, stderr, ct).ConfigureAwait(false);
            if (uninstall.ExitCode != 0)
                return uninstall.ExitCode;
        }

        if (!options.KeepVolumes && claims.Length > 0)
        {
            var deleted = await process.RunAsync(kubectl, KubernetesDeployPlanner.Kubectl(options, "delete", "pvc", "--namespace", options.Namespace, "-l", selector, "--wait=true"), stdout, stderr, ct).ConfigureAwait(false);
            if (deleted.ExitCode != 0)
                return deleted.ExitCode;
        }

        if (!keepSecrets)
        {
            // The chart keeps the bundled PostgreSQL password Secret when the release is uninstalled, because the volume it belongs to is kept too.
            var secrets = await process.RunAsync(kubectl, KubernetesDeployPlanner.Kubectl(options, "delete", "secret", "--namespace", options.Namespace, "-l", selector, "--ignore-not-found"), null, stderr, ct).ConfigureAwait(false);
            if (secrets.ExitCode != 0)
                return secrets.ExitCode;
        }

        if (ownsNamespace && !options.KeepVolumes)
        {
            var others = await process.RunAsync(helm, KubernetesDeployPlanner.Helm(options, "list", "--namespace", options.Namespace, "--all", "--short"), null, null, ct).ConfigureAwait(false);
            if (others.ExitCode == 0 && string.IsNullOrWhiteSpace(others.Stdout))
            {
                var ns = await process.RunAsync(kubectl, KubernetesDeployPlanner.Kubectl(options, "delete", "namespace", options.Namespace, "--wait=true", "--timeout", options.Timeout), stdout, stderr, ct).ConfigureAwait(false);
                if (ns.ExitCode != 0)
                    return ns.ExitCode;
            }
            else
            {
                stdout.WriteLine($"Namespace {options.Namespace} still holds other releases and was left in place.");
            }
        }

        stdout.WriteLine($"Removed release {options.Release} from namespace {options.Namespace}.");
        return 0;
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>The chart's aorg.fullname helper, applied to the release's computed values.</summary>
    public static string FullName(string release, JsonObject values)
    {
        if (NonEmpty((string?)values["fullnameOverride"]) is { } full)
            return KubernetesDeploy.CapFullName(full);
        var name = NonEmpty((string?)values["nameOverride"]) ?? "auto-org";
        return KubernetesDeploy.CapFullName(release.Contains(name, StringComparison.Ordinal) ? release : $"{release}-{name}");
    }


    /// <summary>Copies the chart into the target directory and returns a label for the plan output.</summary>
    public static string WriteChart(string? chartDir, string target)
    {
        Directory.CreateDirectory(target);
        if (!string.IsNullOrWhiteSpace(chartDir))
        {
            if (!File.Exists(Path.Combine(chartDir, "Chart.yaml")))
                throw new InvalidOperationException($"'{chartDir}' is not a Helm chart directory (no Chart.yaml).");
            var root = Path.GetFullPath(chartDir);
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, file);
                var dest = Path.Combine(target, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest);
            }
            return root;
        }

        var count = 0;
        foreach (var (relative, content) in EmbeddedChartFiles())
        {
            var dest = Path.Combine(target, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.WriteAllBytes(dest, content);
            count++;
        }
        if (count == 0)
            throw new InvalidOperationException("The embedded Helm chart was not found.");
        return $"embedded infra/kubernetes/helm/auto-org ({count} files)";
    }

    public static IEnumerable<(string RelativePath, byte[] Content)> EmbeddedChartFiles()
    {
        var asm = typeof(KubernetesDeployRunner).Assembly;
        foreach (var name in asm.GetManifestResourceNames().Order(StringComparer.Ordinal))
        {
            var normalized = name.Replace('\\', '/');
            if (!normalized.StartsWith(KubernetesDeploy.ChartResourcePrefix, StringComparison.Ordinal))
                continue;
            using var stream = asm.GetManifestResourceStream(name)!;
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            yield return (normalized[KubernetesDeploy.ChartResourcePrefix.Length..], buffer.ToArray());
        }
    }
}

public sealed class SystemKubeProcess : IKubeProcess
{
    public async Task<KubeProcessResult> RunAsync(string executable, IReadOnlyList<string> args, TextWriter? stdout, TextWriter? stderr, CancellationToken ct, string? input = null)
    {
        var info = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (input is not null)
        {
            info.RedirectStandardInput = true;
            info.StandardInputEncoding = new UTF8Encoding(false);
        }
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        Process process;
        try
        {
            process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {executable}.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException($"Could not run '{executable}'. Install it, or pass --helm or --kubectl with its path.");
        }
        using (process)
        {
            var outTask = PumpAsync(process.StandardOutput, stdout, ct);
            var errTask = PumpAsync(process.StandardError, stderr, ct);
            if (input is not null)
            {
                // A program that stops before it reads everything explains why in its own output.
                try
                {
                    await process.StandardInput.WriteAsync(input.AsMemory(), ct).ConfigureAwait(false);
                    process.StandardInput.Close();
                }
                catch (IOException) { }
            }
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return new KubeProcessResult(process.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
        }
    }

    private static async Task<string> PumpAsync(StreamReader reader, TextWriter? writer, CancellationToken ct)
    {
        var sb = new StringBuilder();
        string? line;
        while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
        {
            sb.AppendLine(line);
            writer?.WriteLine(line);
        }
        return sb.ToString();
    }
}

/// <summary>
/// Opens kubectl port-forwards to the release's service and checks /healthz on the public port, that a protected
/// route (/openapi.json) answers 401 without the admin API key and 200 with it, and for Orleans that /ring lists
/// every replica. With a separate admin listener, the protected routes are checked on the admin port.
/// </summary>
public sealed partial class PortForwardVerifier : IKubeVerifier
{
    /// <summary>A route that requires the admin API key in every server mode and is served by the admin listener when one exists.</summary>
    public const string ProtectedPath = "/openapi.json";

    [GeneratedRegex(@"Forwarding from 127\.0\.0\.1:(\d+)")]
    private static partial Regex ForwardLine();

    public async Task<bool> VerifyAsync(KubernetesDeployOptions options, string kubectl, KubeVerifyTarget target, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        using var publicForward = await StartForwardAsync(options, kubectl, target, target.Port, ct).ConfigureAwait(false);
        using var adminForward = target.AdminPort is int adminPort
            ? await StartForwardAsync(options, kubectl, target, adminPort, ct).ConfigureAwait(false)
            : null;
        if (publicForward is null || target.AdminPort is not null && adminForward is null)
        {
            stderr.WriteLine("error: kubectl port-forward did not start.");
            return false;
        }
        using var publicHttp = Client(publicForward.LocalPort);
        using var adminHttp = adminForward is null ? null : Client(adminForward.LocalPort);
        return await CheckAsync(publicHttp, adminHttp, target, stdout, stderr, ct).ConfigureAwait(false);
    }

    private static HttpClient Client(int port) => new() { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(15) };

    private sealed class Forward(Process process, int localPort) : IDisposable
    {
        public int LocalPort { get; } = localPort;

        public void Dispose()
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already exited */ }
            process.Dispose();
        }
    }

    private static async Task<Forward?> StartForwardAsync(KubernetesDeployOptions options, string kubectl, KubeVerifyTarget target, int servicePort, CancellationToken ct)
    {
        var info = new ProcessStartInfo(kubectl)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in KubernetesDeployPlanner.Kubectl(options, "port-forward", "--namespace", target.Namespace, $"svc/{target.Service}", $"0:{servicePort}", "--address", "127.0.0.1"))
            info.ArgumentList.Add(arg);
        var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start kubectl port-forward.");
        var portTask = ReadPortAsync(process.StandardOutput, ct);
        var winner = await Task.WhenAny(portTask, Task.Delay(TimeSpan.FromSeconds(30), ct)).ConfigureAwait(false);
        if (winner != portTask || await portTask.ConfigureAwait(false) is not int port)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already exited */ }
            process.Dispose();
            return null;
        }
        _ = process.StandardError.ReadToEndAsync(ct);
        return new Forward(process, port);
    }

    private static async Task<int?> ReadPortAsync(StreamReader reader, CancellationToken ct)
    {
        string? line;
        while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
        {
            var match = ForwardLine().Match(line);
            if (match.Success)
                return int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        }
        return null;
    }

    /// <summary>Runs the checks. <paramref name="adminHttp"/> reaches the admin listener; it is null when there is none, and then <paramref name="publicHttp"/> serves every route.</summary>
    public static async Task<bool> CheckAsync(HttpClient publicHttp, HttpClient? adminHttp, KubeVerifyTarget target, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        var admin = adminHttp ?? publicHttp;
        string? health = null;
        for (var attempt = 0; attempt < 20 && health is null; attempt++)
        {
            try
            {
                using var response = await publicHttp.GetAsync("/healthz", ct).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.OK)
                    health = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { }
            if (health is null)
                await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        }
        if (health is null)
        {
            stderr.WriteLine("error: GET /healthz did not return 200.");
            return false;
        }
        var doc = JsonNode.Parse(health);
        stdout.WriteLine($"check: GET /healthz 200 (mode={doc?["mode"]}, cluster={doc?["cluster"]}, org={doc?["org"]}, pod={doc?["podName"]})");

        using (var anonymous = await admin.GetAsync(ProtectedPath, ct).ConfigureAwait(false))
        {
            if (anonymous.StatusCode != HttpStatusCode.Unauthorized)
            {
                stderr.WriteLine($"error: GET {ProtectedPath} without the admin API key returned {(int)anonymous.StatusCode}, expected 401.");
                return false;
            }
        }
        using (var request = new HttpRequestMessage(HttpMethod.Get, ProtectedPath))
        {
            request.Headers.Add("X-AutoOrg-Api-Key", target.AdminKey);
            using var authorized = await admin.SendAsync(request, ct).ConfigureAwait(false);
            if (authorized.StatusCode == HttpStatusCode.Unauthorized)
            {
                stderr.WriteLine("error: The admin API key from the release Secret was rejected.");
                return false;
            }
            if (authorized.StatusCode != HttpStatusCode.OK)
            {
                stderr.WriteLine($"error: GET {ProtectedPath} with the admin API key returned {(int)authorized.StatusCode}, expected 200.");
                return false;
            }
        }
        stdout.WriteLine("check: admin routes return 401 without the admin API key and accept it");

        if (target.ExpectedPeers is int expected)
        {
            var peers = 0;
            for (var attempt = 0; attempt < 40; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/ring");
                request.Headers.Add("X-AutoOrg-Api-Key", target.AdminKey);
                try
                {
                    using var response = await admin.SendAsync(request, ct).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode && JsonNode.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false))?["peers"] is JsonArray list)
                        peers = list.Count;
                }
                catch (HttpRequestException) { }
                if (peers >= expected)
                    break;
                await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            }
            if (peers < expected)
            {
                stderr.WriteLine($"error: GET /ring lists {peers} of {expected} silos.");
                return false;
            }
            stdout.WriteLine($"check: GET /ring lists {peers} silos");
        }
        return true;
    }
}
