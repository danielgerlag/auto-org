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
using Microsoft.IdentityModel.Tokens;

namespace AutoOrg.Tests;

public sealed class ApprovalDecideAuthTests
{
    private const string GateSpec = """
        org DeferredGate version "1.0.0" {
          msg Claim(claim_id: Id, amount_usd: Int)
          msg ApprovalGranted(claim_id: Id, role: Str, payload_hash: Hash)
          tool PayoutApi {
            effect: external_irreversible
            op transfer(claim_id: Id, amount_usd: Int) -> Str
          }
          role FinanceLead {
            sla: 1h on_timeout -> default_reject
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
                request_approval {FinanceLead} on_hash claim_id
              }
            }
            on sig: ApprovalGranted from FinanceLead {
              require !paid && pending_usd > 0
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
        const string scope = "org", corr = "C1", actor = "Gate", key = "C1", role = "FinanceLead", hash = "h1", effect = "effect-a";
        var plain = DeferredApprovalInbox.RequestIdFor(scope, corr, actor, key, role, hash, effect);
        var blankKey = DeferredApprovalInbox.RequestIdFor(scope, corr, actor, key, role, hash, effect, "  ");
        Assert.Equal(plain, blankKey);

        var raw = string.Join("\n", scope, corr, actor, key, role, hash, effect);
        var expect = "apr_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant()[..32];
        Assert.Equal(expect, plain);

        var keyed = DeferredApprovalInbox.RequestIdFor(scope, corr, actor, key, role, hash, effect, "same-secret");
        Assert.Equal(keyed, DeferredApprovalInbox.RequestIdFor(scope, corr, actor, key, role, hash, effect, "same-secret"));
        Assert.NotEqual(plain, keyed);
        Assert.NotEqual(keyed, DeferredApprovalInbox.RequestIdFor(scope, corr, actor, key, role, hash, effect, "other-secret"));
        Assert.Equal(36, keyed.Length);

        Assert.Equal("admin", DeferredApprovalInbox.IdKeyFrom(new ServerBindingEntry(AdminApiKey: "admin", ApprovalHmacSecret: "hmac")));
        Assert.Equal("hmac", DeferredApprovalInbox.IdKeyFrom(new ServerBindingEntry(ApprovalHmacSecret: "hmac")));
        Assert.Null(DeferredApprovalInbox.IdKeyFrom(new ServerBindingEntry()));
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
            var requestId = await WaitForRequestId(adminHttp, "/v1/approvals/pending", adminKey);
            Assert.StartsWith("apr_", requestId);

            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(pubHttp, $"/v1/approvals/{requestId}/decide")).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(adminHttp, $"/v1/approvals/{requestId}/decide")).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(pubHttp, $"/v1/approvals/{requestId}/decide", apiKey: "wrong-key")).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(pubHttp, "/v1/approvals/apr_does_not_exist/decide")).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await PostDecide(pubHttp, "/v1/approvals/apr_does_not_exist/decide", bearer: adminKey)).Status);
            Assert.Equal(1, await PendingCount(adminHttp, "/v1/approvals/pending", adminKey));
            Assert.False(await Paid(adminHttp, "/v1/state/Gate/C-HI", adminKey));

            var ok = await PostDecide(pubHttp, $"/v1/approvals/{requestId}/decide", bearer: adminKey);
            Assert.Equal(HttpStatusCode.OK, ok.Status);
            Assert.Contains("\"resolved\":true", ok.Body, StringComparison.Ordinal);
            Assert.True(await Paid(adminHttp, "/v1/state/Gate/C-HI", adminKey));

            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(pubHttp, $"/v1/approvals/{requestId}/decide")).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await PostDecide(pubHttp, $"/v1/approvals/{requestId}/decide", apiKey: adminKey)).Status);

            await PostClaim(pubHttp, "/v1/ingress/Gate/Claim", "C-HI-2", 400);
            var second = await WaitForRequestId(adminHttp, "/v1/approvals/pending", adminKey);
            var byHeader = await PostDecide(adminHttp, $"/v1/approvals/{second}/decide", apiKey: adminKey);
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
            var requestId = await WaitForRequestId(http, "/v1/approvals/pending", apiKey: null);
            var allowed = await PostDecide(http, $"/v1/approvals/{requestId}/decide");
            Assert.Equal(HttpStatusCode.OK, allowed.Status);
            Assert.True(await Paid(http, "/v1/state/Gate/C-LOCAL", apiKey: null));
            await appliance.App.StopAsync();

            var openPort = FreePort();
            var openAdmin = FreePort();
            await using var wide = await Start(spec, bindings: null, openPort, openAdmin, "deferred", ui: true, bindHost: "0.0.0.0");
            using var widePub = Client(openPort);
            using var wideAdmin = Client(openAdmin);
            await PostClaim(widePub, "/v1/ingress/Gate/Claim", "C-OPEN", 300);
            var wideId = await WaitForRequestId(wideAdmin, "/v1/approvals/pending", apiKey: null);
            var deniedPub = await PostDecide(widePub, $"/v1/approvals/{wideId}/decide");
            var deniedAdmin = await PostDecide(wideAdmin, $"/v1/approvals/{wideId}/decide");
            Assert.Equal(HttpStatusCode.Unauthorized, deniedPub.Status);
            Assert.Equal(HttpStatusCode.Unauthorized, deniedAdmin.Status);
            Assert.Equal(ServerSecurityPolicy.MissingApprovalCredentialError, ErrorOf(deniedPub.Body));
            Assert.Equal(ServerSecurityPolicy.MissingApprovalCredentialError, ErrorOf(deniedAdmin.Body));
            Assert.False(await Paid(wideAdmin, "/v1/state/Gate/C-OPEN", apiKey: null));

            var resolveDenied = await PostDecide(wideAdmin, "/api/approvals/apr_any/resolve");
            Assert.Equal(HttpStatusCode.Unauthorized, resolveDenied.Status);
            Assert.Equal(ServerSecurityPolicy.MissingApprovalCredentialError, ErrorOf(resolveDenied.Body));
            await wide.App.StopAsync();

            var cpPort = FreePort();
            var cpAdmin = FreePort();
            await using var plane = await StartApi(bindings: null, cpPort, cpAdmin, bindHost: "127.0.0.1");
            using var pub = Client(cpPort);
            using var adm = Client(cpAdmin);
            await Deploy(adm, spec);
            await PostClaim(pub, "/v1/orgs/acme/ingress/Gate/Claim", "C-CP", 300);
            var orgRequest = await WaitForRequestId(adm, "/v1/orgs/acme/approvals/pending", apiKey: null);
            var orgOk = await PostDecide(pub, $"/v1/orgs/acme/approvals/{orgRequest}/decide");
            Assert.Equal(HttpStatusCode.OK, orgOk.Status);
            Assert.True(await Paid(adm, "/v1/orgs/acme/state/Gate/C-CP", apiKey: null));
            await plane.App.StopAsync();

            var wideCp = FreePort();
            var wideCpAdmin = FreePort();
            await using var widePlane = await StartApi(bindings: null, wideCp, wideCpAdmin, bindHost: "0.0.0.0");
            using var wideCpPub = Client(wideCp);
            using var wideCpAdm = Client(wideCpAdmin);
            await Deploy(wideCpAdm, spec);
            await PostClaim(wideCpPub, "/v1/orgs/acme/ingress/Gate/Claim", "C-WIDE", 300);
            var wideOrg = await WaitForRequestId(wideCpAdm, "/v1/orgs/acme/approvals/pending", apiKey: null);
            var wideOrgDenied = await PostDecide(wideCpPub, $"/v1/orgs/acme/approvals/{wideOrg}/decide");
            var wideOrgAdminDenied = await PostDecide(wideCpAdm, $"/v1/orgs/acme/approvals/{wideOrg}/decide");
            Assert.Equal(HttpStatusCode.Unauthorized, wideOrgDenied.Status);
            Assert.Equal(HttpStatusCode.Unauthorized, wideOrgAdminDenied.Status);
            Assert.Equal(ServerSecurityPolicy.MissingApprovalCredentialError, ErrorOf(wideOrgDenied.Body));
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
            var requestId = await WaitForRequestId(adminHttp, "/v1/orgs/acme/approvals/pending", adminKey);

            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(pubHttp, $"/v1/orgs/acme/approvals/{requestId}/decide")).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(adminHttp, $"/v1/orgs/acme/approvals/{requestId}/decide")).Status);
            Assert.False(await Paid(adminHttp, "/v1/orgs/acme/state/Gate/C-CP", adminKey));

            var ok = await PostDecide(pubHttp, $"/v1/orgs/acme/approvals/{requestId}/decide", apiKey: adminKey);
            Assert.Equal(HttpStatusCode.OK, ok.Status);
            Assert.True(await Paid(adminHttp, "/v1/orgs/acme/state/Gate/C-CP", adminKey));
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    [Fact]
    public async Task ControlPlaneDecide_OrgAdminKey_WorksWhenTheHostHasNoKey()
    {
        var tmp = NewDir();
        try
        {
            var spec = await WriteSpec(tmp);
            var pub = FreePort();
            var admin = FreePort();
            await using var server = await StartApi(bindings: null, pub, admin);
            using var pubHttp = Client(pub);
            using var adminHttp = Client(admin);
            const string orgKey = "org-only-decide-key";
            await Deploy(adminHttp, spec, bindingsToml: $"""
                [server]
                admin_api_key = "{orgKey}"
                """);
            await PostClaim(pubHttp, "/v1/orgs/acme/ingress/Gate/Claim", "C-ORG", 300);
            var requestId = await WaitForRequestId(adminHttp, "/v1/orgs/acme/approvals/pending", apiKey: null);

            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(pubHttp, $"/v1/orgs/acme/approvals/{requestId}/decide")).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(pubHttp, $"/v1/orgs/acme/approvals/{requestId}/decide", apiKey: "other-key")).Status);
            var ok = await PostDecide(pubHttp, $"/v1/orgs/acme/approvals/{requestId}/decide", apiKey: orgKey);
            Assert.Equal(HttpStatusCode.OK, ok.Status);
            Assert.True(await Paid(adminHttp, "/v1/orgs/acme/state/Gate/C-ORG", apiKey: null));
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
                approval_hmac_secret = "{secret}"
                approval_role.FinanceLead = "*@finance.corp"
                """);
            var port = FreePort();
            await using var server = await Start(spec, bindings, port, adminPort: null, "deferred", ui: false);
            using var http = Client(port);
            await PostClaim(http, "/v1/ingress/Gate/Claim", "C-HI", 300);
            var requestId = await WaitForRequestId(http, "/v1/approvals/pending", adminKey);

            var unsigned = await PostDecide(http, $"/v1/approvals/{requestId}/decide", apiKey: adminKey);
            Assert.Equal(HttpStatusCode.Forbidden, unsigned.Status);
            Assert.False(await Paid(http, "/v1/state/Gate/C-HI", adminKey));

            var verifier = new SignedApprovalVerifier("DeferredGate", secret);
            var bad = verifier.Sign("C-HI", "Gate", "FinanceLead", "C-HI", "intern@other.org", true);
            var denied = await PostDecide(http, $"/v1/approvals/{requestId}/decide", body: JsonSerializer.Serialize(new
            {
                approved = true,
                principal = "intern@other.org",
                signatureHex = bad
            }));
            Assert.Equal(HttpStatusCode.Forbidden, denied.Status);

            var good = verifier.Sign("C-HI", "Gate", "FinanceLead", "C-HI", "cfo@finance.corp", true);
            var ok = await PostDecide(http, $"/v1/approvals/{requestId}/decide", body: JsonSerializer.Serialize(new
            {
                approved = true,
                principal = "cfo@finance.corp",
                reason = "signed",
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
            var requestId = await WaitForRequestId(http, "/v1/approvals/pending", bearer: CreateJwt(jwtSecret, issuer, audience, "cfo@finance.corp", "FinanceLead"));

            var unknown = await PostDecide(http, "/v1/approvals/apr_unknown/decide");
            Assert.Equal(HttpStatusCode.Unauthorized, unknown.Status);
            Assert.Contains("Bearer JWT", unknown.Body, StringComparison.Ordinal);

            var anon = await PostDecide(http, $"/v1/approvals/{requestId}/decide");
            Assert.Equal(HttpStatusCode.Unauthorized, anon.Status);
            Assert.Contains("Bearer JWT", anon.Body, StringComparison.Ordinal);

            var intern = await PostDecide(http, $"/v1/approvals/{requestId}/decide", bearer: CreateJwt(jwtSecret, issuer, audience, "intern@other.org", "Intern"));
            Assert.Equal(HttpStatusCode.Forbidden, intern.Status);
            Assert.False(await Paid(http, "/v1/state/Gate/C-JWT", bearer: CreateJwt(jwtSecret, issuer, audience, "cfo@finance.corp", "FinanceLead")));

            var ok = await PostDecide(http, $"/v1/approvals/{requestId}/decide", bearer: CreateJwt(jwtSecret, issuer, audience, "cfo@finance.corp", "FinanceLead"));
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
            var requestId = await WaitForRequestId(lockedHttp, "/v1/approvals/pending", adminKey);
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(lockedHttp, $"/v1/approvals/{requestId}/decide")).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostDecide(lockedHttp, $"/api/approvals/{requestId}/resolve")).Status);
            var resolved = await PostDecide(lockedHttp, $"/api/approvals/{requestId}/resolve", apiKey: adminKey);
            Assert.Equal(HttpStatusCode.OK, resolved.Status);
            using (var done = await blocked)
                done.EnsureSuccessStatusCode();
            Assert.True(await Paid(lockedHttp, "/v1/state/Gate/C-UI", adminKey));
            await locked.App.StopAsync();

            var openPort = FreePort();
            await using var open = await Start(spec, bindings: null, openPort, adminPort: null, "interactive", ui: true);
            using var openHttp = Client(openPort);
            var openBlocked = SendClaim(openHttp, "/v1/ingress/Gate/Claim", "C-LOCAL", 300);
            var openId = await WaitForRequestId(openHttp, "/v1/approvals/pending", apiKey: null);
            var local = await PostDecide(openHttp, $"/api/approvals/{openId}/resolve");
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
        return await WaitForRequestId(adminHttp, "/v1/orgs/acme/approvals/pending", adminKey);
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
        return await WaitForRequestId(http, "/v1/approvals/pending", adminKey);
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
                approval_hmac_secret = "{secret}"
                approval_role.FinanceLead = "*@finance.corp"
                """);

            var webhookBindings = Path.Combine(tmp, "orl-webhook.toml");
            await File.WriteAllTextAsync(webhookBindings, $"""
                [server]
                approval_hmac_secret = "{secret}"
                approval_webhook_url = "http://127.0.0.1:9/notify"
                """);
            await Assert.ThrowsAsync<NotSupportedException>(async () => await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = spec, BindingsPath = webhookBindings, MockTools = true, ApprovalModeOverride = "webhook",
                ClusterMode = "orleans", OrleansUseLocalhost = true, Port = FreePort()
            }));

            var port = FreePort();
            await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
            {
                SpecPath = spec, BindingsPath = bindings, MockTools = true, ApprovalModeOverride = "deferred",
                ClusterMode = "orleans", OrleansUseLocalhost = true,
                OrleansSiloPort = FreePort(), OrleansGatewayPort = FreePort(),
                BindHost = "127.0.0.1", Port = port, PodIp = "127.0.0.1",
                PodIpOrigin = AdvertisedAddressResolver.ConfigSource
            });
            await server.App.StartAsync();
            using var http = Client(port);
            await PostClaim(http, "/v1/ingress/Gate/Claim", "C-ORL", 300);
            var requestId = await WaitForRequestId(http, "/v1/approvals/pending");
            Assert.False(await Paid(http, "/v1/state/Gate/C-ORL"));

            var unsigned = await PostDecide(http, $"/v1/approvals/{requestId}/decide");
            Assert.Equal(HttpStatusCode.Forbidden, unsigned.Status);

            var verifier = new SignedApprovalVerifier("DeferredGate", secret);
            var expiresAt = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
            var body = JsonSerializer.Serialize(new
            {
                approved = true,
                principal = "cfo@finance.corp",
                expiresAt,
                signatureHex = verifier.SignGate("C-ORL", "Gate", "C-ORL", "FinanceLead", "C-ORL", requestId, "cfo@finance.corp", true, expiresAt)
            });
            var ok = await PostDecide(http, $"/v1/approvals/{requestId}/decide", body: body);
            Assert.Equal(HttpStatusCode.OK, ok.Status);
            Assert.True(await Paid(http, "/v1/state/Gate/C-ORL"));
            Assert.Equal(0, await PendingCount(http, "/v1/approvals/pending", null));

            var replay = await PostDecide(http, $"/v1/approvals/{requestId}/decide", body: body);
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
            ApprovalModeOverride = mode,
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

    private static async Task<BuiltApplianceServer> StartApi(string? bindings, int port, int adminPort, string bindHost = "127.0.0.1")
    {
        var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            Mode = "api",
            BindingsPath = bindings,
            MockTools = true,
            ApprovalModeOverride = "deferred",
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
        var source = await File.ReadAllTextAsync(specPath);
        var payload = new Dictionary<string, string> { ["aorgSource"] = source };
        if (bindingsToml is not null)
            payload["bindingsToml"] = bindingsToml;
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/orgs/acme/deploy");
        if (apiKey is not null)
            req.Headers.Add("X-AutoOrg-Api-Key", apiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await adminHttp.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, body);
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
                return pending[0].GetProperty("requestId").GetString()!;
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
        string body = """{"approved":true}""")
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
