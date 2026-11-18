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
    public async Task Cancelling_the_request_kills_the_script_process_not_only_the_wait()
    {
        var pidFile = Path.Combine(_dir, "pid cancel.txt");
        var script = Write("cancelavel.ps1", $"Set-Content -LiteralPath '{pidFile}' -Value $PID -NoNewline\r\nStart-Sleep -Seconds 60\r\n");
        using var cts = new CancellationTokenSource();
        var run = new WindowsScriptRunner().RunAsync(Plan(script, null), TimeSpan.FromSeconds(30), cts.Token);

        await WaitForFile(pidFile);
        cts.Cancel();
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => run);

        Assert.IsTrue(await WaitUntilGone(int.Parse(File.ReadAllText(pidFile))), "the script process must be gone");
    }

    [TestMethod]
    public async Task Grandchildren_that_outlive_the_script_are_killed_by_the_job_at_the_hard_limit()
    {
        var pidFile = Path.Combine(_dir, "pid neto.txt");
        var script = Write("neto.ps1",
            $"$p = Start-Process -FilePath powershell.exe -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 120' -WindowStyle Hidden -PassThru\r\n" +
            $"Set-Content -LiteralPath '{pidFile}' -Value $p.Id -NoNewline\r\nexit 0\r\n");
        var previous = WindowsScriptRunner.HardLimit;
        WindowsScriptRunner.HardLimit = TimeSpan.FromSeconds(3);
        try
        {
            var run = await new WindowsScriptRunner().RunAsync(Plan(script, null), TimeSpan.FromSeconds(20), default);
            Assert.IsTrue(run.Exited);
            await WaitForFile(pidFile);
            var child = int.Parse(File.ReadAllText(pidFile));
            Assert.IsTrue(await WaitUntilGone(child, TimeSpan.FromSeconds(20)), "the grandchild must not escape the hard limit");
        }
        finally
        {
            WindowsScriptRunner.HardLimit = previous;
        }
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
        new(new FakeStreamDeckStore(new StreamDeckConfiguration()), new NoKeyboard(), new NoLauncher(), log: _log, scriptRunner: runner);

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

        public Task<ScriptRunResult> RunAsync(ProcessStartInfo startInfo, TimeSpan wait, CancellationToken cancellationToken)
        {
            Starts++;
            return Task.FromResult(new ScriptRunResult(false, 0, string.Empty, _done.Task));
        }

        public void Finish(int code) => _done.SetResult(code);
    }
}
