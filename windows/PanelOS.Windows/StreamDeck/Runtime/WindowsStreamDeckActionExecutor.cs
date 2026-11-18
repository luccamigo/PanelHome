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

    /// <summary>How long a button waits for a script before answering "still running".</summary>
    public static readonly TimeSpan ScriptWait = TimeSpan.FromSeconds(15);

    public WindowsStreamDeckActionExecutor(
        IStreamDeckConfigurationStore store,
        IKeyboardInputService keyboard,
        IProcessLauncher processLauncher,
        IFileSystemProbe? fileSystem = null,
        IStreamDeckLog? log = null,
        IScriptRunner? scriptRunner = null,
        Func<string, DriveType>? driveType = null)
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
                    return await RunScriptAsync(button.Id, launch, kind, cancellationToken).ConfigureAwait(false);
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

    private async Task<StreamDeckActionResult> RunScriptAsync(
        string buttonKey,
        LaunchApplicationAction action,
        ScriptKind kind,
        CancellationToken cancellationToken)
    {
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

        // One run per button at a time: a double tap must not start a non-idempotent script twice.
        if (!_runningButtons.TryAdd(buttonKey, 0))
        {
            return Failed(StreamDeckErrorCodes.AlreadyRunning, "Este botão já está em execução.");
        }

        ScriptRunResult run;
        try
        {
            // Never log argument values (they may carry secrets) or output text; only what ran and how it ended.
            _log.Write($"[StreamDeck] Script start file={LogText.Safe(Path.GetFileName(path))} kind={kind} keepRunning={action.KeepRunning}");
            run = await _scriptRunner.RunAsync(startInfo, ScriptWait, cancellationToken, action.KeepRunning).ConfigureAwait(false);
        }
        catch
        {
            _runningButtons.TryRemove(buttonKey, out _);
            throw;
        }

        _ = run.Completion.ContinueWith(
            completed =>
            {
                _runningButtons.TryRemove(buttonKey, out _);
                _log.Write(
                    $"[StreamDeck] Script end file={LogText.Safe(Path.GetFileName(path))} " +
                    (completed.IsCompletedSuccessfully ? $"exit={completed.Result}" : "exit=unknown"));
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
