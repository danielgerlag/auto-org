using ModelContextProtocol;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Net.Sockets;
using System.Net;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Server;
using Xunit;

namespace AutoOrg.Tests;

public class DesktopServiceTests
{
    private const string Hostile = "a\" & (do shell script \"x\") $(x) `x` ${x} %x% '; x\n-e <b>&amp;\\n";

    private static ServiceSpec Spec(string command = "/opt/aorg-server", string home = "/data", params (string, string)[] environment)
        => new("aorg", "1.0.0", command, [], home, environment.ToDictionary(e => e.Item1, e => e.Item2));

    private static async Task<string> RunAsync(string command, params string[] arguments)
    {
        var result = await Commands.RunAsync(new ProcessStartInfo(command, arguments), TimeSpan.FromSeconds(20));
        Assert.True(result.ExitCode == 0, result.Output);
        return result.Output;
    }

    /// <summary>On Windows, replacing a file and opening it exclude each other for a moment.</summary>
    [Fact]
    public async Task A_file_can_be_read_while_another_process_replaces_it()
    {
        var folder = Directory.CreateTempSubdirectory("aorg-files-").FullName;
        try
        {
            void Write() => DesktopFiles.WritePrivateJson(DesktopEndpoint.PathIn(folder), new DesktopEndpoint(1, 2, "token", "1.0.0"));
            Write();
            await Task.WhenAll(Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
            {
                for (var i = 0; i < 200; i++)
                    if (worker == 0) Write(); else Assert.Equal("token", DesktopEndpoint.Read(folder)?.Token);
            })));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>What a save leaves when its process is killed before the rename.</summary>
    private static string Unfinished(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var partial = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(partial, "a secret");
        return partial;
    }

