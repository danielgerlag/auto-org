using System.Text.Json.Nodes;
using AutoOrg.Persistence.Postgres;
using AutoOrg.Runtime;
using AutoOrg.Server;
using Npgsql;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>The ordered feed of outputs (<see cref="IInboxStore.ListOutputsAfterAsync"/>), on every store that announces it.</summary>
public sealed class PersistenceOutputFeedTests
{
    private static InboxOutput Output(string id, DateTimeOffset? at = null, string message = "Done")
        => new(id, $"corr-{id}", "Actor", message, new Dictionary<string, object?> { ["id"] = id }, InboxEntryCodec.Truncate(at ?? DateTimeOffset.UtcNow));

    private static IEnumerable<string> Ids(InboxOutputPage page) => page.Outputs.Select(o => o.Output.EnvelopeId);

    private static string Fresh(string name) => $"{name}-{Guid.NewGuid():N}";

    /// <summary><paramref name="a"/> and <paramref name="b"/> are two hosts of one store, or the same one twice.</summary>
    private static async Task AssertFeed(IInboxStore a, IInboxStore b)
    {
        Assert.Contains(IInboxStore.OrderedOutputs, a.Capabilities.Split(';'));
        var (scope, other) = (Fresh("feed"), Fresh("other"));

        // Nothing yet, and starting from now.
        var start = await b.ListOutputsAfterAsync(scope, null, 10);
        Assert.Equal((0, false, false), (start.Outputs.Count, start.HasMore, start.Truncated));

        // Stored order counts, not the time an output carries; a repeat adds nothing; other scopes don't show.
        await a.AppendOutputAsync(scope, Output("one"));
        await b.AppendOutputAsync(scope, Output("two", DateTimeOffset.UtcNow.AddMinutes(-5)));
        await a.AppendOutputAsync(scope, Output("one", message: "Changed"));
        await a.AppendOutputAsync(other, Output("elsewhere"));
        await a.AppendOutputAsync(scope, Output("three"));
        var first = await b.ListOutputsAfterAsync(scope, start.Next, 2);
        Assert.Equal(["one", "two"], Ids(first));
        Assert.Equal(("Done", true, false), (first.Outputs[0].Output.MsgType, first.HasMore, first.Truncated));
        Assert.Equal(first.Outputs[^1].Seq, first.Next);
        var second = await b.ListOutputsAfterAsync(scope, first.Next, 2);
        Assert.Equal(["three"], Ids(second));
        Assert.Equal((false, false), (second.HasMore, second.Truncated));
        var now = await a.ListOutputsAfterAsync(scope, null, 10);
        Assert.Equal((0, second.Next), (now.Outputs.Count, now.Next));
        Assert.Equal((0, false), ((await a.ListOutputsAfterAsync(scope, second.Next, 10)).Outputs.Count, (await a.ListOutputsAfterAsync(scope, second.Next, 10)).Truncated));

        // Only one kind, in full pages, and never behind what was left out.
        var from = second.Next;
        foreach (var (id, message) in new[] { ("x1", "Other"), ("y1", "Done"), ("x2", "Other"), ("y2", "Done"), ("x3", "Other") }) await a.AppendOutputAsync(scope, Output(id, message: message));
        var some = await b.ListOutputsAfterAsync(scope, from, 1, "Done");
        Assert.Equal(("y1", true), (Assert.Single(Ids(some)), some.HasMore));
        var rest = await b.ListOutputsAfterAsync(scope, some.Next, 1, "Done");
        Assert.Equal(("y2", false), (Assert.Single(Ids(rest)), rest.HasMore));
        Assert.Equal((await b.ListOutputsAfterAsync(scope, null, 1)).Next, rest.Next);

        // Purging the old one leaves a gap for whoever hadn't read it, and for nobody else.
        Assert.True(await a.PurgeExpiredAsync(TimeSpan.FromMinutes(4), 1000) >= 1);
        var gap = await b.ListOutputsAfterAsync(scope, first.Outputs[0].Seq, 10);
        Assert.Equal(["three", "x1", "y1", "x2", "y2", "x3"], Ids(gap));
        Assert.True(gap.Truncated);
        Assert.False((await b.ListOutputsAfterAsync(scope, first.Next, 10)).Truncated);

        // Numbers go on after everything was purged.
        await Task.Delay(20);
        await b.PurgeExpiredAsync(TimeSpan.Zero, 1000);
        second = second with { Next = rest.Next };
        Assert.Equal((0, true), ((await a.ListOutputsAfterAsync(scope, start.Next, 10)).Outputs.Count, (await a.ListOutputsAfterAsync(scope, start.Next, 10)).Truncated));
        await a.AppendOutputAsync(scope, Output("four"));
        var after = await b.ListOutputsAfterAsync(scope, second.Next, 10);
        Assert.Equal(["four"], Ids(after));
        Assert.False(after.Truncated);

        // Whoever follows one kind missed nothing when only others are gone.
        var since = after.Next;
        await a.AppendOutputAsync(scope, Output("rare", message: "Rare"));
        await a.AppendOutputAsync(scope, Output("z1", DateTimeOffset.UtcNow.AddHours(-3), "Often"));
        await a.AppendOutputAsync(scope, Output("z2", DateTimeOffset.UtcNow.AddHours(-3), "Other"));
        await b.PurgeExpiredAsync(TimeSpan.FromHours(2), 1000);
        await b.PurgeExpiredAsync(TimeSpan.FromHours(2), 1000);
        async Task<bool> Misses(string? message) => (await a.ListOutputsAfterAsync(scope, since, 10, message)).Truncated;
        Assert.Equal((false, true, true, true), (await Misses("Rare"), await Misses("Often"), await Misses("Other"), await Misses(null)));

        // Large outputs come a few at a time, and one that is larger than a page still comes.
        foreach (var id in new[] { "l1", "l2", "l3", "l4" })
            await a.AppendOutputAsync(other, Output(id, message: "Large") with { Payload = new Dictionary<string, object?> { ["text"] = new string('x', id == "l3" ? 1_500_000 : 600_000) } });
        var pages = new List<string>();
        for (InboxOutputPage? page = null; page is not { HasMore: false };)
        {
            page = await b.ListOutputsAfterAsync(other, page?.Next ?? 0, 100, "Large");
            pages.Add(string.Join(",", Ids(page)));
        }
        Assert.Equal(["l1,l2", "l3", "l4"], pages);

        // A deleted scope starts over. A place in its old feed is one that the new one never reached.
        await a.DeleteScopeAsync(scope);
        var gone = await b.ListOutputsAfterAsync(scope, after.Next, 10);
        Assert.Equal((0, true), (gone.Outputs.Count, gone.Truncated));
        await b.AppendOutputAsync(scope, Output("again"));
        Assert.Equal(["again"], Ids(await a.ListOutputsAfterAsync(scope, 0, 10)));
        Assert.True((await a.ListOutputsAfterAsync(scope, after.Next, 10)).Truncated);
        await a.DeleteScopeAsync(scope);
        await a.DeleteScopeAsync(other);
    }

