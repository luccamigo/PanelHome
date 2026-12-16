using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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

/// <summary>
/// Per-app volume, microphone and default devices for the attached tablet.
/// </summary>
/// <remarks>
/// Windows is only read while a tablet that asked for the mixer is attached.
/// The safety rule of "hold to talk" lives here and not in the tablet: every
/// microphone this class opens is written down first and is muted again when
/// the button is released, when the tablet stops renewing the hold, when it
/// disconnects or when the host shuts down. A mute that fails is retried until
/// Windows accepts it.
/// </remarks>
internal sealed class AudioMixerService : IAsyncDisposable
{
    internal static readonly TimeSpan TalkLease = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TalkPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DetachTimeout = TimeSpan.FromSeconds(5);
    private static readonly MixerSnapshot EmptySnapshot = new([], [], [], []);

    private readonly IAudioMixerBackend _backend;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>Microphones "hold to talk" opened, or should have muted: they must end up muted.</summary>
    private readonly HashSet<string> _mustMute = new(StringComparer.Ordinal);

    /// <summary>Default microphones the current talk mode already took over.</summary>
    private readonly HashSet<string> _held = new(StringComparer.Ordinal);

    private object? _owner;
    private bool _talkMode;
    private bool _talking;
    private long _talkRenewedAt;
    private bool _available;
    private bool _failureLogged;
    private MixerSnapshot _snapshot = EmptySnapshot;
    private AudioMixerStateMessage _state = new();
    private string _published = string.Empty;
    private Task? _loop;
    private bool _disposed;

    public AudioMixerService(
        IAudioMixerBackend backend,
        ILogger<AudioMixerService>? logger = null,
        TimeProvider? time = null)
    {
        _backend = backend;
        _logger = logger ?? NullLogger<AudioMixerService>.Instance;
        _time = time ?? TimeProvider.System;
    }

    public event EventHandler? StateChanged;

    public AudioMixerStateMessage GetState() => Volatile.Read(ref _state);

