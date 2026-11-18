using System.Diagnostics;
using System.Text;

namespace PanelOS.Windows.StreamDeck.Runtime;

/// <summary>Kinds of script a configured button may run.</summary>
public enum ScriptKind
{
    PowerShell,
    Batch,
}

/// <summary>
/// Builds the process that runs a configured <c>.ps1</c>, <c>.bat</c> or <c>.cmd</c> file.
/// </summary>
/// <remarks>
/// <para>
/// The script path always comes from the button configured on this PC; the tablet only names a button id.
/// The interpreter is never taken from configuration: it is <c>powershell.exe</c> or <c>cmd.exe</c> from
/// the Windows system folder, so a planted binary in the working directory or on PATH is never started.
/// </para>
/// <para>
/// PowerShell: <c>-File</c> receives every argument as its own list element (<c>ArgumentList</c>), so .NET quotes
/// each one and nothing is parsed by a shell. <c>-ExecutionPolicy Bypass</c> applies to this one process only
/// and is needed because a downloaded or unsigned script would otherwise be blocked; the script is the one the
/// user configured, and the policy is not a security boundary against that.
/// </para>
/// <para>
/// cmd.exe has no safe argument vector (the "BatBadBut" class of bugs): its own parser re-reads the line.
/// So for batch files the arguments must be plain words: anything cmd treats as an operator or expansion
/// (<c>" &amp; | &lt; &gt; ^ % !</c>, control characters) is refused instead of escaped, and each remaining
/// argument is wrapped in quotes.
/// </para>
/// </remarks>
public static class ScriptLaunchPlan
{
    private static readonly char[] CmdForbiddenInArguments =
        ['"', '&', '|', '<', '>', '^', '%', '!', '\r', '\n', '\0'];

    private static readonly char[] CmdForbiddenInPath = ['"', '%', '^', '!', '\r', '\n', '\0'];

    /// <summary>
    /// Turns a configured path into a normalized local path, or explains why it is refused.
    /// Normalizes first and then judges the result, so forms such as <c>//srv/share/a.bat</c>,
    /// <c>C:a.bat</c> (relative to the drive's current directory), <c>\a.bat</c> (root of the current drive),
    /// <c>\\?\UNC\...</c>, alternate data streams and drives mapped to a network share cannot slip through.
    /// </summary>
    public static bool TryResolveLocalPath(string? raw, Func<string, DriveType> driveType, out string path, out string error) =>
        TryResolveLocalPath(raw, driveType, ResolveLinkTarget, out path, out error);

