using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using PanelHost.Security.Wifi;

namespace PanelHost.Services;

internal sealed record LocalIntegrationSettings(bool Enabled = false, int Port = 8777,
    string? KeyHash = null, string? KeySuffix = null, long Generation = 0, int PermissionTimeoutSeconds = 60);

/// <summary>Address, access token and certificate authority of Zelador come together or not at all.</summary>
internal sealed record HomelabSettings
{
    public string? Address { get; init; }
    public string? Token { get; init; }
    /// <summary>The only authority accepted for that address, as base64.</summary>
    public string? Root { get; init; }
    public IReadOnlyList<string> Repositories { get; init; } = [];

    /// <summary>A record prints every property; this one holds a token.</summary>
    public override string ToString() => nameof(HomelabSettings);
}

internal sealed class LocalIntegrationSettingsStore(string? directory = null)
{
    private readonly string _directory = directory ?? Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "PanelOS", "Integrations");

    internal LocalIntegrationSettings Load()
    {
        var settings = Read<LocalIntegrationSettings>("settings.dpapi") ?? new();
        if (!ValidPort(settings.Port) || settings.PermissionTimeoutSeconds is not (30 or 60 or 90 or 120) ||
            settings.KeyHash is not null && Convert.FromBase64String(settings.KeyHash).Length != 32) throw new InvalidDataException();
        return settings;
    }

    internal void Save(LocalIntegrationSettings settings) => Write("settings.dpapi", settings);

    internal HomelabSettings LoadHomelab()
    {
        var settings = Read<HomelabSettings>("homelab.dpapi") ?? new();
        var connected = settings.Address is not null && settings.Root is not null &&
            HomelabAddress.Parse(settings.Address) == settings.Address && HomelabAddress.IsToken(settings.Token);
        var empty = settings.Address is null && settings.Token is null && settings.Root is null;
        if (!(connected || empty) || settings.Repositories?.All(HomelabAddress.IsRepository) != true) throw new InvalidDataException();
        return settings;
    }

    internal void SaveHomelab(HomelabSettings settings) => Write("homelab.dpapi", settings);

    /// <summary>Null when the file does not exist yet.</summary>
    private T? Read<T>(string name) where T : class
    {
        var path = Path.Combine(_directory, name);
        if (!File.Exists(path)) return null;
        var bytes = WifiDpapi.Transform(File.ReadAllBytes(path), false);
        try { return JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private void Write<T>(string name, T settings)
    {
        Directory.CreateDirectory(_directory);
        var sid = WindowsIdentity.GetCurrent().User ?? throw new CryptographicException();
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.SetOwner(sid);
        acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(_directory).SetAccessControl(acl);
        var path = Path.Combine(_directory, name);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(settings);
        try
        {
            File.WriteAllBytes(temp, WifiDpapi.Transform(bytes, true));
            File.Move(temp, path, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    internal static bool ValidPort(int port) => port is >= 1024 and <= 65535 &&
        port is not (>= 8765 and <= 8767) and not (40001 or 40002);
}

internal static class LocalIntegrationKey
{
    internal static string Create() => "panelos_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    internal static byte[] Hash(string value) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value));
    internal static bool Matches(string? presented, string? hash)
    {
        var candidate = Hash(presented ?? "");
        var expected = hash is null ? new byte[32] : Convert.FromBase64String(hash);
        var equal = CryptographicOperations.FixedTimeEquals(candidate, expected);
        var format = presented?.Length == 51 && presented.StartsWith("panelos_", StringComparison.Ordinal) &&
            presented.AsSpan(8).ToArray().All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
        return equal & format & (hash is not null);
    }
}
