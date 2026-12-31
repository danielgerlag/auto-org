using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Server;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>
/// Backups, virus scanners and editors open a running host's files. Windows then refuses to replace the file, and to read it
/// when it was opened exclusively, with the same "access denied" as for missing permissions.
/// </summary>
public sealed class FileInUseTests : IDisposable
{
    private const string Source = """
        org Files version "1.0.0"
          msg Go(id: Id)
          actor Worker[id: Id] { state { n: Int = 0 } on g: Go from Client { n = n + 1 } }
        """;
    private static readonly OrgBundle Bundle = OrgBundle.Build(AorgParser.Parse(Source), Source);
    private static readonly ActorDecl Worker = Bundle.Spec.Actors.Single();

    private readonly string _dir = Directory.CreateTempSubdirectory("aorg-in-use-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    public static TheoryData<FileShare> Opened => [FileShare.ReadWrite | FileShare.Delete, FileShare.None];

    private static FileStream Hold(string path, FileShare share) => new(path, FileMode.Open, FileAccess.Read, share);

    /// <summary>Holds the file until shortly after <paramref name="action"/> has started.</summary>
    private static async Task WhileHeldBrieflyAsync(string path, FileShare share, Func<Task> action)
    {
        var held = Hold(path, share);
        var running = Task.Run(action);
        await Task.Delay(200);
        held.Dispose();
        await running;
    }

    private static OrgDeploymentRecord Record(string version) => new(
        "expenses", 0, "active", "Files", version, "contract", "law", Bundle.ToManifestJson(), Source, null, DateTimeOffset.UtcNow);

    private static ActorInstanceState State(int n)
    {
        var state = ActorInstanceState.CreateInitial(Worker);
        state.Fields["n"] = n;
        return state;
    }

    private void AssertNoPartialFiles() => Assert.Empty(Directory.EnumerateFiles(_dir, "*.tmp", SearchOption.AllDirectories));

    [Theory]
    [MemberData(nameof(Opened))]
    public async Task TheRegistryWaitsForAProgramThatHasARecordOpen(FileShare share)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var registry = new JsonDirOrgRegistryStore(_dir);
        await registry.SaveAsync(Record("1.0.0"), "deploy");
        var path = Path.Combine(_dir, "expenses.org.json");

        await WhileHeldBrieflyAsync(path, share, () => registry.SaveAsync(Record("2.0.0"), "deploy"));
        await WhileHeldBrieflyAsync(path, share, async () => Assert.Equal("2.0.0", Assert.Single(await registry.ListAsync()).OrgVersion));
        await WhileHeldBrieflyAsync(path, share, async () => Assert.True(await registry.DeleteAsync("expenses")));
        AssertNoPartialFiles();
    }

    [Theory]
    [MemberData(nameof(Opened))]
    public async Task ActorStateWaitsForAProgramThatHasItOpen(FileShare share)
    {
        if (!OperatingSystem.IsWindows()) return;
        var store = new JsonDirActorStateStore(_dir);
        await store.CommitAsync("Worker", "k", State(1));
        var path = Assert.Single(Directory.EnumerateFiles(_dir, "*.actor.json", SearchOption.AllDirectories));

        await WhileHeldBrieflyAsync(path, share, () => store.CommitAsync("Worker", "k", State(2)));
        await WhileHeldBrieflyAsync(path, share, async () => Assert.Equal(2, (await store.LoadOneAsync("Worker", "k", Worker))!.State.Fields["n"]));
        AssertNoPartialFiles();
    }

