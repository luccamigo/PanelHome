using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using PanelHost.Protocol;
using PanelOS.Windows.StreamDeck;

namespace PanelHost.Services;

internal sealed record ForegroundProgram(int Pid, string Path);

/// <summary><paramref name="Program"/> is an executable path, or a package family name for a Store app.</summary>
internal sealed record MicrophoneUse(string Program, DateTimeOffset Since);

/// <summary>Where the facts come from. Tests replace it.</summary>
internal interface IPcContextSource
{
    ForegroundProgram? Foreground();
    string? PathOf(int pid);
    /// <summary>Executables Windows itself recognizes as games.</summary>
    IReadOnlySet<string> Games();
    IReadOnlyList<MicrophoneUse> Microphones();
    string TitleOf(string path);
}

/// <summary>
/// Says whether a game is open, whether a call is going on and which Atalhos page goes with
/// the program in front. It reads only the path of the
/// program in front and what Windows already records for the user: never a window title,
/// a command line or the memory of another process.
/// </summary>
internal sealed class PcContextService(
    IPcContextSource source,
    TimeProvider? clock = null,
    Func<IReadOnlyList<StreamDeckPage>>? pages = null)
{
    /// <summary>A look at another window is shorter than this, and does not end the program's turn.</summary>
    internal static readonly TimeSpan ProgramGrace = TimeSpan.FromSeconds(10);

    /// <summary>A voice message or a dictation is over before this; a call is not.</summary>
    internal static readonly TimeSpan CallAfter = TimeSpan.FromSeconds(10);

    // Assistants that listen all day also hold the microphone, so only programs known for calls count.
    private static readonly Dictionary<string, string> CallPrograms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["discord"] = "Discord", ["discordptb"] = "Discord", ["discordcanary"] = "Discord",
        ["whatsapp"] = "WhatsApp", ["telegram"] = "Telegram", ["signal"] = "Signal",
        ["ms-teams"] = "Teams", ["teams"] = "Teams", ["zoom"] = "Zoom", ["skype"] = "Skype", ["slack"] = "Slack",
        ["ciscocollabhost"] = "Webex", ["webex"] = "Webex", ["ts3client_win64"] = "TeamSpeak", ["teamspeak"] = "TeamSpeak",
        ["chrome"] = "Chrome", ["msedge"] = "Edge", ["firefox"] = "Firefox", ["zen"] = "Zen Browser",
        ["brave"] = "Brave", ["opera"] = "Opera", ["vivaldi"] = "Vivaldi",
    };
    private static readonly (string Family, string Name)[] CallPackages =
    [
        ("WhatsAppDesktop_", "WhatsApp"), ("MSTeams_", "Teams"), ("MicrosoftTeams_", "Teams"), ("SkypeApp_", "Skype"),
        ("TelegramDesktop_", "Telegram"), ("Slack_", "Slack"),
    ];

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private ForegroundProgram? _game;
    private ForegroundProgram? _program;
    private DateTimeOffset _programSeen;

    internal PcContextStateMessage Read()
    {
        lock (_gate)
        {
            var front = source.Foreground();
            var page = Page(front);
            return new()
            {
                Game = Game(front), Call = Call(),
                Page = page?.Id, Program = page is null ? null : Clip(source.TitleOf(_program!.Path)),
            };
        }
    }

    /// <summary>A game counts once it came to the front, and until it closes: alt-tab does not end it.</summary>
    private string? Game(ForegroundProgram? front)
    {
        if (front is not null && front != _game && !IsLauncher(front.Path) && source.Games().Contains(front.Path)) _game = front;
        if (_game is not null && !string.Equals(source.PathOf(_game.Pid), _game.Path, StringComparison.OrdinalIgnoreCase)) _game = null;
        return _game is null ? null : Clip(source.TitleOf(_game.Path));
    }

    private StreamDeckPage? Page(ForegroundProgram? front)
    {
        var now = _clock.GetUtcNow();
        if (front is not null && PageOf(front) is not null)
        {
            _program = front;
            _programSeen = now;
        }
        if (_program is null) return null;
        if (now - _programSeen >= ProgramGrace || !string.Equals(source.PathOf(_program.Pid), _program.Path, StringComparison.OrdinalIgnoreCase))
            _program = null;
        // Looked up every time, so a page that was unlinked or deleted stops at once.
        return _program is null ? null : PageOf(_program);
    }

    private StreamDeckPage? PageOf(ForegroundProgram program) => pages?.Invoke().FirstOrDefault(
        page => string.Equals(page.Program, Path.GetFileName(program.Path), StringComparison.OrdinalIgnoreCase));

    private string? Call()
    {
        var latest = _clock.GetUtcNow() - CallAfter;
        return source.Microphones().Where(use => use.Since <= latest).OrderByDescending(use => use.Since)
            .Select(use => CallName(use.Program)).FirstOrDefault(name => name is not null);
    }

    private static string? CallName(string program) => program.Contains('\\')
        ? CallPrograms.GetValueOrDefault(Path.GetFileNameWithoutExtension(program))
        : CallPackages.FirstOrDefault(package => program.Contains(package.Family, StringComparison.OrdinalIgnoreCase)).Name;

    /// <summary>Windows lists some launchers together with their games, such as LeagueClientUx.</summary>
    private static bool IsLauncher(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return name.Contains("launcher", StringComparison.OrdinalIgnoreCase) || name.Contains("ClientUx", StringComparison.OrdinalIgnoreCase);
    }

    private static string Clip(string name) =>
        name.Length <= PcContextProtocolLimits.MaximumNameLength ? name : name[..PcContextProtocolLimits.MaximumNameLength];
}

