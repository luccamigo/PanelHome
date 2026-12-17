using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Extensions.DependencyInjection;
using PanelHost.Hosting;
using PanelHost.Protocol;
using PanelHost.Services;
using PanelOS.Windows.Host;
using Harness = PanelHost.Tests.StreamDeckSessionTests.StreamDeckHarness;

namespace PanelHost.Tests;

[TestClass]
public sealed class AudioMixerServiceTests
{
    private readonly FakeBackend _backend = new();
    private readonly ManualTime _time = new();
    private readonly object _lease = new();
    private AudioMixerService _service = null!;

    [TestInitialize]
    public void Initialize() => _service = new(_backend, time: _time);

    [TestCleanup]
    public async Task Cleanup() => await _service.DisposeAsync();

    private Task AttachAsync() => _service.AttachAsync(_lease, CancellationToken.None);
    private Task TickAsync() => _service.TickAsync(CancellationToken.None);
    private AudioMixerStateMessage State => _service.GetState();

    [TestMethod]
    public async Task StateHidesPathsOrdersAppsAndCleansNames()
    {
        _backend.Apps =
        [
            new(CoreAudioMixerBackend.SystemSoundsKey, "Sons do sistema", 100, false, false),
            new(@"c:\users\someone\zeta.exe", "Zeta\u202E\n", 50, true, true),
            new(@"c:\alpha.exe", new string('a', 200), 10, false, false),
        ];
        await AttachAsync();
        Assert.IsTrue(State.Available);
        CollectionAssert.AreEqual(
            new[] { new string('a', 64), "Zeta", "Sons do sistema" }, State.Apps.Select(app => app.Name).ToArray());
        Assert.IsTrue(State.Apps.All(app => AudioMixerProtocolLimits.IsValidId(app.Id)));
        Assert.IsFalse(PanelJson.Serialize(State).Contains("exe"));
        Assert.AreEqual("Mesa", State.Microphone!.Name);
    }

    [TestMethod]
    public async Task TooManyAppsKeepTheOnesPlaying()
    {
        _backend.Apps = Enumerable.Range(0, 40)
            .Select(index => new MixerApp($"k{index}", $"App {index:00}", 10, false, index == 39)).ToList();
        await AttachAsync();
        Assert.AreEqual(AudioMixerProtocolLimits.MaximumApps, State.Apps.Count);
        Assert.IsTrue(State.Apps.Any(app => app.Name == "App 39"));
    }

    [TestMethod]
    public async Task VolumeAndMuteReachOnlyAKnownApp()
    {
        await AttachAsync();
        var id = State.Apps.Single().Id;
        await _service.SetAppVolumeAsync(_lease, id, 30);
        await _service.SetAppMuteAsync(_lease, id, true);
        await _service.SetAppVolumeAsync(_lease, "0000000000000000", 90);
        Assert.AreEqual(30, State.Apps.Single().VolumePercent);
        Assert.IsTrue(State.Apps.Single().IsMuted);
    }

    [TestMethod]
    public async Task UnchangedReadingsPublishNothing()
    {
        await AttachAsync();
        var changes = 0;
        _service.StateChanged += (_, _) => changes++;
        await TickAsync();
        Assert.AreEqual(0, changes);
        _backend.Apps[0] = _backend.Apps[0] with { VolumePercent = 1 };
        await TickAsync();
        Assert.AreEqual(1, changes);
    }

    [TestMethod]
    public async Task NothingIsReadWithoutATablet()
    {
        await TickAsync();
        Assert.AreEqual(0, _backend.Reads);
        await AttachAsync();
        await _service.DetachAsync(_lease);
        var reads = _backend.Reads;
        await TickAsync();
        Assert.AreEqual(reads, _backend.Reads);
    }

    [TestMethod]
    public async Task WindowsAudioFailureIsUnavailableAndRecovers()
    {
        await AttachAsync();
        _backend.FailReads = true;
        await TickAsync();
        Assert.IsFalse(State.Available);
        Assert.AreEqual(0, State.Apps.Count);
        Assert.IsFalse(State.CanSwitchDevices);
        _backend.FailReads = false;
        await TickAsync();
        Assert.IsTrue(State.Available);
    }

