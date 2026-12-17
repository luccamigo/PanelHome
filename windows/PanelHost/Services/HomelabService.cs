using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PanelHost.Protocol;
using PanelOS.Windows.Management;

namespace PanelHost.Services;

/// <summary>
/// Keeps the last reading of the home server and of the repositories. It reads only while a tablet
/// asks through <see cref="Read"/>: Zelador records every reading in its history, so no tablet, no reading.
/// </summary>
internal sealed class HomelabService
{
    internal static readonly TimeSpan ServerInterval = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan CiInterval = TimeSpan.FromMinutes(5);
    /// <summary>A refused token stays refused; trying often would only fill the history of the server.</summary>
    internal static readonly TimeSpan RefusedInterval = TimeSpan.FromMinutes(10);
    /// <summary>One lost reading does not clear the page.</summary>
    internal static readonly TimeSpan ServerKeep = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan CiKeep = TimeSpan.FromMinutes(15);

    private readonly LocalIntegrationSettingsStore _store;
    private readonly IHomelabSource _source;
    private readonly TimeProvider _clock;
    private readonly ILogger _log;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _admin = new(1);
    private readonly Dictionary<string, (HomelabCiMessage State, DateTimeOffset At)> _ci = new(StringComparer.OrdinalIgnoreCase);
    private HomelabSettings _settings = new();
    private HomelabServerReading? _server;
    private DateTimeOffset _serverAt, _nextServer, _nextCi;
    private string? _failure;
    private Task _serverPoll = Task.CompletedTask, _ciPoll = Task.CompletedTask;

    internal HomelabService(LocalIntegrationSettingsStore store, IHomelabSource source, TimeProvider? clock = null,
        ILogger<HomelabService>? log = null)
    {
        _store = store; _source = source; _clock = clock ?? TimeProvider.System; _log = log ?? NullLogger<HomelabService>.Instance;
        try { _settings = store.LoadHomelab(); }
        catch (Exception error) when (error is IOException or CryptographicException or JsonException or FormatException or UnauthorizedAccessException)
        { _log.LogWarning("The homelab settings could not be read; the page stays off."); }
    }

    /// <summary>The readings in course, for the tests.</summary>
    internal Task Polls { get { lock (_sync) return Task.WhenAll(_serverPoll, _ciPoll); } }

    internal HomelabStateMessage Read()
    {
        lock (_sync)
        {
            var now = _clock.GetUtcNow();
            if (_settings.Address is not null && now >= _nextServer && _serverPoll.IsCompleted)
            {
                _nextServer = now + ServerInterval;
                _serverPoll = PollServerAsync(_settings);
            }
            if (_settings.Repositories.Count > 0 && now >= _nextCi && _ciPoll.IsCompleted)
            {
                _nextCi = now + CiInterval;
                _ciPoll = PollCiAsync(_settings);
            }
            return new() { Server = Server(now), Ci = _settings.Repositories.Select(name => Ci(name, now)).ToList() };
        }
    }

    /// <summary>What the Control Center shows. Never the token.</summary>
    internal (string State, string? Address, IReadOnlyList<string> Repositories) Status()
    {
        lock (_sync) return (Server(_clock.GetUtcNow()).Status, _settings.Address, _settings.Repositories);
    }