    /// <summary>
    /// Where the symbolic link or junction at <paramref name="fullPath"/> points (one hop, as a full path), or null
    /// when it is not a link. The raw <c>LinkTarget</c> is used on purpose: <c>ResolveLinkTarget</c> turns a UNC
    /// target such as <c>\\localhost\C$</c> into a path under the current directory, which hides the network.
    /// </summary>
    internal static string? ResolveLinkTarget(string fullPath)
    {
        try
        {
            FileSystemInfo info = Directory.Exists(fullPath) ? new DirectoryInfo(fullPath) : new FileInfo(fullPath);
            var raw = info.LinkTarget;
            if (string.IsNullOrEmpty(raw))
            {
                return null;
            }

            raw = raw.StartsWith(@"\\?\", StringComparison.Ordinal) && !raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
                ? raw[4..] // NT-style prefix of a local target: \\?\C:\x
                : raw;
            if (Path.IsPathFullyQualified(raw))
            {
                return raw;
            }

            var parent = Path.GetDirectoryName(fullPath);
            return parent is null ? raw : Path.GetFullPath(raw, parent);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return @"\\?\unresolvable"; // a link that cannot be read is not trusted
        }
    }

    /// <param name="linkTarget">Returns where a link points (final target) or null when the path is not a link.</param>
    public static bool TryResolveLocalPath(
        string? raw,
        Func<string, DriveType> driveType,
        Func<string, string?> linkTarget,
        out string path,
        out string error)
    {
        path = string.Empty;
        error = "O caminho precisa ser absoluto e em disco local; caminhos relativos e de rede não são aceitos.";
        if (string.IsNullOrWhiteSpace(raw) || raw.Any(char.IsControl))
        {
            return false;
        }

        raw = raw.Trim();
        try
        {
            if (!Path.IsPathFullyQualified(raw))
            {
                return false; // C:rel, \rel, relative
            }

            var full = Path.GetFullPath(raw);
            if (!Path.IsPathFullyQualified(full) ||
                full.StartsWith(@"\\", StringComparison.Ordinal) || // UNC, \\?\ and \\.\ (also reached from //srv/x)
                full.IndexOf(':', 2) >= 0) // alternate data stream
            {
                return false;
            }

            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root) || root.Length < 3 || driveType(root) == DriveType.Network)
            {
                return false;
            }

            // A symbolic link or junction (the path itself or any folder on the way) can point at \\localhost\C$ or
            // a share even though the path reads as local. Judge where each link really ends up.
            if (!LinksStayLocal(full, driveType, linkTarget, 0))
            {
                error = "O caminho passa por um link simbólico que leva a um local de rede ou fora de um disco local.";
                return false;
            }

            path = full;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Every link on the path (the file and each folder) must end somewhere local; targets are followed in turn.</summary>
    private static bool LinksStayLocal(string full, Func<string, DriveType> driveType, Func<string, string?> linkTarget, int depth)
    {
        if (depth > 8)
        {
            return false; // a chain (or loop) of links this long is not a script location
        }

        var root = Path.GetPathRoot(full);
        for (var current = full; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current)!)
        {
            var target = linkTarget(current);
            if (target is not null &&
                (!IsLocal(target, driveType) || !LinksStayLocal(Path.GetFullPath(target), driveType, linkTarget, depth + 1)))
            {
                return false;
            }

            if (string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
        }

        return true;
    }

    private static bool IsLocal(string target, Func<string, DriveType> driveType)
    {
        if (!Path.IsPathFullyQualified(target) ||
            target.StartsWith(@"\\", StringComparison.Ordinal) ||
            target.IndexOf(':', 2) >= 0)
        {
            return false;
        }

        var root = Path.GetPathRoot(target);
        return !string.IsNullOrEmpty(root) && root.Length >= 3 && driveType(root) != DriveType.Network;
    }

    public static bool TryResolveLocalPath(string? raw, out string path, out string error) =>
        TryResolveLocalPath(raw, root => new DriveInfo(root).DriveType, out path, out error);

    public static bool TryGetKind(string? path, out ScriptKind kind)
    {
        kind = default;
        switch (Path.GetExtension(path ?? string.Empty).ToLowerInvariant())
        {
            case ".ps1":
                kind = ScriptKind.PowerShell;
                return true;
            case ".bat":
            case ".cmd":
                kind = ScriptKind.Batch;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Returns the start info, or an error sentence when the combination cannot be run safely.
    /// </summary>
    public static bool TryBuild(
        string scriptPath,
        string? rawArguments,
        string workingDirectory,
        out ProcessStartInfo startInfo,
        out string error)
    {
        startInfo = new ProcessStartInfo();
        error = string.Empty;
        if (!TryGetKind(scriptPath, out var kind))
        {
            error = "Tipo de script não suportado.";
            return false;
        }

        if (!CommandLineArguments.TrySplit(rawArguments, out var arguments))
        {
            error = "Os argumentos têm aspas sem fechar.";
            return false;
        }

        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        startInfo = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        if (kind == ScriptKind.PowerShell)
        {
            startInfo.FileName = Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe");
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", scriptPath })
            {
                startInfo.ArgumentList.Add(argument);
            }

            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            return true;
        }

        if (scriptPath.IndexOfAny(CmdForbiddenInPath) >= 0)
        {
            error = "O caminho do script tem caracteres que o cmd.exe interpretaria.";
            return false;
        }

        if (arguments.Any(a => a.IndexOfAny(CmdForbiddenInArguments) >= 0))
        {
            error = "Em .bat/.cmd os argumentos não podem ter aspas nem os caracteres & | < > ^ % !.";
            return false;
        }

        var line = new StringBuilder();
        line.Append('"').Append(scriptPath).Append('"');
        foreach (var argument in arguments)
        {
            line.Append(' ').Append('"').Append(argument).Append('"');
        }

        startInfo.FileName = Path.Combine(system, "cmd.exe");

        // /d: no AutoRun; /s /c "<line>": cmd strips exactly the outer pair of quotes and runs the rest.
        startInfo.Arguments = $"/d /s /c \"{line}\"";
        return true;
    }
}

/// <summary>Splits a configured argument string with the Windows command-line rules, without any shell.</summary>
public static class CommandLineArguments
{
    public static bool TrySplit(string? text, out List<string> arguments)
    {
        arguments = [];
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        var current = new StringBuilder();
        var inToken = false;
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\')
            {
                var slashes = 0;
                while (i < text.Length && text[i] == '\\')
                {
                    slashes++;
                    i++;
                }

                inToken = true;
                if (i < text.Length && text[i] == '"')
                {
                    current.Append('\\', slashes / 2);
                    if (slashes % 2 == 1)
                    {
                        current.Append('"');
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                    }
                }
                else
                {
                    current.Append('\\', slashes);
                    i--;
                }

                continue;
            }

            if (c == '"')
            {
                inQuotes = !inQuotes;
                inToken = true;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (inToken)
                {
                    arguments.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }
            }
            else
            {
                current.Append(c);
                inToken = true;
            }
        }

        if (inQuotes)
        {
            arguments = [];
            return false;
        }

        if (inToken)
        {
            arguments.Add(current.ToString());
        }

        return true;
    }
}

/// <summary>Text that came from outside (a button id from the tablet) made safe for one log line.</summary>
public static class LogText
{
    /// <summary>
    /// Control characters, Unicode format characters (U+202E and the other bidi controls, zero-width, and the
    /// supplementary-plane Tags U+E0000..), U+2028/2029 and unpaired surrogates. Judged per Rune, because
    /// <c>GetUnicodeCategory(char)</c> cannot see a character that needs a surrogate pair.
    /// </summary>
    private static bool IsHidden(System.Text.Rune rune) =>
        System.Text.Rune.IsControl(rune) ||
        System.Text.Rune.GetUnicodeCategory(rune) is
            System.Globalization.UnicodeCategory.Format or
            System.Globalization.UnicodeCategory.LineSeparator or
            System.Globalization.UnicodeCategory.ParagraphSeparator or
            System.Globalization.UnicodeCategory.PrivateUse or
            System.Globalization.UnicodeCategory.OtherNotAssigned;

    public static string Safe(string? text, int maximum = 64)
    {
        var clean = new StringBuilder();
        var truncated = false;
        foreach (var rune in (text ?? string.Empty).EnumerateRunes())
        {
            if (IsHidden(rune) || rune == System.Text.Rune.ReplacementChar)
            {
                continue;
            }

            if (clean.Length + rune.Utf16SequenceLength > maximum)
            {
                truncated = true;
                break;
            }

            clean.Append(rune.ToString());
        }

        return truncated ? clean + "…" : clean.ToString();
    }
}

/// <summary>Brakes on how fast and how many scripts buttons can start.</summary>
/// <param name="MinimumInterval">Least time between two starts of the same button.</param>
/// <param name="MaximumRunning">Scripts running at once on this PC (each one counts until everything it started is gone).</param>
/// <param name="TapsPerWindow">Script taps one tablet session may make in <paramref name="TapWindow"/>.</param>
public sealed record ScriptLimits(TimeSpan MinimumInterval, int MaximumRunning, int TapsPerWindow, TimeSpan TapWindow)
{
    public static ScriptLimits Default { get; } = new(TimeSpan.FromSeconds(2), 8, 10, TimeSpan.FromSeconds(10));
}

/// <summary>What happened when a script ran.</summary>
/// <param name="Exited">False when it was still running after the wait; <paramref name="Completion"/> then ends later.</param>
/// <param name="Completion">Resolves with the exit code when the script finishes (also set when it already did).</param>
/// <param name="Drained">
/// Ends when the script and everything it started are gone (or were ended at the hard limit). Null: same as
/// <paramref name="Completion"/> (nothing is tracked after the main process, e.g. "leave running").
/// </param>
/// <param name="DescendantsAtExit">Processes still alive in the job when the main process exited; null when untracked.</param>
public sealed record ScriptRunResult(
    bool Exited,
    int ExitCode,
    string Output,
    Task<int> Completion,
    Task? Drained = null,
    Task<int>? DescendantsAtExit = null);

/// <summary>Starts a prepared script process and reports how it ended. Abstracted so tests can fake it.</summary>
public interface IScriptRunner
{
    /// <summary>
    /// Cancelling <paramref name="cancellationToken"/> only stops the wait (the result then reads "still running");
    /// the script ends by itself, at the hard limit, or when the host closes.
    /// </summary>
    /// <param name="keepRunning">
    /// True (the button's explicit, confirmed "leave running" option): no time limit and no kill-on-close; the
    /// script and anything it starts survive the hard limit and the host closing, but are still tracked so the
    /// button stays taken while they live and "stop" can end them. False: contained as described above.
    /// </param>
    Task<ScriptRunResult> RunAsync(ProcessStartInfo startInfo, TimeSpan wait, CancellationToken cancellationToken, bool keepRunning = false);

    /// <summary>
    /// Ends every script this runner started and still tracks (the whole job tree; for "leave running" scripts only
    /// the main process tree). Returns how many runs were stopped.
    /// </summary>
    int StopAll() => 0;
}

/// <summary>
/// A Windows Job Object that holds a script and everything it starts. Closing the handle (the host exiting
/// included) kills the whole tree, and a process cap stops fork bombs.
/// </summary>
internal sealed class ScriptJob : IDisposable
{
    private const int ExtendedLimitInformation = 9;
    private const int BasicAccountingInformation = 1;
    private const uint LimitActiveProcess = 0x8;
    private const uint LimitKillOnJobClose = 0x2000;
    private IntPtr _handle;

    /// <param name="containing">
    /// True: kill-on-close and a process cap. False ("leave running"): the job only tracks the tree, so it can be
    /// counted and ended on request; closing its handle (the host exiting) leaves the processes running.
    /// </param>
    public ScriptJob(uint maximumActiveProcesses, bool containing = true)
    {
        _handle = CreateJobObject(IntPtr.Zero, null);
        if (_handle == IntPtr.Zero)
        {
            throw new System.ComponentModel.Win32Exception();
        }

        var info = new ExtendedLimits();
        info.Basic.LimitFlags = containing ? LimitKillOnJobClose | LimitActiveProcess : 0;
        info.Basic.ActiveProcessLimit = containing ? maximumActiveProcesses : 0;
        if (!SetInformationJobObject(_handle, ExtendedLimitInformation, ref info, (uint)System.Runtime.InteropServices.Marshal.SizeOf<ExtendedLimits>()))
        {
            var error = new System.ComponentModel.Win32Exception();
            Dispose();
            throw error;
        }
    }

    public void Assign(Process process)
    {
        if (!AssignProcessToJobObject(_handle, process.Handle))
        {
            throw new System.ComponentModel.Win32Exception();
        }
    }

    public int ActiveProcesses()
    {
        return _handle != IntPtr.Zero && QueryInformationJobObject(_handle, BasicAccounting, out var info, (uint)System.Runtime.InteropServices.Marshal.SizeOf<BasicAccountingInfo>(), IntPtr.Zero)
            ? (int)info.ActiveProcesses
            : 0;
    }

    public void Terminate()
    {
        if (_handle != IntPtr.Zero)
        {
            TerminateJobObject(_handle, 1);
        }
    }

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (handle != IntPtr.Zero)
        {
            CloseHandle(handle);
        }
    }

    private const int BasicAccounting = BasicAccountingInformation;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct BasicAccountingInfo
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimits info, uint size);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(IntPtr job, int infoClass, out BasicAccountingInfo info, uint size, IntPtr returned);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(IntPtr job, uint exitCode);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}

