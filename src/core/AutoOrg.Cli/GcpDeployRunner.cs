using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Apis.Auth.OAuth2;

namespace AutoOrg.Cli;

public interface IGcpCloud
{
    Task<bool> BucketExistsAsync(string bucket, CancellationToken ct);
    Task EnsureBucketAsync(string bucket, string location, IReadOnlyDictionary<string, string> labels, CancellationToken ct);
    Task<string?> ReadObjectAsync(string bucket, string key, CancellationToken ct);
    Task WriteObjectAsync(string bucket, string key, string body, CancellationToken ct);
    Task DeleteObjectAsync(string bucket, string key, CancellationToken ct);
}

public interface ITerraform
{
    /// <summary>Runs terraform with the arguments in the working directory. Output streams to the writers.</summary>
    Task<int> RunAsync(string workDir, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, TextWriter stdout, TextWriter stderr, CancellationToken ct);

    /// <summary>Returns the stdout of terraform output -json.</summary>
    Task<string> OutputJsonAsync(string workDir, IReadOnlyDictionary<string, string> env, CancellationToken ct);
}

public static class GcpDeployRunner
{
    public static async Task<int> RunAsync(
        string[] args,
        bool forceDestroy,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        switch (GcpDeploy.Parse(args, forceDestroy))
        {
            case GcpDeployParseResult.Help:
                stdout.WriteLine(GcpDeploy.Usage);
                return 0;
            case GcpDeployParseResult.Error error:
                stderr.WriteLine($"error: {error.Message}");
                return 1;
            case GcpDeployParseResult.Ok ok:
                var options = ApplyEnvironment(ok.Options);
                try
                {
                    // Before anything that can fail or has nothing to do.
                    GcpDeployFolder.RemoveAbandoned(stderr);
                    var credential = await GoogleCredential.GetApplicationDefaultAsync(ct).ConfigureAwait(false);
                    var project = GcpDeploy.ResolveProject(
                        options.Project,
                        Environment.GetEnvironmentVariable("GOOGLE_CLOUD_PROJECT"),
                        Environment.GetEnvironmentVariable("CLOUDSDK_CORE_PROJECT"),
                        (credential.UnderlyingCredential as ServiceAccountCredential)?.ProjectId);
                    if (project is null)
                    {
                        stderr.WriteLine("error: Set --project or GOOGLE_CLOUD_PROJECT.");
                        return 1;
                    }
                    var defaultRegion = GcpDeploy.ResolveRegion(
                        null,
                        Environment.GetEnvironmentVariable("GOOGLE_CLOUD_REGION"),
                        Environment.GetEnvironmentVariable("CLOUDSDK_COMPUTE_REGION"));
                    using var cloud = new GcpRestCloud(credential, project);
                    var terraform = new ProcessTerraform(options.TerraformPath ?? "terraform");
                    return await ExecuteAsync(
                        options,
                        project,
                        string.IsNullOrWhiteSpace(options.Region) ? null : options.Region.Trim(),
                        cloud,
                        terraform,
                        stdout,
                        stderr,
                        ct,
                        defaultRegion: defaultRegion).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException)
                {
                    stderr.WriteLine($"error: {ex.Message}");
                    return 1;
                }
            default:
                stderr.WriteLine("error: Could not parse deploy arguments.");
                return 1;
        }
    }

