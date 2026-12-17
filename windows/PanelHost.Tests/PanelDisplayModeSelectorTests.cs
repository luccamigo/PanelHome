using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PanelHost.Input;
using PanelHost.Protocol;
using PanelHost.Services;

namespace PanelHost.Tests;

[TestClass]
public sealed class PanelDisplayModeSelectorTests
{
    private static readonly DisplaySettingsMode[] DriverModes =
        [new(1920, 1080, 60), new(1920, 1200, 30), new(1920, 1200, 60), new(1280, 800, 60)];

    [TestMethod]
    public async Task Advertised_size_is_applied_at_60_hz_only_to_the_panel_monitor()
    {
        var display = new FakeDisplay();

        var size = await display.Selector().SelectAsync(1920, 1200, apply: true, CancellationToken.None);

        Assert.AreEqual(new PanelDisplaySize(1920, 1200), size);
        Assert.AreEqual((@"\\.\DISPLAY8", new DisplaySettingsMode(1920, 1200, 60)), display.Applied.Single());
    }

    [TestMethod]
    public async Task Size_that_is_not_advertised_keeps_the_default()
    {
        var display = new FakeDisplay();

        var size = await display.Selector().SelectAsync(2000, 1200, apply: true, CancellationToken.None);

        Assert.AreEqual(new PanelDisplaySize(1280, 800), size);
        Assert.AreEqual(0, display.Applied.Count);
    }

    [TestMethod]
    public async Task Refusal_by_Windows_reports_the_size_really_on_screen()
    {
        var display = new FakeDisplay { ApplyResult = -2 };

        var size = await display.Selector().SelectAsync(1920, 1200, apply: true, CancellationToken.None);

        Assert.AreEqual(new PanelDisplaySize(1280, 800), size);
    }

    [TestMethod]
    public async Task Monitor_already_in_use_is_only_reported()
    {
        var display = new FakeDisplay();

        var size = await display.Selector().SelectAsync(1920, 1200, apply: false, CancellationToken.None);

        Assert.AreEqual(new PanelDisplaySize(1280, 800), size);
        Assert.AreEqual(0, display.Applied.Count);
    }

    [TestMethod]
    public async Task Waits_for_the_monitor_and_gives_up_without_a_size()
    {
        var late = new FakeDisplay { PresentAfterWaits = 3 };
        Assert.AreEqual(
            new PanelDisplaySize(1920, 1080),
            await late.Selector().SelectAsync(1920, 1080, apply: true, CancellationToken.None));
        Assert.AreEqual(3, late.Waits);

        var absent = new FakeDisplay { PresentAfterWaits = int.MaxValue };
        Assert.IsNull(await absent.Selector().SelectAsync(1920, 1080, apply: true, CancellationToken.None));
        Assert.AreEqual(0, absent.Applied.Count);
    }

    [TestMethod]
    public async Task Service_announces_the_size_and_the_difference_when_running()
    {
        await using var exact = Service((width, height, _) => new PanelDisplaySize(width, height));
        await exact.StartAsync(new DesktopRequest(1920, 1200), CancellationToken.None);
        Assert.AreEqual((1920, 1200, false), (exact.Snapshot.Width, exact.Snapshot.Height, exact.Snapshot.SizeFallback));

        await using var other = Service((_, _, _) => new PanelDisplaySize(1280, 800));
        await other.StartAsync(new DesktopRequest(2000, 1200), CancellationToken.None);
        Assert.AreEqual((1280, 800, true), (other.Snapshot.Width, other.Snapshot.Height, other.Snapshot.SizeFallback));
    }

    [TestMethod]
    public async Task Service_selects_before_running_and_never_touches_an_adopted_monitor()
    {
        var applied = new List<bool>();
        PanelDisplayDriverDesktopService? service = null;
        var stateDuringSelection = new List<DesktopServiceState>();
        await using var created = service = Service((width, height, apply) =>
        {
            applied.Add(apply);
            stateDuringSelection.Add(service!.State);
            return new PanelDisplaySize(width, height);
        });

        await service.StartAsync(new DesktopRequest(1920, 1200), CancellationToken.None);
        await service.StartAsync(new DesktopRequest(1920, 1200), CancellationToken.None);
        await service.StartAsync(new DesktopRequest(), CancellationToken.None);

        CollectionAssert.AreEqual(new[] { true, false }, applied);
        Assert.IsTrue(stateDuringSelection.All(state => state == DesktopServiceState.Starting));
    }

    [TestMethod]
    public async Task Service_opens_in_the_default_size_when_the_selection_fails()
    {
        await using var service = Service((_, _, _) => throw new ExternalException("display"));

        var result = await service.StartAsync(new DesktopRequest(1920, 1200), CancellationToken.None);

        Assert.IsTrue(result.Succeeded);
        Assert.AreEqual(DesktopServiceState.Running, service.State);
        Assert.IsNull(service.Snapshot.SizeFallback);
    }

    [TestMethod]
    public async Task Cancelling_during_the_selection_removes_the_monitor()
    {
        var client = new FakePanelDisplayDriverClient();
        using var cancellation = new CancellationTokenSource();
        await using var service = new PanelDisplayDriverDesktopService(
            client, TextWriter.Null, modeSelector: new FakeSelector((_, _, _) =>
            {
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
                return null;
            }));

        await Assert.ThrowsExceptionAsync<OperationCanceledException>(
            () => service.StartAsync(new DesktopRequest(1920, 1200), cancellation.Token));

        Assert.AreEqual(1, client.DisconnectCount);
        Assert.AreEqual(DesktopServiceState.Stopped, service.State);
    }

