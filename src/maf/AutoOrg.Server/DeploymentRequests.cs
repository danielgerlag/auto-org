using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using AutoOrg.Verify;

namespace AutoOrg.Server;

/// <summary>Reads what a caller asks to deploy: a verified bundle, and bindings that leave the host's own settings alone.</summary>
internal static class DeploymentRequests
{
    public static (OrgBundle Bundle, string RawAorg) ParseBundle(JsonObject obj, ProofPolicy serverMinPolicy, ProofTrustOptions proofTrust)
    {
        var policyRaw = obj["proofPolicy"]?.GetValue<string>();
        var requested = policyRaw?.ToLowerInvariant() switch
        {
            "unsafe" => ProofPolicy.UnsafeUnverified,
            "dev" or "dev_bfs" => ProofPolicy.DevBfs,
            "strict" or "strict_formal" or "production" => ProofPolicy.StrictFormal,
            _ => serverMinPolicy
        };
        // Never allow a caller to weaken the server's configured --proof-policy!
        var policy = (ProofPolicy)Math.Max((int)serverMinPolicy, (int)requested);

        var bundleJson = obj["bundleJson"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(bundleJson))
        {
            var b = OrgBundle.FromManifestJson(bundleJson, policy, proofTrust);
            return (b, obj["aorgSource"]?.GetValue<string>() ?? "");
        }

        if (policy >= ProofPolicy.StrictFormal)
            throw new InvalidOperationException(
                "Server is running with strict/production proof policy: deploy a pre-sealed 'bundleJson' built by 'aorg build' (signed with --sign-key, or re-verified on load) instead of raw 'aorgSource'.");

        var aorgSource = obj["aorgSource"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(aorgSource))
            throw new ArgumentException("Request must provide either 'aorgSource' or 'bundleJson'.");

        var spec = AorgParser.ParseSelfContained(aorgSource);
        if (spec.Assurance is not null)
            throw new InvalidOperationException("An assurance declaration requires a pre-sealed 'bundleJson' from `aorg build`, not raw 'aorgSource'.");
        var diags = StaticAnalyzer.Analyze(spec);
        var errors = diags.Where(d => string.Equals(d.Severity, "Error", StringComparison.OrdinalIgnoreCase)).ToList();
        if (errors.Count > 0)
            throw new InvalidOperationException("Static analysis failed:\n" + string.Join("\n", errors.Select(e => $"  {e.Code}: {e.Message}")));

        var verifiedProps = new List<string>();
        int totalStates = 0, totalTransitions = 0;
        foreach (var v in spec.Verifications)
        {
            var rep = OrgModelChecker.Verify(spec, v);
            if (!rep.Passed)
                throw new InvalidOperationException($"Verification '{v.Name}' failed: {rep.ViolatedProperty ?? "invariant violated"}");
            totalStates += rep.ExploredStates;
            totalTransitions += rep.TransitionsExplored;
            verifiedProps.AddRange(ProofCertifier.BoundedResults(v, rep)
                .Where(p => p.Result == ProofPropertyResults.Proved).Select(p => p.Name));
        }

        var attest = new ProofAttestation("dev_bfs", true, Math.Max(1, totalStates), Math.Max(1, totalTransitions), verifiedProps, "aorg-server/2.1-api");
        return (OrgBundle.Build(spec, aorgSource, attest), aorgSource);
    }

    public static void ValidateBindings(OrgBindingsConfig parsed, string? baseDir)
    {
        if (parsed.Messaging.Connections.Count > 0)
            throw new UnauthorizedAccessException("Messaging bindings require --mode appliance.");
        if (parsed.McpServer is not null)
            throw new UnauthorizedAccessException(
                "[mcp_server] is not supported in --mode api; expose MCP tools from an appliance (`--mode appliance`).");
        if (parsed.Ingress is not null)
            throw new UnauthorizedAccessException(
                "[ingress] cannot be set in deployed bindings; configure ingress limits in the server's --bindings file.");
        if (parsed.Server is { } srv)
        {
            var hostOnlyKeys = new (string Key, string? Value)[]
            {
                ("admin_api_key", srv.AdminApiKey),
                ("admin_role", srv.AdminRole),
                ("oidc_authority", srv.OidcAuthority),
                ("oidc_audience", srv.OidcAudience),
                ("jwt_hmac_secret", srv.JwtHmacSecret),
                ("jwt_issuer", srv.JwtIssuer),
                ("jwt_audience", srv.JwtAudience)
            }.Where(k => !string.IsNullOrWhiteSpace(k.Value)).Select(k => k.Key).ToList();
            if (hostOnlyKeys.Count > 0)
                throw new UnauthorizedAccessException(
                    $"[server] {string.Join(", ", hostOnlyKeys)} cannot be set in deployed bindings; configure host credentials in the server's --bindings file.");
        }

        var baseRoot = Path.GetFullPath(baseDir ?? Directory.GetCurrentDirectory());
        var rootWithSep = baseRoot.EndsWith(Path.DirectorySeparatorChar) ? baseRoot : baseRoot + Path.DirectorySeparatorChar;
        foreach (var (name, ext) in parsed.ExternBindings)
        {
            if (!string.Equals(ext.Backend, "wasm", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.IsNullOrWhiteSpace(ext.ModulePath))
                throw new OrgBindingsValidationException($"[externs.{name}] wasm backend requires 'module'.");
            if (Path.IsPathRooted(ext.ModulePath))
                throw new UnauthorizedAccessException($"[externs.{name}] wasm module path cannot be absolute in API mode.");
            var full = Path.GetFullPath(Path.Combine(baseRoot, ext.ModulePath));
            if (!full.StartsWith(rootWithSep, StringComparison.Ordinal))
                throw new UnauthorizedAccessException($"[externs.{name}] wasm module path escapes server base directory.");
        }
    }

    private static readonly HashSet<string> HostOnlyEnvironmentVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "FOUNDRY_API_KEY"
    };

    public static OrgBindingsConfig ParseBindings(string toml)
    {
        var parsed = OrgBindingsLoader.Parse(toml, fallbackEnv: null, blockedEnvironmentVariables: HostOnlyEnvironmentVariables);
        if (parsed.Providers.TryGetValue("foundry", out var foundry) && foundry.ContainsKey("api_key"))
            throw new UnauthorizedAccessException(
                "[foundry].api_key cannot be set in deployed bindings; configure FOUNDRY_API_KEY and FOUNDRY_ENDPOINT on the server.");
        return parsed;
    }
}