    [Fact]
    public Task InMemoryStore_KeepsAFeed()
    {
        var store = new InMemoryInboxStore();
        return AssertFeed(store, store);
    }

    [Fact]
    public async Task JsonDirStore_KeepsAFeed_AcrossRestartsAndUpgrades()
    {
        var dir = Path.Combine(Path.GetTempPath(), Fresh("aorg-feed"));
        try
        {
            var store = new JsonDirInboxStore(dir);
            await AssertFeed(store, store);

            await store.AppendOutputAsync("S", Output("old", DateTimeOffset.UtcNow.AddHours(-2)));
            await store.AppendOutputAsync("S", Output("new"));
            var end = (await store.ListOutputsAfterAsync("S", null, 1)).Next;

            var reopened = new JsonDirInboxStore(dir);
            Assert.Equal(["old", "new"], Ids(await reopened.ListOutputsAfterAsync("S", 0, 10)));
            await reopened.PurgeExpiredAsync(TimeSpan.Zero, 1000);
            // Every file with a number is gone now. The next number must still be a new one.
            var again = new JsonDirInboxStore(dir);
            Assert.True((await again.ListOutputsAfterAsync("S", 0, 10)).Truncated);
            await again.AppendOutputAsync("S", Output("later"));
            var later = await again.ListOutputsAfterAsync("S", end, 10);
            Assert.Equal(["later"], Ids(later));
            Assert.False(later.Truncated);

            // What an earlier version wrote has no number. It stays readable by its work, and out of the feed.
            var file = Assert.Single(Directory.GetFiles(Path.Combine(dir, "outputs")));
            var stored = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            stored.Remove("seq");
            File.WriteAllText(file, stored.ToJsonString());
            Directory.Delete(Path.Combine(dir, "feeds"), true);
            var upgraded = new JsonDirInboxStore(dir);
            Assert.Single(await upgraded.ListOutputsAsync("S", "corr-later", DateTimeOffset.MinValue));
            Assert.Empty(Ids(await upgraded.ListOutputsAfterAsync("S", 0, 10)));
            await upgraded.AppendOutputAsync("S", Output("first"));
            Assert.Equal(["first"], Ids(await upgraded.ListOutputsAfterAsync("S", 0, 10)));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task AStoreWithoutAFeed_SaysSo()
    {
        var store = new NamespacedInboxStore("org", new DocumentInboxStore(new InMemoryInboxDocumentStore()));
        Assert.DoesNotContain(IInboxStore.OrderedOutputs, store.Capabilities);
        await Assert.ThrowsAsync<NotSupportedException>(() => store.ListOutputsAfterAsync("org", null, 1));
    }

    [PersistenceProviderFact]
    public async Task PostgresStore_KeepsAFeed_AndUpgradesATableWithoutOne()
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("AUTOORG_PERSISTENCE_POSTGRES"));
        var schema = "feed_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(settings.ConnectionString);
        await admin.OpenAsync();
        async Task Run(string sql) { await using var cmd = new NpgsqlCommand(sql, admin); await cmd.ExecuteNonQueryAsync(); }
        await Run($"CREATE SCHEMA {schema}");
        try
        {
            settings.SearchPath = schema;
            await Run($"""
                CREATE TABLE {schema}.autoorg_inbox_outputs (scope TEXT NOT NULL, envelope_id TEXT NOT NULL, correlation_id TEXT NOT NULL,
                    output_json JSONB NOT NULL, emitted_at TIMESTAMPTZ NOT NULL, root_envelope_id TEXT NULL, PRIMARY KEY (scope, envelope_id));
                INSERT INTO {schema}.autoorg_inbox_outputs VALUES ('S', 'before', 'corr-before', '{InboxEntryCodec.SerializeOutput(Output("before"))}', NOW(), NULL)
                """);
            // A host without readers leaves the table as it is.
            using (var plain = new PostgresInboxStore(settings.ConnectionString))
            {
                Assert.DoesNotContain(IInboxStore.OrderedOutputs, plain.Capabilities);
                await plain.AppendOutputAsync("P", Output("plain"));
                Assert.Single(await plain.ListOutputsAsync("P", "corr-plain", DateTimeOffset.MinValue));
                await Assert.ThrowsAsync<NotSupportedException>(() => plain.ListOutputsAfterAsync("P", null, 1));
                await Task.Delay(20);
                Assert.Equal(0, await plain.DeleteScopeAsync("P"));
                Assert.Empty(await plain.ListOutputsAsync("P", "corr-plain", DateTimeOffset.MinValue));
                await using var columns = new NpgsqlCommand($"SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = '{schema}' AND table_name = 'autoorg_inbox_outputs'", admin);
                Assert.Equal(6L, await columns.ExecuteScalarAsync());
            }
            using var a = new PostgresInboxStore(settings.ConnectionString, orderedOutputs: true);
            using var b = new PostgresInboxStore(settings.ConnectionString, orderedOutputs: true);
            Assert.Single(await a.ListOutputsAsync("S", "corr-before", DateTimeOffset.MinValue));
            Assert.Empty(Ids(await a.ListOutputsAfterAsync("S", 0, 10)));
            // A host of the earlier version, still running beside the new one.
            await Run($"INSERT INTO {schema}.autoorg_inbox_outputs (scope, envelope_id, correlation_id, output_json, emitted_at) SELECT scope, 'beside', correlation_id, output_json, emitted_at FROM {schema}.autoorg_inbox_outputs");
            await a.AppendOutputAsync("S", Output("after"));
            Assert.Equal(["after"], Ids(await b.ListOutputsAfterAsync("S", 0, 10)));
            await AssertFeed(a, b);

            // What is old is found by its age, however much is kept.
            await Run($"INSERT INTO {schema}.autoorg_inbox_outputs (scope, envelope_id, correlation_id, output_json, emitted_at) SELECT 'M', 'm' || i, 'c', '{{}}', NOW() FROM generate_series(1, 20000) i; ANALYZE {schema}.autoorg_inbox_outputs");
            await using var plan = new NpgsqlCommand($"EXPLAIN SELECT scope, msg_type, seq FROM {schema}.autoorg_inbox_outputs WHERE emitted_at <= NOW() - INTERVAL '1 day' ORDER BY emitted_at, scope, envelope_id LIMIT 500", admin);
            var steps = new List<string>();
            await using (var r = await plan.ExecuteReaderAsync()) while (await r.ReadAsync()) steps.Add(r.GetString(0));
            Assert.Contains("autoorg_inbox_outputs_age", string.Join('\n', steps));
        }
        finally { await Run($"DROP SCHEMA {schema} CASCADE"); }
    }