internal sealed class WindowsPcContextSource : IPcContextSource
{
    private const string GamesKey = @"System\GameConfigStore\Children";
    private const string MicrophoneKey = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
    private const uint QueryLimitedInformation = 0x1000;

    private readonly Dictionary<string, string> _titles = new(StringComparer.OrdinalIgnoreCase);

    public ForegroundProgram? Foreground()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
        return pid != 0 && PathOf((int)pid) is { } path ? new((int)pid, path) : null;
    }

    public string? PathOf(int pid)
    {
        using var process = OpenProcess(QueryLimitedInformation, false, pid);
        if (process.IsInvalid) return null;
        var buffer = new char[1024];
        var length = buffer.Length;
        return QueryFullProcessImageName(process, 0, buffer, ref length) ? new string(buffer, 0, length) : null;
    }

    public IReadOnlySet<string> Games()
    {
        var games = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, entry) in Children(GamesKey))
            if (Value(entry, "MatchedExeFullPath") is string { Length: > 0 } path) games.Add(path);
        return games;
    }

    public IReadOnlyList<MicrophoneUse> Microphones()
    {
        // A crash or power cut can leave an old entry open, so one from before this boot does not count.
        var boot = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        var uses = new List<MicrophoneUse>();
        foreach (var key in new[] { MicrophoneKey, MicrophoneKey + @"\NonPackaged" })
            foreach (var (name, entry) in Children(key))
            {
                if (Value(entry, "LastUsedTimeStart") is not long start || start <= 0 ||
                    Value(entry, "LastUsedTimeStop") is not long stop || stop != 0) continue;
                var since = DateTimeOffset.FromFileTime(start);
                var program = name.Replace('#', '\\');
                if (since >= boot && IsRunning(program)) uses.Add(new(program, since));
            }
        return uses;
    }

    public string TitleOf(string path)
    {
        if (_titles.TryGetValue(path, out var known)) return known;
        var title = Path.GetFileNameWithoutExtension(path);
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            title = new[] { info.ProductName, info.FileDescription }.FirstOrDefault(text => !string.IsNullOrWhiteSpace(text))?.Trim() ?? title;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        _titles[path] = title;
        return title;
    }

    private static bool IsRunning(string program)
    {
        if (!program.Contains('\\')) return true;
        var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(program));
        foreach (var process in processes) process.Dispose();
        return processes.Length > 0;
    }

    private static IEnumerable<(string Name, RegistryKey Entry)> Children(string path)
    {
        using var parent = Registry.CurrentUser.OpenSubKey(path);
        if (parent is null) yield break;
        foreach (var name in parent.GetSubKeyNames())
        {
            using var entry = Open(parent, name);
            if (entry is not null) yield return (name, entry);
        }
    }

    /// <summary>An entry Windows removed or protected meanwhile is skipped: this must never end the session.</summary>
    private static RegistryKey? Open(RegistryKey parent, string name)
    {
        try { return parent.OpenSubKey(name); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    private static object? Value(RegistryKey entry, string name)
    {
        try { return entry.GetValue(name); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, [Out] char[] path, ref int length);
}
