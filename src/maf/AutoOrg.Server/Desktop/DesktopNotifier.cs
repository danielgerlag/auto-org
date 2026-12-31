using System.Text;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Server;

internal sealed record DesktopNotice(string Id, string Title, string Body, string Page);

/// <summary>
/// Tells the owner once about each thing that needs them: a decision, a proposed change, a deadline coming up, or work that
/// stopped. It looks at what is stored rather than listening for events, so nothing is missed or repeated across restarts,
/// upgrades and changed organizations.
/// </summary>
internal sealed class DesktopNotifier
{
    private const int RememberedIds = 5_000;
    private const int MaxSeparate = 3;
    private const int StoppedWorkEvery = 5;
    private const int MaxNameLength = 80;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    private sealed record Setting(bool Enabled);
    private sealed record Notified(IReadOnlyList<string> Ids);

    private readonly string _home;
    private readonly IOrgRegistryStore _registry;
    private readonly ChangeProposalStore _proposals;
    private readonly EventListener _events;
    private readonly Func<string, CancellationToken, Task<DesktopOrg?>> _resolve;
    private readonly Func<string, string> _link;
    private readonly List<string> _notified;
    private readonly HashSet<string> _known;

    private DesktopNotifier(string home, IOrgRegistryStore registry, ChangeProposalStore proposals, EventListener events,
        Func<string, CancellationToken, Task<DesktopOrg?>> resolve, Func<string, string> link)
    {
        (_home, _registry, _proposals, _events, _resolve, _link) = (home, registry, proposals, events, resolve, link);
        _notified = [.. ReadOr(NotifiedPath(home), new Notified([])).Ids];
        _known = new HashSet<string>(_notified, StringComparer.Ordinal);
    }

    private static string SettingPath(string home) => Path.Combine(home, "notifications.json");
    private static string NotifiedPath(string home) => Path.Combine(home, "notified.json");

    public static async Task<int> SwitchAsync(string home, bool on)
    {
        using var turn = await DesktopHost.TakeTurnAsync(home, CancellationToken.None);
        DesktopFiles.WritePrivateJson(SettingPath(home), new Setting(on));
        Console.WriteLine(on ? "Notifications are on." : "Notifications are off. Approvals still wait for you: run `aorg-server open` to see them.");
        return 0;
    }

    public static void Start(string home, IOrgRegistryStore registry, ChangeProposalStore proposals, EventListener events,
        Func<string, CancellationToken, Task<DesktopOrg?>> resolve, Func<string, string> link, CancellationToken stopping)
        => _ = Task.Run(async () =>
        {
            var notifier = new DesktopNotifier(home, registry, proposals, events, resolve, link);
            for (var round = 0; !stopping.IsCancellationRequested; round++)
            {
                try
                {
                    await Task.Delay(Interval, stopping);
                    await notifier.CheckAsync(includeStoppedWork: round % StoppedWorkEvery == 0, stopping);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
                catch (Exception ex) { Console.Error.WriteLine($"[aorg-server] could not check for notifications: {ex.Message}"); }
            }
        }, CancellationToken.None);

    private async Task CheckAsync(bool includeStoppedWork, CancellationToken ct)
    {
        var current = new List<DesktopNotice>();
        var alsoCovered = new List<string>();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var record in await _registry.ListAsync(ct))
        {
            names[record.OrgId] = record.OrgName;
            try
            {
                if (await _resolve(record.OrgId, ct) is not { } org) continue;
                foreach (var task in org.RoleTasks is null ? [] : await org.RoleTasks.ListAsync(ct))
                    if (!task.Resolving) AddTask(current, alsoCovered, org.Record, task, DateTimeOffset.UtcNow);
                if (includeStoppedWork) await AddStoppedWorkAsync(current, org, ct);
                current.AddRange(_events.Notices(org.Record));
            }
            // One organization that can't be read must not silence the others.
            catch (Exception ex) when (!ct.IsCancellationRequested) { Console.Error.WriteLine($"[aorg-server] could not check {record.OrgId} for notifications: {ex.Message}"); }
        }
        foreach (var p in _proposals.List().Where(p => p.Status == ChangeProposal.Pending))
            current.Add(ForProposal(p, names.GetValueOrDefault(p.OrgId, p.OrgId)));

        var fresh = current.Where(n => !_known.Contains(n.Id)).ToList();
        if (fresh.Count == 0) return;
        // Recorded before showing: after a crash in between, silence is better than the same message twice.
        Remember(fresh.Select(n => n.Id).Concat(alsoCovered), current.Select(n => n.Id).ToHashSet(StringComparer.Ordinal));
        if (!ReadOr(SettingPath(_home), new Setting(true)).Enabled) return;
        if (fresh.Count > MaxSeparate)
            fresh = [new DesktopNotice("", "aorg needs your attention", $"{fresh.Count} things are waiting for you.", "/owner/approvals")];
        foreach (var notice in fresh)
            await OsNotification.ShowAsync(notice.Title, notice.Body, _link(notice.Page));
    }

