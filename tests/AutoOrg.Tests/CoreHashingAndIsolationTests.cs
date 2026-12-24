using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using AutoOrg.Core;

namespace AutoOrg.Tests;

public class CoreHashingAndIsolationTests
{
    private static string LawHash(string src) => OrgBundle.ComputeHashes(AorgParser.Parse(src)).LawSha256;

    private static string GateOrg(string thenBody, string elseBody = "", string emitTargets = "Sink", string tags = "\"a\"") => $$"""
        org Hashing
          msg G(id: Id, amt: Int)
          msg Out(id: Id, tags: Set<Str>)
          actor Gate[id: Id] {
            state {
              paid: Bool = false
              tags: Set<Str> = {}
            }
            on g: G from Src {
              if g.amt > 5 { {{thenBody}} } else { {{elseBody}} }
              emit Out(g.id, { {{tags}} }) -> {{emitTargets}}
            }
          }
          actor Sink[id: Id] {
            state { n: Int = 0 }
            on o: Out from Gate { n = n + 1 }
          }
          actor Other[id: Id] {
            state { n: Int = 0 }
            on o: Out from Gate { n = n + 1 }
          }
        """;

    [Fact]
    public void LawHash_CoversNestedStatementListsAndCollectionLiterals()
    {
        var baseline = LawHash(GateOrg("paid = true"));
        Assert.Equal(baseline, LawHash(GateOrg("paid = true")));
        Assert.NotEqual(baseline, LawHash(GateOrg("paid = false")));
        Assert.NotEqual(baseline, LawHash(GateOrg("paid = true", "paid = true")));
        Assert.NotEqual(baseline, LawHash(GateOrg("paid = true", emitTargets: "Other")));
        Assert.NotEqual(baseline, LawHash(GateOrg("paid = true", tags: "\"b\"")));
    }

    private const string Governance = """
        org Governance
        msg Request(id: Id, amount: Int)
        msg Alternate(id: Id)
        role Reviewer sla 24h timeout expire
        role Lead sla 8h timeout expire
        memory History: kv Internal
        group Context { History: read | propose }
        judge Check(text: Str) { questions { Ready: noul("Ready?") } }
        decision Approvers(amount: Int) -> Set<Role> protocol(signoff) { approvers: {Reviewer} }
        decision Rank(amount: Int) -> Float utility {
          require amount > 0
          maximize 1.0 * linear(amount, 0.0..100.0)
        }
        actor Desk[id: Id] {
          memory Context
          state { count = 0 }
          on r: Request from Client { count = r.amount }
        }
        agent Worker {
          memory Context(read)
          private_memory { Notebook: kv }
          decisions Rank
          receives Request
          escalates Reviewer
        }
        verify Checks {
          bounds { Id: {"A"} }
          input Client: Request -> Desk
          for Desk { invariant Sane: count == count }
        }
        """;

    [Theory]
    [InlineData("approvers: {Reviewer}", "approvers: {Lead}")]
    [InlineData("Approvers(amount: Int)", "Approvers(amount: Float)")]
    [InlineData("require amount > 0", "require amount > 50")]
    [InlineData("maximize 1.0", "maximize 0.5")]
    [InlineData("sla 24h", "sla 48h")]
    [InlineData("Check(text: Str)", "Check(text: Int)")]
    [InlineData("memory Context\n", "\n")]
    [InlineData("memory Context(read)", "memory Context")]
    [InlineData("Notebook: kv", "Notebook: log")]
    [InlineData("decisions Rank", "decisions Approvers")]
    [InlineData("receives Request", "receives Alternate")]
    [InlineData("escalates Reviewer", "escalates Lead")]
    public void ExecutableGovernanceChanges_ChangeOnlyTheLawHash(string before, string after)
    {
        var oldSpec = AorgParser.Parse(Governance);
        var newSpec = AorgParser.Parse(Governance.ReplaceLineEndings("\n").Replace(before, after));
        var oldHashes = OrgBundle.ComputeHashes(oldSpec);
        var newHashes = OrgBundle.ComputeHashes(newSpec);
        Assert.Equal(oldHashes.ContractSha256, newHashes.ContractSha256);
        Assert.NotEqual(oldHashes.LawSha256, newHashes.LawSha256);
        Assert.Equal("HOT_SWAP_SAFE", StateMigrator.ClassifyUpgrade(oldSpec, newSpec).Classification);
    }

    [Fact]
    public void LawHash_ExcludesContractOnlyFieldsAndProofScenarios()
    {
        var baseline = AorgParser.Parse(Governance);
        var proofOnly = AorgParser.Parse(Governance.Replace("Id: {\"A\"}", "Id: {\"B\"} auto_domains: false").Replace("input Client", "input Other"));
        Assert.Equal(OrgBundle.ComputeHashes(baseline), OrgBundle.ComputeHashes(proofOnly));
        Assert.NotEqual(OrgBundle.ComputeAbstractionSha256(baseline), OrgBundle.ComputeAbstractionSha256(proofOnly));

        var schemaOnly = AorgParser.Parse(Governance.Replace("Alternate(id: Id)", "Alternate(id: Id, label: Str)"));
        Assert.NotEqual(OrgBundle.ComputeHashes(baseline).ContractSha256, OrgBundle.ComputeHashes(schemaOnly).ContractSha256);
        Assert.Equal(OrgBundle.ComputeHashes(baseline).LawSha256, OrgBundle.ComputeHashes(schemaOnly).LawSha256);
    }

