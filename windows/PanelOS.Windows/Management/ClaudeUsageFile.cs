using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PanelOS.Windows.Management;

/// <param name="ResetsAt">Unix seconds.</param>
public sealed record AiUsageWindow(int Minutes, double UsedPercent, long ResetsAt);
/// <param name="ReadAt">Unix seconds of the last accepted reading; zero while Claude Code has not reported yet.</param>
public sealed record ClaudeUsage(long ReadAt, IReadOnlyList<AiUsageWindow> Windows);

/// <summary>
/// The Claude Code status line hands its quota to the command configured in settings.json. This is that command and the
/// small file it keeps: two percentages, their reset times and when they were read. Nothing else from the input is stored.
/// The file existing means the user turned the reading on; only the installer creates it. A status line changes the file in
/// place while holding it alone, so two sessions never merge over each other and none can bring a deleted file back.
/// </summary>
public static class ClaudeUsageFile
{
    public const string FileName = "usage.json";
    public const string StatusLineArgument = "statusline";
    private const int MaximumInput = 256 * 1024;
    private const int MaximumFile = 4096;
    private const long SameWindowSeconds = 300;
    private const long StaleSeconds = 24 * 3600;
    private const int Attempts = 50;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(20);
    private static readonly (string Name, int Minutes, string Label)[] Known =
        [("five_hour", 300, "5 h"), ("seven_day", 10080, "7 dias")];

    /// <summary>Null when the reading is off. An unreadable file counts as on and without a reading.</summary>
    public static ClaudeUsage? Read(string path)
    {
        try
        {
            using var stream = WhenFree(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
            return ReadFrom(stream);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return Empty; }
    }

    private static ClaudeUsage Empty => new(0, []);
    public static void Create(string path) => File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(Empty));

    /// <summary>Turns the reading off. Throws when the file is still there, so nobody reports "off" while it can be read.</summary>
    public static void Delete(string path)
    {
        try { WhenFree(() => { File.Delete(path); return true; }); }
        catch (DirectoryNotFoundException) { }
    }

    private static ClaudeUsage ReadFrom(FileStream stream)
    {
        if (stream.Length is 0 or > MaximumFile) return Empty;
        try
        {
            var usage = JsonSerializer.Deserialize<ClaudeUsage>(stream);
            return usage is { ReadAt: >= 0, Windows: not null } && usage.Windows.All(window => window is not null && IsValid(window))
                ? usage : Empty;
        }
        catch (JsonException) { return Empty; }
    }

    /// <summary>Another process holds the file for a moment at most; waits up to about a second.</summary>
    private static T WhenFree<T>(Func<T> action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return action(); }
            catch (IOException error) when (attempt < Attempts && error is not (FileNotFoundException or DirectoryNotFoundException))
            { Thread.Sleep(RetryDelay); }
        }
    }

    public static bool IsValid(AiUsageWindow window) =>
        window.Minutes is > 0 and <= 527040 && window.UsedPercent is >= 0 and <= 100 && window.ResetsAt is > 0 and < 253402300800;

    /// <summary>A day of slack for a clock that was wrong.</summary>
    public static bool IsReadTime(long readAt, long now) => readAt > 0 && readAt <= now + StaleSeconds;
    /// <summary>No window ends later than its own length from now.</summary>
    private static bool EndsInTime(AiUsageWindow window, long now) => window.ResetsAt <= now + window.Minutes * 60L + StaleSeconds;

    /// <summary>The status line itself: keeps the quota and prints it. Never fails and never prints an error.</summary>
    public static async Task RunStatusLineAsync(TextReader input, TextWriter output, string path, DateTimeOffset now)
    {
        try
        {
            var buffer = new char[4096];
            var text = new StringBuilder();
            for (int count; (count = await input.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0;)
            {
                if (text.Length + count > MaximumInput) return;
                text.Append(buffer, 0, count);
            }
            // A byte order mark may come first, decoded with whatever code page the console has.
            var json = text.ToString();
            var start = json.IndexOf('{');
            if (start < 0) return;
            var reported = Parse(json[start..]);
            if (reported.Count == 0) return;
            Store(path, reported, now.ToUnixTimeSeconds());
            // ASCII only: the console code page is not UTF-8 on every PC.
            await output.WriteAsync(string.Join(" | ", reported.Select(window =>
                Known.First(known => known.Minutes == window.Minutes).Label + ": " +
                Math.Round(window.UsedPercent).ToString(CultureInfo.InvariantCulture) + "%"))).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
    }

    private static List<AiUsageWindow> Parse(string text)
    {
        using var json = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
        var found = new List<AiUsageWindow>();
        if (json.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Object) return found;
        foreach (var (name, minutes, _) in Known)
        {
            if (limits.TryGetProperty(name, out var window) && window.ValueKind == JsonValueKind.Object &&
                window.TryGetProperty("used_percentage", out var used) && used.ValueKind == JsonValueKind.Number && used.TryGetDouble(out var percent) &&
                window.TryGetProperty("resets_at", out var resets) && resets.ValueKind == JsonValueKind.Number && resets.TryGetInt64(out var resetsAt) &&
                new AiUsageWindow(minutes, Math.Clamp(percent, 0, 100), resetsAt) is var valid && IsValid(valid))
                found.Add(valid);
        }
        return found;
    }

    /// <summary>
    /// Every open session reports the last answer it got, so an idle one may repeat an old number. Within a window the use
    /// only grows: an earlier window is old, and so is a smaller number for the same window unless the stored one is over a day old.
    /// Null when nothing was accepted.
    /// </summary>
    private static ClaudeUsage? Merge(ClaudeUsage stored, List<AiUsageWindow> reported, long now)
    {
        // A date no real reading can have would hold its number forever.
        stored = IsReadTime(stored.ReadAt, now) ? stored with { Windows = stored.Windows.Where(window => EndsInTime(window, now)).ToList() } : Empty;
        var accepted = reported.Where(window =>
        {
            if (window.ResetsAt <= now || !EndsInTime(window, now)) return false;
            var old = stored.Windows.FirstOrDefault(candidate => candidate.Minutes == window.Minutes);
            if (old is null || window.ResetsAt > old.ResetsAt + SameWindowSeconds) return true;
            return window.ResetsAt >= old.ResetsAt - SameWindowSeconds &&
                (window.UsedPercent >= old.UsedPercent || now - stored.ReadAt > StaleSeconds);
        }).ToList();
        return accepted.Count == 0 ? null : new(now, accepted
            .Concat(stored.Windows.Where(old => accepted.All(window => window.Minutes != old.Minutes)))
            .OrderBy(window => window.Minutes).ToList());
    }

    private static void Store(string path, List<AiUsageWindow> reported, long now)
    {
        try
        {
            // FileMode.Open never creates: turned off while this session was open, it leaves nothing behind.
            using var stream = WhenFree(() => new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None));
            if (Merge(ReadFrom(stream), reported, now) is not { } merged) return;
            stream.SetLength(0);
            stream.Write(JsonSerializer.SerializeToUtf8Bytes(merged));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