    /// <summary>Returns the error, or null when it was done.</summary>
    internal async Task<string?> AdminAsync(LocalIntegrationAdminRequest request, CancellationToken token)
    {
        await _admin.WaitAsync(token).ConfigureAwait(false);
        try
        {
            switch (request.Action)
            {
                case "homelab.connect":
                    if (HomelabAddress.Parse(request.Address) is not { } address) return "homelab_address";
                    var access = request.Token?.Trim();
                    if (!HomelabAddress.IsToken(access)) return "homelab_token";
                    string root;
                    HomelabServerReading reading;
                    try
                    {
                        root = await _source.ReadRootAsync(address, token).ConfigureAwait(false);
                        // Proves that the token works before anything is saved.
                        reading = await _source.ReadServerAsync(address, root, access!, token).ConfigureAwait(false);
                    }
                    catch (HomelabRefusedException) { return "homelab_refused"; }
                    catch (Exception error) when (!token.IsCancellationRequested && IsReadingFailure(error)) { return "homelab_unreachable"; }
                    Save(_settings with { Address = address, Token = access, Root = root });
                    lock (_sync) { _server = reading; _serverAt = _clock.GetUtcNow(); _nextServer = _serverAt + ServerInterval; }
                    _log.LogInformation("Homelab server connected.");
                    return null;
                case "homelab.disconnect":
                    Save(_settings with { Address = null, Token = null, Root = null });
                    _log.LogInformation("Homelab server disconnected.");
                    return null;
                case "homelab.repositories":
                    var names = (request.Repositories ?? []).Select(name => name.Trim()).Where(name => name.Length > 0)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (names.Count > HomelabProtocolLimits.MaximumRepositories || !names.All(HomelabAddress.IsRepository)) return "homelab_repositories";
                    Save(_settings with { Repositories = names });
                    return null;
                default: return "unknown_action";
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException) { return "settings_unavailable"; }
        finally { _admin.Release(); }
    }

    private void Save(HomelabSettings settings)
    {
        _store.SaveHomelab(settings);
        lock (_sync)
        {
            if ((_settings.Address, _settings.Token) != (settings.Address, settings.Token)) { _server = null; _failure = null; _nextServer = default; }
            else _nextCi = default;
            _settings = settings;
        }
    }

    private HomelabServerMessage Server(DateTimeOffset now)
    {
        if (_settings.Address is null) return new();
        if (_server is { } server && now - _serverAt < ServerKeep)
            return new()
            {
                Status = HomelabServerStatus.Ready, ReadAt = _serverAt.ToUnixTimeSeconds(), Running = server.Running, Total = server.Total,
                Containers = server.Containers, Alerts = server.Alerts,
            };
        return new() { Status = _failure ?? HomelabServerStatus.Waiting };
    }

    private HomelabCiMessage Ci(string repository, DateTimeOffset now) =>
        _ci.TryGetValue(repository, out var known) && now - known.At < CiKeep ? known.State : new() { Repo = repository };

    private async Task PollServerAsync(HomelabSettings settings)
    {
        HomelabServerReading? reading = null;
        string? failure = null;
        try { reading = await Task.Run(() => _source.ReadServerAsync(settings.Address!, settings.Root!, settings.Token!, CancellationToken.None)).ConfigureAwait(false); }
        catch (HomelabRefusedException) { failure = HomelabServerStatus.Refused; }
        catch (Exception error) when (IsReadingFailure(error)) { failure = HomelabServerStatus.Unreachable; }
        lock (_sync)
        {
            // The user connected another server meanwhile: this answer is not about it.
            if ((_settings.Address, _settings.Token) != (settings.Address, settings.Token)) return;
            if (failure != _failure) _log.LogInformation("Homelab server reading: {Result}.", failure ?? "ok");
            _failure = failure;
            if (reading is not null) { _server = reading; _serverAt = _clock.GetUtcNow(); }
            if (failure == HomelabServerStatus.Refused) { _server = null; _nextServer = _clock.GetUtcNow() + RefusedInterval; }
        }
    }

    private async Task PollCiAsync(HomelabSettings settings)
    {
        foreach (var repository in settings.Repositories)
        {
            HomelabCiMessage? state = null;
            try { state = await Task.Run(() => _source.ReadCiAsync(repository, CancellationToken.None)).ConfigureAwait(false); }
            catch (Exception error) when (IsReadingFailure(error)) { }
            lock (_sync)
            {
                var now = _clock.GetUtcNow();
                if (state is not null) _ci[repository] = (state, now);
                else if (!_ci.TryGetValue(repository, out var known) || now - known.At >= CiKeep || known.State.Status == HomelabCiStatus.Unavailable)
                    _ci[repository] = (new() { Repo = repository, Status = HomelabCiStatus.Unavailable }, now);
            }
        }
    }

    /// <summary>Whatever another computer can cause, network or content, is a failed reading and never ends the session.</summary>
    private static bool IsReadingFailure(Exception error) => error is HttpRequestException or OperationCanceledException or JsonException or
        IOException or InvalidDataException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException or FormatException or CryptographicException;
}
