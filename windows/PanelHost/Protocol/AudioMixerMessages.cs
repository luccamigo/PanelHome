using System.Text.Json.Serialization;

namespace PanelHost.Protocol;

/// <summary>
/// Everything the tablet may know about the PC audio. Ids are opaque hashes:
/// no executable path, process id or Windows endpoint id is ever sent.
/// </summary>
public sealed record AudioMixerStateMessage
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = MessageTypes.AudioMixerState;

    [JsonPropertyName("available")]
    public bool Available { get; init; }

    [JsonPropertyName("apps")]
    public IReadOnlyList<AudioMixerAppMessage> Apps { get; init; } = [];

    /// <summary>Omitted when the PC has no active microphone.</summary>
    [JsonPropertyName("microphone")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AudioMixerMicrophoneMessage? Microphone { get; init; }

    [JsonPropertyName("outputs")]
    public IReadOnlyList<AudioMixerDeviceMessage> Outputs { get; init; } = [];

    [JsonPropertyName("inputs")]
    public IReadOnlyList<AudioMixerDeviceMessage> Inputs { get; init; } = [];

    /// <summary>False when Windows stopped accepting the switch: the tablet hides only that part.</summary>
    [JsonPropertyName("canSwitchDevices")]
    public bool CanSwitchDevices { get; init; }
}

public sealed record AudioMixerAppMessage
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("volumePercent")]
    public int VolumePercent { get; init; }

    [JsonPropertyName("isMuted")]
    public bool IsMuted { get; init; }

    [JsonPropertyName("isPlaying")]
    public bool IsPlaying { get; init; }
}

public sealed record AudioMixerMicrophoneMessage
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("isMuted")]
    public bool IsMuted { get; init; }

    [JsonPropertyName("talkMode")]
    public bool TalkMode { get; init; }

    [JsonPropertyName("talking")]
    public bool Talking { get; init; }
}

public sealed record AudioMixerDeviceMessage
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("isDefault")]
    public bool IsDefault { get; init; }
}

public static class AudioMixerProtocolLimits
{
    public const int MaximumApps = 24;
    public const int MaximumDevices = 16;
    public const int MaximumNameLength = 64;
    public const int IdLength = 16;

    public static bool IsValidId(string? id) =>
        id is { Length: IdLength } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
