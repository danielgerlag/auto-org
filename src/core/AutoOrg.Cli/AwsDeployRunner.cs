using System.Globalization;
using System.Net;
using System.Text;
using Amazon;
using Amazon.CloudFormation;
using Amazon.CloudFormation.Model;
using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Amazon.SecurityToken;
using Amazon.SecurityToken.Model;
using AutoOrg.Core;

namespace AutoOrg.Cli;

public interface IAwsCloud
{
    string Region { get; }
    Task<string> GetAccountIdAsync(CancellationToken ct);
    Task<bool> StackExistsAsync(string stackName, CancellationToken ct);
    Task<IReadOnlySet<string>?> GetStackParameterKeysAsync(string stackName, CancellationToken ct) => Task.FromResult<IReadOnlySet<string>?>(null);
    Task EnsureBucketAsync(string bucket, CancellationToken ct);
    Task UploadAsync(string bucket, string key, byte[] body, string contentType, CancellationToken ct);
    Task<AwsPreview> ApplyAsync(AwsStackRequest request, bool execute, TextWriter progress, CancellationToken ct);
    Task<string?> FindOutputAsync(string stackName, IReadOnlyList<string> keys, CancellationToken ct);
    Task DeleteAsync(string stackName, IReadOnlyList<string> secretIds, string? bucket, TextWriter progress, CancellationToken ct);
}

public sealed record AwsPreview(IReadOnlyList<AwsChange> Changes, string? Note);

public sealed record AwsStackRequest(
    string StackName,
    string? TemplateUrl,
    string? TemplateBody,
    IReadOnlyList<AwsParameter> Parameters,
    bool StackExists,
    IReadOnlyList<AwsTag> Tags);

