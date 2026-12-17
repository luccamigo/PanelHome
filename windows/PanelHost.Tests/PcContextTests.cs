using Microsoft.VisualStudio.TestTools.UnitTesting;
using PanelHost.Protocol;
using PanelHost.Services;
using PanelOS.Windows.StreamDeck;
using Harness = PanelHost.Tests.StreamDeckSessionTests.StreamDeckHarness;

namespace PanelHost.Tests;

[TestClass]
public sealed class PcContextTests
{
    private const string Cs2 = @"C:\Steam\steamapps\common\cs2\cs2.exe";
    private const string Editor = @"C:\Programs\Code.exe";
    private const string Discord = @"C:\Users\x\AppData\Local\Discord\app-1\Discord.exe";

    private sealed class FakeSource : IPcContextSource
    {
        public Dictionary<int, string> Running { get; } = new() { [1] = Cs2, [2] = Editor };
        public int Front { get; set; } = 2;
        public HashSet<string> Known { get; } = new(StringComparer.OrdinalIgnoreCase) { Cs2.ToUpperInvariant() };
        public List<MicrophoneUse> InUse { get; } = [];
        public ForegroundProgram? Foreground() => PathOf(Front) is { } path ? new(Front, path) : null;
        public string? PathOf(int pid) => Running.GetValueOrDefault(pid);
        public IReadOnlySet<string> Games() => Known;
        public IReadOnlyList<MicrophoneUse> Microphones() => InUse;
        public string TitleOf(string path) => Path.GetFileNameWithoutExtension(path);
    }

    private readonly FakeSource _source = new();

    private PcContextStateMessage Read() => new PcContextService(_source).Read();

    [TestMethod]
    public void A_game_stays_open_behind_another_window_until_it_closes()
    {
        var service = new PcContextService(_source);
        Assert.IsNull(service.Read().Game);
        _source.Front = 1;
        Assert.AreEqual("cs2", service.Read().Game);
        _source.Front = 2;
        Assert.AreEqual("cs2", service.Read().Game);
        _source.Running.Remove(1);
        Assert.IsNull(service.Read().Game);
    }

    [TestMethod]
    public void A_reused_process_number_is_not_the_game()
    {
        var service = new PcContextService(_source);
        _source.Front = 1;
        service.Read();
        _source.Front = 2;
        _source.Running[1] = Editor;
        Assert.IsNull(service.Read().Game);
    }

    [TestMethod]
    public void A_launcher_listed_by_Windows_is_not_a_game()
    {
        _source.Front = 1;
        foreach (var path in new[] { @"C:\Riot\LeagueClientUx.exe", @"C:\EA\EALauncher.exe" })
        {
            _source.Running[1] = path;
            _source.Known.Add(path);
            Assert.IsNull(Read().Game, path);
        }
    }

    [TestMethod]
    public void A_call_is_a_known_program_that_holds_the_microphone_for_a_while()
    {
        var now = DateTimeOffset.UtcNow;
        _source.InUse.Add(new(Discord, now.AddSeconds(-2)));
        Assert.IsNull(Read().Call);
        _source.InUse[0] = new(Discord, now.AddSeconds(-30));
        Assert.AreEqual("Discord", Read().Call);
        _source.InUse[0] = new("5319275A.WhatsAppDesktop_cv1g1gvanyjgm", now.AddSeconds(-30));
        Assert.AreEqual("WhatsApp", Read().Call);
    }

    [TestMethod]
    public void Games_and_assistants_that_listen_all_day_are_not_calls()
    {
        foreach (var program in new[] { Cs2, @"C:\x\GLaSSIST.exe", @"C:\x\python.exe", "OpenAI.Codex_2p2nqsd0c76g0" })
            _source.InUse.Add(new(program, DateTimeOffset.UtcNow.AddHours(-1)));
        Assert.IsNull(Read().Call);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [TestMethod]
    public void The_page_of_a_program_survives_a_look_at_another_window()
    {
        var clock = new Clock();
        var page = new StreamDeckPage { Id = "page-code", Program = "code.EXE" };
        var service = new PcContextService(_source, clock, () => [new() { Id = "page-1" }, page]);
        var state = service.Read();
        Assert.AreEqual("page-code", state.Page);
        Assert.AreEqual("Code", state.Program);
        _source.Front = 1;
        clock.Now += TimeSpan.FromSeconds(5);
        Assert.AreEqual("page-code", service.Read().Page);
        clock.Now += TimeSpan.FromSeconds(5);
        state = service.Read();
        Assert.IsNull(state.Page);
        Assert.IsNull(state.Program);
        Assert.AreEqual("cs2", state.Game);
    }

    [TestMethod]
    public void Closing_the_program_or_unlinking_the_page_ends_it_at_once()
    {
        var page = new StreamDeckPage { Id = "page-code", Program = "Code.exe" };
        var service = new PcContextService(_source, pages: () => [page]);
        Assert.AreEqual("page-code", service.Read().Page);
        page.Program = null;
        Assert.IsNull(service.Read().Page);
        page.Program = "Code.exe";
        Assert.AreEqual("page-code", service.Read().Page);
        _source.Front = 1;
        _source.Running.Remove(2);
        Assert.IsNull(service.Read().Page);
    }

    [TestMethod]
    public void The_real_source_reads_this_PC_without_failing()
    {
        var source = new WindowsPcContextSource();
        Assert.IsNotNull(source.Games());
        Assert.IsNotNull(source.Microphones());
        Assert.IsTrue(File.Exists(source.PathOf(Environment.ProcessId)));
        Assert.IsNull(source.PathOf(0));
        Assert.AreEqual("missing", source.TitleOf(@"C:\none\missing.exe"));
        new PcContextService(source).Read();
    }

    [TestMethod]
    public async Task Session_sends_it_only_to_a_tablet_that_asked_for_it()
    {
        _source.Front = 1;
        await using (var harness = await Harness.StartAsync([ProtocolFeatures.PcContext], pcContext: new(_source)))
        {
            Assert.IsTrue(harness.HelloAcknowledgement.SupportsFeature(ProtocolFeatures.PcContext));
            Assert.AreEqual("cs2", (await harness.ReadUntilAsync<PcContextStateMessage>(MessageTypes.PcContextState)).Game);
            _source.Running.Remove(1);
            Assert.IsNull((await harness.ReadUntilAsync<PcContextStateMessage>(MessageTypes.PcContextState)).Game);
        }
        await using var other = await Harness.StartAsync([ProtocolFeatures.StreamDeck], pcContext: new(_source));
        Assert.IsFalse(other.HelloAcknowledgement.SupportsFeature(ProtocolFeatures.PcContext));
    }
}
