using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PanelHost.Services;

namespace PanelHost.Tests;

/// <summary>
/// The FPS card counts presents in a fixed window of event time. These tests replay synthetic ETW timelines
/// (the host cannot open a real trace without administrator rights) including the burst delivery that made a
/// steady 165 fps game read 40, 200 and 340.
/// </summary>
[TestClass]
public sealed class PresentRateTests
{
    private static void Feed(ForegroundPresentsCounter counter, int pid, double fromMs, double toMs, double hz)
    {
        var step = 1000.0 / hz;
        for (var t = fromMs; t < toMs; t += step) counter.Record(pid, t);
    }

    [TestMethod]
    public void A_steady_165_fps_game_reads_165_whatever_the_delivery_pattern()
    {
        var counter = new ForegroundPresentsCounter();
        counter.Sample(10, "jogo");

        // Events are timestamped at 165 Hz but handed over in chunks of very different sizes, as ETW buffers are.
        var chunks = new[] { 250.0, 2000, 120, 900, 3000, 50, 700, 1500 };
        var t = 0.0;
        var readings = new List<double>();
        foreach (var chunk in chunks)
        {
            Feed(counter, 10, t, t + chunk, 165);
            t += chunk;
            var sample = counter.Sample(10, "jogo");
            if (sample.State == "measuring") readings.Add(sample.PresentsPerSecond!.Value);
        }

        Assert.IsTrue(readings.Count >= 5, "it measures once a second of event time was observed");
        foreach (var reading in readings) Assert.AreEqual(165, reading, 1.5, string.Join(",", readings));
    }

    [TestMethod]
    public void Burst_delivery_no_longer_swings_between_a_fraction_and_a_multiple_of_the_real_rate()
    {
        var counter = new ForegroundPresentsCounter();
        counter.Sample(10, "jogo");
        Feed(counter, 10, 0, 3000, 165); // three seconds delivered at once, then nothing for the next sample
        var burst = counter.Sample(10, "jogo");
        Assert.AreEqual("measuring", burst.State);
        Assert.AreEqual(165, burst.PresentsPerSecond!.Value, 1.5);

        // The next sample arrives before any new event: the answer must not collapse to 0 or double.
        var again = counter.Sample(10, "jogo");
        Assert.AreEqual(165, again.PresentsPerSecond!.Value, 1.5);
    }

    [TestMethod]
    public void Other_processes_never_add_to_the_foreground_rate_but_they_keep_the_clock_moving()
    {
        var counter = new ForegroundPresentsCounter();
        counter.Sample(10, "jogo", new Dictionary<int, long> { [10] = 1 });
        Feed(counter, 10, 0, 4000, 60);
        Feed(counter, 99, 0, 4000, 144); // the compositor or another window
        Assert.AreEqual(60, counter.Sample(10, "jogo", new Dictionary<int, long> { [10] = 1 }).PresentsPerSecond!.Value, 1.0);

        // The game stops presenting while the rest of the system keeps going: nothing is invented.
        Feed(counter, 99, 4000, 7000, 144);
        Assert.AreEqual("no_app", counter.Sample(10, "jogo", new Dictionary<int, long> { [10] = 1 }).State);
    }

    [TestMethod]
    public void The_median_of_the_last_three_windows_ignores_a_single_odd_second()
    {
        var counter = new ForegroundPresentsCounter();
        counter.Sample(10, "jogo");
        Feed(counter, 10, 0, 3000, 60);
        counter.Sample(10, "jogo");
        Feed(counter, 10, 3000, 4000, 60);
        Assert.AreEqual(60, counter.Sample(10, "jogo").PresentsPerSecond!.Value, 1.0);
        Feed(counter, 10, 4000, 5000, 20); // one slow second (a loading hitch)
        Assert.AreEqual(60, counter.Sample(10, "jogo").PresentsPerSecond!.Value, 1.0, "median of (60, 60, 20)");
    }

    [TestMethod]
    public void No_events_or_not_enough_event_time_shows_no_data_never_zero()
    {
        var counter = new ForegroundPresentsCounter();
        Assert.AreEqual("no_app", counter.Sample(10, "jogo").State);
        Assert.AreEqual("no_app", counter.Sample(10, "jogo").State);
        Assert.IsNull(counter.Sample(10, "jogo").PresentsPerSecond);
        counter.Record(10, 0);
        counter.Record(10, 300); // less than a window observed
        Assert.AreEqual("no_app", counter.Sample(10, "jogo").State);
        Assert.AreEqual("no_app", counter.Sample(0, null).State, "no foreground process");
        counter.Record(10, double.NaN);
        counter.Record(10, double.PositiveInfinity);
        Assert.AreEqual("no_app", counter.Sample(10, "jogo").State);
    }