    public static async Task<int> ExecuteAsync(
        GcpDeployOptions options,
        string project,
        string? region,
        IGcpCloud cloud,
        ITerraform terraform,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct,
        Func<CancellationToken, Task<string>>? callerCidr = null,
        string? defaultRegion = null)
    {
        byte[]? orgBytes = null;
        if (!options.Destroy && options.OrgPath is not null)
        {
            var prepared = await AwsDeployRunner.PrepareOrgAsync(options.OrgPath, stdout, stderr, ct).ConfigureAwait(false);
            if (prepared.ExitCode != 0)
                return prepared.ExitCode;
            orgBytes = prepared.Bytes;
        }

        var bucket = options.StateBucket ?? GcpDeploy.DefaultStateBucket(project);
        var varsKey = GcpDeploy.VarsObjectKey(options.StackName);
        var bucketExists = await cloud.BucketExistsAsync(bucket, ct).ConfigureAwait(false);
        JsonObject? previous = null;
        if (bucketExists)
        {
            var saved = await cloud.ReadObjectAsync(bucket, varsKey, ct).ConfigureAwait(false);
            if (saved is not null)
                previous = JsonNode.Parse(saved) as JsonObject;
        }

        if (options.Destroy && previous is null)
        {
            stderr.WriteLine($"error: No saved stack '{options.StackName}' in gs://{bucket}/{varsKey}.");
            return 1;
        }

        // An explicit region wins. Otherwise a saved stack keeps its region, and only a new stack takes the default.
        var savedRegion = (string?)previous?["region"];
        region = !string.IsNullOrWhiteSpace(region)
            ? region
            : !string.IsNullOrWhiteSpace(savedRegion) ? savedRegion : defaultRegion ?? GcpDeploy.DefaultRegion;

        var useBackend = bucketExists || !options.DryRun;
        if (!bucketExists && !options.DryRun)
        {
            await cloud.EnsureBucketAsync(bucket, region, options.Labels, ct).ConfigureAwait(false);
            stdout.WriteLine($"Created state bucket gs://{bucket}");
        }

        using (var folder = GcpDeployFolder.Create(stderr))
        {
            var workDir = folder.Path;
            var moduleLabel = WriteModule(options.ModuleDir, workDir);
            if (useBackend)
                await File.WriteAllTextAsync(Path.Combine(workDir, "aorg_backend.tf"), "terraform {\n  backend \"gcs\" {}\n}\n", ct).ConfigureAwait(false);

            string? orgFile = null;
            string? orgHash = null;
            if (orgBytes is not null)
            {
                orgFile = Path.Combine(workDir, "org.orgir.json");
                orgHash = GcpDeploy.OrgContentSha256(orgBytes);
                await File.WriteAllBytesAsync(orgFile, orgBytes, ct).ConfigureAwait(false);
            }

            JsonObject vars;
            if (options.Destroy)
            {
                vars = previous!;
                vars["org_file"] = "";
                vars["org_hash"] = "";
            }
            else
            {
                var explicitCidr = options.ExtraVariables.TryGetValue("allowed_cidr", out var extraCidr)
                    && !string.IsNullOrWhiteSpace(extraCidr?.ToString());
                if (string.IsNullOrWhiteSpace(options.AllowedCidr) && previous?["allowed_cidr"] is null && !explicitCidr)
                {
                    var resolve = callerCidr ?? AwsDeployRunner.DefaultCallerCidrAsync;
                    options = options with { AllowedCidr = await resolve(ct).ConfigureAwait(false) };
                    stdout.WriteLine($"allowed_cidr={options.AllowedCidr} from the caller address.");
                }
                vars = GcpDeployPlanner.Build(options, project, region, previous, orgFile, orgHash);
            }

            var secretKeys = options.SecretKeys();
            var secretSet = !string.IsNullOrEmpty(options.AzureClientSecret);
            stdout.Write(GcpDeployPlanner.Format(
                options.StackName,
                project,
                region,
                useBackend ? $"gs://{bucket}/{options.StackName}" : "local (dry run; the state bucket does not exist yet)",
                moduleLabel,
                vars,
                secretSet,
                secretKeys.Keys));
            await File.WriteAllTextAsync(
                Path.Combine(workDir, "terraform.tfvars.json"),
                vars.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                ct).ConfigureAwait(false);

            var env = TerraformEnvironment(project, options.AzureClientSecret, secretKeys);
            var init = new List<string> { "init", "-input=false", "-no-color" };
            if (useBackend)
            {
                init.Add($"-backend-config=bucket={bucket}");
                init.Add($"-backend-config=prefix={options.StackName}");
            }
            var code = await terraform.RunAsync(workDir, init, env, stdout, stderr, ct).ConfigureAwait(false);
            if (code != 0)
                return code;

            if (options.DryRun)
            {
                var plan = new List<string> { "plan", "-input=false", "-no-color" };
                if (options.Destroy)
                    plan.Add("-destroy");
                code = await terraform.RunAsync(workDir, plan, env, stdout, stderr, ct).ConfigureAwait(false);
                if (code == 0)
                    stdout.WriteLine(options.Destroy ? "dry-run: stack was not destroyed." : "dry-run: plan was not applied.");
                return code;
            }

            if (options.Destroy)
            {
                code = await terraform.RunAsync(workDir, ["destroy", "-auto-approve", "-input=false", "-no-color"], env, stdout, stderr, ct).ConfigureAwait(false);
                if (code != 0)
                    return code;
                await cloud.DeleteObjectAsync(bucket, varsKey, ct).ConfigureAwait(false);
                stdout.WriteLine($"Destroyed stack {options.StackName}. The state bucket gs://{bucket} was left in place.");
                return 0;
            }

            // Plan first: Terraform validates the proposed variables, and a rejected change must not replace
            // the saved settings of a working stack.
            const string planFile = GcpDeployFolder.PlanFile;
            code = await terraform.RunAsync(workDir, ["plan", "-input=false", "-no-color", $"-out={planFile}"], env, stdout, stderr, ct).ConfigureAwait(false);
            if (code != 0)
                return code;

            // Save before applying so a partly applied change can still be repaired or destroyed with these variables.
            // Keep automatic .aorg proof_policy fallbacks out of saved variables; only persist explicit overrides.
            var persisted = (JsonObject)vars.DeepClone();
            persisted["org_file"] = "";
            persisted["org_hash"] = "";
            if (!options.ExtraVariables.ContainsKey("proof_policy") && previous?["proof_policy"] is null)
                persisted.Remove("proof_policy");
            await cloud.WriteObjectAsync(bucket, varsKey, persisted.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct).ConfigureAwait(false);

            code = await terraform.RunAsync(workDir, ["apply", "-input=false", "-no-color", planFile], env, stdout, stderr, ct).ConfigureAwait(false);
            if (code != 0)
                return code;

            var outputs = JsonNode.Parse(await terraform.OutputJsonAsync(workDir, env, ct).ConfigureAwait(false)) as JsonObject;
            var url = (string?)outputs?["app_url"]?["value"];
            if (string.IsNullOrWhiteSpace(url))
            {
                stderr.WriteLine("error: Terraform finished without an app_url output.");
                return 1;
            }
            var missionUrl = (string?)outputs?["mission_url"]?["value"] ?? $"{url.TrimEnd('/')}/mission";
            var secret = (string?)outputs?["admin_api_key_secret"]?["value"] ?? $"{options.StackName}-admin-api-key";
            stdout.WriteLine($"App URL: {url}");
            stdout.WriteLine($"Mission Control URL: {missionUrl}");
            stdout.WriteLine($"Admin API key: Secret Manager {secret} (gcloud secrets versions access latest --secret {secret} --project {project})");
            return 0;
        }
    }

