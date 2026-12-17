using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using PanelHost.Management;
using PanelHost.Transport;
using PanelOS.Windows.Management;
using PanelOS.Windows.Wifi;

namespace PanelHost.Security.Wifi;

// What the everyday service needs from Windows and from its surroundings. The defaults are the product.
internal sealed record WifiDailyEnvironment
{
    public Func<WifiNetworkChoice> ChooseNetwork { get; init; } = WifiWindowsNetwork.Choose;
    public Func<WifiLanBinding, bool> StillValid { get; init; } = selected => WifiWindowsNetwork.Capture(selected.Address) == selected;
    public Func<WifiLanBinding, IPAddress, bool> AllowsSource { get; init; } = (selected, source) => selected.Allows(source);
    public Func<bool> FirewallReady { get; init; } = WifiFirewall.IsReady;
    public Func<bool> HostSupported { get; init; } = () =>
    {
        using var account = WindowsIdentity.GetCurrent();
        return OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) &&
            !new WindowsPrincipal(account).IsInRole(WindowsBuiltInRole.Administrator);
    };
    public int SessionPort { get; init; } = WifiFirewall.SessionPort;
    public int PairPort { get; init; } = WifiFirewall.PairPort;
    public TimeSpan CheckInterval { get; init; } = TimeSpan.FromSeconds(30);
    public string PipeName { get; init; } = WifiAdminProtocol.PipeName;
}

