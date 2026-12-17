using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PanelHost.Protocol;
using PanelHost.Services;
using PanelOS.Windows.Management;
using Harness = PanelHost.Tests.StreamDeckSessionTests.StreamDeckHarness;

namespace PanelHost.Tests;

[TestClass]
public sealed class HomelabTests
{
    private const string Address = "https://100.64.0.1:9443/";
    private const string Token = "cpz_fictional_token_for_tests";

    private sealed class FakeSource : IHomelabSource
    {
        public List<string> Calls { get; } = [];
        public Exception? Failure { get; set; }
        public HomelabServerReading Reading { get; set; } = new(1, 1, [new() { Name = "caddy" }], []);
        public string CiStatus { get; set; } = HomelabCiStatus.Passed;

        public Task<string> ReadRootAsync(string address, CancellationToken token)
        {
            Calls.Add("root " + address);
            return Failure is HttpRequestException ? Task.FromException<string>(Failure) : Task.FromResult("cm9vdA==");
        }
        public Task<HomelabServerReading> ReadServerAsync(string address, string root, string accessToken, CancellationToken token)
        {
            Calls.Add("server " + root);
            return Failure is null ? Task.FromResult(Reading) : Task.FromException<HomelabServerReading>(Failure);
        }
        public Task<HomelabCiMessage> ReadCiAsync(string repository, CancellationToken token)
        {
            Calls.Add("ci " + repository);
            return Failure is null ? Task.FromResult(new HomelabCiMessage { Repo = repository, Status = CiStatus })
                : Task.FromException<HomelabCiMessage>(Failure);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "panelos-homelab-" + Guid.NewGuid().ToString("N"));
    private readonly FakeSource _source = new();
    private readonly Clock _clock = new();

    [TestCleanup]
    public void Clean() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    private HomelabService Service() => new(new LocalIntegrationSettingsStore(_directory), _source, _clock);

    private static Task<string?> Connect(HomelabService service, string address = "100.64.0.1:9443", string token = Token) =>
        service.AdminAsync(new("homelab.connect") { Address = address, Token = token }, CancellationToken.None);

    private static Task<string?> Follow(HomelabService service, params string[] names) =>
        service.AdminAsync(new("homelab.repositories") { Repositories = names }, CancellationToken.None);

    private static async Task<HomelabStateMessage> ReadAsync(HomelabService service)
    {
        service.Read();
        await service.Polls;
        return service.Read();
    }

    private static string Wrapped(object data) =>
        "<untrusted source=\"capataz:containers.list\">\n" + JsonSerializer.Serialize(data) + "\n</untrusted>";

    [TestMethod]
    public async Task Nothing_is_read_before_it_is_set_up()
    {
        var state = await ReadAsync(Service());
        Assert.AreEqual("off", state.Server.Status);
        Assert.AreEqual(0, state.Ci.Count);
        Assert.AreEqual(0, _source.Calls.Count);
    }

    [TestMethod]
    public async Task Connecting_proves_the_token_before_saving_and_survives_a_restart_encrypted()
    {
        var service = Service();
        _source.Failure = new HomelabRefusedException();
        Assert.AreEqual("homelab_refused", await Connect(service));
        _source.Failure = new HttpRequestException("down");
        Assert.AreEqual("homelab_unreachable", await Connect(service));
        _source.Failure = new InvalidDataException("not what Zelador answers");
        Assert.AreEqual("homelab_unreachable", await Connect(service));
        Assert.AreEqual("off", service.Read().Server.Status);
        Assert.IsFalse(File.Exists(Path.Combine(_directory, "homelab.dpapi")));

        _source.Failure = null;
        Assert.IsNull(await Connect(service));
        var server = service.Read().Server;
        Assert.AreEqual("ready", server.Status);
        Assert.AreEqual(_clock.Now.ToUnixTimeSeconds(), server.ReadAt);
        var file = Encoding.Latin1.GetString(File.ReadAllBytes(Path.Combine(_directory, "homelab.dpapi")));
        Assert.IsFalse(file.Contains(Token, StringComparison.Ordinal));
        Assert.IsFalse(new HomelabSettings { Token = Token }.ToString().Contains(Token, StringComparison.Ordinal));

        var restarted = Service();
        Assert.AreEqual(("waiting", Address), (restarted.Status().State, restarted.Status().Address));
        Assert.AreEqual("ready", (await ReadAsync(restarted)).Server.Status);

        Assert.IsNull(await restarted.AdminAsync(new("homelab.disconnect"), CancellationToken.None));
        Assert.AreEqual("off", restarted.Read().Server.Status);
        Assert.IsNull(Service().Status().Address);
    }