    [Fact]
    public async Task AHostNamesTheFileThatStaysInUseAndKeepsTheOldRecord()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var registry = new JsonDirOrgRegistryStore(_dir);
        await using var server = await ApplianceHostBuilder.BuildAsync(new AutoOrgServerOptions
        {
            Mode = "api", ClusterMode = "none", RegistryStoreOverride = registry, BindHost = "127.0.0.1", ProofPolicyOverride = ProofPolicy.UnsafeUnverified
        });
        server.App.Urls.Clear();
        server.App.Urls.Add("http://127.0.0.1:0");
        await server.App.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(server.App.Urls.Single()) };
        var deployment = new { bundleJson = Bundle.ToManifestJson() };
        (await http.PostAsJsonAsync("/v1/orgs/expenses/deploy", deployment)).EnsureSuccessStatusCode();
        var path = Path.Combine(_dir, "expenses.org.json");

        using (Hold(path, FileShare.ReadWrite | FileShare.Delete))
        {
            using var refused = await http.PostAsJsonAsync("/v1/orgs/expenses/deploy", deployment);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Contains("expenses.org.json is in use", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
            Assert.Equal(1, (await registry.GetAsync("expenses"))!.Generation);
        }
        AssertNoPartialFiles();
        (await http.PostAsJsonAsync("/v1/orgs/expenses/deploy", deployment)).EnsureSuccessStatusCode();
        await server.App.StopAsync();
    }

    [Fact]
    public async Task WaitingForOneActorsFileDoesNotHoldUpAnother()
    {
        if (!OperatingSystem.IsWindows()) return;
        var store = new JsonDirActorStateStore(_dir);
        var envelope = new OrgEnvelope("e", "c", "Client", "Worker", "Go", new Dictionary<string, object?> { ["id"] = "k" });
        var batch = ActorStateCodec.Materialize("Files", Worker, "k", envelope, "law", [], State(1), [new EscalateOutbox("Owner", "why")], []);
        await store.CommitAsync("Worker", "k", State(1), batch);
        Assert.True(await store.TryClaimBatchAsync("Worker", "k", batch.BatchId, "one", TimeSpan.FromMinutes(1)));
        var path = Assert.Single(Directory.EnumerateFiles(_dir, "*.actor.json", SearchOption.AllDirectories));

        Task<bool> acknowledging;
        using (Hold(path, FileShare.Read))
        {
            acknowledging = Task.Run(() => store.TryAcknowledgeBatchAsync("Worker", "k", batch.BatchId, "one"));
            await Task.Delay(100);
            var other = Task.Run(() => store.TryClaimBatchAsync("Worker", "other", "b", "two", TimeSpan.FromMinutes(1)));
            Assert.True(await other.WaitAsync(TimeSpan.FromMilliseconds(500)));
            Assert.False(acknowledging.IsCompleted);
        }
        Assert.True(await acknowledging);
        Assert.Empty((await store.LoadOneAsync("Worker", "k", Worker))!.PendingBatches);
    }

    [Fact]
    public void ABatchCannotBeTakenOverWhileItsHolderChangesIt()
    {
        var leases = new BatchLeaseTable();
        var now = DateTimeOffset.UtcNow;
        Assert.True(leases.TryClaim("A", "k", "b", "one", TimeSpan.FromSeconds(1), now));
        Assert.True(leases.RunIfHeldBy("A", "k", "b", "one", now, () =>
        {
            // The lease runs out, or is given up, before the change is done.
            Assert.False(leases.TryClaim("A", "k", "b", "two", TimeSpan.FromSeconds(1), now.AddSeconds(5)));
            leases.Release("A", "k", "b", "one");
            Assert.False(leases.TryClaim("A", "k", "b", "two", TimeSpan.FromSeconds(1), now));
            return true;
        }));
        Assert.True(leases.TryClaim("A", "k", "b", "two", TimeSpan.FromSeconds(1), now));
    }

    [Fact]
    public async Task MissingPermissionFailsQuicklyAndNamesTheFile()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_dir, "read-only.json");
        File.WriteAllText(path, "old");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var error = Assert.Throws<UnauthorizedAccessException>(() => AtomicFileIO.WriteAllText(path, "new"));
            Assert.True(clock.ElapsedMilliseconds < 700, $"{clock.ElapsedMilliseconds} ms");
            Assert.Contains(path, error.Message);
            Assert.Equal("old", await AtomicFileIO.ReadAllTextAsync(path, default));
            AssertNoPartialFiles();
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
    }

    [Fact]
    public async Task ACancelledDeployStopsWaitingAndWritesNothing()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var registry = new JsonDirOrgRegistryStore(_dir);
        await registry.SaveAsync(Record("1.0.0"), "deploy");
        using (Hold(Path.Combine(_dir, "expenses.org.json"), FileShare.Read))
        {
            using var cancel = new CancellationTokenSource(100);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registry.SaveAsync(Record("2.0.0"), "deploy", cancel.Token));
        }
        Assert.Equal("1.0.0", (await registry.GetAsync("expenses"))!.OrgVersion);
        AssertNoPartialFiles();
    }

    [Fact]
    public async Task ACancelledThreadSaveOrDeleteChangesNothing()
    {
        var threads = new JsonDirAgentThreadStore(_dir);
        await threads.SaveAsync("Agent", "k", JsonSerializer.SerializeToElement(1));
        var path = Assert.Single(Directory.EnumerateFiles(_dir, "*.json", SearchOption.AllDirectories));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AtomicFileIO.WriteAllTextAsync(path, "2", new CancellationToken(canceled: true)));
        if (OperatingSystem.IsWindows())
        {
            using var held = Hold(path, FileShare.Read);
            using var cancel = new CancellationTokenSource(100);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => threads.SaveAsync("Agent", "k", JsonSerializer.SerializeToElement(2), cancel.Token));
            using var cancelDelete = new CancellationTokenSource(100);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => threads.DeleteAsync("Agent", "k", cancelDelete.Token));
        }
        Assert.Equal(1, (await threads.LoadAsync("Agent", "k"))!.Value.GetInt32());
        AssertNoPartialFiles();
    }

    [Fact]
    public async Task AnAppendWaitsToOpenTheFileButNeverRepeatsAWrite()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_dir, "log.jsonl");
        AtomicFileIO.AppendAllText(path, "one\n");
        await WhileHeldBrieflyAsync(path, FileShare.None, () => { AtomicFileIO.AppendAllText(path, "two\n"); return Task.CompletedTask; });
        Assert.Equal("one\ntwo\n", File.ReadAllText(path));

        using (var other = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            // The append can be opened, and its first bytes fit before the locked part.
            other.Lock(100_000, 10);
            Assert.IsNotType<FileInUseException>(Assert.ThrowsAny<IOException>(() => AtomicFileIO.AppendAllText(path, new string('x', 200_000))));
            other.Unlock(100_000, 10);
        }
        Assert.Equal("one\ntwo\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task AReadWaitsForAnEditorThatIsSavingTheRecord()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var registry = new JsonDirOrgRegistryStore(_dir);
        await registry.SaveAsync(Record("1.0.0"), "deploy");
        var path = Path.Combine(_dir, "expenses.org.json");
        var saved = File.ReadAllBytes(path);

        Task<IReadOnlyList<OrgDeploymentRecord>> listing;
        using (var editor = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            editor.Write(saved, 0, 20);
            editor.Flush();
            listing = Task.Run(() => registry.ListAsync());
            await Task.Delay(200);
            editor.Write(saved, 20, saved.Length - 20);
        }
        Assert.Equal("1.0.0", Assert.Single(await listing).OrgVersion);
    }

    [Fact]
    public async Task AnAttachmentInUseIsNotReportedAsMissing()
    {
        if (!OperatingSystem.IsWindows()) return;
        var files = new LocalFileStore(_dir);
        var file = await files.PutBytesAsync("scope", "text"u8.ToArray(), "text/plain");
        using (Hold(Assert.Single(Directory.EnumerateFiles(_dir, "*.json", SearchOption.AllDirectories)), FileShare.None))
            Assert.Contains("is in use", (await Assert.ThrowsAsync<FileInUseException>(() => files.StatAsync("scope", file.Id))).Message);
        Assert.NotNull(await files.StatAsync("scope", file.Id));
    }
}