// WiFi for everyday use: off until the operator turns it on in the Control Center, and then on in every start of the
// host. While it is on it listens only on the Private home network, only with the firewall rule in place, and only a
// device that the operator approved gets past TLS. The cable always wins: no WiFi session runs beside a cable session.
internal sealed class WifiDailyService(
    PanelHostRuntimeState runtimeState,
    Func<IPanelConnection, CancellationToken, Task> servePanel,
    ILogger<WifiDailyService> logger,
    WifiIdentityStore? store = null,
    WifiDailySettings? settings = null,
    WifiDailyEnvironment? environment = null)
{
    private readonly WifiIdentityStore _store = store ?? new();
    private readonly WifiDailySettings _settings = settings ?? new();
    private readonly WifiDailyEnvironment _environment = environment ?? new();
    private readonly object _gate = new();
    private TaskCompletionSource _changed = NewSignal();
    private bool _enabled;
    private string? _blocked = WifiAdminProtocol.BlockedStarting;
    private WifiAdminBackend? _backend;

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task RunAsync(CancellationToken token)
    {
        _enabled = _settings.Load();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        // The pipe lives while WiFi is off too: it is how the Control Center turns it on.
        var pipe = new WifiAdminPipeServer(Handle, _environment.PipeName).RunAsync(lifetime.Token);
        NetworkAddressChangedEventHandler networkChanged = (_, _) => Signal();
        NetworkChange.NetworkAddressChanged += networkChanged;
        var loop = RunLoopAsync(lifetime.Token);
        try
        {
            await (await Task.WhenAny(loop, pipe).ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            lifetime.Cancel();
            NetworkChange.NetworkAddressChanged -= networkChanged;
            // A restart of this service must not find the old listener or the old pipe.
            foreach (var part in new[] { loop, pipe })
                try { await part.ConfigureAwait(false); }
                catch (Exception error) when (error is OperationCanceledException or IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task RunLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            Task changed;
            bool enabled;
            lock (_gate)
            {
                if (_changed.Task.IsCompleted) _changed = NewSignal();
                (changed, enabled) = (_changed.Task, _enabled);
            }
            if (!enabled)
            {
                await changed.WaitAsync(token).ConfigureAwait(false);
                continue;
            }
            var reason = await ServeOnceAsync(token).ConfigureAwait(false);
            if (reason is null) continue;
            Block(reason);
            try { await changed.WaitAsync(_environment.CheckInterval, token).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
    }

    /// <summary>Serves until something changed. Null means "look again now"; a code means "not possible now".</summary>
    private async Task<string?> ServeOnceAsync(CancellationToken token)
    {
        try
        {
            if (!_environment.HostSupported()) return WifiAdminProtocol.BlockedUnsupported;
            if (!_environment.FirewallReady()) return WifiAdminProtocol.BlockedFirewall;
            var choice = _environment.ChooseNetwork();
            if (choice.Binding is null) return choice.BlockedReason;
            await ListenAsync(choice.Binding, token).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (SocketException error)
        {
            logger.LogWarning("Wi-Fi could not listen: {Error}", error.SocketErrorCode);
            return WifiAdminProtocol.BlockedPortBusy;
        }
        catch (Exception error)
        {
            logger.LogWarning("Wi-Fi is not available: {Error}", error.GetType().Name);
            return WifiAdminProtocol.BlockedFailed;
        }
    }

    private async Task ListenAsync(WifiLanBinding selected, CancellationToken token)
    {
        if (!_store.Exists) _store.Create();
        if (_store.HasPendingGuard)
        {
            var plan = _store.RecoverAuthorizationLocally();
            logger.LogInformation("Wi-Fi authorization recovered after an unclean stop; removed access: {Scope}", plan.Scope);
        }
        var identity = _store.LoadRenewed(DateTimeOffset.UtcNow);
        using var registry = new WifiPeerRegistry(_store) { SameDeviceReplacesSession = true };
        using var root = WifiIdentityStore.OpenCertificate(identity.RootDer, identity.RootKey);
        using var server = WifiIdentityStore.OpenCertificate(identity.ServerDer, identity.ServerKey);
        using var window = CancellationTokenSource.CreateLinkedTokenSource(token);
        bool Allows(IPAddress source) => _environment.AllowsSource(selected, source);
        var counters = new WifiBenchCounters();
        var admission = new WifiHandshakeAdmission(); // one limiter for the session port and the pairing port
        var listener = new TcpListener(selected.Address, _environment.SessionPort) { ExclusiveAddressUse = true };
        using var admin = new WifiAdminBackend(registry, root, server, admission, counters, selected.Address, _environment.SessionPort,
            _environment.PairPort, int.MaxValue, () => new TcpListener(selected.Address, _environment.PairPort) { ExclusiveAddressUse = true },
            Allows, window.Token);
        var monitor = Task.CompletedTask;
        try
        {
            listener.Start(4);
            lock (_gate) { _backend = admin; _blocked = null; }
            logger.LogInformation("Wi-Fi is on for paired devices");
            monitor = MonitorAsync(selected, window);
            await WifiBenchListener.ServeLoopAsync(listener, Allows, admission, server, root, registry, counters,
                _ => { }, window.Token, ServeSessionAsync).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate) { _backend = null; _blocked = WifiAdminProtocol.BlockedStarting; }
            window.Cancel();
            listener.Stop();
            await monitor.ConfigureAwait(false);
            logger.LogInformation("Wi-Fi stopped listening; {Counters}", counters.Format());
        }
    }

    // Ends the listener when the switch, the network, the address, the network profile or the firewall rule changed.
    private async Task MonitorAsync(WifiLanBinding selected, CancellationTokenSource window)
    {
        try
        {
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    if (!_enabled) break;
                    if (_changed.Task.IsCompleted) _changed = NewSignal();
                    changed = _changed.Task;
                }
                if (!_environment.StillValid(selected) || !_environment.FirewallReady()) break;
                try { await changed.WaitAsync(_environment.CheckInterval, window.Token).ConfigureAwait(false); }
                catch (TimeoutException) { }
            }
        }
        catch (OperationCanceledException) when (window.IsCancellationRequested) { }
        catch (Exception error) { logger.LogWarning("Wi-Fi network check failed: {Error}", error.GetType().Name); }
        window.Cancel(); // Never trust a stale answer.
    }

    private bool CableConnected => runtimeState.Snapshot.Tablet is { ControlConnected: true } tablet && tablet.Transport != TabletTransports.Wifi;

    internal async Task ServeSessionAsync(MultiplexedTransportSession session, AuthorizedWifiPeer peer, Action disconnect, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        void OnSnapshot(object? sender, PanelHostSnapshotChangedEventArgs args)
        {
            if (!CableConnected) return;
            try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
        }
        runtimeState.SnapshotChanged += OnSnapshot;
        try
        {
            if (CableConnected) return;
            logger.LogInformation("Wi-Fi session started");
            await WifiDailySession.RunAsync(session, peer, disconnect, servePanel, lifetime.Token).ConfigureAwait(false);
        }
        finally
        {
            runtimeState.SnapshotChanged -= OnSnapshot;
            logger.LogInformation("Wi-Fi session ended");
        }
    }

    internal WifiAdminResponse Handle(WifiAdminRequest request)
    {
        if (request.ProtocolVersion != WifiAdminProtocol.Version) return new(false, WifiAdminProtocol.ErrorInvalid, null);
        WifiAdminBackend? backend;
        lock (_gate) backend = _enabled ? _backend : null;
        switch (request.Type)
        {
            case WifiAdminProtocol.Enable or WifiAdminProtocol.Disable:
                return Switch(request.Type == WifiAdminProtocol.Enable);
            case WifiAdminProtocol.Status when backend is null:
                return new(true, null, OfflineStatus());
            default:
                if (backend is null) return new(false, WifiAdminProtocol.ErrorWindowClosed, OfflineStatus());
                try
                {
                    var response = backend.Handle(request);
                    return response with { Status = response.Status! with { WindowSecondsLeft = 0, Enabled = true } };
                }
                // The network changed between the lookup and the call.
                catch (ObjectDisposedException) { return new(false, WifiAdminProtocol.ErrorWindowClosed, OfflineStatus()); }
        }
    }

    private WifiAdminResponse Switch(bool enabled)
    {
        try { _settings.Save(enabled); }
        // Off is applied even when it cannot be stored: the operator asked for a closed door.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!enabled) Apply(false);
            return new(false, WifiAdminProtocol.ErrorFailed, OfflineStatus());
        }
        Apply(enabled);
        return new(true, null, OfflineStatus());
    }

    private void Apply(bool enabled)
    {
        lock (_gate)
        {
            if (_enabled != enabled)
            {
                (_enabled, _blocked) = (enabled, WifiAdminProtocol.BlockedStarting);
                logger.LogInformation("Wi-Fi switched {State}", enabled ? "on" : "off");
            }
        }
        // "On" again means "look now": the Control Center sends it after the firewall approval.
        Signal();
    }

    private void Signal() { lock (_gate) _changed.TrySetResult(); }

    private void Block(string reason)
    {
        lock (_gate)
        {
            if (_blocked == reason) return;
            _blocked = reason;
        }
        logger.LogInformation("Wi-Fi is on but waiting: {Reason}", reason);
    }

    private WifiAdminStatus OfflineStatus()
    {
        lock (_gate)
            return new(false, 0, "", _environment.SessionPort, _environment.PairPort, null, [], null, _enabled, _enabled ? _blocked : null);
    }
}
