using System.Text.Json.Serialization;

namespace PanelHost.Protocol;

/// <summary>What is going on at the PC, so the tablet can open the page that goes with it.</summary>
public sealed record PcContextStateMessage
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = MessageTypes.PcContextState;

    /// <summary>Name of the open game; absent without one.</summary>
    [JsonPropertyName("game")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Game { get; init; }

    /// <summary>Name of the program in a call; absent without one.</summary>
    [JsonPropertyName("call")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Call { get; init; }
}

public static class PcContextProtocolLimits
{
    public const int MaximumNameLength = 64;
}
