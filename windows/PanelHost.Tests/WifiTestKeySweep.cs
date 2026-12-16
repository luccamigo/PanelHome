using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PanelHost.Security.Wifi;

namespace PanelHost.Tests;

/// <summary>
/// One execution of this test process. Every Wi-Fi test key and directory carries its id, and a named mutex exists for exactly
/// as long as the process does: Windows drops it on any exit, including a kill, so it cannot go stale or be left behind.
/// </summary>
internal static class WifiTestRun
{
    public const string DirectoryPrefix = "PanelOS-Wifi-Test-";
    private const string Marker = "Run";
    private static readonly string Id = Guid.NewGuid().ToString("N");
    // Initialized with the class, so it is held before any name with this id can exist.
    private static readonly Mutex Alive = Hold(Id);

    public static string KeyPrefix { get; } = KeyPrefixOf(Id);

    public static string NewDirectoryPath()
    {
        GC.KeepAlive(Alive);
        return DirectoryPathOf(Id);
    }

    public static string KeyPrefixOf(string id) => $"{WifiIdentityStore.TestKeyPrefix}{Marker}{id}-";

    public static string DirectoryPathOf(string id) =>
        Path.Combine(Path.GetTempPath(), $"{DirectoryPrefix}{Marker}{id}-{Guid.NewGuid():N}");

    public static Mutex Hold(string id) => new(false, MutexName(id));

    /// <summary>The run a name belongs to, or null when the name has no run id.</summary>
    public static string? IdOf(string name, string family)
    {
        var start = family.Length + Marker.Length;
        return name.StartsWith(family + Marker, StringComparison.Ordinal) && name.Length > start + 32 && name[start + 32] == '-' &&
            Guid.TryParseExact(name.AsSpan(start, 32), "N", out _) ? name.Substring(start, 32) : null;
    }

    public static bool IsAlive(string id)
    {
        try
        {
            if (!Mutex.TryOpenExisting(MutexName(id), out var mutex)) return false;
            mutex.Dispose();
            return true;
        }
        // Anything but "does not exist" means someone may own it, for example an elevated run.
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException) { return true; }
    }

    private static string MutexName(string id) => $"Global\\PanelOS-WifiTestRun-{id}";
}

/// <summary>
/// Fixtures delete their own keys in Dispose, which never runs when the test process is killed. CNG keys are persistent,
/// so the next run removes what a finished one left behind, however recent, and never what a live one owns, however old.
/// Names without a run id are never touched: nothing tells whether their run is alive.
/// </summary>
[TestClass]
public sealed class WifiTestKeySweep
{
    [AssemblyInitialize]
    public static void RemoveLeftoversOfInterruptedRuns(TestContext context)
    {
        // Housekeeping must never fail the suite.
        foreach (var (what, sweep) in new (string, Func<int>)[] {
            ("keys", () => DeleteKeys(WifiIdentityStore.TestKeyPrefix)), ("directories", () => DeleteDirectories(WifiTestRun.DirectoryPrefix)) })
        {
            try { context.WriteLine($"Leftover Wi-Fi test {what} removed: {sweep()}"); }
            catch (Exception exception) { context.WriteLine($"Sweep of Wi-Fi test {what} skipped: {exception.Message}"); }
        }
    }

    [TestMethod]
    public void A_finished_run_is_cleaned_at_once_and_a_live_one_never()
    {
        string finished = Guid.NewGuid().ToString("N"), live = Guid.NewGuid().ToString("N");
        string finishedKey = WifiTestRun.KeyPrefixOf(finished) + "key", liveKey = WifiTestRun.KeyPrefixOf(live) + "key";
        string finishedDirectory = WifiTestRun.DirectoryPathOf(finished), liveDirectory = WifiTestRun.DirectoryPathOf(live);
        try
        {
            using (WifiTestRun.Hold(live))
            {
                Create(finishedKey); Create(liveKey);
                Directory.CreateDirectory(finishedDirectory); Directory.CreateDirectory(liveDirectory);
                Directory.SetLastWriteTimeUtc(liveDirectory, DateTime.UtcNow.AddYears(-1));

                Assert.AreEqual(1, DeleteKeys(WifiTestRun.KeyPrefixOf(finished)), "Created a moment ago, but its run is gone.");
                Assert.AreEqual(1, DeleteDirectories(Path.GetFileName(finishedDirectory)));
                Assert.AreEqual(0, DeleteKeys(WifiTestRun.KeyPrefixOf(live)));
                Assert.AreEqual(0, DeleteDirectories(Path.GetFileName(liveDirectory)));
                Assert.IsFalse(Exists(finishedKey)); Assert.IsFalse(Directory.Exists(finishedDirectory));
                Assert.IsTrue(Exists(liveKey)); Assert.IsTrue(Directory.Exists(liveDirectory));
            }

            Assert.AreEqual(1, DeleteKeys(WifiTestRun.KeyPrefixOf(live)), "The run ended, so its leftovers go.");
            Assert.AreEqual(1, DeleteDirectories(Path.GetFileName(liveDirectory)));
        }
        finally
        {
            Delete(finishedKey); Delete(liveKey);
            foreach (var directory in new[] { finishedDirectory, liveDirectory }) if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [TestMethod]
    public void A_killed_process_stops_counting_as_alive()
    {
        var id = Guid.NewGuid().ToString("N");
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command",
            $"$m = New-Object Threading.Mutex($false, 'Global\\PanelOS-WifiTestRun-{id}'); 'ready'; Start-Sleep 60" }) start.ArgumentList.Add(argument);
        using var owner = Process.Start(start)!;
        try
        {
            Assert.AreEqual("ready", owner.StandardOutput.ReadLine());
            Assert.IsTrue(WifiTestRun.IsAlive(id));
        }
        finally { owner.Kill(entireProcessTree: true); owner.WaitForExit(); }
        Assert.IsFalse(WifiTestRun.IsAlive(id));
    }

