using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace PanelOS.Windows.Wifi;

/// <summary>
/// The one inbound rule of the everyday WiFi: the two fixed ports, only on a network that Windows calls Private and
/// only from the same subnet. It names no program, so an update of PanelOS does not need a new approval. Reading it
/// needs no elevation; adding it is one Windows approval (UAC) that the operator starts in the Control Center.
/// PanelHost does not open a port before this rule exists, so Windows never asks about each new version.
/// </summary>
public static class WifiFirewall
{
    public const int PairPort = 40001;
    public const int SessionPort = 40002;
    public const string RuleName = "PanelOS Wi-Fi";

    internal static string Ports => string.Create(CultureInfo.InvariantCulture, $"{PairPort}-{SessionPort}");

    public static string AddArguments =>
        $"advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow protocol=TCP localport={Ports} " +
        "remoteip=localsubnet profile=private edge=no";

    /// <summary>True only for a rule that is exactly the one above; a wider or disabled one does not count.</summary>
    public static bool IsReady()
    {
        object? policy = null, rules = null;
        try
        {
            policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: true)!)!;
            rules = ((dynamic)policy).Rules;
            if (IsReadyByName((dynamic)rules)) return true;
            // Windows allows several rules with one name and returns only one of them by name.
            foreach (var rule in (IEnumerable)rules)
            {
                try { if (Matches(Read((dynamic)rule))) return true; }
                finally { Marshal.ReleaseComObject(rule); }
            }
            return false;
        }
        catch (Exception error) when (error is COMException or InvalidCastException or UnauthorizedAccessException
            or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return false; }
        finally
        {
            if (rules is not null) Marshal.ReleaseComObject(rules);
            if (policy is not null) Marshal.ReleaseComObject(policy);
        }
    }

    private static bool IsReadyByName(dynamic rules)
    {
        object? rule = null;
        try { rule = rules.Item(RuleName); return Matches(Read((dynamic)rule!)); }
        catch (Exception error) when (error is COMException or FileNotFoundException) { return false; }
        finally { if (rule is not null) Marshal.ReleaseComObject(rule); }
    }

    private static WifiFirewallRule? Read(dynamic rule)
    {
        if ((string?)rule.Name != RuleName) return null;
        return new WifiFirewallRule((bool)rule.Enabled, (int)rule.Direction, (int)rule.Action, (int)rule.Protocol,
            (string?)rule.LocalPorts, (string?)rule.RemoteAddresses, (int)rule.Profiles,
            (string?)rule.ApplicationName, (bool)rule.EdgeTraversal);
    }

    internal static bool Matches(WifiFirewallRule? rule) => rule is
        { Enabled: true, Direction: 1, Action: 1, Protocol: 6, Profiles: 2, EdgeTraversal: false } &&
        rule.LocalPorts == Ports && string.Equals(rule.RemoteAddresses, "LocalSubnet", StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrEmpty(rule.Program);

    /// <summary>Shows the Windows approval. False when the operator refused it or Windows did not add the rule.</summary>
    public static async Task<bool> AddWithApprovalAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "netsh.exe"),
                Arguments = AddArguments,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (process is null) return false;
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
        return await Task.Run(IsReady, cancellationToken).ConfigureAwait(false);
    }
}

internal sealed record WifiFirewallRule(bool Enabled, int Direction, int Action, int Protocol, string? LocalPorts,
    string? RemoteAddresses, int Profiles, string? Program, bool EdgeTraversal);
