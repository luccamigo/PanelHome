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

/// <summary>What happened when a script ran.</summary>
/// <param name="Exited">False when it was still running after the wait; <paramref name="Completion"/> then ends later.</param>
/// <param name="Completion">Resolves with the exit code when the script finishes (also set when it already did).</param>
public sealed record ScriptRunResult(bool Exited, int ExitCode, string Output, Task<int> Completion);

/// <summary>Starts a prepared script process and reports how it ended. Abstracted so tests can fake it.</summary>
public interface IScriptRunner
{
    Task<ScriptRunResult> RunAsync(ProcessStartInfo startInfo, TimeSpan wait, CancellationToken cancellationToken);
}

public sealed class WindowsScriptRunner : IScriptRunner
{
    private const int MaximumOutputChars = 4096;
    private static readonly TimeSpan HardLimit = TimeSpan.FromMinutes(10);

    public async Task<ScriptRunResult> RunAsync(
        ProcessStartInfo startInfo,
        TimeSpan wait,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var output = new StringBuilder();
        var gate = new object();
        void Capture(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (gate)
            {
                if (output.Length < MaximumOutputChars)
                {
                    output.Append(line).Append('\n');
                }
            }
        }

        process.OutputDataReceived += (_, e) => Capture(e.Data);
        process.ErrorDataReceived += (_, e) => Capture(e.Data);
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

        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            process.StandardInput.Close(); // `pause` and `set /p` fail at once instead of hanging a hidden window.
        }
        catch
        {
            process.Dispose();
            throw;
        }

        var completion = exited.Task;
        _ = Task.Run(async () =>
        {
            try
            {
                if (await Task.WhenAny(completion, Task.Delay(HardLimit)).ConfigureAwait(false) != completion)
                {
                    try { process.Kill(entireProcessTree: true); } catch (Exception) { }
                }

                await completion.ConfigureAwait(false);
            }
            finally
            {
                process.Dispose();
            }
        });

        var finished = await Task.WhenAny(completion, Task.Delay(wait, cancellationToken)).ConfigureAwait(false) == completion;
        string Snapshot()
        {
            lock (gate)
            {
                return output.ToString();
            }
        }

        if (!finished)
        {
            return new ScriptRunResult(false, 0, Snapshot(), completion);
        }

        // Exited fires before the redirected streams are drained; give them a moment.
        await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
        return new ScriptRunResult(true, await completion.ConfigureAwait(false), Snapshot(), completion);
    }
}
