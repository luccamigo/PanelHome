using System.Text.Json.Serialization;

namespace PanelHost.Protocol;

/// <summary>
/// What the Zelador on the home server and GitHub say, for the Homelab page. Never carries the
/// address, the access token, container ids, images or ports.
/// </summary>
public sealed record HomelabStateMessage
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = MessageTypes.HomelabState;

    [JsonPropertyName("server")]
    public HomelabServerMessage Server { get; init; } = new();

    [JsonPropertyName("ci")]
    public IReadOnlyList<HomelabCiMessage> Ci { get; init; } = [];
}

public sealed record HomelabServerMessage
{
    [JsonPropertyName("status")]
    public string Status { get; init; } = HomelabServerStatus.Off;

    /// <summary>Unix seconds of the reading. Present only when <c>ready</c>.</summary>
    [JsonPropertyName("readAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ReadAt { get; init; }

    [JsonPropertyName("running")]
    public int Running { get; init; }

    /// <summary>Every container of the server, also the ones that did not fit in <see cref="Containers"/>.</summary>
    [JsonPropertyName("total")]
    public int Total { get; init; }

    /// <summary>The ones that need attention come first.</summary>
    [JsonPropertyName("containers")]
    public IReadOnlyList<HomelabContainerMessage> Containers { get; init; } = [];

    /// <summary>Alerts still going on. Absent when the server did not say, which is not the same as none.</summary>
    [JsonPropertyName("alerts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<HomelabAlertMessage>? Alerts { get; init; }
}

public sealed record HomelabContainerMessage
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    /// <summary><c>running</c>, <c>stopped</c> or <c>problem</c> (unhealthy, restarting or dead).</summary>
    [JsonPropertyName("state")]
    public string State { get; init; } = HomelabContainerState.Running;
}

public sealed record HomelabAlertMessage
{
    [JsonPropertyName("message")]
    public string Message { get; init; } = string.Empty;

    /// <summary><c>critical</c>, <c>warning</c> or <c>info</c>.</summary>
    [JsonPropertyName("severity")]
    public string Severity { get; init; } = "info";
}

/// <summary>The checks of the latest push to one repository.</summary>
public sealed record HomelabCiMessage
{
    [JsonPropertyName("repo")]
    public string Repo { get; init; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; init; } = HomelabCiStatus.Waiting;

    [JsonPropertyName("branch")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Branch { get; init; }

    /// <summary>Unix seconds of the push.</summary>
    [JsonPropertyName("at")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? At { get; init; }
}

public static class HomelabServerStatus
{
    /// <summary>Not set up in the Control Center.</summary>
    public const string Off = "off";
    public const string Waiting = "waiting";
    public const string Ready = "ready";
    public const string Unreachable = "unreachable";
    /// <summary>The server no longer accepts the access token.</summary>
    public const string Refused = "refused";
}

public static class HomelabContainerState
{
    public const string Running = "running";
    public const string Stopped = "stopped";
    public const string Problem = "problem";
}

public static class HomelabCiStatus
{
    public const string Waiting = "waiting";
    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string Running = "running";
    /// <summary>The repository has no run to show.</summary>
    public const string None = "none";
    /// <summary>GitHub did not answer, or the repository is private or does not exist.</summary>
    public const string Unavailable = "unavailable";
}

public static class HomelabProtocolLimits
{
    public const int MaximumContainers = 60;
    public const int MaximumCount = 9999;
    public const int MaximumAlerts = 20;
    public const int MaximumNameLength = 64;
    public const int MaximumAlertLength = 160;
    public const int MaximumRepositories = 3;
    /// <summary>GitHub allows 39 characters for the owner and 100 for the repository.</summary>
    public const int MaximumRepositoryLength = 140;
}
