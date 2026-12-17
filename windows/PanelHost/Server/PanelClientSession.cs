using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PanelHost.Hosting;
using PanelHost.Input;
using PanelHost.Management;
using PanelHost.Protocol;
using PanelHost.Services;
using PanelHost.Video;
using PanelHost.Transport;
using PanelOS.Windows.StreamDeck.Icons;

// Imported by name rather than by namespace: PanelOS.Windows.StreamDeck also
// defines MediaCommand and VolumeCommand, which are different types from the
// protocol enums of the same name used throughout this file.
using StreamDeckSnapshot = PanelOS.Windows.StreamDeck.StreamDeckSnapshot;
using StreamDeckSnapshotChangedEventArgs =
    PanelOS.Windows.StreamDeck.StreamDeckSnapshotChangedEventArgs;

namespace PanelHost.Server;

internal sealed class PanelClientSession
{
    private const int AudioMixerCommandCapacity = 64;
    private static readonly TimeSpan SlowTelemetryTick = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TelemetryInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan AiUsageInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PcContextInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HomelabInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan DesktopOperationTeardownTimeout =
        TimeSpan.FromSeconds(5);

    private readonly ITelemetryService _telemetryService;
    private readonly IMediaService _mediaService;
    private readonly IVolumeService _volumeService;
    private readonly IDesktopService _desktopService;
    private readonly ITouchInjectionService _touchInjectionService;
    private readonly IStreamDeckService _streamDeckService;
    private readonly LoopMediaService? _loopMediaService;
    private readonly AudioMixerService? _audioMixer;
    private readonly AiUsageService? _aiUsage;
    private readonly PcContextService? _pcContext;
    private readonly HomelabService? _homelab;
    private readonly VideoSessionLifetime? _videoSessionLifetime;
    private readonly PanelHostRuntimeState? _runtimeState;
    private readonly ILogger<PanelClientSession> _logger;
    private readonly TextWriter _compatibilityLog;
    private readonly Func<IComputerStatsSource> _computerStatsSource;
    private readonly LocalNoticeBroker? _notices;
    private readonly ClaudePermissionBroker? _permissions;
    private readonly ProcessTerminationService? _termination;

    /// <summary>
    /// A Wi-Fi session never owns the display, touch, the microphone, permissions or
    /// process termination. It must not stop what a cable session is using either.
    /// </summary>
    private readonly bool _overWifi;
    private int _touchReceiveDebugCount;
    private int _touchMoveDebugCount;

    /// <summary>
    /// Layout the tablet was last told about. Every invocation is checked
    /// against it, so a button pressed while the configuration was changing
    /// cannot run whatever the same id means now.
    /// </summary>
    private StreamDeckSnapshot _streamDeckSnapshot = StreamDeckSnapshot.Empty;

    /// <summary>Names this tablet session for the per-session limits on script buttons.</summary>
    private readonly string _streamDeckSessionKey = Guid.NewGuid().ToString("N");

    public PanelClientSession(
        ITelemetryService telemetryService,
        IMediaService mediaService,
        IVolumeService volumeService,
        IDesktopService desktopService,
        VideoSessionLifetime? videoSessionLifetime = null,
        ITouchInjectionService? touchInjectionService = null,
        IStreamDeckService? streamDeckService = null,
        PanelHostRuntimeState? runtimeState = null,
        ILogger<PanelClientSession>? logger = null,
        Func<IComputerStatsSource>? computerStatsSource = null,
        LocalNoticeBroker? notices = null,
        ClaudePermissionBroker? permissions = null,
        ProcessTerminationService? termination = null,
        LoopMediaService? loopMediaService = null,
        AudioMixerService? audioMixer = null,
        AiUsageService? aiUsage = null,
        PcContextService? pcContext = null,
        HomelabService? homelab = null,
        bool overWifi = false)
    {
        _overWifi = overWifi;
        _telemetryService = telemetryService;
        _mediaService = mediaService;
        _volumeService = volumeService;
        _desktopService = desktopService;
        _videoSessionLifetime = overWifi ? null : videoSessionLifetime;
        _touchInjectionService = (overWifi ? null : touchInjectionService) ??
            UnavailableTouchInjectionService.Instance;
        _streamDeckService = streamDeckService ??
            UnavailableStreamDeckService.Instance;
        _runtimeState = runtimeState;
        _logger = logger ?? NullLogger<PanelClientSession>.Instance;
        _compatibilityLog = new LoggerTextWriter(_logger);
        _computerStatsSource = computerStatsSource ?? (() => new WindowsComputerStatsSource());
        _notices = notices;
        _permissions = overWifi ? null : permissions;
        _termination = overWifi ? null : termination;
        _loopMediaService = loopMediaService;
        _audioMixer = audioMixer;
        _aiUsage = aiUsage;
        _pcContext = pcContext;
        _homelab = homelab;
    }

    public Task HandleAsync(IPanelConnection connection, CancellationToken cancellationToken) =>
        HandleAsync(connection.Stream, cancellationToken);