public static class AwsDeployRunner
{
    public static async Task<int> RunAsync(
        string[] args,
        bool forceDestroy,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        switch (AwsDeploy.Parse(args, forceDestroy))
        {
            case AwsDeployParseResult.Help:
                stdout.WriteLine(AwsDeploy.Usage);
                return 0;
            case AwsDeployParseResult.Error error:
                stderr.WriteLine($"error: {error.Message}");
                return 1;
            case AwsDeployParseResult.Ok ok:
                var options = ApplyEnvironment(ok.Options);
                var region = AwsDeploy.ResolveRegion(
                    options.Region,
                    Environment.GetEnvironmentVariable("AWS_REGION"),
                    Environment.GetEnvironmentVariable("AWS_DEFAULT_REGION"),
                    ReadProfileRegion(options.Profile, Environment.GetEnvironmentVariable("AWS_PROFILE")));
                if (region is null)
                {
                    stderr.WriteLine("error: Set --region or AWS_REGION.");
                    return 1;
                }
                try
                {
                    var cloud = AwsSdkCloud.Create(region, options.Profile);
                    return await ExecuteAsync(options, region, cloud, stdout, stderr, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is AmazonServiceException or System.InvalidOperationException or IOException or HttpRequestException)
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
        AwsDeployOptions options,
        string region,
        IAwsCloud cloud,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct,
        Func<CancellationToken, Task<string>>? callerCidr = null)
    {
        byte[]? orgBytes = null;
        if (!options.Destroy && options.OrgPath is not null)
        {
            var prepared = await PrepareOrgAsync(options.OrgPath, stdout, stderr, ct).ConfigureAwait(false);
            if (prepared.ExitCode != 0)
                return prepared.ExitCode;
            orgBytes = prepared.Bytes;
        }

        var template = await LoadTemplateAsync(options.Template, options.Target, ct).ConfigureAwait(false);
        string? bucket = options.Bucket;
        string? orgKey = null;
        string? orgUrl = null;
        if (orgBytes is not null)
        {
            bucket ??= AwsDeploy.DefaultBucket(await cloud.GetAccountIdAsync(ct).ConfigureAwait(false), region);
            orgKey = AwsDeploy.OrgObjectKey(options.StackName, orgBytes);
            orgUrl = $"s3://{bucket}/{orgKey}";
        }

        var templateUrl = template.Url;
        var templateBody = template.Body;
        var templateLabel = template.Label;
        if (templateBody is not null && AwsDeploy.NeedsTemplateUpload(templateBody))
        {
            if (options.DryRun)
            {
                stderr.WriteLine("error: This template is larger than 51200 bytes. --dry-run does not upload it, so it cannot preview a change set from an S3 URL that does not exist yet. Omit --dry-run, or pass --template with an https URL.");
                return 1;
            }
            bucket ??= AwsDeploy.DefaultBucket(await cloud.GetAccountIdAsync(ct).ConfigureAwait(false), region);
            var key = AwsDeploy.TemplateObjectKey(options.StackName, options.Target);
            templateLabel = $"{template.Label}; body is {Encoding.UTF8.GetByteCount(templateBody)} bytes and will be uploaded to s3://{bucket}/{key}";
            await cloud.EnsureBucketAsync(bucket, ct).ConfigureAwait(false);
            await cloud.UploadAsync(bucket, key, Encoding.UTF8.GetBytes(templateBody), "text/yaml", ct).ConfigureAwait(false);
            templateUrl = AwsDeploy.PublicObjectUrl(bucket, region, key);
            templateBody = null;
        }

        if (orgBytes is not null && !options.DryRun)
        {
            await cloud.EnsureBucketAsync(bucket!, ct).ConfigureAwait(false);
            await cloud.UploadAsync(
                bucket!,
                orgKey!,
                orgBytes,
                "application/json",
                ct).ConfigureAwait(false);
            stdout.WriteLine($"Uploaded org bundle to {orgUrl}");
        }

        if (options.Destroy)
        {
            stdout.WriteLine($"stack: {options.StackName}");
            stdout.WriteLine($"region: {region}");
            stdout.WriteLine("secrets:");
            foreach (var secretId in AwsDeploy.SecretIds(options.StackName))
                stdout.WriteLine($"  {secretId}");
            if (options.DryRun)
            {
                stdout.WriteLine("dry-run: stack was not deleted.");
                return 0;
            }
            await cloud.DeleteAsync(options.StackName, AwsDeploy.SecretIds(options.StackName), bucket, stdout, ct).ConfigureAwait(false);
            stdout.WriteLine($"Deleted stack {options.StackName}.");
            return 0;
        }

        var exists = await cloud.StackExistsAsync(options.StackName, ct).ConfigureAwait(false);
        var existingKeys = exists
            ? await cloud.GetStackParameterKeysAsync(options.StackName, ct).ConfigureAwait(false)
            : null;
        if (string.IsNullOrWhiteSpace(options.AllowedCidr) && !exists)
        {
            var resolve = callerCidr ?? DefaultCallerCidrAsync;
            options = options with { AllowedCidr = await resolve(ct).ConfigureAwait(false) };
            stdout.WriteLine($"AllowedCidr={options.AllowedCidr} from the caller address.");
        }
        var plan = AwsDeployPlanner.Build(
            options,
            region,
            template.Yaml,
            templateLabel,
            exists,
            orgUrl,
            orgUrl is null ? null : bucket,
            templateUrl,
            templateBody,
            existingKeys);
        stdout.Write(AwsDeployPlanner.Format(plan));

        var request = new AwsStackRequest(plan.StackName, plan.TemplateUrl, plan.TemplateBody, plan.Parameters, exists, options.Tags);
        var preview = await cloud.ApplyAsync(request, execute: !options.DryRun, stdout, ct).ConfigureAwait(false);
        stdout.Write(AwsDeployPlanner.FormatChanges(preview.Changes, preview.Note));
        if (options.DryRun)
        {
            stdout.WriteLine("dry-run: change set was not executed.");
            return 0;
        }

        var url = await cloud.FindOutputAsync(options.StackName, ["AppUrl", "AlbUrl"], ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(url))
        {
            stderr.WriteLine("error: Stack finished without an AppUrl output.");
            return 1;
        }
        var missionUrl = await cloud.FindOutputAsync(options.StackName, ["MissionUrl"], ct).ConfigureAwait(false)
            ?? $"{url.TrimEnd('/')}/mission";
        stdout.WriteLine($"App URL: {url}");
        stdout.WriteLine($"Mission Control URL: {missionUrl}");
        stdout.WriteLine($"Admin API key: Secrets Manager {options.StackName}/admin-api-key");
        return 0;
    }

    public static async Task<(int ExitCode, byte[]? Bytes)> PrepareOrgAsync(
        string path,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            stderr.WriteLine($"error: Org path '{path}' was not found.");
            return (1, null);
        }

        if (path.EndsWith(".orgir.json", StringComparison.OrdinalIgnoreCase))
        {
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            try
            {
                OrgBundle.FromManifestJson(Encoding.UTF8.GetString(bytes), ProofPolicy.UnsafeUnverified);
            }
            catch (Exception ex) when (ex is OrgBundleIntegrityException or FormatException or ArgumentException)
            {
                stderr.WriteLine($"error: {ex.Message}");
                return (1, null);
            }
            return (0, bytes);
        }

        var tmp = Path.Combine(Path.GetTempPath(), $"aorg-{Guid.NewGuid():N}.orgir.json");
        try
        {
            var code = await AorgCliRunner.RunAsync(["build", path, "-o", tmp], stdout, stderr, ct).ConfigureAwait(false);
            if (code != 0)
                return (code, null);
            return (0, await File.ReadAllBytesAsync(tmp, ct).ConfigureAwait(false));
        }
        finally
        {
            try { File.Delete(tmp); } catch { /* temp bundle */ }
        }
    }

    internal static async Task<string> DefaultCallerCidrAsync(CancellationToken ct)
    {
        // Separate connections, because NAT pools can pick a different egress address per connection.
        var bodies = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            bodies.Add(await http.GetStringAsync("https://checkip.amazonaws.com", ct).ConfigureAwait(false));
        }
        return AwsDeploy.CidrFromCheckIpBodies(bodies);
    }

