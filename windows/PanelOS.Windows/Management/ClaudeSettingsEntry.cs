using System.Text.Json.Nodes;

namespace PanelOS.Windows.Management;

/// <summary>What <see cref="ClaudeHookInstaller"/> adds to settings.json. Each entry has its own manifest, backups and folder,
/// so one can be installed and removed without touching the other.</summary>
public abstract class ClaudeSettingsEntry
{
    public static ClaudeSettingsEntry PermissionHook { get; } = new PermissionHookEntry();
    public static ClaudeSettingsEntry UsageStatusLine { get; } = new UsageStatusLineEntry();

    /// <summary>Folder under %LOCALAPPDATA%\PanelOS that holds the copy Claude Code runs.</summary>
    public abstract string FolderName { get; }
    public abstract string ManifestSuffix { get; }
    public abstract string BackupSuffix { get; }
    public abstract string Command(string executable);
    public abstract void Add(JsonObject root, string command);
    /// <summary>Takes out only the entry with this exact command.</summary>
    public abstract void Remove(JsonObject root, string command);
    /// <summary>Extra state next to the copies, created before settings.json changes.</summary>
    public virtual void CreateState(string directory) { }
    public virtual void DeleteState(string directory) { }

    private sealed class PermissionHookEntry : ClaudeSettingsEntry
    {
        public override string FolderName => "hook";
        public override string ManifestSuffix => ".panelos-hook.json";
        public override string BackupSuffix => ".panelos-backup-";
        public override string Command(string executable) => "\"" + executable + "\"";

        public override void Add(JsonObject root, string command)
        {
            var hooks = root["hooks"] as JsonObject;
            if (root["hooks"] is not null && hooks is null) throw new InvalidDataException("hooks deve ser um objeto JSON.");
            if (hooks is null) root["hooks"] = hooks = new JsonObject();
            var requests = hooks["PermissionRequest"] as JsonArray;
            if (hooks["PermissionRequest"] is not null && requests is null) throw new InvalidDataException("PermissionRequest deve ser uma lista.");
            if (requests is null) hooks["PermissionRequest"] = requests = new JsonArray();
            requests.Add(new JsonObject { ["hooks"] = new JsonArray(new JsonObject {
                ["type"] = "command", ["command"] = command, ["timeout"] = 130 }) });
        }

        public override void Remove(JsonObject root, string command)
        {
            if (root["hooks"] is not JsonObject hooks || hooks["PermissionRequest"] is not JsonArray requests) return;
            foreach (var group in requests.OfType<JsonObject>().ToArray())
            {
                if (group["hooks"] is not JsonArray handlers) continue;
                foreach (var handler in handlers.OfType<JsonObject>().ToArray())
                    if (handler["type"]?.GetValue<string>() == "command" && handler["command"]?.GetValue<string>() == command) handlers.Remove(handler);
                if (handlers.Count == 0) requests.Remove(group);
            }
            if (requests.Count == 0) hooks.Remove("PermissionRequest");
            if (hooks.Count == 0) root.Remove("hooks");
        }
    }

    private sealed class UsageStatusLineEntry : ClaudeSettingsEntry
    {
        public override string FolderName => "statusline";
        public override string ManifestSuffix => ".panelos-statusline.json";
        public override string BackupSuffix => ".panelos-statusline-backup-";

        /// <summary>
        /// Claude Code runs it through Git Bash, or through PowerShell without it. Forward slashes and no quotes work in both;
        /// a folder with spaces needs quotes, which only Git Bash accepts.
        /// </summary>
        public override string Command(string executable)
        {
            var path = executable.Replace('\\', '/');
            if (path.IndexOfAny(['$', '`', '"', '!']) >= 0) throw new ArgumentException("Invalid status line path");
            var plain = path.All(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '/' or '.' or '_' or '-');
            return (plain ? path : "\"" + path + "\"") + " " + ClaudeUsageFile.StatusLineArgument;
        }

        public override void Add(JsonObject root, string command)
        {
            if (root.ContainsKey("statusLine")) throw new ClaudeStatusLineInUseException();
            root["statusLine"] = new JsonObject { ["type"] = "command", ["command"] = command };
        }

        public override void Remove(JsonObject root, string command)
        {
            if (root["statusLine"] is JsonObject line && line["command"] is JsonValue value &&
                value.TryGetValue<string>(out var current) && current == command) root.Remove("statusLine");
        }

        public override void CreateState(string directory) => ClaudeUsageFile.Create(Path.Combine(directory, ClaudeUsageFile.FileName));
        public override void DeleteState(string directory)
        {
            // The second name is what an interrupted write leaves behind.
            try { foreach (var file in Directory.GetFiles(directory, ClaudeUsageFile.FileName + "*")) File.Delete(file); }
            catch (DirectoryNotFoundException) { }
        }
    }
}

/// <summary>The user already has a status line; PanelOS never replaces it.</summary>
public sealed class ClaudeStatusLineInUseException() : InvalidOperationException("O Claude Code já tem uma linha de status configurada.");