    [PersistenceProviderFact]
    public async Task PostgresStore_FourWriters_AReaderMissesNothing()
    {
        const int writers = 4, each = 250;
        var connection = Environment.GetEnvironmentVariable("AUTOORG_PERSISTENCE_POSTGRES")!;
        var scope = Fresh("race");
        using var reading = new PostgresInboxStore(connection, orderedOutputs: true);
        try
        {
            var writing = Task.WhenAll(Enumerable.Range(0, writers).Select(w => Task.Run(async () =>
            {
                using var store = new PostgresInboxStore(connection, orderedOutputs: true);
                for (var i = 0; i < each; i++)
                {
                    // Both ways that a host appends, and a repeat now and then.
                    if (i % 2 == 0) await store.AppendOutputAsync(scope, Output($"{w}-{i}"));
                    else await store.AppendOutputToActiveScopeAsync(scope, Output($"{w}-{i}"));
                    if (i % 10 == 0) await store.AppendOutputAsync(scope, Output($"{w}-{i}"));
                }
            })));
            var (seen, at) = (new List<NumberedOutput>(), 0L);
            var limit = DateTimeOffset.UtcNow.AddMinutes(2);
            while (seen.Count < writers * each && DateTimeOffset.UtcNow < limit)
            {
                // Read before asking whether the writers are done, so that the last round sees everything.
                var done = writing.IsCompleted;
                var page = await reading.ListOutputsAfterAsync(scope, at, 7);
                Assert.False(page.Truncated);
                seen.AddRange(page.Outputs);
                at = page.Next;
                if (done && page.Outputs.Count == 0) break;
            }
            await writing;
            Assert.Equal(writers * each, seen.Count);
            Assert.Equal(seen.Count, seen.Select(o => o.Output.EnvelopeId).Distinct().Count());
            Assert.Equal(seen.Select(o => o.Seq).Order(), seen.Select(o => o.Seq));
            for (var w = 0; w < writers; w++)
                Assert.Equal(Enumerable.Range(0, each).Select(i => $"{w}-{i}"), seen.Select(o => o.Output.EnvelopeId).Where(id => id.StartsWith($"{w}-", StringComparison.Ordinal)));
        }
        finally { await reading.DeleteScopeAsync(scope); }
    }

