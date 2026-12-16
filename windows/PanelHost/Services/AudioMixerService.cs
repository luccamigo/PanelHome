using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PanelHost.Protocol;

namespace PanelHost.Services;

/// <summary>One program, whatever its number of audio sessions. <c>Key</c> never leaves the PC.</summary>
internal sealed record MixerApp(string Key, string Name, int VolumePercent, bool IsMuted, bool IsPlaying);

internal sealed record MixerDevice(string EndpointId, string Name, bool IsDefault);

internal sealed record MixerMicrophone(string EndpointId, string Name, bool IsMuted);

/// <param name="Microphones">Default microphone first, then the communications one when it is another device.</param>
internal sealed record MixerSnapshot(
    IReadOnlyList<MixerApp> Apps,
    IReadOnlyList<MixerDevice> Outputs,
    IReadOnlyList<MixerDevice> Inputs,
    IReadOnlyList<MixerMicrophone> Microphones);

/// <summary>Windows audio as the mixer needs it. Calls are synchronous and may throw.</summary>
internal interface IAudioMixerBackend
{
    /// <summary>Turns false for good when Windows refuses to switch devices.</summary>
    bool CanSwitchDevices { get; }

    MixerSnapshot Read();

    void SetAppVolume(string key, int volumePercent);

    void SetAppMute(string key, bool isMuted);

    void SetMicrophoneMute(string endpointId, bool isMuted);

    void SetDefaultDevice(string endpointId);
}

/// <summary>When a request to open the microphone or to enter talk mode arrived, and after how many closings.</summary>
internal readonly record struct MicrophoneRequest(long ReceivedAt, long Releases, long Mutes, long ModeExits);

/// <summary>
/// Per-app volume, microphone and default devices for the attached tablet.
/// </summary>
/// <remarks>
/// Windows is only read while a tablet that asked for the mixer is attached.
/// The safety rule of "hold to talk" lives here and not in the tablet: every
/// microphone this class opens is written down first, also on disk, and is
/// muted again when the button is released, when the tablet stops renewing the
/// hold, when it disconnects, when the host shuts down or, after a crash, when
/// the host starts again. A mute that fails is retried until Windows accepts it.
/// <para>
/// Windows audio calls are synchronous and may hang. <c>_gate</c> serializes
/// them and is held meanwhile; <c>_sync</c> guards the microphone rules, is
/// never held during a call, and each mute runs on its own, so that a stuck
/// reading cannot keep a microphone open.
/// </para>
/// </remarks>
internal sealed class AudioMixerService : IAsyncDisposable
{
    internal static readonly TimeSpan TalkLease = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TalkWatchInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DetachTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(2);
    private static readonly MixerSnapshot EmptySnapshot = new([], [], [], []);

    private readonly IAudioMixerBackend _backend;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly string? _journalPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly byte[] _idKey = RandomNumberGenerator.GetBytes(32);

    // Guarded by _sync.

    /// <summary>Microphones "hold to talk" opened, or should have muted: they must end up muted.</summary>
    private readonly HashSet<string> _mustMute = new(StringComparer.Ordinal);

    /// <summary>Default microphones the current talk mode already took over.</summary>
    private readonly HashSet<string> _held = new(StringComparer.Ordinal);

    /// <summary>Mutes still running, at most one per microphone.</summary>
    private readonly Dictionary<string, Task> _muting = new(StringComparer.Ordinal);

    private object? _owner;
    private bool _talkMode;
    private bool _talking;
    private long _talkRenewedAt;

    /// <summary>Counts releases: a press that arrived before the last one opens nothing.</summary>
    private long _releases;

    /// <summary>Counts plain mutes: an unmute that arrived before the last one opens nothing.</summary>
    private long _mutes;

    /// <summary>Counts exits from talk mode: an entry that arrived before the last one is ignored.</summary>
    private long _modeExits;

    /// <summary>Odd while an opening runs, even otherwise: a mute that overlapped one does not count.</summary>
    private long _openings;

    /// <summary>Changes with every microphone action: tells whether a reading is already old.</summary>
    private long _microphoneChanges;
    private Task? _loops;
    private bool _disposed;