    /// <summary>Hands the mixer to one session. A previous session loses it, and its talk mode ends.</summary>
    public async Task AttachAsync(object lease, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // A session that ended while waiting has already detached and must not come back.
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            EndTalkMode();
            _owner = lease;
            Refresh();
            _loop ??= Task.Run(() => PollAsync(_lifetime.Token), CancellationToken.None);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Ends the session's hold on the mixer, closing the microphone.</summary>
    public async Task DetachAsync(object lease)
    {
        try
        {
            // When Windows audio hangs, the teardown moves on and the mute
            // still runs as soon as the pending call returns.
            await DetachCoreAsync(lease).WaitAsync(DetachTimeout);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Audio mixer detach is waiting for Windows audio");
        }
    }

    private async Task DetachCoreAsync(object lease)
    {
        await _gate.WaitAsync();
        try
        {
            if (!ReferenceEquals(_owner, lease)) return;
            EndTalkMode();
            _owner = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task SetAppVolumeAsync(object lease, string id, int volumePercent) => RunAsync(lease, "volume", () =>
    {
        if (FindApp(id) is not { } app) return;
        _backend.SetAppVolume(app.Key, volumePercent);
        // A dragged slider sends many of these: the poll loop does the full reading.
        _snapshot = _snapshot with
        {
            Apps = [.. _snapshot.Apps.Select(item => item == app ? item with { VolumePercent = volumePercent } : item)],
        };
        Publish();
    }, refresh: false);

    public Task SetAppMuteAsync(object lease, string id, bool isMuted) => RunAsync(lease, "mute", () =>
    {
        if (FindApp(id) is { } app) _backend.SetAppMute(app.Key, isMuted);
    });

    public Task SetDefaultDeviceAsync(object lease, string id) => RunAsync(lease, "device", () =>
    {
        if (!_backend.CanSwitchDevices) return;
        var device = _snapshot.Outputs.Concat(_snapshot.Inputs)
            .FirstOrDefault(device => OpaqueId(device.EndpointId) == id);
        if (device is not null) _backend.SetDefaultDevice(device.EndpointId);
    });

    /// <summary>Plain mute and unmute. It also leaves talk mode, whose rule it would contradict.</summary>
    public Task SetMicrophoneMuteAsync(object lease, bool isMuted) => RunAsync(lease, "microphone", () =>
    {
        EndTalkMode();
        foreach (var microphone in _snapshot.Microphones)
        {
            _backend.SetMicrophoneMute(microphone.EndpointId, isMuted);
            _mustMute.Remove(microphone.EndpointId);
        }
    });

    /// <summary>Turning it on mutes the microphone; turning it off leaves it muted.</summary>
    public Task SetTalkModeAsync(object lease, bool enabled) => RunAsync(lease, "talk mode", () =>
    {
        if (!enabled) EndTalkMode();
        // The refresh that follows takes over, and mutes, every default microphone.
        else if (_snapshot.Microphones.Count > 0) _talkMode = true;
    });

    /// <summary>Opens the microphone for a short lease. The tablet repeats the command while the button is held.</summary>
    public Task SetTalkingAsync(object lease, bool talking) => RunAsync(lease, "talk", () =>
    {
        if (!talking)
        {
            CloseMicrophones();
            return;
        }
        if (!_talkMode) return;
        _talkRenewedAt = _time.GetTimestamp();
        if (_talking) return;
        _talking = true;
        foreach (var microphone in _snapshot.Microphones)
        {
            // Written down before opening: a failure half way still ends muted.
            _mustMute.Add(microphone.EndpointId);
            _backend.SetMicrophoneMute(microphone.EndpointId, false);
        }
    });

    private async Task RunAsync(object lease, string operation, Action action, bool refresh = true)
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed || !ReferenceEquals(_owner, lease)) return;
            try
            {
                action();
            }
            catch (Exception exception)
            {
                // A device unplugged half way is normal; the next reading tells the tablet the truth.
                _logger.LogWarning("Audio mixer {Operation} failed with {Error}", operation, Describe(exception));
            }
            if (refresh) Refresh();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(Volatile.Read(ref _talking) ? TalkPollInterval : PollInterval, cancellationToken);
                await TickAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One turn of the poll loop.</summary>
    internal async Task TickAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_disposed) return;
            if (_talking && _time.GetElapsedTime(_talkRenewedAt) >= TalkLease)
            {
                _logger.LogWarning("Talk button was not renewed; microphone closed");
                CloseMicrophones();
            }
            if (_owner is not null) Refresh();
            else RetryMutes();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Reads Windows, applies the talk mode rules and publishes what changed. Needs the gate.</summary>
    private void Refresh()
    {
        RetryMutes();
        try
        {
            _snapshot = _backend.Read();
            if (_talkMode && EnforceTalkMode()) _snapshot = _backend.Read();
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

    /// <summary>Keeps closed what must be closed. Returns whether Windows has to be read again.</summary>
    private bool EnforceTalkMode()
    {
        _held.RemoveWhere(id => _snapshot.Microphones.All(item => item.EndpointId != id));
        var added = _snapshot.Microphones.Where(item => _held.Add(item.EndpointId)).ToArray();
        if (added.Length > 0 || _snapshot.Microphones.Count == 0)
        {
            // Talk mode just started, or the default microphone changed or went
            // away. Nothing stays open by accident; holding again reopens.
            foreach (var microphone in added) _mustMute.Add(microphone.EndpointId);
            CloseMicrophones();
            return added.Length > 0;
        }

        if (!_talking && _snapshot.Microphones.Any(item =>
                !item.IsMuted && !_mustMute.Contains(item.EndpointId)))
        {
            // Somebody opened the microphone on the PC: that choice wins.
            _logger.LogInformation("Microphone opened on the PC; talk mode ended");
            EndTalkMode();
        }
        return false;
    }

    private void EndTalkMode()
    {
        CloseMicrophones();
        _talkMode = false;
        _held.Clear();
    }

    private void CloseMicrophones()
    {
        _talking = false;
        RetryMutes();
    }

    private void RetryMutes()
    {
        // While the button is held these are open on purpose.
        if (_talking) return;
        foreach (var endpointId in _mustMute.ToArray())
        {
            try
            {
                _backend.SetMicrophoneMute(endpointId, true);
                _mustMute.Remove(endpointId);
            }
            catch (Exception exception)
            {
                _logger.LogDebug("Microphone mute will be retried: {Error}", Describe(exception));
            }
        }
    }

    private MixerApp? FindApp(string id) => _snapshot.Apps.FirstOrDefault(app => OpaqueId(app.Key) == id);

    private void Publish()
    {
        var microphones = _snapshot.Microphones;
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
                TalkMode = _talkMode,
                Talking = _talking,
            },
            Outputs = Devices(_snapshot.Outputs),
            Inputs = Devices(_snapshot.Inputs),
            CanSwitchDevices = _available && _backend.CanSwitchDevices,
        };
        var serialized = PanelJson.Serialize(state);
        if (serialized == _published) return;
        _published = serialized;
        Volatile.Write(ref _state, state);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private static AudioMixerDeviceMessage[] Devices(IReadOnlyList<MixerDevice> devices) => devices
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

    internal static string OpaqueId(string key) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(key)), 0, AudioMixerProtocolLimits.IdLength / 2).ToLowerInvariant();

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
        await _lifetime.CancelAsync();
        if (_loop is not null) await _loop;
        await _gate.WaitAsync();
        try
        {
            if (_disposed) return;
            EndTalkMode();
            _owner = null;
            _disposed = true;
        }
        finally
        {
            _gate.Release();
        }
    }
}