    internal static AwsDeployOptions ApplyEnvironment(AwsDeployOptions options) => options with
    {
        FoundryEndpoint = options.FoundryEndpoint ?? Environment.GetEnvironmentVariable("FOUNDRY_ENDPOINT"),
        AzureTenantId = options.AzureTenantId ?? Environment.GetEnvironmentVariable("AZURE_TENANT_ID"),
        AzureClientId = options.AzureClientId ?? Environment.GetEnvironmentVariable("AZURE_CLIENT_ID"),
        AzureClientSecret = options.AzureClientSecret ?? Environment.GetEnvironmentVariable("AZURE_CLIENT_SECRET")
    };

    internal static string? ReadProfileRegion(string? profile, string? awsProfile = null)
    {
        try
        {
            var chain = new CredentialProfileStoreChain();
            var name = AwsDeploy.RegionProfileName(profile, awsProfile);
            if (chain.TryGetProfile(name, out var stored) && !string.IsNullOrWhiteSpace(stored.Region?.SystemName))
                return stored.Region.SystemName;
        }
        catch (Exception)
        {
            return null;
        }
        return null;
    }

    private static async Task<LoadedTemplate> LoadTemplateAsync(string? template, string target, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            var yaml = AwsDeploy.ReadEmbeddedTemplate(target);
            return new LoadedTemplate(yaml, $"embedded {AwsDeploy.TemplateFileName(target)} ({Encoding.UTF8.GetByteCount(yaml)} bytes)", null, yaml);
        }

        if (template.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || template.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var yaml = await http.GetStringAsync(template, ct).ConfigureAwait(false);
            return new LoadedTemplate(yaml, template, template, null);
        }

        if (!File.Exists(template))
            throw new FileNotFoundException($"Template '{template}' was not found.");
        var body = await File.ReadAllTextAsync(template, ct).ConfigureAwait(false);
        return new LoadedTemplate(body, template, null, body);
    }

    private sealed record LoadedTemplate(string Yaml, string Label, string? Url, string? Body);
}

public sealed class AwsSdkCloud : IAwsCloud
{
    private readonly IAmazonCloudFormation _cfn;
    private readonly IAmazonS3 _s3;
    private readonly IAmazonSecretsManager _secrets;
    private readonly IAmazonSecurityTokenService _sts;
    private readonly string _region;

    private AwsSdkCloud(
        IAmazonCloudFormation cfn,
        IAmazonS3 s3,
        IAmazonSecretsManager secrets,
        IAmazonSecurityTokenService sts,
        string region)
    {
        _cfn = cfn;
        _s3 = s3;
        _secrets = secrets;
        _sts = sts;
        _region = region;
    }

    public string Region => _region;

    public static AwsSdkCloud Create(string region, string? profile)
    {
        var endpoint = RegionEndpoint.GetBySystemName(region);
        var credentials = ResolveCredentials(profile);
        return new AwsSdkCloud(
            new AmazonCloudFormationClient(credentials, new AmazonCloudFormationConfig { RegionEndpoint = endpoint }),
            new AmazonS3Client(credentials, new AmazonS3Config { RegionEndpoint = endpoint }),
            new AmazonSecretsManagerClient(credentials, new AmazonSecretsManagerConfig { RegionEndpoint = endpoint }),
            new AmazonSecurityTokenServiceClient(credentials, new AmazonSecurityTokenServiceConfig { RegionEndpoint = endpoint }),
            region);
    }

