using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PanelOS.Windows.Host;

namespace PanelOS.ControlCenter.Tests;

/// <summary>Uses a small PowerShell process in the place of PanelHost.</summary>
[TestClass]
public sealed class WindowsPanelHostProcessControllerTests
{
    private const string Listen =
        "$e = New-Object Threading.EventWaitHandle($false, 'ManualReset', \"Local\\PanelOS-PanelHost-Stop-$PID\");";

    [TestMethod]
    public async Task AHostThatListensEndsByItself()
    {
        using var process = await StartAsync(Listen + "'ready'; [void]$e.WaitOne(); exit 7");
        Assert.IsTrue(await process.StopAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.AreEqual(7, process.ExitCode);
    }

    [DataTestMethod]
    [DataRow(Listen)]
    [DataRow("")]
    public async Task AHostThatIgnoresTheRequestOrDoesNotKnowItIsEndedInTime(string prefix)
    {
        using var process = await StartAsync(prefix + "'ready'; Start-Sleep 60; exit 7");
        var elapsed = Stopwatch.StartNew();
        Assert.IsTrue(await process.StopAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.IsTrue(elapsed.Elapsed < TimeSpan.FromSeconds(5.5), elapsed.Elapsed.ToString());
        Assert.AreNotEqual(7, process.ExitCode);
    }

    private static async Task<IPanelHostProcess> StartAsync(string script)
    {
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", script })
            start.ArgumentList.Add(argument);
        var process = new WindowsPanelHostProcessController().Start(start);
        var ready = new TaskCompletionSource();
        process.OutputReceived += (_, _) => ready.TrySetResult();
        process.BeginReadOutput();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
        return process;
    }
}
