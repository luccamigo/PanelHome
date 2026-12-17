using System.Text.Json;
using System.Text.Json.Serialization;

namespace PanelHost.Security.Wifi;

// The operator's switch, apart from the identity file (which refuses to carry an enabled flag). Off unless a readable
// file says on, so a missing or damaged file never opens a port. It holds no secret.
internal sealed class WifiDailySettings(string? directory = null)
{
    private sealed record Content([property: JsonPropertyName("enabled")] bool Enabled);

    private readonly string _path = Path.Combine(directory ?? Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "PanelOS", "Wifi"), "daily.json");

    public bool Load()
    {
        try { return File.Exists(_path) && JsonSerializer.Deserialize<Content>(File.ReadAllText(_path))?.Enabled == true; }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return false; }
    }

    public void Save(bool enabled)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Content(enabled)));
            File.Move(temporary, _path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
