using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PanelHost.Security.Wifi;

namespace PanelHost.Tests;

/// <summary>
/// Fixtures delete their own keys in Dispose, which never runs when the test process is killed. CNG keys are persistent,
/// so the next run removes what an interrupted one left behind. Only <see cref="WifiIdentityStore.TestKeyPrefix"/> is ever
/// touched, and only past <see cref="MinimumAge"/>, so a suite running in parallel from another worktree keeps its keys.
/// </summary>
[TestClass]
public sealed class WifiTestKeySweep
{
    private static readonly TimeSpan MinimumAge = TimeSpan.FromHours(1);
    private static readonly string[] DirectoryPatterns = ["PanelOS-Wifi-Test-*", "PanelOS-WifiTest-Dir-*"];

    [AssemblyInitialize]
    public static void RemoveLeftoversOfInterruptedRuns(TestContext context)
    {
        var cutoff = DateTime.UtcNow - MinimumAge;
        // Housekeeping must never fail the suite.
        try { context.WriteLine($"Stale Wi-Fi test keys removed: {DeleteKeys(WifiIdentityStore.TestKeyPrefix, cutoff)}"); }
        catch (CryptographicException exception) { context.WriteLine($"Wi-Fi test key sweep skipped: {exception.Message}"); }
        foreach (var directory in DirectoryPatterns.SelectMany(pattern => Directory.GetDirectories(Path.GetTempPath(), pattern)))
        {
            try { if (Directory.GetLastWriteTimeUtc(directory) < cutoff) Directory.Delete(directory, true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { context.WriteLine($"Kept {Path.GetFileName(directory)}: {exception.Message}"); }
        }
    }

    [TestMethod]
    public void The_sweep_removes_only_old_keys_with_the_test_prefix()
    {
        var scope = WifiIdentityStore.TestKeyPrefix + "Sweep-" + Guid.NewGuid().ToString("N") + "-";
        var inside = scope + "leftover";
        var outside = WifiIdentityStore.TestKeyPrefix + "SweepOther-" + Guid.NewGuid().ToString("N");
        try
        {
            Create(inside); Create(outside);
            Assert.AreEqual(0, DeleteKeys(scope, DateTime.UtcNow - MinimumAge), "A key in use by a parallel run is recent and stays.");
            Assert.IsTrue(Exists(inside));

            Assert.AreEqual(1, DeleteKeys(scope, DateTime.UtcNow.AddMinutes(5)));
            Assert.IsFalse(Exists(inside));
            Assert.IsTrue(Exists(outside), "Another prefix is never touched.");
        }
        finally { Delete(inside); Delete(outside); }
    }

    [TestMethod]
    public void The_sweep_refuses_the_prefix_of_the_real_identity()
    {
        Assert.ThrowsException<ArgumentException>(() => DeleteKeys(WifiIdentityStore.DefaultKeyPrefix, DateTime.MinValue));
        Assert.ThrowsException<ArgumentException>(() => DeleteKeys(string.Empty, DateTime.MinValue));
    }

    private static int DeleteKeys(string prefix, DateTime createdBeforeUtc)
    {
        if (!prefix.StartsWith(WifiIdentityStore.TestKeyPrefix, StringComparison.Ordinal))
            throw new ArgumentException("Only test keys can be swept.", nameof(prefix));
        var deleted = 0;
        foreach (var name in KeyNames().Where(name => name.StartsWith(prefix, StringComparison.Ordinal)))
        {
            try
            {
                using var key = CngKey.Open(name, CngProvider.MicrosoftSoftwareKeyStorageProvider);
                var modified = key.GetProperty("Modified", CngPropertyOptions.None).GetValue();
                if (modified is null || DateTime.FromFileTimeUtc(BitConverter.ToInt64(modified)) >= createdBeforeUtc) continue;
                key.Delete();
                deleted++;
            }
            catch (CryptographicException) { /* Removed by its owner meanwhile, or unreadable: leave it. */ }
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
