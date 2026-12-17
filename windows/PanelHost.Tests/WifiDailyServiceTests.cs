using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PanelHost.Management;
using PanelHost.Protocol;
using PanelHost.Security.Wifi;
using PanelHost.Server;
using PanelHost.Services;
using PanelHost.Transport;
using PanelHost.WifiBenchClient;
using PanelOS.Windows.Management;
using PanelOS.Windows.Wifi;

namespace PanelHost.Tests;

// The everyday service on a loopback listener (suite only): the product binds only the Private network that
// WifiWindowsNetwork.Choose finds, and WifiLanBinding never allows a loopback source.
[TestClass]
public sealed class WifiDailyServiceTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [TestInitialize]
    public void RequireNonElevatedHost() => ElevatedRunnerGuard.RequireNonElevatedProcess();

    private sealed class Rig : IAsyncDisposable
    {
        public readonly WifiCoreTests.IdentityFixture Fixture = new();
        public readonly PanelHostRuntimeState State = new(transport: TabletTransports.Usb);
        public readonly WifiDailySettings Settings;
        public readonly WifiBenchOffer Offer;
        public readonly X509Certificate2 Device;
        public readonly string KeyId;
        public readonly IPEndPoint Endpoint;
        public volatile bool Firewall = true, NetworkValid = true;
        public volatile string? NetworkBlocked;
        public int Firewalls;
        public TimeSpan RenewalMargin = TimeSpan.FromDays(60);
        public WifiDailyService Service = null!;
        private readonly string _pipe = "PanelOS.Wifi.Daily.Test." + Guid.NewGuid().ToString("N");
        private readonly CngKey _key;
        private CancellationTokenSource _stop = new();
        private Task _run = Task.CompletedTask;

        public Rig(bool enabled = true)
        {
            Settings = new WifiDailySettings(Fixture.Directory);
            if (enabled) Settings.Save(true);
            _key = Fixture.CreateDeviceKey();
            using (var signer = new ECDsaCng(_key))
            {
                var spki = signer.ExportSubjectPublicKeyInfo();
                KeyId = Convert.ToHexString(SHA256.HashData(spki));
                var spkiPath = Path.Combine(Fixture.Directory, "device.spki");
                File.WriteAllBytes(spkiPath, spki);
                Assert.AreEqual(WifiBenchAdmin.Ok, WifiBenchAdmin.Run(new(WifiAdminCommand.IssuePeer, spkiPath, KeyId,
                    Path.Combine(Fixture.Directory, "offer.json"), "192.168.1.2", 40002), Fixture.Store, TextWriter.Null, TextWriter.Null));
            }
            Offer = WifiBenchOffer.Decode(File.ReadAllBytes(Path.Combine(Fixture.Directory, "offer.json")));
            Device = WifiBenchClientRunner.DeviceCertificate(Offer, _key);
            Endpoint = new IPEndPoint(IPAddress.Loopback, FreePort());
            Start();
        }

        public string? ServerCertificate()
        {
            try { return Fixture.Store.Load().ServerDer; } catch (IOException) { return null; }
        }

        private static int FreePort()
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        public void Start()
        {
            _stop = new CancellationTokenSource();
            var binding = new WifiLanBinding("test", IPAddress.Loopback, 24, true, true, true);
            Service = new WifiDailyService(State, ServePanelAsync, NullLogger<WifiDailyService>.Instance, Fixture.Store, Settings,
                new WifiDailyEnvironment
                {
                    ChooseNetwork = () => NetworkBlocked is { } reason ? new(null, reason) : new(binding, null),
                    StillValid = _ => NetworkValid,
                    AllowsSource = (_, _) => true,
                    FirewallReady = () => { Interlocked.Increment(ref Firewalls); return Firewall; },
                    HostSupported = () => true,
                    SessionPort = Endpoint.Port,
                    PairPort = FreePort(),
                    CheckInterval = TimeSpan.FromMilliseconds(50),
                    RenewalMargin = RenewalMargin,
                    RenewalCheck = TimeSpan.FromMilliseconds(1500),
                    PipeName = _pipe,
                });
            _run = Service.RunAsync(_stop.Token);
        }

        // Windows refuses to replace a file that somebody else has open: a disk that cannot write.
        public FileStream Block(string file) => new(Path.Combine(Fixture.Directory, file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        private Task ServePanelAsync(IPanelConnection connection, CancellationToken token) =>
            new PanelClientSession(new FakeTelemetryService(), new FakeMediaService(), new FakeVolumeService(),
                new FakeDesktopService(TimeSpan.Zero), runtimeState: State, overWifi: true).HandleAsync(connection, token);

        public Task<WifiAdminResponse> SendAsync(string type, string? fingerprint = null, string? mode = null) =>
            new WifiAdminClient(_pipe).SendAsync(new(WifiAdminProtocol.Version, type, mode, fingerprint), CancellationToken.None);

        public async Task<WifiAdminStatus> UntilAsync(Func<WifiAdminStatus, bool> predicate)
        {
            var deadline = DateTime.UtcNow + Patience;
            WifiAdminResponse? last = null;
            while (DateTime.UtcNow < deadline)
            {
                last = await SendAsync(WifiAdminProtocol.Status);
                if (last.Status is { } status && predicate(status)) return status;
                await Task.Delay(20);
            }
            throw new AssertFailedException("Last status: " + last);
        }

        public async Task<WifiBenchClientRunner.Established> ConnectAsync(params string[] features)
        {
            using var timeout = new CancellationTokenSource(Patience);
            var opened = await WifiBenchClientRunner.OpenAsync(Offer, Endpoint, Device, timeout.Token);
            await opened.Json.WriteAsync(new HelloMessage { DeviceName = "Tablet", Features = features }, timeout.Token);
            return opened;
        }

        public async Task StopAsync()
        {
            _stop.Cancel();
            try { await _run.WaitAsync(Patience); } catch (OperationCanceledException) { }
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            Device.Dispose(); _key.Dispose(); State.Dispose(); Fixture.Dispose();
        }
    }

    private static async Task<T> ReadAsync<T>(WifiBenchClientRunner.Established connection, string type) where T : class
    {
        using var timeout = new CancellationTokenSource(Patience);
        while (await connection.Json.ReadLineAsync(timeout.Token) is { } line)
            if (PanelJson.Deserialize<MessageEnvelope>(line).Type == type) return PanelJson.Deserialize<T>(line);
        throw new EndOfStreamException("The host closed the session before " + type);
    }

    private static async Task AssertClosedAsync(WifiBenchClientRunner.Established connection)
    {
        using var timeout = new CancellationTokenSource(Patience);
        try { while (await connection.Json.ReadLineAsync(timeout.Token) is not null) { } }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
        Assert.IsFalse(timeout.IsCancellationRequested, "The host kept the session open.");
    }

    private static bool Accepts(IPEndPoint endpoint)
    {
        using var client = new TcpClient();
        try { client.Connect(endpoint); return true; } catch (SocketException) { return false; }
    }

    [TestMethod]
    public async Task Off_by_default_opens_no_port_and_the_switch_survives_a_restart()
    {
        await using var rig = new Rig(enabled: false);
        var off = await rig.UntilAsync(_ => true);
        Assert.AreEqual((false, false, null), (off.Running, off.Enabled!.Value, off.BlockedReason));
        Assert.IsFalse(Accepts(rig.Endpoint));
        Assert.AreEqual(WifiAdminProtocol.ErrorWindowClosed, (await rig.SendAsync(WifiAdminProtocol.OpenPairing, mode: "qr")).Error);

        Assert.IsTrue((await rig.SendAsync(WifiAdminProtocol.Enable)).Ok);
        var on = await rig.UntilAsync(status => status.Running);
        Assert.AreEqual((true, 0, null), (on.Enabled!.Value, on.WindowSecondsLeft, on.BlockedReason));
        Assert.IsTrue(Accepts(rig.Endpoint));

        await rig.StopAsync();
        Assert.IsFalse(Accepts(rig.Endpoint));
        rig.Start();
        await rig.UntilAsync(status => status.Running);

        Assert.IsTrue((await rig.SendAsync(WifiAdminProtocol.Disable)).Ok);
        await rig.UntilAsync(status => status is { Running: false, Enabled: false });
        Assert.IsFalse(Accepts(rig.Endpoint));
        Assert.IsFalse(rig.Settings.Load());
    }

    [TestMethod]
    public async Task Paired_device_gets_the_real_panel_session_and_the_cable_only_features_stay_out()
    {
        await using var rig = new Rig();
        await rig.UntilAsync(status => status.Running);
        await using var tablet = await rig.ConnectAsync(ProtocolFeatures.Desktop, ProtocolFeatures.Touch, ProtocolFeatures.Volume);
        var ack = await ReadAsync<HelloAckMessage>(tablet, MessageTypes.HelloAck);
        CollectionAssert.Contains(ack.Features, ProtocolFeatures.Volume);
        CollectionAssert.DoesNotContain(ack.Features, ProtocolFeatures.Desktop);
        CollectionAssert.DoesNotContain(ack.Features, ProtocolFeatures.Touch);
        await tablet.Json.WriteAsync(new PingMessage(), CancellationToken.None);
        await ReadAsync<PongMessage>(tablet, MessageTypes.Pong);
        Assert.AreEqual(TabletTransports.Wifi, rig.State.Snapshot.Tablet.Transport);
        Assert.IsTrue((await rig.UntilAsync(_ => true)).Devices.Single().Connected);

        await using var video = await tablet.Session.OpenChannelAsync(PanelChannelId.Video, CancellationToken.None);
        Assert.AreEqual(0, await video.ReadAsync(new byte[1]));
    }

    [TestMethod]
    public async Task Cable_ends_the_wifi_session_and_keeps_it_out_until_it_leaves()
    {
        await using var rig = new Rig();
        await rig.UntilAsync(status => status.Running);
        await using var tablet = await rig.ConnectAsync();
        await ReadAsync<HelloAckMessage>(tablet, MessageTypes.HelloAck);

        var cable = rig.State.ControlConnected(1, []);
        await AssertClosedAsync(tablet);
        Assert.AreEqual((true, TabletTransports.Usb), (rig.State.Snapshot.Tablet.ControlConnected, rig.State.Snapshot.Tablet.Transport));
        try
        {
            await using var refused = await rig.ConnectAsync();
            await AssertClosedAsync(refused);
        }
        catch (IOException) { }
        Assert.AreEqual(TabletTransports.Usb, rig.State.Snapshot.Tablet.Transport);

        rig.State.ControlDisconnected(cable);
        await using var back = await rig.ConnectAsync();
        await ReadAsync<HelloAckMessage>(back, MessageTypes.HelloAck);
    }

    [TestMethod]
    public async Task Same_device_replaces_its_own_dead_session_at_once()
    {
        await using var rig = new Rig();
        await rig.UntilAsync(status => status.Running);
        await using var first = await rig.ConnectAsync();
        await ReadAsync<HelloAckMessage>(first, MessageTypes.HelloAck);
        await using var second = await rig.ConnectAsync();
        await ReadAsync<HelloAckMessage>(second, MessageTypes.HelloAck);
        await AssertClosedAsync(first);
        await second.Json.WriteAsync(new PingMessage(), CancellationToken.None);
        await ReadAsync<PongMessage>(second, MessageTypes.Pong);
    }

    [TestMethod]
    public async Task Removing_the_device_or_switching_off_ends_the_session()
    {
        await using var rig = new Rig();
        await rig.UntilAsync(status => status.Running);
        await using (var tablet = await rig.ConnectAsync())
        {
            await ReadAsync<HelloAckMessage>(tablet, MessageTypes.HelloAck);
            await rig.SendAsync(WifiAdminProtocol.Disable);
            await AssertClosedAsync(tablet);
        }
        await rig.SendAsync(WifiAdminProtocol.Enable);
        await rig.UntilAsync(status => status.Running);
        await using (var tablet = await rig.ConnectAsync())
        {
            await ReadAsync<HelloAckMessage>(tablet, MessageTypes.HelloAck);
            Assert.IsTrue((await rig.SendAsync(WifiAdminProtocol.Revoke, rig.KeyId)).Ok);
            await AssertClosedAsync(tablet);
        }
        Assert.IsTrue((await WifiBenchClientRunner.RevokedOrUnknownAsync(rig.Offer, rig.Endpoint, rig.Device, CancellationToken.None)).Passed);
    }

    [TestMethod]
    public async Task No_port_opens_without_the_firewall_rule_or_a_private_network()
    {
        await using var rig = new Rig(enabled: false) { Firewall = false };
        await rig.SendAsync(WifiAdminProtocol.Enable);
        await rig.UntilAsync(status => status.BlockedReason == WifiAdminProtocol.BlockedFirewall);
        Assert.IsFalse(Accepts(rig.Endpoint));
        rig.NetworkBlocked = WifiAdminProtocol.BlockedNetworkNotPrivate;
        rig.Firewall = true;
        await rig.UntilAsync(status => status.BlockedReason == WifiAdminProtocol.BlockedNetworkNotPrivate);
        Assert.IsFalse(Accepts(rig.Endpoint));
        rig.NetworkBlocked = null;
        await rig.UntilAsync(status => status.Running);

        (rig.NetworkBlocked, rig.NetworkValid) = (WifiAdminProtocol.BlockedNoNetwork, false);
        await rig.UntilAsync(status => status is { Running: false, BlockedReason: WifiAdminProtocol.BlockedNoNetwork });
        Assert.IsFalse(Accepts(rig.Endpoint));
        (rig.NetworkBlocked, rig.NetworkValid) = (null, true);
        await rig.UntilAsync(status => status.Running);
    }

    [DataTestMethod]
    [DataRow("owner-v2", true)]
    [DataRow("damaged", false)]
    public async Task Start_after_a_killed_host_keeps_access_only_when_the_marker_is_clear(string marker, bool keeps)
    {
        await using var rig = new Rig(enabled: false);
        File.WriteAllText(Path.Combine(rig.Fixture.Directory, "authorization.pending"), marker);
        await rig.SendAsync(WifiAdminProtocol.Enable);
        var status = await rig.UntilAsync(status => status.Running);
        Assert.AreEqual(keeps ? "Active" : "Revoked", status.Devices.Single().State);
    }

    [TestMethod]
    public async Task Silent_tablet_is_dropped_and_a_flood_ends_the_session()
    {
        var bytes = new List<int>();
        var stream = new WifiControlStream(new MemoryStream("{}\n{\"a\":1}\npartial"u8.ToArray()), bytes.Add);
        var buffer = new byte[4];
        while (await stream.ReadAsync(buffer) > 0) { }
        CollectionAssert.AreEqual(new[] { 3, 8 }, bytes);

        await using var rig = new Rig();
        await rig.UntilAsync(status => status.Running);
        await using var tablet = await rig.ConnectAsync();
        await ReadAsync<HelloAckMessage>(tablet, MessageTypes.HelloAck);
        try { for (var i = 0; i < 5000; i++) await tablet.Json.WriteAsync(new PingMessage(), CancellationToken.None); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException) { }
        await AssertClosedAsync(tablet);
    }

    [TestMethod]
    public void A_wifi_session_never_registers_over_the_cable_and_the_cable_always_replaces_it()
    {
        using var state = new PanelHostRuntimeState(transport: TabletTransports.Usb);
        var wifi = state.ControlConnected(1, [], TabletTransports.Wifi);
        Assert.AreNotEqual(0, wifi);
        var cable = state.ControlConnected(1, ["desktop"]);
        Assert.AreNotEqual(0, cable);
        state.ControlDisconnected(wifi);
        Assert.AreEqual(0, state.ControlConnected(1, [], TabletTransports.Wifi));
        Assert.AreEqual((true, TabletTransports.Usb, cable), (state.Snapshot.Tablet.ControlConnected, state.Snapshot.Tablet.Transport,
            state.Snapshot.Tablet.ControlSessionGeneration));
        state.ControlDisconnected(cable);
        Assert.AreNotEqual(0, state.ControlConnected(1, [], TabletTransports.Wifi));
    }

    [TestMethod]
    public async Task Off_that_cannot_be_stored_closes_the_port_says_so_and_is_stored_later()
    {
        await using var rig = new Rig();
        await rig.UntilAsync(status => status.Running);
        using (rig.Block("daily.json"))
        {
            var answer = await rig.SendAsync(WifiAdminProtocol.Disable);
            Assert.AreEqual((true, false, WifiAdminProtocol.OffNotSaved), (answer.Ok, answer.Status!.Enabled!.Value, answer.Status.BlockedReason));
            Assert.IsFalse(Accepts(rig.Endpoint), "Off closes the port before it answers.");
            Assert.IsTrue(rig.Settings.Load());
        }
        await rig.UntilAsync(status => status is { Enabled: false, BlockedReason: null });
        Assert.IsFalse(rig.Settings.Load());
    }

    [TestMethod]
    public async Task Devices_are_listed_and_removed_while_the_wifi_is_off()
    {
        await using var rig = new Rig(enabled: false);
        Assert.AreEqual("Active", (await rig.UntilAsync(_ => true)).Devices.Single().State);
        Assert.AreEqual(WifiAdminProtocol.ErrorUnknownDevice, (await rig.SendAsync(WifiAdminProtocol.Revoke, new string('A', 64))).Error);
        var answer = await rig.SendAsync(WifiAdminProtocol.Revoke, rig.KeyId);
        Assert.AreEqual((true, "Revoked"), (answer.Ok, answer.Status!.Devices.Single().State));
        Assert.IsFalse(Accepts(rig.Endpoint));
        await rig.SendAsync(WifiAdminProtocol.Enable);
        Assert.AreEqual("Revoked", (await rig.UntilAsync(status => status.Running)).Devices.Single().State);
        Assert.IsTrue((await WifiBenchClientRunner.RevokedOrUnknownAsync(rig.Offer, rig.Endpoint, rig.Device, CancellationToken.None)).Passed);
    }

    [TestMethod]
    public async Task Storage_that_fails_closes_the_port_and_the_service_comes_back_with_the_removal_done()
    {
        await using var rig = new Rig();
        await rig.UntilAsync(status => status.Running);
        using (rig.Block("identity.dpapi"))
        {
            Assert.IsFalse((await rig.SendAsync(WifiAdminProtocol.Revoke, rig.KeyId)).Ok);
            await rig.UntilAsync(status => status is { Running: false, BlockedReason: WifiAdminProtocol.BlockedFailed });
            Assert.IsFalse(Accepts(rig.Endpoint));
        }
        Assert.AreEqual("Revoked", (await rig.UntilAsync(status => status.Running)).Devices.Single().State);
    }

    [TestMethod]
    public async Task Running_service_renews_its_certificate_without_a_restart()
    {
        await using var rig = new Rig(enabled: false) { RenewalMargin = TimeSpan.FromDays(400) };
        await rig.StopAsync();
        rig.Start();
        await rig.SendAsync(WifiAdminProtocol.Enable);
        await rig.UntilAsync(status => status.Running);
        var first = rig.ServerCertificate();
        var deadline = DateTime.UtcNow + Patience;
        while (rig.ServerCertificate() is var now && (now is null || now == first) && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.AreNotEqual(first, rig.ServerCertificate());
        await rig.UntilAsync(status => status.Running);
    }

    [TestMethod]
    public void Expired_server_certificate_is_renewed_and_an_expired_root_is_not_accepted()
    {
        using var fixture = new WifiCoreTests.IdentityFixture();
        using var rootKey = new ECDsaCng(CngKey.Open(fixture.State.RootKey));
        using var serverKey = new ECDsaCng(CngKey.Open(fixture.State.ServerKey));
        void Age(int days)
        {
            var then = DateTimeOffset.UtcNow.AddDays(-days);
            using var root = WifiCertificates.CreateRoot(rootKey, then);
            using var server = WifiCertificates.Issue(root, serverKey.ExportSubjectPublicKeyInfo(), true, then);
            fixture.Store.Save(fixture.State with { RootDer = Convert.ToBase64String(root.RawData), ServerDer = Convert.ToBase64String(server.RawData) });
        }

        Age(400);
        Assert.ThrowsException<CryptographicException>(() => fixture.Store.Load());
        File.WriteAllText(Path.Combine(fixture.Directory, "authorization.pending"), "owner-v2");
        Assert.AreEqual(WifiRecoveryScope.None, fixture.Store.RecoverAuthorizationLocally().Scope);
        using var renewed = new X509Certificate2(Convert.FromBase64String(fixture.Store.LoadRenewed(DateTimeOffset.UtcNow).ServerDer));
        Assert.IsTrue(renewed.NotAfter > DateTime.Now.AddDays(300));
        fixture.Store.Load();

        Age(366 * 5 + 2);
        Assert.ThrowsException<CryptographicException>(() => fixture.Store.LoadRenewed(DateTimeOffset.UtcNow));
    }

    [TestMethod]
    public void Server_certificate_is_renewed_with_the_same_key_before_it_ends()
    {
        using var fixture = new WifiCoreTests.IdentityFixture();
        Assert.AreEqual(fixture.State.ServerDer, fixture.Store.LoadRenewed(DateTimeOffset.UtcNow).ServerDer);
        using var before = new X509Certificate2(Convert.FromBase64String(fixture.State.ServerDer));
        var store = fixture.Store;
        using var after = new X509Certificate2(Convert.FromBase64String(
            store.LoadRenewed(DateTimeOffset.UtcNow.AddSeconds(30), margin: TimeSpan.FromDays(400)).ServerDer));
        Assert.IsTrue(after.NotAfter > before.NotAfter);
        CollectionAssert.AreEqual(before.PublicKey.ExportSubjectPublicKeyInfo(), after.PublicKey.ExportSubjectPublicKeyInfo());
        Assert.AreEqual(fixture.State.RootDer, store.Load().RootDer);
    }
}
