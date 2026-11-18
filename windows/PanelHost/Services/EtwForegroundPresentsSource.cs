using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;
using PanelHost.Protocol;

namespace PanelHost.Services;

/// <summary>
/// Presents per second of the foreground app, counted from the ETW events' own timestamps.
/// </summary>
/// <remarks>
/// <para>
/// A real-time ETW session hands events over in buffer-sized bursts. Dividing "events that arrived since the last
/// sample" by the wall time between samples therefore swings wildly (one second gets two buffers, the next gets a
/// quarter of one), which is how a steady 165 fps game read 40, 200 and 340 on the tablet. The count is now taken
/// over a fixed trailing window of event time (the events' own timestamps), so delivery jitter does not matter.
/// </para>
/// <para>
/// Event 184 of Microsoft-Windows-DxgKrnl is task "Present" (keyword 0x8000000): one event per present submitted
/// by the process. Optional diagnostics (environment variable <c>PANELOS_FPS_TRACE</c> = a file path) also count
/// Flip (168) and FlipMultiPlaneOverlay (252) per process once per second, to compare against a reference tool.
/// </para>
/// </remarks>
internal sealed class EtwForegroundPresentsSource : IDisposable
{
    internal const string TraceVariable = "PANELOS_FPS_TRACE";
    private const int PresentEvent = 184;
    private const int FlipEvent = 168;
    private const int FlipOverlayEvent = 252;
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(2);

    private TraceEventSession? _session;
    private Task? _consumer;
    private readonly ForegroundPresentsCounter _counter = new();
    private readonly string? _tracePath = Environment.GetEnvironmentVariable(TraceVariable);
    private readonly ConcurrentDictionary<(int Pid, int Id), long> _diagnostics = new();
    private long _lastEventTicks = Stopwatch.GetTimestamp();
    private volatile bool _available;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);

    internal void Start()
    {
        try
        {
            _session = new TraceEventSession($"PanelOS.ForegroundPresents.{Environment.ProcessId}.{Guid.NewGuid():N}") { StopOnDispose = true };
            var diagnostics = !string.IsNullOrWhiteSpace(_tracePath);
            _session.Source.Dynamic.All += e =>
            {
                var id = (int)e.ID;
                if (id == PresentEvent)
                {
                    Interlocked.Exchange(ref _lastEventTicks, Stopwatch.GetTimestamp());
                    _counter.Record(e.ProcessID, e.TimeStampRelativeMSec);
                }

                if (diagnostics && id is PresentEvent or FlipEvent or FlipOverlayEvent)
                {
                    _diagnostics.AddOrUpdate((e.ProcessID, id), 1, (_, n) => n + 1);
                }
            };
            _session.EnableProvider("Microsoft-Windows-DxgKrnl", TraceEventLevel.Informational, 0x8000000UL,
                new TraceEventProviderOptions
                {
                    EventIDsToEnable = diagnostics ? new List<int> { PresentEvent, FlipEvent, FlipOverlayEvent } : new List<int> { PresentEvent },
                });
            _available = true;
            _consumer = Task.Run(() =>
            {
                try { _session.Source.Process(); }
                catch (Exception) { }
                finally { _available = false; }
            });
        }
        catch (Exception) { _available = false; }
    }

    internal FpsTelemetry Sample()
    {
        if (!_available) return new();
        GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
        string? name = null;
        try { using var process = Process.GetProcessById((int)pid); name = process.ProcessName; }
        catch (ArgumentException) { }
        catch (System.ComponentModel.Win32Exception) { }
        var sample = _counter.Sample((int)pid, name, ForegroundProcessFamily.Read((int)pid));

        // The event clock only moves when events arrive: if the session went quiet, there is nothing to measure.
        var quiet = Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastEventTicks)) > StaleAfter;
        if (quiet) sample = new() { State = "no_app" };
        WriteTrace((int)pid, name, sample);
        return sample;
    }

    private void WriteTrace(int foregroundPid, string? name, FpsTelemetry sample)
    {
        if (string.IsNullOrWhiteSpace(_tracePath)) return;
        try
        {
            var snapshot = _diagnostics.ToArray();
            foreach (var entry in snapshot) _diagnostics.TryRemove(entry.Key, out _);
            var lines = snapshot.GroupBy(e => e.Key.Pid).Where(g => g.Key == foregroundPid || g.Sum(e => e.Value) >= 30)
                .Select(g => string.Join(';',
                    DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    $"pid={g.Key}",
                    g.Key == foregroundPid ? $"foreground={name}" : "foreground=",
                    $"present184={g.Where(e => e.Key.Id == PresentEvent).Sum(e => e.Value)}",
                    $"flip168={g.Where(e => e.Key.Id == FlipEvent).Sum(e => e.Value)}",
                    $"flipOverlay252={g.Where(e => e.Key.Id == FlipOverlayEvent).Sum(e => e.Value)}",
                    $"shownOnTablet={sample.State}:{sample.PresentsPerSecond?.ToString(CultureInfo.InvariantCulture)}"));
            File.AppendAllLines(_tracePath, lines);
        }
        catch (Exception) { /* diagnostics must never affect telemetry */ }
    }

    public void Dispose()
    {
        _available = false;
        _session?.Dispose();
        try { _consumer?.Wait(TimeSpan.FromSeconds(3)); }
        catch (AggregateException) { }
    }
}

