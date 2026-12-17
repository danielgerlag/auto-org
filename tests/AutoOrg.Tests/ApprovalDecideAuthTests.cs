using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.Tokens;

namespace AutoOrg.Tests;

public sealed class ApprovalDecideAuthTests
{
    private const string GateSpec = """
        org DeferredGate version "1.0.0" {
          msg Claim(claim_id: Id, amount_usd: Int)
          role_task ApproveClaim(claim_id: Id) {
            prompt: "Approve claim over $50"
            response { approved: Bool }
            authorizes when approved
          }
          tool PayoutApi {
            effect: external_irreversible
            op transfer(claim_id: Id, amount_usd: Int) -> Str
          }
          role FinanceLead {
            sla: 1h on_timeout -> expire
          }
          decision Tier(amount_usd: Int) -> Str by table(first) {
            when amount_usd <= 50 => "Auto"
            when true => "Needs"
          }
          actor Gate keyed_by(claim_id: Id) {
            state {
              paid: Bool = false
              pending_usd: Int = 0
              approvals: Set<Role> = {}
            }
            on c: Claim from Employee {
              require !paid && c.amount_usd > 0
              let tier = decide Tier(c.amount_usd)
              if tier == "Auto" {
                paid = true
                call PayoutApi.transfer(claim_id, c.amount_usd)
              } else {
                pending_usd = c.amount_usd
                assign ApproveClaim(claim_id) -> {FinanceLead} on_hash claim_id
              }
            }
            on sig: ApproveClaim from FinanceLead {
              require !paid && pending_usd > 0 && sig.approved
              approvals += sig.role
              paid = true
              call PayoutApi.transfer(claim_id, pending_usd)
            }
          }
        }
        """;

    [Fact]
    public void DeferredRequestId_StaysPure_AndMixesTheSharedSecret()
    {
        const string scope = "org", corr = "C1", actor = "Gate", key = "C1", role = "FinanceLead", task = "Approve", hash = "h1", effect = "effect-a";
        var plain = DeferredRoleTaskInbox.TaskIdFor(scope, corr, actor, key, role, task, hash, effect);
        var blankKey = DeferredRoleTaskInbox.TaskIdFor(scope, corr, actor, key, role, task, hash, effect, "  ");
        Assert.Equal(plain, blankKey);

        var raw = string.Join("\n", scope, corr, actor, key, role, task, hash, effect);
        var expect = "rt_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant()[..32];
        Assert.Equal(expect, plain);

        var keyed = DeferredRoleTaskInbox.TaskIdFor(scope, corr, actor, key, role, task, hash, effect, "same-secret");
        Assert.Equal(keyed, DeferredRoleTaskInbox.TaskIdFor(scope, corr, actor, key, role, task, hash, effect, "same-secret"));
        Assert.NotEqual(plain, keyed);
        Assert.NotEqual(keyed, DeferredRoleTaskInbox.TaskIdFor(scope, corr, actor, key, role, task, hash, effect, "other-secret"));
        Assert.Equal(35, keyed.Length);

        Assert.Equal("admin", DeferredRoleTaskInbox.IdKeyFrom(new ServerBindingEntry(AdminApiKey: "admin", RoleTaskHmacSecret: "hmac")));
        Assert.Equal("hmac", DeferredRoleTaskInbox.IdKeyFrom(new ServerBindingEntry(RoleTaskHmacSecret: "hmac")));
        Assert.Null(DeferredRoleTaskInbox.IdKeyFrom(new ServerBindingEntry()));
    }

