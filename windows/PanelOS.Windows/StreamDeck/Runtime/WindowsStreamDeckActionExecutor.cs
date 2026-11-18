using System.Diagnostics;

namespace PanelOS.Windows.StreamDeck.Runtime;

/// <summary>
/// Runs a configured button on this PC.
/// </summary>
/// <remarks>
/// <para>
/// Every path into this class starts from a button that already exists in the
/// local configuration. Nothing here accepts a command line, a script or a
/// shell string, so the future <c>streamdeck.invoke(buttonId)</c> from the
/// tablet cannot express anything the user has not configured on the PC.
/// </para>
/// <para>
/// Rules that keep LaunchApplication from becoming a shell: only <c>.exe</c>
/// targets start directly; <c>.ps1</c>, <c>.bat</c> and <c>.cmd</c> run through
/// <see cref="ScriptLaunchPlan"/> (absolute path, system interpreter, argument vector,
/// no window, bounded wait); every other script type and shortcut is refused; and
/// a known interpreter may be launched bare but never with arguments.
/// </para>
/// </remarks>
public sealed class WindowsStreamDeckActionExecutor : IStreamDeckActionExecutor
{
    private static readonly string[] ShellInterpreters =
    [
        "cmd",
        "powershell",
        "pwsh",
        "wscript",
        "cscript",
        "mshta",
        "rundll32",
        "regsvr32",
    ];

    private static readonly string[] AllowedUrlSchemes =
    [
        Uri.UriSchemeHttp,
        Uri.UriSchemeHttps,
        Uri.UriSchemeMailto,
    ];

    private readonly IStreamDeckConfigurationStore _store;
    private readonly IKeyboardInputService _keyboard;
    private readonly IProcessLauncher _processLauncher;
    private readonly IFileSystemProbe _fileSystem;
    private readonly IStreamDeckLog _log;
    private readonly IScriptRunner _scriptRunner;
    private readonly Func<string, DriveType> _driveType;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _runningButtons = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _lastStartMs = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Queue<long>> _taps = new(StringComparer.Ordinal);
    private readonly ScriptLimits _limits;
    private readonly TimeProvider _time;
    private int _runningScripts;

    /// <summary>How long a button waits for a script before answering "still running".</summary>
    public static readonly TimeSpan ScriptWait = TimeSpan.FromSeconds(15);

    public WindowsStreamDeckActionExecutor(
        IStreamDeckConfigurationStore store,
        IKeyboardInputService keyboard,
        IProcessLauncher processLauncher,
        IFileSystemProbe? fileSystem = null,
        IStreamDeckLog? log = null,
        IScriptRunner? scriptRunner = null,
        Func<string, DriveType>? driveType = null,
        ScriptLimits? limits = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(keyboard);
        ArgumentNullException.ThrowIfNull(processLauncher);
        _store = store;
        _keyboard = keyboard;
        _processLauncher = processLauncher;
        _fileSystem = fileSystem ?? new WindowsFileSystemProbe();
        _log = log ?? NullStreamDeckLog.Instance;
        _scriptRunner = scriptRunner ?? new WindowsScriptRunner();
        _driveType = driveType ?? (root => new DriveInfo(root).DriveType);
        _limits = limits ?? ScriptLimits.Default;
        _time = timeProvider ?? TimeProvider.System;
    }

