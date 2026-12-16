using Microsoft.VisualStudio.TestTools.UnitTesting;
using PanelHost.Protocol;
using PanelHost.Services;
using Harness = PanelHost.Tests.StreamDeckSessionTests.StreamDeckHarness;

namespace PanelHost.Tests;

/// <summary>What must hold, in real time, when Windows audio hangs or fails.</summary>
[TestClass]
public sealed class AudioMixerStuckAudioTests
{
    private readonly StuckBackend _backend = new();
    private AudioMixerService _service = null!;

    [TestInitialize]
    public void Initialize() => _service = new(_backend);

    [TestCleanup]
    public async Task Cleanup()
    {
        _backend.Release();
        await _service.DisposeAsync();
    }

    private async Task TalkAsync()
    {
        await _service.AttachAsync(this, CancellationToken.None);
        await _service.SetTalkModeAsync(this, true);
        await _service.SetTalkingAsync(this, true);
        Assert.IsFalse(_backend.IsMuted("a"));
    }

    private static async Task<bool> WithinAsync(Task task, int seconds) =>
        await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(seconds))) == task;

    [TestMethod]
    public async Task TheDeadlineClosesTheMicrophoneDuringAStuckReading()
    {
        await TalkAsync();
        _backend.HangReads = true;
        await Task.Delay(4000);
        Assert.IsTrue(_backend.IsMuted("a"));
    }

    [TestMethod]
    public async Task ReleasingClosesTheMicrophoneDuringAStuckReadingAndNothingReopensIt()
    {
        await TalkAsync();
        var waitingPress = _service.NoteRequest();
        _backend.HangReads = true;
        var stuck = _service.SetAppMuteAsync(this, "none", true);
        await Task.Delay(100);
        var press = _service.SetTalkingAsync(this, true, waitingPress);
        var release = _service.SetTalkingAsync(this, false);
        await AssertClosesAtOnceAsync();
        _backend.Release();
        await Task.WhenAll(stuck, press, release);
        Assert.AreEqual(1, _backend.Openings, "A press from before the release must not reopen.");
        Assert.IsTrue(_backend.IsMuted("a"));
        await _service.SetTalkingAsync(this, true);
        Assert.IsFalse(_backend.IsMuted("a"), "A new press must work.");
    }

    [TestMethod]
    public async Task ReleasingDuringASlowOpeningEndsMuted()
    {
        await _service.AttachAsync(this, CancellationToken.None);
        await _service.SetTalkModeAsync(this, true);
        _backend.HangOpenings = true;
        var press = _service.SetTalkingAsync(this, true);
        await Task.Delay(100);
        var release = _service.SetTalkingAsync(this, false);
        await Task.Delay(200);
        _backend.Release();
        await Task.WhenAll(press, release);
        Assert.AreEqual(1, _backend.Openings);
        Assert.IsTrue(_backend.IsMuted("a"));
    }

    [DataTestMethod]
    [DataRow(CommandNames.AudioMixerTalk, false)]
    [DataRow(CommandNames.AudioMixerTalkMode, false)]
    [DataRow(CommandNames.AudioMixerMicMute, true)]
    public async Task TheSessionClosesTheMicrophonePastAStuckAndFullQueue(string closing, bool enabled)
    {
        await using var harness = await Harness.StartAsync([ProtocolFeatures.AudioMixer], audioMixer: _service);
        var state = await harness.ReadUntilAsync<AudioMixerStateMessage>(MessageTypes.AudioMixerState);
        while (!state.Available)
            state = await harness.ReadUntilAsync<AudioMixerStateMessage>(MessageTypes.AudioMixerState);
        await harness.SendAsync(new CommandMessage { Command = CommandNames.AudioMixerTalkMode, Enabled = true });
        await harness.SendAsync(new CommandMessage { Command = CommandNames.AudioMixerTalk, Enabled = true });
        while (state.Microphone is not { Talking: true })
            state = await harness.ReadUntilAsync<AudioMixerStateMessage>(MessageTypes.AudioMixerState);
        _backend.HangReads = true;
        for (var index = 0; index < 100; index++)
        {
            // The renewals in between would reopen the microphone if they survived the release.
            await harness.SendAsync(index % 2 == 0
                ? new CommandMessage
                {
                    Command = index % 4 == 0 ? CommandNames.AudioMixerTalk : CommandNames.AudioMixerTalkMode, Enabled = true,
                }
                : new CommandMessage
                {
                    Command = CommandNames.AudioMixerSessionMute, TargetId = state.Apps.Single().Id, Enabled = true,
                });
        }
        await harness.SendAsync(new CommandMessage { Command = closing, Enabled = enabled });
        await AssertClosesAtOnceAsync();
        _backend.Release();
        await Task.Delay(500);
        Assert.AreEqual(1, _backend.Openings);
        Assert.IsTrue(_backend.IsMuted("a"));
        // A release keeps the mode; leaving it or muting ends it, although the queue dropped the command.
        var staysInMode = closing == CommandNames.AudioMixerTalk;
        Assert.AreEqual(staysInMode, _service.GetState().Microphone!.TalkMode);
        await harness.SendAsync(new CommandMessage { Command = CommandNames.AudioMixerTalk, Enabled = true });
        await Task.Delay(300);
        Assert.AreEqual(staysInMode, !_backend.IsMuted("a"));
    }

    [TestMethod]
    public async Task APlainMuteWorksPastAStuckQueueAndAnOlderUnmuteDoesNotUndoIt()
    {
        await using var harness = await Harness.StartAsync([ProtocolFeatures.AudioMixer], audioMixer: _service);
        var state = await harness.ReadUntilAsync<AudioMixerStateMessage>(MessageTypes.AudioMixerState);
        while (!state.Available)
            state = await harness.ReadUntilAsync<AudioMixerStateMessage>(MessageTypes.AudioMixerState);
        Assert.IsFalse(_backend.IsMuted("a"));
        _backend.HangReads = true;
        for (var index = 0; index < 100; index++)
            await harness.SendAsync(new CommandMessage { Command = CommandNames.AudioMixerMicMute, Enabled = false });
        await harness.SendAsync(new CommandMessage { Command = CommandNames.AudioMixerMicMute, Enabled = true });
        await AssertClosesAtOnceAsync();
        var openings = _backend.Openings;
        _backend.Release();
        await Task.Delay(500);
        Assert.AreEqual(openings, _backend.Openings);
        Assert.IsTrue(_backend.IsMuted("a"));
    }

    [DataTestMethod]
    [DataRow("deadline")]
    [DataRow("detach")]
    [DataRow("dispose")]
    [DataRow("plain mute")]
    public async Task AnOpeningThatEndsLateIsClosedAgain(string ending)
    {
        await _service.AttachAsync(this, CancellationToken.None);
        var plain = ending == "plain mute";
        if (!plain) await _service.SetTalkModeAsync(this, true);
        _backend.HangOpenings = true;
        var opening = plain ? _service.SetMicrophoneMuteAsync(this, false) : _service.SetTalkingAsync(this, true);
        await Task.Delay(100);
        var closing = Task.CompletedTask;
        if (ending == "deadline") await Task.Delay(3500);
        else if (ending == "detach") await _service.DetachAsync(this);
        else if (ending == "dispose") await _service.DisposeAsync();
        else closing = _service.SetMicrophoneMuteAsync(this, true);
        await Task.Delay(200);
        _backend.Release();
        await Task.WhenAll(opening, closing);
        Assert.AreEqual(1, _backend.Openings);
        Assert.IsTrue(_backend.IsMuted("a"));
    }

    [TestMethod]
    public async Task AMuteRightAfterAFailedReadingStillWorks()
    {
        await _service.AttachAsync(this, CancellationToken.None);
        _backend.FailReads = true;
        await _service.SetAppMuteAsync(this, "none", true);
        Assert.IsFalse(_service.GetState().Available);
        _backend.FailReads = false;
        await _service.SetMicrophoneMuteAsync(this, true);
        Assert.IsTrue(_backend.IsMuted("a"));
    }

    [TestMethod]
    public async Task ShutdownRetriesARefusedMute()
    {
        await TalkAsync();
        _backend.RefuseMuteOf = "a";
        var disposing = _service.DisposeAsync().AsTask();
        await Task.Delay(300);
        _backend.RefuseMuteOf = null;
        await disposing;
        Assert.IsTrue(_backend.IsMuted("a"));
    }

    /// <summary>Far below the 2.5 s deadline, which must not be what closes it.</summary>
    private async Task AssertClosesAtOnceAsync()
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!_backend.IsMuted("a") && waited.ElapsedMilliseconds < 1000) await Task.Delay(10);
        Assert.IsTrue(_backend.IsMuted("a"));
    }

    [TestMethod]
    public async Task DetachReturnsEvenWhenTheMuteHangs()
    {
        await TalkAsync();
        _backend.HangMutes = true;
        Assert.IsTrue(await WithinAsync(_service.DetachAsync(this), 7));
        _backend.Release();
        await Task.Delay(1500);
        Assert.IsTrue(_backend.IsMuted("a"), "The pending mute must still happen.");
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TheSessionEndsDuringAStuckReading(bool duringCommand)
    {
        _backend.HangReads = !duringCommand;
        var harness = await Harness.StartAsync([ProtocolFeatures.AudioMixer], audioMixer: _service);
        if (duringCommand)
        {
            await harness.ReadUntilAsync<AudioMixerStateMessage>(MessageTypes.AudioMixerState);
            _backend.HangReads = true;
            await harness.SendAsync(new CommandMessage { Command = CommandNames.AudioMixerTalkMode, Enabled = true });
        }
        await Task.Delay(300);
        harness._client.Client.Close();
        Assert.IsTrue(await WithinAsync(harness._sessionTask, 7));
    }

    [TestMethod]
    public async Task AFailingSwitchCheckNeitherEndsTheSessionNorKeepsTheMicrophoneOpen()
    {
        _backend.SwitchCheckThrows = true;
        await using (var harness = await Harness.StartAsync([ProtocolFeatures.AudioMixer], audioMixer: _service))
        {
            var state = await harness.ReadUntilAsync<AudioMixerStateMessage>(MessageTypes.AudioMixerState);
            while (!state.Available)
                state = await harness.ReadUntilAsync<AudioMixerStateMessage>(MessageTypes.AudioMixerState);
            Assert.IsFalse(state.CanSwitchDevices);
            Assert.IsFalse(await WithinAsync(harness._sessionTask, 2));
        }
        await TalkAsync();
        await Task.Delay(4000);
        Assert.IsTrue(_backend.IsMuted("a"));
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ACommandWithoutANameIsAnsweredAndTheSessionStays(bool mixer)
    {
        await using var harness = await Harness.StartAsync(
            mixer ? [ProtocolFeatures.AudioMixer] : [], audioMixer: _service);
        await harness._writer.WriteAsync("{\"type\":\"command\",\"command\":null}\n");
        await harness._writer.FlushAsync();
        Assert.AreEqual(ErrorCodes.InvalidMessage,
            (await harness.ReadUntilAsync<ErrorMessage>(MessageTypes.Error)).Code);
        Assert.IsFalse(harness._sessionTask.IsCompleted);
    }

    [TestMethod]
    public async Task OneRefusedMuteDoesNotKeepTheOtherMicrophoneOpenAndIsRetried()
    {
        _backend.Add("b");
        _backend.RefuseMuteOf = "a";
        await _service.AttachAsync(this, CancellationToken.None);
        await _service.SetMicrophoneMuteAsync(this, true);
        Assert.IsTrue(_backend.IsMuted("b"));
        Assert.IsFalse(_backend.IsMuted("a"));
        _backend.RefuseMuteOf = null;
        await Task.Delay(2500);
        Assert.IsTrue(_backend.IsMuted("a"));
    }

    [TestMethod]
    public async Task AFloodOfSlowCommandsDoesNotHoldTheMicrophone()
    {
        _backend.ReadDelay = 20;
        await using var harness = await Harness.StartAsync([ProtocolFeatures.AudioMixer], audioMixer: _service);
        var state = await harness.ReadUntilAsync<AudioMixerStateMessage>(MessageTypes.AudioMixerState);
        while (!state.Available)
            state = await harness.ReadUntilAsync<AudioMixerStateMessage>(MessageTypes.AudioMixerState);
        await harness.SendAsync(new CommandMessage { Command = CommandNames.AudioMixerTalkMode, Enabled = true });
        await harness.SendAsync(new CommandMessage { Command = CommandNames.AudioMixerTalk, Enabled = true });
        for (var index = 0; index < 300; index++)
        {
            await harness.SendAsync(new CommandMessage
            {
                Command = CommandNames.AudioMixerSessionMute, TargetId = state.Apps.Single().Id, Enabled = index % 2 == 0,
            });
        }
        await harness.SendAsync(new CommandMessage { Command = CommandNames.AudioMixerTalk, Enabled = false });
        await Task.Delay(4000);
        Assert.IsTrue(_backend.IsMuted("a"));
    }

    private sealed class StuckBackend : IAudioMixerBackend
    {
        private readonly ManualResetEventSlim _released = new(false);
        private readonly Dictionary<string, bool> _muted = new() { ["a"] = false };
        public volatile bool HangReads;
        public volatile bool FailReads;
        public volatile bool HangMutes;
        public volatile bool HangOpenings;
        public volatile int Openings;
        public volatile bool SwitchCheckThrows;
        public volatile string? RefuseMuteOf;
        public volatile int ReadDelay;

        public bool CanSwitchDevices => SwitchCheckThrows ? throw new UnauthorizedAccessException() : true;

        public void Release() => _released.Set();

        public void Add(string id)
        {
            lock (_muted) _muted[id] = false;
        }

        public bool IsMuted(string id)
        {
            lock (_muted) return _muted[id];
        }

        public MixerSnapshot Read()
        {
            if (HangReads) _released.Wait();
            if (FailReads) throw new InvalidOperationException("audio service stopped");
            if (ReadDelay > 0) Thread.Sleep(ReadDelay);
            lock (_muted)
                return new([new("k", "x", 5, false, true)], [], [],
                    [.. _muted.Select(item => new MixerMicrophone(item.Key, item.Key, item.Value))]);
        }

        public void SetAppVolume(string key, int volumePercent)
        {
        }

        public void SetAppMute(string key, bool isMuted)
        {
        }

        public void SetMicrophoneMute(string endpointId, bool isMuted)
        {
            if (isMuted ? HangMutes : HangOpenings) _released.Wait();
            if (!isMuted) Interlocked.Increment(ref Openings);
            if (isMuted && endpointId == RefuseMuteOf) throw new InvalidOperationException("device busy");
            lock (_muted) _muted[endpointId] = isMuted;
        }

        public void SetDefaultDevice(string endpointId)
        {
        }
    }
}
