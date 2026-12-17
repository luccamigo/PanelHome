using System.Text;
using System.Text.Json;
using PanelHost.Protocol;
using PanelOS.Windows;
using PanelOS.Windows.Management;

namespace PanelHost.Services;

/// <summary>Where the numbers come from. Only files of this user on this PC; no login, no network.</summary>
internal sealed record AiUsageSources(string CodexSessions, string ClaudeUsage, string ClaudeProjects, string ClaudeCache)
{
    public static AiUsageSources ForCurrentUser()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var codex = Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } custom
            ? custom : Path.Combine(profile, ".codex");
        return new(
            Path.Combine(codex, "sessions"),
            Path.Combine(PanelOSPaths.LocalDataDirectory, ClaudeSettingsEntry.UsageStatusLine.FolderName, ClaudeUsageFile.FileName),
            Path.Combine(profile, ".claude", "projects"),
            Path.Combine(profile, ".claude.json"));
    }
}

/// <summary>
/// Reads the quota Codex writes in its own session files and, for Claude Code, the newest of the one its status line left
/// for PanelOS and the one it keeps in its own settings cache. The status line only runs in a terminal; the cache also
/// changes when another program drives Claude Code.
/// These files hold private data: only the quota numbers leave this class.
/// </summary>
internal sealed class AiUsageService(AiUsageSources sources, TimeProvider? time = null)
{
    /// <summary>A session that wrote something this recently counts as active.</summary>
    internal static readonly TimeSpan ActiveFor = TimeSpan.FromMinutes(5);
    private const int MaximumFilesRead = 8;
    /// <summary>Lines of one file that look like a quota and are not; past it the file has no reading.</summary>
    private const int MaximumLinesTried = 1000;
    private static readonly int[] TailSizes = [256 * 1024, 4 * 1024 * 1024];

    private sealed record Reading(long ReadAt, IReadOnlyList<AiUsageWindow> Windows);
    private sealed record Cached(long Length, DateTime WrittenAt, Reading? Reading);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private Dictionary<string, Cached> _codexCache = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Kept while the newest files have no quota line yet.</summary>
    private Reading? _codexLatest;
    private Cached? _claudeCache;
    private const int MaximumCacheBytes = 32 * 1024 * 1024;

    private long Now => _time.GetUtcNow().ToUnixTimeSeconds();

    public AiUsageStateMessage Read()
    {
        lock (_gate) return new() { Tools = [Guard("codex", ReadCodex), Guard("claude", ReadClaude)] };
    }

    /// <summary>A file in use or without permission costs one reading of one tool, never the session.</summary>
    private static AiUsageToolMessage Guard(string id, Func<AiUsageToolMessage> read)
    {
        try { return read() with { Id = id }; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return new() { Id = id, Status = AiUsageStatus.Waiting }; }
    }

    private AiUsageToolMessage ReadClaude()
    {
        // The button that turns the reading on covers both sources.
        if (ClaudeUsageFile.Read(sources.ClaudeUsage) is not { } usage) { _claudeCache = null; return new(); }
        var reading = ReadClaudeCache() is { } cached && cached.ReadAt > usage.ReadAt ? cached : new(usage.ReadAt, usage.Windows);
        // Only the modification time of the session files; their content is never opened.
        var active = Directory.Exists(sources.ClaudeProjects)
            ? CountActive(Directory.EnumerateDirectories(sources.ClaudeProjects)
                .SelectMany(project => Directory.EnumerateFiles(project, "*.jsonl")).Select(File.GetLastWriteTimeUtc))
            : 0;
        return Tool(active, reading);
    }

    /// <summary>Not a documented format: anything unexpected means no reading from here, and the status line still works.</summary>
    private Reading? ReadClaudeCache()
    {
        try
        {
            var file = new FileInfo(sources.ClaudeCache);
            if (!file.Exists || file.Length > MaximumCacheBytes) return null;
            if (_claudeCache is { } known && known.Length == file.Length && known.WrittenAt == file.LastWriteTimeUtc) return known.Reading;
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var json = JsonDocument.Parse(stream);
            _claudeCache = new(file.Length, file.LastWriteTimeUtc, ParseClaudeCache(json.RootElement));
        }
        // Caught in the middle of a write: the previous reading still holds.
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { }
        return _claudeCache?.Reading;
    }

