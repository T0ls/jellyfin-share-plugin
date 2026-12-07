using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinShare.Sidecar;

/// <summary>
/// Asks the sidecar to re-read users and libraries (POST /plugin/v1/refresh) after changes in Jellyfin.
/// </summary>
/// <remarks>
/// Changes come in bursts (a library scan, a user edit that saves several fields), so requests are coalesced:
/// one call goes out once no change has arrived for <see cref="Debounce"/>, and at the latest
/// <see cref="MaxDelay"/> after the first change. Calls never overlap; changes during a call cause one more.
/// The sidecar's own periodic re-read remains the fallback for anything missed here.
/// </remarks>
public sealed class SidecarRefreshScheduler : IDisposable
{
    /// <summary>
    /// Quiet period before a refresh is sent.
    /// </summary>
    public static readonly TimeSpan Debounce = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Longest wait after the first change, even if changes keep coming.
    /// </summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets how long calls are skipped after the sidecar answered that it lacks the refresh route.
    /// </summary>
    public static readonly TimeSpan UnsupportedRetry = TimeSpan.FromHours(1);

    private readonly TimeSpan _debounce;
    private readonly TimeSpan _maxDelay;
    private readonly TimeSpan _unsupportedRetry;
    private readonly SidecarClient _sidecar;
    private readonly ILogger<SidecarRefreshScheduler> _logger;
    private readonly Timer _timer;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _lock = new();

    private DateTime? _firstPending;
    private string? _pendingReason;
    private bool _sending;
    private bool _sendAgain;

    // Settings for which the sidecar lacked the refresh route. No calls until they change or the retry time passes,
    // which covers a sidecar updated while Jellyfin keeps running.
    private string? _unsupportedFor;
    private DateTime _unsupportedUntil;

    /// <summary>
    /// Initializes a new instance of the <see cref="SidecarRefreshScheduler"/> class.
    /// </summary>
    /// <param name="sidecar">Client for the sidecar's plugin API.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{T}"/> interface.</param>
    public SidecarRefreshScheduler(SidecarClient sidecar, ILogger<SidecarRefreshScheduler> logger)
        : this(sidecar, logger, Debounce, MaxDelay, UnsupportedRetry)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SidecarRefreshScheduler"/> class with custom timing, for tests.
    /// </summary>
    /// <param name="sidecar">Client for the sidecar's plugin API.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{T}"/> interface.</param>
    /// <param name="debounce">Quiet period before a refresh is sent.</param>
    /// <param name="maxDelay">Longest wait after the first change.</param>
    /// <param name="unsupportedRetry">How long calls are skipped after a 404.</param>
    internal SidecarRefreshScheduler(
        SidecarClient sidecar,
        ILogger<SidecarRefreshScheduler> logger,
        TimeSpan debounce,
        TimeSpan maxDelay,
        TimeSpan unsupportedRetry)
    {
        _debounce = debounce;
        _maxDelay = maxDelay;
        _unsupportedRetry = unsupportedRetry;
        _sidecar = sidecar;
        _logger = logger;
        _timer = new Timer(_ => OnTimer());
    }

    /// <summary>
    /// Schedules a refresh.
    /// </summary>
    /// <param name="reason">What changed, for the debug log.</param>
    public void Request(string reason)
    {
        lock (_lock)
        {
            if (_shutdown.IsCancellationRequested)
            {
                return;
            }

            var now = DateTime.UtcNow;
            _firstPending ??= now;
            _pendingReason = reason;
            var latest = _firstPending.Value + _maxDelay - now;
            var due = latest < _debounce ? latest : _debounce;
            _timer.Change(due < TimeSpan.Zero ? TimeSpan.Zero : due, Timeout.InfiniteTimeSpan);
        }

        _logger.LogDebug("Jellyfin Share: sidecar refresh scheduled ({Reason})", reason);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            _shutdown.Cancel();
            _timer.Dispose();
        }

        _shutdown.Dispose();
    }

    private void OnTimer()
    {
        string? reason;
        lock (_lock)
        {
            if (_shutdown.IsCancellationRequested)
            {
                return;
            }

            reason = _pendingReason;
            _firstPending = null;
            _pendingReason = null;
            if (_sending)
            {
                _sendAgain = true;
                return;
            }

            _sending = true;
        }

        _ = SendLoopAsync(reason);
    }

    private async Task SendLoopAsync(string? reason)
    {
        while (true)
        {
            try
            {
                await SendAsync(reason).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Never let a failed notification escape a background task.
                _logger.LogWarning(ex, "Jellyfin Share: sidecar refresh failed");
            }
            catch (OperationCanceledException)
            {
                return;
            }

            lock (_lock)
            {
                if (!_sendAgain || _shutdown.IsCancellationRequested)
                {
                    _sending = false;
                    return;
                }

                _sendAgain = false;
                reason = "changes during the previous refresh";
            }
        }
    }

    private async Task SendAsync(string? reason)
    {
        var config = Plugin.Instance?.Configuration;
        var settings = config is null ? null : config.SidecarUrl + "\n" + config.PluginToken;
        if (settings is not null && settings == _unsupportedFor && DateTime.UtcNow < _unsupportedUntil)
        {
            return;
        }

        SidecarResponse response;
        try
        {
            response = await _sidecar
                .SendAsync(HttpMethod.Post, "refresh", null, SidecarClient.ReadTimeout, _shutdown.Token)
                .ConfigureAwait(false);
        }
        catch (SidecarException ex) when (ex.Failure == SidecarFailure.NotConfigured)
        {
            _logger.LogDebug("Jellyfin Share: sidecar refresh skipped: {Reason}", ex.Message);
            return;
        }
        catch (SidecarException ex)
        {
            _logger.LogWarning(
                "Jellyfin Share: could not ask the sidecar to refresh users and libraries: {Reason}. It re-reads them periodically",
                ex.Message);
            return;
        }

        switch (response.StatusCode)
        {
            case >= 200 and < 300:
                _unsupportedFor = null;
                _logger.LogDebug("Jellyfin Share: sidecar refresh requested ({Reason})", reason);
                break;
            case StatusCodes.Status404NotFound:
                if (settings == _unsupportedFor)
                {
                    _unsupportedUntil = DateTime.UtcNow + _unsupportedRetry;
                    break;
                }

                _unsupportedFor = settings;
                _unsupportedUntil = DateTime.UtcNow + _unsupportedRetry;
                _logger.LogInformation(
                    "Jellyfin Share: the sidecar does not support refresh notifications; it re-reads users and libraries periodically. Update the sidecar to apply changes immediately");
                break;
            case StatusCodes.Status401Unauthorized:
                _logger.LogError("Jellyfin Share: the sidecar rejected the plugin token. Set the same value as its PLUGIN_TOKEN");
                break;
            default:
                _logger.LogWarning(
                    "Jellyfin Share: sidecar refresh returned HTTP {Status}: {Body}",
                    response.StatusCode,
                    response.JsonBody);
                break;
        }
    }
}