    [Fact]
    public async Task DeferredRequestId_MatchesAcrossServersThatShareTheSecret()
    {
        var tmp = NewDir();
        try
        {
            var spec = await WriteSpec(tmp);
            var shared = await ParkedRequestId(tmp, spec, "shared-admin-key", "C-SAME");
            var sharedAgain = await ParkedRequestId(tmp, spec, "shared-admin-key", "C-SAME");
            var other = await ParkedRequestId(tmp, spec, "other-admin-key", "C-SAME");
            var open = await ParkedRequestId(tmp, spec, adminKey: null, "C-SAME");
            Assert.Equal(shared, sharedAgain);
            Assert.NotEqual(shared, other);
            Assert.NotEqual(shared, open);
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    [Fact]
    public async Task DeferredDecide_AdminKeyOnly_RejectsAnonymous_AndAcceptsTheKey_OnBothPorts()
    {
        var tmp = NewDir();
        try
        {
            var spec = await WriteSpec(tmp);
            var bindings = Path.Combine(tmp, "admin.toml");
            const string adminKey = "decide-admin-key";
            await File.WriteAllTextAsync(bindings, $"""
                [server]
                admin_api_key = "{adminKey}"
                """);
            var pub = FreePort();
            var admin = FreePort();
            await using var server = await Start(spec, bindings, pub, admin, "deferred", ui: false);
            using var pubHttp = Client(pub);
            using var adminHttp = Client(admin);

            await PostClaim(pubHttp, "/v1/ingress/Gate/Claim", "C-HI", 300);
            var requestId = await WaitForRequestId(adminHttp, "/v1/role-tasks/pending", adminKey);
            Assert.StartsWith("rt_", requestId);

            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(pubHttp, $"/v1/role-tasks/{requestId}/respond")).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(adminHttp, $"/v1/role-tasks/{requestId}/respond")).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(pubHttp, $"/v1/role-tasks/{requestId}/respond", apiKey: "wrong-key")).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(pubHttp, "/v1/role-tasks/apr_does_not_exist/respond")).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await PostDecide(pubHttp, "/v1/role-tasks/apr_does_not_exist/respond", bearer: adminKey)).Status);
            Assert.Equal(1, await PendingCount(adminHttp, "/v1/role-tasks/pending", adminKey));
            Assert.False(await Paid(adminHttp, "/v1/state/Gate/C-HI", adminKey));

            var ok = await PostDecide(pubHttp, $"/v1/role-tasks/{requestId}/respond", bearer: adminKey);
            Assert.Equal(HttpStatusCode.OK, ok.Status);
            Assert.Contains("\"resolved\":true", ok.Body, StringComparison.Ordinal);
            Assert.True(await Paid(adminHttp, "/v1/state/Gate/C-HI", adminKey));

            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(pubHttp, $"/v1/role-tasks/{requestId}/respond")).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await PostDecide(pubHttp, $"/v1/role-tasks/{requestId}/respond", apiKey: adminKey)).Status);

            await PostClaim(pubHttp, "/v1/ingress/Gate/Claim", "C-HI-2", 400);
            var second = await WaitForRequestId(adminHttp, "/v1/role-tasks/pending", adminKey);
            var byHeader = await PostDecide(adminHttp, $"/v1/role-tasks/{second}/respond", apiKey: adminKey);
            Assert.Equal(HttpStatusCode.OK, byHeader.Status);
            Assert.True(await Paid(adminHttp, "/v1/state/Gate/C-HI-2", adminKey));
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    [Fact]
    public void DefaultBindHost_IsLoopback_AndHostFlagOverridesIt()
    {
        Assert.Equal("127.0.0.1", AutoOrgServerOptions.DefaultBindHost);
        var envHost = Environment.GetEnvironmentVariable("AORG_HOST");
        if (string.IsNullOrWhiteSpace(envHost))
            Assert.Equal(AutoOrgServerOptions.DefaultBindHost, AutoOrgServerOptions.ParseArgs(["--port", "8080"]).BindHost);
        var wide = AutoOrgServerOptions.ParseArgs(["--host", "0.0.0.0", "--admin-port", "8081"]);
        Assert.Equal("0.0.0.0", wide.BindHost);
        Assert.Equal(8081, wide.AdminPort);
        Assert.False(ServerSecurityPolicy.IsLoopbackHost(wide.BindHost));
        Assert.True(ServerSecurityPolicy.IsLoopbackHost(AutoOrgServerOptions.DefaultBindHost));
    }

    [Fact]
    public void ListenerBind_TreatsOnlyLoopbackHostsAsLocal()
    {
        Assert.True(ServerSecurityPolicy.IsLoopbackHost("127.0.0.1"));
        Assert.True(ServerSecurityPolicy.IsLoopbackHost("::1"));
        Assert.True(ServerSecurityPolicy.IsLoopbackHost("[::1]"));
        Assert.True(ServerSecurityPolicy.IsLoopbackHost("localhost"));
        Assert.True(ServerSecurityPolicy.IsLoopbackHost("LOCALHOST"));
        Assert.False(ServerSecurityPolicy.IsLoopbackHost("0.0.0.0"));
        Assert.False(ServerSecurityPolicy.IsLoopbackHost("::"));
        Assert.False(ServerSecurityPolicy.IsLoopbackHost("[::]"));
        Assert.False(ServerSecurityPolicy.IsLoopbackHost("10.0.0.8"));
        Assert.False(ServerSecurityPolicy.IsLoopbackHost(""));
    }

    [Fact]
    public async Task DeferredDecide_NoCredential_AllowsLoopback_AndRefusesAnyInterface()
    {
        var tmp = NewDir();
        try
        {
            var spec = await WriteSpec(tmp);
            var port = FreePort();
            await using var appliance = await Start(spec, bindings: null, port, adminPort: null, "deferred", ui: false, bindHost: "127.0.0.1");
            using var http = Client(port);
            await PostClaim(http, "/v1/ingress/Gate/Claim", "C-LOCAL", 300);
            var requestId = await WaitForRequestId(http, "/v1/role-tasks/pending", apiKey: null);
            var allowed = await PostDecide(http, $"/v1/role-tasks/{requestId}/respond");
            Assert.Equal(HttpStatusCode.OK, allowed.Status);
            Assert.True(await Paid(http, "/v1/state/Gate/C-LOCAL", apiKey: null));
            await appliance.App.StopAsync();

            var openPort = FreePort();
            var openAdmin = FreePort();
            await using var wide = await Start(spec, bindings: null, openPort, openAdmin, "deferred", ui: true, bindHost: "0.0.0.0");
            using var widePub = Client(openPort);
            using var wideAdmin = Client(openAdmin);
            await PostClaim(widePub, "/v1/ingress/Gate/Claim", "C-OPEN", 300);
            var wideId = await WaitForRequestId(wideAdmin, "/v1/role-tasks/pending", apiKey: null);
            var deniedPub = await PostDecide(widePub, $"/v1/role-tasks/{wideId}/respond");
            var deniedAdmin = await PostDecide(wideAdmin, $"/v1/role-tasks/{wideId}/respond");
            Assert.Equal(HttpStatusCode.Unauthorized, deniedPub.Status);
            Assert.Equal(HttpStatusCode.Unauthorized, deniedAdmin.Status);
            Assert.Equal(ServerSecurityPolicy.MissingRoleTaskCredentialError, ErrorOf(deniedPub.Body));
            Assert.Equal(ServerSecurityPolicy.MissingRoleTaskCredentialError, ErrorOf(deniedAdmin.Body));
            Assert.False(await Paid(wideAdmin, "/v1/state/Gate/C-OPEN", apiKey: null));

            var resolveDenied = await PostDecide(wideAdmin, "/api/role-tasks/apr_any/respond");
            Assert.Equal(HttpStatusCode.Unauthorized, resolveDenied.Status);
            await wide.App.StopAsync();

            var cpPort = FreePort();
            var cpAdmin = FreePort();
            await using var plane = await StartApi(bindings: null, cpPort, cpAdmin, bindHost: "127.0.0.1");
            using var pub = Client(cpPort);
            using var adm = Client(cpAdmin);
            await Deploy(adm, spec);
            await PostClaim(pub, "/v1/orgs/acme/ingress/Gate/Claim", "C-CP", 300);
            var orgRequest = await WaitForRequestId(adm, "/v1/orgs/acme/role-tasks/pending", apiKey: null);
            var orgOk = await PostDecide(pub, $"/v1/orgs/acme/role-tasks/{orgRequest}/respond");
            Assert.Equal(HttpStatusCode.OK, orgOk.Status);
            Assert.True(await Paid(adm, "/v1/orgs/acme/state/Gate/C-CP", apiKey: null));
            await plane.App.StopAsync();

            // A wide bind without credentials refuses control-plane mutations, so seed the registry from a loopback plane.
            var registry = new InMemoryOrgRegistryStore();
            var seedPort = FreePort();
            var seedAdmin = FreePort();
            await using (var seed = await StartApi(bindings: null, seedPort, seedAdmin, registry: registry))
            {
                using var seedHttp = Client(seedAdmin);
                await Deploy(seedHttp, spec);
                await seed.App.StopAsync();
            }

            var wideCp = FreePort();
            var wideCpAdmin = FreePort();
            await using var widePlane = await StartApi(bindings: null, wideCp, wideCpAdmin, bindHost: "0.0.0.0", registry: registry);
            using var wideCpPub = Client(wideCp);
            using var wideCpAdm = Client(wideCpAdmin);
            var wideDeploy = await TryDeploy(wideCpAdm, spec);
            Assert.Equal(HttpStatusCode.Unauthorized, wideDeploy.Status);
            Assert.Equal(ServerSecurityPolicy.AdminUnauthorizedError, ErrorOf(wideDeploy.Body));
            await PostClaim(wideCpPub, "/v1/orgs/acme/ingress/Gate/Claim", "C-WIDE", 300);
            var wideOrg = await WaitForRequestId(wideCpAdm, "/v1/orgs/acme/role-tasks/pending", apiKey: null);
            var wideOrgDenied = await PostDecide(wideCpPub, $"/v1/orgs/acme/role-tasks/{wideOrg}/respond");
            var wideOrgAdminDenied = await PostDecide(wideCpAdm, $"/v1/orgs/acme/role-tasks/{wideOrg}/respond");
            Assert.Equal(HttpStatusCode.Unauthorized, wideOrgDenied.Status);
            Assert.Equal(HttpStatusCode.Unauthorized, wideOrgAdminDenied.Status);
            Assert.Equal(ServerSecurityPolicy.MissingRoleTaskCredentialError, ErrorOf(wideOrgDenied.Body));
            Assert.False(await Paid(wideCpAdm, "/v1/orgs/acme/state/Gate/C-WIDE", apiKey: null));
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    [Fact]
    public async Task ControlPlaneDecide_AdminKeyOnly_RejectsAnonymous_AndAcceptsTheKey()
    {
        var tmp = NewDir();
        try
        {
            var spec = await WriteSpec(tmp);
            var bindings = Path.Combine(tmp, "cp.toml");
            const string adminKey = "cp-decide-key";
            await File.WriteAllTextAsync(bindings, $"""
                [server]
                admin_api_key = "{adminKey}"
                """);
            var pub = FreePort();
            var admin = FreePort();
            await using var server = await StartApi(bindings, pub, admin);
            using var pubHttp = Client(pub);
            using var adminHttp = Client(admin);
            await Deploy(adminHttp, spec, adminKey);
            await PostClaim(pubHttp, "/v1/orgs/acme/ingress/Gate/Claim", "C-CP", 300);
            var requestId = await WaitForRequestId(adminHttp, "/v1/orgs/acme/role-tasks/pending", adminKey);

            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(pubHttp, $"/v1/orgs/acme/role-tasks/{requestId}/respond")).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(adminHttp, $"/v1/orgs/acme/role-tasks/{requestId}/respond")).Status);
            Assert.False(await Paid(adminHttp, "/v1/orgs/acme/state/Gate/C-CP", adminKey));

            var ok = await PostDecide(pubHttp, $"/v1/orgs/acme/role-tasks/{requestId}/respond", apiKey: adminKey);
            Assert.Equal(HttpStatusCode.OK, ok.Status);
            Assert.True(await Paid(adminHttp, "/v1/orgs/acme/state/Gate/C-CP", adminKey));
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    [Fact]
    public async Task ControlPlane_DeployedBindingsCannotSupplyDecideCredentials()
    {
        var tmp = NewDir();
        try
        {
            var spec = await WriteSpec(tmp);
            const string hostKey = "host-decide-key";
            const string orgKey = "org-only-decide-key";
            var hostBindings = Path.Combine(tmp, "host.toml");
            await File.WriteAllTextAsync(hostBindings, $"""
                [server]
                admin_api_key = "{hostKey}"
                """);
            var registry = new InMemoryOrgRegistryStore();
            var pub = FreePort();
            var admin = FreePort();
            await using var server = await StartApi(hostBindings, pub, admin, registry: registry);
            using var pubHttp = Client(pub);
            using var adminHttp = Client(admin);

            var rejected = await TryDeploy(adminHttp, spec, hostKey, $"""
                [server]
                admin_api_key = "{orgKey}"
                role_task_mode = "deferred"
                """);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.Status);
            Assert.Contains("admin_api_key", ErrorOf(rejected.Body));

            // A record stored before this check existed still cannot authorize decide with its own key.
            await Deploy(adminHttp, spec, hostKey);
            var rec = (await registry.GetAsync("acme"))!;
            await registry.SaveAsync(rec with { BindingsToml = $"""
                [server]
                admin_api_key = "{orgKey}"
                """ }, "legacy");
            await PostClaim(pubHttp, "/v1/orgs/acme/ingress/Gate/Claim", "C-ORG", 300);
            var requestId = await WaitForRequestId(adminHttp, "/v1/orgs/acme/role-tasks/pending", apiKey: hostKey);

            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(pubHttp, $"/v1/orgs/acme/role-tasks/{requestId}/respond")).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(pubHttp, $"/v1/orgs/acme/role-tasks/{requestId}/respond", apiKey: orgKey)).Status);
            Assert.False(await Paid(adminHttp, "/v1/orgs/acme/state/Gate/C-ORG", apiKey: hostKey));
            var ok = await PostDecide(pubHttp, $"/v1/orgs/acme/role-tasks/{requestId}/respond", apiKey: hostKey);
            Assert.Equal(HttpStatusCode.OK, ok.Status);
            Assert.True(await Paid(adminHttp, "/v1/orgs/acme/state/Gate/C-ORG", apiKey: hostKey));
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    [Fact]
    public async Task ControlPlaneRequestId_UsesHostSecretWhenOrgBindingsOmitServer()
    {
        var tmp = NewDir();
        try
        {
            var spec = await WriteSpec(tmp);
            const string orgBindings = """
                [actors]
                backend = "in_memory"
                """;
            var shared = await ParkedOrgRequestId(tmp, spec, "shared-host-key", orgBindings, "C-INH");
            var sharedAgain = await ParkedOrgRequestId(tmp, spec, "shared-host-key", orgBindings, "C-INH");
            var open = await ParkedOrgRequestId(tmp, spec, adminKey: null, orgBindings, "C-INH");
            Assert.Equal(shared, sharedAgain);
            Assert.NotEqual(shared, open);
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    [Fact]
    public async Task DeferredDecide_HmacStillRequiresSignature_AndDoesNotUseTheAdminKey()
    {
        var tmp = NewDir();
        try
        {
            var spec = await WriteSpec(tmp);
            var bindings = Path.Combine(tmp, "hmac.toml");
            const string secret = "test-approval-secret";
            const string adminKey = "hmac-admin-key";
            await File.WriteAllTextAsync(bindings, $"""
                [server]
                admin_api_key = "{adminKey}"
                role_task_hmac_secret = "{secret}"
                role_principal.FinanceLead = "*@finance.corp"
                """);
            var port = FreePort();
            await using var server = await Start(spec, bindings, port, adminPort: null, "deferred", ui: false);
            using var http = Client(port);
            await PostClaim(http, "/v1/ingress/Gate/Claim", "C-HI", 300);
            var requestId = await WaitForRequestId(http, "/v1/role-tasks/pending", adminKey);

            var unsigned = await PostDecide(http, $"/v1/role-tasks/{requestId}/respond", apiKey: adminKey);
            Assert.Equal(HttpStatusCode.Forbidden, unsigned.Status);
            Assert.False(await Paid(http, "/v1/state/Gate/C-HI", adminKey));

            var verifier = new SignedRoleTaskVerifier("DeferredGate", secret);
            var approveBody = new Dictionary<string, object?> { ["approved"] = true };
            var approveSha = RoleTaskCodec.ComputeResponseSha256(
                new RoleTaskDecl("ApproveClaim", [], "Approve", [new RoleTaskResponseFieldDecl("approved", "Bool", false, null)], new IdentExpr("approved")),
                approveBody);
            var exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
            var bad = verifier.Sign("C-HI", "Gate", "C-HI", "FinanceLead", "ApproveClaim", "C-HI", requestId, "intern@other.org", approveSha, exp);
            var denied = await PostDecide(http, $"/v1/role-tasks/{requestId}/respond", body: JsonSerializer.Serialize(new
            {
                response = approveBody,
                principal = "intern@other.org",
                expiresAt = exp,
                signatureHex = bad
            }));
            Assert.Equal(HttpStatusCode.Forbidden, denied.Status);

            var good = verifier.Sign("C-HI", "Gate", "C-HI", "FinanceLead", "ApproveClaim", "C-HI", requestId, "cfo@finance.corp", approveSha, exp);
            var ok = await PostDecide(http, $"/v1/role-tasks/{requestId}/respond", body: JsonSerializer.Serialize(new
            {
                response = approveBody,
                principal = "cfo@finance.corp",
                reason = "signed",
                expiresAt = exp,
                signatureHex = good
            }));
            Assert.Equal(HttpStatusCode.OK, ok.Status);
            Assert.True(await Paid(http, "/v1/state/Gate/C-HI", adminKey));
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    [Fact]
    public async Task DeferredDecide_JwtStillRequiresARoleToken()
    {
        var tmp = NewDir();
        try
        {
            var spec = await WriteSpec(tmp);
            var bindings = Path.Combine(tmp, "jwt.toml");
            const string jwtSecret = "super-long-hs256-jwt-signing-secret-for-tests-32+bytes";
            const string issuer = "https://idp.autoorg.test";
            const string audience = "api://autoorg-server";
            await File.WriteAllTextAsync(bindings, $"""
                [server]
                jwt_hmac_secret = "{jwtSecret}"
                jwt_issuer = "{issuer}"
                jwt_audience = "{audience}"
                """);
            var port = FreePort();
            await using var server = await Start(spec, bindings, port, adminPort: null, "deferred", ui: false);
            using var http = Client(port);
            await PostClaim(http, "/v1/ingress/Gate/Claim", "C-JWT", 300);
            var requestId = await WaitForRequestId(http, "/v1/role-tasks/pending", bearer: CreateJwt(jwtSecret, issuer, audience, "cfo@finance.corp", "FinanceLead"));

            var unknown = await PostDecide(http, "/v1/role-tasks/apr_unknown/respond");
            Assert.Equal(HttpStatusCode.Unauthorized, unknown.Status);
            Assert.Contains("Bearer JWT", unknown.Body, StringComparison.Ordinal);

            var anon = await PostDecide(http, $"/v1/role-tasks/{requestId}/respond");
            Assert.Equal(HttpStatusCode.Unauthorized, anon.Status);
            Assert.Contains("Bearer JWT", anon.Body, StringComparison.Ordinal);

            var intern = await PostDecide(http, $"/v1/role-tasks/{requestId}/respond", bearer: CreateJwt(jwtSecret, issuer, audience, "intern@other.org", "Intern"));
            Assert.Equal(HttpStatusCode.Forbidden, intern.Status);
            Assert.False(await Paid(http, "/v1/state/Gate/C-JWT", bearer: CreateJwt(jwtSecret, issuer, audience, "cfo@finance.corp", "FinanceLead")));

            var ok = await PostDecide(http, $"/v1/role-tasks/{requestId}/respond", bearer: CreateJwt(jwtSecret, issuer, audience, "cfo@finance.corp", "FinanceLead"));
            Assert.Equal(HttpStatusCode.OK, ok.Status);
            Assert.True(await Paid(http, "/v1/state/Gate/C-JWT", bearer: CreateJwt(jwtSecret, issuer, audience, "cfo@finance.corp", "FinanceLead")));
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    [Fact]
    public async Task InteractiveResolve_RequiresAdminKeyWhenConfigured_AndStaysOpenForLocalUi()
    {
        var tmp = NewDir();
        try
        {
            var spec = await WriteSpec(tmp);
            var bindings = Path.Combine(tmp, "ui.toml");
            const string adminKey = "ui-admin-key";
            await File.WriteAllTextAsync(bindings, $"""
                [server]
                admin_api_key = "{adminKey}"
                """);
            var lockedPort = FreePort();
            await using var locked = await Start(spec, bindings, lockedPort, adminPort: null, "interactive", ui: true);
            using var lockedHttp = Client(lockedPort);
            var blocked = SendClaim(lockedHttp, "/v1/ingress/Gate/Claim", "C-UI", 300);
            var requestId = await WaitForRequestId(lockedHttp, "/v1/role-tasks/pending", adminKey);
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(lockedHttp, $"/v1/role-tasks/{requestId}/respond")).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(lockedHttp, $"/api/role-tasks/{requestId}/respond")).Status);
            var resolved = await PostDecide(lockedHttp, $"/api/role-tasks/{requestId}/respond", apiKey: adminKey);
            Assert.Equal(HttpStatusCode.OK, resolved.Status);
            using (var done = await blocked)
                done.EnsureSuccessStatusCode();
            Assert.True(await Paid(lockedHttp, "/v1/state/Gate/C-UI", adminKey));
            await locked.App.StopAsync();

            var openPort = FreePort();
            await using var open = await Start(spec, bindings: null, openPort, adminPort: null, "interactive", ui: true);
            using var openHttp = Client(openPort);
            var openBlocked = SendClaim(openHttp, "/v1/ingress/Gate/Claim", "C-LOCAL", 300);
            var openId = await WaitForRequestId(openHttp, "/v1/role-tasks/pending", apiKey: null);
            var local = await PostDecide(openHttp, $"/api/role-tasks/{openId}/respond");
            Assert.Equal(HttpStatusCode.OK, local.Status);
            using (var done = await openBlocked)
                done.EnsureSuccessStatusCode();
            Assert.True(await Paid(openHttp, "/v1/state/Gate/C-LOCAL", apiKey: null));
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    [Fact]
    public async Task VisualizerDispatch_CannotForgeApprovals_OrInternalSenders()
    {
        var tmp = NewDir();
        try
        {
            var spec = await WriteSpec(tmp);
            var port = FreePort();
            await using var server = await Start(spec, bindings: null, port, adminPort: null, "deferred", ui: true);
            using var http = Client(port);
            await PostClaim(http, "/v1/ingress/Gate/Claim", "C-FORGE", 300);
            await WaitForRequestId(http, "/v1/role-tasks/pending", apiKey: null);

            foreach (var (sender, msgType) in new[] { ("Manager", "ApproveClaim"), ("FinanceLead", "Claim"), ("Gate", "Claim"), ("__timer__", "Claim"), ("Employee", "__reminder__:sla") })
            {
                var forged = await PostDecide(http, "/api/dispatch", body: JsonSerializer.Serialize(new
                {
                    correlationId = "C-FORGE", externalSender = sender, targetActor = "Gate", msgType,
                    payload = new { claim_id = "C-FORGE", role = "FinanceLead", payload_hash = "C-FORGE" }
                }));
                Assert.Equal(HttpStatusCode.Forbidden, forged.Status);
            }
            Assert.False(await Paid(http, "/v1/state/Gate/C-FORGE", apiKey: null));

            var legit = await PostDecide(http, "/api/dispatch", body: JsonSerializer.Serialize(new
            {
                correlationId = "C-UI-OK", externalSender = "Employee", targetActor = "Gate", msgType = "Claim",
                payload = new { claim_id = "C-UI-OK", amount_usd = 10 }
            }));
            Assert.Equal(HttpStatusCode.Accepted, legit.Status);
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    [Fact]
    public async Task VisualizerResolve_AcceptsGateBoundSignatures_AndRefusesReusedOnes()
    {
        var tmp = NewDir();
        try
        {
            var spec = await WriteSpec(tmp);
            var bindings = Path.Combine(tmp, "ui-signed.toml");
            const string adminKey = "ui-admin-key";
            const string secret = "ui-approval-secret";
            await File.WriteAllTextAsync(bindings, $"""
                [server]
                admin_api_key = "{adminKey}"
                role_task_hmac_secret = "{secret}"
                """);
            var port = FreePort();
            await using var server = await Start(spec, bindings, port, adminPort: null, "interactive", ui: true);
            using var http = Client(port);
            var verifier = new SignedRoleTaskVerifier("DeferredGate", secret);

            Task<HttpResponseMessage> Claim(string envelopeId) => http.PostAsync("/v1/ingress/Gate/Claim", new StringContent(JsonSerializer.Serialize(new
            {
                correlationId = "C-UI",
                sender = "Employee",
                envelopeId,
                payload = new { claim_id = "C-UI", amount_usd = 300 }
            }), Encoding.UTF8, "application/json"));

            var firstClaim = Claim("env-ui-1");
            var firstGate = await WaitForRequestId(http, "/v1/role-tasks/pending", adminKey);
            Assert.Equal(HttpStatusCode.Forbidden, (await PostDecide(http, $"/api/role-tasks/{firstGate}/respond", apiKey: adminKey)).Status);
            var approveTask = new RoleTaskDecl("ApproveClaim", [], "Approve", [new RoleTaskResponseFieldDecl("approved", "Bool", false, null)], new IdentExpr("approved"));
            var rejectBody = new Dictionary<string, object?> { ["approved"] = false };
            var rejectSha = RoleTaskCodec.ComputeResponseSha256(approveTask, rejectBody);
            var approveBody = new Dictionary<string, object?> { ["approved"] = true };
            var approveSha = RoleTaskCodec.ComputeResponseSha256(approveTask, approveBody);
            var expiresAt = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
            var rejectPayload = JsonSerializer.Serialize(new
            {
                response = rejectBody,
                principal = "cfo@finance.corp",
                expiresAt,
                signatureHex = verifier.Sign("C-UI", "Gate", "C-UI", "FinanceLead", "ApproveClaim", "C-UI", firstGate, "cfo@finance.corp", rejectSha, expiresAt)
            });
            Assert.Equal(HttpStatusCode.OK, (await PostDecide(http, $"/api/role-tasks/{firstGate}/respond", apiKey: adminKey, body: rejectPayload)).Status);
            (await firstClaim).Dispose();

            var secondClaim = Claim("env-ui-2");
            var secondGate = await WaitForRequestId(http, "/v1/role-tasks/pending", adminKey);
            Assert.NotEqual(firstGate, secondGate);
            Assert.Equal(HttpStatusCode.Forbidden, (await PostDecide(http, $"/api/role-tasks/{secondGate}/respond", apiKey: adminKey, body: rejectPayload)).Status);

            string GateBody(string taskId) => JsonSerializer.Serialize(new
            {
                response = approveBody,
                principal = "cfo@finance.corp",
                expiresAt,
                signatureHex = verifier.Sign("C-UI", "Gate", "C-UI", "FinanceLead", "ApproveClaim", "C-UI", taskId, "cfo@finance.corp", approveSha, expiresAt)
            });
            Assert.Equal(HttpStatusCode.Forbidden, (await PostDecide(http, $"/api/role-tasks/{secondGate}/respond", apiKey: adminKey, body: GateBody(firstGate))).Status);
            Assert.Equal(HttpStatusCode.OK, (await PostDecide(http, $"/api/role-tasks/{secondGate}/respond", apiKey: adminKey, body: GateBody(secondGate))).Status);
            using (var done = await secondClaim)
                done.EnsureSuccessStatusCode();
            Assert.True(await Paid(http, "/v1/state/Gate/C-UI", adminKey));
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    [Fact]
    public async Task VisualizerWrites_RejectCrossSiteRequests()
    {
        var tmp = NewDir();
        try
        {
            var spec = await WriteSpec(tmp);
            var port = FreePort();
            await using var server = await Start(spec, bindings: null, port, adminPort: null, "interactive", ui: true);
            using var http = Client(port);
            const string body = """{"interactive":false}""";

            async Task<HttpStatusCode> Send(string path, string contentType, string? origin = null, string? fetchSite = null)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, contentType) };
                if (origin is not null) req.Headers.Add("Origin", origin);
                if (fetchSite is not null) req.Headers.Add("Sec-Fetch-Site", fetchSite);
                using var resp = await http.SendAsync(req);
                return resp.StatusCode;
            }

            foreach (var path in new[] { "/api/dispatch", "/api/role-tasks/mode", "/api/role-tasks/apr_x/respond", "/api/memory/Any/curate" })
            {
                Assert.Equal(HttpStatusCode.UnsupportedMediaType, await Send(path, "text/plain"));
                Assert.Equal(HttpStatusCode.Forbidden, await Send(path, "application/json", origin: "https://evil.example"));
                Assert.Equal(HttpStatusCode.Forbidden, await Send(path, "application/json", origin: $"http://127.0.0.1:{port + 1}"));
                Assert.Equal(HttpStatusCode.Forbidden, await Send(path, "application/json", fetchSite: "cross-site"));
            }
            Assert.Equal(HttpStatusCode.OK, await Send("/api/role-tasks/mode", "application/json", origin: $"http://127.0.0.1:{port}", fetchSite: "same-origin"));
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    [Fact]
    public async Task AdminWrites_RequireTheAdminCredential_NotTheIngressSecret()
    {
        var tmp = NewDir();
        try
        {
            var spec = await WriteSpec(tmp);
            var bindings = Path.Combine(tmp, "admin-only.toml");
            const string adminKey = "write-admin-key";
            await File.WriteAllTextAsync(bindings, $"""
                [server]
                admin_api_key = "{adminKey}"
                """);
            var port = FreePort();
            await using var server = await Start(spec, bindings, port, adminPort: null, "deferred", ui: true);
            using var http = Client(port);
            var dispatch = JsonSerializer.Serialize(new { externalSender = "Employee", targetActor = "Gate", msgType = "Claim", payload = new { claim_id = "C-W", amount_usd = 10 } });
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(http, "/api/dispatch", body: dispatch)).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(http, "/api/role-tasks/mode", body: """{"interactive":true}""")).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(http, "/v1/memories/Any/curate", body: "{}")).Status);
            Assert.Equal(HttpStatusCode.Accepted, (await PostDecide(http, "/api/dispatch", apiKey: adminKey, body: dispatch)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await PostDecide(http, "/v1/memories/Any/curate", apiKey: adminKey, body: "{}")).Status);
            await server.App.StopAsync();

            // With no admin credential, writes are allowed only on a loopback bind.
            var widePort = FreePort();
            await using var wide = await Start(spec, bindings: null, widePort, adminPort: null, "deferred", ui: true, bindHost: "0.0.0.0");
            using var wideHttp = Client(widePort);
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(wideHttp, "/api/dispatch", body: dispatch)).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(wideHttp, "/v1/memories/Any/curate", body: "{}")).Status);
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    [Fact]
    public async Task ControlPlaneMutations_RequireAdminRole_AndNeverTheIngressSecret()
    {
        var tmp = NewDir();
        try
        {
            var spec = await WriteSpec(tmp);
            const string jwtSecret = "control-plane-jwt-secret-0123456789abcdef";
            const string ingressSecret = "cp-ingress-secret";
            var bindings = Path.Combine(tmp, "cp-jwt.toml");
            await File.WriteAllTextAsync(bindings, $"""
                [server]
                jwt_hmac_secret = "{jwtSecret}"
                jwt_issuer = "aorg-test"
                jwt_audience = "aorg-api"
                ingress_hmac_secret = "{ingressSecret}"
                """);
            var pub = FreePort();
            var admin = FreePort();
            await using var server = await StartApi(bindings, pub, admin);
            using var adminHttp = Client(admin);

            var source = await File.ReadAllTextAsync(spec);
            var deployBody = JsonSerializer.Serialize(new { aorgSource = source });
            async Task<HttpStatusCode> DeployWith(Action<HttpRequestMessage> auth)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/orgs/acme/deploy") { Content = new StringContent(deployBody, Encoding.UTF8, "application/json") };
                auth(req);
                using var resp = await adminHttp.SendAsync(req);
                return resp.StatusCode;
            }

            Assert.Equal(HttpStatusCode.Unauthorized, await DeployWith(_ => { }));
            Assert.Equal(HttpStatusCode.Unauthorized, await DeployWith(r => r.Headers.Add("X-AutoOrg-Signature",
                SignedRoleTaskVerifier.ComputeWebhookSignature(ingressSecret, Encoding.UTF8.GetBytes(deployBody)))));
            var approverJwt = CreateJwt(jwtSecret, "aorg-test", "aorg-api", "cfo@finance.corp", "FinanceLead");
            Assert.Equal(HttpStatusCode.Unauthorized, await DeployWith(r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", approverJwt)));
            var adminJwt = CreateJwt(jwtSecret, "aorg-test", "aorg-api", "ops@corp", ServerSecurityPolicy.DefaultAdminRole);
            Assert.Equal(HttpStatusCode.OK, await DeployWith(r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt)));
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    [Theory]
    [InlineData("api")]
    [InlineData("appliance")]
    public async Task Rendezvous_RefusesToStartWithoutClusterSecret_OnANonLoopbackBind(string mode)
    {
        var tmp = NewDir();
        try
        {
            var spec = await WriteSpec(tmp);
            var port = FreePort();
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
                {
                    Mode = mode,
                    SpecPath = mode == "api" ? null : spec,
                    MockTools = true,
                    ClusterMode = "rendezvous",
                    BindHost = "0.0.0.0",
                    Port = port,
                    PodIp = "127.0.0.1",
                    PodIpOrigin = AdvertisedAddressResolver.ConfigSource,
                    StaticPeers = [new ClusterPeer("127.0.0.1", $"http://127.0.0.1:{port}")]
                }));
            Assert.Contains("--cluster-secret", ex.Message);
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    [Theory]
    [InlineData("/v1/flights/")]
    [InlineData("//v1/flights")]
    [InlineData("/ring/")]
    [InlineData("/V1/Approvals/Pending/")]
    [InlineData("/v1/state/")]
    [InlineData("/")]
    [InlineData("/v1/orgs/acme/deploy/")]
    [InlineData("/v1/orgs/acme/role-tasks/pending/")]
    public void AdminPortIsolation_NormalizesPaths(string path)
        => Assert.True(ServerSecurityPolicy.IsAdminOrInternalPath(new PathString(path)));

    [Theory]
    [InlineData("/healthz")]
    [InlineData("/v1/ingress/Gate/Claim")]
    [InlineData("/ingress/Gate/Claim/")]
    [InlineData("/v1/role-tasks/apr_1/respond")]
    [InlineData("/v1/role-tasks/callback/")]
    [InlineData("/v1/orgs/acme/ingress/Gate/Claim")]
    [InlineData("/v1/orgs/acme/role-tasks/apr_1/respond")]
    [InlineData("/v1/orgs/acme/role-tasks/callback")]
    public void AdminPortIsolation_KeepsPublicDataPlaneRoutes(string path)
        => Assert.False(ServerSecurityPolicy.IsAdminOrInternalPath(new PathString(path)));

    [Fact]
    public async Task AdminPortIsolation_TrailingSlashDoesNotExposeAdminRoutesOnThePublicPort()
    {
        var tmp = NewDir();
        try
        {
            var spec = await WriteSpec(tmp);
            var port = FreePort();
            var adminPort = FreePort();
            await using var server = await Start(spec, bindings: null, port, adminPort, "deferred", ui: false);
            using var pub = Client(port);
            foreach (var path in new[] { "/v1/flights/", "/ring/", "/v1/role-tasks/pending/", "/V1/FLIGHTS" })
                Assert.Equal(HttpStatusCode.NotFound, (await pub.GetAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Client(adminPort).GetAsync("/v1/flights/")).StatusCode);
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    [Fact]
    public void IngressSignature_MatchesTheDocumentedCanonicalString()
    {
        const string secret = "kat-secret";
        var body = Encoding.UTF8.GetBytes("""{"x":1}""");
        const string canonical = "4:POST;22:/v1/ingress/Gate/Claim;8:Employee;6:corr-1;5:idem1;10:1700000000\n{\"x\":1}";
        var expected = "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        Assert.Equal(expected, SignedRoleTaskVerifier.ComputeIngressSignature(secret, "post", "/v1/ingress/Gate/Claim", "Employee", "corr-1", "idem1", "1700000000", body));

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var sig = SignedRoleTaskVerifier.ComputeIngressSignature(secret, "POST", "/p", "Employee", "corr-1", "idem1", now, body);
        Assert.True(SignedRoleTaskVerifier.VerifyIngressSignature(secret, "POST", "/p", "Employee", "corr-1", "idem1", now, body, sig));
        Assert.False(SignedRoleTaskVerifier.VerifyIngressSignature(secret, "POST", "/p", "Employee", "corr-2", "idem1", now, body, sig));
        var noTs = SignedRoleTaskVerifier.ComputeIngressSignature(secret, "POST", "/p", "Employee", "corr-1", "idem1", "", body);
        Assert.False(SignedRoleTaskVerifier.VerifyIngressSignature(secret, "POST", "/p", "Employee", "corr-1", "idem1", "", body, noTs));
    }

    [Fact]
    public async Task Ingress_SignatureCoversHeaderCorrelation_AndRequiresTimestamp()
    {
        var tmp = NewDir();
        try
        {
            var spec = await WriteSpec(tmp);
            const string secret = "hdr-ingress-secret";
            var bindings = Path.Combine(tmp, "ingress.toml");
            await File.WriteAllTextAsync(bindings, $"""
                [server]
                ingress_hmac_secret = "{secret}"
                """);
            var port = FreePort();
            await using var server = await Start(spec, bindings, port, adminPort: null, "deferred", ui: false);
            using var http = Client(port);
            const string path = "/v1/ingress/Gate/Claim";
            var body = JsonSerializer.Serialize(new { payload = new { claim_id = "C-HDR", amount_usd = 10 } });
            var bytes = Encoding.UTF8.GetBytes(body);

            async Task<HttpStatusCode> Send(string? ts, string sig, string corrHeader, string sender = "Employee")
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                req.Headers.Add("X-Sender", sender);
                req.Headers.Add("X-Correlation-Id", corrHeader);
                req.Headers.Add("Idempotency-Key", "idem-hdr");
                if (ts is not null) req.Headers.Add("X-AutoOrg-Timestamp", ts);
                req.Headers.Add("X-AutoOrg-Signature", sig);
                using var resp = await http.SendAsync(req);
                return resp.StatusCode;
            }

            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            var sig = SignedRoleTaskVerifier.ComputeIngressSignature(secret, "POST", path, "Employee", "C-HDR", "idem-hdr", ts, bytes);
            Assert.Equal(HttpStatusCode.Unauthorized, await Send(null, SignedRoleTaskVerifier.ComputeWebhookSignature(secret, bytes), "C-HDR"));
            Assert.Equal(HttpStatusCode.Unauthorized, await Send(ts, sig, "C-OTHER"));
            Assert.Equal(HttpStatusCode.Unauthorized, await Send(ts, sig, "C-HDR", sender: "Contractor"));
            Assert.Equal(HttpStatusCode.OK, await Send(ts, sig, "C-HDR"));
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    private static async Task<string> ParkedOrgRequestId(string tmp, string spec, string? adminKey, string orgBindings, string claimId)
    {
        string? hostBindings = null;
        if (adminKey is not null)
        {
            hostBindings = Path.Combine(tmp, $"host-{adminKey}.toml");
            await File.WriteAllTextAsync(hostBindings, $"""
                [server]
                admin_api_key = "{adminKey}"
                """);
        }
        var pub = FreePort();
        var admin = FreePort();
        await using var server = await StartApi(hostBindings, pub, admin);
        using var pubHttp = Client(pub);
        using var adminHttp = Client(admin);
        await Deploy(adminHttp, spec, adminKey, orgBindings);
        await PostClaim(pubHttp, "/v1/orgs/acme/ingress/Gate/Claim", claimId, 300);
        return await WaitForRequestId(adminHttp, "/v1/orgs/acme/role-tasks/pending", adminKey);
    }

    private static async Task<string> ParkedRequestId(string tmp, string spec, string? adminKey, string claimId)
    {
        string? bindings = null;
        if (adminKey is not null)
        {
            bindings = Path.Combine(tmp, $"bind-{adminKey}.toml");
            await File.WriteAllTextAsync(bindings, $"""
                [server]
                admin_api_key = "{adminKey}"
                """);
        }
        var port = FreePort();
        await using var server = await Start(spec, bindings, port, adminPort: null, "deferred", ui: false);
        using var http = Client(port);
        await PostClaim(http, "/v1/ingress/Gate/Claim", claimId, 300);
        return await WaitForRequestId(http, "/v1/role-tasks/pending", adminKey);
    }

    [Fact]
    public async Task OrleansDecide_ListsParkedGateAndDeliversSignedApprovalToTheGrain()
    {
        var tmp = NewDir();
        try
        {
            var spec = await WriteSpec(tmp);
            const string secret = "approval-secret-for-orleans";
            var bindings = Path.Combine(tmp, "orl.toml");
            await File.WriteAllTextAsync(bindings, $"""
                [server]
                role_task_hmac_secret = "{secret}"
                role_principal.FinanceLead = "*@finance.corp"
                """);

            var webhookBindings = Path.Combine(tmp, "orl-webhook.toml");
            await File.WriteAllTextAsync(webhookBindings, $"""
                [server]
                role_task_hmac_secret = "{secret}"
                role_task_webhook_url = "http://127.0.0.1:9/notify"
                """);
            await Assert.ThrowsAsync<NotSupportedException>(async () => await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = spec, BindingsPath = webhookBindings, MockTools = true, RoleTaskModeOverride = "webhook",
                ClusterMode = "orleans", OrleansUseLocalhost = true, Port = FreePort()
            }));

            var port = FreePort();
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = spec, BindingsPath = bindings, MockTools = true, RoleTaskModeOverride = "deferred",
                ClusterMode = "orleans", OrleansUseLocalhost = true,
                OrleansSiloPort = FreePort(), OrleansGatewayPort = FreePort(),
                BindHost = "127.0.0.1", Port = port, PodIp = "127.0.0.1",
                PodIpOrigin = AdvertisedAddressResolver.ConfigSource
            });
            await server.App.StartAsync();
            using var http = Client(port);
            await PostClaim(http, "/v1/ingress/Gate/Claim", "C-ORL", 300);
            var requestId = await WaitForRequestId(http, "/v1/role-tasks/pending");
            Assert.False(await Paid(http, "/v1/state/Gate/C-ORL"));

            var unsigned = await PostDecide(http, $"/v1/role-tasks/{requestId}/respond");
            Assert.Equal(HttpStatusCode.Forbidden, unsigned.Status);

            var verifier = new SignedRoleTaskVerifier("DeferredGate", secret);
            var approveBody = new Dictionary<string, object?> { ["approved"] = true };
            var approveSha = RoleTaskCodec.ComputeResponseSha256(
                new RoleTaskDecl("ApproveClaim", [], "Approve", [new RoleTaskResponseFieldDecl("approved", "Bool", false, null)], new IdentExpr("approved")),
                approveBody);
            var expiresAt = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
            var body = JsonSerializer.Serialize(new
            {
                response = approveBody,
                principal = "cfo@finance.corp",
                expiresAt,
                signatureHex = verifier.Sign("C-ORL", "Gate", "C-ORL", "FinanceLead", "ApproveClaim", "C-ORL", requestId, "cfo@finance.corp", approveSha, expiresAt)
            });
            var ok = await PostDecide(http, $"/v1/role-tasks/{requestId}/respond", body: body);
            Assert.Equal(HttpStatusCode.OK, ok.Status);
            Assert.True(await Paid(http, "/v1/state/Gate/C-ORL"));
            Assert.Equal(0, await PendingCount(http, "/v1/role-tasks/pending", null));

            var replay = await PostDecide(http, $"/v1/role-tasks/{requestId}/respond", body: body);
            Assert.Equal(HttpStatusCode.NotFound, replay.Status);
            await server.App.StopAsync();
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    private static string? ErrorOf(string body)
        => JsonDocument.Parse(body).RootElement.TryGetProperty("error", out var error) ? error.GetString() : null;

    private static async Task<BuiltApplianceServer> Start(string spec, string? bindings, int port, int? adminPort, string mode, bool ui, string bindHost = "127.0.0.1")
    {
        var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            SpecPath = spec,
            BindingsPath = bindings,
            MockTools = true,
            RoleTaskModeOverride = mode,
            EnableUi = ui,
            BindHost = bindHost,
            Port = port,
            AdminPort = adminPort,
            PodIp = "127.0.0.1",
            PodIpOrigin = AdvertisedAddressResolver.ConfigSource
        });
        await server.App.StartAsync();
        return server;
    }

    private static async Task<BuiltApplianceServer> StartApi(string? bindings, int port, int adminPort, string bindHost = "127.0.0.1", IOrgRegistryStore? registry = null)
    {
        var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            Mode = "api",
            RegistryStoreOverride = registry,
            BindingsPath = bindings,
            MockTools = true,
            RoleTaskModeOverride = "deferred",
            BindHost = bindHost,
            Port = port,
            AdminPort = adminPort,
            PodIp = "127.0.0.1",
            PodIpOrigin = AdvertisedAddressResolver.ConfigSource
        });
        await server.App.StartAsync();
        return server;
    }

    private static async Task Deploy(HttpClient adminHttp, string specPath, string? apiKey = null, string? bindingsToml = null)
    {
        var (status, body) = await TryDeploy(adminHttp, specPath, apiKey, bindingsToml);
        Assert.True((int)status is >= 200 and < 300, body);
    }

    private static async Task<(HttpStatusCode Status, string Body)> TryDeploy(HttpClient adminHttp, string specPath, string? apiKey = null, string? bindingsToml = null)
    {
        var source = await File.ReadAllTextAsync(specPath);
        var payload = new Dictionary<string, string> { ["aorgSource"] = source };
        if (bindingsToml is not null)
            payload["bindingsToml"] = bindingsToml;
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/orgs/acme/deploy");
        if (apiKey is not null)
            req.Headers.Add("X-AutoOrg-Api-Key", apiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await adminHttp.SendAsync(req);
        return (resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    private static Task<HttpResponseMessage> SendClaim(HttpClient http, string path, string id, int amount)
    {
        var body = JsonSerializer.Serialize(new
        {
            correlationId = id,
            sender = "Employee",
            envelopeId = "env-" + id,
            payload = new { claim_id = id, amount_usd = amount }
        });
        return http.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/json"));
    }

    private static async Task PostClaim(HttpClient http, string path, string id, int amount)
    {
        using var resp = await SendClaim(http, path, id, amount);
        var text = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, text);
    }

    private static async Task<string> WaitForRequestId(HttpClient http, string path, string? apiKey = null, string? bearer = null)
    {
        for (var i = 0; i < 40; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, path);
            if (apiKey is not null)
                req.Headers.Add("X-AutoOrg-Api-Key", apiKey);
            if (bearer is not null)
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var resp = await http.SendAsync(req);
            var text = await resp.Content.ReadAsStringAsync();
            Assert.True(resp.IsSuccessStatusCode, text);
            var pending = JsonDocument.Parse(text).RootElement.GetProperty("pending");
            if (pending.GetArrayLength() > 0)
                return pending[0].GetProperty("taskId").GetString()!;
            await Task.Delay(50);
        }
        throw new TimeoutException($"No pending approval at {path}");
    }

    private static async Task<int> PendingCount(HttpClient http, string path, string? apiKey)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        if (apiKey is not null)
            req.Headers.Add("X-AutoOrg-Api-Key", apiKey);
        using var resp = await http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement.GetProperty("pending").GetArrayLength();
    }

    private static async Task<bool> Paid(HttpClient http, string path, string? apiKey = null, string? bearer = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        if (apiKey is not null)
            req.Headers.Add("X-AutoOrg-Api-Key", apiKey);
        if (bearer is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var resp = await http.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("fields").GetProperty("paid").GetBoolean();
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostDecide(
        HttpClient http,
        string path,
        string? bearer = null,
        string? apiKey = null,
        string body = """{"response":{"approved":true}}""")
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path);
        if (bearer is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (apiKey is not null)
            req.Headers.Add("X-AutoOrg-Api-Key", apiKey);
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var resp = await http.SendAsync(req);
        return (resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    private static string CreateJwt(string secret, string issuer, string audience, string username, string role)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer,
            audience,
            [new Claim("preferred_username", username), new Claim("sub", username), new Claim("roles", role)],
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static HttpClient Client(int port)
        => new() { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(20) };

    private static async Task<string> WriteSpec(string dir)
    {
        var path = Path.Combine(dir, "gate.aorg");
        await File.WriteAllTextAsync(path, GateSpec);
        return path;
    }

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-decide-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, true); } catch { }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

public sealed class DeferredDecideSignatureReservationTests
{
    private static readonly OrgSpec MinimalSpec = AorgParser.Parse("""
        org Org version "1.0.0" {
          role Lead { sla: 1h on_timeout -> expire }
          role_task Approve() { prompt: "Approve?" response { approved: Bool } authorizes when approved }
          actor Gate keyed_by(id: Id) {
            state { done: Bool = false }
            on r: Approve from Lead { done = r.approved }
          }
        }
        """);

    private static DeferredRoleTaskRecord Gate(string taskId, string key) => new(
        taskId, "org", "corr", "Gate", key, "id", "Lead", "Approve", "hash",
        new Dictionary<string, object?>(), RoleTaskCodec.BuildSchema(MinimalSpec, MinimalSpec.RoleTaskDecls[0]),
        new Dictionary<string, object?>(), DateTimeOffset.UtcNow);

    [Fact]
    public async Task TaskSignature_IsReservedForOneTask_BeforeDelivery()
    {
        var store = new InMemoryDeferredRoleTaskStore();
        await store.UpsertAsync(Gate("gate-a", "k1"), CancellationToken.None);
        await store.UpsertAsync(Gate("gate-b", "k2"), CancellationToken.None);
        var inbox = new DeferredRoleTaskInbox(store, "org");
        var verifier = new SignedRoleTaskVerifier("Org", "secret");
        var response = new Dictionary<string, object?> { ["approved"] = true };
        var respSha = RoleTaskCodec.ComputeResponseSha256(MinimalSpec.RoleTaskDecls[0], response);
        var exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var sig = verifier.Sign("corr", "Gate", "k1", "Lead", "Approve", "hash", "gate-a", "lead@x", respSha, exp);
        var security = new ServerSecurityPolicy(null);
        var deliveringA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new List<string>();

        Task Submit(DeferredRoleTaskRecord r, string _, Dictionary<string, object?> __, CancellationToken ___)
        {
            lock (delivered) delivered.Add(r.TaskId);
            if (r.TaskId != "gate-a") return Task.CompletedTask;
            deliveringA.TrySetResult();
            return releaseA.Task;
        }

        var decideA = inbox.RespondAsync(MinimalSpec, Submit, "gate-a", response, "lead@x", "ok", sig, exp, verifier, security,
            new DefaultHttpContext(), "pod", CancellationToken.None);
        await deliveringA.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var decideB = await inbox.RespondAsync(MinimalSpec, Submit, "gate-b", response, "lead@x", "ok", sig, exp, verifier, security,
            new DefaultHttpContext(), "pod", CancellationToken.None);
        Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(decideB).StatusCode);

        releaseA.SetResult();
        await decideA.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["gate-a"], delivered);
    }
}
