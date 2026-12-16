using System.Globalization;
using System.IO;
using System.Resources;
using System.Runtime.InteropServices;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace PanelOS.ControlCenter.Tray;

internal static class TrayIconLoader
{
    private static readonly ResourceManager Resources = new(
        "PanelOS.ControlCenter.g", typeof(TrayIconLoader).Assembly);

    // WPF Resource is compiled into .g.resources. Reading it directly also works
    // without an Application/dispatcher, and never extracts dotnet.exe's icon.
    internal static Stream? OpenResource() =>
        Resources.GetStream("assets/panelos.ico", CultureInfo.InvariantCulture);

    // The caller owns the returned clone, including on the fallback path.
    // The small-icon metric reflects the current Windows tray/DPI setting.
    internal static Drawing.Icon Load(
        Func<Stream?>? openResource = null,
        Drawing.Size? size = null)
    {
        try
        {
            using var stream = (openResource ?? OpenResource)();
            if (stream is not null)
            {
                using var icon = new Drawing.Icon(stream, size ?? WinForms.SystemInformation.SmallIconSize);
                return (Drawing.Icon)icon.Clone();
            }
        }
        catch (Exception exception) when (
            exception is IOException or ArgumentException or UnauthorizedAccessException
                or MissingManifestResourceException or ExternalException)
        {
            // Missing/corrupt/inaccessible artwork must not prevent startup.
        }

        return (Drawing.Icon)Drawing.SystemIcons.Application.Clone();
    }
}
