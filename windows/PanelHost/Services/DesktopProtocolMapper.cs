using PanelHost.Protocol;

namespace PanelHost.Services;

internal static class DesktopProtocolMapper
{
    public static DesktopStateMessage CreateStateMessage(
        DesktopServiceSnapshot snapshot,
        long? touchGeneration = null,
        bool includeMode = false)
    {
        // Only a size confirmed on the live monitor is announced; the driver's own report is not.
        var announceMode = includeMode &&
            snapshot is { State: DesktopServiceState.Running, SizeFallback: not null, Width: > 0, Height: > 0 };
        return new()
        {
            State = snapshot.State switch
            {
                DesktopServiceState.Stopped => DesktopStates.Stopped,
                DesktopServiceState.Starting => DesktopStates.Starting,
                DesktopServiceState.Running => DesktopStates.Running,
                DesktopServiceState.Stopping => DesktopStates.Stopping,
                DesktopServiceState.Error => DesktopStates.Error,
                _ => throw new ArgumentOutOfRangeException(
                    nameof(snapshot),
                    snapshot.State,
                    null),
            },
            ErrorCode = snapshot.State == DesktopServiceState.Error
                ? snapshot.ErrorCode
                : null,
            Generation = snapshot.State == DesktopServiceState.Running
                ? touchGeneration
                : null,
            Width = announceMode ? snapshot.Width : null,
            Height = announceMode ? snapshot.Height : null,
            SizeFallback = announceMode ? snapshot.SizeFallback : null,
        };
    }

    public static DesktopStateMessage CreateErrorMessage(string errorCode) =>
        new()
        {
            State = DesktopStates.Error,
            ErrorCode = errorCode,
        };
}
