using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace PanelHost.Services;

internal sealed class WindowsComputerStatsSource : IComputerStatsSource
{
    private readonly ProcessIdentityCache _identities = new();

    public IReadOnlyList<NetworkCounter> ReadNetwork()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(x => x.OperationalStatus == OperationalStatus.Up &&
                    x.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .Take(64).Select(adapter =>
                {
                    try
                    {
                        var stats = adapter.GetIPStatistics();
                        return new NetworkCounter(adapter.Id, CleanName(adapter.Name), stats.BytesReceived, stats.BytesSent);
                    }
                    catch (NetworkInformationException) { return new NetworkCounter(adapter.Id, CleanName(adapter.Name), null, null); }
                }).ToArray();
        }
        catch (NetworkInformationException) { return []; }
    }

    public IReadOnlyList<ProcessCounter> ReadProcesses()
    {
        var snapshot = ReadKernelSnapshot();
        return snapshot is null ? ReadProcessesWithHandles() : ReadProcessesFromSnapshot(snapshot);
    }

    /// <summary>
    /// Same source as the Task Manager: one NtQuerySystemInformation snapshot gives CPU time and private working set
    /// for every process, including the ones whose handle cannot be opened. Handles are only used for owner/protection.
    /// </summary>
    private IReadOnlyList<ProcessCounter> ReadProcessesFromSnapshot(IReadOnlyList<KernelProcess> snapshot)
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var current = Process.GetCurrentProcess();
        var user = identity.User;
        var session = current.SessionId;
        var identities = _identities.Read(snapshot, entry => Identify(entry, user, session));
        return snapshot.Select((entry, index) => new ProcessCounter(entry.Name, entry.Pid, entry.StartTicks, entry.CpuSeconds,
            entry.PrivateWorkingSetBytes, identities[index].Owner, identities[index].Protected)).ToArray();
    }

    /// <summary>Opening handles and tokens is the slow part, so it runs once per process (see <see cref="ProcessIdentityCache"/>).</summary>
    private static ProcessIdentity Identify(KernelProcess entry, SecurityIdentifier? user, int session)
    {
        try
        {
            using var handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, (uint)entry.Pid);
            if (handle.IsInvalid) return ProcessIdentity.Unknown;
            var owner = ReadOwner(handle, user, entry.SessionId == session);
            return new(owner, owner != "current_user" || IsProtected(entry.Pid, entry.Name));
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or UnauthorizedAccessException or System.Security.SecurityException)
        { return ProcessIdentity.Unknown; }
    }

    internal sealed record KernelProcess(int Pid, string Name, long? StartTicks, double CpuSeconds, long PrivateWorkingSetBytes, int SessionId = 0);

    // SYSTEM_PROCESS_INFORMATION, 64-bit layout.
    internal static IReadOnlyList<KernelProcess>? ReadKernelSnapshot()
    {
        if (IntPtr.Size != 8) return null;
        var size = 1 << 20;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = NtQuerySystemInformation(5 /* SystemProcessInformation */, buffer, size, out var needed);
                if (status == unchecked((int)0xC0000004) /* STATUS_INFO_LENGTH_MISMATCH */) { size = Math.Max(size * 2, needed + (1 << 16)); continue; }
                if (status < 0) return null;
                var result = new List<KernelProcess>();
                for (long offset = 0; ;)
                {
                    var at = buffer + (nint)offset;
                    var next = Marshal.ReadInt32(at);
                    var pid = (int)Marshal.ReadIntPtr(at, 80);
                    if (pid != 0)
                    {
                        var privateWs = Marshal.ReadInt64(at, 8);
                        var created = Marshal.ReadInt64(at, 32);
                        var cpu100ns = Marshal.ReadInt64(at, 40) + Marshal.ReadInt64(at, 48);
                        var length = (ushort)Marshal.ReadInt16(at, 56);
                        var text = length == 0 ? "" : Marshal.PtrToStringUni(Marshal.ReadIntPtr(at, 64), length / 2) ?? "";
                        if (text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) text = text[..^4];
                        var name = pid == 4 ? "System" : text.Length == 0 ? $"PID {pid}" : CleanName(text);
                        long? start = created > 0 && created < 2_650_467_743_990_000_000L ? DateTime.FromFileTimeUtc(created).Ticks : null;
                        result.Add(new(pid, name, start, cpu100ns / 1e7, Math.Max(0, privateWs), Marshal.ReadInt32(at, 100)));
                    }
                    if (next == 0) break;
                    offset += next;
                }
                return result;
            }
            catch (Exception error) when (error is ArgumentException or OverflowException) { return null; }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return null;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int returned);

    private IReadOnlyList<ProcessCounter> ReadProcessesWithHandles()
    {
        var counters = new List<ProcessCounter>();
        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch (Win32Exception) { return counters; }
        using var current = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        foreach (var process in processes)
        {
            using (process)
            {
                if (process.Id == 0) continue; // "System Idle Process": the Task Manager shows it only as idle CPU, not as a row.
                string name = $"PID {process.Id}";
                long? memory = null;
                try
                {
                    name = CleanName(process.ProcessName);
                    // Memory comes from the process snapshot, so it is still readable for processes whose handle is denied.
                    memory = ReadMemoryBytes(process);
                    var start = process.StartTime.ToUniversalTime().Ticks;
                    var cpu = process.TotalProcessorTime.TotalSeconds;
                    var owner = ReadOwner(process.SafeHandle, identity.User, process.SessionId == current.SessionId);
                    var isProtected = owner != "current_user" || IsProtected(process.Id, name);
                    counters.Add(new(name, process.Id, start, cpu, memory, owner, isProtected));
                }
                catch (InvalidOperationException) { /* Process exited between enumeration and reading. */ }
                catch (Exception error) when (error is Win32Exception or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    counters.Add(new(name, process.Id, null, null, memory, "unknown", true));
                }
            }
        }
        return counters;
    }

    /// <summary>
    /// Task Manager's "Memory" column is the private working set. Falls back to the snapshot working set
    /// (which includes shared pages) when the process cannot be opened.
    /// </summary>
    internal static long? ReadMemoryBytes(Process process)
    {
        try
        {
            using var handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, (uint)process.Id);
            if (!handle.IsInvalid)
            {
                var counters = new ProcessMemoryCountersEx2 { Size = (uint)Marshal.SizeOf<ProcessMemoryCountersEx2>() };
                if (GetProcessMemoryInfo(handle, ref counters, counters.Size) && counters.PrivateWorkingSetSize <= long.MaxValue)
                    return (long)counters.PrivateWorkingSetSize;
            }
        }
        catch (Exception error) when (error is Win32Exception or EntryPointNotFoundException) { }
        try { return process.WorkingSet64; }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx2
    {
        public uint Size;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage,
            PrivateUsage, PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(SafeProcessHandle process, ref ProcessMemoryCountersEx2 counters, uint size);

    internal static string ReadOwner(SafeProcessHandle process, SecurityIdentifier? currentUser, bool sameSession)
    {
        if (!OpenProcessToken(process, 0x0008, out var token)) return "unknown";
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
        {
            var owner = identity.User;
            if (owner is null) return "unknown";
            if (owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.LocalServiceSid) ||
                owner.IsWellKnown(WellKnownSidType.NetworkServiceSid)) return "system";
            return currentUser is not null && owner.Equals(currentUser) && sameSession ? "current_user" : "other_user";
        }
    }

    internal static bool IsProtected(int pid, string name)
    {
        if (pid == Environment.ProcessId || pid <= 4 || ProcessProtectionPolicy.IsProtectedName(name)) return true;
        using var target = WindowsProcessTerminationTargets.Open(pid, allowTerminate: false);
        return target is null || !ProcessTerminationService.Allowed(target.Facts);
    }

    private static string CleanName(string text) => new(text.Where(c => !char.IsControl(c) &&
        c is not ('\u202a' or '\u202b' or '\u202c' or '\u202d' or '\u202e' or '\u2066' or '\u2067' or '\u2068' or '\u2069')).Take(80).ToArray());

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint desiredAccess, out SafeAccessTokenHandle token);

}