    public async Task<StreamDeckActionResult> ExecuteAsync(
        string buttonId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(buttonId);
        _log.Write($"[StreamDeck] Invoke button={LogText.Safe(buttonId)}");

        StreamDeckConfigurationLoadResult loaded;
        try
        {
            loaded = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Failed(
                StreamDeckErrorCodes.ConfigurationUnavailable,
                $"Não foi possível ler a configuração: {exception.Message}");
        }

        if (loaded.Source == StreamDeckConfigurationSource.Unreadable)
        {
            return Failed(
                StreamDeckErrorCodes.ConfigurationUnavailable,
                loaded.Detail ?? "A configuração do Stream Deck não pôde ser lida.");
        }

        var button = loaded.Configuration.FindButton(buttonId);
        if (button is null)
        {
            return Failed(
                StreamDeckErrorCodes.ButtonNotFound,
                "O botão não existe na configuração deste PC.");
        }

        return await ExecuteButtonAsync(button, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<StreamDeckActionResult> ExecuteButtonAsync(
        StreamDeckButton button,
        CancellationToken cancellationToken) =>
        ExecuteButtonAsync(button, null, cancellationToken);

    public Task<StreamDeckActionResult> ExecuteButtonAsync(
        StreamDeckButton button,
        string? sessionKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(button);
        cancellationToken.ThrowIfCancellationRequested();

        // Starting a process and synthesizing input both block briefly; keep
        // them off the caller's thread so the UI stays responsive.
        return Task.Run(async () =>
        {
            if (button.Enabled &&
                button.Action is LaunchApplicationAction launch &&
                ScriptLaunchPlan.TryGetKind(launch.ExecutablePath?.Trim(), out var kind))
            {
                try
                {
                    _log.Write($"[StreamDeck] Action=RunScript kind={kind}");
                    return await RunScriptAsync(button.Id, sessionKey ?? LocalSession, launch, kind, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    _log.Write(
                        $"[StreamDeck] Failed code={StreamDeckErrorCodes.ExecutionFailed} " +
                        $"({exception.GetType().Name})");
                    return StreamDeckActionResult.Error(
                        StreamDeckErrorCodes.ExecutionFailed,
                        $"A ação falhou: {exception.Message}");
                }
            }

            return Execute(button);
        }, cancellationToken);
    }

    private const string LocalSession = "local";

    private async Task<StreamDeckActionResult> RunScriptAsync(
        string buttonKey,
        string sessionKey,
        LaunchApplicationAction action,
        ScriptKind kind,
        CancellationToken cancellationToken)
    {
        if (!TryAdmitTap(sessionKey))
        {
            return Failed(StreamDeckErrorCodes.RateLimited, "Muitos toques em botões de script nesta sessão; aguarde alguns segundos.");
        }

        if (!ScriptLaunchPlan.TryResolveLocalPath(action.ExecutablePath, _driveType, out var path, out var pathError))
        {
            return Failed(StreamDeckErrorCodes.ShellNotAllowed, pathError);
        }

        if (!_fileSystem.FileExists(path))
        {
            return Failed(
                StreamDeckErrorCodes.ApplicationNotFound,
                "Script não encontrado no caminho configurado.");
        }

        var workingDirectory = action.WorkingDirectory?.Trim();
        if (string.IsNullOrEmpty(workingDirectory))
        {
            workingDirectory = Path.GetDirectoryName(path)!;
        }
        else
        {
            if (!ScriptLaunchPlan.TryResolveLocalPath(workingDirectory, _driveType, out workingDirectory, out pathError))
            {
                return Failed(StreamDeckErrorCodes.ShellNotAllowed, pathError);
            }

            if (!_fileSystem.DirectoryExists(workingDirectory))
            {
                return Failed(
                    StreamDeckErrorCodes.ExecutionFailed,
                    "O diretório de trabalho configurado não existe.");
            }
        }

        if (!ScriptLaunchPlan.TryBuild(path, action.Arguments, workingDirectory, out var startInfo, out var error))
        {
            return Failed(StreamDeckErrorCodes.ShellNotAllowed, error);
        }

        // A launcher script that exits at once must not free the button: a minimum gap between starts per
        // button, one run per button (until everything it started is gone), and a ceiling on scripts at once.
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        if (!_runningButtons.TryAdd(buttonKey, 0))
        {
            return Failed(StreamDeckErrorCodes.AlreadyRunning, "Este botão já está em execução.");
        }

        if (_lastStartMs.TryGetValue(buttonKey, out var last) && now - last < (long)_limits.MinimumInterval.TotalMilliseconds)
        {
            _runningButtons.TryRemove(buttonKey, out _);
            return Failed(StreamDeckErrorCodes.RateLimited, "Este botão acabou de ser acionado; aguarde um instante.");
        }

        if (Interlocked.Increment(ref _runningScripts) > _limits.MaximumRunning)
        {
            Interlocked.Decrement(ref _runningScripts);
            _runningButtons.TryRemove(buttonKey, out _);
            return Failed(StreamDeckErrorCodes.Busy, "O PC já está executando scripts demais.");
        }

        _lastStartMs[buttonKey] = now;
        var keepRunning = action.IsKeepRunningConfirmed;
        ScriptRunResult run;
        try
        {
            // Never log argument values (they may carry secrets) or output text; only what ran and how it ended.
            _log.Write(
                $"[StreamDeck] Script start file={LogText.Safe(Path.GetFileName(path))} kind={kind} keepRunning={keepRunning}" +
                (action.KeepRunning && !keepRunning ? " keepRunningNotConfirmed=true" : string.Empty));
            run = await _scriptRunner.RunAsync(startInfo, ScriptWait, cancellationToken, keepRunning).ConfigureAwait(false);
        }
        catch
        {
            _runningButtons.TryRemove(buttonKey, out _);
            Interlocked.Decrement(ref _runningScripts);
            throw;
        }

        // The slot is held until the script and everything it started are gone, not just the main process.
        _ = (run.Drained ?? run.Completion).ContinueWith(
            finished =>
            {
                _runningButtons.TryRemove(buttonKey, out _);
                Interlocked.Decrement(ref _runningScripts);
                var exit = run.Completion.IsCompletedSuccessfully ? $"exit={run.Completion.Result}" : "exit=unknown";
                var descendants = run.DescendantsAtExit is { IsCompletedSuccessfully: true } d ? $"descendants={d.Result}" : "descendants=unknown";
                _log.Write($"[StreamDeck] Script end file={LogText.Safe(Path.GetFileName(path))} {exit} {descendants}");
            },
            TaskScheduler.Default);

        if (!run.Exited)
        {
            _log.Write($"[StreamDeck] Script running file={LogText.Safe(Path.GetFileName(path))}");
            return StreamDeckActionResult.Ok("Script em execução; o código de saída será registrado no log do host.");
        }

        if (run.ExitCode == 0)
        {
            _log.Write("[StreamDeck] Success");
            return StreamDeckActionResult.Ok("Script concluído (código de saída 0).");
        }

        var detail = LastLine(run.Output);
        return Failed(
            StreamDeckErrorCodes.ScriptFailed,
            $"O script terminou com código de saída {run.ExitCode}." +
            (detail.Length == 0 ? string.Empty : $" Última saída: {detail}"));
    }

    private StreamDeckActionResult StopScripts()
    {
        var stopped = _scriptRunner.StopAll();
        _log.Write($"[StreamDeck] Stop scripts count={stopped}");
        return StreamDeckActionResult.Ok(stopped == 0 ? "Nenhum script em execução." : $"{stopped} script(s) encerrado(s).");
    }

    /// <summary>Taps on script buttons per tablet session in a sliding window (the Control Center is one "local" session).</summary>
    private bool TryAdmitTap(string sessionKey)
    {
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var window = (long)_limits.TapWindow.TotalMilliseconds;
        var taps = _taps.GetOrAdd(sessionKey, _ => new Queue<long>());
        lock (taps)
        {
            while (taps.Count > 0 && now - taps.Peek() >= window)
            {
                taps.Dequeue();
            }

            if (taps.Count >= _limits.TapsPerWindow)
            {
                return false;
            }

            taps.Enqueue(now);
        }

        if (_taps.Count > 64)
        {
            foreach (var entry in _taps.ToArray())
            {
                bool idle;
                lock (entry.Value)
                {
                    idle = entry.Value.Count == 0 || now - entry.Value.Peek() >= window && now - entry.Value.Last() >= window;
                }

                if (idle && entry.Key != sessionKey)
                {
                    _taps.TryRemove(entry.Key, out _);
                }
            }
        }

        return true;
    }

    private static string LastLine(string output)
    {
        var line = output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault() ?? string.Empty;
        line = new string(line.Where(c => !char.IsControl(c)).ToArray());
        return line.Length <= 200 ? line : line[..200];
    }

    private StreamDeckActionResult Execute(StreamDeckButton button)
    {
        if (!button.Enabled)
        {
            return Failed(
                StreamDeckErrorCodes.ButtonDisabled,
                "O botão está desativado.");
        }

        if (button.Action is not { } action)
        {
            return Failed(
                StreamDeckErrorCodes.ActionNotConfigured,
                "Ação ainda não configurada.");
        }

        _log.Write($"[StreamDeck] Action={action.Kind}");
        try
        {
            var result = action switch
            {
                LaunchApplicationAction launch => LaunchApplication(launch),
                OpenUrlAction openUrl => OpenUrl(openUrl),
                KeyboardShortcutAction shortcut => SendShortcut(shortcut),
                MediaCommandAction media => SendMediaCommand(media),
                VolumeCommandAction volume => SendVolumeCommand(volume),
                StopScriptsAction => StopScripts(),
                PanelModeAction => Failed(
                    StreamDeckErrorCodes.UnsupportedAction,
                    "Mudar o modo do painel exige a integração com o PanelHost, " +
                    "que ainda não existe."),
                UnknownPanelAction unknown => Failed(
                    StreamDeckErrorCodes.UnsupportedAction,
                    $"Ação \"{unknown.RawKind}\" foi criada por uma versão mais " +
                    "nova e não pode ser executada por esta."),
                _ => Failed(
                    StreamDeckErrorCodes.UnsupportedAction,
                    "Tipo de ação não suportado."),
            };

            if (result.Success)
            {
                // Failures are already logged where they are produced.
                _log.Write("[StreamDeck] Success");
            }

            return result;
        }
        catch (Exception exception)
        {
            _log.Write(
                $"[StreamDeck] Failed code={StreamDeckErrorCodes.ExecutionFailed} " +
                $"({exception.GetType().Name})");
            return StreamDeckActionResult.Error(
                StreamDeckErrorCodes.ExecutionFailed,
                $"A ação falhou: {exception.Message}");
        }
    }

    private StreamDeckActionResult LaunchApplication(LaunchApplicationAction action)
    {
        var executablePath = action.ExecutablePath?.Trim();
        if (string.IsNullOrEmpty(executablePath))
        {
            return Failed(
                StreamDeckErrorCodes.ActionNotConfigured,
                "Nenhum executável foi configurado.");
        }

        // .ps1/.bat/.cmd never get here: ExecuteButtonAsync sends them to RunScriptAsync.

        if (!IsExecutableFile(executablePath))
        {
            return Failed(
                StreamDeckErrorCodes.ShellNotAllowed,
                "Somente .exe, .ps1, .bat e .cmd podem ser iniciados. Outros scripts " +
                "(.vbs, .js, .msi) e atalhos (.lnk) não são executados pelo PanelOS.");
        }

        var arguments = action.Arguments?.Trim();
        if (!string.IsNullOrEmpty(arguments) && IsShellInterpreter(executablePath))
        {
            return Failed(
                StreamDeckErrorCodes.ShellNotAllowed,
                "Um interpretador de comandos não pode receber argumentos: isso " +
                "seria execução de comando arbitrário.");
        }

        if (Path.IsPathRooted(executablePath) &&
            !_fileSystem.FileExists(executablePath))
        {
            return Failed(
                StreamDeckErrorCodes.ApplicationNotFound,
                "Aplicativo não encontrado no caminho configurado.");
        }

        var workingDirectory = action.WorkingDirectory?.Trim();
        if (!string.IsNullOrEmpty(workingDirectory))
        {
            if (!_fileSystem.DirectoryExists(workingDirectory))
            {
                return Failed(
                    StreamDeckErrorCodes.ExecutionFailed,
                    "O diretório de trabalho configurado não existe.");
            }
        }
        else if (Path.IsPathRooted(executablePath))
        {
            // Default to the application's own folder instead of inheriting the
            // Control Center's current directory.
            workingDirectory = Path.GetDirectoryName(executablePath);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,

            // Never a shell: CreateProcess starts the executable directly, so
            // no interpreter parses the arguments.
            UseShellExecute = false,
        };
        if (!string.IsNullOrEmpty(arguments))
        {
            // The configured string is handed over as-is. Nothing is built by
            // concatenating the file name with user text.
            startInfo.Arguments = arguments;
        }

        if (!string.IsNullOrEmpty(workingDirectory))
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        _processLauncher.Start(startInfo);
        return StreamDeckActionResult.Ok("Aplicativo iniciado.");
    }

    private StreamDeckActionResult OpenUrl(OpenUrlAction action)
    {
        var url = action.Url?.Trim();
        if (string.IsNullOrEmpty(url))
        {
            return Failed(
                StreamDeckErrorCodes.ActionNotConfigured,
                "Nenhuma URL foi configurada.");
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !AllowedUrlSchemes.Contains(uri.Scheme, StringComparer.OrdinalIgnoreCase))
        {
            return Failed(
                StreamDeckErrorCodes.InvalidUrl,
                "URL inválida. Apenas http, https e mailto são aceitos.");
        }

        // The shell picks the user's default browser or mail client; PanelOS
        // never chooses or launches one itself.
        _processLauncher.Start(new ProcessStartInfo
        {
            FileName = uri.AbsoluteUri,
            UseShellExecute = true,
        });
        return StreamDeckActionResult.Ok("URL aberta.");
    }

    private StreamDeckActionResult SendShortcut(KeyboardShortcutAction action)
    {
        if (!KeyboardChordBuilder.TryMap(action.Key, out var virtualKey))
        {
            return action.Key == PanelKey.None
                ? Failed(
                    StreamDeckErrorCodes.ActionNotConfigured,
                    "Nenhuma tecla foi configurada.")
                : Failed(
                    StreamDeckErrorCodes.UnsupportedAction,
                    $"A tecla {action.Key} ainda não é suportada.");
        }

        _keyboard.Send(KeyboardChordBuilder.Build(action.Modifiers, virtualKey));
        return StreamDeckActionResult.Ok("Atalho enviado.");
    }

    private StreamDeckActionResult SendMediaCommand(MediaCommandAction action)
    {
        _keyboard.Send(KeyboardChordBuilder.BuildTap(
            KeyboardChordBuilder.ForMediaCommand(action.Command)));
        return StreamDeckActionResult.Ok("Comando de mídia enviado.");
    }

    private StreamDeckActionResult SendVolumeCommand(VolumeCommandAction action)
    {
        var key = KeyboardChordBuilder.ForVolumeCommand(action.Command);
        if (key == PanelVirtualKey.None)
        {
            return Failed(
                StreamDeckErrorCodes.UnsupportedAction,
                "Definir um volume absoluto ainda não é suportado.");
        }

        _keyboard.Send(KeyboardChordBuilder.BuildTap(key));
        return StreamDeckActionResult.Ok("Comando de volume enviado.");
    }

    private static bool IsExecutableFile(string path) =>
        string.Equals(
            Path.GetExtension(path),
            ".exe",
            StringComparison.OrdinalIgnoreCase);

    private static bool IsShellInterpreter(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return ShellInterpreters.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    private StreamDeckActionResult Failed(string errorCode, string message)
    {
        _log.Write($"[StreamDeck] Failed code={errorCode}");
        return StreamDeckActionResult.Error(errorCode, message);
    }
}
