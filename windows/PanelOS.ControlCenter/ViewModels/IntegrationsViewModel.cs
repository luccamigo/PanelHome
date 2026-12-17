using System.Globalization;
using PanelOS.ControlCenter.Mvvm;
using PanelOS.ControlCenter.Services;
using PanelOS.Windows.Management;

namespace PanelOS.ControlCenter.ViewModels;

/// <summary>Presentation only. User actions own every write; refresh only reads status.</summary>
public sealed class IntegrationsViewModel : ObservableObject
{
    private readonly ILocalIntegrationAdmin _admin;
    private readonly ClaudeHookInstaller _installer, _usage;
    private readonly IClipboardService _clipboard;
    private readonly IConfirmationService _confirmation;
    private bool _available, _enabled, _busy, _reviewed, _processEnabled, _hookInstalled, _usageOn, _dialogOpen;
    private string _state = "PanelHost parado", _detail = "O PanelHost não está rodando, então nada recebe os avisos.";
    private string _port = "8777", _keyLabel = "Não criada", _lastRequest = "—", _rejected = "0", _outcome = "", _hookStatus = "Consultando…", _usageStatus = "Consultando…", _usageBackup = "";
    private string? _oneTimeKey;
    private string _dialogTitle = "", _previewText = "", _previewFiles = "", _dialogBody = "", _backup = "";
    private int _permissionTimeout = 60;
    private ClaudeHookInstallPreview? _installPreview;
    private ClaudeHookRemovalPreview? _removalPreview;
    /// <summary>The open dialog is about the quota reading, not the permission hook.</summary>
    private bool _usageDialog;
    private string _exampleKind = "curl";
    private string _homelabState = "off", _homelabAddress = "", _homelabRepositories = "", _homelabToken = "";
    /// <summary>What the PanelHost last said. A field that differs is being typed and the refresh leaves it alone.</summary>
    private string _savedAddress = "", _savedRepositories = "";
    private long _keyGeneration;

