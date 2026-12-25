using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using Npgsql;

namespace AutoOrg.Server;

/// <summary>
/// Flight history in the database. Every replica runs every organization and only sees its own part of the work, so each
/// also reads what the others wrote. History is evidence, not state: when it can't be written, work goes on.
/// </summary>
internal sealed class HostedHistory(HostedDatabase database)
{
    private const string LogPrefix = "flights:";
    private const int RestoreLimit = 5_000, PruneEvery = 500, ReadAtOnce = 2_000;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentDictionary<string, Journal> _open = new(StringComparer.Ordinal);
    private readonly Channel<(string Owner, string Log, string Line)> _writes = Channel.CreateBounded<(string, string, string)>(
        new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    /// <summary>Called for work another replica did, so that open pages here hear about it.</summary>
    public Action<string, FlightEvent> OnElsewhere { get; set; } = (_, _) => { };

    public IDisposable Open(string scope, string orgId, OrgFabricEngine engine, Func<string, string> redact)
    {
        var owner = orgId[..HostedServer.KeyLength];
        var journal = new Journal(this, owner, LogPrefix + scope, orgId, engine, redact);
        journal.Restore(Read("owner = @o AND log = @l ORDER BY id DESC LIMIT @m", ("o", owner), ("l", journal.Log), ("m", RestoreLimit)).Where(r => r.Event is not null).OrderBy(r => r.Id).ToList());
        _open[journal.Log] = journal;
        engine.OnSignal += journal.Append;
        return journal;
    }

    private List<(long Id, string Log, FlightEvent Event)> Read(string where, params (string, object)[] values)
        => database.Run($"SELECT id, log, line FROM autoorg_host_log WHERE {where}", c => HostedDatabase.Rows(c, r => (Id: r.GetInt64(0), Log: r.GetString(1), Line: r.GetString(2))), values)
            .Select(r => (r.Id, r.Log, Event: Parse(r.Line)!)).ToList();

    /// <summary>Null for a line nobody can read. It stands for one event of one organization, and must not stop the others.</summary>
    private static FlightEvent? Parse(string line)
    {
        try { return JsonSerializer.Deserialize<FlightEvent>(line, Json); }
        catch (JsonException) { return null; }
    }

    /// <summary>Puts in what happened before an organization came here, unless it already is.</summary>
    public void Import(string scope, string owner, IReadOnlyList<FlightEvent> events)
        => database.Run("""
            INSERT INTO autoorg_host_log (owner, log, writer, line) SELECT @o, @l, @w, t FROM UNNEST(@t) AS rows(t)
            WHERE NOT EXISTS (SELECT 1 FROM autoorg_host_log WHERE owner = @o AND log = @l)
            """, c => c.ExecuteNonQuery(), ("o", owner), ("l", LogPrefix + scope), ("w", database.Writer), ("t", events.Select(e => JsonSerializer.Serialize(e, Json)).ToArray()));

    public void Start(CancellationToken stopping)
    {
        _ = Task.Run(() => WriteAsync(stopping), CancellationToken.None);
        _ = Task.Run(() => FollowAsync(stopping), CancellationToken.None);
    }

    private async Task WriteAsync(CancellationToken stopping)
    {
        var written = 0;
        while (!stopping.IsCancellationRequested)
            try
            {
                await _writes.Reader.WaitToReadAsync(stopping).ConfigureAwait(false);
                var batch = new List<(string Owner, string Log, string Line)>();
                while (batch.Count < 500 && _writes.Reader.TryRead(out var next)) batch.Add(next);
                await using var connection = await database.Db.OpenConnectionAsync(stopping).ConfigureAwait(false);
                await using var insert = new NpgsqlCommand("INSERT INTO autoorg_host_log (owner, log, writer, line) SELECT o, l, @w, t FROM UNNEST(@o, @l, @t) AS rows(o, l, t)", connection);
                insert.Parameters.AddWithValue("w", database.Writer);
                insert.Parameters.AddWithValue("o", batch.Select(b => b.Owner).ToArray());
                insert.Parameters.AddWithValue("l", batch.Select(b => b.Log).ToArray());
                insert.Parameters.AddWithValue("t", batch.Select(b => b.Line).ToArray());
                await insert.ExecuteNonQueryAsync(stopping).ConfigureAwait(false);
                if ((written += batch.Count) < PruneEvery) continue;
                written = 0;
                foreach (var (owner, log) in batch.Select(b => (b.Owner, b.Log)).Distinct())
                    database.Run("""
                        DELETE FROM autoorg_host_log WHERE owner = @o AND log = @l
                          AND id < (SELECT id FROM autoorg_host_log WHERE owner = @o AND log = @l ORDER BY id DESC OFFSET @k LIMIT 1)
                        """, c => c.ExecuteNonQuery(), ("o", owner), ("l", log), ("k", RestoreLimit));
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[aorg-server] could not record flight history: {ex.Message}");
                await Task.Delay(Interval, CancellationToken.None).ConfigureAwait(false);
            }
    }

    private async Task FollowAsync(CancellationToken stopping)
    {
        var last = -1L;
        while (!stopping.IsCancellationRequested)
            try
            {
                if (last < 0) last = database.Run("SELECT COALESCE(MAX(id), 0) FROM autoorg_host_log", c => (long)c.ExecuteScalar()!);
                await Task.Delay(Interval, stopping).ConfigureAwait(false);
                // Numbers are given out before a row can be seen, so a lower one can appear late: look back a little each time.
                var rows = Read("""
                    id > @last AND writer <> @me AND STARTS_WITH(log, @prefix) AND created_at > NOW() - INTERVAL '30 seconds' ORDER BY id LIMIT @m
                    """, ("last", last - 200), ("me", database.Writer), ("prefix", LogPrefix), ("m", ReadAtOnce));
                if (rows.Count > 0) last = Math.Max(last, rows[^1].Id);
                foreach (var group in rows.Where(r => r.Event is not null).GroupBy(r => r.Log))
                    if (_open.TryGetValue(group.Key, out var journal)) journal.Merge(group.ToList());
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
            catch (Exception ex) { Console.Error.WriteLine($"[aorg-server] could not follow flight history: {ex.Message}"); }
    }

    private sealed class Journal(HostedHistory history, string owner, string log, string orgId, OrgFabricEngine engine, Func<string, string> redact) : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly HashSet<long> _known = [];

        public string Log => log;

        public void Restore(List<(long Id, string Log, FlightEvent Event)> rows)
        {
            lock (_gate) _known.UnionWith(rows.Select(r => r.Id));
            engine.RestoreFlightLog(rows.Select(r => r.Event).ToList());
        }

        public void Merge(List<(long Id, string Log, FlightEvent Event)> rows)
        {
            List<FlightEvent> fresh;
            lock (_gate)
            {
                fresh = rows.Where(r => _known.Add(r.Id)).Select(r => r.Event).ToList();
                if (_known.Count > 2 * RestoreLimit) _known.RemoveWhere(id => id < rows[0].Id - RestoreLimit);
            }
            if (fresh.Count == 0) return;
            engine.AddFlights(fresh);
            foreach (var ev in fresh) history.OnElsewhere(orgId, ev);
        }

        public void Append(RealtimeOrgSignal signal)
        {
            if (signal.Data is FlightEvent ev) history._writes.Writer.TryWrite((owner, log, JsonSerializer.Serialize(FlightJournal.Masked(ev, redact), Json)));
        }

        public void Dispose()
        {
            engine.OnSignal -= Append;
            history._open.TryRemove(new KeyValuePair<string, Journal>(log, this));
        }
    }
}
