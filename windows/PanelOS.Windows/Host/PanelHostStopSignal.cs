namespace PanelOS.Windows.Host;

/// <summary>
/// Asks a running PanelHost to end by itself. It has no console window, so
/// there is no Ctrl+C to send, and killing it would skip its cleanup, such as
/// closing a microphone the tablet opened.
/// </summary>
public static class PanelHostStopSignal
{
    /// <summary>Created by the host and kept for as long as it runs.</summary>
    public static EventWaitHandle Create() =>
        new(false, EventResetMode.ManualReset, NameFor(Environment.ProcessId));

    /// <summary>False when that process does not listen: an older version, or one still starting.</summary>
    public static bool TrySend(int processId)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(NameFor(processId), out var signal)) return false;
            using (signal) return signal.Set();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string NameFor(int processId) => $@"Local\PanelOS-PanelHost-Stop-{processId}";
}