    [Fact]
    public async Task Each_lock_removes_what_unfinished_saves_under_it_left_and_nothing_else()
    {
        var home = Directory.CreateTempSubdirectory("aorg-partials-").FullName;
        try
        {
            string In(params string[] path) => Path.Combine([home, .. path]);
            string[] byHost =
            [
                Unfinished(In("agent-token")), Unfinished(In("endpoint.json")), Unfinished(In("notified.json")),
                Unfinished(In("owner", SecretStores.FileName)), Unfinished(In("owner", "secrets.json")), Unfinished(In("owner", "proposals", "p1.json"))
            ];
            string[] byTurn = [Unfinished(In("service.json")), Unfinished(In("notifications.json"))];
            var id = Guid.NewGuid().ToString("N");
            string[] others =
            [
                Unfinished(In("notes.json")), Unfinished(In("files", "report.json")), In("agent-token.tmp"), In($"agent-token.{id}.tmp.bak"), In($"agent-token.{id[1..]}.tmp"),
                In($"agent-token.{new string('A', 32)}.tmp"), In($"my-agent-token.{id}.tmp"), In("owner", "secret-values.json"), In("owner", "secret-values.json.copy.tmp"), In("owner", $"letter.txt.{id}.tmp")
            ];
            foreach (var file in others) File.WriteAllText(file, "mine");

            using (var host = DesktopHost.TryOwn(home))
            {
                Assert.NotNull(host);
                Assert.DoesNotContain(byHost, File.Exists);
                // The installer writes these while the host it installed is starting.
                Assert.All(byTurn, file => Assert.True(File.Exists(file), file));

                var saving = Unfinished(In("owner", SecretStores.FileName));
                Assert.Null(DesktopHost.TryOwn(home));
                (await DesktopHost.TakeTurnAsync(home, CancellationToken.None)).Dispose();
                Assert.True(File.Exists(saving), "a running host's save was interrupted");
                Assert.DoesNotContain(byTurn, File.Exists);
            }
            Assert.All(others, file => Assert.True(File.Exists(file), file));
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    [Fact]
    public void One_unfinished_save_that_cannot_be_removed_does_not_keep_the_others()
    {
        if (!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess) return; // root can delete anything
        var home = Directory.CreateTempSubdirectory("aorg-partials-").FullName;
        var closed = Path.Combine(home, "owner", "closed");
        try
        {
            var stuck = Unfinished(Path.Combine(closed, "a.json"));
            string[] others = [Unfinished(Path.Combine(home, "owner", SecretStores.FileName)), Unfinished(Path.Combine(home, "owner", "open", "b.json"))];
            using (var open = OperatingSystem.IsWindows() ? new FileStream(stuck, FileMode.Open, FileAccess.Read, FileShare.None) : null)
            {
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(closed, UnixFileMode.None);
                using var host = DesktopHost.TryOwn(home);
                Assert.NotNull(host);
                Assert.DoesNotContain(others, File.Exists);
            }
        }
        finally
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(closed, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public async Task Launchd_definition_restarts_only_after_a_crash_and_keeps_odd_paths_intact()
    {
        var command = "/Users/a b/<x>&\"y\"/aorg-server";
        var plist = LaunchdSupervisor.Plist(Spec(command, "/Users/a b/data", ("PATH", "/bin:/opt/&")));
        Assert.Contains("<string>io.github.danielgerlag.aorg</string>", plist);
        if (!File.Exists("/usr/bin/plutil")) return;

        var file = Path.Combine(Directory.CreateTempSubdirectory("aorg-plist-").FullName, "service.plist");
        try
        {
            File.WriteAllText(file, plist);
            await RunAsync("/usr/bin/plutil", "-lint", file);
            var parsed = JsonNode.Parse(await RunAsync("/usr/bin/plutil", "-convert", "json", "-o", "-", file))!;
            Assert.Equal([command, "--profile", "desktop", "--detached"], parsed["ProgramArguments"]!.AsArray().Select(a => a!.GetValue<string>()));
            Assert.Equal("/bin:/opt/&", parsed["EnvironmentVariables"]!["PATH"]!.GetValue<string>());
            Assert.True(parsed["RunAtLoad"]!.GetValue<bool>());
            Assert.Equal("""{"SuccessfulExit":false}""", parsed["KeepAlive"]!.ToJsonString());
        }
        finally { Directory.Delete(Path.GetDirectoryName(file)!, recursive: true); }
    }

    [Fact]
    public void Systemd_unit_escapes_what_systemd_would_expand()
    {
        var spec = Spec("/home/a b/50%/$x/aorg-server", environment: ("PATH", "/bin:/$y/\"q\"\\z")) with { Prefix = ["/lib/$z/aorg-server.dll"] };
        var unit = SystemdSupervisor.UnitFile(spec).Split('\n');
        Assert.Contains("ExecStart=\"/home/a b/50%%/$x/aorg-server\" \"/lib/$$z/aorg-server.dll\" \"--profile\" \"desktop\" \"--detached\"", unit);
        Assert.Contains("Environment=\"PATH=/bin:/$y/\\\"q\\\"\\\\z\"", unit);
        Assert.Contains("Restart=on-failure", unit);
        Assert.Contains("WantedBy=default.target", unit);
        Assert.Throws<InvalidOperationException>(() => SystemdSupervisor.UnitFile(Spec("/a\nExecStartPre=/bin/x")));
    }

    [Fact]
    public void Windows_login_entry_quotes_paths_and_fits_the_registry_limit()
    {
        Assert.Equal(@"""C:\Users\A B\aorg-server.exe"" service run ""C:\Users\A B\data""",
            WindowsRunKeySupervisor.CommandLine(Spec(@"C:\Users\A B\aorg-server.exe", @"C:\Users\A B\data")));
        Assert.Equal(@"C:\aorg-server.exe service run ""D:\my data\\""", WindowsRunKeySupervisor.CommandLine(Spec(@"C:\aorg-server.exe", @"D:\my data\")));
        Assert.Throws<InvalidOperationException>(() => WindowsRunKeySupervisor.CommandLine(Spec(@"C:\" + new string('a', 250), @"C:\data")));
    }

    [Theory]
    [InlineData("MacOS", "launchctl bootstrap", "launchctl bootout")]
    [InlineData("Linux", "systemctl --user restart", "systemctl --user disable --now")]
    [InlineData("Windows", "reg add", "reg delete")]
    public async Task Every_supervisor_installs_starts_and_removes(string os, string install, string remove)
    {
        var home = Directory.CreateTempSubdirectory("aorg-service-").FullName;
        try
        {
            var calls = new List<string>();
            var started = 0;
            var folders = new UserFolders(Enum.Parse<DesktopOs>(os), home, home, home, Path.Combine(home, ".config"));
            var busy = 2;
            var supervisor = ServiceSupervisor.Create(folders, (command, arguments) =>
            {
                calls.Add($"{command} {string.Join(' ', arguments)}");
                // launchd refuses a new job while it is still removing the old one.
                return Task.FromResult(new CommandResult(arguments[0] == "bootstrap" && busy-- > 0 ? 5 : 0, ""));
            }, _ => started++);
            var spec = Spec("aorg-server", home);

            var definition = supervisor.DefinitionOf("aorg");
            var partials = new List<string>();
            if (os != "Windows") partials.Add(Unfinished(definition));
            await supervisor.InstallAsync(spec);
            Assert.DoesNotContain(partials, File.Exists);
            await supervisor.InstallAsync(spec);
            Assert.Contains(calls, c => c.StartsWith(install, StringComparison.Ordinal));
            Assert.Equal(os == "Windows" ? 2 : 0, started);
            Assert.Equal(os != "Windows", File.Exists(definition));

            if (os != "Windows") partials.Add(Unfinished(definition));
            await supervisor.RemoveAsync("aorg");
            await supervisor.RemoveAsync("aorg");
            Assert.Contains(calls, c => c.StartsWith(remove, StringComparison.Ordinal));
            Assert.False(File.Exists(definition));
            Assert.DoesNotContain(partials, File.Exists);
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    [Fact]
    public void A_host_is_replaced_only_when_both_versions_are_known()
    {
        Assert.True(DesktopHost.IsOlder("0.1.0-preview.9", "0.1.0-preview.12"));
        Assert.False(DesktopHost.IsOlder("0.1.0", "0.1.0-preview.12"));
        Assert.False(DesktopHost.IsOlder("1.0.0", "1.0.0"));
        Assert.False(DesktopHost.IsOlder("custom", "1.0.0"));
        Assert.False(DesktopHost.IsOlder(null, "1.0.0"));
    }

    // ---------------------------------------------------------------- notifications

    [Fact]
    public void Notification_text_never_becomes_part_of_a_script()
    {
        var mac = OsNotification.MacOS(Hostile, Hostile).ArgumentList;
        Assert.Equal(OsNotification.MacOS("t", "b").ArgumentList.Take(7), mac.Take(7));
        Assert.Equal("--", mac[6]);
        Assert.Equal(Hostile, mac[7]);

        var windows = OsNotification.Windows(Hostile, Hostile, "http://localhost:1/" + Hostile);
        Assert.Equal(OsNotification.Windows("t", "b", "u").ArgumentList, windows.ArgumentList);
        Assert.Equal(Hostile, windows.Environment["AORG_NOTIFY_TITLE"]);

        var linux = OsNotification.Linux("--action=x", Hostile, clickable: true).ArgumentList;
        Assert.Equal(["--app-name=aorg", "--action=default=Open", "--", "--action=x"], linux.Take(4));
        Assert.DoesNotContain("<b>", linux[4]);
        Assert.Contains(@"\\n", linux[4]);
    }

    [Fact]
    public async Task AppleScript_receives_the_text_unchanged()
    {
        if (!OperatingSystem.IsMacOS()) return;
        // The same command line, returning the text instead of showing it.
        var arguments = OsNotification.MacOS(Hostile, "-e return 1").ArgumentList
            .Select(a => a.StartsWith("display notification", StringComparison.Ordinal) ? "return (item 1 of argv) & \"|\" & (item 2 of argv)" : a).ToArray();
        Assert.StartsWith(Hostile + "|-e return 1", await RunAsync("/usr/bin/osascript", arguments));
    }

    [Fact]
    public void Names_are_one_line_without_hidden_characters()
    {
        Assert.Equal("a b c", DesktopNotifier.Plain("a\nb\u202Ec"));
        Assert.Equal(81, DesktopNotifier.Plain(new string('x', 500)).Length);
    }

    [Theory]
    [InlineData(0.5, "Decision needed")]
    [InlineData(0.81, "Decision due soon")]
    [InlineData(1.1, null)]
    public void A_deadline_is_worth_a_message_from_80_percent_until_it_passes(double share, string? title)
    {
        var asked = DateTimeOffset.UtcNow;
        var org = new OrgDeploymentRecord("o", 1, "active", "Desk", "1", "", "", "", "", null, asked) { ToolMode = OrgDeploymentRecord.LiveMode };
        var task = new DeferredRoleTaskRecord("t", "o", "c", "A", "k", null, "Lead", "ApproveIt", "h", new Dictionary<string, object?> { ["amount"] = "SECRET" }, null,
            new Dictionary<string, object?>(), asked, ExpiresAt: asked.AddHours(1));
        var notices = new List<DesktopNotice>();
        DesktopNotifier.AddTask(notices, [], org, task, asked.AddHours(share));
        Assert.Equal(title, notices.SingleOrDefault()?.Title);
        Assert.DoesNotContain("SECRET", string.Concat(notices));
    }

    [Fact]
    public void An_outage_is_announced_once_when_it_is_late_and_once_when_it_is_given_up()
    {
        var start = DateTimeOffset.UtcNow;
        var org = new OrgDeploymentRecord("o", 1, "active", "Desk", "1", "", "", "", "", null, start);
        var known = new HashSet<string>(StringComparer.Ordinal);
        var stops = new Dictionary<string, (DateTimeOffset, DateTimeOffset)>(StringComparer.Ordinal);
        ActorDeliveryBatch Batch(string id, int attempts, string tool = "Bank", bool dead = false) => new(id, id, id, start, "law", [],
            new Dictionary<string, object?>(), [new(id, new InvokeIrreversibleToolOutbox(id, tool, "pay", new Dictionary<string, object?> { ["amount"] = "SECRET" }))], [],
            attempts, "SECRET", dead) { FirstFailedAtUtc = start };
        var choices = new Dictionary<string, OwnerChoice>(StringComparer.Ordinal);
        string[] Check(TimeSpan after, params ActorDeliveryBatch[] batches)
        {
            List<DesktopNotice> notices = [];
            List<string> covered = [];
            DesktopNotifier.AddFailingWork(notices, covered, org, FailingWork.Group(batches), known.Contains, choices.GetValueOrDefault, stops, start + after);
            Assert.DoesNotContain("SECRET", string.Concat(notices));
            var shown = notices.Where(n => known.Add(n.Id)).Select(n => n.Title).ToArray();
            known.UnionWith(covered);
            return shown;
        }

        Assert.Empty(Check(TimeSpan.FromSeconds(7), Batch("a", 4)));
        Assert.Equal(["Work is delayed"], Check(TimeSpan.FromSeconds(15), Batch("a", 5), Batch("b", 5)));
        // The hourly warnings, and more work for the same tool, even after the first item got through.
        Assert.Empty(Check(TimeSpan.FromHours(1), Batch("a", 17), Batch("b", 17), Batch("c", 5)));
        Assert.Empty(Check(TimeSpan.FromHours(2), Batch("c", 17), Batch("d", 5)));
        Assert.Equal(["Work is delayed"], Check(TimeSpan.FromHours(2), Batch("c", 17), Batch("d", 5), Batch("e", 5, "Mail")));

        Assert.Equal(["Work stopped"], Check(TimeSpan.FromHours(23), Batch("c", 290, dead: true), Batch("d", 280)));
        Assert.Empty(Check(TimeSpan.FromHours(23.9), Batch("c", 290, dead: true), Batch("d", 290, dead: true)));
        // Later, and after an outage that ended, it is news again.
        Assert.Equal(["Work stopped"], Check(TimeSpan.FromHours(30), Batch("c", 290, dead: true), Batch("f", 1, dead: true)));
        Assert.Empty(Check(TimeSpan.FromHours(31)));
        Assert.Equal(["Work is delayed"], Check(TimeSpan.FromHours(32), Batch("g", 5)));

        // The owner knows what they stopped, also after a restart. When they sent it again, giving it up is news.
        choices["o/g"] = new("o/g", Stopped: true, SentAgain: 0);
        Assert.Empty(Check(TimeSpan.FromHours(33), Batch("g", 6, dead: true)));
        choices.Clear();
        Assert.Empty(Check(TimeSpan.FromHours(34), Batch("g", 6, dead: true)));
        choices["o/g"] = new("o/g", Stopped: false, SentAgain: 1);
        Assert.Equal(["Work stopped"], Check(TimeSpan.FromHours(35), Batch("g", 6, dead: true)));
        // Even right after that, when the rest of an outage would be silent.
        choices["o/g"] = new("o/g", Stopped: false, SentAgain: 2);
        Assert.Equal(["Work stopped"], Check(TimeSpan.FromHours(35.1), Batch("g", 6, dead: true), Batch("h", 6, dead: true)));
        Assert.Empty(Check(TimeSpan.FromHours(35.2), Batch("g", 6, dead: true), Batch("h", 6, dead: true)));
    }

    /// <summary>In a chain of actors, what was given up can be further on than the message that started it.</summary>
    [Theory]
    [InlineData(InboxStatus.Queued, "m", 600, null, true)]
    [InlineData(InboxStatus.HandedOff, "m", 1, null, false)]
    [InlineData(InboxStatus.HandedOff, "emit_x", 1, null, true)]
    [InlineData(InboxStatus.HandedOff, "emit_x", 600, 10, true)]
    [InlineData(InboxStatus.HandedOff, "emit_x", 600, -1, false)]
    [InlineData(InboxStatus.HandedOff, "emit_x", 60, null, false)]
    public void A_move_waits_for_a_message_only_while_something_can_work_on_it(string status, string givenUp, int handedOffSecondsAgo, int? claimedForSeconds, bool open)
    {
        var now = DateTimeOffset.UtcNow;
        var entry = new InboxEntry("o", new OrgEnvelope("m", "c", "Employee", "A", "Claim", new Dictionary<string, object?>()), "lane", 1, new InboxAdmissionInfo(now, "pod", "sha"), "receipt",
            status, HandedOffAtUtc: now.AddSeconds(-handedOffSecondsAgo), NextAttemptAtUtc: claimedForSeconds is { } s ? now.AddSeconds(s) : null);
        Assert.Equal(open, OutgoingMoves.IsOpen(entry, [givenUp], TimeSpan.FromSeconds(30), now));
    }

    // ---------------------------------------------------------------- app settings

    private static readonly ServerCommand Server = new(@"C:\Program Files\aorg\aorg-server.exe", ["mcp"]);

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{\n}\n")]
    [InlineData("{ // note\n}")]
    [InlineData("{\n  \"mcpServers\": {}\n}\n")]
    [InlineData("{\n  \"mcpServers\": {\n    // none yet\n  },\n  \"z\": 1\n}\n")]
    [InlineData("{\"mcpServers\":{\"x\":{\"command\":\"a,}\"}}}")]
    [InlineData("{ \"mcpServers\": { \"x\": 1 /* , } */ } }")]
    [InlineData("{\n\t\"é\": \"日本, }\", /* , */\n\t\"mcpServers\": {\n\t\t\"x\": { \"url\": \"http://a//b\" }, // , }\n\t},\n}\n")]
    [InlineData("{\r\n    \"a\": [1, 2],\r\n    \"b\": { \"mcpServers\": { \"aorg\": 1 } }\r\n}\r\n")]
    public void Json_settings_gain_and_lose_only_our_entry(string original)
    {
        var entries = ClientConnect.Clients(new UserFolders(DesktopOs.Linux, "/h", "/h/r", "/h/l", "/h/c")).Single(c => c.Id == "claude").Entries;
        var added = entries.Set(original, Server);
        Assert.True(entries.Find(added)!.SameAs(Server));
        Assert.Equal(added, entries.Set(added, Server));

        static JsonNode Parse(string text) => string.IsNullOrWhiteSpace(text) ? new JsonObject()
            : JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!;
        var others = Parse(added);
        others["mcpServers"]!.AsObject().Remove("aorg");
        var expected = Parse(original);
        expected["mcpServers"] ??= new JsonObject();
        Assert.True(JsonNode.DeepEquals(expected, others), added);

        var removed = entries.Remove(added);
        Assert.Null(entries.Find(removed));
        var left = Parse(removed);
        left["mcpServers"] ??= new JsonObject();
        Assert.True(JsonNode.DeepEquals(expected, left), removed);
        foreach (var comment in new[] { "// note", "// none yet", "/* , } */", "/* , */", "// , }" }.Where(original.Contains)) Assert.Contains(comment, removed);
    }

    [Fact]
    public void Settings_on_Windows_keep_who_may_read_them()
    {
        if (!OperatingSystem.IsWindows()) return;
        var home = Directory.CreateTempSubdirectory("aorg-connect-").FullName;
        try
        {
            var client = ClientConnect.Clients(new UserFolders(DesktopOs.Linux, home, home, home, Path.Combine(home, ".config"))).Single(c => c.Id == "vscode");
            Directory.CreateDirectory(Path.GetDirectoryName(client.ConfigPath)!);
            File.WriteAllText(client.ConfigPath, "{}");
            var file = new FileInfo(client.ConfigPath);
            string Rules(FileInfo of) => of.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            var inherited = Rules(file);
            ClientConnect.Connect(client, Server, dryRun: false);
            Assert.Equal(inherited, Rules(file));
            ClientConnect.Disconnect(client, dryRun: false);

            var mine = new FileSecurity();
            mine.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            mine.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
            file.SetAccessControl(mine);
            var restricted = Rules(file);
            Assert.NotEqual(inherited, restricted);
            ClientConnect.Connect(client, Server, dryRun: false);
            Assert.Equal(restricted, Rules(file));
            Assert.Equal(restricted, Rules(new FileInfo(client.ConfigPath + ".aorg-backup")));
            ClientConnect.Disconnect(client, dryRun: false);

            try { File.Encrypt(client.ConfigPath); }
            catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException) { return; } // not every edition and disk can
            ClientConnect.Connect(client, Server, dryRun: false);
            foreach (var path in new[] { client.ConfigPath, client.ConfigPath + ".aorg-backup" })
                Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.Encrypted), $"{path} is no longer encrypted");
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    [Fact]
    public async Task Connecting_waits_for_another_run_but_not_for_a_dead_one()
    {
        var account = $"test/{Guid.NewGuid():N}";
        // A thread of its own: the one that has the turn may take it again.
        Task Elsewhere(Action action) => Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        using (ClientConnect.TakeTurn(account, TimeSpan.Zero))
        {
            Assert.Throws<InvalidOperationException>(() => Elsewhere(() => ClientConnect.TakeTurn(account, TimeSpan.Zero)).GetAwaiter().GetResult());
            Elsewhere(() => ClientConnect.TakeTurn(account + "-2", TimeSpan.Zero).Dispose()).GetAwaiter().GetResult();
        }
        var died = new Thread(() => ClientConnect.TakeTurn(account, TimeSpan.Zero));
        died.Start();
        await Task.Run(died.Join);
        ClientConnect.TakeTurn(account, TimeSpan.Zero).Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Connecting_and_undoing_remove_only_our_unfinished_saves(bool undo)
    {
        var home = Directory.CreateTempSubdirectory("aorg-connect-").FullName;
        try
        {
            var client = ClientConnect.Clients(new UserFolders(DesktopOs.Linux, home, home, home, Path.Combine(home, ".config"))).Single(c => c.Id == "vscode");
            Directory.CreateDirectory(Path.GetDirectoryName(client.ConfigPath)!);
            File.WriteAllText(client.ConfigPath, """{"mcpServers":{"notes":{"command":"notes","env":{"KEY":"k"}}}}""");
            if (undo) ClientConnect.Connect(client, Server, dryRun: false);

            string[] ours = [Unfinished(client.ConfigPath + ".aorg"), Unfinished(client.ConfigPath + ".aorg-backup.aorg")];
            // The app itself can be saving its settings under a name like the first one.
            string[] theirs = [Unfinished(client.ConfigPath), Unfinished(Path.Combine(Path.GetDirectoryName(client.ConfigPath)!, "other.json.aorg")), client.ConfigPath + ".aorg.tmp"];
            File.WriteAllText(theirs[2], "theirs");

            string Run(bool dryRun) => undo ? ClientConnect.Disconnect(client, dryRun) : ClientConnect.Connect(client, Server, dryRun);
            Run(dryRun: true);
            Assert.All(ours, file => Assert.True(File.Exists(file), "a dry run deletes nothing"));
            Assert.StartsWith(undo ? "disconnected" : "connected", Run(dryRun: false));
            Assert.DoesNotContain(ours, File.Exists);
            Assert.All(theirs, file => Assert.True(File.Exists(file), file));

            // Also when there is nothing else to do.
            var again = Unfinished(client.ConfigPath + ".aorg");
            Assert.StartsWith(undo ? "not connected" : "already connected", Run(dryRun: false));
            Assert.False(File.Exists(again));
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("a = 1")]
    [InlineData("a = 1\r\n[mcp_servers.x]\r\ncommand = 'y'\r\n")]
    [InlineData("s = \"\"\"\n[mcp_servers.aorg]\n\"\"\"\n[[list]]\nx = 1 # last")]
    public void Toml_settings_gain_and_lose_only_our_table(string original)
    {
        var entries = new TomlServerEntries();
        var added = entries.Set(original, Server);
        Assert.StartsWith(original, added);
        Assert.True(entries.Find(added)!.SameAs(Server));
        Assert.Equal(added, entries.Set(added, Server));
        Assert.Equal(original.TrimEnd(), entries.Remove(added).TrimEnd());
        var moved = Server with { Command = "/usr/bin/aorg-server" };
        Assert.True(entries.Find(entries.Set(added, moved))!.SameAs(moved));
    }

    [Theory]
    [InlineData("mcp_servers = { x = { command = 'y' } }\n")]
    [InlineData("mcp_servers.aorg = { command = '/old/aorg-server', args = ['mcp'] }\n")]
    [InlineData("a = 1\na = 2\n")]
    public void Toml_layouts_that_cannot_be_edited_are_refused(string original)
    {
        var refused = Assert.Throws<ConfigFileException>(() => new TomlServerEntries().Set(original, Server));
        Assert.Contains(original.StartsWith("a = ", StringComparison.Ordinal) ? "valid TOML (line 2)" : "can't be edited safely", refused.Message);
    }

    [Fact]
    public void Settings_are_found_where_each_system_keeps_them()
    {
        string[] Paths(DesktopOs os) => [.. ClientConnect.Clients(new UserFolders(os, "/h", "/h/roaming", "/h/local", "/h/config")).Select(c => c.ConfigPath.Replace('\\', '/'))];
        string[] shared = ["/h/.copilot/mcp-config.json", "/h/.gemini/config/mcp_config.json", "/h/.codex/config.toml"];
        Assert.Equal(["/h/Library/Application Support/Claude/claude_desktop_config.json", .. shared], Paths(DesktopOs.MacOS));
        Assert.Equal(["/h/config/Claude/claude_desktop_config.json", .. shared], Paths(DesktopOs.Linux));
        Assert.Equal(["/h/roaming/Claude/claude_desktop_config.json", .. shared], Paths(DesktopOs.Windows));
    }

    [Theory]
    [InlineData("GET", false, true)]
    [InlineData("POST", false, true)]
    [InlineData("GET", true, true)]
    [InlineData("POST", true, false)]
    public async Task A_request_follows_a_replaced_host_unless_it_may_already_have_worked(string method, bool arrived, bool followed)
    {
        using var old = new TcpListener(IPAddress.Loopback, 0);
        using var next = new TcpListener(IPAddress.Loopback, 0);
        old.Start();
        next.Start();
        var stopped = new DesktopEndpoint(((IPEndPoint)old.LocalEndpoint).Port, 1, "old-token", "1.0.0");
        var running = new DesktopEndpoint(((IPEndPoint)next.LocalEndpoint).Port, 2, "new-token", "1.1.0");
        var cut = arrived ? AnswerAsync(old, stopped, null) : Task.FromResult("");
        if (!arrived) old.Stop();
        var answered = AnswerAsync(next, running, "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");

        using var http = DesktopHost.CreateClient(stopped, inner => new FollowHost(_ => Task.FromResult(running), inner));
        using var request = new HttpRequestMessage(new HttpMethod(method), "/v1/orgs?a=b");
        if (method == "POST") request.Content = new StringContent("the work");
        var sent = http.SendAsync(request);
        if (!followed)
        {
            Assert.Contains("may or may not have happened", (await Assert.ThrowsAsync<McpException>(() => sent)).Message);
            Assert.False(answered.IsCompleted);
            return;
        }
        using var reply = await sent;
        Assert.Equal("ok", await reply.Content.ReadAsStringAsync());
        var received = await answered;
        Assert.StartsWith($"{method} /v1/orgs?a=b ", received);
        Assert.Contains("Bearer new-token", received);
        Assert.DoesNotContain("old-token", received);
        if (method == "POST") Assert.EndsWith("the work", received);
        await cut;
    }

    /// <summary>Proves whose host it is, reads one request, then answers it or stops as a host does: no new connections, then hang up. Returns what it read.</summary>
    private static async Task<string> AnswerAsync(TcpListener listener, DesktopEndpoint at, string? answer)
    {
        try
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var challenge = Regex.Match(await ReadAsync(), "challenge=([0-9a-f]{64}) ").Groups[1].Value;
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 204 No Content\r\n{HostIdentity.ProofHeader}: {HostIdentity.Proof(at.Token, at.Port, challenge)}\r\n\r\n"));
            var received = await ReadAsync();
            if (answer is not null) await stream.WriteAsync(Encoding.UTF8.GetBytes(answer));
            else listener.Stop();
            return received;

            async Task<string> ReadAsync()
            {
                var (text, buffer) = ("", new byte[4096]);
                while (!text.Contains("\r\n\r\n") || (text.StartsWith("POST") && !text.EndsWith("the work")))
                    text += Encoding.UTF8.GetString(buffer, 0, await stream.ReadAsync(buffer));
                return text;
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return ""; }
    }
}
