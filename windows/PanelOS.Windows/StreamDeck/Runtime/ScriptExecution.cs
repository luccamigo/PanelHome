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
    public static bool TryResolveLocalPath(string? raw, Func<string, DriveType> driveType, out string path, out string error)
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

            path = full;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return false;
        }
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
    public static string Safe(string? text, int maximum = 64)
    {
        var clean = new string((text ?? string.Empty).Where(c => !char.IsControl(c)).ToArray());
        return clean.Length <= maximum ? clean : clean[..maximum] + "…";
    }
}

/// <summary>What happened when a script ran.</summary>
/// <param name="Exited">False when it was still running after the wait; <paramref name="Completion"/> then ends later.</param>
/// <param name="Completion">Resolves with the exit code when the script finishes (also set when it already did).</param>
public sealed record ScriptRunResult(bool Exited, int ExitCode, string Output, Task<int> Completion);

/// <summary>Starts a prepared script process and reports how it ended. Abstracted so tests can fake it.</summary>
public interface IScriptRunner
{
    /// <summary>
    /// Cancelling <paramref name="cancellationToken"/> while waiting kills the script and its descendants;
    /// once this method has returned ("still running") the token no longer affects the script.
    /// </summary>
    Task<ScriptRunResult> RunAsync(ProcessStartInfo startInfo, TimeSpan wait, CancellationToken cancellationToken);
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
    private const uint MaximumActiveProcesses = 64;
    private IntPtr _handle;

    public ScriptJob()
    {
        _handle = CreateJobObject(IntPtr.Zero, null);
        if (_handle == IntPtr.Zero)
        {
            throw new System.ComponentModel.Win32Exception();
        }

        var info = new ExtendedLimits();
        info.Basic.LimitFlags = LimitKillOnJobClose | LimitActiveProcess;
        info.Basic.ActiveProcessLimit = MaximumActiveProcesses;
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

    /// <summary>The script and everything it started are killed this long after the start.</summary>
    public static TimeSpan HardLimit { get; set; } = TimeSpan.FromMinutes(10);

    public async Task<ScriptRunResult> RunAsync(
        ProcessStartInfo startInfo,
        TimeSpan wait,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        cancellationToken.ThrowIfCancellationRequested();
        var tail = new OutputTail(MaximumOutputChars);
        var job = new ScriptJob();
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
                job.Assign(process); // fail closed: an uncontained script is not left running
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
        _ = Task.Run(async () =>
        {
            try
            {
                // Main process: bounded by the hard limit. Afterwards, anything it left behind in the job
                // is still bounded by the same limit and by the host's lifetime.
                if (await Task.WhenAny(completion, Task.Delay(HardLimit)).ConfigureAwait(false) != completion)
                {
                    job.Terminate();
                }

                await completion.ConfigureAwait(false);
                while (job.ActiveProcesses() > 0 && started.Elapsed < HardLimit)
                {
                    await Task.Delay(1000).ConfigureAwait(false);
                }
            }
            finally
            {
                job.Terminate();
                job.Dispose();
                process.Dispose();
            }
        });

        bool finished;
        try
        {
            finished = await Task.WhenAny(completion, Task.Delay(wait, cancellationToken)).ConfigureAwait(false) == completion;
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            job.Terminate(); // cancelling the request stops the script too, not only the wait
            throw;
        }

        if (!finished)
        {
            return new ScriptRunResult(false, 0, tail.Text, completion);
        }

        // Exited fires before the redirected streams are drained; a child that keeps the pipe open must not hold us.
        try { await pumps.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch (TimeoutException) { }
        return new ScriptRunResult(true, await completion.ConfigureAwait(false), tail.Text, completion);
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