    [Fact]
    public void BundleIntegrity_RejectsStaleGovernanceDigest()
    {
        var bundle = OrgBundle.Build(AorgParser.Parse(Governance), Governance);
        var manifest = JsonNode.Parse(bundle.ToManifestJson())!;
        Assert.Equal("1.1", (string?)manifest["bundleVersion"]);
        Assert.Equal(bundle.LawSha256, OrgBundle.FromManifestJson(manifest.ToJsonString(), ProofPolicy.UnsafeUnverified).LawSha256);

        manifest["ir"]!["decisions"]![0]!["protocol"]!["staticApprovers"]![0] = "Lead";
        var error = Assert.Throws<OrgBundleIntegrityException>(() => OrgBundle.FromManifestJson(manifest.ToJsonString(), ProofPolicy.UnsafeUnverified));
        Assert.Contains("law_sha256 mismatch", error.Message);
    }

    [Fact]
    public void LawHash_IsCultureInvariantAndStableAcrossManifestRoundTrip()
    {
        const string src = """
            org Culture
              msg Q(id: Id, score: Float)
              actor A[id: Id] {
                state {
                  ok: Bool = false
                  w: Float = 0.65
                }
                on q: Q from Src {
                  if q.score > 0.65 { ok = true }
                }
              }
            """;
        var spec = AorgParser.Parse(src);
        var original = CultureInfo.CurrentCulture;
        string invariant, german;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            invariant = OrgBundle.ComputeHashes(spec).LawSha256;
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            german = OrgBundle.ComputeHashes(spec).LawSha256;
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
        Assert.Equal(invariant, german);

        var bundle = OrgBundle.Build(spec, src);
        var reloaded = OrgBundle.FromManifestJson(bundle.ToManifestJson(), ProofPolicy.UnsafeUnverified);
        Assert.Equal(bundle.LawSha256, reloaded.LawSha256);
    }

    [Fact]
    public void Kernel_EmitPayloadIsNotAliasedToLaterStateMutation()
    {
        const string src = """
            org Alias
              msg Go(id: Id, tag: Str)
              msg Snap(id: Id, tags: Set<Str>)
              actor A[id: Id] {
                state { tags: Set<Str> = {} }
                on g: Go from Src {
                  tags += "first"
                  emit Snap(g.id, tags) -> B
                  tags += g.tag
                }
              }
              actor B[id: Id] {
                state { n: Int = 0 }
                on s: Snap from A { n = n + 1 }
              }
            """;
        var spec = AorgParser.Parse(src);
        var actor = spec.Actors.Single(a => a.Name == "A");
        var env = new OrgEnvelope("e1", "c1", "Src", "A", "Go",
            new Dictionary<string, object?> { ["id"] = "k", ["tag"] = "second" });

        var committed = Assert.IsType<Committed>(
            new OrgStepKernel(spec).BeginTurn(actor, "k", ActorInstanceState.CreateInitial(actor), env).Advance());

        var emitted = Assert.IsType<EmitMessageOutbox>(Assert.Single(committed.Outbox));
        Assert.Equal(["first"], Assert.IsAssignableFrom<IEnumerable<string>>(emitted.Payload["tags"]));
        Assert.Equal(2, ((HashSet<string>)committed.NewState.Fields["tags"]!).Count);
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(Uri Uri, string? Auth)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.RequestUri!, request.Headers.Authorization?.ToString()));
            return Task.FromResult(respond(request));
        }
    }

    [Fact]
    public async Task GitHubToken_IsScopedToGitHubHostsAndNotForwardedAcrossRedirects()
    {
        var inner = new RecordingHandler(req => req.RequestUri!.Host switch
        {
            "raw.githubusercontent.com" => new HttpResponseMessage(HttpStatusCode.Found)
            {
                Headers = { Location = new Uri("https://cdn.example.org/file") }
            },
            "plain.example.org" => new HttpResponseMessage(HttpStatusCode.Found)
            {
                Headers = { Location = new Uri("http://plain.example.org/insecure") }
            },
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") }
        });
        using var http = new HttpClient(new GitHubTokenScopingHandler("secret-token") { InnerHandler = inner });

        await http.GetAsync("https://api.github.com/repos/o/r/commits/main");
        await http.GetAsync("https://skills.example.org/SKILL.md");
        await http.GetAsync("https://raw.githubusercontent.com/o/r/sha/file");
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("https://plain.example.org/x"));

        Assert.Equal("Bearer secret-token", inner.Requests.Single(r => r.Uri.Host == "api.github.com").Auth);
        Assert.Equal("Bearer secret-token", inner.Requests.Single(r => r.Uri.Host == "raw.githubusercontent.com").Auth);
        Assert.Null(inner.Requests.Single(r => r.Uri.Host == "skills.example.org").Auth);
        Assert.Null(inner.Requests.Single(r => r.Uri.Host == "cdn.example.org").Auth);
        Assert.DoesNotContain(inner.Requests, r => r.Uri.Scheme == "http");
    }

    [Fact]
    public async Task PlainHttpRemoteImports_AreRejected()
    {
        var dir = Path.Combine(Directory.GetCurrentDirectory(), $"aorg-http-reject-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var orgPath = Path.Combine(dir, "org.aorg");
            File.WriteAllText(orgPath, """
                import "http://libs.example.org/lib.aorg" as l
                org H
                """);
            var inner = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("lib L") });
            using var http = new HttpClient(inner);

            var ex = await Assert.ThrowsAsync<FormatException>(() => RemoteSourceResolver.FetchAllForSpecAsync(orgPath, httpClient: http));
            Assert.Contains("http://", ex.Message);
            Assert.Empty(inner.Requests);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