    private Reading? ParseClaudeCache(JsonElement root)
    {
        if (Child(root, "cachedUsageUtilization") is not { } cache || Number(cache, "fetchedAtMs") is not { } fetched ||
            Child(cache, "utilization") is not { } limits) return null;
        var readAt = (long)(fetched / 1000);
        if (!ClaudeUsageFile.IsReadTime(readAt, Now)) return null;
        var windows = new List<AiUsageWindow>();
        foreach (var (name, minutes) in new[] { ("five_hour", 300), ("seven_day", 10080) })
        {
            if (Child(limits, name) is { } window && Number(window, "utilization") is { } used &&
                DateTimeOffset.TryParse(Text(window, "resets_at"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var resets) &&
                new AiUsageWindow(minutes, Math.Clamp(used, 0, 100), resets.ToUnixTimeSeconds()) is var valid && ClaudeUsageFile.IsValid(valid))
                windows.Add(valid);
        }
        return windows.Count == 0 ? null : new(readAt, windows);
    }

    private AiUsageToolMessage ReadCodex()
    {
        if (!Directory.Exists(sources.CodexSessions)) return new();
        // Asked file by file: the directory listing may keep an old time while Codex holds the file open.
        var files = Directory.EnumerateFiles(sources.CodexSessions, "rollout-*.jsonl", SearchOption.AllDirectories)
            .Select(path => (Path: path, WrittenAt: File.GetLastWriteTimeUtc(path)))
            .OrderByDescending(file => file.WrittenAt).ToList();
        var cache = new Dictionary<string, Cached>(StringComparer.OrdinalIgnoreCase);
        // Checked again: a reading taken while the clock was ahead must not outlive the correction.
        var latest = _codexLatest is { } kept && ClaudeUsageFile.IsReadTime(kept.ReadAt, Now) ? kept : null;
        foreach (var (path, writtenAt) in files.Take(MaximumFilesRead))
        {
            // No line can be newer than its file, so older files cannot win.
            if (latest is not null && new DateTimeOffset(writtenAt).ToUnixTimeSeconds() < latest.ReadAt) break;
            Cached entry;
            try
            {
                var length = new FileInfo(path).Length;
                entry = _codexCache.TryGetValue(path, out var known) && known.Length == length && known.WrittenAt == writtenAt
                    ? known : new(length, writtenAt, ReadLastQuota(path, Now));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            cache[path] = entry;
            if (entry.Reading is { } reading && ClaudeUsageFile.IsReadTime(reading.ReadAt, Now) && (latest is null || reading.ReadAt > latest.ReadAt)) latest = reading;
        }
        _codexCache = cache;
        _codexLatest = latest;
        return Tool(CountActive(files.Select(file => file.WrittenAt)), latest);
    }

    private int CountActive(IEnumerable<DateTime> times)
    {
        var since = _time.GetUtcNow().UtcDateTime - ActiveFor;
        return Math.Min(times.Count(written => written >= since), AiUsageProtocolLimits.MaximumSessions);
    }

    private AiUsageToolMessage Tool(int activeSessions, Reading? reading)
    {
        var now = Now;
        // The only way out to the tablet, which refuses the whole message over one impossible date.
        var windows = reading is not null && ClaudeUsageFile.IsReadTime(reading.ReadAt, now)
            ? reading.Windows.Where(window => ClaudeUsageFile.EndsInTime(window, now)).Take(AiUsageProtocolLimits.MaximumWindows).ToList() : [];
        if (reading is null || windows.Count == 0) return new() { Status = AiUsageStatus.Waiting, ActiveSessions = activeSessions };
        return new()
        {
            Status = AiUsageStatus.Ready,
            ActiveSessions = activeSessions,
            ReadAt = reading.ReadAt,
            Windows = windows.Select(window => new AiUsageWindowMessage
            {
                Minutes = window.Minutes,
                UsedPercent = (int)Math.Round(window.UsedPercent, MidpointRounding.AwayFromZero),
                ResetsAt = window.ResetsAt,
                Renewed = window.ResetsAt <= now,
            }).ToList(),
        };
    }

    private static Reading? ReadLastQuota(string path, long now)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = stream.Length;
        foreach (var size in TailSizes)
        {
            var start = Math.Max(0, length - size);
            stream.Seek(start, SeekOrigin.Begin);
            var bytes = new byte[length - start];
            var count = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (LastQuota(bytes.AsSpan(0, count), now) is { } reading) return reading;
            if (start == 0) break;
        }
        return null;
    }

    /// <summary>From the end to the start. A cut first or last line is not valid JSON and is skipped.</summary>
    private static Reading? LastQuota(ReadOnlySpan<byte> tail, long now)
    {
        var tried = 0;
        while (!tail.IsEmpty && tried < MaximumLinesTried)
        {
            var newline = tail.LastIndexOf((byte)'\n');
            var line = tail[(newline + 1)..];
            tail = newline < 0 ? default : tail[..newline];
            if (line.IndexOf("\"token_count\""u8) < 0 || line.IndexOf("\"rate_limits\""u8) < 0) continue;
            tried++;
            if (ParseQuota(line) is { } reading && ClaudeUsageFile.IsReadTime(reading.ReadAt, now)) return reading;
        }
        return null;
    }

    private static Reading? ParseQuota(ReadOnlySpan<byte> line)
    {
        try
        {
            using var json = JsonDocument.Parse(Encoding.UTF8.GetString(line), new JsonDocumentOptions { MaxDepth = 32 });
            var root = json.RootElement;
            if (Text(root, "type") != "event_msg" || Child(root, "payload") is not { } payload ||
                Text(payload, "type") != "token_count" || Child(payload, "rate_limits") is not { } limits ||
                Text(limits, "limit_id") is not (null or "codex") ||
                !DateTimeOffset.TryParse(Text(root, "timestamp"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var at)) return null;
            var windows = new List<AiUsageWindow>();
            foreach (var name in new[] { "primary", "secondary" })
            {
                if (Child(limits, name) is { } window && Number(window, "used_percent") is { } used &&
                    Number(window, "window_minutes") is { } minutes && Number(window, "resets_at") is { } resets &&
                    minutes is > 0 and <= 527040 && resets is > 0 and < 253402300800 &&
                    new AiUsageWindow((int)minutes, Math.Clamp(used, 0, 100), (long)resets) is var valid && ClaudeUsageFile.IsValid(valid))
                    windows.Add(valid);
            }
            return windows.Count == 0 ? null : new(at.ToUnixTimeSeconds(), windows.DistinctBy(window => window.Minutes).OrderBy(window => window.Minutes).ToList());
        }
        // InvalidOperationException: a string with half a surrogate pair.
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return null; }
    }

    private static JsonElement? Child(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var child) && child.ValueKind == JsonValueKind.Object ? child : null;
    private static string? Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var child) && child.ValueKind == JsonValueKind.String ? child.GetString() : null;
    private static double? Number(JsonElement value, string name) =>
        value.TryGetProperty(name, out var child) && child.ValueKind == JsonValueKind.Number && child.TryGetDouble(out var number) ? number : null;
}
