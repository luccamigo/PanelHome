using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PanelHost.Protocol;
using PanelHost.Services;
using PanelOS.Windows.Management;
using Harness = PanelHost.Tests.StreamDeckSessionTests.StreamDeckHarness;

namespace PanelHost.Tests;

[TestClass]
public sealed class AiUsageTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    private static readonly long Unix = Now.ToUnixTimeSeconds();

    private sealed class FixedTime : TimeProvider
    {
        public DateTimeOffset Value = Now;
        public override DateTimeOffset GetUtcNow() => Value;
    }

    private string _root = "";
    private string Claude => Path.Combine(_root, "statusline", "usage.json");

    private string ClaudeCache => Path.Combine(_root, ".claude.json");
    private static string Cache(DateTimeOffset at, double used, long resetsAt) =>
        $$$"""{"secret":"x","cachedUsageUtilization":{"fetchedAtMs":{{{at.ToUnixTimeMilliseconds()}}},"utilization":{"five_hour":{"utilization":{{{used.ToString(System.Globalization.CultureInfo.InvariantCulture)}}},"resets_at":"{{{DateTimeOffset.FromUnixTimeSeconds(resetsAt):yyyy-MM-ddTHH:mm:ss.ffffff}}}+00:00"},"seven_day":{"utilization":12,"resets_at":null},"seven_day_opus":null} } }""";

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "panelos-ai-usage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(Claude)!);
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, true);

    private AiUsageService Service(TimeProvider? time = null) =>
        new(new(Path.Combine(_root, "sessions"), Claude, Path.Combine(_root, "projects"), ClaudeCache), time ?? new FixedTime());
    private AiUsageToolMessage Tool(string id) => Service().Read().Tools.Single(tool => tool.Id == id);

    private static string Quota(DateTimeOffset at, double used, long resetsAt, string limit = "\"codex\"", string type = "event_msg") =>
        $$$"""{"timestamp":"{{{at:yyyy-MM-ddTHH:mm:ss.fffZ}}}","type":"{{{type}}}","payload":{"type":"token_count","info":{"total":1},"rate_limits":{"limit_id":{{{limit}}},"primary":{"used_percent":{{{used.ToString(System.Globalization.CultureInfo.InvariantCulture)}}},"window_minutes":300,"resets_at":{{{resetsAt}}}},"secondary":{"used_percent":40.0,"window_minutes":10080,"resets_at":{{{resetsAt + 500000}}}},"plan_type":"plus"} } }""";

    private string Rollout(string name, DateTimeOffset writtenAt, params string[] lines)
    {
        var path = Path.Combine(_root, "sessions", "2026", "12", "16", "rollout-" + name + ".jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        File.SetLastWriteTimeUtc(path, writtenAt.UtcDateTime);
        return path;
    }

    [TestMethod]
    public void Codex_uses_the_newest_quota_line_and_counts_only_recent_sessions()
    {
        Rollout("old", Now.AddHours(-3), Quota(Now.AddHours(-3), 90, Unix + 60));
        Rollout("a", Now.AddMinutes(-1), Quota(Now.AddMinutes(-9), 10, Unix + 3600), Quota(Now.AddMinutes(-2), 19.5, Unix + 3600), "{\"type\":\"other\"}");
        Rollout("b", Now, Quota(Now.AddMinutes(-5), 12, Unix + 3600));
        var tool = Tool("codex");
        Assert.AreEqual(AiUsageStatus.Ready, tool.Status);
        Assert.AreEqual(2, tool.ActiveSessions);
        Assert.AreEqual(Unix - 120, tool.ReadAt);
        CollectionAssert.AreEqual(new[] { 300, 10080 }, tool.Windows.Select(window => window.Minutes).ToArray());
        Assert.AreEqual(20, tool.Windows[0].UsedPercent);
        Assert.AreEqual(Unix + 3600, tool.Windows[0].ResetsAt);
        Assert.IsFalse(tool.Windows[0].Renewed);
    }

    [TestMethod]
    public void Codex_ignores_other_limits_null_windows_broken_lines_and_quota_written_in_a_conversation()
    {
        var quoted = JsonSerializer.Serialize(Quota(Now, 99, Unix + 3600));
        Rollout("a", Now,
            Quota(Now.AddMinutes(-3), 33, Unix + 3600, "null"),
            Quota(Now, 98, Unix + 3600, "\"premium\""),
            """{"timestamp":"2026-12-16T12:00:00Z","type":"event_msg","payload":{"type":"token_count","rate_limits":{"limit_id":"premium","primary":null,"secondary":null}}}""",
            """{"timestamp":"2026-12-16T12:00:00Z","type":"event_msg","payload":{"type":"token_count","rate_limits":null}}""",
            Quota(Now, 97, Unix + 3600, type: "response_item"),
            $$$"""{"timestamp":"2026-12-16T12:00:00Z","type":"event_msg","payload":{"type":"user_message","message":{{{quoted}}}}}""",
            """{"type":"\ud800","payload":{"type":"token_count","rate_limits":{}}}""",
            Quota(Now, 96, Unix + 3600)[..^20]);
        Assert.AreEqual(33, Tool("codex").Windows[0].UsedPercent);
    }

    [TestMethod]
    public void Codex_finds_a_quota_line_before_a_long_tail_and_while_the_file_is_open_for_writing()
    {
        var path = Rollout("a", Now, Quota(Now.AddMinutes(-1), 55, Unix + 3600), "{\"text\":\"" + new string('x', 1024 * 1024) + "\"}");
        using var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        Assert.AreEqual(55, Tool("codex").Windows[0].UsedPercent);
    }

    [TestMethod]
    public void Codex_reads_the_file_again_after_it_grows()
    {
        var service = Service();
        var path = Rollout("a", Now.AddMinutes(-2), Quota(Now.AddMinutes(-2), 10, Unix + 3600));
        Assert.AreEqual(10, service.Read().Tools[0].Windows[0].UsedPercent);
        File.AppendAllText(path, Quota(Now, 11, Unix + 3600) + "\n");
        Assert.AreEqual(11, service.Read().Tools[0].Windows[0].UsedPercent);
    }

    [TestMethod]
    public void Claude_outside_the_terminal_uses_the_quota_Claude_Code_keeps_and_the_newest_reading_wins()
    {
        File.WriteAllText(ClaudeCache, Cache(Now.AddMinutes(-5), 4, Unix + 3600));
        Assert.AreEqual(AiUsageStatus.Off, Tool("claude").Status, "Read while turned off");

        ClaudeUsageFile.Create(Claude);
        var tool = Tool("claude");
        Assert.AreEqual(AiUsageStatus.Ready, tool.Status);
        Assert.AreEqual(Unix - 300, tool.ReadAt);
        Assert.AreEqual(1, tool.Windows.Count);
        Assert.AreEqual((300, 4, Unix + 3600), (tool.Windows[0].Minutes, tool.Windows[0].UsedPercent, tool.Windows[0].ResetsAt));

        void Terminal(long readAt) => File.WriteAllText(Claude,
            $$"""{"ReadAt":{{readAt}},"Windows":[{"Minutes":300,"UsedPercent":9,"ResetsAt":{{Unix + 3600}}}]}""");
        Terminal(Unix - 10);
        Assert.AreEqual(9, Tool("claude").Windows[0].UsedPercent);
        Terminal(Unix - 900);
        Assert.AreEqual(4, Tool("claude").Windows[0].UsedPercent);
    }

    [TestMethod]
    public void Claude_cache_that_is_missing_or_not_understood_only_means_no_reading()
    {
        ClaudeUsageFile.Create(Claude);
        Assert.AreEqual(AiUsageStatus.Waiting, Tool("claude").Status);
        foreach (var text in new[] { "", "{", "[]", "{}", """{"cachedUsageUtilization":null}""", """{"cachedUsageUtilization":{"fetchedAtMs":"x","utilization":{}}}""",
            Cache(Now.AddDays(3), 4, Unix + 3600), Cache(Now, 4, Unix + 30 * 86400), Cache(Now, 4, Unix + 3600).Replace("resets_at", "renews") })
        {
            File.WriteAllText(ClaudeCache, text);
            Assert.AreEqual(AiUsageStatus.Waiting, Tool("claude").Status, text);
        }
    }

    [TestMethod]
    public void Claude_cache_is_read_again_after_it_changes_and_survives_a_half_written_file()
    {
        ClaudeUsageFile.Create(Claude);
        var service = Service();
        int? Used() => service.Read().Tools[1].Windows is { Count: > 0 } windows ? windows[0].UsedPercent : null;
        File.WriteAllText(ClaudeCache, Cache(Now, 4, Unix + 3600));
        Assert.AreEqual(4, Used());
        File.WriteAllText(ClaudeCache, Cache(Now, 4, Unix + 3600)[..^9]);
        Assert.AreEqual(4, Used());
        File.WriteAllText(ClaudeCache, Cache(Now, 55, Unix + 3600));
        Assert.AreEqual(55, Used());
    }

    [TestMethod]
    public void Renewed_windows_are_marked_and_missing_tools_are_off_or_waiting()
    {
        Assert.AreEqual(AiUsageStatus.Off, Tool("codex").Status);
        Assert.AreEqual(AiUsageStatus.Off, Tool("claude").Status);
        Rollout("a", Now, Quota(Now.AddHours(-6), 70, Unix - 1));
        var codex = Tool("codex");
        Assert.IsTrue(codex.Windows[0].Renewed);
        Assert.IsFalse(codex.Windows[1].Renewed);
        Rollout("a", Now, "{\"type\":\"session_meta\"}");
        Assert.AreEqual(AiUsageStatus.Waiting, Tool("codex").Status);
        Assert.IsNull(Tool("codex").ReadAt);
    }

    [TestMethod]
    public async Task Claude_shows_the_quota_only_while_the_reading_is_on()
    {
        var project = Path.Combine(_root, "projects", "private-project-name");
        Directory.CreateDirectory(Path.Combine(project, "subagents"));
        foreach (var (name, age) in new[] { ("a.jsonl", 1), ("b.jsonl", 60), (@"subagents\c.jsonl", 1) })
        {
            File.WriteAllText(Path.Combine(project, name), "private conversation");
            File.SetLastWriteTimeUtc(Path.Combine(project, name), Now.AddMinutes(-age).UtcDateTime);
        }
        Assert.AreEqual((AiUsageStatus.Off, 0), (Tool("claude").Status, Tool("claude").ActiveSessions));

        ClaudeUsageFile.Create(Claude);
        Assert.AreEqual((AiUsageStatus.Waiting, 1), (Tool("claude").Status, Tool("claude").ActiveSessions));

        await Report(Now, Window(23.5, Unix + 900), Window(41.2, Unix + 90000));
        var state = Service().Read();
        var tool = state.Tools.Single(value => value.Id == "claude");
        Assert.AreEqual(AiUsageStatus.Ready, tool.Status);
        Assert.AreEqual(Unix, tool.ReadAt);
        CollectionAssert.AreEqual(new[] { 24, 41 }, tool.Windows.Select(window => window.UsedPercent).ToArray());
        Assert.IsFalse(PanelJson.Serialize(state).Contains("private", StringComparison.Ordinal));
    }

    private static string Window(double used, long resetsAt) =>
        FormattableString.Invariant($"{{\"used_percentage\":{used},\"resets_at\":{resetsAt}}}");

    private Task<string> Report(DateTimeOffset at, string? fiveHours, string? sevenDays)
    {
        var limits = string.Join(",", new[] { ("five_hour", fiveHours), ("seven_day", sevenDays) }
            .Where(part => part.Item2 is not null).Select(part => $"\"{part.Item1}\":{part.Item2}"));
        return ReportRaw(at, $$$"""{"cwd":"C:\\private","model":{"id":"x"},"rate_limits":{ {{{limits}}} } }""");
    }

    private async Task<string> ReportRaw(DateTimeOffset at, string input)
    {
        var output = new StringWriter();
        await ClaudeUsageFile.RunStatusLineAsync(new StringReader(input), output, Claude, at);
        return output.ToString();
    }

    private double[] Stored() => ClaudeUsageFile.Read(Claude)!.Windows.Select(window => window.UsedPercent).ToArray();

    [TestMethod]
    public async Task Status_line_prints_the_quota_and_stores_only_numbers()
    {
        ClaudeUsageFile.Create(Claude);
        Assert.AreEqual("5 h: 24% | 7 dias: 41%", await Report(Now, Window(23.5, Unix + 900), Window(41.2, Unix + 90000)));
        var text = File.ReadAllText(Claude);
        Assert.IsFalse(text.Contains("private", StringComparison.Ordinal));
        Assert.AreEqual(1, Directory.GetFiles(Path.GetDirectoryName(Claude)!).Length);
    }

    [TestMethod]
    public async Task Status_line_writes_nothing_after_the_reading_was_turned_off()
    {
        Assert.AreEqual("5 h: 10%", await Report(Now, Window(10, Unix + 900), null));
        Assert.IsFalse(File.Exists(Claude));
    }

    [TestMethod]
    public async Task An_idle_session_cannot_bring_back_an_old_number()
    {
        ClaudeUsageFile.Create(Claude);
        await Report(Now, Window(50, Unix + 900), Window(30, Unix + 90000));
        await Report(Now.AddMinutes(1), Window(20, Unix + 900), null);
        Assert.AreEqual(Unix, ClaudeUsageFile.Read(Claude)!.ReadAt);
        CollectionAssert.AreEqual(new double[] { 50, 30 }, Stored());

        // The next window starts low; the window that did not come is kept.
        await Report(Now.AddMinutes(20), Window(2, Unix + 18900), null);
        CollectionAssert.AreEqual(new double[] { 2, 30 }, Stored());
        await Report(Now.AddMinutes(21), Window(50, Unix + 900), null);
        CollectionAssert.AreEqual(new double[] { 2, 30 }, Stored());

        // A day later a smaller number is a correction, not an idle session.
        await Report(Now.AddHours(25), null, Window(5, Unix + 90000 + 86400));
        CollectionAssert.AreEqual(new double[] { 2, 5 }, Stored());
    }

    [TestMethod]
    public async Task Bad_input_prints_nothing_and_changes_nothing()
    {
        ClaudeUsageFile.Create(Claude);
        var before = File.ReadAllText(Claude);
        foreach (var input in new[]
        {
            "", "not json", "[]", "{}", """{"rate_limits":null}""", """{"rate_limits":{"five_hour":null}}""",
            """{"rate_limits":{"five_hour":{"used_percentage":"9","resets_at":1}}}""",
            """{"rate_limits":{"five_hour":{"used_percentage":9,"resets_at":-1}}}""",
            """{"rate_limits":{"five_hour":{"used_percentage":9,"resets_at":1.5}}}""",
            new string(' ', 300 * 1024) + """{"rate_limits":{"five_hour":{"used_percentage":9,"resets_at":1999999999}}}""",
        }) Assert.AreEqual("", await ReportRaw(Now, input));
        Assert.AreEqual(before, File.ReadAllText(Claude));
    }

    [TestMethod]
    public void A_damaged_file_counts_as_on_and_without_a_reading()
    {
        Assert.IsNull(ClaudeUsageFile.Read(Claude));
        foreach (var text in new[] { "", "broken", "null", """{"ReadAt":1,"Windows":[null]}""", """{"ReadAt":1,"Windows":[{"Minutes":300,"UsedPercent":900,"ResetsAt":5}]}""", new string('x', 9000) })
        {
            File.WriteAllText(Claude, text);
            Assert.AreEqual(0, ClaudeUsageFile.Read(Claude)!.ReadAt);
            Assert.AreEqual(AiUsageStatus.Waiting, Tool("claude").Status);
        }
    }

    [TestMethod]
    public async Task A_day_without_readings_accepts_a_smaller_number_but_never_an_earlier_window()
    {
        ClaudeUsageFile.Create(Claude);
        await Report(Now, null, Window(70, Unix + 5 * 86400));
        await Report(Now.AddHours(25), null, Window(10, Unix + 4 * 86400));
        await Report(Now.AddHours(25), null, Window(90, Unix + 60 * 86400));
        CollectionAssert.AreEqual(new double[] { 70 }, Stored());
        await Report(Now.AddHours(25), null, Window(60, Unix + 5 * 86400));
        CollectionAssert.AreEqual(new double[] { 60 }, Stored());
    }

    [TestMethod]
    public async Task Simultaneous_sessions_keep_the_highest_number_of_each_window()
    {
        ClaudeUsageFile.Create(Claude);
        await Task.WhenAll(Enumerable.Range(1, 24).Select(index => Task.Run(() => index % 2 == 0
            ? Report(Now, Window(99 - index, Unix + 900), null)
            : Report(Now, null, Window(99 - index, Unix + 90000)))));
        CollectionAssert.AreEqual(new double[] { 97, 98 }, Stored());
    }

    [TestMethod]
    public async Task A_status_line_waiting_for_the_file_does_not_bring_it_back()
    {
        ClaudeUsageFile.Create(Claude);
        Task<string> report;
        using (new FileStream(Claude, FileMode.Open, FileAccess.Read, FileShare.Delete))
        {
            report = Task.Run(() => Report(Now, Window(10, Unix + 900), null));
            await Task.Delay(100);
            Assert.IsFalse(report.IsCompleted);
            ClaudeUsageFile.Delete(Claude);
        }
        Assert.AreEqual("5 h: 10%", await report);
        Assert.IsNull(ClaudeUsageFile.Read(Claude));
        Assert.AreEqual(AiUsageStatus.Off, Tool("claude").Status);
    }

    [TestMethod]
    public void Turning_off_changes_nothing_when_the_reading_cannot_be_deleted()
    {
        var (_, usage, settings, folder) = Installers();
        usage.Install(usage.Preview());
        var before = File.ReadAllText(settings);
        using (new FileStream(Path.Combine(folder, "usage.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            try { usage.Remove(usage.PreviewRemoval()); Assert.Fail("Reported off"); } catch (IOException) { }
        Assert.IsTrue(usage.Status().Installed);
        Assert.AreEqual(before, File.ReadAllText(settings));
        usage.Remove(usage.PreviewRemoval());
        Assert.IsFalse(Directory.Exists(folder));
    }

    [TestMethod]
    public void Codex_keeps_the_last_quota_when_newer_files_have_none()
    {
        var service = Service();
        Rollout("a", Now.AddMinutes(-9), Quota(Now.AddMinutes(-9), 42, Unix + 3600));
        Assert.AreEqual(42, service.Read().Tools[0].Windows[0].UsedPercent);
        for (var index = 0; index < 8; index++) Rollout("new" + index, Now, "{\"type\":\"session_meta\"}");
        Assert.AreEqual(42, service.Read().Tools[0].Windows[0].UsedPercent);
    }

    [TestMethod]
    public async Task A_date_no_reading_can_have_is_ignored_and_never_holds_an_old_number()
    {
        foreach (var at in new[] { DateTimeOffset.MinValue, DateTimeOffset.UnixEpoch, Now.AddYears(50) })
        {
            Rollout("a", Now, Quota(Now.AddMinutes(-3), 31, Unix + 3600), Quota(at, 99, Unix + 3600));
            Assert.AreEqual(31, Tool("codex").Windows[0].UsedPercent);
        }
        foreach (var (readAt, resetsAt) in new[] { (long.MaxValue, Unix + 900), (Unix, 253402300799) })
        {
            File.WriteAllText(Claude, $$"""{"ReadAt":{{readAt}},"Windows":[{"Minutes":300,"UsedPercent":90,"ResetsAt":{{resetsAt}}}]}""");
            if (readAt == long.MaxValue) Assert.AreEqual(AiUsageStatus.Waiting, Tool("claude").Status);
            await Report(Now, Window(5, Unix + 900), null);
            CollectionAssert.AreEqual(new double[] { 5 }, Stored());
        }
    }

    [TestMethod]
    public void A_window_that_ends_too_late_never_reaches_the_tablet()
    {
        var late = Unix + 60 * 86400;
        File.WriteAllText(Claude, $$"""{"ReadAt":{{Unix}},"Windows":[{"Minutes":300,"UsedPercent":90,"ResetsAt":{{late}}},{"Minutes":10080,"UsedPercent":12,"ResetsAt":{{Unix + 900}}}]}""");
        Assert.AreEqual(10080, Tool("claude").Windows.Single().Minutes);
        Rollout("a", Now, Quota(Now, 50, late));
        Assert.AreEqual(AiUsageStatus.Waiting, Tool("codex").Status);
    }

    [TestMethod]
    public void A_reading_taken_with_the_clock_ahead_is_dropped_when_the_clock_is_corrected()
    {
        var time = new FixedTime { Value = Now.AddDays(10) };
        var service = Service(time);
        Rollout("a", Now.AddDays(10), Quota(Now.AddDays(10), 80, Unix + 10 * 86400 + 900));
        Assert.AreEqual(80, service.Read().Tools[0].Windows[0].UsedPercent);
        time.Value = Now;
        Assert.AreEqual(AiUsageStatus.Waiting, service.Read().Tools[0].Status);
        Rollout("b", Now, Quota(Now, 7, Unix + 900));
        Assert.AreEqual(7, service.Read().Tools[0].Windows[0].UsedPercent);
    }

    [TestMethod]
    public void A_failed_turn_off_stays_on_everywhere()
    {
        var (_, usage, settings, folder) = Installers();
        File.WriteAllText(settings, "{\"keep\":1}");
        usage.Install(usage.Preview());
        var before = File.ReadAllText(settings);
        using (new FileStream(settings, FileMode.Open, FileAccess.Read, FileShare.Read))
            try { usage.Remove(usage.PreviewRemoval()); Assert.Fail("Reported off"); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        Assert.IsTrue(usage.Status().Installed);
        Assert.AreEqual(before, File.ReadAllText(settings));
        Assert.IsNotNull(ClaudeUsageFile.Read(Path.Combine(folder, "usage.json")));
        usage.Remove(usage.PreviewRemoval());
        Assert.AreEqual("{\"keep\":1}", File.ReadAllText(settings));
    }

    private static readonly string[] Names = ["exe", "dll", "deps.json", "runtimeconfig.json"];

    private (ClaudeHookInstaller Hook, ClaudeHookInstaller Usage, string Settings, string UsageFolder) Installers(string folder = "usage")
    {
        var source = Path.Combine(_root, "build");
        Directory.CreateDirectory(source);
        foreach (var name in Names) File.WriteAllText(Path.Combine(source, "PanelOS.ClaudeHook." + name), "fake " + name);
        var exe = Path.Combine(source, "PanelOS.ClaudeHook.exe");
        var settings = Path.Combine(_root, "settings.json");
        var usage = Path.Combine(_root, folder);
        return (new(settings, exe, Path.Combine(_root, "hook")), new(settings, exe, usage, ClaudeSettingsEntry.UsageStatusLine), settings, usage);
    }

    [TestMethod]
    public void Quota_entry_and_permission_hook_coexist_whatever_the_order_of_removal()
    {
        foreach (var usageFirst in new[] { false, true })
        foreach (var removeUsageFirst in new[] { false, true })
        {
            var (hook, usage, settings, folder) = Installers();
            File.WriteAllText(settings, "{\"keep\":1}");
            foreach (var installer in usageFirst ? new[] { usage, hook } : [hook, usage]) installer.Install(installer.Preview());
            using (var json = JsonDocument.Parse(File.ReadAllText(settings)))
            {
                Assert.AreEqual(1, json.RootElement.GetProperty("hooks").GetProperty("PermissionRequest").GetArrayLength());
                StringAssert.EndsWith(json.RootElement.GetProperty("statusLine").GetProperty("command").GetString()!, "PanelOS.ClaudeHook.exe statusline");
            }
            Assert.IsTrue(File.Exists(Path.Combine(folder, "usage.json")));
            var (first, second) = removeUsageFirst ? (usage, hook) : (hook, usage);
            first.Remove(first.PreviewRemoval());
            Assert.IsTrue(second.Status().Installed);
            StringAssert.Contains(File.ReadAllText(settings), removeUsageFirst ? "PermissionRequest" : "statusLine");
            second.Remove(second.PreviewRemoval());
            using var last = JsonDocument.Parse(File.ReadAllText(settings));
            Assert.AreEqual("keep", last.RootElement.EnumerateObject().Single().Name);
            Assert.IsFalse(Directory.Exists(folder));
        }
    }

    [TestMethod]
    public void Quota_entry_never_replaces_a_status_line_and_leaves_one_changed_later()
    {
        var (_, usage, settings, _) = Installers();
        const string own = """{"statusLine":{"type":"command","command":"mine"}}""";
        File.WriteAllText(settings, own);
        try { usage.Preview(); Assert.Fail("Replaced the user's line"); } catch (ClaudeStatusLineInUseException) { }
        File.Delete(settings);
        usage.Install(usage.Preview());
        File.WriteAllText(settings, own);
        usage.Remove(usage.PreviewRemoval());
        StringAssert.Contains(File.ReadAllText(settings), "mine");
    }

    [TestMethod]
    public void Command_uses_forward_slashes_and_quotes_only_a_folder_that_needs_them()
    {
        var entry = ClaudeSettingsEntry.UsageStatusLine;
        Assert.AreEqual("C:/a/b.exe statusline", entry.Command(@"C:\a\b.exe"));
        Assert.AreEqual("\"C:/a c/b.exe\" statusline", entry.Command(@"C:\a c\b.exe"));
        foreach (var path in new[] { @"C:\$(x)\b.exe", @"C:\`x`\b.exe", "C:\\!x\\b.exe" })
            try { entry.Command(path); Assert.Fail(path); } catch (ArgumentException) { }
    }

    [TestMethod]
    public async Task Session_sends_the_quota_only_to_a_tablet_that_asked_for_it()
    {
        Rollout("a", Now, Quota(Now, 19, Unix + 3600));
        await using (var harness = await Harness.StartAsync([ProtocolFeatures.AiUsage], aiUsage: Service()))
        {
            Assert.IsTrue(harness.HelloAcknowledgement.SupportsFeature(ProtocolFeatures.AiUsage));
            var state = await harness.ReadUntilAsync<AiUsageStateMessage>(MessageTypes.AiUsageState);
            Assert.AreEqual(19, state.Tools[0].Windows[0].UsedPercent);
        }
        await using var other = await Harness.StartAsync([ProtocolFeatures.StreamDeck], aiUsage: Service());
        Assert.IsFalse(other.HelloAcknowledgement.SupportsFeature(ProtocolFeatures.AiUsage));
        await using var old = await Harness.StartAsync([ProtocolFeatures.AiUsage]);
        Assert.IsFalse(old.HelloAcknowledgement.SupportsFeature(ProtocolFeatures.AiUsage));
    }
}