    [PersistenceProviderFact]
    public async Task PostgresStore_DeletingAndPurgingDuringAppends_LeavesNothingBehind()
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("AUTOORG_PERSISTENCE_POSTGRES"));
        var schema = "gone_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(settings.ConnectionString);
        await admin.OpenAsync();
        async Task Run(string sql) { await using var cmd = new NpgsqlCommand(sql, admin); await cmd.ExecuteNonQueryAsync(); }
        await Run($"CREATE SCHEMA {schema}");
        try
        {
            settings.SearchPath = schema;
            using var a = new PostgresInboxStore(settings.ConnectionString, orderedOutputs: true);
            using var b = new PostgresInboxStore(settings.ConnectionString, orderedOutputs: true);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var appending = Task.WhenAll(Enumerable.Range(0, 4).Select(w => Task.Run(async () =>
            {
                // Repeats too: they wait for a row that is being removed.
                for (var i = 0; !stop.IsCancellationRequested; i++) 
                    if (i % 3 == 0) await a.AppendOutputToActiveScopeAsync("S", Output($"{w % 2}-{i / 2 % 50}"));
                    else await a.AppendOutputAsync("S", Output($"{w % 2}-{i / 2 % 50}"));
            })));
            var removing = Task.WhenAll(Task.Run(async () => { while (!stop.IsCancellationRequested) await b.DeleteScopeAsync("S"); }),
                Task.Run(async () => { while (!stop.IsCancellationRequested) await b.PurgeExpiredAsync(TimeSpan.Zero, 50); }));
            await Task.WhenAll(appending, removing);
            await Task.Delay(20);
            await a.PurgeExpiredAsync(TimeSpan.Zero, 100_000);
            await using var left = new NpgsqlCommand($"SELECT COUNT(*) FROM {schema}.autoorg_inbox_outputs", admin);
            Assert.Equal(0L, await left.ExecuteScalarAsync());
        }
        finally { await Run($"DROP SCHEMA {schema} CASCADE"); }
    }
}