    internal static GcpDeployOptions ApplyEnvironment(GcpDeployOptions options) => options with
    {
        FoundryEndpoint = options.FoundryEndpoint ?? Environment.GetEnvironmentVariable("FOUNDRY_ENDPOINT"),
        AzureTenantId = options.AzureTenantId ?? Environment.GetEnvironmentVariable("AZURE_TENANT_ID"),
        AzureClientId = options.AzureClientId ?? Environment.GetEnvironmentVariable("AZURE_CLIENT_ID"),
        AzureClientSecret = options.AzureClientSecret ?? Environment.GetEnvironmentVariable("AZURE_CLIENT_SECRET")
    };

    internal static Dictionary<string, string> TerraformEnvironment(
        string project,
        string? azureClientSecret,
        IReadOnlyDictionary<string, string>? secretVariables = null)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TF_IN_AUTOMATION"] = "1",
            ["GOOGLE_CLOUD_PROJECT"] = project
        };
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TF_PLUGIN_CACHE_DIR")))
        {
            var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aorg", "terraform-plugins");
            Directory.CreateDirectory(cache);
            env["TF_PLUGIN_CACHE_DIR"] = cache;
        }
        if (!string.IsNullOrEmpty(azureClientSecret))
            env["TF_VAR_azure_client_secret"] = azureClientSecret;
        foreach (var name in GcpDeployOptions.SecretKeyVariables)
            env[$"TF_VAR_{name}"] = "";
        foreach (var (name, value) in secretVariables ?? new Dictionary<string, string>())
            env[$"TF_VAR_{name}"] = value;
        return env;
    }

    /// <summary>Copies the module into the working directory and returns a label for the plan output.</summary>
    public static string WriteModule(string? moduleDir, string workDir)
    {
        if (!string.IsNullOrWhiteSpace(moduleDir))
        {
            if (!Directory.Exists(moduleDir))
                throw new DirectoryNotFoundException($"Module directory '{moduleDir}' was not found.");
            var root = Path.GetFullPath(moduleDir);
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, file);
                var top = relative.Split(Path.DirectorySeparatorChar)[0];
                if (top is ".terraform" or "terraform.tfstate.d"
                    || relative.EndsWith(".tfstate", StringComparison.Ordinal)
                    || relative.EndsWith(".tfstate.backup", StringComparison.Ordinal)
                    || relative.EndsWith(".tfvars", StringComparison.Ordinal)
                    || relative.EndsWith(".tfvars.json", StringComparison.Ordinal))
                    continue;
                var target = Path.Combine(workDir, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
            return root;
        }

        var count = 0;
        foreach (var (relative, content) in EmbeddedModuleFiles())
        {
            var target = Path.Combine(workDir, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, content);
            count++;
        }
        if (count == 0)
            throw new InvalidOperationException("The embedded Terraform module was not found.");
        return $"embedded infra/gcp/terraform ({count} files)";
    }

    public static IEnumerable<(string RelativePath, string Content)> EmbeddedModuleFiles()
    {
        var asm = typeof(GcpDeployRunner).Assembly;
        foreach (var name in asm.GetManifestResourceNames().Order(StringComparer.Ordinal))
        {
            var normalized = name.Replace('\\', '/');
            if (!normalized.StartsWith(GcpDeploy.ModuleResourcePrefix, StringComparison.Ordinal))
                continue;
            using var stream = asm.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            yield return (normalized[GcpDeploy.ModuleResourcePrefix.Length..], reader.ReadToEnd());
        }
    }
}

