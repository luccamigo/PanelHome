using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PanelOS.Windows.StreamDeck;
using PanelOS.Windows.StreamDeck.Runtime;

namespace PanelHost.Tests;

/// <summary>
/// Buttons that run .ps1 / .bat / .cmd files configured on this PC. These tests start the real
/// powershell.exe and cmd.exe on harmless scripts that write a file inside a temp folder with spaces in its name.
/// </summary>
[TestClass]
public sealed class ScriptExecutionTests
{
    private string _dir = string.Empty;
    private ListLog _log = new();

    [TestInitialize]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), "panelos scripts " + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _log = new ListLog();
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [TestMethod]
    public async Task PowerShell_script_runs_hidden_with_spaced_path_and_a_quoted_argument()
    {
        var script = Write("grava com espaço.ps1", "param([string]$Out, [string]$Text)\r\nSet-Content -LiteralPath $Out -Value $Text -NoNewline -Encoding utf8\r\n");
        var output = Path.Combine(_dir, "saida ps.txt");

        var result = await Run(script, $"\"{output}\" \"diz \\\"oi\\\" & mundo\"");

        Assert.IsTrue(result.Success, result.Message);
        Assert.AreEqual("diz \"oi\" & mundo", File.ReadAllText(output));
        Assert.IsTrue(_log.Lines.Any(l => l.Contains("Script start file=grava com espaço.ps1")), string.Join("|", _log.Lines));
        Assert.IsFalse(_log.Lines.Any(l => l.Contains("oi")), "argument values are never logged");
    }

    [TestMethod]
    public async Task Batch_script_runs_with_spaced_path_and_a_space_separated_argument()
    {
        var script = Write("grava com espaço.bat", "@echo off\r\n> \"%~1\" echo %~2\r\n");
        var output = Path.Combine(_dir, "saida bat.txt");

        var result = await Run(script, $"\"{output}\" \"dois pedacos\"");

        Assert.IsTrue(result.Success, result.Message);
        Assert.AreEqual("dois pedacos", File.ReadAllText(output).Trim());
    }

    [TestMethod]
    public async Task Cmd_extension_is_run_like_bat_and_uses_the_configured_working_directory()
    {
        var other = Directory.CreateDirectory(Path.Combine(_dir, "pasta de trabalho")).FullName;
        var script = Write("cwd.cmd", "@echo off\r\n> \"%~dp0cwd.txt\" echo %CD%\r\n");

        var result = await Run(script, null, other);

        Assert.IsTrue(result.Success, result.Message);
        Assert.AreEqual(other, File.ReadAllText(Path.Combine(_dir, "cwd.txt")).Trim());
    }

    [TestMethod]
    public async Task Script_folder_is_the_default_working_directory()
    {
        var script = Write("cwd.ps1", "Set-Content -LiteralPath ($PSScriptRoot + '\\cwd.txt') -Value (Get-Location).Path -NoNewline\r\n");

        var result = await Run(script, null);

        Assert.IsTrue(result.Success, result.Message);
        Assert.AreEqual(_dir, File.ReadAllText(Path.Combine(_dir, "cwd.txt")));
    }

    [TestMethod]
    public async Task Batch_arguments_that_cmd_would_interpret_are_refused_and_nothing_runs()
    {
        var marker = Path.Combine(_dir, "nao deve existir.txt");
        var script = Write("args.bat", "@echo off\r\n> \"%~1\" echo ran\r\n");

        foreach (var evil in new[] { "x & echo oops", "x | y", "a\\\"b", "%PATH%", "^", "x > y", "!x!" })
        {
            var result = await Run(script, $"\"{marker}\" \"{evil}\"");
            Assert.AreEqual(StreamDeckErrorCodes.ShellNotAllowed, result.ErrorCode, evil);
        }

        Assert.IsFalse(File.Exists(marker));
    }

    [TestMethod]
    public async Task Missing_script_is_reported_without_starting_anything()
    {
        foreach (var name in new[] { "nao existe.ps1", "nao existe.bat" })
        {
            var result = await Run(Path.Combine(_dir, name), null);
            Assert.AreEqual(StreamDeckErrorCodes.ApplicationNotFound, result.ErrorCode, name);
        }

        Assert.IsFalse(_log.Lines.Any(l => l.Contains("Script start")));
    }

    [TestMethod]
    public async Task Non_zero_exit_code_comes_back_as_script_failed_with_the_code_and_last_output_line()
    {
        var ps = Write("falha.ps1", "Write-Output 'primeira'\r\n[Console]::Error.WriteLine('motivo do erro')\r\nexit 7\r\n");
        var bat = Write("falha.bat", "@echo off\r\necho linha final\r\nexit /b 3\r\n");

        var psResult = await Run(ps, null);
        Assert.AreEqual(StreamDeckErrorCodes.ScriptFailed, psResult.ErrorCode);
        StringAssert.Contains(psResult.Message, "código de saída 7");

        var batResult = await Run(bat, null);
        Assert.AreEqual(StreamDeckErrorCodes.ScriptFailed, batResult.ErrorCode);
        StringAssert.Contains(batResult.Message, "código de saída 3");
        StringAssert.Contains(batResult.Message, "linha final");
        Assert.IsTrue(_log.Lines.Any(l => l.Contains("Failed code=script_failed")));
    }

    [TestMethod]
    public async Task Script_waiting_for_input_does_not_hang_because_stdin_is_closed()
    {
        var bat = Write("pausa.bat", "@echo off\r\npause\r\nexit /b 0\r\n");
        var timer = Stopwatch.StartNew();

        var result = await Run(bat, null);

        Assert.IsTrue(timer.Elapsed < TimeSpan.FromSeconds(10), $"took {timer.Elapsed}");
        Assert.IsNotNull(result);
    }

    [TestMethod]
    public async Task Long_running_script_answers_still_running_without_blocking_and_logs_its_exit_later()
    {
        var script = Write("lento.ps1", "Start-Sleep -Seconds 3\r\nexit 5\r\n");
        var startInfo = Plan(script, null);
        var runner = new WindowsScriptRunner();
        var timer = Stopwatch.StartNew();

        var run = await runner.RunAsync(startInfo, TimeSpan.FromMilliseconds(400), default);

        Assert.IsFalse(run.Exited);
        Assert.IsTrue(timer.Elapsed < TimeSpan.FromSeconds(2.5), $"waited {timer.Elapsed}");
        Assert.AreEqual(5, await run.Completion.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    [TestMethod]
    public async Task Executor_reports_a_running_script_as_ok_and_the_host_log_gets_the_exit_code()
    {
        var script = Write("lento2.ps1", "Start-Sleep -Seconds 1\r\nexit 4\r\n");
        var runner = new SlowRunner();
        var result = await Run(script, null, runner: runner);

        Assert.IsTrue(result.Success, result.Message);
        StringAssert.Contains(result.Message, "em execução");
        runner.Finish(4);
        for (var i = 0; i < 50 && !_log.Lines.Any(l => l.Contains("Script end")); i++)
        {
            await Task.Delay(20);
        }

        Assert.IsTrue(_log.Lines.Any(l => l.Contains("Script end file=lento2.ps1 exit=4")), string.Join("|", _log.Lines));
    }

    [TestMethod]
    public async Task Relative_paths_other_script_types_and_shortcuts_stay_refused()
    {
        foreach (var path in new[] { @"scripts\x.ps1", @"\\servidor\pasta\x.ps1", Path.Combine(_dir, "a.vbs"), Path.Combine(_dir, "a.js"), Path.Combine(_dir, "a.lnk"), Path.Combine(_dir, "a.msi") })
        {
            var result = await Run(path, null);
            Assert.AreEqual(StreamDeckErrorCodes.ShellNotAllowed, result.ErrorCode, path);
        }
    }

    [TestMethod]
    public async Task Disabled_button_with_a_script_does_not_run()
    {
        var output = Path.Combine(_dir, "off.txt");
        var script = Write("off.ps1", $"Set-Content -LiteralPath '{output}' -Value x\r\n");
        var executor = Executor(new WindowsScriptRunner());

        var result = await executor.ExecuteButtonAsync(
            new StreamDeckButton { Id = "b", Enabled = false, Action = new LaunchApplicationAction { ExecutablePath = script } }, default);

        Assert.AreEqual(StreamDeckErrorCodes.ButtonDisabled, result.ErrorCode);
        Assert.IsFalse(File.Exists(output));
    }

    [TestMethod]
    public void Plan_never_uses_a_shell_string_for_powershell_and_quotes_batch_arguments()
    {
        var ps = Plan(Path.Combine(_dir, "a b.ps1"), "um \"dois tres\" quatro");
        Assert.AreEqual(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"), ps.FileName);
        Assert.AreEqual(string.Empty, ps.Arguments);
        CollectionAssert.AreEqual(
            new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(_dir, "a b.ps1"), "um", "dois tres", "quatro" },
            ps.ArgumentList.ToArray());
        Assert.IsFalse(ps.UseShellExecute);
        Assert.IsTrue(ps.CreateNoWindow);

        var bat = Plan(Path.Combine(_dir, "a b.bat"), "x \"y z\"");
        Assert.AreEqual(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"), bat.FileName);
        Assert.AreEqual($"/d /s /c \"\"{Path.Combine(_dir, "a b.bat")}\" \"x\" \"y z\"\"", bat.Arguments);
    }

    [TestMethod]
    public void Argument_splitter_follows_windows_rules()
    {
        void Case(string text, params string[] expected)
        {
            Assert.IsTrue(CommandLineArguments.TrySplit(text, out var actual), text);
            CollectionAssert.AreEqual(expected, actual, text);
        }

        Case("");
        Case("a  b\tc", "a", "b", "c");
        Case("\"a b\" c", "a b", "c");
        Case("a\\\"b", "a\"b");
        Case("\"C:\\pasta com espaço\\\\\" x", "C:\\pasta com espaço\\", "x");
        Case("\"\"", "");
        Assert.IsFalse(CommandLineArguments.TrySplit("\"aberta", out _));
    }

    [TestMethod]
    public void Local_path_resolver_normalizes_before_judging_and_refuses_every_non_local_form()
    {
        Func<string, DriveType> fixedDisk = _ => DriveType.Fixed;
        foreach (var bad in new[]
                 {
                     "//srv/share/a.bat", @"\\srv\share\a.bat", @"\\?\UNC\srv\share\a.bat", @"\\.\C:\a.bat", "//?/UNC/srv/share/a.bat",
                     "C:a.bat", @"\a.bat", "/a.bat", @"scripts\a.bat", "a.bat", @"C:\x\a.ps1:stream", "", "  ", "C:\\a\u0001.bat",
                 })
        {
            Assert.IsFalse(ScriptLaunchPlan.TryResolveLocalPath(bad, fixedDisk, out _, out _), bad);
        }

        Assert.IsTrue(ScriptLaunchPlan.TryResolveLocalPath(@"C:\x\..\y\a.bat", fixedDisk, out var path, out _));
        Assert.AreEqual(@"C:\y\a.bat", path);
        Assert.IsTrue(ScriptLaunchPlan.TryResolveLocalPath("C:/y/a.bat", fixedDisk, out path, out _));
        Assert.AreEqual(@"C:\y\a.bat", path);
    }

    [TestMethod]
    public void Drive_mapped_to_a_network_share_is_refused()
    {
        Func<string, DriveType> mapped = root => root.StartsWith("Z", StringComparison.OrdinalIgnoreCase) ? DriveType.Network : DriveType.Fixed;
        Assert.IsFalse(ScriptLaunchPlan.TryResolveLocalPath(@"Z:\tools\a.bat", mapped, out _, out _));
        Assert.IsTrue(ScriptLaunchPlan.TryResolveLocalPath(@"C:\tools\a.bat", mapped, out _, out _));
        Assert.IsTrue(ScriptLaunchPlan.TryResolveLocalPath(_dir + @"\a.bat", out _, out _), "the real temp drive is local");
    }

    [TestMethod]
    public async Task Executor_refuses_forged_paths_working_directories_and_network_drives_before_starting_anything()
    {
        var script = Write("ok.ps1", "exit 0\r\n");
        var executor = new WindowsStreamDeckActionExecutor(
            new FakeStreamDeckStore(new StreamDeckConfiguration()), new NoKeyboard(), new NoLauncher(), log: _log,
            scriptRunner: new SlowRunner(), driveType: root => root.StartsWith("Z", StringComparison.OrdinalIgnoreCase) ? DriveType.Network : DriveType.Fixed);

        foreach (var bad in new[] { "//srv/share/a.bat", "C:a.bat", @"\a.bat", @"Z:\a.bat" })
        {
            var result = await executor.ExecuteButtonAsync(
                new StreamDeckButton { Id = "b" + bad.Length, Action = new LaunchApplicationAction { ExecutablePath = bad } }, default);
            Assert.AreEqual(StreamDeckErrorCodes.ShellNotAllowed, result.ErrorCode, bad);
        }

        var cwd = await executor.ExecuteButtonAsync(
            new StreamDeckButton { Id = "cwd", Action = new LaunchApplicationAction { ExecutablePath = script, WorkingDirectory = "//srv/share" } }, default);
        Assert.AreEqual(StreamDeckErrorCodes.ShellNotAllowed, cwd.ErrorCode);
        Assert.IsFalse(_log.Lines.Any(l => l.Contains("Script start")));
    }

    [TestMethod]
    public async Task A_double_tap_runs_the_script_once_and_the_button_is_free_again_after_it_ends()
    {
        var script = Write("uma vez.ps1", "exit 0\r\n");
        var runner = new SlowRunner();
        var executor = Executor(runner);
        StreamDeckButton Button(string id) => new() { Id = id, Action = new LaunchApplicationAction { ExecutablePath = script } };

        var first = await executor.ExecuteButtonAsync(Button("dup"), default);
        var second = await executor.ExecuteButtonAsync(Button("dup"), default);
        var other = await executor.ExecuteButtonAsync(Button("outro"), default);

        Assert.IsTrue(first.Success, first.Message);
        Assert.AreEqual(StreamDeckErrorCodes.AlreadyRunning, second.ErrorCode);
        Assert.IsTrue(other.Success, "a different button is independent");
        Assert.AreEqual(2, runner.Starts);

        runner.Finish(0);
        for (var i = 0; i < 100 && (await executor.ExecuteButtonAsync(Button("dup"), default)).ErrorCode == StreamDeckErrorCodes.AlreadyRunning; i++)
        {
            await Task.Delay(20);
        }

        Assert.IsTrue(runner.Starts >= 3, "the button runs again once the first run ended");
    }

    [TestMethod]
    public async Task Cancelling_the_tablet_request_stops_only_the_wait_and_the_script_finishes_on_its_own()
    {
        var pidFile = Path.Combine(_dir, "pid cancel.txt");
        var doneFile = Path.Combine(_dir, "feito.txt");
        var script = Write("cancelavel.ps1",
            $"Set-Content -LiteralPath '{pidFile}' -Value $PID -NoNewline\r\nStart-Sleep -Seconds 3\r\nSet-Content -LiteralPath '{doneFile}' -Value ok\r\nexit 6\r\n");
        using var cts = new CancellationTokenSource();
        var run = new WindowsScriptRunner().RunAsync(Plan(script, null), TimeSpan.FromSeconds(30), cts.Token);

        await WaitForFile(pidFile);
        cts.Cancel(); // e.g. the Wi-Fi dropped during the first 15 seconds
        var result = await run;

        Assert.IsFalse(result.Exited, "the wait ended, the script did not");
        Assert.AreEqual(6, await result.Completion.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.IsTrue(File.Exists(doneFile), "the script ran to its end");
    }

    [TestMethod]
    public async Task A_token_that_is_already_cancelled_does_not_kill_a_script_the_executor_reports_as_running()
    {
        var doneFile = Path.Combine(_dir, "feito2.txt");
        var script = Write("cancelado.ps1", $"Start-Sleep -Seconds 2\r\nSet-Content -LiteralPath '{doneFile}' -Value ok\r\n");
        using var cts = new CancellationTokenSource();
        var run = new WindowsScriptRunner().RunAsync(Plan(script, null), TimeSpan.FromSeconds(30), cts.Token);
        cts.Cancel();
        var result = await run;

        Assert.AreEqual(0, await result.Completion.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.IsTrue(File.Exists(doneFile));
    }

    [TestMethod]
    public void Process_cap_is_sized_for_parallel_builds_and_the_hard_limit_is_an_instance_setting()
    {
        Assert.IsTrue(WindowsScriptRunner.DefaultMaximumProcesses >= 256);
        Assert.AreEqual(TimeSpan.FromMinutes(10), WindowsScriptRunner.DefaultHardLimit);
        Assert.IsNull(typeof(WindowsScriptRunner).GetProperty("HardLimit"), "no static, mutable HardLimit");
    }

    [TestMethod]
    public void A_link_that_ends_on_a_network_location_is_refused_for_the_file_and_for_any_parent_folder()
    {
        Func<string, DriveType> fixedDisk = _ => DriveType.Fixed;
        string? Links(string p) => p switch
        {
            @"C:\tools\perfil" => @"\\localhost\C$\Users",
            @"C:\tools\ok\a.bat" => @"C:\real\a.bat",
            @"C:\tools\rede.bat" => @"Z:\share\a.bat",
            _ => null,
        };
        Func<string, DriveType> mapped = r => r.StartsWith("Z", StringComparison.OrdinalIgnoreCase) ? DriveType.Network : DriveType.Fixed;

        Assert.IsFalse(ScriptLaunchPlan.TryResolveLocalPath(@"C:\tools\perfil\a.bat", fixedDisk, Links, out _, out var error), "folder link to a localhost admin share");
        StringAssert.Contains(error, "link");
        Assert.IsFalse(ScriptLaunchPlan.TryResolveLocalPath(@"C:\tools\rede.bat", mapped, Links, out _, out _), "file link to a mapped network drive");
        Assert.IsTrue(ScriptLaunchPlan.TryResolveLocalPath(@"C:\tools\ok\a.bat", mapped, Links, out _, out _), "a link to a local file is fine");
    }

    [TestMethod]
    public async Task A_real_directory_symlink_to_localhost_admin_share_is_refused_and_a_local_one_still_runs()
    {
        var script = Write("alvo.ps1", "exit 0\r\n");
        var toShare = Path.Combine(_dir, "para rede");
        var toLocal = Path.Combine(_dir, "para local");
        try
        {
            Directory.CreateSymbolicLink(toShare, @"\\localhost\C$");
            Directory.CreateSymbolicLink(toLocal, _dir);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            Assert.Inconclusive("Creating symbolic links needs Developer Mode or elevation: " + error.Message);
            return;
        }

        Assert.IsFalse(ScriptLaunchPlan.TryResolveLocalPath(Path.Combine(toShare, "Windows", "System32", "a.bat"), out _, out _));
        Assert.IsFalse(ScriptLaunchPlan.TryResolveLocalPath(toShare, out _, out _));
        Assert.IsTrue(ScriptLaunchPlan.TryResolveLocalPath(Path.Combine(toLocal, "alvo.ps1"), out _, out var error2), error2);

        var refused = await Run(Path.Combine(toShare, "x.ps1"), null);
        Assert.AreEqual(StreamDeckErrorCodes.ShellNotAllowed, refused.ErrorCode);
        var allowed = await Run(Path.Combine(toLocal, "alvo.ps1"), null);
        Assert.IsTrue(allowed.Success, allowed.Message);
        Assert.IsTrue(File.Exists(script));
    }

    [TestMethod]
    public async Task Grandchildren_that_outlive_the_script_are_killed_by_the_job_at_the_hard_limit()
    {
        var pidFile = Path.Combine(_dir, "pid neto.txt");
        var script = Write("neto.ps1",
            $"$p = Start-Process -FilePath powershell.exe -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 120' -WindowStyle Hidden -PassThru\r\n" +
            $"Set-Content -LiteralPath '{pidFile}' -Value $p.Id -NoNewline\r\nexit 0\r\n");
        var run = await new WindowsScriptRunner(hardLimit: TimeSpan.FromSeconds(3)).RunAsync(Plan(script, null), TimeSpan.FromSeconds(20), default);
        Assert.IsTrue(run.Exited);
        await WaitForFile(pidFile);
        var child = int.Parse(File.ReadAllText(pidFile));
        Assert.IsTrue(await WaitUntilGone(child, TimeSpan.FromSeconds(20)), "the grandchild must not escape the hard limit");
    }

    [TestMethod]
    public async Task One_gigantic_output_line_is_bounded_and_the_message_stays_short()
    {
        var script = Write("gigante.ps1", "[Console]::Out.Write(('x' * 5000000))\r\nexit 2\r\n");

        var result = await Run(script, null);

        Assert.AreEqual(StreamDeckErrorCodes.ScriptFailed, result.ErrorCode);
        Assert.IsTrue(result.Message.Length < 400, result.Message.Length.ToString());
    }

    [TestMethod]
    public async Task Button_ids_from_the_tablet_cannot_forge_log_lines()
    {
        var executor = Executor(new SlowRunner());

        await executor.ExecuteAsync("a\r\n[StreamDeck] Success forged" + new string('z', 500), default);

        var line = _log.Lines.First(l => l.Contains("Invoke button="));
        Assert.IsFalse(line.Contains('\n') || line.Contains('\r'));
        Assert.IsTrue(line.Length < 120, line.Length.ToString());
        Assert.AreEqual("abcd", LogText.Safe("a\nb\tc\u0000d"));
        // U+202E (right-to-left override) and the other bidi/format characters, zero-width space, U+2028/2029.
        Assert.AreEqual("abcdefgh", LogText.Safe("a\u202Eb\u202Ac\u2066d\u200Fe\u200Bf\u2028g\u2029h\u061C"));
        Assert.AreEqual("texto", LogText.Safe("\u202Etexto\u202C"));
    }

    [TestMethod]
    public async Task Keep_running_option_defaults_off_is_passed_to_the_runner_and_keeps_the_double_tap_guard()
    {
        var script = Write("fundo.ps1", "exit 0\r\n");
        var runner = new SlowRunner();
        var executor = Executor(runner);
        StreamDeckButton Button(bool keep)
        {
            var launch = new LaunchApplicationAction { ExecutablePath = script };
            launch.SetKeepRunning(keep);
            return new() { Id = "fundo", Action = launch };
        }

        Assert.IsFalse(new LaunchApplicationAction().KeepRunning, "off by default");
        var first = await executor.ExecuteButtonAsync(Button(true), default);
        Assert.IsTrue(first.Success, first.Message);
        Assert.AreEqual(true, runner.LastKeepRunning);
        var second = await executor.ExecuteButtonAsync(Button(true), default);
        Assert.AreEqual(StreamDeckErrorCodes.AlreadyRunning, second.ErrorCode, "double tap is refused while the main process runs");
        Assert.IsTrue(_log.Lines.Any(l => l.Contains("keepRunning=True")));

        runner.Finish(0);
        for (var i = 0; i < 100 && (await executor.ExecuteButtonAsync(Button(false), default)).ErrorCode == StreamDeckErrorCodes.AlreadyRunning; i++)
        {
            await Task.Delay(20);
        }

        Assert.AreEqual(false, runner.LastKeepRunning);
    }

    [TestMethod]
    public async Task With_keep_running_a_grandchild_survives_the_hard_limit_and_without_it_it_does_not()
    {
        async Task<int> Launch(bool keep, string name)
        {
            var pidFile = Path.Combine(_dir, name + ".pid");
            var script = Write(name + ".ps1",
                $"$p = Start-Process -FilePath powershell.exe -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 120' -WindowStyle Hidden -PassThru\r\n" +
                $"Set-Content -LiteralPath '{pidFile}' -Value $p.Id -NoNewline\r\nexit 0\r\n");
            var run = await new WindowsScriptRunner(hardLimit: TimeSpan.FromSeconds(2)).RunAsync(Plan(script, null), TimeSpan.FromSeconds(20), default, keep);
            Assert.IsTrue(run.Exited);
            await WaitForFile(pidFile);
            return int.Parse(File.ReadAllText(pidFile));
        }

        var kept = await Launch(true, "mantido");
        var contained = await Launch(false, "contido");
        try
        {
            Assert.IsTrue(await WaitUntilGone(contained, TimeSpan.FromSeconds(15)), "contained grandchild ends at the hard limit");
            await Task.Delay(1500);
            using var survivor = Process.GetProcessById(kept);
            Assert.IsFalse(survivor.HasExited, "the left-running grandchild survives the hard limit");
        }
        finally
        {
            try { using var p = Process.GetProcessById(kept); p.Kill(); } catch (ArgumentException) { }
        }
    }

    [TestMethod]
    public void Keep_running_is_saved_only_when_on_and_read_back()
    {
        string Save(bool keep)
        {
            var configuration = PanelOS.Windows.StreamDeck.StreamDeckDefaults.CreateConfiguration();
            configuration.Profiles[0].Pages[0].Buttons.Add(new StreamDeckButton
            {
                Id = "script-btn",
                Row = 3,
                Column = 3,
                Action = Launch(keep),
            });
            return PanelOS.Windows.StreamDeck.Serialization.StreamDeckJson.Serialize(configuration);
        }

        LaunchApplicationAction Launch(bool keep)
        {
            var launch = new LaunchApplicationAction { ExecutablePath = @"C:\a.bat" };
            launch.SetKeepRunning(keep);
            return launch;
        }

        bool Read(string json) => ((LaunchApplicationAction)PanelOS.Windows.StreamDeck.Serialization.StreamDeckJson
            .Deserialize(json).Profiles[0].Pages[0].Buttons.First(b => b.Id == "script-btn").Action!).IsKeepRunningConfirmed;

        var off = Save(false);
        var on = Save(true);
        Assert.IsFalse(off.Contains("keepRunning"), "files stay as before when the option is off");
        StringAssert.Contains(on, "\"keepRunning\": true");
        Assert.IsTrue(Read(on));
        Assert.IsFalse(Read(off));
    }

    // ---- Round 4: limits, confirmation, runes, stop, descendants

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 18, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    /// <summary>A launcher: the main process exits at once; the "drained" task says when its children are gone.</summary>
    private sealed class LauncherRunner : IScriptRunner
    {
        public TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Starts { get; private set; }

        public int Stopped { get; set; }

        public Task<ScriptRunResult> RunAsync(ProcessStartInfo startInfo, TimeSpan wait, CancellationToken cancellationToken, bool keepRunning = false)
        {
            Starts++;
            return Task.FromResult(new ScriptRunResult(true, 0, string.Empty, Task.FromResult(0), Drained.Task, Task.FromResult(2)));
        }

        public int StopAll() => Stopped;
    }

    private WindowsStreamDeckActionExecutor LimitedExecutor(IScriptRunner runner, ScriptLimits limits, TimeProvider time) =>
        new(new FakeStreamDeckStore(new StreamDeckConfiguration()), new NoKeyboard(), new NoLauncher(), log: _log, scriptRunner: runner, limits: limits, timeProvider: time);

    private StreamDeckButton ScriptButton(string id, string? script = null) =>
        new() { Id = id, Action = new LaunchApplicationAction { ExecutablePath = script ?? Write("lim " + id + ".ps1", "exit 0\r\n") } };

    [TestMethod]
    public async Task A_launcher_that_exits_at_once_does_not_free_the_button_five_taps_do_not_make_five_processes()
    {
        var time = new ManualTime();
        var runner = new LauncherRunner();
        var executor = LimitedExecutor(runner, ScriptLimits.Default, time);
        var button = ScriptButton("lanca");

        var results = new List<string?>();
        for (var i = 0; i < 5; i++)
        {
            results.Add((await executor.ExecuteButtonAsync(button, "tablet", default)).ErrorCode);
            time.Advance(TimeSpan.FromMilliseconds(300));
        }

        Assert.AreEqual(1, runner.Starts, "only the first tap started a process");
        Assert.IsNull(results[0]);
        CollectionAssert.AreEqual(new[] { StreamDeckErrorCodes.AlreadyRunning }, results.Skip(1).Distinct().ToArray(), "children still alive: the button stays taken");

        runner.Drained.SetResult();
        await WaitForLog("Script end");
        Assert.IsTrue(_log.Lines.Any(l => l.Contains("exit=0 descendants=2")), string.Join("|", _log.Lines));

        time.Advance(TimeSpan.FromMilliseconds(300));
        Assert.AreEqual(StreamDeckErrorCodes.RateLimited, (await executor.ExecuteButtonAsync(button, "tablet", default)).ErrorCode, "even when free, not within 2 s of the last start");
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.IsNull((await executor.ExecuteButtonAsync(button, "tablet", default)).ErrorCode);
        Assert.AreEqual(2, runner.Starts);
    }

    [TestMethod]
    public async Task A_global_ceiling_limits_scripts_running_at_once_and_is_configurable()
    {
        var time = new ManualTime();
        var runner = new LauncherRunner();
        var executor = LimitedExecutor(runner, ScriptLimits.Default with { MaximumRunning = 3, TapsPerWindow = 100 }, time);

        for (var i = 0; i < 3; i++)
        {
            Assert.IsNull((await executor.ExecuteButtonAsync(ScriptButton("b" + i), "tablet", default)).ErrorCode);
        }

        var fourth = await executor.ExecuteButtonAsync(ScriptButton("b3"), "tablet", default);
        Assert.AreEqual(StreamDeckErrorCodes.Busy, fourth.ErrorCode);
        Assert.AreEqual(3, runner.Starts);

        runner.Drained.SetResult();
        await WaitForLog("Script end");
        Assert.IsNull((await executor.ExecuteButtonAsync(ScriptButton("b3"), "tablet", default)).ErrorCode, "slots free up when the scripts are gone");
        Assert.AreEqual(8, ScriptLimits.Default.MaximumRunning);
    }

    [TestMethod]
    public async Task One_tablet_session_cannot_tap_script_buttons_faster_than_the_window_allows()
    {
        var time = new ManualTime();
        var runner = new LauncherRunner();
        runner.Drained.SetResult();
        var executor = LimitedExecutor(runner, new ScriptLimits(TimeSpan.Zero, 100, 3, TimeSpan.FromSeconds(10)), time);

        for (var i = 0; i < 3; i++)
        {
            Assert.IsNull((await executor.ExecuteButtonAsync(ScriptButton("s" + i), "A", default)).ErrorCode);
        }

        Assert.AreEqual(StreamDeckErrorCodes.RateLimited, (await executor.ExecuteButtonAsync(ScriptButton("s9"), "A", default)).ErrorCode);
        Assert.IsNull((await executor.ExecuteButtonAsync(ScriptButton("s9"), "B", default)).ErrorCode, "another session has its own budget");

        time.Advance(TimeSpan.FromSeconds(11));
        Assert.IsNull((await executor.ExecuteButtonAsync(ScriptButton("s9"), "A", default)).ErrorCode, "the window slid past the old taps");
        Assert.AreEqual(5, runner.Starts);
    }

    [TestMethod]
    public void Keep_running_is_tied_to_the_script_it_was_confirmed_for()
    {
        var launch = new LaunchApplicationAction { ExecutablePath = @"C:\a\x.bat", Arguments = "1", WorkingDirectory = @"C:\a" };
        launch.SetKeepRunning(true);
        Assert.IsTrue(launch.IsKeepRunningConfirmed);

        foreach (var change in new Action<LaunchApplicationAction>[]
                 {
                     l => l.ExecutablePath = @"C:\b\x.bat",
                     l => l.Arguments = "2",
                     l => l.WorkingDirectory = @"C:\b",
                 })
        {
            var copy = new LaunchApplicationAction { ExecutablePath = launch.ExecutablePath, Arguments = launch.Arguments, WorkingDirectory = launch.WorkingDirectory, KeepRunning = true, KeepRunningConfirmedFor = launch.KeepRunningConfirmedFor };
            Assert.IsTrue(copy.IsKeepRunningConfirmed);
            change(copy);
            Assert.IsTrue(copy.KeepRunning, "the stored flag alone is not enough");
            Assert.IsFalse(copy.IsKeepRunningConfirmed, "a changed script is not the confirmed one");
        }

        Assert.IsFalse(new LaunchApplicationAction { ExecutablePath = @"C:\a\x.bat", KeepRunning = true }.IsKeepRunningConfirmed, "a bare keepRunning (old or hand-edited file) is off");
    }

    [TestMethod]
    public void A_hand_edited_file_that_swaps_the_script_path_loses_keep_running()
    {
        var configuration = PanelOS.Windows.StreamDeck.StreamDeckDefaults.CreateConfiguration();
        var launch = new LaunchApplicationAction { ExecutablePath = @"C:\ok\a.bat" };
        launch.SetKeepRunning(true);
        configuration.Profiles[0].Pages[0].Buttons.Add(new StreamDeckButton { Id = "k", Row = 3, Column = 3, Action = launch });
        var json = PanelOS.Windows.StreamDeck.Serialization.StreamDeckJson.Serialize(configuration);
        Assert.IsTrue(Read(json));

        var edited = json.Replace(@"C:\\ok\\a.bat", @"C:\\evil\\a.bat");
        Assert.AreNotEqual(json, edited);
        Assert.IsFalse(Read(edited));

        bool Read(string text) => ((LaunchApplicationAction)PanelOS.Windows.StreamDeck.Serialization.StreamDeckJson
            .Deserialize(text).Profiles[0].Pages[0].Buttons.First(b => b.Id == "k").Action!).IsKeepRunningConfirmed;
    }

    [TestMethod]
    public async Task An_unconfirmed_keep_running_runs_contained_and_says_so_in_the_log()
    {
        var script = Write("sem confirmar.ps1", "exit 0\r\n");
        var runner = new SlowRunner();
        var executor = Executor(runner);
        var result = await executor.ExecuteButtonAsync(
            new StreamDeckButton { Id = "nc", Action = new LaunchApplicationAction { ExecutablePath = script, KeepRunning = true } }, default);

        Assert.IsTrue(result.Success, result.Message);
        Assert.AreEqual(false, runner.LastKeepRunning);
        Assert.IsTrue(_log.Lines.Any(l => l.Contains("keepRunning=False keepRunningNotConfirmed=true")), string.Join("|", _log.Lines));
    }

    [TestMethod]
    public void Log_text_is_judged_per_rune_so_supplementary_plane_tags_and_surrogates_are_handled()
    {
        Assert.AreEqual("ab", LogText.Safe("a\U000E0041\U000E007Fb"), "Tags block (U+E0000) is invisible");
        Assert.AreEqual("ab", LogText.Safe("a\uDC00b"), "an unpaired surrogate is dropped");
        Assert.AreEqual("a😀b", LogText.Safe("a😀b"), "a normal emoji stays");
        var cut = LogText.Safe("12345678😀", 9);
        Assert.AreEqual("12345678…", cut, "a pair is never split at the limit");
        Assert.AreEqual("x", LogText.Safe("\u202Ex\U000E0001"));
    }

    [TestMethod]
    public async Task Stop_scripts_button_ends_what_the_runner_is_running_and_reports_how_many()
    {
        var runner = new LauncherRunner { Stopped = 2 };
        var executor = Executor(runner);
        var result = await executor.ExecuteButtonAsync(new StreamDeckButton { Id = "stop", Action = new StopScriptsAction() }, "tablet", default);
        Assert.IsTrue(result.Success);
        StringAssert.Contains(result.Message, "2");
        Assert.IsTrue(_log.Lines.Any(l => l.Contains("Stop scripts count=2")));

        runner.Stopped = 0;
        var none = await executor.ExecuteButtonAsync(new StreamDeckButton { Id = "stop", Action = new StopScriptsAction() }, default);
        StringAssert.Contains(none.Message, "Nenhum");
    }

    [TestMethod]
    public async Task The_real_runner_stops_a_script_that_never_exits_with_its_children_contained_or_left_running()
    {
        var runner = new WindowsScriptRunner();
        var pids = new List<int>();
        async Task<ScriptRunResult> Start(string name, bool keep)
        {
            var pidFile = Path.Combine(_dir, name + ".pid");
            var script = Write(name + ".ps1",
                $"$p = Start-Process -FilePath powershell.exe -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 120' -WindowStyle Hidden -PassThru\r\n" +
                $"Set-Content -LiteralPath '{pidFile}' -Value ($PID.ToString() + ',' + $p.Id) -NoNewline\r\nStart-Sleep -Seconds 120\r\n");
            var run = await runner.RunAsync(Plan(script, null), TimeSpan.FromMilliseconds(300), default, keep);
            await WaitForFile(pidFile);
            pids.AddRange(File.ReadAllText(pidFile).Split(',').Select(int.Parse));
            return run;
        }

        var contained = await Start("trava1", false);
        var kept = await Start("trava2", true);
        Assert.IsFalse(contained.Exited);
        Assert.IsFalse(kept.Exited);

        Assert.AreEqual(2, runner.StopAll());

        foreach (var pid in pids)
        {
            Assert.IsTrue(await WaitUntilGone(pid), $"pid {pid} (index {pids.IndexOf(pid)}) should be gone");
        }

        Assert.IsTrue(contained.Drained!.Wait(TimeSpan.FromSeconds(15)), "the contained run drains once stopped");
        Assert.AreEqual(0, runner.StopAll());
    }

    [TestMethod]
    public async Task The_end_log_counts_the_descendants_and_the_button_stays_taken_until_they_are_gone()
    {
        var script = Write("filho.ps1", "Start-Process -FilePath powershell.exe -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 3' -WindowStyle Hidden\r\nexit 0\r\n");
        var executor = Executor(new WindowsScriptRunner());
        var button = new StreamDeckButton { Id = "filho", Action = new LaunchApplicationAction { ExecutablePath = script } };

        var first = await executor.ExecuteButtonAsync(button, default);
        Assert.IsTrue(first.Success, first.Message);
        var again = await executor.ExecuteButtonAsync(button, default);
        Assert.AreEqual(StreamDeckErrorCodes.AlreadyRunning, again.ErrorCode, "the script exited but its child is alive");

        await WaitForLog("Script end", TimeSpan.FromSeconds(20));
        var end = _log.Lines.First(l => l.Contains("Script end"));
        StringAssert.Matches(end, new System.Text.RegularExpressions.Regex(@"exit=0 descendants=[1-9]"));
    }

    private async Task WaitForLog(string text, TimeSpan? timeout = null)
    {
        var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (DateTime.UtcNow < until && !_log.Lines.Any(l => l.Contains(text)))
        {
            await Task.Delay(20);
        }

        Assert.IsTrue(_log.Lines.Any(l => l.Contains(text)), text + " not logged: " + string.Join("|", _log.Lines));
    }

    private static async Task WaitForFile(string path)
    {
        for (var i = 0; i < 300 && !(File.Exists(path) && new FileInfo(path).Length > 0); i++)
        {
            await Task.Delay(50);
        }

        Assert.IsTrue(File.Exists(path), path);
    }

    private static async Task<bool> WaitUntilGone(int pid, TimeSpan? timeout = null)
    {
        var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (DateTime.UtcNow < until)
        {
            try { using var p = Process.GetProcessById(pid); if (p.HasExited) return true; }
            catch (ArgumentException) { return true; }
            await Task.Delay(100);
        }

        return false;
    }

    private string Write(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        // .ps1 needs a BOM to be read as UTF-8; a BOM breaks the first line of a batch file.
        File.WriteAllText(path, content, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: path.EndsWith(".ps1", StringComparison.Ordinal)));
        return path;
    }

    private static ProcessStartInfo Plan(string script, string? arguments)
    {
        Assert.IsTrue(ScriptLaunchPlan.TryBuild(script, arguments, Path.GetDirectoryName(script)!, out var info, out var error), error);
        return info;
    }

    private WindowsStreamDeckActionExecutor Executor(IScriptRunner runner) =>
        new(new FakeStreamDeckStore(new StreamDeckConfiguration()), new NoKeyboard(), new NoLauncher(), log: _log, scriptRunner: runner,
            limits: new ScriptLimits(TimeSpan.Zero, 1000, 100_000, TimeSpan.FromSeconds(10)));

    private Task<StreamDeckActionResult> Run(string script, string? arguments, string? workingDirectory = null, IScriptRunner? runner = null) =>
        Executor(runner ?? new WindowsScriptRunner()).ExecuteButtonAsync(
            new StreamDeckButton
            {
                Id = "btn",
                Action = new LaunchApplicationAction { ExecutablePath = script, Arguments = arguments, WorkingDirectory = workingDirectory },
            },
            default);

    private sealed class ListLog : IStreamDeckLog
    {
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines
        {
            get { lock (_lines) { return [.. _lines]; } }
        }

        public void Write(string message)
        {
            lock (_lines) { _lines.Add(message); }
        }
    }

    private sealed class NoKeyboard : IKeyboardInputService
    {
        public void Send(IReadOnlyList<KeyboardInputEvent> events) => throw new InvalidOperationException();
    }

    private sealed class NoLauncher : IProcessLauncher
    {
        public void Start(ProcessStartInfo startInfo) => throw new InvalidOperationException("scripts never go through the plain launcher");
    }

    private sealed class SlowRunner : IScriptRunner
    {
        private readonly TaskCompletionSource<int> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Starts { get; private set; }

        public bool? LastKeepRunning { get; private set; }

        public Task<ScriptRunResult> RunAsync(ProcessStartInfo startInfo, TimeSpan wait, CancellationToken cancellationToken, bool keepRunning = false)
        {
            Starts++;
            LastKeepRunning = keepRunning;
            return Task.FromResult(new ScriptRunResult(false, 0, string.Empty, _done.Task));
        }

        public void Finish(int code) => _done.SetResult(code);
    }
}
