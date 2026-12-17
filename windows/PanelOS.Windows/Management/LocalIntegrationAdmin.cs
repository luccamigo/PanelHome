using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using PanelOS.Windows.Protocol;

namespace PanelOS.Windows.Management;

public sealed record LocalIntegrationAdminRequest(string Action, bool? Enabled = null, int? Port = null,
    int? PermissionTimeoutSeconds = null)
{
    public string Type => "local_integrations";
    public int ProtocolVersion => 1;

    /// <summary>Zelador address, for <c>homelab.connect</c>.</summary>
    public string? Address { get; init; }
    /// <summary>Zelador access token, for <c>homelab.connect</c>. Goes only to the PanelHost of this user.</summary>
    public string? Token { get; init; }
    /// <summary>Public repositories as owner/name, for <c>homelab.repositories</c>.</summary>
    public IReadOnlyList<string>? Repositories { get; init; }

    /// <summary>A record prints every property; this one may hold a token.</summary>
    public override string ToString() => $"{nameof(LocalIntegrationAdminRequest)} {{ Action = {Action} }}";
}
public sealed record LocalIntegrationAdminResult(bool Enabled, int Port, string State, string? KeySuffix,
    long KeyGeneration, long? LastRequestUnixMs, int RejectedAuthenticationToday,
    int PermissionTimeoutSeconds, string? OneTimeKey = null, string? Error = null)
{
    public bool ProcessTerminationEnabled { get; init; }
    public bool ProcessTerminationReviewed { get; init; }
    public bool TabletConnected { get; init; }
    public string? LastPermissionDecision { get; init; }
    public long? LastPermissionUnixMs { get; init; }

    /// <summary><c>off</c>, <c>waiting</c>, <c>ready</c>, <c>unreachable</c> or <c>refused</c>.</summary>
    public string HomelabState { get; init; } = "off";
    public string? HomelabAddress { get; init; }
    public IReadOnlyList<string> HomelabRepositories { get; init; } = [];
}

public interface ILocalIntegrationAdmin
{
    Task<LocalIntegrationAdminResult> SendAsync(LocalIntegrationAdminRequest request, CancellationToken token = default);
}
public sealed class LocalIntegrationAdminClient(string pipeName = PanelHostManagementProtocol.PipeName) : ILocalIntegrationAdmin
{
    public async Task<LocalIntegrationAdminResult> SendAsync(LocalIntegrationAdminRequest request, CancellationToken token = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(request.Action switch
        {
            "test_permission" => 125,
            // Fetches the certificate and makes a first reading, each with its own limit in the PanelHost.
            "homelab.connect" => 35,
            _ => 2,
        }));
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
        var json = JsonSerializer.Serialize(request, PanelHostManagementProtocol.JsonOptions) + "\n";
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(json), timeout.Token).ConfigureAwait(false);
        await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
        var line = await new BoundedUtf8LineReader(pipe).ReadLineAsync(timeout.Token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<LocalIntegrationAdminResult>(line ?? throw new IOException("Host disconnected"),
            PanelHostManagementProtocol.JsonOptions) ?? throw new IOException("Invalid host response");
    }
}
