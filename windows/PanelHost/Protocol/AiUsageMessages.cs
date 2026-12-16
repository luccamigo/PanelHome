using System.Text.Json.Serialization;

namespace PanelHost.Protocol;

/// <summary>
/// Quota numbers of the AI tools on this PC. Never carries account, plan,
/// project, session or conversation data.
/// </summary>
public sealed record AiUsageStateMessage
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = MessageTypes.AiUsageState;

    [JsonPropertyName("tools")]
    public IReadOnlyList<AiUsageToolMessage> Tools { get; init; } = [];
}

public sealed record AiUsageToolMessage
{
    /// <summary><c>codex</c> or <c>claude</c>.</summary>
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    /// <summary><c>off</c>: not on this PC or not enabled; <c>waiting</c>: enabled, no reading yet; <c>ready</c>.</summary>
    [JsonPropertyName("status")]
    public string Status { get; init; } = AiUsageStatus.Off;

    [JsonPropertyName("activeSessions")]
    public int ActiveSessions { get; init; }

    /// <summary>Unix seconds of the reading. Present only when <c>ready</c>.</summary>
    [JsonPropertyName("readAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ReadAt { get; init; }

    [JsonPropertyName("windows")]
    public IReadOnlyList<AiUsageWindowMessage> Windows { get; init; } = [];
}

public sealed record AiUsageWindowMessage
{
    /// <summary>Length of the window: 300 is 5 hours, 10080 is 7 days.</summary>
    [JsonPropertyName("minutes")]
    public int Minutes { get; init; }

    [JsonPropertyName("usedPercent")]
    public int UsedPercent { get; init; }

    /// <summary>Unix seconds.</summary>
    [JsonPropertyName("resetsAt")]
    public long ResetsAt { get; init; }

    /// <summary>The window already renewed after the reading, so <c>usedPercent</c> no longer holds.</summary>
    [JsonPropertyName("renewed")]
    public bool Renewed { get; init; }
}

public static class AiUsageStatus
{
    public const string Off = "off";
    public const string Waiting = "waiting";
    public const string Ready = "ready";
}

public static class AiUsageProtocolLimits
{
    public const int MaximumWindows = 4;
    public const int MaximumSessions = 99;
}