/// <summary>
/// Counts presents in a fixed trailing window of event time and smooths the result with a median of three.
/// </summary>
internal sealed class ForegroundPresentsCounter
{
    /// <summary>Length of the trailing window, in event-time milliseconds.</summary>
    internal const double WindowMs = 1000;
    private const double KeepMs = 3 * WindowMs;
    private const int MedianOf = 3;

    /// <summary>An event exactly one window old is outside it; the tolerance keeps floating point from deciding.</summary>
    private const double BoundaryToleranceMs = 0.01;

    private readonly object _gate = new();
    private int _pid;
    private long _identity;
    private Dictionary<int, long> _targets = new();
    private readonly Dictionary<int, List<double>> _events = new();
    private readonly List<double> _recent = [];
    private double _clock = double.NegativeInfinity;
    private double _attributedSince = double.NegativeInfinity;

    /// <summary>
    /// A present event. <paramref name="timestampMs"/> is the event's own time (ETW relative timestamp), not the
    /// moment it was delivered. Every process advances the clock; only tracked processes are stored.
    /// </summary>
    internal void Record(int pid, double timestampMs)
    {
        if (!double.IsFinite(timestampMs)) return;
        lock (_gate)
        {
            if (timestampMs > _clock) _clock = timestampMs;
            if (!double.IsFinite(_attributedSince)) _attributedSince = timestampMs;
            if (pid <= 0 || !_targets.ContainsKey(pid)) return;
            if (!_events.TryGetValue(pid, out var list)) _events[pid] = list = [];
            list.Add(timestampMs);
            if (list.Count > 50_000) list.RemoveAll(t => t < _clock - KeepMs);
        }
    }

    internal FpsTelemetry Sample(int pid, string? name, IReadOnlyDictionary<int, long>? family = null)
    {
        lock (_gate)
        {
            family ??= pid > 0 ? new Dictionary<int, long> { [pid] = 0 } : new Dictionary<int, long>();
            var hasIdentity = family.TryGetValue(pid, out var identity);
            var changed = pid != _pid || identity != _identity;

            // A process id that was reused, or a child that left, must not keep counting for the new target.
            foreach (var id in _events.Keys.ToArray())
            {
                if (!(family.TryGetValue(id, out var current) && _targets.TryGetValue(id, out var previous) && current == previous))
                {
                    _events.Remove(id);
                }
            }

            _targets = new Dictionary<int, long>(family);
            if (changed || !hasIdentity || pid <= 0)
            {
                _events.Clear();
                _recent.Clear();
                _pid = pid;
                _identity = identity;
                _attributedSince = _clock;
                return new() { State = "no_app" };
            }

            if (!double.IsFinite(_attributedSince) && double.IsFinite(_clock)) _attributedSince = _clock;

            // Not enough event time observed since this app became the target: warm up instead of guessing.
            if (!double.IsFinite(_clock) || !double.IsFinite(_attributedSince) || _clock - _attributedSince < WindowMs)
            {
                return new() { State = "no_app" };
            }

            var from = _clock - WindowMs;
            int CountOf(int id) => _events.TryGetValue(id, out var list) ? list.Count(t => t > from + BoundaryToleranceMs && t <= _clock) : 0;
            foreach (var list in _events.Values) list.RemoveAll(t => t < _clock - KeepMs);

            // Direct presents take priority to avoid double counting; otherwise this is the app family's
            // presentation rate (a browser GPU process may compose multiple tabs), never video FPS.
            var count = CountOf(pid);
            if (count == 0) count = family.Keys.Where(id => id != pid).Sum(CountOf);
            if (count == 0)
            {
                _recent.Clear();
                return new() { State = "no_app" };
            }

            var rate = count * 1000.0 / WindowMs;
            if (!double.IsFinite(rate) || rate <= 0 || rate > 10000) return new() { State = "no_app" };
            _recent.Add(rate);
            if (_recent.Count > MedianOf) _recent.RemoveAt(0);
            var ordered = _recent.OrderBy(x => x).ToArray();
            return new() { State = "measuring", AppName = name, PresentsPerSecond = Math.Round(ordered[ordered.Length / 2], 1) };
        }
    }
}