    public async Task<string> GetAccountIdAsync(CancellationToken ct)
    {
        var identity = await _sts.GetCallerIdentityAsync(new GetCallerIdentityRequest(), ct).ConfigureAwait(false);
        return identity.Account;
    }

    public async Task<bool> StackExistsAsync(string stackName, CancellationToken ct)
    {
        try
        {
            var response = await _cfn.DescribeStacksAsync(new DescribeStacksRequest { StackName = stackName }, ct).ConfigureAwait(false);
            var status = response.Stacks.Count == 0 ? "" : response.Stacks[0].StackStatus.Value;
            return !string.Equals(status, StackStatus.REVIEW_IN_PROGRESS.Value, StringComparison.Ordinal);
        }
        catch (AmazonServiceException ex) when (IsMissingStack(ex))
        {
            return false;
        }
    }

    public async Task<IReadOnlySet<string>?> GetStackParameterKeysAsync(string stackName, CancellationToken ct)
    {
        try
        {
            var response = await _cfn.DescribeStacksAsync(new DescribeStacksRequest { StackName = stackName }, ct).ConfigureAwait(false);
            if (response.Stacks.Count == 0)
                return null;
            return response.Stacks[0].Parameters
                .Select(p => p.ParameterKey)
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .ToHashSet(StringComparer.Ordinal);
        }
        catch (AmazonServiceException ex) when (IsMissingStack(ex))
        {
            return null;
        }
    }

    public async Task EnsureBucketAsync(string bucket, CancellationToken ct)
    {
        var request = new PutBucketRequest { BucketName = bucket };
        if (!string.Equals(_region, "us-east-1", StringComparison.OrdinalIgnoreCase))
            request.BucketRegion = _region;
        try
        {
            await _s3.PutBucketAsync(request, ct).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode == "BucketAlreadyOwnedByYou")
        {
        }
    }