    // Guarded by _gate.
    private bool _available;
    private bool _failureLogged;
    private volatile MixerSnapshot _snapshot = EmptySnapshot;
    private AudioMixerStateMessage _state = new();
    private string _published = string.Empty;

    /// <param name="journalPath">Where the open microphones are written down; null keeps them in memory only.</param>
    public AudioMixerService(
        IAudioMixerBackend backend,
        ILogger<AudioMixerService>? logger = null,
        TimeProvider? time = null,
        string? journalPath = null)
    {
        _backend = backend;
        _logger = logger ?? NullLogger<AudioMixerService>.Instance;
        _time = time ?? TimeProvider.System;
        _journalPath = journalPath;
        RecoverMicrophones();
    }

    public event EventHandler? StateChanged;

    public AudioMixerStateMessage GetState() => Volatile.Read(ref _state);

    /// <summary>Marks the moment a request to open the microphone arrived.</summary>
    public MicrophoneRequest NoteRequest()
    {
        lock (_sync) return new(_time.GetTimestamp(), _releases, _mutes, _modeExits);
    }

    /// <summary>Hands the mixer to one session. A previous session loses it, and its talk mode ends.</summary>
    public Task AttachAsync(object lease, CancellationToken cancellationToken) =>
        // A stuck Windows call is left behind when the session ends.
        Task.Run(() => AttachCoreAsync(lease, cancellationToken), cancellationToken).WaitAsync(cancellationToken);

