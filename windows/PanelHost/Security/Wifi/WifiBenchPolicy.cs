using System.Net;
using System.Net.Sockets;

namespace PanelHost.Security.Wifi;

internal sealed record WifiBenchOptions(bool Enabled = false, string BindAddress = "",
    int SessionPort = 0, int WindowSeconds = 0, bool CableDisconnected = false, int PairPort = 0)
{
    public IPAddress Validate()
    {
        if (!Enabled || !CableDisconnected || WindowSeconds is < 1 or > 900 ||
            SessionPort is < 1024 or > 65535 or 8765 or 8766 or 8767 ||
            PairPort != 0 && (PairPort is < 1024 or > 65535 or 8765 or 8766 or 8767 || PairPort == SessionPort) ||
            !IPAddress.TryParse(BindAddress, out var address) || address.ToString() != BindAddress || !IsPrivate(address))
            throw new ArgumentException("WiFi bench requires explicit opt-in, disconnected cable, RFC1918 IPv4, port and a 1..900 second window.");
        return address;
    }

    internal static bool IsPrivate(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168;
    }
}

// One shared instance for the session port and the pairing port. No waiting queue or task before admission. Each source
// address has its own quota, so one noisy device on the network cannot keep the paired tablet out; the totals bound the
// work for all of them together, and with it the number of addresses remembered.
internal sealed class WifiHandshakeAdmission(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private const int TotalActive = 16;
    private const int TotalPerMinute = 60;
    private readonly object _gate = new();
    private readonly Dictionary<IPAddress, Source> _sources = new();

    private sealed class Source
    {
        public readonly Queue<long> Attempts = new();
        public int Active;
        public double Tokens = 4;
        public long Refilled;
    }

    public IDisposable? TryEnter(IPAddress address)
    {
        lock (_gate)
        {
            var now = _clock.GetTimestamp();
            foreach (var (key, known) in _sources)
            {
                while (known.Attempts.TryPeek(out var first) && _clock.GetElapsedTime(first, now) >= TimeSpan.FromMinutes(1)) known.Attempts.Dequeue();
                // After a minute the burst is full again: a forgotten source and a new one are the same.
                if (known.Active == 0 && known.Attempts.Count == 0) _sources.Remove(key);
            }
            if (_sources.Values.Sum(known => known.Active) >= TotalActive ||
                _sources.Values.Sum(known => known.Attempts.Count) >= TotalPerMinute) return null;
            // Only an admitted connection is remembered, so the totals also bound this table.
            if (!_sources.TryGetValue(address, out var source)) _sources[address] = source = new Source { Refilled = now };
            source.Tokens = Math.Min(4, source.Tokens + _clock.GetElapsedTime(source.Refilled, now).TotalSeconds / 5);
            source.Refilled = now;
            if (source.Active >= 4 || source.Tokens < 1 || source.Attempts.Count >= 12) return null;
            source.Tokens--; source.Attempts.Enqueue(now); source.Active++;
            return new Lease(this, source);
        }
    }

    private sealed class Lease(WifiHandshakeAdmission owner, Source source) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                lock (owner._gate) source.Active--;
        }
    }
}

internal sealed record WifiLanBinding(string InterfaceId, IPAddress Address, int PrefixLength, bool Physical, bool Private, bool Up)
{
    public void Validate()
    {
        if (!Physical || !Private || !Up || !WifiBenchOptions.IsPrivate(Address) || PrefixLength is < 8 or > 30)
            throw new InvalidOperationException("WiFi bench requires an active physical Private IPv4 interface.");
    }

    public bool Allows(IPAddress source)
    {
        Validate();
        if (!WifiBenchOptions.IsPrivate(source) || source.Equals(Address)) return false;
        var local = Address.GetAddressBytes(); var remote = source.GetAddressBytes();
        uint host = 0;
        for (var bit = 0; bit < 32; bit++)
        {
            var mask = 1 << (7 - bit % 8);
            if (bit < PrefixLength && (local[bit / 8] & mask) != (remote[bit / 8] & mask)) return false;
            if (bit >= PrefixLength) host = (host << 1) | ((remote[bit / 8] & mask) != 0 ? 1u : 0u);
        }
        return host != 0 && host != (1u << (32 - PrefixLength)) - 1;
    }
}