public sealed class WindowsScriptRunner : IScriptRunner
{
    private const int MaximumOutputChars = 4096;

    /// <summary>
    /// A parallel build (msbuild, ninja, make -j) easily has a few hundred live processes, so the cap is only a
    /// fork-bomb guard and sits well above that.
    /// </summary>
    public const int DefaultMaximumProcesses = 512;

    public static readonly TimeSpan DefaultHardLimit = TimeSpan.FromMinutes(10);

    private readonly TimeSpan _hardLimit;
    private readonly uint _maximumProcesses;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, Action> _active = new();
    private int _nextRunId;

    public int StopAll()
    {
        var stopped = 0;
        foreach (var entry in _active.ToArray())
        {
            if (_active.TryRemove(entry.Key, out var stop))
            {
                stop();
                stopped++;
            }
        }

        return stopped;
    }

    /// <param name="hardLimit">The script and everything it started are killed this long after the start.</param>
    /// <param name="maximumProcesses">Live processes allowed in the script's job.</param>
    public WindowsScriptRunner(TimeSpan? hardLimit = null, int maximumProcesses = DefaultMaximumProcesses)
    {
        _hardLimit = hardLimit is { } limit && limit > TimeSpan.Zero ? limit : DefaultHardLimit;
        _maximumProcesses = (uint)Math.Clamp(maximumProcesses, 2, 100_000);
    }