    [TestMethod]
    public void Switching_foreground_or_reusing_its_pid_warms_up_instead_of_misattributing()
    {
        var counter = new ForegroundPresentsCounter();
        var both = new Dictionary<int, long> { [1] = 10, [2] = 20 };
        counter.Sample(1, "a", both);
        Feed(counter, 1, 0, 3000, 60);
        Feed(counter, 2, 0, 3000, 30);
        Assert.AreEqual(60, counter.Sample(1, "a", both).PresentsPerSecond!.Value, 1.0);

        Assert.AreEqual("no_app", counter.Sample(2, "b", both).State, "new target: the old window is not reused");
        Feed(counter, 2, 3000, 6000, 30);
        Assert.AreEqual(30, counter.Sample(2, "b", both).PresentsPerSecond!.Value, 1.0);

        Assert.AreEqual("no_app", counter.Sample(2, "b", new Dictionary<int, long> { [2] = 99 }).State, "same pid, new process identity");
    }

    [TestMethod]
    public void Direct_presents_take_priority_and_departed_or_reused_children_are_excluded()
    {
        var counter = new ForegroundPresentsCounter();
        var family = new Dictionary<int, long> { [1] = 10, [2] = 20 };
        counter.Sample(1, "browser", family);
        Feed(counter, 2, 0, 3000, 20); // only the GPU child presents
        Assert.AreEqual(20, counter.Sample(1, "browser", family).PresentsPerSecond!.Value, 1.0, "family fallback");

        for (var second = 3000; second < 6000; second += 1000)
        {
            Feed(counter, 1, second, second + 1000, 10);
            Feed(counter, 2, second, second + 1000, 20);
            counter.Sample(1, "browser", family);
        }

        Assert.AreEqual(10, counter.Sample(1, "browser", family).PresentsPerSecond!.Value, 1.0, "direct presents win, no double counting");

        family[2] = 30; // pid reused by another process: its past events must not count
        Feed(counter, 2, 6000, 9000, 20);
        Assert.AreEqual("no_app", counter.Sample(1, "browser", family).State, "the old pid-2 events are gone and direct presents stopped");
    }

    [TestMethod]
    public void Fallback_sums_only_tracked_same_family_processes()
    {
        var counter = new ForegroundPresentsCounter();
        var family = new Dictionary<int, long> { [1] = 1, [2] = 2, [3] = 3 };
        counter.Sample(1, "browser", family);
        Feed(counter, 2, 0, 3000, 30);
        Feed(counter, 3, 0, 3000, 30);
        Feed(counter, 99, 0, 3000, 100);
        Assert.AreEqual(60, counter.Sample(1, "browser", family).PresentsPerSecond!.Value, 1.0);
    }

    [TestMethod]
    public void Recorded_browser_trace_still_reads_about_sixty()
    {
        using var roles = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "browser-process-roles.json")));
        var nodes = roles.RootElement.EnumerateArray().Select(e => new ForegroundProcessNode(
            e.GetProperty("pid").GetInt32(), e.GetProperty("parentPid").GetInt32(), e.GetProperty("name").GetString()!)).ToArray();
        var family = ForegroundProcessFamily.Select(4000, nodes, id => id == 4000 ? 1 : 2);
        var counter = new ForegroundPresentsCounter();
        counter.Sample(4000, "browser", family);
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "TestData", "browser-etw-pids.jsonl"));
        var seconds = JsonDocument.Parse(lines[0]).RootElement.GetProperty("elapsedSeconds").GetDouble();
        foreach (var line in lines.Skip(1))
        {
            using var doc = JsonDocument.Parse(line);
            var row = doc.RootElement;
            var count = row.GetProperty("presentEvents").GetInt32();
            for (var i = 0; i < count; i++) counter.Record(row.GetProperty("pid").GetInt32(), i * seconds * 1000.0 / count);
        }

        var sample = counter.Sample(4000, "browser", family);
        Assert.AreEqual("measuring", sample.State);
        Assert.AreEqual("browser", sample.AppName);
        Assert.AreEqual(59.8, sample.PresentsPerSecond!.Value, 1.5);
    }
}
