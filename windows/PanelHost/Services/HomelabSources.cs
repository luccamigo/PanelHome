using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PanelHost.Protocol;

namespace PanelHost.Services;

internal sealed record HomelabServerReading(int Running, int Total, IReadOnlyList<HomelabContainerMessage> Containers,
    IReadOnlyList<HomelabAlertMessage>? Alerts);

/// <summary>The server answered and does not accept the token.</summary>
internal sealed class HomelabRefusedException : Exception;

/// <summary>Where the numbers come from. Tests replace it.</summary>
internal interface IHomelabSource
{
    /// <summary>The certificate authority the server presents, as base64. Sends no token.</summary>
    Task<string> ReadRootAsync(string address, CancellationToken token);
    Task<HomelabServerReading> ReadServerAsync(string address, string root, string accessToken, CancellationToken token);
    Task<HomelabCiMessage> ReadCiAsync(string repository, CancellationToken token);
}

/// <summary>
/// Reads Zelador (its MCP endpoint, the only one that takes access tokens) and the public GitHub API.
/// The two Zelador operations are fixed here: nothing in PanelOS can ask it to change anything.
/// </summary>
internal sealed class HomelabSource : IHomelabSource
{
    private const int MaximumBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public async Task<string> ReadRootAsync(string address, CancellationToken token)
    {
        X509Certificate2? leaf = null;
        var presented = new X509Certificate2Collection();
        // Nothing is trusted yet and nothing secret is sent: this only fetches the public certificate.
        using var client = Client((_, certificate, chain, _) =>
        {
            if (certificate is null) return false;
            leaf = new X509Certificate2(certificate);
            foreach (var element in Elements(chain)) presented.Add(new X509Certificate2(element.Certificate));
            return true;
        });
        var pem = await client.GetStringAsync(new Uri(new Uri(address), ".well-known/capataz-ca.pem"), token).ConfigureAwait(false);
        X509Certificate2 root;
        try { root = X509Certificate2.CreateFromPem(pem); }
        catch (CryptographicException error) { throw new HttpRequestException("Invalid certificate authority.", error); }
        using (root)
        {
            if (leaf is null || !Trusts(root, leaf, presented, new Uri(address).Host))
                throw new HttpRequestException("The server does not match its own certificate authority.");
            return Convert.ToBase64String(root.RawData);
        }
    }

    public async Task<HomelabServerReading> ReadServerAsync(string address, string root, string accessToken, CancellationToken token)
    {
        using var authority = new X509Certificate2(Convert.FromBase64String(root));
        var host = new Uri(address).Host;
        using var client = Client((_, certificate, chain, _) =>
        {
            if (certificate is null) return false;
            var presented = new X509Certificate2Collection();
            foreach (var element in Elements(chain)) presented.Add(element.Certificate);
            using var leaf = new X509Certificate2(certificate);
            return Trusts(authority, leaf, presented, host);
        });
        var endpoint = new Uri(new Uri(address), "mcp");
        var containers = await CallAsync(client, endpoint, accessToken, "containers_list", new { all = true }, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("The server did not list its containers.");
        var alerts = await CallAsync(client, endpoint, accessToken, "alerts_list", new { }, token).ConfigureAwait(false);
        return HomelabParser.Server(containers, alerts);
    }

    public async Task<HomelabCiMessage> ReadCiAsync(string repository, CancellationToken token)
    {
        using var client = new HttpClient { Timeout = Timeout, MaxResponseContentBufferSize = MaximumBytes };
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.github.com/repos/{repository}/actions/runs?event=push&per_page=20");
        request.Headers.UserAgent.ParseAdd("PanelOS");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await client.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return HomelabParser.Ci(repository, await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
    }

    /// <summary>The text of the answer, or null when the server answered that the operation failed.</summary>
    private static async Task<string?> CallAsync(HttpClient client, Uri endpoint, string accessToken, string tool, object arguments, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Content = new StringContent(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments },
        }), Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new HomelabRefusedException();
        response.EnsureSuccessStatusCode();
        return HomelabParser.ToolText(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
    }

    private static HttpClient Client(RemoteCertificateValidationCallback validate) => new(new SocketsHttpHandler
    {
        // The address is a private one: a proxy must never see the token.
        UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(5),
        SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = validate },
    }) { Timeout = Timeout, MaxResponseContentBufferSize = MaximumBytes };

    private static IEnumerable<X509ChainElement> Elements(X509Chain? chain) => chain?.ChainElements ?? Enumerable.Empty<X509ChainElement>();

    /// <summary>Only <paramref name="root"/> counts, never the authorities installed in Windows.</summary>
    internal static bool Trusts(X509Certificate2 root, X509Certificate2 leaf, X509Certificate2Collection presented, string host)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.ExtraStore.AddRange(presented);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        return leaf.MatchesHostname(host, allowWildcards: false, allowCommonName: false) && chain.Build(leaf);
    }
}