    public async Task<ScriptRunResult> RunAsync(
        ProcessStartInfo startInfo,
        TimeSpan wait,
        CancellationToken cancellationToken,
        bool keepRunning = false)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        cancellationToken.ThrowIfCancellationRequested();
        var tail = new OutputTail(MaximumOutputChars);
        // Always tracked in a job (to count, hold the button and stop on request); only a contained run is killed
        // with the host or at the hard limit.
        var job = new ScriptJob(_maximumProcesses, containing: !keepRunning);
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        process.Exited += (_, _) =>
        {
            try
            {
                exited.TrySetResult(process.ExitCode);
            }
            catch (InvalidOperationException)
            {
                exited.TrySetResult(-1);
            }
        };

        Task pumps;
        try
        {
            process.Start();
            try
            {
                job.Assign(process); // fail closed: an untracked script is not left running
            }
            catch
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { }
                throw;
            }

            pumps = Task.WhenAll(
                Pump(process.StandardOutput, tail),
                Pump(process.StandardError, tail));
            process.StandardInput.Close(); // `pause` and `set /p` fail at once instead of hanging a hidden window.
        }
        catch
        {
            job.Terminate();
            job.Dispose();
            process.Dispose();
            throw;
        }

        var completion = exited.Task;
        var started = Stopwatch.StartNew();
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var descendants = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runId = Interlocked.Increment(ref _nextRunId);
        _active[runId] = () =>
        {
            job.Terminate();
            try { process.Kill(entireProcessTree: true); } catch (Exception) { }
        };
        _ = Task.Run(async () =>
        {
            try
            {
                // Main process: bounded by the hard limit. Afterwards, anything it left behind in the job
                // is still bounded by the same limit and by the host's lifetime.
                if (keepRunning)
                {
                    // Left running on purpose: no time limit, nothing is killed. The job only keeps counting what is
                    // still alive so the button stays taken, and so "stop" can reach it.
                    await completion.ConfigureAwait(false);
                    descendants.TrySetResult(job.ActiveProcesses());
                    while (job.ActiveProcesses() > 0)
                    {
                        await Task.Delay(500).ConfigureAwait(false);
                    }

                    return;
                }

                if (await Task.WhenAny(completion, Task.Delay(_hardLimit)).ConfigureAwait(false) != completion)
                {
                    job.Terminate();
                }

                await completion.ConfigureAwait(false);
                descendants.TrySetResult(job.ActiveProcesses());
                while (job.ActiveProcesses() > 0 && started.Elapsed < _hardLimit)
                {
                    await Task.Delay(250).ConfigureAwait(false);
                }
            }
            finally
            {
                if (!keepRunning)
                {
                    job.Terminate();
                }

                job.Dispose();
                process.Dispose();
                _active.TryRemove(runId, out _);
                descendants.TrySetResult(0);
                drained.TrySetResult();
            }
        });

        // The token belongs to the tablet's request (a Wi-Fi drop cancels it). It only ends the wait: the script
        // keeps running and is stopped only by the hard limit or by the host closing (the job's kill-on-close).
        var finished = false;
        try
        {
            finished = await Task.WhenAny(completion, Task.Delay(wait, cancellationToken)).ConfigureAwait(false) == completion;
        }
        catch (OperationCanceledException)
        {
        }

        if (!finished)
        {
            return new ScriptRunResult(false, 0, tail.Text, completion, drained.Task, descendants.Task);
        }

        // Exited fires before the redirected streams are drained; a child that keeps the pipe open must not hold us.
        try { await pumps.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch (TimeoutException) { }
        return new ScriptRunResult(true, await completion.ConfigureAwait(false), tail.Text, completion, drained.Task, descendants.Task);
    }

    private static async Task Pump(StreamReader reader, OutputTail tail)
    {
        var buffer = new char[1024];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                tail.Append(buffer, read);
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    /// <summary>Keeps only the last N characters, so a script printing one gigantic line cannot grow memory.</summary>
    private sealed class OutputTail(int capacity)
    {
        private readonly StringBuilder _text = new();
        private readonly object _gate = new();

        public void Append(char[] buffer, int count)
        {
            lock (_gate)
            {
                _text.Append(buffer, 0, count);
                if (_text.Length > capacity)
                {
                    _text.Remove(0, _text.Length - capacity);
                }
            }
        }

        public string Text
        {
            get
            {
                lock (_gate)
                {
                    return _text.ToString();
                }
            }
        }
    }
}