    public async Task UploadAsync(string bucket, string key, byte[] body, string contentType, CancellationToken ct)
    {
        await _s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = key,
            InputStream = new MemoryStream(body),
            ContentType = contentType
        }, ct).ConfigureAwait(false);
    }

    public async Task<AwsPreview> ApplyAsync(AwsStackRequest request, bool execute, TextWriter progress, CancellationToken ct)
    {
        var changeSetName = "aorg-preview-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var create = new CreateChangeSetRequest
        {
            StackName = request.StackName,
            ChangeSetName = changeSetName,
            ChangeSetType = request.StackExists ? ChangeSetType.UPDATE : ChangeSetType.CREATE,
            Capabilities = ["CAPABILITY_IAM"],
            Parameters = request.Parameters.Select(ToParameter).ToList(),
            Tags = request.Tags.Select(tag => new Amazon.CloudFormation.Model.Tag { Key = tag.Key, Value = tag.Value }).ToList()
        };
        if (!string.IsNullOrWhiteSpace(request.TemplateUrl))
            create.TemplateURL = request.TemplateUrl;
        else
            create.TemplateBody = request.TemplateBody;

        progress.WriteLine($"Creating change set {changeSetName}.");
        await _cfn.CreateChangeSetAsync(create, ct).ConfigureAwait(false);
        DescribeChangeSetResponse described;
        try
        {
            described = await WaitForChangeSetAsync(request.StackName, changeSetName, progress, ct).ConfigureAwait(false);
        }
        catch
        {
            await DeleteChangeSetQuietlyAsync(request.StackName, changeSetName, ct).ConfigureAwait(false);
            throw;
        }

        if (described.Status == ChangeSetStatus.FAILED)
        {
            var reason = described.StatusReason ?? "Change set failed.";
            await DeleteChangeSetQuietlyAsync(request.StackName, changeSetName, ct).ConfigureAwait(false);
            if (reason.Contains("didn't contain changes", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("No updates are to be performed", StringComparison.OrdinalIgnoreCase))
                return new AwsPreview([], "No changes.");
            throw new System.InvalidOperationException(reason);
        }

        var changes = described.Changes
            .Select(change => new AwsChange(
                change.ResourceChange.Action.Value,
                change.ResourceChange.ResourceType,
                change.ResourceChange.LogicalResourceId))
            .ToList();

        if (!execute)
        {
            await DeleteChangeSetQuietlyAsync(request.StackName, changeSetName, ct).ConfigureAwait(false);
            return new AwsPreview(changes, null);
        }

        progress.WriteLine($"Executing change set {changeSetName}.");
        await _cfn.ExecuteChangeSetAsync(new ExecuteChangeSetRequest
        {
            StackName = request.StackName,
            ChangeSetName = changeSetName
        }, ct).ConfigureAwait(false);
        await WaitForStackAsync(
            request.StackName,
            request.StackExists ? StackStatus.UPDATE_COMPLETE : StackStatus.CREATE_COMPLETE,
            progress,
            ct).ConfigureAwait(false);
        return new AwsPreview(changes, null);
    }

    public async Task<string?> FindOutputAsync(string stackName, IReadOnlyList<string> keys, CancellationToken ct)
    {
        var response = await _cfn.DescribeStacksAsync(new DescribeStacksRequest { StackName = stackName }, ct).ConfigureAwait(false);
        var outputs = response.Stacks.FirstOrDefault()?.Outputs ?? [];
        foreach (var key in keys)
        {
            var match = outputs.FirstOrDefault(output => output.OutputKey == key);
            if (!string.IsNullOrWhiteSpace(match?.OutputValue))
                return match.OutputValue;
        }
        return null;
    }

    public async Task DeleteAsync(string stackName, IReadOnlyList<string> secretIds, string? bucket, TextWriter progress, CancellationToken ct)
    {
        if (await StackExistsAsync(stackName, ct).ConfigureAwait(false))
        {
            progress.WriteLine($"Deleting stack {stackName}.");
            await _cfn.DeleteStackAsync(new DeleteStackRequest { StackName = stackName }, ct).ConfigureAwait(false);
            await WaitForStackGoneAsync(stackName, progress, ct).ConfigureAwait(false);
        }

        foreach (var secretId in secretIds)
        {
            try
            {
                await _secrets.DeleteSecretAsync(new DeleteSecretRequest
                {
                    SecretId = secretId,
                    ForceDeleteWithoutRecovery = true
                }, ct).ConfigureAwait(false);
            }
            catch (AmazonServiceException ex) when (ex.ErrorCode == "ResourceNotFoundException")
            {
            }
        }

        if (string.IsNullOrWhiteSpace(bucket))
            return;
        try
        {
            var listed = await _s3.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = bucket,
                Prefix = stackName + "/"
            }, ct).ConfigureAwait(false);
            foreach (var item in listed.S3Objects ?? [])
                await _s3.DeleteObjectAsync(bucket, item.Key, ct).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound || ex.ErrorCode == "NoSuchBucket")
        {
        }
    }

    private readonly HashSet<string> _printedEvents = new(StringComparer.Ordinal);

    private async Task<DescribeChangeSetResponse> WaitForChangeSetAsync(string stackName, string changeSetName, TextWriter progress, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 60; attempt++)
        {
            var described = await _cfn.DescribeChangeSetAsync(new DescribeChangeSetRequest
            {
                StackName = stackName,
                ChangeSetName = changeSetName
            }, ct).ConfigureAwait(false);
            if (described.Status == ChangeSetStatus.CREATE_COMPLETE || described.Status == ChangeSetStatus.FAILED)
                return described;
            if (attempt % 5 == 0)
                progress.WriteLine($"{DateTime.UtcNow:HH:mm:ss}Z change set {changeSetName} is {described.Status.Value}.");
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        throw new System.InvalidOperationException($"Timed out waiting for change set {changeSetName}.");
    }

    private async Task WaitForStackAsync(string stackName, StackStatus success, TextWriter progress, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 120; attempt++)
        {
            var response = await _cfn.DescribeStacksAsync(new DescribeStacksRequest { StackName = stackName }, ct).ConfigureAwait(false);
            var status = response.Stacks[0].StackStatus;
            var printed = await PrintNewStackEventsAsync(stackName, progress, ct).ConfigureAwait(false);
            if (status == success)
                return;
            if (IsFailed(status))
                throw new System.InvalidOperationException(await FailureMessageAsync(stackName, status, ct).ConfigureAwait(false));
            if (!printed)
                progress.WriteLine($"{DateTime.UtcNow:HH:mm:ss}Z still {status.Value}.");
            await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        }
        throw new System.InvalidOperationException($"Timed out waiting for stack {stackName} to reach {success.Value}.");
    }

    private async Task WaitForStackGoneAsync(string stackName, TextWriter progress, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 120; attempt++)
        {
            try
            {
                var response = await _cfn.DescribeStacksAsync(new DescribeStacksRequest { StackName = stackName }, ct).ConfigureAwait(false);
                var status = response.Stacks[0].StackStatus;
                var printed = await PrintNewStackEventsAsync(stackName, progress, ct).ConfigureAwait(false);
                if (status == StackStatus.DELETE_COMPLETE)
                    return;
                if (status == StackStatus.DELETE_FAILED)
                    throw new System.InvalidOperationException(await FailureMessageAsync(stackName, status, ct).ConfigureAwait(false));
                if (!printed)
                    progress.WriteLine($"{DateTime.UtcNow:HH:mm:ss}Z still {status.Value}.");
            }
            catch (AmazonServiceException ex) when (IsMissingStack(ex))
            {
                return;
            }
            await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        }
        throw new System.InvalidOperationException($"Timed out waiting for stack {stackName} to delete.");
    }

    private async Task<bool> PrintNewStackEventsAsync(string stackName, TextWriter progress, CancellationToken ct)
    {
        DescribeStackEventsResponse events;
        try
        {
            events = await _cfn.DescribeStackEventsAsync(new DescribeStackEventsRequest { StackName = stackName }, ct).ConfigureAwait(false);
        }
        catch (AmazonServiceException)
        {
            return false;
        }
        var fresh = false;
        foreach (var item in events.StackEvents.OrderBy(e => e.Timestamp))
        {
            var id = item.EventId ?? $"{item.Timestamp:o}|{item.LogicalResourceId}|{item.ResourceStatus.Value}";
            if (!_printedEvents.Add(id))
                continue;
            fresh = true;
            var reason = string.IsNullOrWhiteSpace(item.ResourceStatusReason) ? "" : " " + item.ResourceStatusReason;
            progress.WriteLine($"{item.Timestamp:HH:mm:ss}Z {item.ResourceStatus.Value} {item.LogicalResourceId}{reason}");
        }
        return fresh;
    }

    private async Task<string> FailureMessageAsync(string stackName, StackStatus status, CancellationToken ct)
    {
        try
        {
            var events = await _cfn.DescribeStackEventsAsync(new DescribeStackEventsRequest { StackName = stackName }, ct).ConfigureAwait(false);
            var failed = events.StackEvents.FirstOrDefault(item =>
                item.ResourceStatus.Value.EndsWith("FAILED", StringComparison.Ordinal));
            if (failed is not null)
                return $"Stack {stackName} is {status.Value}: {failed.LogicalResourceId} {failed.ResourceStatusReason}";
        }
        catch (AmazonServiceException)
        {
        }
        return $"Stack {stackName} is {status.Value}.";
    }

    private async Task DeleteChangeSetQuietlyAsync(string stackName, string changeSetName, CancellationToken ct)
    {
        try
        {
            await _cfn.DeleteChangeSetAsync(new DeleteChangeSetRequest
            {
                StackName = stackName,
                ChangeSetName = changeSetName
            }, ct).ConfigureAwait(false);
        }
        catch (AmazonServiceException)
        {
        }
    }

    private static Parameter ToParameter(AwsParameter parameter) =>
        parameter.UsePreviousValue
            ? new Parameter { ParameterKey = parameter.Key, UsePreviousValue = true }
            : new Parameter { ParameterKey = parameter.Key, ParameterValue = parameter.Value ?? "" };

    private static bool IsMissingStack(AmazonServiceException ex) =>
        ex.ErrorCode == "ValidationError"
        && ex.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase);

    private static bool IsFailed(StackStatus status) =>
        status == StackStatus.CREATE_FAILED
        || status == StackStatus.ROLLBACK_COMPLETE
        || status == StackStatus.ROLLBACK_FAILED
        || status == StackStatus.UPDATE_ROLLBACK_COMPLETE
        || status == StackStatus.UPDATE_ROLLBACK_FAILED
        || status == StackStatus.UPDATE_FAILED;

    private static AWSCredentials ResolveCredentials(string? profile)
    {
        if (!string.IsNullOrWhiteSpace(profile))
        {
            var chain = new CredentialProfileStoreChain();
            if (!chain.TryGetAWSCredentials(profile, out var profileCredentials))
                throw new System.InvalidOperationException($"AWS profile '{profile}' was not found.");
            return profileCredentials;
        }

        // Default chain: env vars, shared config, then instance or task role.
        return Amazon.Runtime.Credentials.DefaultAWSCredentialsIdentityResolver.GetCredentials(null!);
    }
}