public sealed class ProcessTerraform : ITerraform
{
    public static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromMinutes(5);

    private readonly string _executable;
    private readonly TimeSpan _stopTimeout;
    private readonly bool? _interruptOnCancel;

    /// <param name="executable">The terraform binary.</param>
    /// <param name="stopTimeout">How long to wait for Terraform to stop after a cancellation before it is killed.</param>
    /// <param name="interruptOnCancel">
    /// True sends Terraform one interrupt on cancellation, false sends none, and null sends one only when the terminal
    /// has not already delivered Ctrl+C to it. A second interrupt makes Terraform exit without finishing its work.
    /// </param>
    public ProcessTerraform(string executable, TimeSpan? stopTimeout = null, bool? interruptOnCancel = null)
    {
        _executable = executable;
        _stopTimeout = stopTimeout ?? DefaultStopTimeout;
        _interruptOnCancel = interruptOnCancel;
    }

    public async Task<int> RunAsync(string workDir, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        using var process = Start(workDir, args, env);
        var outTask = PumpAsync(process.StandardOutput, stdout);
        var errTask = PumpAsync(process.StandardError, stderr);
        await WaitForExitOrStopAsync(process, ct).ConfigureAwait(false);
        await Task.WhenAll(outTask, errTask).ConfigureAwait(false);
        return process.ExitCode;
    }

    public async Task<string> OutputJsonAsync(string workDir, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        using var process = Start(workDir, ["output", "-json", "-no-color"], env);
        var outputTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errorTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        await WaitForExitOrStopAsync(process, ct).ConfigureAwait(false);
        var output = await outputTask.ConfigureAwait(false);
        var error = await errorTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"terraform output failed: {error.Trim()}");
        return output;
    }

    /// <summary>
    /// Waits for the process. When the token is cancelled, asks Terraform to stop, waits up to the stop timeout,
    /// kills it if it is still running, and returns only after it has exited, then reports the cancellation.
    /// The caller can therefore clean up the working directory without racing the process.
    /// </summary>
    private async Task WaitForExitOrStopAsync(Process process, CancellationToken ct)
    {
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }

        if (!process.HasExited && ShouldInterrupt(process))
            TryInterrupt(process);
        var exited = process.WaitForExitAsync(CancellationToken.None);
        if (await Task.WhenAny(exited, Task.Delay(_stopTimeout)).ConfigureAwait(false) != exited)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* already exited */ }
            await exited.ConfigureAwait(false);
        }
        throw new OperationCanceledException(ct);
    }

    private bool ShouldInterrupt(Process process) =>
        _interruptOnCancel ?? !UnixSignals.TerminalDeliversInterrupt(process.Id);

    private static void TryInterrupt(Process process)
    {
        try { UnixSignals.Interrupt(process.Id); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            // No signal support on this platform: the stop timeout and the kill still apply.
        }
    }

    private Process Start(string workDir, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env)
    {
        var info = new ProcessStartInfo(_executable)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        foreach (var (key, value) in env)
            info.Environment[key] = value;
        try
        {
            return GcpDeployFolder.StartTerraform(workDir, () => Process.Start(info) ?? throw new InvalidOperationException($"Could not start {_executable}."));
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException($"Could not run '{_executable}'. Install Terraform 1.5 or later, or pass --terraform with its path.");
        }
    }

    private static async Task PumpAsync(StreamReader reader, TextWriter writer)
    {
        string? line;
        while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) is not null)
            writer.WriteLine(line);
    }
}

