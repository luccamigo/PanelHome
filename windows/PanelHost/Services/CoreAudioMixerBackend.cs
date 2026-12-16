using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PanelHost.Services;

/// <summary>
/// Core Audio for the mixer. Holds no COM object between calls, so a restart
/// of the Windows audio service or an unplugged device needs no recovery.
/// </summary>
internal sealed class CoreAudioMixerBackend : IAudioMixerBackend
{
    public const string SystemSoundsKey = "system-sounds";
    private const int SessionActive = 1;
    private const int SessionExpired = 2;
    /// <summary>One refusal may be a passing failure of the Windows audio service.</summary>
    private const int MaximumRefusals = 3;
    private static readonly TimeSpan NameTimeout = TimeSpan.FromMilliseconds(100);
    private const uint QueryLimitedInformation = 0x1000;
    private static readonly PropertyKey FriendlyName = new(new("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);

    private readonly ConcurrentDictionary<string, Task<string>> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lazy<bool> _policyFound = new(DevicePolicy.IsPresent);
    private int _policyRefusals;

    public bool CanSwitchDevices => Volatile.Read(ref _policyRefusals) < MaximumRefusals && _policyFound.Value;

    public MixerSnapshot Read()
    {
        using var scope = new ComScope();
        var enumerator = OpenEnumerator(scope);
        var apps = new Dictionary<string, MixerApp>(StringComparer.Ordinal);
        ForEachSession(scope, enumerator, (key, name, isPlaying, volume) =>
        {
            CoreAudioHResult.ThrowIfFailed(volume.GetMasterVolume(out var scalar));
            CoreAudioHResult.ThrowIfFailed(volume.GetMute(out var muted));
            var app = new MixerApp(key, name, (int)Math.Round(scalar * 100), muted, isPlaying);
            apps[key] = apps.TryGetValue(key, out var other)
                ? other with
                {
                    VolumePercent = Math.Max(other.VolumePercent, app.VolumePercent),
                    IsMuted = other.IsMuted && app.IsMuted,
                    IsPlaying = other.IsPlaying || app.IsPlaying,
                }
                : app;
        });

        var microphones = new List<MixerMicrophone>();
        foreach (var role in new[] { CoreAudioRole.Console, CoreAudioRole.Communications })
        {
            if (DefaultDevice(scope, enumerator, CoreAudioDataFlow.Capture, role) is not { } device) continue;
            var id = IdOf(device);
            if (microphones.Any(item => item.EndpointId == id)) continue;
            CoreAudioHResult.ThrowIfFailed(
                Activate<IAudioEndpointVolume>(scope, device).GetMute(out var muted));
            microphones.Add(new(id, NameOf(scope, device), muted));
        }

        return new(
            [.. apps.Values],
            ReadDevices(scope, enumerator, CoreAudioDataFlow.Render),
            ReadDevices(scope, enumerator, CoreAudioDataFlow.Capture),
            microphones);
    }

    public void SetAppVolume(string key, int volumePercent) => ForApp(key, volume =>
    {
        var context = Guid.Empty;
        return volume.SetMasterVolume(Math.Clamp(volumePercent, 0, 100) / 100f, ref context);
    });

    public void SetAppMute(string key, bool isMuted) => ForApp(key, volume =>
    {
        var context = Guid.Empty;
        return volume.SetMute(isMuted, ref context);
    });

    public void SetMicrophoneMute(string endpointId, bool isMuted)
    {
        using var scope = new ComScope();
        CoreAudioHResult.ThrowIfFailed(OpenEnumerator(scope).GetDevice(endpointId, out var device));
        var volume = Activate<IAudioEndpointVolume>(scope, scope.Track(device));
        var context = Guid.Empty;
        CoreAudioHResult.ThrowIfFailed(volume.SetMute(isMuted, ref context));
    }

    public void SetDefaultDevice(string endpointId)
    {
        using var scope = new ComScope();
        var enumerator = OpenEnumerator(scope);
        bool IsActive(CoreAudioDataFlow flow) =>
            Devices(scope, enumerator, flow).Any(device => IdOf(device) == endpointId);

        CoreAudioDataFlow flow;
        if (IsActive(CoreAudioDataFlow.Render)) flow = CoreAudioDataFlow.Render;
        else if (IsActive(CoreAudioDataFlow.Capture)) flow = CoreAudioDataFlow.Capture;
        else return; // Unplugged since the tablet drew the list.

        string? Default(CoreAudioRole role) =>
            DefaultDevice(scope, enumerator, flow, role) is { } device ? IdOf(device) : null;

        // A separate communications device is the user's own choice and stays.
        var roles = new List<CoreAudioRole> { CoreAudioRole.Console, CoreAudioRole.Multimedia };
        if (Default(CoreAudioRole.Communications) == Default(CoreAudioRole.Console))
            roles.Add(CoreAudioRole.Communications);
        try
        {
            DevicePolicy.SetDefault(endpointId, roles);
            if (Default(CoreAudioRole.Console) != endpointId)
                throw new InvalidOperationException("Windows kept the previous default device.");
            Volatile.Write(ref _policyRefusals, 0);
        }
        catch when (IsActive(flow))
        {
            // The device is still there, so it is the switch itself that Windows refused.
            Interlocked.Increment(ref _policyRefusals);
            throw;
        }
    }

    private void ForApp(string key, Func<ISimpleAudioVolume, int> change)
    {
        using var scope = new ComScope();
        ForEachSession(scope, OpenEnumerator(scope), (sessionKey, _, _, volume) =>
        {
            if (sessionKey == key) CoreAudioHResult.ThrowIfFailed(change(volume));
        });
    }

    private void ForEachSession(
        ComScope scope,
        IMMDeviceEnumerator enumerator,
        Action<string, string, bool, ISimpleAudioVolume> visit)
    {
        foreach (var device in Devices(scope, enumerator, CoreAudioDataFlow.Render))
        {
            // A device or session that goes away while it is read must not hide the others.
            try
            {
                var manager = Activate<IAudioSessionManager2>(scope, device);
                CoreAudioHResult.ThrowIfFailed(manager.GetSessionEnumerator(out var sessions));
                scope.Track(sessions);
                CoreAudioHResult.ThrowIfFailed(sessions.GetCount(out var count));
                for (var index = 0; index < count; index++)
                {
                    try
                    {
                        CoreAudioHResult.ThrowIfFailed(sessions.GetSession(index, out var session));
                        scope.Track(session);
                        var control = (IAudioSessionControl2)session;
                        CoreAudioHResult.ThrowIfFailed(control.GetState(out var state));
                        if (state == SessionExpired || Identify(control) is not var (key, name)) continue;
                        visit(key, name, state == SessionActive, (ISimpleAudioVolume)session);
                    }
                    catch (Exception exception) when (exception is COMException or InvalidCastException)
                    {
                    }
                }
            }
            catch (Exception exception) when (exception is COMException or InvalidCastException)
            {
            }
        }
    }

    private (string Key, string Name)? Identify(IAudioSessionControl2 control)
    {
        // S_OK means yes, S_FALSE means no.
        if (control.IsSystemSoundsSession() == 0) return (SystemSoundsKey, "Sons do sistema");
        // The success code AUDCLNT_S_NO_SINGLE_PROCESS still carries the first process.
        CoreAudioHResult.ThrowIfFailed(control.GetProcessId(out var processId));
        if (processId == 0) return null;
        if (ExecutablePath(processId) is { } path)
            return (path.ToLowerInvariant(), ProgramName(path));
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return ("process:" + process.ProcessName.ToLowerInvariant(), process.ProcessName);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    /// <summary>A program on a network drive that is gone must not hold the reading: the file name serves meanwhile.</summary>
    private string ProgramName(string path)
    {
        if (!_names.TryGetValue(path, out var name))
        {
            name = _names.GetOrAdd(path, static path => Task.Run(() => ReadProgramName(path)));
            name.Wait(NameTimeout);
        }
        return name.IsCompletedSuccessfully ? name.Result : Path.GetFileNameWithoutExtension(path);
    }

    private static string ReadProgramName(string path)
    {
        try
        {
            var description = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
            if (!string.IsNullOrEmpty(description)) return description;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
        return Path.GetFileNameWithoutExtension(path);
    }

    private static string? ExecutablePath(uint processId)
    {
        using var process = OpenProcess(QueryLimitedInformation, false, processId);
        if (process.IsInvalid) return null;
        var buffer = new StringBuilder(1024);
        var length = (uint)buffer.Capacity;
        return QueryFullProcessImageName(process, 0, buffer, ref length) ? buffer.ToString() : null;
    }

    private static IReadOnlyList<MixerDevice> ReadDevices(
        ComScope scope,
        IMMDeviceEnumerator enumerator,
        CoreAudioDataFlow flow)
    {
        var current = DefaultDevice(scope, enumerator, flow, CoreAudioRole.Console) is { } device ? IdOf(device) : null;
        var result = new List<MixerDevice>();
        foreach (var item in Devices(scope, enumerator, flow))
        {
            var id = IdOf(item);
            result.Add(new(id, NameOf(scope, item), id == current));
        }
        return result;
    }

    private static IMMDeviceEnumerator OpenEnumerator(ComScope scope) =>
        scope.Track((IMMDeviceEnumerator)(object)new MMDeviceEnumeratorComObject());

    private static IReadOnlyList<IMMDevice> Devices(
        ComScope scope,
        IMMDeviceEnumerator enumerator,
        CoreAudioDataFlow flow)
    {
        CoreAudioHResult.ThrowIfFailed(
            enumerator.EnumAudioEndpoints(flow, CoreAudioDeviceState.Active, out var collection));
        scope.Track(collection);
        CoreAudioHResult.ThrowIfFailed(collection.GetCount(out var count));
        var devices = new List<IMMDevice>();
        for (var index = 0u; index < count; index++)
        {
            CoreAudioHResult.ThrowIfFailed(collection.Item(index, out var device));
            devices.Add(scope.Track(device));
        }
        return devices;
    }

    private static IMMDevice? DefaultDevice(
        ComScope scope,
        IMMDeviceEnumerator enumerator,
        CoreAudioDataFlow flow,
        CoreAudioRole role)
    {
        var result = enumerator.GetDefaultAudioEndpoint(flow, role, out var device);
        if (CoreAudioHResult.IsNotFound(result)) return null;
        CoreAudioHResult.ThrowIfFailed(result);
        return scope.Track(device);
    }

    private static string IdOf(IMMDevice device)
    {
        CoreAudioHResult.ThrowIfFailed(device.GetId(out var id));
        return id;
    }

    private static string NameOf(ComScope scope, IMMDevice device)
    {
        CoreAudioHResult.ThrowIfFailed(device.OpenPropertyStore(0, out var properties));
        scope.Track(properties);
        var key = FriendlyName;
        CoreAudioHResult.ThrowIfFailed(properties.GetValue(ref key, out var value));
        try
        {
            return value.Text ?? string.Empty;
        }
        finally
        {
            _ = PropVariantClear(ref value);
        }
    }

    private static T Activate<T>(ComScope scope, IMMDevice device) where T : class
    {
        var id = typeof(T).GUID;
        CoreAudioHResult.ThrowIfFailed(
            device.Activate(ref id, CoreAudioClassContext.All, IntPtr.Zero, out var instance));
        return (T)scope.Track(instance);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "QueryFullProcessImageNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(
        SafeProcessHandle process, uint flags, StringBuilder name, ref uint length);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);

    /// <summary>Releases, in reverse order, every COM object one call obtained.</summary>
    private sealed class ComScope : IDisposable
    {
        private readonly List<object> _objects = [];

        public T Track<T>(T instance) where T : class
        {
            _objects.Add(instance);
            return instance;
        }

        public void Dispose()
        {
            // Not the final release: the volume service may share a wrapper.
            for (var index = _objects.Count - 1; index >= 0; index--)
                _ = Marshal.ReleaseComObject(_objects[index]);
        }
    }

    /// <summary>
    /// Switching the default device has no public Windows API. This is the
    /// undocumented interface audio switchers rely on; it is isolated here so
    /// that losing it costs only this function.
    /// </summary>
    private static class DevicePolicy
    {
        public static bool IsPresent()
        {
            try
            {
                Use(_ => { });
                return true;
            }
            catch (Exception)
            {
                // Whatever the reason, "access denied" included, only the switch goes away.
                return false;
            }
        }

        public static void SetDefault(string endpointId, IEnumerable<CoreAudioRole> roles) => Use(policy =>
        {
            foreach (var role in roles)
                CoreAudioHResult.ThrowIfFailed(policy.SetDefaultEndpoint(endpointId, role));
        });

        private static void Use(Action<IPolicyConfig> action)
        {
            var instance = (object)new PolicyConfigClient();
            try
            {
                action((IPolicyConfig)instance);
            }
            finally
            {
                _ = Marshal.ReleaseComObject(instance);
            }
        }
    }
}

/// <summary>PROPVARIANT, read only as a string (VT_LPWSTR).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PropVariant
{
    private const ushort UnicodeString = 31;
    private readonly ushort _type;
    private readonly ushort _reserved1;
    private readonly ushort _reserved2;
    private readonly ushort _reserved3;
    private readonly IntPtr _pointer;
    private readonly IntPtr _pointer2;

    public readonly string? Text => _type == UnicodeString ? Marshal.PtrToStringUni(_pointer) : null;
}

[ComImport]
[Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPropertyStore
{
    [PreserveSig]
    int GetCount(out uint count);

    [PreserveSig]
    int GetAt(uint index, out PropertyKey key);

    [PreserveSig]
    int GetValue(ref PropertyKey key, out PropVariant value);
}

[ComImport]
[Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionManager2
{
    [PreserveSig]
    int GetAudioSessionControl(IntPtr sessionId, uint flags, out IntPtr control);

    [PreserveSig]
    int GetSimpleAudioVolume(IntPtr sessionId, uint flags, out IntPtr volume);

    [PreserveSig]
    int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
}

[ComImport]
[Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionEnumerator
{
    [PreserveSig]
    int GetCount(out int count);

    [PreserveSig]
    int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
}

[ComImport]
[Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionControl2
{
    [PreserveSig]
    int GetState(out int state);

    [PreserveSig]
    int GetDisplayName(out IntPtr name);

    [PreserveSig]
    int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, ref Guid eventContext);

    [PreserveSig]
    int GetIconPath(out IntPtr path);

    [PreserveSig]
    int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid eventContext);

    [PreserveSig]
    int GetGroupingParam(out Guid grouping);

    [PreserveSig]
    int SetGroupingParam(ref Guid grouping, ref Guid eventContext);

    [PreserveSig]
    int RegisterAudioSessionNotification(IntPtr events);

    [PreserveSig]
    int UnregisterAudioSessionNotification(IntPtr events);

    [PreserveSig]
    int GetSessionIdentifier(out IntPtr identifier);

    [PreserveSig]
    int GetSessionInstanceIdentifier(out IntPtr identifier);

    [PreserveSig]
    int GetProcessId(out uint processId);

    [PreserveSig]
    int IsSystemSoundsSession();
}

[ComImport]
[Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISimpleAudioVolume
{
    [PreserveSig]
    int SetMasterVolume(float level, ref Guid eventContext);

    [PreserveSig]
    int GetMasterVolume(out float level);

    [PreserveSig]
    int SetMute([MarshalAs(UnmanagedType.Bool)] bool isMuted, ref Guid eventContext);

    [PreserveSig]
    int GetMute([MarshalAs(UnmanagedType.Bool)] out bool isMuted);
}

[ComImport]
[Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
internal sealed class PolicyConfigClient;

[ComImport]
[Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPolicyConfig
{
    // The methods before SetDefaultEndpoint are never called; they only keep its place in the table.
    [PreserveSig]
    int GetMixFormat();

    [PreserveSig]
    int GetDeviceFormat();

    [PreserveSig]
    int ResetDeviceFormat();

    [PreserveSig]
    int SetDeviceFormat();

    [PreserveSig]
    int GetProcessingPeriod();

    [PreserveSig]
    int SetProcessingPeriod();

    [PreserveSig]
    int GetShareMode();

    [PreserveSig]
    int SetShareMode();

    [PreserveSig]
    int GetPropertyValue();

    [PreserveSig]
    int SetPropertyValue();

    [PreserveSig]
    int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, CoreAudioRole role);
}
