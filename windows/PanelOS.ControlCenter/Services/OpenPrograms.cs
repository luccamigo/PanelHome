using System.ComponentModel;
using System.Diagnostics;

namespace PanelOS.ControlCenter.Services;

/// <summary>A program by its file name, such as <c>Code.exe</c>, and the name a person knows it by.</summary>
public sealed record OpenProgram(string FileName, string DisplayName);

/// <summary>Programs with a window open now, so nobody has to find an executable on disk.</summary>
public interface IOpenPrograms
{
    IReadOnlyList<OpenProgram> List();
}

public sealed class OpenPrograms : IOpenPrograms
{
    // ApplicationFrameHost is the frame Windows puts around several Store apps, not one program.
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
    {
        "ApplicationFrameHost", "TextInputHost", "SystemSettings", "PanelOS.ControlCenter", "PanelHost",
    };

    public IReadOnlyList<OpenProgram> List()
    {
        var programs = new Dictionary<string, OpenProgram>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.MainWindowHandle == IntPtr.Zero || Ignored.Contains(process.ProcessName)) continue;
                    var file = process.ProcessName + ".exe";
                    programs.TryAdd(file, new(file, NameOf(process)));
                }
                catch (InvalidOperationException)
                {
                    // It closed while the list was being made.
                }
            }
        }
        return [.. programs.Values.OrderBy(program => program.DisplayName, StringComparer.CurrentCultureIgnoreCase)];
    }

    private static string NameOf(Process process)
    {
        try
        {
            if (process.MainModule?.FileName is { } path) return ApplicationPickerService.CreateDisplayName(path);
        }
        catch (Win32Exception)
        {
            // A program running as administrator does not say where it is.
        }
        return process.ProcessName;
    }
}