    [TestMethod]
    public async Task Only_a_Tailscale_https_address_and_a_Zelador_token_leave_the_PC()
    {
        var service = Service();
        foreach (var address in new[] { "", "http://100.64.0.1:9443", "https://192.168.0.2", "https://100.128.0.1", "https://100.63.0.1",
            "https://example.com", "https://user@100.64.0.1", "https://[::1]", "ftp://100.64.0.1", "https://100.64.0.1.example.com" })
            Assert.AreEqual("homelab_address", await Connect(service, address), address);
        foreach (var token in new[] { "", "cpz_short", "ghp_0123456789012345678901234567890", Token + "\r\nX-Other: 1" })
            Assert.AreEqual("homelab_token", await Connect(service, token: token), token);
        Assert.AreEqual(0, _source.Calls.Count);
        Assert.AreEqual(Address, HomelabAddress.Parse(" https://100.64.0.1:9443/containers?x=1 "));
        Assert.AreEqual("https://100.127.1.2:443/", HomelabAddress.Parse("100.127.1.2"));
    }

    [TestMethod]
    public async Task The_server_is_read_every_two_minutes_and_one_lost_reading_does_not_clear_the_page()
    {
        var service = Service();
        await Connect(service);
        _source.Calls.Clear();
        await ReadAsync(service);
        Assert.AreEqual(0, _source.Calls.Count, "Connecting already made the first reading");
        _source.Failure = new HttpRequestException("down");
        _clock.Now += HomelabService.ServerInterval;
        Assert.AreEqual("ready", (await ReadAsync(service)).Server.Status);
        Assert.AreEqual(1, _source.Calls.Count);
        _clock.Now += HomelabService.ServerKeep;
        Assert.AreEqual("unreachable", (await ReadAsync(service)).Server.Status);
        _source.Failure = null;
        _clock.Now += HomelabService.ServerInterval;
        Assert.AreEqual("ready", (await ReadAsync(service)).Server.Status);
    }

    [TestMethod]
    public async Task A_revoked_token_clears_the_page_at_once_and_is_tried_less_often()
    {
        var service = Service();
        await Connect(service);
        _source.Failure = new HomelabRefusedException();
        _clock.Now += HomelabService.ServerInterval;
        var server = (await ReadAsync(service)).Server;
        Assert.AreEqual("refused", server.Status);
        Assert.AreEqual(0, server.Containers.Count);
        _source.Calls.Clear();
        _clock.Now += HomelabService.ServerInterval;
        await ReadAsync(service);
        Assert.AreEqual(0, _source.Calls.Count);
        _clock.Now += HomelabService.RefusedInterval;
        await ReadAsync(service);
        Assert.AreEqual(1, _source.Calls.Count);
    }

    [TestMethod]
    public async Task Repositories_are_checked_and_each_one_is_followed()
    {
        var service = Service();
        foreach (var name in new[] { "owner", "owner/repo/extra", "owner/..", "-owner/repo", "owner/re po", "owner/repo?x=1" })
            Assert.AreEqual("homelab_repositories", await Follow(service, name), name);
        Assert.AreEqual("homelab_repositories", await Follow(service, "a/1", "a/2", "a/3", "a/4"));
        Assert.IsNull(await Follow(service, " owner/app ", "OWNER/App", "", "owner/site"));
        CollectionAssert.AreEqual(new[] { "waiting", "waiting" }, service.Read().Ci.Select(ci => ci.Status).ToArray());
        await service.Polls;
        CollectionAssert.AreEqual(new[] { "owner/app passed", "owner/site passed" },
            service.Read().Ci.Select(ci => ci.Repo + " " + ci.Status).ToArray());

        _source.Failure = new HttpRequestException("rate limit");
        _clock.Now += HomelabService.CiInterval;
        Assert.AreEqual("passed", (await ReadAsync(service)).Ci[0].Status);
        _clock.Now += HomelabService.CiKeep;
        Assert.AreEqual("unavailable", (await ReadAsync(service)).Ci[0].Status);
        Assert.AreEqual("off", service.Read().Server.Status);
    }

    [TestMethod]
    public void Containers_that_need_attention_come_first_and_everything_is_cut_to_size()
    {
        var containers = Enumerable.Range(0, 100).Select(index => new { name = $"app-{index:000}", state = "running", health = "healthy" })
            .Append(new { name = "stopped", state = "exited", health = "none" })
            .Append(new { name = "sick" + new string('x', 100), state = "running", health = "unhealthy" })
            .Append(new { name = "loop\n\u202e", state = "restarting", health = "none" });
        var reading = HomelabParser.Server(Wrapped(containers), Wrapped(new
        {
            alerts = new object[]
            {
                new { status = "resolved", message = "old", severity = "critical" },
                new { status = "firing", message = "disk", severity = "odd" },
                new { status = "firing", message = new string('m', 500), severity = "critical" },
            },
        }));
        Assert.AreEqual(103, reading.Total);
        Assert.AreEqual(100, reading.Running);
        Assert.AreEqual(HomelabProtocolLimits.MaximumContainers, reading.Containers.Count);
        CollectionAssert.AreEqual(new[] { "problem", "problem", "stopped", "running" }, reading.Containers.Take(4).Select(item => item.State).ToArray());
        Assert.AreEqual("loop", reading.Containers[0].Name);
        Assert.AreEqual(HomelabProtocolLimits.MaximumNameLength, reading.Containers[1].Name.Length);
        CollectionAssert.AreEqual(new[] { "critical", "info" }, reading.Alerts!.Select(item => item.Severity).ToArray());
        Assert.AreEqual(HomelabProtocolLimits.MaximumAlertLength, reading.Alerts![0].Message.Length);
        Assert.IsNull(HomelabParser.Server(Wrapped(Array.Empty<object>()), null).Alerts, "Not read is not the same as none");
        Assert.ThrowsException<InvalidDataException>(() => HomelabParser.Server("[]", null));
    }