    [TestMethod]
    public void Size_is_announced_only_when_negotiated_running_and_confirmed()
    {
        var confirmed = new DesktopServiceSnapshot(
            DesktopServiceState.Running, Width: 1280, Height: 800, SizeFallback: true);

        var message = DesktopProtocolMapper.CreateStateMessage(confirmed, includeMode: true);
        Assert.AreEqual((1280, 800, true), (message.Width, message.Height, message.SizeFallback));

        foreach (var silent in new[]
        {
            DesktopProtocolMapper.CreateStateMessage(confirmed),
            DesktopProtocolMapper.CreateStateMessage(confirmed with { SizeFallback = null }, includeMode: true),
            DesktopProtocolMapper.CreateStateMessage(
                confirmed with { State = DesktopServiceState.Stopping }, includeMode: true),
        })
        {
            Assert.AreEqual((null, null, null), (silent.Width, silent.Height, silent.SizeFallback));
        }
    }

    /// <summary>Read only: a wrong structure layout would give no modes or absurd ones.</summary>
    [TestMethod]
    public void Native_mode_list_is_readable()
    {
        Assert.AreEqual(220, Marshal.SizeOf<DevMode>());
        Assert.AreEqual(84, Marshal.SizeOf<DisplayConfigSourceDeviceName>());
        var modes = new WindowsDisplaySettingsNativeApi().GetModes(@"\\.\DISPLAY1");
        if (modes.Count == 0)
        {
            Assert.Inconclusive("No display on this machine.");
        }

        Assert.IsTrue(modes.All(mode => mode.Width is >= 320 and <= 16384 && mode.Height is >= 200 and <= 16384));
    }

    private static PanelDisplayDriverDesktopService Service(
        Func<int, int, bool, PanelDisplaySize?> select) =>
        new(new FakePanelDisplayDriverClient(), TextWriter.Null, modeSelector: new FakeSelector(select));

    private sealed class FakeSelector(Func<int, int, bool, PanelDisplaySize?> select) : IPanelDisplayModeSelector
    {
        public Task<PanelDisplaySize?> SelectAsync(
            int width, int height, bool apply, CancellationToken cancellationToken) =>
            Task.FromResult(select(width, height, apply));
    }

    /// <summary>The user's monitor (source 4) next to the PanelOS one (source 8).</summary>
    private sealed class FakeDisplay : IDisplayConfigNativeApi, IDisplaySettingsNativeApi
    {
        private DisplaySettingsMode _current = new(1280, 800, 60);

        internal int ApplyResult { get; init; }
        internal int PresentAfterWaits { get; init; }
        internal int Waits { get; private set; }
        internal List<(string Device, DisplaySettingsMode Mode)> Applied { get; } = [];

        private FakeDisplayConfigNativeApi Native => new(
            [Path(4, 10), Path(8, 11)],
            [Mode(4, 2560, 1440), Mode(8, _current.Width, _current.Height)],
            panelTargetId: Waits >= PresentAfterWaits ? 11u : 99u);

        internal WindowsPanelDisplayModeSelector Selector() => new(TextWriter.Null, this, this, _ =>
        {
            Waits++;
            return Task.CompletedTask;
        });

        public IReadOnlyList<DisplaySettingsMode> GetModes(string deviceName) => DriverModes;

        public int Apply(string deviceName, DisplaySettingsMode mode)
        {
            Applied.Add((deviceName, mode));
            if (ApplyResult == 0)
            {
                _current = mode;
            }

            return ApplyResult;
        }

        public int GetDisplayConfigBufferSizes(
            DisplayConfigQueryFlags flags, out uint pathCount, out uint modeCount) =>
            Native.GetDisplayConfigBufferSizes(flags, out pathCount, out modeCount);

        public int QueryDisplayConfig(
            DisplayConfigQueryFlags flags, ref uint pathCount, DisplayConfigPathInfo[] paths,
            ref uint modeCount, DisplayConfigModeInfo[] modes) =>
            Native.QueryDisplayConfig(flags, ref pathCount, paths, ref modeCount, modes);

        public int GetTargetDeviceName(ref DisplayConfigTargetDeviceName targetName) =>
            Native.GetTargetDeviceName(ref targetName);

        public int GetSourceDeviceName(ref DisplayConfigSourceDeviceName sourceName) =>
            Native.GetSourceDeviceName(ref sourceName);

        private static DisplayConfigPathInfo Path(uint source, uint target) => new()
        {
            SourceInfo = new DisplayConfigPathSourceInfo { Id = source },
            TargetInfo = new DisplayConfigPathTargetInfo { Id = target, TargetAvailable = true },
        };

        private static DisplayConfigModeInfo Mode(uint source, int width, int height) => new()
        {
            InfoType = DisplayConfigModeInfoType.Source,
            Id = source,
            ModeInfo = new DisplayConfigModeInfoUnion
            {
                SourceMode = new DisplayConfigSourceMode { Width = (uint)width, Height = (uint)height },
            },
        };
    }
}