    [TestMethod]
    public async Task TalkOpensOnlyWhileHeldAndOnlyInTalkMode()
    {
        await AttachAsync();
        await _service.SetMicrophoneMuteAsync(_lease, true);
        await _service.SetTalkingAsync(_lease, true);
        Assert.IsTrue(_backend.IsMuted("mesa"), "Talk without talk mode must do nothing.");

        await _service.SetMicrophoneMuteAsync(_lease, false);
        await _service.SetTalkModeAsync(_lease, true);
        Assert.IsTrue(State.Microphone is { IsMuted: true, TalkMode: true, Talking: false });
        await _service.SetTalkingAsync(_lease, true);
        Assert.IsTrue(State.Microphone is { IsMuted: false, TalkMode: true, Talking: true });
        await _service.SetTalkingAsync(_lease, false);
        Assert.IsTrue(State.Microphone is { IsMuted: true, TalkMode: true, Talking: false });
        await _service.SetTalkModeAsync(_lease, false);
        Assert.IsTrue(State.Microphone is { IsMuted: true, TalkMode: false });
    }

    [TestMethod]
    public async Task TalkClosesByItselfWhenTheTabletStopsRenewing()
    {
        await StartTalkingAsync();
        _time.Advance(AudioMixerService.TalkLease - TimeSpan.FromMilliseconds(1));
        await TickAsync();
        Assert.IsFalse(_backend.IsMuted("mesa"));
        await _service.SetTalkingAsync(_lease, true);
        _time.Advance(AudioMixerService.TalkLease - TimeSpan.FromMilliseconds(1));
        await TickAsync();
        Assert.IsFalse(_backend.IsMuted("mesa"), "The renewal must extend the hold.");
        _time.Advance(TimeSpan.FromMilliseconds(1));
        await TickAsync();
        Assert.IsTrue(_backend.IsMuted("mesa"));
    }

    [TestMethod]
    public async Task DisconnectClosesTheMicrophoneAndEndsTalkMode()
    {
        await StartTalkingAsync();
        await _service.DetachAsync(_lease);
        Assert.IsTrue(_backend.IsMuted("mesa"));
        await _service.SetTalkingAsync(_lease, true);
        Assert.IsTrue(_backend.IsMuted("mesa"), "A session that ended has no say any more.");
        await AttachAsync();
        Assert.IsFalse(State.Microphone!.TalkMode);
    }

    [TestMethod]
    public async Task DisposeClosesTheMicrophone()
    {
        await StartTalkingAsync();
        await _service.DisposeAsync();
        Assert.IsTrue(_backend.IsMuted("mesa"));
    }

    [TestMethod]
    public async Task FailedMuteIsRetriedEvenAfterTheTabletLeft()
    {
        await StartTalkingAsync();
        _backend.FailMutes = true;
        await _service.DetachAsync(_lease);
        Assert.IsFalse(_backend.IsMuted("mesa"));
        await TickAsync();
        _backend.FailMutes = false;
        await TickAsync();
        Assert.IsTrue(_backend.IsMuted("mesa"));
    }

    [TestMethod]
    public async Task OpeningTheMicrophoneOnThePcEndsTalkMode()
    {
        await AttachAsync();
        await _service.SetTalkModeAsync(_lease, true);
        _backend.Microphones[0] = _backend.Microphones[0] with { IsMuted = false };
        await TickAsync();
        Assert.IsTrue(State.Microphone is { IsMuted: false, TalkMode: false });
        await TickAsync();
        Assert.IsFalse(_backend.IsMuted("mesa"), "The choice made on the PC must stay.");
    }

    [TestMethod]
    public async Task ADifferentDefaultMicrophoneStartsClosedAndTheOldOneCloses()
    {
        await StartTalkingAsync();
        _backend.Muted["fone"] = false;
        _backend.Microphones = [new("fone", "Fone", false)];
        await TickAsync();
        Assert.IsTrue(_backend.IsMuted("mesa"));
        Assert.IsTrue(_backend.IsMuted("fone"));
        Assert.IsTrue(State.Microphone is { Name: "Fone", IsMuted: true, TalkMode: true, Talking: false });
    }

    [TestMethod]
    public async Task CommunicationsMicrophoneFollowsTheSameRule()
    {
        _backend.Microphones.Add(new("fone", "Fone", false));
        await StartTalkingAsync();
        Assert.IsFalse(_backend.IsMuted("fone"));
        await _service.SetTalkingAsync(_lease, false);
        Assert.IsTrue(_backend.IsMuted("mesa") && _backend.IsMuted("fone"));
    }