internal readonly record struct ProcessIdentity(string Owner, bool Protected)
{
    internal static readonly ProcessIdentity Unknown = new("unknown", true);
}

/// <summary>
/// Remembers who owns each running process. Owner and protection do not change while a process lives, and reading them
/// for every process on every tick held the telemetry loop for seconds on a busy computer. Only the list on the tablet
/// uses this: ending a process always checks the live process again.
/// </summary>
internal sealed class ProcessIdentityCache
{
    private Dictionary<(int, long), ProcessIdentity> _known = [];

    internal IReadOnlyList<ProcessIdentity> Read(IReadOnlyList<WindowsComputerStatsSource.KernelProcess> snapshot,
        Func<WindowsComputerStatsSource.KernelProcess, ProcessIdentity> identify)
    {
        // Rebuilt each time, so closed processes leave and a reused PID (other start time) is read again.
        var next = new Dictionary<(int, long), ProcessIdentity>(snapshot.Count);
        var result = new ProcessIdentity[snapshot.Count];
        for (var i = 0; i < snapshot.Count; i++)
        {
            var entry = snapshot[i];
            if (entry.StartTicks is not long start) { result[i] = identify(entry); continue; }
            if (!_known.TryGetValue((entry.Pid, start), out var identity)) identity = identify(entry);
            // A process that could not be opened yet may open later; asking again is cheap.
            if (identity != ProcessIdentity.Unknown) next[(entry.Pid, start)] = identity;
            result[i] = identity;
        }
        _known = next;
        return result;
    }
}