    private void Remember(IEnumerable<string> ids, HashSet<string> current)
    {
        foreach (var id in ids)
            if (_known.Add(id)) _notified.Add(id);
        // What is still waiting is never forgotten, however much there is.
        for (var i = 0; i < _notified.Count && _notified.Count > RememberedIds;)
        {
            if (current.Contains(_notified[i])) { i++; continue; }
            _known.Remove(_notified[i]);
            _notified.RemoveAt(i);
        }
        DesktopFiles.WritePrivateJson(NotifiedPath(_home), new Notified(_notified));
    }

    /// <summary>A parked decision, and once more at 80% of its time. Found that late, only the deadline is worth a message.</summary>
    internal static void AddTask(List<DesktopNotice> notices, List<string> alsoCovered, OrgDeploymentRecord org, DeferredRoleTaskRecord task, DateTimeOffset now)
    {
        var (name, what) = (Plain(org.OrgName), Plain(task.TaskName));
        var page = $"/owner/tasks/{Uri.EscapeDataString(org.OrgId)}/{Uri.EscapeDataString(task.TaskId)}";
        var id = $"{org.OrgId}/{task.TaskId}/{task.RequestedAt.ToUnixTimeMilliseconds()}";
        var draft = org.ToolMode == OrgDeploymentRecord.LiveMode ? "" : " (draft)";
        if (task.ExpiresAt is { } expires && now >= task.RequestedAt + 0.8 * (expires - task.RequestedAt))
        {
            alsoCovered.Add($"task/{id}");
            if (now < expires)
                notices.Add(new($"deadline/{id}", "Decision due soon", $"{name}{draft} needs {what} decided by {Deadline(expires, now)}.", page));
        }
        else notices.Add(new($"task/{id}", "Decision needed", $"{name}{draft} is waiting for you to decide {what}.", page));
    }

    private static string Deadline(DateTimeOffset expires, DateTimeOffset now)
    {
        var local = expires.ToLocalTime();
        return local.ToString(local.Date == now.ToLocalTime().Date ? "HH:mm" : "d MMM, HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static DesktopNotice ForProposal(ChangeProposal p, string orgName) => new($"proposal/{p.Id}", "Approval needed", p.Kind switch
    {
        "go_live" => $"A request to take {Plain(orgName)} live is waiting for you.",
        "go_draft" => $"A request to return {Plain(orgName)} to draft is waiting for you.",
        "change" => $"A request to change how {Plain(orgName)} works is waiting for you.",
        "delete" => $"A request to delete {Plain(orgName)} is waiting for you.",
        "resume" => $"A request to resume {Plain(orgName)} is waiting for you.",
        _ => $"A request about {Plain(orgName)} is waiting for you."
    }, $"/owner/proposals/{p.Id}");

    private static async Task AddStoppedWorkAsync(List<DesktopNotice> notices, DesktopOrg org, CancellationToken ct)
    {
        var ids = (await org.Engine.ListDeadOutboxBatchesAsync(ct)).Select(d => $"stopped/{org.Record.OrgId}/{d.Batch.BatchId}").ToList();
        if (org.Inbox is { } inbox)
            foreach (var entry in (await inbox.Store.ListAsync(inbox.Scope, InboxStatus.Dead, null, 100, ct)).Entries)
                ids.Add($"stopped/{org.Record.OrgId}/{entry.EnvelopeId}/{entry.CompletedAtUtc?.ToUnixTimeMilliseconds()}");
        notices.AddRange(ids.Select(id => new DesktopNotice(id, "Work stopped",
            $"Something in {Plain(org.Record.OrgName)} failed every time it was tried, so it stopped.", $"/mission/#map?org={Uri.EscapeDataString(org.Record.OrgId)}")));
    }

    /// <summary>Names come from whoever wrote the organization: one line, of a reasonable length.</summary>
    internal static string Plain(string name)
    {
        var text = new StringBuilder();
        foreach (var rune in name.EnumerateRunes())
        {
            if (text.Length >= MaxNameLength) return text.Append('…').ToString();
            // Includes the invisible characters that reorder or hide text.
            text.Append(Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator ? " " : rune.ToString());
        }
        return text.ToString();
    }

    private static T ReadOr<T>(string path, T fallback) where T : class
    {
        try { return DesktopFiles.ReadJson<T>(path) ?? fallback; }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[aorg-server] could not read {path}: {ex.Message}");
            return fallback;
        }
    }
}
