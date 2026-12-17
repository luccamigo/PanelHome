using System.Runtime.InteropServices;
using PanelHost.Input;

namespace PanelHost.Services;

/// <summary>Chooses the size of the virtual monitor that just appeared. Null: the monitor could not be identified.</summary>
internal interface IPanelDisplayModeSelector
{
    Task<PanelDisplaySize?> SelectAsync(
        int width,
        int height,
        bool apply,
        CancellationToken cancellationToken);
}

internal readonly record struct PanelDisplaySize(int Width, int Height);

internal readonly record struct DisplaySettingsMode(int Width, int Height, int RefreshHz);

internal interface IDisplaySettingsNativeApi
{
    IReadOnlyList<DisplaySettingsMode> GetModes(string deviceName);

    /// <summary>Returns DISP_CHANGE_SUCCESSFUL (0) or the Windows code.</summary>
    int Apply(string deviceName, DisplaySettingsMode mode);
}

/// <summary>
/// Applies a size only when the monitor already advertises exactly that one, and only to the PanelOS
/// monitor. Nothing is written to the registry, so the next opening starts from the default again.
/// </summary>
internal sealed class WindowsPanelDisplayModeSelector : IPanelDisplayModeSelector
{
    private const int PreferredRefreshHz = 60;
    private const int Attempts = 30;

    private readonly TextWriter _log;
    private readonly WindowsPanelDisplayLocator _locator;
    private readonly IDisplaySettingsNativeApi _settings;
    private readonly Func<CancellationToken, Task> _wait;

    internal WindowsPanelDisplayModeSelector(TextWriter log)
        : this(
            log,
            WindowsDisplayConfigNativeApi.Instance,
            new WindowsDisplaySettingsNativeApi(),
            token => Task.Delay(100, token))
    {
    }

    internal WindowsPanelDisplayModeSelector(
        TextWriter log,
        IDisplayConfigNativeApi displayConfig,
        IDisplaySettingsNativeApi settings,
        Func<CancellationToken, Task> wait)
    {
        _log = log;
        _locator = new WindowsPanelDisplayLocator(displayConfig);
        _settings = settings;
        _wait = wait;
    }

    public async Task<PanelDisplaySize?> SelectAsync(
        int width,
        int height,
        bool apply,
        CancellationToken cancellationToken)
    {
        // CONNECT returns before Windows finishes adding the monitor to the desktop.
        PanelDisplayBounds bounds;
        string deviceName;
        for (var attempt = 1; !_locator.TryLocateDevice(out bounds, out deviceName); attempt++)
        {
            if (attempt == Attempts)
            {
                _log.WriteLine("[Desktop] Monitor not located, size left as Windows opened it");
                return null;
            }

            await _wait(cancellationToken);
        }

        if (!apply || (bounds.Width == width && bounds.Height == height))
        {
            return new PanelDisplaySize(bounds.Width, bounds.Height);
        }

        var mode = _settings.GetModes(deviceName)
            .Where(candidate => candidate.Width == width && candidate.Height == height)
            .OrderBy(candidate => Math.Abs(candidate.RefreshHz - PreferredRefreshHz))
            .Cast<DisplaySettingsMode?>()
            .FirstOrDefault();
        if (mode is null)
        {
            _log.WriteLine($"[Desktop] {width}x{height} is not offered, keeping {bounds.Width}x{bounds.Height}");
            return new PanelDisplaySize(bounds.Width, bounds.Height);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var result = _settings.Apply(deviceName, mode.Value);
        _log.WriteLine($"[Desktop] Size {width}x{height} requested, Windows result={result}");
        if (result != 0)
        {
            return new PanelDisplaySize(bounds.Width, bounds.Height);
        }

        // Report what is really on screen, not what was asked for.
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            if (_locator.TryLocateDevice(out bounds, out _) &&
                bounds.Width == width && bounds.Height == height)
            {
                break;
            }

            await _wait(cancellationToken);
        }

        return new PanelDisplaySize(bounds.Width, bounds.Height) is { Width: > 0, Height: > 0 } size
            ? size
            : null;
    }
}

internal sealed class WindowsDisplaySettingsNativeApi : IDisplaySettingsNativeApi
{
    private const int CurrentSettings = -1;
    private const int TestOnly = 0x00000002;
    private const int BadMode = -2;
    private const uint FieldWidth = 0x00080000;
    private const uint FieldHeight = 0x00100000;
    private const uint FieldFrequency = 0x00400000;

    public IReadOnlyList<DisplaySettingsMode> GetModes(string deviceName)
    {
        var modes = new List<DisplaySettingsMode>();
        var settings = DevMode.Create();
        for (var index = 0; EnumDisplaySettings(deviceName, index, ref settings); index++)
        {
            modes.Add(new DisplaySettingsMode(
                checked((int)settings.PelsWidth),
                checked((int)settings.PelsHeight),
                checked((int)settings.DisplayFrequency)));
        }

        return modes;
    }

    public int Apply(string deviceName, DisplaySettingsMode mode)
    {
        var settings = DevMode.Create();
        if (!EnumDisplaySettings(deviceName, CurrentSettings, ref settings))
        {
            return BadMode;
        }

        // Position and orientation stay out of Fields, so Windows keeps the user's arrangement.
        settings.PelsWidth = checked((uint)mode.Width);
        settings.PelsHeight = checked((uint)mode.Height);
        settings.DisplayFrequency = checked((uint)mode.RefreshHz);
        settings.Fields = FieldWidth | FieldHeight | FieldFrequency;
        var test = ChangeDisplaySettingsEx(deviceName, ref settings, IntPtr.Zero, TestOnly, IntPtr.Zero);
        return test != 0
            ? test
            : ChangeDisplaySettingsEx(deviceName, ref settings, IntPtr.Zero, 0, IntPtr.Zero);
    }

    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettings(string deviceName, int modeNumber, ref DevMode settings);

    [DllImport("user32.dll", EntryPoint = "ChangeDisplaySettingsExW", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(
        string deviceName,
        ref DevMode settings,
        IntPtr window,
        int flags,
        IntPtr parameter);
}

/// <summary>DEVMODEW with the display members of its unions. 220 bytes.</summary>
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct DevMode
{
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
    internal string DeviceName;
    internal ushort SpecVersion;
    internal ushort DriverVersion;
    internal ushort Size;
    internal ushort DriverExtra;
    internal uint Fields;
    internal int PositionX;
    internal int PositionY;
    internal uint DisplayOrientation;
    internal uint DisplayFixedOutput;
    internal short Color;
    internal short Duplex;
    internal short YResolution;
    internal short TtOption;
    internal short Collate;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
    internal string FormName;
    internal ushort LogPixels;
    internal uint BitsPerPel;
    internal uint PelsWidth;
    internal uint PelsHeight;
    internal uint DisplayFlags;
    internal uint DisplayFrequency;
    internal uint IcmMethod;
    internal uint IcmIntent;
    internal uint MediaType;
    internal uint DitherType;
    internal uint Reserved1;
    internal uint Reserved2;
    internal uint PanningWidth;
    internal uint PanningHeight;

    internal static DevMode Create() => new()
    {
        DeviceName = string.Empty,
        FormName = string.Empty,
        Size = checked((ushort)Marshal.SizeOf<DevMode>()),
    };
}