    [TestMethod]
    public async Task ANewSessionIsNotDisturbedByTheOldOneEnding()
    {
        await StartTalkingAsync();
        var next = new object();
        await _service.AttachAsync(next, CancellationToken.None);
        Assert.IsTrue(_backend.IsMuted("mesa"));
        await _service.SetTalkModeAsync(next, true);
        await _service.SetTalkingAsync(next, true);
        await _service.DetachAsync(_lease);
        Assert.IsFalse(_backend.IsMuted("mesa"));
        Assert.IsTrue(State.Microphone!.Talking);
    }

    [TestMethod]
    public async Task ASessionCancelledBeforeAttachingNeverOwnsTheMixer()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(() => _service.AttachAsync(_lease, cancelled.Token));
        await _service.SetMicrophoneMuteAsync(_lease, true);
        Assert.IsFalse(_backend.IsMuted("mesa"));
    }

    [TestMethod]
    public async Task RefusedDeviceSwitchHidesOnlyTheSwitch()
    {
        await AttachAsync();
        var other = State.Outputs.Single(device => !device.IsDefault).Id;
        await _service.SetDefaultDeviceAsync(_lease, other);
        Assert.AreEqual(other, State.Outputs.Single(device => device.IsDefault).Id);

        _backend.RefuseSwitch = true;
        await _service.SetDefaultDeviceAsync(_lease, State.Outputs.Single(device => !device.IsDefault).Id);
        Assert.IsFalse(State.CanSwitchDevices);
        Assert.IsTrue(State.Available);
        await _service.SetAppVolumeAsync(_lease, State.Apps.Single().Id, 12);
        Assert.AreEqual(12, State.Apps.Single().VolumePercent);
    }

    [TestMethod]
    public async Task ChoosingAnInputKeepsTheMicrophoneMuted()
    {
        _backend.Microphones = [new("fone", "Fone", true)];
        _backend.Muted["mesa"] = false;
        await AttachAsync();
        await _service.SetDefaultDeviceAsync(_lease, State.Inputs.Single().Id);
        Assert.IsTrue(_backend.IsMuted("mesa"));
    }

    [TestMethod]
    public async Task ATalkCommandThatWaitedTooLongOpensNothing()
    {
        await AttachAsync();
        await _service.SetTalkModeAsync(_lease, true);
        var press = _service.NoteRequest();
        _time.Advance(AudioMixerService.TalkLease);
        await _service.SetTalkingAsync(_lease, true, press);
        Assert.IsTrue(_backend.IsMuted("mesa"));
    }

    [TestMethod]
    public async Task IdsOfOneRunMeanNothingToAnother()
    {
        await AttachAsync();
        await using var other = new AudioMixerService(_backend, time: _time);
        await other.AttachAsync(_lease, CancellationToken.None);
        Assert.AreNotEqual(State.Apps.Single().Id, other.GetState().Apps.Single().Id);
    }

    [TestMethod]
    public async Task AHostKilledWhileTalkingClosesTheMicrophoneAtTheNextStart()
    {
        var journal = Path.Combine(Path.GetTempPath(), $"panelos-{Guid.NewGuid():N}", "open.json");
        try
        {
            // Never told to stop, as when the process is killed.
            var killed = new AudioMixerService(_backend, time: _time, journalPath: journal);
            await killed.AttachAsync(_lease, CancellationToken.None);
            await killed.SetTalkModeAsync(_lease, true);
            Assert.IsFalse(File.Exists(journal), "Nothing is open yet.");
            await killed.SetTalkingAsync(_lease, true);
            Assert.IsFalse(_backend.IsMuted("mesa"));
            Assert.IsTrue(File.Exists(journal));

            await using var next = new AudioMixerService(_backend, time: _time, journalPath: journal);
            Assert.IsTrue(await EventuallyAsync(() => _backend.IsMuted("mesa") && !File.Exists(journal)));
            await killed.DisposeAsync();
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(journal)!, recursive: true);
        }
    }

    [TestMethod]
    public async Task ADamagedJournalDoesNotStopTheHost()
    {
        var journal = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(journal, "{broken");
            await using var service = new AudioMixerService(_backend, time: _time, journalPath: journal);
            await service.AttachAsync(_lease, CancellationToken.None);
            Assert.IsTrue(service.GetState().Available);
        }
        finally
        {
            File.Delete(journal);
        }
    }

    [TestMethod]
    public async Task TheStopSignalOfTheControlCenterClosesTheMicrophone()
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(_ => new AudioMixerService(_backend, time: _time));
        using var host = builder.Build();
        var mixer = host.Services.GetRequiredService<AudioMixerService>();
        var run = PanelHostApplication.RunUntilStopSignalAsync(host, CancellationToken.None);
        await mixer.AttachAsync(_lease, CancellationToken.None);
        await mixer.SetTalkModeAsync(_lease, true);
        await mixer.SetTalkingAsync(_lease, true);
        Assert.IsFalse(_backend.IsMuted("mesa"));
        Assert.IsTrue(PanelHostStopSignal.TrySend(Environment.ProcessId));
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(_backend.IsMuted("mesa"));
        Assert.IsFalse(PanelHostStopSignal.TrySend(Environment.ProcessId), "Nobody listens any more.");
    }

    private static async Task<bool> EventuallyAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100 && !condition(); attempt++) await Task.Delay(50);
        return condition();
    }

    [TestMethod]
    public async Task SessionNegotiatesExecutesAndClosesTheMicrophoneOnDisconnect()
    {
        var harness = await Harness.StartAsync([ProtocolFeatures.AudioMixer], audioMixer: _service);
        try
        {
            Assert.IsTrue(harness.HelloAcknowledgement.SupportsFeature(ProtocolFeatures.AudioMixer));
            var state = await UntilAsync(harness, state => state.Available);
            await harness.SendAsync(new CommandMessage
            {
                Command = CommandNames.AudioMixerSessionVolume, TargetId = state.Apps.Single().Id, Value = 7,
            });
            await UntilAsync(harness, state => state.Apps.Single().VolumePercent == 7);
            await harness.SendAsync(new CommandMessage { Command = CommandNames.AudioMixerTalkMode, Enabled = true });
            await harness.SendAsync(new CommandMessage { Command = CommandNames.AudioMixerTalk, Enabled = true });
            await UntilAsync(harness, state => state.Microphone is { Talking: true, IsMuted: false });
        }
        finally
        {
            await harness.DisposeAsync();
        }
        Assert.IsTrue(_backend.IsMuted("mesa"));
    }

    [TestMethod]
    public async Task SessionRejectsMalformedAndUnknownMixerCommands()
    {
        await using var harness = await Harness.StartAsync([ProtocolFeatures.AudioMixer], audioMixer: _service);
        var state = await UntilAsync(harness, state => state.Available);
        var id = state.Apps.Single().Id;
        async Task ExpectAsync(CommandMessage command, string code)
        {
            await harness.SendAsync(command);
            Assert.AreEqual(code, (await harness.ReadUntilAsync<ErrorMessage>(MessageTypes.Error)).Code);
        }
        await ExpectAsync(new() { Command = CommandNames.AudioMixerSessionVolume, TargetId = id, Value = 101 }, ErrorCodes.InvalidMessage);
        await ExpectAsync(new() { Command = CommandNames.AudioMixerSessionVolume, TargetId = id }, ErrorCodes.InvalidMessage);
        await ExpectAsync(new() { Command = CommandNames.AudioMixerSessionMute, TargetId = "../x", Enabled = true }, ErrorCodes.InvalidMessage);
        await ExpectAsync(new() { Command = CommandNames.AudioMixerSetDefault }, ErrorCodes.InvalidMessage);
        await ExpectAsync(new() { Command = CommandNames.AudioMixerTalk }, ErrorCodes.InvalidMessage);
        await ExpectAsync(new() { Command = "audio_mixer.other", Enabled = true }, ErrorCodes.UnknownCommand);
        Assert.AreEqual(50, _backend.Apps.Single().VolumePercent);
    }

    [TestMethod]
    public async Task OldClientGetsNeitherTheFeatureNorTheCommands()
    {
        await using var harness = await Harness.StartAsync([ProtocolFeatures.StreamDeck], audioMixer: _service);
        Assert.IsFalse(harness.HelloAcknowledgement.SupportsFeature(ProtocolFeatures.AudioMixer));
        await harness.SendAsync(new CommandMessage { Command = CommandNames.AudioMixerMicMute, Enabled = true });
        Assert.AreEqual(ErrorCodes.UnknownCommand,
            (await harness.ReadUntilAsync<ErrorMessage>(MessageTypes.Error)).Code);
        Assert.AreEqual(0, _backend.Reads);
    }

    [TestMethod]
    public async Task WifiSessionMixesButNeverSeesOrTouchesTheMicrophone()
    {
        await using var harness = await Harness.StartAsync([ProtocolFeatures.AudioMixer], audioMixer: _service, overWifi: true);
        var state = await UntilAsync(harness, state => state.Available);
        Assert.IsNull(state.Microphone);
        Assert.AreEqual(0, state.Inputs.Count);
        Assert.AreEqual(2, state.Outputs.Count);
        var input = _service.GetState().Inputs.Single().Id;
        var mutes = _backend.Muted.Count;

        foreach (var command in new[]
        {
            new CommandMessage { Command = CommandNames.AudioMixerMicMute, Enabled = false },
            new CommandMessage { Command = CommandNames.AudioMixerMicMute, Enabled = true },
            new CommandMessage { Command = CommandNames.AudioMixerTalkMode, Enabled = true },
            new CommandMessage { Command = CommandNames.AudioMixerTalk, Enabled = true },
            new CommandMessage { Command = CommandNames.AudioMixerSetDefault, TargetId = input },
        })
        {
            await harness.SendAsync(command);
            Assert.AreEqual(ErrorCodes.UnknownCommand,
                (await harness.ReadUntilAsync<ErrorMessage>(MessageTypes.Error)).Code, command.Command);
        }
        Assert.AreEqual(mutes, _backend.Muted.Count);

        await harness.SendAsync(new CommandMessage
        {
            Command = CommandNames.AudioMixerSessionVolume, TargetId = state.Apps.Single().Id, Value = 7,
        });
        await UntilAsync(harness, state => state.Apps.Single().VolumePercent == 7);
        await harness.SendAsync(new CommandMessage
        {
            Command = CommandNames.AudioMixerSetDefault, TargetId = state.Outputs.Single(output => !output.IsDefault).Id,
        });
        await UntilAsync(harness, state => state.Outputs.Single(output => output.IsDefault).Name == "Fone");
    }

    private static async Task<AudioMixerStateMessage> UntilAsync(
        Harness harness, Func<AudioMixerStateMessage, bool> predicate)
    {
        while (true)
        {
            var state = await harness.ReadUntilAsync<AudioMixerStateMessage>(MessageTypes.AudioMixerState);
            if (predicate(state)) return state;
        }
    }

    private async Task StartTalkingAsync()
    {
        await AttachAsync();
        await _service.SetTalkModeAsync(_lease, true);
        await _service.SetTalkingAsync(_lease, true);
        Assert.IsFalse(_backend.IsMuted("mesa"));
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _now = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _now);
        public void Advance(TimeSpan time) => Interlocked.Add(ref _now, time.Ticks);
    }

    private sealed class FakeBackend : IAudioMixerBackend
    {
        public List<MixerApp> Apps { get; set; } = [new(@"c:\music.exe", "Música", 50, false, true)];
        public List<MixerMicrophone> Microphones { get; set; } = [new("mesa", "Mesa", false)];
        public Dictionary<string, bool> Muted { get; } = [];
        public string DefaultOutput { get; private set; } = "caixa";
        public bool FailReads { get; set; }
        public bool FailMutes { get; set; }
        public bool RefuseSwitch { get; set; }
        public int Reads { get; private set; }
        public bool CanSwitchDevices { get; private set; } = true;

        public bool IsMuted(string id) =>
            Microphones.FirstOrDefault(item => item.EndpointId == id)?.IsMuted ?? Muted[id];

        public MixerSnapshot Read()
        {
            if (FailReads) throw new InvalidOperationException("audio service stopped");
            Reads++;
            return new(
                [.. Apps],
                [new("caixa", "Caixa", DefaultOutput == "caixa"), new("fone-saida", "Fone", DefaultOutput == "fone-saida")],
                [new("mesa", "Mesa", true)],
                [.. Microphones]);
        }

        public void SetAppVolume(string key, int volumePercent) =>
            Change(key, app => app with { VolumePercent = volumePercent });

        public void SetAppMute(string key, bool isMuted) => Change(key, app => app with { IsMuted = isMuted });

        public void SetMicrophoneMute(string endpointId, bool isMuted)
        {
            if (isMuted && FailMutes) throw new InvalidOperationException("device busy");
            Muted[endpointId] = isMuted;
            var index = Microphones.FindIndex(item => item.EndpointId == endpointId);
            if (index >= 0) Microphones[index] = Microphones[index] with { IsMuted = isMuted };
        }

        public void SetDefaultDevice(string endpointId)
        {
            if (endpointId == "mesa") return;
            if (RefuseSwitch)
            {
                CanSwitchDevices = false;
                throw new InvalidOperationException("refused");
            }
            DefaultOutput = endpointId;
        }

        private void Change(string key, Func<MixerApp, MixerApp> change)
        {
            var index = Apps.FindIndex(app => app.Key == key);
            Apps[index] = change(Apps[index]);
        }
    }
}