    public IntegrationsViewModel(ILocalIntegrationAdmin admin, ClaudeHookInstaller installer, ClaudeHookInstaller usage,
        IClipboardService clipboard, IConfirmationService confirmation)
    {
        _admin = admin; _installer = installer; _usage = usage; _clipboard = clipboard; _confirmation = confirmation;
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy);
        ToggleNoticesCommand = Command(ToggleNoticesAsync);
        RotateKeyCommand = Command(RotateKeyAsync);
        ApplyPortCommand = Command(ApplyPortAsync);
        TestNoticeCommand = Command(ct => SendAsync(new("test_notice"), ct), () => NoticesEnabled);
        TestPermissionCommand = Command(TestPermissionAsync);
        ApplyTimeoutCommand = Command(ct => SendAsync(new("configure", PermissionTimeoutSeconds: PermissionTimeout), ct));
        ToggleProcessesCommand = Command(ToggleProcessesAsync, () => ProcessReviewed);
        ConnectHomelabCommand = Command(ConnectHomelabAsync);
        DisconnectHomelabCommand = Command(DisconnectHomelabAsync, () => _savedAddress.Length > 0);
        ApplyRepositoriesCommand = Command(ct => SendAsync(new("homelab.repositories")
        { Repositories = HomelabRepositories.Split(['\n', '\r', ',', ';', ' '], StringSplitOptions.RemoveEmptyEntries) }, ct));
        PreviewInstallCommand = new RelayCommand(PreviewInstall, () => !DialogOpen && !_hookInstalled);
        PreviewRemovalCommand = new RelayCommand(PreviewRemoval, () => !DialogOpen && _hookInstalled);
        PreviewUsageOnCommand = new RelayCommand(PreviewUsageOn, () => !DialogOpen && !_usageOn);
        PreviewUsageOffCommand = new RelayCommand(PreviewUsageOff, () => !DialogOpen && _usageOn);
        ConfirmHookCommand = new RelayCommand(ConfirmHook, () => DialogOpen);
        CancelHookCommand = new RelayCommand(CancelHook);
        ViewHookCommand = new RelayCommand(ViewHook, () => _hookInstalled);
        CopyKeyCommand = new RelayCommand(() => { if (_oneTimeKey is { } key) _clipboard.SetText(key); }, () => HasOneTimeKey);
        DismissKeyCommand = new RelayCommand(ClearSensitive);
        CopyExampleCommand = new RelayCommand(() => _clipboard.SetText(Example));
    }

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand ToggleNoticesCommand { get; }
    public AsyncRelayCommand RotateKeyCommand { get; }
    public AsyncRelayCommand ApplyPortCommand { get; }
    public AsyncRelayCommand TestNoticeCommand { get; }
    public AsyncRelayCommand TestPermissionCommand { get; }
    public AsyncRelayCommand ApplyTimeoutCommand { get; }
    public AsyncRelayCommand ToggleProcessesCommand { get; }
    public AsyncRelayCommand ConnectHomelabCommand { get; }
    public AsyncRelayCommand DisconnectHomelabCommand { get; }
    public AsyncRelayCommand ApplyRepositoriesCommand { get; }
    public RelayCommand PreviewInstallCommand { get; }
    public RelayCommand PreviewRemovalCommand { get; }
    public RelayCommand PreviewUsageOnCommand { get; }
    public RelayCommand PreviewUsageOffCommand { get; }
    public RelayCommand ConfirmHookCommand { get; }
    public RelayCommand CancelHookCommand { get; }
    public RelayCommand ViewHookCommand { get; }
    public RelayCommand CopyKeyCommand { get; }
    public RelayCommand DismissKeyCommand { get; }
    public RelayCommand CopyExampleCommand { get; }
    public bool NoticesEnabled { get => _enabled; private set => SetProperty(ref _enabled, value); }
    public bool Available { get => _available; private set => SetProperty(ref _available, value); }
    public bool IsBusy { get => _busy; private set { if (SetProperty(ref _busy, value)) RaiseCommands(); } }
    public bool ProcessReviewed { get => _reviewed; private set => SetProperty(ref _reviewed, value); }
    public bool ProcessesEnabled { get => _processEnabled; private set => SetProperty(ref _processEnabled, value); }
    public string ProcessReason => ProcessReviewed ? "O PC nunca encerra processos do sistema ou críticos e registra cada pedido no log." : "Aguardando revisão de segurança.";
    public string NoticeStatus { get => _state; private set => SetProperty(ref _state, value); }
    public string NoticeDetail { get => _detail; private set => SetProperty(ref _detail, value); }
    public PanelStatusLevel NoticeLevel => NoticeStatus switch
    {
        "Ouvindo" => PanelStatusLevel.Good,
        "Erro" => PanelStatusLevel.Bad,
        "Falta a chave" or "Indisponível" => PanelStatusLevel.Warning,
        _ => PanelStatusLevel.Neutral,
    };
    public string HomelabAddress { get => _homelabAddress; set => SetProperty(ref _homelabAddress, value); }
    /// <summary>Typed by the user, sent once and then emptied. Never comes back from the PanelHost.</summary>
    public string HomelabToken { get => _homelabToken; set => SetProperty(ref _homelabToken, value); }
    public string HomelabRepositories { get => _homelabRepositories; set => SetProperty(ref _homelabRepositories, value); }
    public string HomelabStatus => _homelabState switch
    {
        "off" => "Zelador não conectado",
        "waiting" => "Conectado · lê quando o tablet estiver ligado",
        "ready" => "Conectado",
        "unreachable" => "O Zelador não respondeu",
        "refused" => "O Zelador recusou o token. Crie outro e conecte de novo",
        _ => "Não consegui confirmar o estado",
    };
    public PanelStatusLevel HomelabLevel => _homelabState switch
    {
        "ready" => PanelStatusLevel.Good, "unreachable" => PanelStatusLevel.Warning, "refused" => PanelStatusLevel.Bad, _ => PanelStatusLevel.Neutral,
    };
    public string Port { get => _port; set { if (SetProperty(ref _port, value)) OnPropertyChanged(nameof(Example)); } }
    public string KeyLabel { get => _keyLabel; private set => SetProperty(ref _keyLabel, value); }
    public string LastRequest { get => _lastRequest; private set => SetProperty(ref _lastRequest, value); }
    public string RejectedToday { get => _rejected; private set => SetProperty(ref _rejected, value); }
    public string Outcome { get => _outcome; private set => SetProperty(ref _outcome, value); }
    public string HookStatus { get => _hookStatus; private set => SetProperty(ref _hookStatus, value); }
    public string UsageStatus { get => _usageStatus; private set => SetProperty(ref _usageStatus, value); }
    public string UsageBackup { get => _usageBackup; private set => SetProperty(ref _usageBackup, value); }
    public string Backup { get => _backup; private set => SetProperty(ref _backup, value); }
    public string? OneTimeKey { get => _oneTimeKey; private set { if (SetProperty(ref _oneTimeKey, value)) { OnPropertyChanged(nameof(HasOneTimeKey)); CopyKeyCommand.RaiseCanExecuteChanged(); } } }
    public bool HasOneTimeKey => OneTimeKey is not null;
    public bool DialogOpen { get => _dialogOpen; private set { if (SetProperty(ref _dialogOpen, value)) RaiseCommands(); } }
    public string DialogTitle { get => _dialogTitle; private set => SetProperty(ref _dialogTitle, value); }
    public string DialogBody { get => _dialogBody; private set => SetProperty(ref _dialogBody, value); }
    public string PreviewText { get => _previewText; private set => SetProperty(ref _previewText, value); }
    /// <summary>The stable folder the hook is copied to; shown in the preview before anything is written.</summary>
    public string InstallDirectory => _installer.InstallDirectory;
    /// <summary>One line per file: name, SHA-256, size. Empty outside the install preview.</summary>
    public string PreviewFilesText { get => _previewFiles; private set { if (SetProperty(ref _previewFiles, value)) OnPropertyChanged(nameof(HasPreviewFiles)); } }
    public bool HasPreviewFiles => _previewFiles.Length > 0;
    public string DialogAction => (_installPreview, _removalPreview, _usageDialog) switch
    {
        (not null, _, false) => "Instalar",
        (not null, _, true) => "Ligar",
        (_, not null, false) => "Remover",
        (_, not null, true) => "Desligar",
        _ => "Fechar",
    };
    public IReadOnlyList<int> TimeoutOptions { get; } = [30, 60, 90, 120];
    public int PermissionTimeout { get => _permissionTimeout; set { if (TimeoutOptions.Contains(value)) SetProperty(ref _permissionTimeout, value); } }
    public IReadOnlyList<string> ExampleKinds { get; } = ["curl", "PowerShell", "Zelador"];
    public string ExampleKind { get => _exampleKind; set { if (SetProperty(ref _exampleKind, value)) OnPropertyChanged(nameof(Example)); } }
    public string Example
    {
        get
        {
            var port = int.TryParse(Port, out var parsed) && parsed is >= 1024 and <= 65535 ? parsed : 8777;
            var endpoint = $"http://127.0.0.1:{port}/v1/notices";
            return ExampleKind == "curl"
                ? $"curl -X POST {endpoint} -H \"Content-Type: application/json\" -H \"Authorization: Bearer <chave>\" -d \"{{\\\"title\\\":\\\"Build falhou\\\",\\\"text\\\":\\\"3 testes quebraram\\\"}}\""
                : $"Invoke-RestMethod -Method Post -Uri '{endpoint}' -Headers @{{ Authorization = 'Bearer <chave>' }} -ContentType 'application/json' -Body '{{\"title\":\"Build falhou\",\"text\":\"3 testes quebraram\"}}'";
        }
    }

    public async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (!IsBusy && !DialogOpen) await RefreshAsync(token).ConfigureAwait(true);
            await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(true);
        }
    }

    public async Task RefreshAsync(CancellationToken token)
    {
        try { Apply(await _admin.SendAsync(new("status"), token).ConfigureAwait(true)); }
        catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Available = false; NoticeStatus = "PanelHost parado";
            NoticeDetail = "O PanelHost não está rodando, então nada recebe os avisos.";
            ClearSensitive();
        }
        ReadHookStatus();
        RaiseCommands();
    }

    private AsyncRelayCommand Command(Func<CancellationToken, Task> action, Func<bool>? canExecute = null) =>
        new(async ct =>
        {
            IsBusy = true;
            try { await action(ct).ConfigureAwait(true); }
            catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException or System.Text.Json.JsonException)
            { Outcome = "O PanelHost não confirmou a operação. Confira o estado antes de tentar de novo."; }
            finally { IsBusy = false; }
        }, () => !IsBusy && Available && (canExecute?.Invoke() ?? true));

    /// <summary>True when the PanelHost did it.</summary>
    private async Task<bool> SendAsync(LocalIntegrationAdminRequest request, CancellationToken token)
    {
        var result = await _admin.SendAsync(request, token).ConfigureAwait(true);
        Apply(result);
        Outcome = result.Error switch
        {
            null => "Configuração recebida pelo PanelHost.",
            "review_required" => "Aguardando revisão de segurança.",
            "requires_unelevated" => "O PanelHost está aberto como administrador. Abra-o sem isso para permitir.",
            "disabled" => "Os avisos estão desligados ou falta a chave.",
            "tablet_disconnected" => "O tablet não está conectado.",
            "invalid_port" => "Escolha uma porta entre 1024 e 65535.",
            "homelab_address" => "Use o endereço do Zelador na Tailscale, como https://100.64.0.1:9443.",
            "homelab_token" => "Isso não parece um token do Zelador. Ele começa com cpz_.",
            "homelab_refused" => "O Zelador recusou esse token. Confira se ele ainda vale.",
            "homelab_unreachable" => "Não consegui ler o Zelador nesse endereço. Confira se a Tailscale está ligada e se o endereço abre no navegador. Nada foi salvo.",
            "homelab_repositories" => "Escreva até 3 repositórios, um por linha, no formato dono/nome.",
            _ => "O PanelHost recusou a operação. Confira a configuração.",
        };
        if (request.Action == "test_notice" && result.Error is null) Outcome = "Aviso enviado. Procure no tablet; se estiver desconectado, ele espera na fila.";
        if (request.Action == "rotate_key") OneTimeKey = result.OneTimeKey;
        return result.Error is null;
    }

    private async Task ConnectHomelabAsync(CancellationToken token)
    {
        if (HomelabToken.Trim().Length == 0) { Outcome = "Cole o token de acesso do Zelador."; return; }
        Outcome = "Conectando ao Zelador…";
        // A refused token stays in the field: Zelador shows it only once, and the address may be what is wrong.
        if (await SendAsync(new("homelab.connect") { Address = HomelabAddress, Token = HomelabToken }, token).ConfigureAwait(true))
        {
            HomelabToken = "";
            Outcome = "Zelador conectado. O tablet mostra os containers na página Homelab.";
        }
    }
    private async Task DisconnectHomelabAsync(CancellationToken token)
    {
        if (!_confirmation.Confirm("Desconectar do Zelador?", "O PanelOS apaga o token deste PC e o tablet deixa de mostrar o servidor. Para cancelar o token, revogue-o no Zelador.")) return;
        if (await SendAsync(new("homelab.disconnect"), token).ConfigureAwait(true)) Outcome = "Zelador desconectado. O token foi apagado deste PC.";
    }
    private Task ToggleNoticesAsync(CancellationToken token)
    {
        if (NoticesEnabled && !_confirmation.Confirm("Desligar os avisos?", "A chave atual deixa de funcionar. Ao ligar de novo, gere outra e atualize seus programas.")) return Task.CompletedTask;
        if (NoticesEnabled) ClearSensitive();
        return SendAsync(new("configure", Enabled: !NoticesEnabled), token);
    }
    private Task RotateKeyAsync(CancellationToken token)
    {
        if (KeyLabel != "Não criada" && !_confirmation.Confirm("Gerar uma nova chave?", "A chave atual deixa de funcionar na hora. Atualize todo programa que a usa.")) return Task.CompletedTask;
        ClearSensitive();
        return SendAsync(new("rotate_key"), token);
    }
    private Task ApplyPortAsync(CancellationToken token)
    {
        if (!int.TryParse(Port, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1024 or > 65535)
        { Outcome = "Escolha uma porta entre 1024 e 65535."; return Task.CompletedTask; }
        return SendAsync(new("configure", Port: port), token);
    }
    private Task ToggleProcessesAsync(CancellationToken token)
    {
        if (!ProcessReviewed) { Outcome = "Aguardando revisão de segurança."; return Task.CompletedTask; }
        if (!ProcessesEnabled && !_confirmation.Confirm("Permitir encerrar processos pelo tablet?", "Qualquer pessoa com acesso ao tablet poderá encerrar processos do seu usuário, segurando o botão. Processos do sistema continuam protegidos.")) return Task.CompletedTask;
        return SendAsync(new("processes.configure", Enabled: !ProcessesEnabled), token);
    }
    private async Task TestPermissionAsync(CancellationToken token)
    {
        Outcome = "Pedido enviado. Aguardando o tablet…";
        await SendAsync(new("test_permission"), token).ConfigureAwait(true);
        if (Outcome == "Configuração recebida pelo PanelHost.") Outcome = "Teste concluído. Confira a decisão no tablet e no estado do PanelHost.";
    }

    private void Apply(LocalIntegrationAdminResult result)
    {
        if (_keyGeneration != result.KeyGeneration) ClearSensitive();
        _keyGeneration = result.KeyGeneration;
        Available = true; NoticesEnabled = result.Enabled; Port = result.Port.ToString(CultureInfo.InvariantCulture);
        KeyLabel = result.KeySuffix is null ? "Não criada" : "panelos_••••••••••••" + result.KeySuffix;
        LastRequest = result.LastRequestUnixMs is long timestamp ? DateTimeOffset.FromUnixTimeMilliseconds(timestamp).ToLocalTime().ToString("g", Resources.ControlCenterStrings.FormatCulture) : "—";
        RejectedToday = result.RejectedAuthenticationToday.ToString(Resources.ControlCenterStrings.FormatCulture);
        PermissionTimeout = result.PermissionTimeoutSeconds;
        ProcessReviewed = result.ProcessTerminationReviewed; ProcessesEnabled = result.ProcessTerminationEnabled;
        OnPropertyChanged(nameof(ProcessReason));
        ApplyHomelab(result);
        (NoticeStatus, NoticeDetail) = result.State switch
        {
            "listening" => ("Ouvindo", "Aceitando pedidos feitos neste PC."),
            "disabled" => ("Desligado", "Os avisos estão desligados. Nada escuta neste PC."),
            "key_required" => ("Falta a chave", "Gere uma chave para começar. Sem chave, todo pedido é recusado."),
            "port_in_use" => ("Erro", $"A porta {result.Port} já está em uso. Escolha outra porta."),
            "requires_unelevated" => ("Indisponível", "Abra o PanelHost sem elevação para receber avisos."),
            _ => ("Indisponível", "Não consegui confirmar o estado dos avisos."),
        };
        OnPropertyChanged(nameof(NoticeLevel));
        RaiseCommands();
    }

    private void ApplyHomelab(LocalIntegrationAdminResult result)
    {
        _homelabState = result.HomelabState;
        OnPropertyChanged(nameof(HomelabStatus)); OnPropertyChanged(nameof(HomelabLevel));
        var address = result.HomelabAddress ?? "";
        if (address != _savedAddress) { _savedAddress = address; HomelabAddress = address; }
        var repositories = string.Join(Environment.NewLine, result.HomelabRepositories);
        if (repositories != _savedRepositories) { _savedRepositories = repositories; HomelabRepositories = repositories; }
    }

    public void ClearSensitive() { OneTimeKey = null; }
    private void ReadHookStatus()
    {
        try
        {
            var status = _installer.Status(); _hookInstalled = status.Installed;
            HookStatus = StatusText(status, "Instalado", "arquivo do hook");
            Backup = status.BackupPath ?? "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        { HookStatus = "Não consegui ler o estado do hook."; }
        try
        {
            var status = _usage.Status(); _usageOn = status.Installed;
            UsageStatus = StatusText(status, "Ligado", "arquivo do leitor");
            UsageBackup = status.BackupPath ?? "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        { UsageStatus = "Não consegui ler o estado da leitura."; }
    }
    private static string StatusText(ClaudeHookStatus status, string on, string file)
    {
        if (!status.Installed) return "Desligado";
        var notes = new List<string>();
        if (status.Changed) notes.Add("arquivo de configurações alterado depois");
        if (status.HookFilesChanged) notes.Add(file + " alterado ou ausente");
        if (status.Outdated) notes.Add(on == "Ligado" ? "desatualizado: desligue e ligue de novo para usar a versão atual" : "desatualizado: remova e instale de novo para usar a versão atual");
        return notes.Count == 0 ? on : on + " · " + string.Join(" · ", notes);
    }
    private static string Describe(ClaudeHookFilePreview file) => $"{file.Name}  {file.Sha256}  {file.Length} bytes";
    private void PreviewInstall()
    {
        try
        {
            _installPreview = _installer.Preview(); _removalPreview = null; _usageDialog = false;
            DialogTitle = "Instalar o hook do PanelOS?";
            var folder = string.IsNullOrEmpty(_installPreview.InstallDirectory) ? _installer.InstallDirectory : _installPreview.InstallDirectory;
            DialogBody = $"Vou copiar os arquivos listados para {folder} e acrescentar uma entrada em {_installPreview.SettingsPath} que aponta para essa cópia, nunca para a pasta do build. Abaixo estão os arquivos com o SHA-256 e o texto exato que será gravado. Backup em {_installPreview.BackupPath}. O hook só fala com o PanelHost deste usuário por pipe local; sem chave ou HTTP. A cada pedido, o nome da ferramenta e da pasta do projeto, além do resumo do comando ou do caminho do arquivo, aparecem na tela do tablet. Evite usar com comandos que contenham senhas ou tokens.";
            PreviewFilesText = string.Join("\n", (_installPreview.Files ?? []).Select(Describe));
            PreviewText = _installPreview.Text; OpenDialog();
        }
        catch (FileNotFoundException)
        { Outcome = "Faltam arquivos do hook ao lado do Control Center. Nada foi gravado."; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException or InvalidDataException)
        { Outcome = "Não consegui preparar a instalação. Confira se as configurações são um JSON válido. Nada foi gravado."; }
    }
    private void PreviewRemoval()
    {
        try
        {
            _removalPreview = _installer.PreviewRemoval(); _installPreview = null; _usageDialog = false; PreviewText = ""; PreviewFilesText = "";
            DialogTitle = _removalPreview.Mode == "restore_backup" ? "Remover o hook?" : "Remover só a entrada do PanelOS?";
            DialogBody = (_removalPreview.Mode == "restore_backup" ? "O arquivo volta exatamente ao backup anterior à instalação." :
                "O arquivo mudou ou o backup não existe mais. Vou retirar só o hook do PanelOS e manter o resto.") +
                $" As cópias do hook em {_installer.InstallDirectory} que ainda têm o hash instalado também são apagadas, e a pasta, se ficar vazia.";
            OpenDialog();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        { Outcome = "Não consegui preparar a remoção. Nada foi alterado."; }
    }
    private void PreviewUsageOn()
    {
        try
        {
            _installPreview = _usage.Preview(); _removalPreview = null; _usageDialog = true;
            DialogTitle = "Ligar a leitura da cota do Claude?";
            DialogBody = $"Vou copiar os arquivos listados para {_usage.InstallDirectory} e acrescentar a entrada statusLine em {_installPreview.SettingsPath}. Com ela, o próprio Claude Code entrega a cota ao PanelOS a cada resposta no terminal. Fora do terminal, o PanelOS lê a cota que o Claude Code guarda em .claude.json, na sua pasta de usuário; nenhum login ou senha é usado, e o PanelOS guarda só as porcentagens, a hora da renovação e a hora da leitura. Vai aparecer uma linha com a cota no terminal do Claude Code, e o número só se atualiza enquanto você usa o Claude Code. Backup em {_installPreview.BackupPath}. Abaixo estão os arquivos com o SHA-256 e o texto exato que será gravado.";
            PreviewFilesText = string.Join("\n", (_installPreview.Files ?? []).Select(Describe));
            PreviewText = _installPreview.Text; OpenDialog();
        }
        catch (ClaudeStatusLineInUseException)
        { Outcome = "O Claude Code já tem uma linha de status sua, e ele só aceita uma. Não mexi nela. Para ver a cota no tablet, retire essa linha e tente de novo."; }
        catch (FileNotFoundException)
        { Outcome = "Faltam arquivos do leitor ao lado do Control Center. Nada foi gravado."; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException or InvalidDataException)
        { Outcome = "Não consegui preparar a leitura da cota. Confira se as configurações são um JSON válido. Nada foi gravado."; }
    }
    private void PreviewUsageOff()
    {
        try
        {
            _removalPreview = _usage.PreviewRemoval(); _installPreview = null; _usageDialog = true; PreviewText = ""; PreviewFilesText = "";
            DialogTitle = "Desligar a leitura da cota do Claude?";
            DialogBody = (_removalPreview.Mode == "restore_backup" ? "O arquivo volta exatamente ao backup anterior." :
                "O arquivo mudou ou o backup não existe mais. Vou retirar só a linha de status do PanelOS e manter o resto.") +
                $" A última leitura e as cópias em {_usage.InstallDirectory} também são apagadas.";
            OpenDialog();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        { Outcome = "Não consegui preparar o desligamento. Nada foi alterado."; }
    }
    private void ViewHook()
    {
        try
        {
            _installPreview = null; _removalPreview = null; _usageDialog = false; PreviewFilesText = "";
            DialogTitle = "Configurações do hook"; DialogBody = _installer.SettingsPath;
            PreviewText = File.ReadAllText(_installer.SettingsPath); OpenDialog();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Outcome = "Não consegui ler o arquivo."; }
    }
    private void OpenDialog() { ClearSensitive(); DialogOpen = true; OnPropertyChanged(nameof(DialogAction)); }
    private void ConfirmHook()
    {
        try
        {
            if (_usageDialog && _installPreview is { } on) { _usage.Install(on); Outcome = "Leitura ligada. A cota aparece no tablet depois da próxima resposta do Claude Code."; }
            else if (_usageDialog && _removalPreview is { } off)
            {
                _usage.Remove(off);
                Outcome = "Leitura desligada. O tablet deixa de mostrar a cota do Claude." +
                    (Directory.Exists(_usage.InstallDirectory) ? $" Sobraram arquivos em {_usage.InstallDirectory}; nada mais os usa e você pode apagar a pasta." : "");
            }
            else if (_installPreview is { } install) { _installer.Install(install); Outcome = "Hook instalado. O backup foi guardado."; }
            else if (_removalPreview is { } removal) { _installer.Remove(removal); Outcome = "Hook removido. O Claude Code volta a perguntar só no terminal."; }
            CancelHook(); ReadHookStatus(); RaiseCommands();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException or InvalidDataException)
        {
            Outcome = _usageDialog && _removalPreview is not null
                ? "Não foi possível concluir o desligamento. Feche e tente desligar de novo."
                : "O arquivo mudou ou não pôde ser gravado. Feche e confira uma nova prévia.";
        }
    }
    private void CancelHook() { DialogOpen = false; _usageDialog = false; _installPreview = null; _removalPreview = null; PreviewText = ""; PreviewFilesText = ""; DialogBody = ""; }
    private void RaiseCommands()
    {
        foreach (var command in new[] { ToggleNoticesCommand, RotateKeyCommand, ApplyPortCommand, TestNoticeCommand,
            TestPermissionCommand, ApplyTimeoutCommand, ToggleProcessesCommand,
            ConnectHomelabCommand, DisconnectHomelabCommand, ApplyRepositoriesCommand }) command.RaiseCanExecuteChanged();
        PreviewInstallCommand.RaiseCanExecuteChanged(); PreviewRemovalCommand.RaiseCanExecuteChanged();
        PreviewUsageOnCommand.RaiseCanExecuteChanged(); PreviewUsageOffCommand.RaiseCanExecuteChanged();
        ConfirmHookCommand.RaiseCanExecuteChanged(); ViewHookCommand.RaiseCanExecuteChanged();
    }
}