    private async Task AttachCoreAsync(object lease, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            lock (_sync)
            {
                // A session that ended while waiting has already detached and must not come back.
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);
                EndTalkMode();
                _owner = lease;
                StartLoops();
            }
            await MuteAllAsync();
            await RefreshAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Ends the session's hold on the mixer, closing the microphone. Never waits for the gate.</summary>
    public async Task DetachAsync(object lease)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(_owner, lease)) return;
            _owner = null;
            EndTalkMode();
        }
        try
        {
            await MuteAllAsync().WaitAsync(DetachTimeout);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Windows audio is not answering; the microphone mute is still pending");
        }
    }

    public Task SetAppVolumeAsync(object lease, string id, int volumePercent) => RunAsync(lease, "volume", () =>
    {
        if (FindApp(id) is not { } app) return Task.CompletedTask;
        _backend.SetAppVolume(app.Key, volumePercent);
        // A dragged slider sends many of these: the poll loop does the full reading.
        _snapshot = _snapshot with
        {
            Apps = [.. _snapshot.Apps.Select(item => item == app ? item with { VolumePercent = volumePercent } : item)],
        };
        Publish();
        return Task.CompletedTask;
    }, refresh: false);

    public Task SetAppMuteAsync(object lease, string id, bool isMuted) => RunAsync(lease, "mute", () =>
    {
        if (FindApp(id) is { } app) _backend.SetAppMute(app.Key, isMuted);
        return Task.CompletedTask;
    });

    public Task SetDefaultDeviceAsync(object lease, string id) => RunAsync(lease, "device", () =>
    {
        if (!CanSwitchDevices()) return Task.CompletedTask;
        bool Matches(MixerDevice device) => OpaqueId(device.EndpointId) == id;
        var input = _snapshot.Inputs.FirstOrDefault(Matches);
        // Muted stays muted: another input must not open the microphone by itself.
        if (input is not null && _snapshot.Microphones.Count > 0 && _snapshot.Microphones.All(item => item.IsMuted))
            _backend.SetMicrophoneMute(input.EndpointId, true);
        if ((input ?? _snapshot.Outputs.FirstOrDefault(Matches)) is { } device)
            _backend.SetDefaultDevice(device.EndpointId);
        return Task.CompletedTask;
    });

    /// <summary>Plain mute and unmute. It also leaves talk mode, whose rule it would contradict.</summary>
    /// <param name="request">When an unmute arrived: one that was muted since opens nothing.</param>
    public Task SetMicrophoneMuteAsync(object lease, bool isMuted, MicrophoneRequest? request = null)
    {
        if (isMuted)
        {
            MuteNow(lease);
            return SettleMuteAsync(lease);
        }
        var noted = request ?? NoteRequest();
        return RunAsync(lease, "microphone", async () =>
        {
            var ids = MicrophoneIds();
            lock (_sync) EndTalkMode();
            await MuteAllAsync();
            lock (_sync)
            {
                if (noted.Mutes != _mutes || !ReferenceEquals(_owner, lease)) return;
                _mustMute.ExceptWith(ids);
                SaveJournal();
                _openings++;
            }
            foreach (var id in ids)
            {
                lock (_sync) if (noted.Mutes != _mutes) break;
                TryOpen(id);
            }
            lock (_sync) _openings++;
            // Only does something when a mute arrived meanwhile.
            await MuteAllAsync();
        });
    }

    /// <summary>
    /// Mutes at once: waits neither for the gate nor for Windows, and cancels
    /// the openings still waiting for their turn.
    /// </summary>
    public void MuteNow(object lease)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(_owner, lease)) return;
            _mutes++;
            _releases++;
            _modeExits++;
            MustMuteAll();
        }
        _ = MuteAllAsync();
    }

    /// <summary>Follows <see cref="MuteNow"/> with a new reading, so that the tablet sees the result.</summary>
    public Task SettleMuteAsync(object lease) => RunAsync(lease, "microphone", () =>
    {
        // Again, because MuteNow knew no microphone if the last reading had failed.
        if (_snapshot.Microphones.Count == 0) _snapshot = _backend.Read();
        lock (_sync) MustMuteAll();
        return MuteAllAsync();
    });

    /// <summary>Needs the lock, and <see cref="MuteAllAsync"/> afterwards.</summary>
    private void MustMuteAll()
    {
        EndTalkMode();
        _mustMute.UnionWith(MicrophoneIds());
        SaveJournal();
    }

    private string[] MicrophoneIds() => [.. _snapshot.Microphones.Select(microphone => microphone.EndpointId)];

    /// <summary>Turning it on mutes the microphone; turning it off leaves it muted.</summary>
    /// <param name="request">When the entry arrived: one that was left since is ignored.</param>
    public Task SetTalkModeAsync(object lease, bool enabled, MicrophoneRequest? request = null)
    {
        if (!enabled)
        {
            LeaveTalkMode(lease);
            return SettleTalkAsync(lease);
        }
        var noted = request ?? NoteRequest();
        return RunAsync(lease, "talk mode", async () =>
        {
            lock (_sync)
            {
                // The refresh that follows takes over, and mutes, every default microphone.
                if (ReferenceEquals(_owner, lease) && noted.ModeExits == _modeExits && _snapshot.Microphones.Count > 0)
                    _talkMode = true;
            }
            await MuteAllAsync();
        });
    }

    /// <summary>Like <see cref="StopTalking"/>, and no later press opens anything until the mode is chosen again.</summary>
    public void LeaveTalkMode(object lease)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(_owner, lease)) return;
            _releases++;
            _modeExits++;
            EndTalkMode();
        }
        _ = MuteAllAsync();
    }

    /// <summary>Opens the microphone for a short lease. The tablet repeats the command while the button is held.</summary>
    /// <param name="press">When the press arrived: one that waited too long, or was released since, opens nothing.</param>
    public Task SetTalkingAsync(object lease, bool talking, MicrophoneRequest? press = null)
    {
        if (!talking)
        {
            StopTalking(lease);
            return SettleTalkAsync(lease);
        }
        var noted = press ?? NoteRequest();
        return RunAsync(lease, "talk", async () =>
        {
            Open(lease, noted);
            // Does nothing while the button is held. After an opening that
            // ended late, it closes what that opening left behind.
            await MuteAllAsync();
        });
    }

    /// <summary>
    /// Closes a held microphone at once: waits neither for the gate nor for
    /// Windows, and cancels the presses still waiting for their turn.
    /// </summary>
    public void StopTalking(object lease)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(_owner, lease)) return;
            _releases++;
            Close();
        }
        _ = MuteAllAsync();
    }

    /// <summary>Tells the tablet how a release ended.</summary>
    public Task SettleTalkAsync(object lease) => RunAsync(lease, "talk", MuteAllAsync);

    private void Open(object lease, MicrophoneRequest press)
    {
        var ids = MicrophoneIds();
        lock (_sync)
        {
            if (!ReferenceEquals(_owner, lease) || !_talkMode) return;
            if (press.Releases != _releases || _time.GetElapsedTime(press.ReceivedAt) >= TalkLease) return;
            _talkRenewedAt = press.ReceivedAt;
            if (_talking) return;
            _talking = true;
            _openings++;
            // Written down before opening: a failure half way still ends muted.
            _mustMute.UnionWith(ids);
            SaveJournal();
        }
        foreach (var id in ids)
        {
            lock (_sync) if (!_talking) break;
            TryOpen(id);
        }
        lock (_sync) _openings++;
    }

    private void TryOpen(string endpointId)
    {
        try
        {
            _backend.SetMicrophoneMute(endpointId, false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning("Microphone could not be opened: {Error}", Describe(exception));
        }
        lock (_sync) _microphoneChanges++;
    }

    /// <summary>Runs one command away from the caller's thread, if the session still owns the mixer.</summary>
    private Task RunAsync(object lease, string operation, Func<Task> action, bool refresh = true) => Task.Run(async () =>
    {
        await _gate.WaitAsync();
        try
        {
            if (!Owns(lease)) return;
            try
            {
                await action();
            }
            catch (Exception exception)
            {
                // A device unplugged half way is normal; the next reading tells the tablet the truth.
                _logger.LogWarning("Audio mixer {Operation} failed with {Error}", operation, Describe(exception));
            }
            if (refresh && Owns(lease)) await RefreshAsync();
        }
        finally
        {
            _gate.Release();
        }
    });

    private bool Owns(object lease)
    {
        lock (_sync) return ReferenceEquals(_owner, lease);
    }

    /// <summary>Needs the lock.</summary>
    private void StartLoops() => _loops ??= Task.WhenAll(
        Task.Run(() => LoopAsync(() => IsTalking() ? TalkWatchInterval : PollInterval, () =>
        {
            // Not awaited: one stuck mute must not stop the watch.
            _ = WatchAsync();
            return Task.CompletedTask;
        })),
        Task.Run(() => LoopAsync(() => PollInterval, () => PollAsync(_lifetime.Token))));

    private async Task LoopAsync(Func<TimeSpan> interval, Func<Task> turn)
    {
        while (!_lifetime.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval(), _lifetime.Token);
                await turn();
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                // The microphone depends on these loops: they never end early.
                _logger.LogWarning("Audio mixer loop failed with {Error}", Describe(exception));
            }
        }
    }

    /// <summary>One turn of both loops.</summary>
    internal async Task TickAsync(CancellationToken cancellationToken)
    {
        await WatchAsync();
        await PollAsync(cancellationToken);
    }

    private bool IsTalking()
    {
        lock (_sync) return _talking;
    }

    /// <summary>Closes a hold that was not renewed and retries the mutes Windows refused.</summary>
    private Task WatchAsync()
    {
        lock (_sync)
        {
            if (_talking && _time.GetElapsedTime(_talkRenewedAt) >= TalkLease)
            {
                _logger.LogWarning("Talk button was not renewed; microphone closed");
                Close();
            }
        }
        return MuteAllAsync();
    }

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            lock (_sync) if (_owner is null) return;
            await RefreshAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Reads Windows, applies the talk mode rules and publishes what changed. Needs the gate.</summary>
    private async Task RefreshAsync()
    {
        try
        {
            long before;
            lock (_sync) before = _microphoneChanges;
            _snapshot = _backend.Read();
            if (EnforceTalkMode(before))
            {
                await MuteAllAsync();
                _snapshot = _backend.Read();
            }
            _available = true;
            _failureLogged = false;
        }
        catch (Exception exception)
        {
            _snapshot = EmptySnapshot;
            _available = false;
            if (!_failureLogged)
                _logger.LogWarning("Windows audio could not be read: {Error}", Describe(exception));
            _failureLogged = true;
        }
        Publish();
    }

    /// <summary>Keeps closed what must be closed. Returns whether Windows has to be muted and read again.</summary>
    private bool EnforceTalkMode(long changesBeforeReading)
    {
        lock (_sync)
        {
            if (!_talkMode) return false;
            _held.RemoveWhere(id => _snapshot.Microphones.All(item => item.EndpointId != id));
            var added = _snapshot.Microphones.Where(item => _held.Add(item.EndpointId)).ToArray();
            if (added.Length > 0 || _snapshot.Microphones.Count == 0)
            {
                // Talk mode just started, or the default microphone changed or went
                // away. Nothing stays open by accident; holding again reopens.
                _mustMute.UnionWith(added.Select(microphone => microphone.EndpointId));
                SaveJournal();
                Close();
                return _mustMute.Count > 0;
            }

            if (!_talking && _microphoneChanges == changesBeforeReading && _snapshot.Microphones.Any(item =>
                    !item.IsMuted && !_mustMute.Contains(item.EndpointId)))
            {
                // Somebody opened the microphone on the PC: that choice wins.
                _logger.LogInformation("Microphone opened on the PC; talk mode ended");
                EndTalkMode();
            }
            return false;
        }
    }

    /// <summary>Needs the lock, and <see cref="MuteAllAsync"/> afterwards.</summary>
    private void EndTalkMode()
    {
        Close();
        _talkMode = false;
        _held.Clear();
    }

    /// <summary>Needs the lock, and <see cref="MuteAllAsync"/> afterwards.</summary>
    private void Close()
    {
        _talking = false;
        _microphoneChanges++;
    }

    /// <summary>Mutes every microphone written down, each on its own. The task never fails, but it may hang.</summary>
    private Task MuteAllAsync()
    {
        lock (_sync)
        {
            // While the button is held these are open on purpose.
            if (_talking || _mustMute.Count == 0) return Task.CompletedTask;
            return Task.WhenAll(_mustMute.Select(id =>
                _muting.TryGetValue(id, out var running) ? running : _muting[id] = Task.Run(() => Mute(id))).ToArray());
        }
    }

    private void Mute(string endpointId)
    {
        while (true)
        {
            long openings;
            lock (_sync) openings = _openings;
            var muted = false;
            try
            {
                _backend.SetMicrophoneMute(endpointId, true);
                muted = true;
            }
            catch (Exception exception)
            {
                _logger.LogDebug("Microphone mute will be retried: {Error}", Describe(exception));
            }
            lock (_sync)
            {
                _microphoneChanges++;
                var opening = _openings % 2 != 0;
                // An opening that overlapped this mute may have come last: mute again.
                if (muted && !_talking && !opening && openings != _openings) continue;
                // One still running mutes when it ends.
                if (muted && !_talking && !opening && _mustMute.Remove(endpointId)) SaveJournal();
                _muting.Remove(endpointId);
                return;
            }
        }
    }

    /// <summary>A host that died with the microphone open closes it when it starts again.</summary>
    private void RecoverMicrophones()
    {
        if (_journalPath is null) return;
        try
        {
            if (!File.Exists(_journalPath)) return;
            var ids = JsonSerializer.Deserialize<string[]>(File.ReadAllText(_journalPath)) ?? [];
            lock (_sync)
            {
                _mustMute.UnionWith(ids.Where(id => !string.IsNullOrEmpty(id)).Take(AudioMixerProtocolLimits.MaximumDevices));
                if (_mustMute.Count == 0) return;
                _logger.LogWarning("The previous run left a microphone open; closing it");
                StartLoops();
            }
            _ = MuteAllAsync();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning("Open microphone list could not be read: {Error}", Describe(exception));
        }
    }

    /// <summary>Needs the lock.</summary>
    private void SaveJournal()
    {
        if (_journalPath is null) return;
        try
        {
            if (_mustMute.Count == 0)
            {
                File.Delete(_journalPath);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_journalPath)!);
            var temporary = _journalPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(_mustMute));
            File.Move(temporary, _journalPath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Open microphone list could not be saved: {Error}", Describe(exception));
        }
    }

    private bool CanSwitchDevices()
    {
        try
        {
            return _backend.CanSwitchDevices;
        }
        catch (Exception exception)
        {
            _logger.LogDebug("Device switch is unavailable: {Error}", Describe(exception));
            return false;
        }
    }

    private MixerApp? FindApp(string id) => _snapshot.Apps.FirstOrDefault(app => OpaqueId(app.Key) == id);

    private void Publish()
    {
        var microphones = _snapshot.Microphones;
        bool talkMode, talking;
        lock (_sync) (talkMode, talking) = (_talkMode, _talking);
        var state = new AudioMixerStateMessage
        {
            Available = _available,
            Apps = _snapshot.Apps
                .OrderByDescending(app => app.IsPlaying)
                .Take(AudioMixerProtocolLimits.MaximumApps)
                .OrderBy(app => app.Key == CoreAudioMixerBackend.SystemSoundsKey)
                .ThenBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(app => app.Key, StringComparer.Ordinal)
                .Select(app => new AudioMixerAppMessage
                {
                    Id = OpaqueId(app.Key),
                    Name = CleanName(app.Name),
                    VolumePercent = Math.Clamp(app.VolumePercent, 0, 100),
                    IsMuted = app.IsMuted,
                    IsPlaying = app.IsPlaying,
                }).ToArray(),
            Microphone = microphones.Count == 0 ? null : new AudioMixerMicrophoneMessage
            {
                Name = CleanName(microphones[0].Name),
                IsMuted = microphones.All(microphone => microphone.IsMuted),
                TalkMode = talkMode,
                Talking = talking,
            },
            Outputs = Devices(_snapshot.Outputs),
            Inputs = Devices(_snapshot.Inputs),
            CanSwitchDevices = _available && CanSwitchDevices(),
        };
        var serialized = PanelJson.Serialize(state);
        if (serialized == _published) return;
        _published = serialized;
        Volatile.Write(ref _state, state);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private AudioMixerDeviceMessage[] Devices(IReadOnlyList<MixerDevice> devices) => devices
        .OrderByDescending(device => device.IsDefault)
        .Take(AudioMixerProtocolLimits.MaximumDevices)
        .OrderBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase)
        .ThenBy(device => device.EndpointId, StringComparer.Ordinal)
        .Select(device => new AudioMixerDeviceMessage
        {
            Id = OpaqueId(device.EndpointId),
            Name = CleanName(device.Name),
            IsDefault = device.IsDefault,
        }).ToArray();

    /// <summary>Keyed per run, so that the tablet cannot confirm a guessed path.</summary>
    internal string OpaqueId(string key) => Convert.ToHexString(
        HMACSHA256.HashData(_idKey, Encoding.UTF8.GetBytes(key)), 0, AudioMixerProtocolLimits.IdLength / 2).ToLowerInvariant();

    /// <summary>Names come from other programs: no control or invisible direction characters, bounded length.</summary>
    internal static string CleanName(string name)
    {
        var clean = new StringBuilder();
        foreach (var rune in name.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) continue;
            if (clean.Length + rune.Utf16SequenceLength > AudioMixerProtocolLimits.MaximumNameLength) break;
            clean.Append(rune);
        }
        var text = clean.ToString().Trim();
        return text.Length == 0 ? "Sem nome" : text;
    }

    private static string Describe(Exception exception) => $"{exception.GetType().Name} 0x{exception.HResult:X8}";

    public async ValueTask DisposeAsync()
    {
        Task? loops;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _owner = null;
            EndTalkMode();
            loops = _loops;
        }
        await _lifetime.CancelAsync();
        try
        {
            await Task.WhenAll(MuteUntilAcceptedAsync(), loops ?? Task.CompletedTask).WaitAsync(DisposeTimeout);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Windows audio is not answering; pending microphone mutes run at the next start");
        }
    }

    /// <summary>The loops that retry a refused mute have ended by now, so the shutdown retries by itself.</summary>
    private async Task MuteUntilAcceptedAsync()
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            await MuteAllAsync();
            lock (_sync) if (_mustMute.Count == 0) return;
            if (started.Elapsed >= DisposeTimeout) return;
            await Task.Delay(100);
        }
    }
}