    [TestMethod]
    public void The_answer_of_a_failed_operation_is_not_data()
    {
        Assert.IsNull(HomelabParser.ToolText("""{"jsonrpc":"2.0","id":1,"result":{"isError":true,"content":[{"type":"text","text":"off"}]}}"""));
        Assert.AreEqual("x", HomelabParser.ToolText("""{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"x"}]}}"""));
    }

    [TestMethod]
    public void The_latest_push_decides_and_cancelled_runs_say_nothing()
    {
        static object Run(string sha, string status, string? conclusion, int minute) => new
        { head_sha = sha, head_branch = "main", status, conclusion, created_at = $"2026-12-16T10:{minute:00}:00Z" };
        static HomelabCiMessage Ci(params object[] runs) => HomelabParser.Ci("owner/app", JsonSerializer.Serialize(new { workflow_runs = runs }));

        Assert.AreEqual("none", Ci().Status);
        Assert.AreEqual("none", Ci(Run("a", "completed", "cancelled", 1)).Status);
        var passed = Ci(Run("old", "completed", "failure", 1), Run("new", "completed", "success", 2), Run("new", "completed", "skipped", 2));
        Assert.AreEqual(("passed", "main"), (passed.Status, passed.Branch));
        Assert.AreEqual(new DateTimeOffset(2026, 12, 16, 10, 2, 0, TimeSpan.Zero).ToUnixTimeSeconds(), passed.At);
        Assert.AreEqual("running", Ci(Run("new", "completed", "success", 2), Run("new", "in_progress", null, 2)).Status);
        Assert.AreEqual("failed", Ci(Run("new", "in_progress", null, 2), Run("new", "completed", "timed_out", 2)).Status);
    }

    [TestMethod]
    public void Only_the_learned_authority_and_the_exact_address_are_trusted()
    {
        using var root = Authority("Root A");
        using var other = Authority("Root A");
        using var leaf = Leaf(root, "100.64.0.1");
        Assert.IsTrue(HomelabSource.Trusts(root, leaf, [], "100.64.0.1"));
        Assert.IsFalse(HomelabSource.Trusts(root, leaf, [], "100.64.0.2"));
        Assert.IsFalse(HomelabSource.Trusts(other, leaf, [root], "100.64.0.1"), "Same name, another key");
    }

    private static X509Certificate2 Authority(string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static X509Certificate2 Leaf(X509Certificate2 root, string address)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=leaf", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Parse(address));
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        return request.Create(root, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1), [1, 2, 3, 4]);
    }

    [TestMethod]
    public async Task Admin_result_tells_the_address_and_never_the_token()
    {
        var homelab = Service();
        await using var service = new LocalIntegrationService(new LocalIntegrationSettingsStore(_directory), new LocalNoticeBroker(), homelab: homelab);
        var result = await service.AdminAsync(new("homelab.connect") { Address = Address, Token = Token }, CancellationToken.None);
        Assert.IsNull(result.Error);
        Assert.AreEqual(("ready", Address), (result.HomelabState, result.HomelabAddress));
        Assert.IsFalse(JsonSerializer.Serialize(result).Contains(Token, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Session_sends_it_only_to_a_tablet_that_asked_for_it()
    {
        var service = Service();
        await Connect(service);
        await using (var harness = await Harness.StartAsync([ProtocolFeatures.Homelab], homelab: service))
        {
            Assert.IsTrue(harness.HelloAcknowledgement.SupportsFeature(ProtocolFeatures.Homelab));
            var state = await harness.ReadUntilAsync<HomelabStateMessage>(MessageTypes.HomelabState);
            Assert.AreEqual("caddy", state.Server.Containers.Single().Name);
        }
        await using var other = await Harness.StartAsync([ProtocolFeatures.StreamDeck], homelab: service);
        Assert.IsFalse(other.HelloAcknowledgement.SupportsFeature(ProtocolFeatures.Homelab));
    }
}