internal static partial class HomelabAddress
{
    /// <summary>
    /// The base address, or null. Only an https address of a Tailscale device (100.64.0.0/10) is taken, because
    /// Tailscale already proves which computer answers there when its certificate is learned.
    /// </summary>
    internal static string? Parse(string? text)
    {
        text = text?.Trim() ?? "";
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0 ||
            uri.HostNameType != UriHostNameType.IPv4 || !IPAddress.TryParse(uri.Host, out var address)) return null;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 100 && bytes[1] is >= 64 and <= 127 ? $"https://{address}:{uri.Port}/" : null;
    }

    internal static bool IsToken(string? text) => text is not null && TokenPattern().IsMatch(text);

    internal static bool IsRepository(string? text) => text is not null && RepositoryPattern().IsMatch(text) &&
        text[(text.IndexOf('/') + 1)..] is not ("." or "..");

    [GeneratedRegex(@"\Acpz_[A-Za-z0-9_-]{16,200}\z")] private static partial Regex TokenPattern();
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9._-]{1,100}\z")] private static partial Regex RepositoryPattern();
}

/// <summary>Everything read here came from another computer, so it is cut to size and never interpreted.</summary>
internal static class HomelabParser
{
    internal static string? ToolText(string json)
    {
        using var document = JsonDocument.Parse(json);
        var result = document.RootElement.GetProperty("result");
        if (result.TryGetProperty("isError", out var failed) && failed.ValueKind == JsonValueKind.True) return null;
        return result.GetProperty("content")[0].GetProperty("text").GetString();
    }

    internal static HomelabServerReading Server(string containersText, string? alertsText)
    {
        using var document = JsonDocument.Parse(Inside(containersText));
        var all = document.RootElement.EnumerateArray()
            .Select(item => new HomelabContainerMessage { Name = Clean(Text(item, "name"), HomelabProtocolLimits.MaximumNameLength), State = State(item) })
            .Where(item => item.Name.Length > 0)
            .OrderBy(item => item.State switch { HomelabContainerState.Problem => 0, HomelabContainerState.Stopped => 1, _ => 2 })
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(HomelabProtocolLimits.MaximumCount)
            .ToList();
        return new(
            all.Count(item => item.State == HomelabContainerState.Running),
            all.Count,
            all.Take(HomelabProtocolLimits.MaximumContainers).ToList(),
            alertsText is null ? null : Alerts(alertsText));
    }

    /// <summary>The runs of the latest push. One failure is enough; a cancelled or skipped run says nothing.</summary>
    internal static HomelabCiMessage Ci(string repository, string json)
    {
        using var document = JsonDocument.Parse(json);
        var runs = document.RootElement.GetProperty("workflow_runs").EnumerateArray()
            .Select(run => (Sha: Text(run, "head_sha"), Branch: Text(run, "head_branch"), Done: Text(run, "status") == "completed",
                Conclusion: Text(run, "conclusion"), At: Time(Text(run, "created_at"))))
            .Where(run => !run.Done || run.Conclusion is "success" or "failure" or "timed_out" or "startup_failure")
            .OrderByDescending(run => run.At)
            .ToList();
        if (runs.Count == 0) return new() { Repo = repository, Status = HomelabCiStatus.None };
        var latest = runs.Where(run => run.Sha == runs[0].Sha).ToList();
        var branch = Clean(runs[0].Branch, HomelabProtocolLimits.MaximumNameLength);
        return new()
        {
            Repo = repository,
            Status = latest.Any(run => run.Done && run.Conclusion != "success") ? HomelabCiStatus.Failed
                : latest.Any(run => !run.Done) ? HomelabCiStatus.Running : HomelabCiStatus.Passed,
            Branch = branch.Length > 0 ? branch : null,
            At = runs[0].At > 0 ? runs[0].At : null,
        };
    }

    private static List<HomelabAlertMessage> Alerts(string text)
    {
        using var document = JsonDocument.Parse(Inside(text));
        return document.RootElement.GetProperty("alerts").EnumerateArray()
            .Where(item => Text(item, "status") == "firing")
            .Select(item => new HomelabAlertMessage
            {
                Message = Clean(Text(item, "message"), HomelabProtocolLimits.MaximumAlertLength),
                Severity = Text(item, "severity") is "critical" or "warning" ? Text(item, "severity") : "info",
            })
            .Where(item => item.Message.Length > 0)
            .OrderBy(item => item.Severity switch { "critical" => 0, "warning" => 1, _ => 2 })
            .Take(HomelabProtocolLimits.MaximumAlerts)
            .ToList();
    }

    private static string State(JsonElement item) => (Text(item, "state"), Text(item, "health")) switch
    {
        ("restarting" or "dead", _) or ("running", "unhealthy") => HomelabContainerState.Problem,
        ("running", _) => HomelabContainerState.Running,
        _ => HomelabContainerState.Stopped,
    };

    /// <summary>Zelador wraps its data in one <c>untrusted</c> element, with any inner <c>&lt;</c> escaped.</summary>
    private static string Inside(string text)
    {
        var start = text.IndexOf('\n');
        var end = text.LastIndexOf("</untrusted>", StringComparison.Ordinal);
        if (!text.StartsWith("<untrusted ", StringComparison.Ordinal) || start < 0 || end < start) throw new InvalidDataException("Unexpected answer.");
        return text[start..end];
    }

    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static long Time(string text) => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal, out var at) ? at.ToUnixTimeSeconds() : 0;

    private static string Clean(string text, int limit)
    {
        text = Regex.Replace(text, @"[\p{Cc}\p{Cf}\s]+", " ").Trim();
        if (text.Length <= limit) return text;
        // Never half of an emoji.
        return text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)].TrimEnd();
    }
}