/// <summary>SIGINT delivery for child processes on Unix. Windows console children receive Ctrl+C from the console itself.</summary>
internal static class UnixSignals
{
    private const int SigInt = 2;

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int signal);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "getpgid", SetLastError = true)]
    private static extern int GetProcessGroup(int pid);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "tcgetpgrp", SetLastError = true)]
    private static extern int GetForegroundProcessGroup(int fd);

    public static void Interrupt(int pid)
    {
        if (OperatingSystem.IsWindows())
            return;
        Kill(pid, SigInt);
    }

    /// <summary>True when the child shares the terminal's foreground process group, so Ctrl+C already reached it.</summary>
    public static bool TerminalDeliversInterrupt(int pid)
    {
        if (OperatingSystem.IsWindows())
            return true;
        try
        {
            var foreground = GetForegroundProcessGroup(0);
            return foreground > 0 && foreground == GetProcessGroup(pid);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }
}

/// <summary>Cloud Storage JSON API calls for the state bucket, with application default credentials.</summary>
public sealed class GcpRestCloud(GoogleCredential credential, string project) : IGcpCloud, IDisposable
{
    private const string Api = "https://storage.googleapis.com/storage/v1";
    private const string Upload = "https://storage.googleapis.com/upload/storage/v1";
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private readonly ITokenAccess _token = credential.CreateScoped("https://www.googleapis.com/auth/devstorage.read_write");

    public async Task<bool> BucketExistsAsync(string bucket, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"{Api}/b/{Uri.EscapeDataString(bucket)}", null, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;
        await EnsureAsync(response, ct).ConfigureAwait(false);
        return true;
    }

    public async Task EnsureBucketAsync(string bucket, string location, IReadOnlyDictionary<string, string> labels, CancellationToken ct)
    {
        var labelNode = new JsonObject();
        foreach (var (key, value) in labels)
            labelNode[key] = value;
        var body = new JsonObject
        {
            ["name"] = bucket,
            ["location"] = location,
            ["versioning"] = new JsonObject { ["enabled"] = true },
            ["iamConfiguration"] = new JsonObject
            {
                ["uniformBucketLevelAccess"] = new JsonObject { ["enabled"] = true },
                ["publicAccessPrevention"] = "enforced"
            },
            ["labels"] = labelNode
        };
        using var response = await SendAsync(HttpMethod.Post, $"{Api}/b?project={Uri.EscapeDataString(project)}", JsonContent(body.ToJsonString()), ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict)
            return;
        await EnsureAsync(response, ct).ConfigureAwait(false);
    }

    public async Task<string?> ReadObjectAsync(string bucket, string key, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"{Api}/b/{Uri.EscapeDataString(bucket)}/o/{Uri.EscapeDataString(key)}?alt=media", null, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        await EnsureAsync(response, ct).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    public async Task WriteObjectAsync(string bucket, string key, string body, CancellationToken ct)
    {
        using var response = await SendAsync(
            HttpMethod.Post,
            $"{Upload}/b/{Uri.EscapeDataString(bucket)}/o?uploadType=media&name={Uri.EscapeDataString(key)}",
            JsonContent(body),
            ct).ConfigureAwait(false);
        await EnsureAsync(response, ct).ConfigureAwait(false);
    }

    public async Task DeleteObjectAsync(string bucket, string key, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Delete, $"{Api}/b/{Uri.EscapeDataString(bucket)}/o/{Uri.EscapeDataString(key)}", null, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return;
        await EnsureAsync(response, ct).ConfigureAwait(false);
    }

    public void Dispose() => _http.Dispose();

    private static StringContent JsonContent(string body) => new(body, Encoding.UTF8, "application/json");

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, HttpContent? content, CancellationToken ct)
    {
        var token = await _token.GetAccessTokenForRequestAsync(cancellationToken: ct).ConfigureAwait(false);
        using var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _http.SendAsync(request, ct).ConfigureAwait(false);
    }

    private static async Task EnsureAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;
        var detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        string? message = null;
        try { message = (string?)JsonNode.Parse(detail)?["error"]?["message"]; } catch (JsonException) { }
        throw new InvalidOperationException($"Cloud Storage returned {(int)response.StatusCode}: {message ?? response.ReasonPhrase}");
    }
}