    [TestMethod]
    public void This_run_is_alive_and_owns_the_names_it_creates()
    {
        var id = WifiTestRun.IdOf(WifiTestRun.KeyPrefix, WifiIdentityStore.TestKeyPrefix);
        Assert.IsNotNull(id);
        Assert.IsTrue(WifiTestRun.IsAlive(id));
        Assert.AreEqual(id, WifiTestRun.IdOf(Path.GetFileName(WifiTestRun.NewDirectoryPath()), WifiTestRun.DirectoryPrefix));
    }

    [TestMethod]
    public void Names_without_a_run_id_are_never_touched()
    {
        var name = Guid.NewGuid().ToString("N");
        var key = WifiIdentityStore.TestKeyPrefix + name + "-root";
        var directory = Path.Combine(Path.GetTempPath(), WifiTestRun.DirectoryPrefix + name);
        try
        {
            Create(key);
            Directory.CreateDirectory(directory);
            Directory.SetLastWriteTimeUtc(directory, DateTime.UtcNow.AddYears(-1));
            Assert.AreEqual(0, DeleteKeys(key));
            Assert.AreEqual(0, DeleteDirectories(Path.GetFileName(directory)));
            Assert.IsTrue(Exists(key)); Assert.IsTrue(Directory.Exists(directory));
        }
        finally { Delete(key); if (Directory.Exists(directory)) Directory.Delete(directory); }
    }

    [TestMethod]
    public void The_sweep_refuses_the_prefix_of_the_real_identity()
    {
        Assert.ThrowsException<ArgumentException>(() => DeleteKeys(WifiIdentityStore.DefaultKeyPrefix));
        Assert.ThrowsException<ArgumentException>(() => DeleteKeys(string.Empty));
        Assert.ThrowsException<ArgumentException>(() => DeleteDirectories(string.Empty));
    }

    private static bool IsLeftover(string name, string family) => WifiTestRun.IdOf(name, family) is { } run && !WifiTestRun.IsAlive(run);

    private static int DeleteKeys(string prefix)
    {
        if (!prefix.StartsWith(WifiIdentityStore.TestKeyPrefix, StringComparison.Ordinal))
            throw new ArgumentException("Only test keys can be swept.", nameof(prefix));
        var deleted = 0;
        foreach (var name in KeyNames().Where(name => name.StartsWith(prefix, StringComparison.Ordinal)))
        {
            try
            {
                if (!IsLeftover(name, WifiIdentityStore.TestKeyPrefix)) continue;
                using var key = CngKey.Open(name, CngProvider.MicrosoftSoftwareKeyStorageProvider);
                key.Delete();
                deleted++;
            }
            catch (CryptographicException) { /* Removed by its owner meanwhile, or unreadable: leave it. */ }
        }
        return deleted;
    }

    private static int DeleteDirectories(string prefix)
    {
        if (!prefix.StartsWith(WifiTestRun.DirectoryPrefix, StringComparison.Ordinal))
            throw new ArgumentException("Only test directories can be swept.", nameof(prefix));
        var deleted = 0;
        foreach (var directory in Directory.GetDirectories(Path.GetTempPath(), prefix + "*"))
        {
            try
            {
                if (!IsLeftover(Path.GetFileName(directory), WifiTestRun.DirectoryPrefix)) continue;
                Directory.Delete(directory, true);
                deleted++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* In use or already gone: leave it. */ }
        }
        return deleted;
    }

    private static void Create(string name)
    {
        using var key = CngKey.Create(CngAlgorithm.ECDsaP256, name, new CngKeyCreationParameters
        { Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider, ExportPolicy = CngExportPolicies.None, KeyUsage = CngKeyUsages.Signing });
    }

    private static bool Exists(string name) => CngKey.Exists(name, CngProvider.MicrosoftSoftwareKeyStorageProvider);

    private static void Delete(string name)
    {
        if (!Exists(name)) return;
        using var key = CngKey.Open(name, CngProvider.MicrosoftSoftwareKeyStorageProvider);
        key.Delete();
    }

    // .NET opens CNG keys by name but cannot list them.
    private static List<string> KeyNames()
    {
        const int noMoreItems = unchecked((int)0x8009002A);
        var names = new List<string>();
        Check(NCryptOpenStorageProvider(out var provider, CngProvider.MicrosoftSoftwareKeyStorageProvider.Provider, 0));
        var state = IntPtr.Zero;
        try
        {
            while (true)
            {
                var status = NCryptEnumKeys(provider, null, out var item, ref state, 0);
                if (status == noMoreItems) return names;
                Check(status);
                // NCryptKeyName starts with the LPWSTR pszName.
                try { if (Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) is { } name) names.Add(name); }
                finally { _ = NCryptFreeBuffer(item); }
            }
        }
        finally
        {
            if (state != IntPtr.Zero) _ = NCryptFreeBuffer(state);
            _ = NCryptFreeObject(provider);
        }
    }

    private static void Check(int status) { if (status != 0) throw new CryptographicException(status); }

    [DllImport("ncrypt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int NCryptOpenStorageProvider(out IntPtr provider, string name, int flags);
    [DllImport("ncrypt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int NCryptEnumKeys(IntPtr provider, string? scope, out IntPtr keyName, ref IntPtr state, int flags);
    [DllImport("ncrypt.dll", ExactSpelling = true)]
    private static extern int NCryptFreeBuffer(IntPtr buffer);
    [DllImport("ncrypt.dll", ExactSpelling = true)]
    private static extern int NCryptFreeObject(IntPtr handle);
}