    private async Task HandleAsync(Stream stream, CancellationToken cancellationToken)
    {
        await using var connection = new JsonLineConnection(stream);
        var managementGeneration = 0L;
        var permissionGeneration = 0L;

        try
        {
            var hello = await CompleteHandshakeAsync(connection, cancellationToken);
            if (hello is null)
            {
                return;
            }

            var supportsArtwork = hello.SupportsFeature(ProtocolFeatures.MediaArtwork);
            var supportsVolume = hello.SupportsFeature(ProtocolFeatures.Volume);
            var supportsDesktop = !_overWifi && hello.SupportsFeature(ProtocolFeatures.Desktop);
            var supportsTouch = supportsDesktop &&
                hello.SupportsFeature(ProtocolFeatures.Touch) &&
                _touchInjectionService.IsAvailable;
            var supportsStreamDeck = hello.SupportsFeature(ProtocolFeatures.StreamDeck) &&
                _streamDeckService.IsAvailable;
            var supportsLoopMedia = hello.SupportsFeature(ProtocolFeatures.LoopMedia) &&
                _loopMediaService is not null;
            var supportsAudioMixer = hello.SupportsFeature(ProtocolFeatures.AudioMixer) &&
                _audioMixer is not null;
            var supportsAiUsage = hello.SupportsFeature(ProtocolFeatures.AiUsage) &&
                _aiUsage is not null;
            var supportsPcContext = hello.SupportsFeature(ProtocolFeatures.PcContext) &&
                _pcContext is not null;
            var supportsHomelab = hello.SupportsFeature(ProtocolFeatures.Homelab) &&
                _homelab is not null;
            var negotiatedFeatures = new List<string>();
            var supportsDesktopMode = supportsDesktop &&
                hello.SupportsFeature(ProtocolFeatures.DesktopMode);
            var desktopRequest = supportsDesktopMode
                ? CreateDesktopRequest(hello)
                : new DesktopRequest();
            if (supportsDesktopMode) negotiatedFeatures.Add(ProtocolFeatures.DesktopMode);
            var supportsForegroundPresents = hello.SupportsFeature(ProtocolFeatures.ForegroundPresents);
            if (supportsForegroundPresents) negotiatedFeatures.Add(ProtocolFeatures.ForegroundPresents);
            var supportsComputerStats = hello.SupportsFeature(ProtocolFeatures.ComputerStats);
            var supportsProcesses = hello.SupportsFeature(ProtocolFeatures.Processes);
            var supportsFullProcessList = supportsProcesses && hello.SupportsFeature(ProtocolFeatures.ProcessesFull);
            var supportsNotices = _notices is not null && hello.SupportsFeature("local_notices");
            if (supportsNotices) negotiatedFeatures.Add("local_notices");
            if (_permissions is not null && hello.SupportsFeature("claude_permissions"))
            {
                negotiatedFeatures.Add("claude_permissions");
                permissionGeneration = _permissions.Connect();
            }
            var computer = supportsComputerStats || supportsProcesses
                ? new ComputerStatsSession(supportsComputerStats, supportsProcesses, _computerStatsSource(), supportsFullProcessList) : null;
            if (supportsComputerStats) negotiatedFeatures.Add(ProtocolFeatures.ComputerStats);
            if (supportsProcesses) negotiatedFeatures.Add(ProtocolFeatures.Processes);
            if (supportsFullProcessList) negotiatedFeatures.Add(ProtocolFeatures.ProcessesFull);
            if (supportsArtwork) negotiatedFeatures.Add(ProtocolFeatures.MediaArtwork);
            if (supportsVolume) negotiatedFeatures.Add(ProtocolFeatures.Volume);
            if (supportsDesktop) negotiatedFeatures.Add(ProtocolFeatures.Desktop);
            if (supportsTouch) negotiatedFeatures.Add(ProtocolFeatures.Touch);
            if (supportsStreamDeck) negotiatedFeatures.Add(ProtocolFeatures.StreamDeck);
            if (supportsLoopMedia) negotiatedFeatures.Add(ProtocolFeatures.LoopMedia);
            if (supportsAudioMixer) negotiatedFeatures.Add(ProtocolFeatures.AudioMixer);
            if (supportsAiUsage) negotiatedFeatures.Add(ProtocolFeatures.AiUsage);
            if (supportsPcContext) negotiatedFeatures.Add(ProtocolFeatures.PcContext);
            if (supportsHomelab) negotiatedFeatures.Add(ProtocolFeatures.Homelab);
            managementGeneration = _runtimeState?.ControlConnected(
                hello.ProtocolVersion,
                negotiatedFeatures,
                _overWifi ? PanelOS.Windows.Management.TabletTransports.Wifi : null) ?? 0;
            // The cable took the panel while this Wi-Fi session was still negotiating.
            if (_overWifi && _runtimeState is not null && managementGeneration == 0) return;
            _logger.LogDebug(
                "Touch negotiated={Negotiated} clientDesktop={ClientDesktop} clientTouch={ClientTouch} nativeAvailable={NativeAvailable}",
                supportsTouch,
                supportsDesktop,
                hello.SupportsFeature(ProtocolFeatures.Touch),
                _touchInjectionService.IsAvailable);
            var mediaUpdates = Channel.CreateBounded<MediaStateChangedEventArgs>(
                new BoundedChannelOptions(1)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                    SingleWriter = false,
                });
            var volumeUpdates = Channel.CreateBounded<VolumeStateMessage>(
                new BoundedChannelOptions(1)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                    SingleWriter = false,
                });
            var desktopUpdates = Channel.CreateBounded<DesktopStateMessage>(
                new BoundedChannelOptions(1)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                    SingleWriter = false,
                });
            var desktopCommands = Channel.CreateBounded<DesktopCommand>(
                new BoundedChannelOptions(DesktopCommandQueueCapacity)
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    SingleReader = true,
                    SingleWriter = false,
                });

            // Only the newest layout matters: an older one describes buttons
            // the tablet must not be drawing any more.
            var streamDeckLayouts = Channel.CreateBounded<StreamDeckLayoutMessage>(
                new BoundedChannelOptions(1)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                    SingleWriter = false,
                });

            void OnStreamDeckSnapshotChanged(
                object? sender,
                StreamDeckSnapshotChangedEventArgs eventArgs)
            {
                var snapshot = eventArgs.Snapshot;
                Volatile.Write(ref _streamDeckSnapshot, snapshot);
                streamDeckLayouts.Writer.TryWrite(
                    StreamDeckProtocolMapper.CreateLayout(
                        snapshot.Revision,
                        snapshot.Layout));
            }

            var loopMediaStates = Channel.CreateBounded<byte>(
                new BoundedChannelOptions(1)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                    SingleWriter = false,
                });
            void OnLoopMediaChanged(object? sender, EventArgs args) =>
                loopMediaStates.Writer.TryWrite(0);

            var audioMixerStates = Channel.CreateBounded<byte>(
                new BoundedChannelOptions(1)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                    SingleWriter = false,
                });
            // Commands run apart from the receive loop: a slow Windows audio service
            // must not delay pings, media keys or touch.
            var audioMixerCommands = Channel.CreateBounded<Func<Task>>(
                new BoundedChannelOptions(AudioMixerCommandCapacity)
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    SingleReader = true,
                    SingleWriter = true,
                });
            void OnAudioMixerChanged(object? sender, EventArgs args) =>
                audioMixerStates.Writer.TryWrite(0);

            void OnMediaStateChanged(object? sender, MediaStateChangedEventArgs eventArgs) =>
                mediaUpdates.Writer.TryWrite(eventArgs);

            void OnVolumeStateChanged(object? sender, VolumeStateChangedEventArgs eventArgs) =>
                volumeUpdates.Writer.TryWrite(eventArgs.State);

            void OnDesktopStateChanged(object? sender, DesktopStateChangedEventArgs eventArgs) =>
                desktopUpdates.Writer.TryWrite(
                    CreateDesktopStateMessage(eventArgs.State, supportsTouch, supportsDesktopMode));

            _mediaService.StateChanged += OnMediaStateChanged;
            if (supportsVolume)
            {
                _volumeService.StateChanged += OnVolumeStateChanged;
            }

            if (supportsDesktop)
            {
                _desktopService.StateChanged += OnDesktopStateChanged;
            }

            if (supportsStreamDeck)
            {
                _streamDeckService.SnapshotChanged += OnStreamDeckSnapshotChanged;
            }

            using var sessionCancellation =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task? receiveTask = null;
            Task? telemetryTask = null;
            Task? mediaTask = null;
            Task? volumeTask = null;
            Task? desktopSenderTask = null;
            Task? desktopOperationTask = null;
            Task? streamDeckSenderTask = null;
            Task? loopMediaSenderTask = null;
            Task? audioMixerSenderTask = null;
            Task? aiUsageSenderTask = null;
            Task? pcContextSenderTask = null;
            Task? homelabSenderTask = null;
            Task? audioMixerCommandTask = null;
            var audioMixerLease = supportsAudioMixer ? new object() : null;

            try
            {
                var initialArtwork = _mediaService.CurrentArtwork;
                if (audioMixerLease is not null)
                {
                    _audioMixer!.StateChanged += OnAudioMixerChanged;
                    audioMixerStates.Writer.TryWrite(0);
                }
                if (supportsLoopMedia)
                {
                    _loopMediaService!.StateChanged += OnLoopMediaChanged;
                    loopMediaStates.Writer.TryWrite(0);
                    loopMediaSenderTask = SendLoopMediaStatesAsync(
                        connection, loopMediaStates.Reader, sessionCancellation.Token);
                }
                await connection.WriteAsync(_mediaService.CurrentState, cancellationToken);
                if (supportsArtwork)
                {
                    await connection.WriteAsync(initialArtwork, cancellationToken);
                }

                var initialVolume = _volumeService.CurrentState;
                if (supportsVolume)
                {
                    await connection.WriteAsync(initialVolume, cancellationToken);
                }

                if (supportsDesktop)
                {
                    desktopUpdates.Writer.TryWrite(
                        CreateDesktopStateMessage(
                            _desktopService.Snapshot,
                            supportsTouch,
                            supportsDesktopMode));
                }

                if (supportsStreamDeck)
                {
                    // The tablet never asks for the first layout: a reconnect
                    // must not depend on state it kept from a previous session.
                    var snapshot = _streamDeckService.Snapshot;
                    Volatile.Write(ref _streamDeckSnapshot, snapshot);
                    await connection.WriteAsync(
                        StreamDeckProtocolMapper.CreateLayout(
                            snapshot.Revision,
                            snapshot.Layout),
                        cancellationToken);
                    _logger.LogInformation(
                        "StreamDeck layout revision={Revision} profile={Profile} pages={Pages}",
                        snapshot.Revision,
                        snapshot.ProfileName,
                        snapshot.PageCount);
                }

                receiveTask = ReceiveMessagesAsync(
                    connection,
                    computer,
                    permissionGeneration,
                    supportsDesktop,
                    supportsVolume,
                    supportsTouch,
                    supportsStreamDeck,
                    supportsLoopMedia,
                    audioMixerLease is null ? null : new(audioMixerLease, audioMixerCommands.Writer),
                    desktopCommands.Writer,
                    sessionCancellation.Token);
                telemetryTask = SendTelemetryAsync(
                    connection,
                    computer,
                    supportsNotices,
                    permissionGeneration != 0,
                    supportsForegroundPresents,
                    sessionCancellation.Token);
                mediaTask = SendMediaUpdatesAsync(
                    connection,
                    mediaUpdates.Reader,
                    supportsArtwork,
                    initialArtwork,
                    sessionCancellation.Token);
                if (supportsVolume)
                {
                    volumeTask = SendVolumeUpdatesAsync(
                        connection,
                        volumeUpdates.Reader,
                        initialVolume,
                        sessionCancellation.Token);
                }

                if (supportsDesktop)
                {
                    desktopSenderTask = SendDesktopUpdatesAsync(
                        connection,
                        desktopUpdates.Reader,
                        sessionCancellation.Token);
                    desktopOperationTask = ProcessDesktopCommandsAsync(
                        desktopCommands.Reader,
                        desktopUpdates.Writer,
                        supportsTouch,
                        supportsDesktopMode,
                        desktopRequest,
                        sessionCancellation.Token);
                }

                if (audioMixerLease is not null)
                {
                    audioMixerSenderTask = SendAudioMixerStatesAsync(
                        connection,
                        audioMixerLease,
                        audioMixerStates.Reader,
                        sessionCancellation.Token);
                    audioMixerCommandTask = RunAudioMixerCommandsAsync(
                        audioMixerCommands.Reader,
                        sessionCancellation.Token);
                }

                if (supportsAiUsage)
                {
                    aiUsageSenderTask = SendChangesAsync(connection, _aiUsage!.Read, AiUsageInterval, sessionCancellation.Token);
                }

                if (supportsPcContext)
                {
                    pcContextSenderTask = SendChangesAsync(connection, _pcContext!.Read, PcContextInterval, sessionCancellation.Token);
                }

                if (supportsHomelab)
                {
                    homelabSenderTask = SendChangesAsync(connection, _homelab!.Read, HomelabInterval, sessionCancellation.Token);
                }

                if (supportsStreamDeck)
                {
                    streamDeckSenderTask = SendStreamDeckLayoutsAsync(
                        connection,
                        streamDeckLayouts.Reader,
                        sessionCancellation.Token);
                }

                await Task.WhenAny(
                    new[]
                    {
                        receiveTask,
                        telemetryTask,
                        mediaTask,
                        volumeTask,
                        desktopSenderTask,
                        desktopOperationTask,
                        streamDeckSenderTask,
                        loopMediaSenderTask,
                        audioMixerSenderTask,
                        audioMixerCommandTask,
                        aiUsageSenderTask,
                        pcContextSenderTask,
                        homelabSenderTask,
                    }
                        .OfType<Task>());
            }
            finally
            {
                sessionCancellation.Cancel();
                if (permissionGeneration != 0) _permissions!.Disconnect(permissionGeneration);
                if (supportsTouch)
                {
                    _touchInjectionService.CancelActiveContact(
                        "control connection teardown");
                }
                // Before waiting for anything else: a held "talk" button must not
                // keep the microphone open once the tablet is gone.
                if (audioMixerLease is not null)
                {
                    await _audioMixer!.DetachAsync(audioMixerLease);
                }
                desktopCommands.Writer.TryComplete();
                await ObserveSessionTasksAsync(
                    cancellationToken,
                    receiveTask);
                await ObserveDesktopOperationAsync(
                    cancellationToken,
                    desktopOperationTask);

                _mediaService.StateChanged -= OnMediaStateChanged;
                if (supportsVolume)
                {
                    _volumeService.StateChanged -= OnVolumeStateChanged;
                }

                if (supportsDesktop)
                {
                    _desktopService.StateChanged -= OnDesktopStateChanged;
                }

                if (supportsStreamDeck)
                {
                    _streamDeckService.SnapshotChanged -= OnStreamDeckSnapshotChanged;
                }

                mediaUpdates.Writer.TryComplete();
                volumeUpdates.Writer.TryComplete();
                desktopUpdates.Writer.TryComplete();
                streamDeckLayouts.Writer.TryComplete();
                if (supportsLoopMedia)
                    _loopMediaService!.StateChanged -= OnLoopMediaChanged;
                loopMediaStates.Writer.TryComplete();
                if (supportsAudioMixer)
                    _audioMixer!.StateChanged -= OnAudioMixerChanged;
                audioMixerStates.Writer.TryComplete();
                await ObserveSessionTasksAsync(
                    cancellationToken,
                    telemetryTask,
                    mediaTask,
                    volumeTask,
                    desktopSenderTask,
                    streamDeckSenderTask,
                    loopMediaSenderTask,
                    audioMixerSenderTask,
                    audioMixerCommandTask,
                    aiUsageSenderTask,
                    pcContextSenderTask,
                    homelabSenderTask);

                _logger.LogInformation(
                    "PanelHome control session disconnected; session={Session}",
                    managementGeneration);
            }
        }
        finally
        {
            if (permissionGeneration != 0) _permissions!.Disconnect(permissionGeneration);
            if (managementGeneration != 0)
            {
                _runtimeState?.ControlDisconnected(managementGeneration);
            }
            _videoSessionLifetime?.NotifyControlDisconnected();
            // A Wi-Fi session never has touch; its end must not switch off the touch of the cable session that replaced it.
            if (!_overWifi) _touchInjectionService.DeactivateDesktop("control disconnect");
            if (!_overWifi && _desktopService.State != DesktopServiceState.Stopped)
            {
                _logger.LogInformation("Desktop client disconnected");
                await DesktopShutdown.StopAsync(
                    _desktopService,
                    _compatibilityLog,
                    "Client disconnected");
            }
        }
    }

    private async Task<HelloMessage?> CompleteHandshakeAsync(
        JsonLineConnection connection,
        CancellationToken cancellationToken)
    {
        using var handshakeCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        handshakeCancellation.CancelAfter(HandshakeTimeout);

        string? line;
        try
        {
            line = await connection.ReadLineAsync(handshakeCancellation.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Panel Protocol handshake timed out");
            return null;
        }

        if (line is null)
        {
            return null;
        }

        HelloMessage hello;
        try
        {
            var envelope = PanelJson.Deserialize<MessageEnvelope>(line);
            if (envelope.Type != MessageTypes.Hello)
            {
                await SendErrorAsync(connection, ErrorCodes.InvalidHandshake, cancellationToken);
                return null;
            }

            hello = PanelJson.Deserialize<HelloMessage>(line);
        }
        catch (JsonException)
        {
            await SendErrorAsync(connection, ErrorCodes.InvalidHandshake, cancellationToken);
            return null;
        }

        var validation = HandshakeValidator.Validate(hello);
        if (!validation.IsAccepted)
        {
            await SendErrorAsync(
                connection,
                validation.ErrorCode ?? ErrorCodes.InvalidHandshake,
                cancellationToken);
            return null;
        }

        var features = new List<string>
        {
            ProtocolFeatures.ComputerStats,
            ProtocolFeatures.Processes,
            ProtocolFeatures.Volume,
        };
        if (!_overWifi) features.Insert(2, ProtocolFeatures.Desktop);
        if (_touchInjectionService.IsAvailable)
        {
            features.Add(ProtocolFeatures.Touch);
        }

        if (_notices is not null) features.Add("local_notices");
        if (_permissions is not null) features.Add("claude_permissions");

        if (_streamDeckService.IsAvailable)
        {
            features.Add(ProtocolFeatures.StreamDeck);
        }

        if (hello.SupportsFeature(ProtocolFeatures.ForegroundPresents)) features.Add(ProtocolFeatures.ForegroundPresents);
        if (hello.SupportsFeature(ProtocolFeatures.ProcessesFull)) features.Add(ProtocolFeatures.ProcessesFull);
        if (!_overWifi && hello.SupportsFeature(ProtocolFeatures.DesktopMode)) features.Add(ProtocolFeatures.DesktopMode);

        if (_loopMediaService is not null && hello.SupportsFeature(ProtocolFeatures.LoopMedia))
            features.Add(ProtocolFeatures.LoopMedia);
        if (_audioMixer is not null && hello.SupportsFeature(ProtocolFeatures.AudioMixer))
            features.Add(ProtocolFeatures.AudioMixer);
        if (_aiUsage is not null && hello.SupportsFeature(ProtocolFeatures.AiUsage))
            features.Add(ProtocolFeatures.AiUsage);
        if (_pcContext is not null && hello.SupportsFeature(ProtocolFeatures.PcContext))
            features.Add(ProtocolFeatures.PcContext);
        if (_homelab is not null && hello.SupportsFeature(ProtocolFeatures.Homelab))
            features.Add(ProtocolFeatures.Homelab);

        await connection.WriteAsync(
            new HelloAckMessage
            {
                HostName = Environment.MachineName,
                Features = features.ToArray(),
                BuildIdentity = PanelBuildIdentity.Identity,
                BuildNumber = PanelBuildIdentity.Number,
            },
            cancellationToken);
        if (hello.BuildNumber is not null && PanelBuildIdentity.Number > hello.BuildNumber)
        {
            _logger.LogWarning(
                "Host build {HostIdentity} ({HostBuild}) is newer than client {ClientIdentity} ({ClientBuild}); protocol {Protocol} remains compatible",
                PanelBuildIdentity.Identity,
                PanelBuildIdentity.Number,
                hello.BuildIdentity,
                hello.BuildNumber,
                hello.ProtocolVersion);
        }
        _logger.LogInformation(
            "PanelHome connected with protocol {Protocol}",
            hello.ProtocolVersion);
        return hello;
    }

    private async Task ReceiveMessagesAsync(
        JsonLineConnection connection,
        ComputerStatsSession? computer,
        long permissionGeneration,
        bool supportsDesktop,
        bool supportsVolume,
        bool supportsTouch,
        bool supportsStreamDeck,
        bool supportsLoopMedia,
        AudioMixerCommands? audioMixer,
        ChannelWriter<DesktopCommand> desktopCommands,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await connection.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                return;
            }

            MessageEnvelope envelope;
            try
            {
                envelope = PanelJson.Deserialize<MessageEnvelope>(line);
            }
            catch (JsonException)
            {
                await SendErrorAsync(connection, ErrorCodes.InvalidMessage, cancellationToken);
                continue;
            }

            switch (envelope.Type)
            {
                case MessageTypes.Command:
                    await HandleCommandAsync(
                        connection,
                        computer,
                        permissionGeneration,
                        line,
                        supportsDesktop,
                        supportsVolume,
                        supportsTouch,
                        supportsStreamDeck,
                        supportsLoopMedia,
                        audioMixer,
                        desktopCommands,
                        cancellationToken);
                    break;
                case MessageTypes.Ping:
                    await connection.WriteAsync(new PongMessage(), cancellationToken);
                    break;
                case MessageTypes.Pong:
                    break;
                default:
                    await SendErrorAsync(connection, ErrorCodes.InvalidMessage, cancellationToken);
                    break;
            }
        }
    }

    private async Task HandleCommandAsync(
        JsonLineConnection connection,
        ComputerStatsSession? computer,
        long permissionGeneration,
        string line,
        bool supportsDesktop,
        bool supportsVolume,
        bool supportsTouch,
        bool supportsStreamDeck,
        bool supportsLoopMedia,
        AudioMixerCommands? audioMixer,
        ChannelWriter<DesktopCommand> desktopCommands,
        CancellationToken cancellationToken)
    {
        CommandMessage command;
        try
        {
            command = PanelJson.Deserialize<CommandMessage>(line);
        }
        catch (JsonException)
        {
            await SendErrorAsync(connection, ErrorCodes.InvalidMessage, cancellationToken);
            return;
        }

        if (command.Command is null)
        {
            await SendErrorAsync(connection, ErrorCodes.InvalidMessage, cancellationToken);
            return;
        }

        if (command.Command == "processes.terminate")
        {
            if (computer?.Processes != true || _termination is null)
                await SendErrorAsync(connection, ErrorCodes.UnknownCommand, cancellationToken);
            else
                await connection.WriteAsync(_termination.Terminate(command.RequestId, command.Pid, command.StartTimeUtcTicks,
                    computer.Offered(command.Pid, command.StartTimeUtcTicks),
                    computer.ListedProtected(command.Pid, command.StartTimeUtcTicks)), cancellationToken);
            return;
        }

        if (command.Command is "claude.shown" or "claude.respond")
        {
            if (permissionGeneration == 0)
                await SendErrorAsync(connection, ErrorCodes.UnknownCommand, cancellationToken);
            else
            {
                var valid = command.RequestId is { Length: 32 } id && (command.Command == "claude.shown"
                    ? _permissions!.Shown(id, permissionGeneration)
                    : _permissions!.Respond(id, command.Decision ?? "", permissionGeneration));
                if (!valid) await SendErrorAsync(connection, ErrorCodes.InvalidMessage, cancellationToken);
            }
            return;
        }

        if (command.Command == "processes.options")
        {
            if (computer?.Processes != true)
                await SendErrorAsync(connection, ErrorCodes.UnknownCommand, cancellationToken);
            else if (!computer.SetOptions(command.Sort, command.Grouped))
                await SendErrorAsync(connection, ErrorCodes.InvalidMessage, cancellationToken);
            return;
        }

        if (!string.Equals(
                command.Command,
                CommandNames.TouchMove,
                StringComparison.Ordinal))
        {
            _logger.LogDebug("Command {Command} received", command.Command);
        }
        if (CommandNames.TryParse(command.Command, out var mediaCommand))
        {
            var succeeded = await _mediaService.ExecuteCommandAsync(
                mediaCommand,
                cancellationToken);
            _logger.LogInformation(
                "Media command {Command} completed with available={Available}",
                GetMediaCommandLabel(mediaCommand),
                succeeded);

            await connection.WriteAsync(_mediaService.CurrentState, cancellationToken);
            return;
        }

        if (supportsVolume &&
            CommandNames.TryParseVolume(command.Command, out var volumeCommand))
        {
            bool succeeded;
            if (volumeCommand == VolumeCommand.Set)
            {
                if (command.Value is not int volumePercent)
                {
                    await SendErrorAsync(
                        connection,
                        ErrorCodes.InvalidMessage,
                        cancellationToken);
                    return;
                }

                succeeded = await _volumeService.SetVolumeAsync(
                    volumePercent,
                    cancellationToken);
            }
            else
            {
                succeeded = await _volumeService.ToggleMuteAsync(cancellationToken);
            }

            _logger.LogInformation(
                "Volume command {Command} completed with available={Available}",
                GetVolumeCommandLabel(volumeCommand),
                succeeded);
            return;
        }

        if (supportsDesktop &&
            CommandNames.TryParseDesktop(command.Command, out var desktopCommand))
        {
            if (!desktopCommands.TryWrite(desktopCommand))
            {
                await SendErrorAsync(
                    connection,
                    ErrorCodes.InvalidMessage,
                    cancellationToken);
            }

            return;
        }

        if (string.Equals(
                command.Command,
                CommandNames.StreamDeckInvoke,
                StringComparison.Ordinal))
        {
            if (!supportsStreamDeck)
            {
                await SendErrorAsync(
                    connection,
                    ErrorCodes.UnknownCommand,
                    cancellationToken);
                return;
            }

            await HandleStreamDeckInvokeAsync(connection, command, cancellationToken);
            return;
        }

        if (string.Equals(
                command.Command,
                CommandNames.StreamDeckIconsRequest,
                StringComparison.Ordinal))
        {
            if (!supportsStreamDeck)
            {
                await SendErrorAsync(
                    connection,
                    ErrorCodes.UnknownCommand,
                    cancellationToken);
                return;
            }

            await HandleStreamDeckIconRequestAsync(
                connection,
                command,
                cancellationToken);
            return;
        }

        if (command.Command == CommandNames.LoopMediaRequest)
        {
            if (!supportsLoopMedia)
            {
                await SendErrorAsync(connection, ErrorCodes.UnknownCommand, cancellationToken);
                return;
            }
            // The receive loop awaits each write: at most one chunk is pending.
            var chunk = await _loopMediaService!.ReadChunkAsync(
                command.MediaId, command.Offset ?? -1, cancellationToken);
            await connection.WriteAsync(chunk, cancellationToken);
            return;
        }

        if (command.Command.StartsWith(CommandNames.AudioMixerPrefix, StringComparison.Ordinal))
        {
            var error = audioMixer is null
                ? ErrorCodes.UnknownCommand
                : QueueAudioMixerCommand(audioMixer, command);
            if (error is not null) await SendErrorAsync(connection, error, cancellationToken);
            return;
        }

        if (CommandNames.TryParseTouch(command.Command, out var touchCommand))
        {
            if (!supportsTouch)
            {
                _logger.LogWarning(
                    "Touch rejected with errorCode {ErrorCode}; command={Command}",
                    "touch_not_negotiated",
                    command.Command);
                await SendErrorAsync(
                    connection,
                    ErrorCodes.UnknownCommand,
                    cancellationToken);
                return;
            }
            if (!TryCreateTouchCommand(
                    command,
                    touchCommand,
                    out var normalizedTouch,
                    out var rejection))
            {
                _logger.LogWarning(
                    "Touch rejected with errorCode {ErrorCode}",
                    rejection);
                await SendErrorAsync(
                    connection,
                    ErrorCodes.InvalidMessage,
                    cancellationToken);
                return;
            }

            if (ShouldLogTouchReceive(normalizedTouch.Action))
            {
                var coordinates = normalizedTouch.X is double x &&
                    normalizedTouch.Y is double y
                    ? " norm=" + FormattableString.Invariant($"({x:F3},{y:F3})")
                    : string.Empty;
                _logger.LogDebug(
                    "Touch {Action} received for pointer={Pointer} generation={Generation} currentGeneration={CurrentGeneration} coordinates={Coordinates}",
                    normalizedTouch.Action,
                    normalizedTouch.PointerId,
                    normalizedTouch.Generation,
                    _touchInjectionService.ActiveGeneration,
                    coordinates);
            }
            var result = _touchInjectionService.Process(normalizedTouch);
            if (!result.Accepted)
            {
                _logger.LogWarning(
                    "Touch rejected with errorCode {ErrorCode}; eventGeneration={EventGeneration} currentGeneration={CurrentGeneration}",
                    result.ErrorCode ?? "unknown",
                    normalizedTouch.Generation,
                    _touchInjectionService.ActiveGeneration);
            }
            return;
        }

        await SendErrorAsync(connection, ErrorCodes.UnknownCommand, cancellationToken);
    }

    /// <summary>
    /// Runs a button the tablet pressed.
    /// </summary>
    /// <remarks>
    /// The only thing that arrives is an id plus the revision it was drawn
    /// from. A revision that no longer matches runs nothing and answers with
    /// the current layout, because the tablet is showing buttons that may have
    /// been re-pointed since.
    /// </remarks>
    private async Task HandleStreamDeckInvokeAsync(
        JsonLineConnection connection,
        CommandMessage command,
        CancellationToken cancellationToken)
    {
        var buttonId = command.ButtonId?.Trim();
        if (string.IsNullOrEmpty(buttonId) ||
            buttonId.Length > StreamDeckProtocolLimits.MaximumButtonIdLength ||
            command.Revision?.Length > StreamDeckProtocolLimits.MaximumRevisionLength)
        {
            await connection.WriteAsync(
                StreamDeckProtocolMapper.CreateFailure(
                    buttonId ?? string.Empty,
                    StreamDeckProtocolErrorCodes.InvalidRequest),
                cancellationToken);
            return;
        }

        var snapshot = Volatile.Read(ref _streamDeckSnapshot);
        if (!string.Equals(command.Revision, snapshot.Revision, StringComparison.Ordinal))
        {
            _logger.LogWarning(
                "StreamDeck command failed with errorCode {ErrorCode}",
                StreamDeckProtocolErrorCodes.StaleLayout);
            await connection.WriteAsync(
                StreamDeckProtocolMapper.CreateFailure(
                    buttonId,
                    StreamDeckProtocolErrorCodes.StaleLayout),
                cancellationToken);

            // Answer the staleness immediately instead of waiting for the next
            // configuration change, which may never come.
            await connection.WriteAsync(
                StreamDeckProtocolMapper.CreateLayout(
                    snapshot.Revision,
                    snapshot.Layout),
                cancellationToken);
            return;
        }

        var result = await _streamDeckService.InvokeAsync(
            snapshot,
            buttonId,
            cancellationToken,
            _streamDeckSessionKey);
        await connection.WriteAsync(
            StreamDeckProtocolMapper.CreateResult(buttonId, result),
            cancellationToken);
    }

    /// <summary>
    /// Answers with the PNG bytes of icons the tablet does not have yet.
    /// </summary>
    /// <remarks>
    /// An id is a key into the PC icon cache and nothing else: the cache
    /// validates its shape before it is ever combined into a path, so
    /// <c>..\..</c>, an absolute path or a separator resolves to nothing. Only
    /// ids the published layout actually refers to are served, and an oversized
    /// or missing file answers "unavailable" rather than failing the session.
    /// </remarks>
    private async Task HandleStreamDeckIconRequestAsync(
        JsonLineConnection connection,
        CommandMessage command,
        CancellationToken cancellationToken)
    {
        var requested = command.IconIds ?? [];
        var snapshot = Volatile.Read(ref _streamDeckSnapshot);
        var published = snapshot.PublishedIconIds;
        var served = 0;

        foreach (var iconId in requested.Distinct(StringComparer.Ordinal))
        {
            if (served >= StreamDeckProtocolLimits.MaximumIconRequestCount)
            {
                break;
            }

            served++;
            if (!StreamDeckIconCache.IsValidIconId(iconId) ||
                !published.Contains(iconId, StringComparer.Ordinal))
            {
                await connection.WriteAsync(
                    new StreamDeckIconMessage { IconId = iconId ?? string.Empty },
                    cancellationToken);
                continue;
            }

            var bytes = await _streamDeckService.TryReadIconAsync(
                iconId,
                cancellationToken);
            await connection.WriteAsync(
                bytes is null
                    ? new StreamDeckIconMessage { IconId = iconId }
                    : new StreamDeckIconMessage
                    {
                        IconId = iconId,
                        Available = true,
                        Mime = StreamDeckProtocolMapper.IconMimeType,
                        Data = Convert.ToBase64String(bytes),
                    },
                cancellationToken);
        }

        _logger.LogInformation("StreamDeck icons requested={Count}", served);
    }

    private async Task SendLoopMediaStatesAsync(
        JsonLineConnection connection,
        ChannelReader<byte> states,
        CancellationToken cancellationToken)
    {
        await foreach (var signal in states.ReadAllAsync(cancellationToken))
            await connection.WriteAsync(_loopMediaService!.GetState(), cancellationToken);
    }

    private async Task SendAudioMixerStatesAsync(
        JsonLineConnection connection,
        object lease,
        ChannelReader<byte> states,
        CancellationToken cancellationToken)
    {
        // Here and not in the handshake path: a slow Windows audio service
        // delays only the mixer, never the rest of the session.
        await _audioMixer!.AttachAsync(lease, cancellationToken);
        await foreach (var signal in states.ReadAllAsync(cancellationToken))
            await connection.WriteAsync(AudioMixerStateForClient(_audioMixer.GetState()), cancellationToken);
    }

    /// <summary>The microphone is cable only, so over Wi-Fi the tablet does not even see it.</summary>
    private AudioMixerStateMessage AudioMixerStateForClient(AudioMixerStateMessage state) =>
        _overWifi ? state with { Microphone = null, Inputs = [] } : state;

    private bool AllowsAudioMixerCommand(CommandMessage command) => !_overWifi || command.Command switch
    {
        CommandNames.AudioMixerMicMute or CommandNames.AudioMixerTalkMode or CommandNames.AudioMixerTalk => false,
        CommandNames.AudioMixerSetDefault =>
            _audioMixer!.GetState().Outputs.Any(output => output.Id == command.TargetId),
        _ => true,
    };

    private static async Task RunAudioMixerCommandsAsync(
        ChannelReader<Func<Task>> commands,
        CancellationToken cancellationToken)
    {
        await foreach (var command in commands.ReadAllAsync(cancellationToken))
            await command().WaitAsync(cancellationToken);
    }

    /// <summary>Reads only while a tablet that shows the page is connected, and sends only what changed.</summary>
    private static async Task SendChangesAsync<T>(JsonLineConnection connection, Func<T> read, TimeSpan interval,
        CancellationToken cancellationToken) where T : class
    {
        string? sent = null;
        using var timer = new PeriodicTimer(interval);
        do
        {
            var state = await Task.Run(read, cancellationToken);
            var current = PanelJson.Serialize(state);
            if (current == sent) continue;
            await connection.WriteAsync(state, cancellationToken);
            sent = current;
        }
        while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    /// <summary>Returns the protocol error to answer with, or null when the command was well formed.</summary>
    private string? QueueAudioMixerCommand(AudioMixerCommands session, CommandMessage command)
    {
        var mixer = _audioMixer!;
        if (!AllowsAudioMixerCommand(command)) return ErrorCodes.UnknownCommand;
        var lease = session.Lease;
        // Closing the microphone never waits behind a stuck or full queue.
        if (command is { Command: CommandNames.AudioMixerMicMute, Enabled: true })
            mixer.MuteNow(lease);
        else if (command is { Command: CommandNames.AudioMixerTalkMode, Enabled: false })
            mixer.LeaveTalkMode(lease);
        else if (command is { Command: CommandNames.AudioMixerTalk, Enabled: false })
            mixer.StopTalking(lease);
        var request = mixer.NoteRequest();
        var target = AudioMixerProtocolLimits.IsValidId(command.TargetId) ? command.TargetId : null;
        Func<Task>? operation = command switch
        {
            { Command: CommandNames.AudioMixerSessionVolume, Value: int volume and >= 0 and <= 100 } when target is not null =>
                () => mixer.SetAppVolumeAsync(lease, target, volume),
            { Command: CommandNames.AudioMixerSessionMute, Enabled: bool muted } when target is not null =>
                () => mixer.SetAppMuteAsync(lease, target, muted),
            { Command: CommandNames.AudioMixerSetDefault } when target is not null =>
                () => mixer.SetDefaultDeviceAsync(lease, target),
            { Command: CommandNames.AudioMixerMicMute, Enabled: true } => () => mixer.SettleMuteAsync(lease),
            { Command: CommandNames.AudioMixerMicMute, Enabled: false } =>
                () => mixer.SetMicrophoneMuteAsync(lease, false, request),
            { Command: CommandNames.AudioMixerTalkMode, Enabled: true } =>
                () => mixer.SetTalkModeAsync(lease, true, request),
            { Command: CommandNames.AudioMixerTalk, Enabled: true } =>
                () => mixer.SetTalkingAsync(lease, true, request),
            { Command: CommandNames.AudioMixerTalk or CommandNames.AudioMixerTalkMode, Enabled: false } =>
                () => mixer.SettleTalkAsync(lease),
            _ => null,
        };
        if (operation is null)
        {
            return command.Command is CommandNames.AudioMixerSessionVolume or CommandNames.AudioMixerSessionMute
                or CommandNames.AudioMixerSetDefault or CommandNames.AudioMixerMicMute
                or CommandNames.AudioMixerTalkMode or CommandNames.AudioMixerTalk
                ? ErrorCodes.InvalidMessage
                : ErrorCodes.UnknownCommand;
        }
        // A full queue means that Windows stopped answering. Losing a command is
        // safe then: closing already happened above, and a held microphone has its own deadline.
        if (!session.Queue.TryWrite(operation))
            _logger.LogWarning("Audio mixer command dropped; Windows audio is not answering");
        return null;
    }

    private sealed record AudioMixerCommands(object Lease, ChannelWriter<Func<Task>> Queue);


    private static async Task SendStreamDeckLayoutsAsync(
        JsonLineConnection connection,
        ChannelReader<StreamDeckLayoutMessage> layouts,
        CancellationToken cancellationToken)
    {
        await foreach (var layout in layouts.ReadAllAsync(cancellationToken))
        {
            await connection.WriteAsync(layout, cancellationToken);
        }
    }

    private async Task ProcessDesktopCommandsAsync(
        ChannelReader<DesktopCommand> commands,
        ChannelWriter<DesktopStateMessage> desktopStates,
        bool supportsTouch,
        bool supportsDesktopMode,
        DesktopRequest startRequest,
        CancellationToken cancellationToken)
    {
        await foreach (var command in commands.ReadAllAsync(cancellationToken))
        {
            await HandleDesktopCommandAsync(
                command,
                desktopStates,
                supportsTouch,
                supportsDesktopMode,
                startRequest,
                cancellationToken);
        }
    }

    private async Task HandleDesktopCommandAsync(
        DesktopCommand command,
        ChannelWriter<DesktopStateMessage> desktopStates,
        bool supportsTouch,
        bool supportsDesktopMode,
        DesktopRequest startRequest,
        CancellationToken cancellationToken)
    {
        DesktopServiceSnapshot snapshot;
        bool succeeded;
        bool alreadyInRequestedState;
        _logger.LogInformation("Desktop {Command} requested", command);
        try
        {
            if (command == DesktopCommand.Start)
            {
                var result = await _desktopService.StartAsync(
                    startRequest,
                    cancellationToken);
                succeeded = result.Succeeded;
                alreadyInRequestedState = result.AlreadyRunning;
                snapshot = new DesktopServiceSnapshot(
                    result.State,
                    result.ErrorCode);
                // The result has no size; the service's snapshot has the confirmed one.
                var current = _desktopService.Snapshot;
                if (result.State == DesktopServiceState.Running && current.State == result.State)
                {
                    snapshot = current;
                }
                if (!succeeded)
                {
                    snapshot = new DesktopServiceSnapshot(
                        DesktopServiceState.Error,
                        result.ErrorCode ?? DesktopErrorCodes.StartFailed);
                }
            }
            else
            {
                var result = await _desktopService.StopAsync(cancellationToken);
                succeeded = result.Succeeded;
                alreadyInRequestedState = result.AlreadyStopped;
                snapshot = new DesktopServiceSnapshot(
                    result.State,
                    result.ErrorCode);
                if (!succeeded)
                {
                    snapshot = new DesktopServiceSnapshot(
                        DesktopServiceState.Error,
                        result.ErrorCode ?? DesktopErrorCodes.StopFailed);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Desktop {Command} failed with errorCode {ErrorCode}",
                command,
                DesktopErrorCodes.InternalError);
            desktopStates.TryWrite(CreateDesktopStateMessage(
                new DesktopServiceSnapshot(
                    DesktopServiceState.Error,
                    DesktopErrorCodes.InternalError),
                supportsTouch,
                supportsDesktopMode));
            return;
        }

        if (alreadyInRequestedState)
        {
            _logger.LogInformation(
                "Desktop already in requested driverState {DriverState}",
                snapshot.State);
        }

        if (!succeeded)
        {
            _logger.LogError(
                "Desktop transition failed with driverState {DriverState} and errorCode {ErrorCode}",
                snapshot.State,
                snapshot.ErrorCode ?? DesktopErrorCodes.InternalError);
        }
        else if (snapshot.State == DesktopServiceState.Running)
        {
            _logger.LogInformation(
                "Desktop transition completed with driverState {DriverState}",
                snapshot.State);
        }
        else if (snapshot.State == DesktopServiceState.Stopped)
        {
            _logger.LogInformation(
                "Desktop transition completed with driverState {DriverState}",
                snapshot.State);
        }

        desktopStates.TryWrite(CreateDesktopStateMessage(
            snapshot,
            supportsTouch,
            supportsDesktopMode));
    }

    /// <summary>A missing or absurd size is ignored: the desktop then opens in the default one.</summary>
    private static DesktopRequest CreateDesktopRequest(HelloMessage hello) =>
        hello is { DisplayWidth: >= 640 and <= 3840, DisplayHeight: >= 480 and <= 2160 } &&
            hello.DisplayWidth >= hello.DisplayHeight
            ? new DesktopRequest(hello.DisplayWidth, hello.DisplayHeight)
            : new DesktopRequest();

    private DesktopStateMessage CreateDesktopStateMessage(
        DesktopServiceSnapshot snapshot,
        bool supportsTouch,
        bool supportsDesktopMode)
    {
        if (supportsTouch)
        {
            _touchInjectionService.SetDesktopState(snapshot);
        }

        return DesktopProtocolMapper.CreateStateMessage(
            snapshot,
            supportsTouch ? _touchInjectionService.ActiveGeneration : null,
            supportsDesktopMode);
    }

    private bool ShouldLogTouchReceive(DesktopTouchAction action)
    {
        if (_touchReceiveDebugCount >= 20)
        {
            return false;
        }
        if (action == DesktopTouchAction.Move && _touchMoveDebugCount++ >= 3)
        {
            return false;
        }

        _touchReceiveDebugCount++;
        return true;
    }

    private static bool TryCreateTouchCommand(
        CommandMessage message,
        DesktopTouchCommand command,
        out NormalizedTouchCommand normalized,
        out string rejection)
    {
        normalized = default;
        rejection = string.Empty;
        if (message.PointerId is not int pointerId)
        {
            rejection = "malformed_message_missing_pointer";
            return false;
        }
        if (message.Generation is not long generation || generation <= 0)
        {
            rejection = "invalid_generation";
            return false;
        }

        var action = command switch
        {
            DesktopTouchCommand.Down => DesktopTouchAction.Down,
            DesktopTouchCommand.Move => DesktopTouchAction.Move,
            DesktopTouchCommand.Up => DesktopTouchAction.Up,
            DesktopTouchCommand.Cancel => DesktopTouchAction.Cancel,
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        };
        if (action != DesktopTouchAction.Cancel &&
            (message.X is not double x || !double.IsFinite(x) ||
                message.Y is not double y || !double.IsFinite(y)))
        {
            rejection = "invalid_coordinates";
            return false;
        }

        normalized = new NormalizedTouchCommand(
            action,
            pointerId,
            message.X,
            message.Y,
            generation);
        rejection = string.Empty;
        return true;
    }

    private async Task SendTelemetryAsync(
        JsonLineConnection connection,
        ComputerStatsSession? computer,
        bool supportsNotices,
        bool supportsPermissions,
        bool supportsForegroundPresents,
        CancellationToken cancellationToken)
    {
        using var fps = supportsForegroundPresents ? new EtwForegroundPresentsSource() : null;
        fps?.Start();
        while (!cancellationToken.IsCancellationRequested)
        {
            var started = Stopwatch.GetTimestamp();
            await connection.WriteAsync(
                _telemetryService.CurrentSnapshot with { Fps = fps?.Sample() },
                cancellationToken);
            var afterTelemetry = Stopwatch.GetTimestamp();
            if (computer is not null)
                foreach (var sample in computer.Sample())
                    await connection.WriteAsync(sample is ProcessesMessage processList
                        ? processList with { TerminateEnabled = _termination?.Enabled == true } : sample, cancellationToken);
            var afterComputer = Stopwatch.GetTimestamp();
            if (supportsNotices) await connection.WriteAsync(_notices!.Snapshot(), cancellationToken);
            if (supportsPermissions) await connection.WriteAsync(_permissions!.Snapshot(), cancellationToken);
            if (Stopwatch.GetElapsedTime(started) > SlowTelemetryTick)
                _logger.LogWarning(
                    "Slow telemetry tick; telemetryMs={Telemetry:0} computerMs={Computer:0} noticesMs={Notices:0}",
                    Stopwatch.GetElapsedTime(started, afterTelemetry).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(afterTelemetry, afterComputer).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(afterComputer).TotalMilliseconds);
            await Task.Delay(TelemetryInterval, cancellationToken);
        }
    }

    private static async Task SendMediaUpdatesAsync(
        JsonLineConnection connection,
        ChannelReader<MediaStateChangedEventArgs> updates,
        bool supportsArtwork,
        MediaArtworkMessage lastArtwork,
        CancellationToken cancellationToken)
    {
        await foreach (var update in updates.ReadAllAsync(cancellationToken))
        {
            await connection.WriteAsync(update.State, cancellationToken);
            if (supportsArtwork && update.Artwork != lastArtwork)
            {
                await connection.WriteAsync(update.Artwork, cancellationToken);
                lastArtwork = update.Artwork;
            }
        }
    }

    private static async Task SendDesktopUpdatesAsync(
        JsonLineConnection connection,
        ChannelReader<DesktopStateMessage> updates,
        CancellationToken cancellationToken)
    {
        DesktopStateMessage? lastState = null;
        await foreach (var state in updates.ReadAllAsync(cancellationToken))
        {
            if (state == lastState)
            {
                continue;
            }

            await connection.WriteAsync(state, cancellationToken);
            lastState = state;
        }
    }

    private static async Task SendVolumeUpdatesAsync(
        JsonLineConnection connection,
        ChannelReader<VolumeStateMessage> updates,
        VolumeStateMessage lastState,
        CancellationToken cancellationToken)
    {
        await foreach (var state in updates.ReadAllAsync(cancellationToken))
        {
            if (state == lastState)
            {
                continue;
            }

            await connection.WriteAsync(state, cancellationToken);
            lastState = state;
        }
    }

    private static Task SendErrorAsync(
        JsonLineConnection connection,
        string errorCode,
        CancellationToken cancellationToken) =>
        connection.WriteAsync(new ErrorMessage { Code = errorCode }, cancellationToken);

    private static string GetMediaCommandLabel(MediaCommand command) => command switch
    {
        MediaCommand.Previous => "Previous",
        MediaCommand.PlayPause => "Play/Pause",
        MediaCommand.Next => "Next",
        _ => throw new ArgumentOutOfRangeException(nameof(command), command, null),
    };

    private static string GetVolumeCommandLabel(VolumeCommand command) => command switch
    {
        VolumeCommand.Set => "Set",
        VolumeCommand.ToggleMute => "Toggle mute",
        _ => throw new ArgumentOutOfRangeException(nameof(command), command, null),
    };

    private async Task ObserveSessionTasksAsync(
        CancellationToken serverCancellationToken,
        params Task?[] sessionTasks)
    {
        var startedTasks = sessionTasks.OfType<Task>().ToArray();
        if (startedTasks.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(startedTasks);
        }
        catch (OperationCanceledException) when (serverCancellationToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "PanelHost session task failed");
        }
    }

    private async Task ObserveDesktopOperationAsync(
        CancellationToken serverCancellationToken,
        Task? desktopOperationTask)
    {
        if (desktopOperationTask is null)
        {
            return;
        }

        try
        {
            await desktopOperationTask.WaitAsync(DesktopOperationTeardownTimeout);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "In-flight desktop operation did not finish during session teardown; continuing with bounded cleanup");
            ObserveFaultAfterTimeout(desktopOperationTask);
        }
        catch (OperationCanceledException) when (serverCancellationToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "PanelHost session task failed");
        }
    }

    private static void ObserveFaultAfterTimeout(Task task) =>
        _ = task.ContinueWith(
            static completedTask => _ = completedTask.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously |
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);

    private const int DesktopCommandQueueCapacity = 8;
}

