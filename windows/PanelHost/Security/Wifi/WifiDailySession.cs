using PanelHost.Transport;

namespace PanelHost.Security.Wifi;

// The everyday WiFi session. Control carries the normal panel session with the WiFi limits of PanelClientSession
// (no display, touch, microphone, permissions or process termination); Video is always refused.
internal static class WifiDailySession
{
    public static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(15);

    public static async Task RunAsync(MultiplexedTransportSession session, AuthorizedWifiPeer peer, Action disconnect,
        Func<IPanelConnection, CancellationToken, Task> servePanel, CancellationToken token, TimeProvider? clock = null)
    {
        if ((peer.Capabilities & WifiBenchSession.PanelReadCapability) == 0) throw new InvalidDataException("WiFi panel capability required.");
        using var heartbeat = new CancellationTokenSource(HeartbeatTimeout, clock ?? TimeProvider.System);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, peer.Revoked, heartbeat.Token);
        // Closing the socket also ends a write that a dead tablet never acknowledges.
        using var close = lifetime.Token.Register(disconnect);
        var refuseVideo = WifiBenchSession.RejectVideoAsync(session, lifetime.Token);
        try
        {
            await using var control = await session.AcceptChannelAsync(PanelChannelId.Control, lifetime.Token).ConfigureAwait(false);
            var rate = new WifiBenchSession.ControlRate(clock);
            var limited = new WifiControlStream(control, bytes =>
            {
                lifetime.Token.ThrowIfCancellationRequested();
                rate.Record(bytes);
                heartbeat.CancelAfter(HeartbeatTimeout);
            });
            await using var connection = new StreamPanelConnection(PanelChannelId.Control, limited, "Wi-Fi", ownsStream: false);
            await servePanel(connection, lifetime.Token).ConfigureAwait(false);
        }
        finally
        {
            lifetime.Cancel();
            try { await refuseVideo.ConfigureAwait(false); }
            catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { }
        }
    }
}

// Reports every complete incoming line with the bytes received since the last one, before the panel session sees it.
// Bytes of a line that never ends are limited by the line reader itself and do not count as a sign of life.
internal sealed class WifiControlStream(Stream inner, Action<int> lineReceived) : Stream
{
    private int _pending;

    private void Observe(ReadOnlySpan<byte> received)
    {
        while (received.IndexOf((byte)'\n') is var end and >= 0)
        {
            var bytes = _pending + end + 1;
            _pending = 0;
            received = received[(end + 1)..];
            lineReceived(bytes);
        }
        _pending = checked(_pending + received.Length);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var count = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Observe(buffer.Span[..count]);
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        Observe(buffer.AsSpan(offset, read));
        return read;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        inner.WriteAsync(buffer, cancellationToken);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        inner.WriteAsync(buffer, offset, count, cancellationToken);
    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override bool CanRead => inner.CanRead;
    public override bool CanWrite => inner.CanWrite;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
