using Hi_Trade.Hubs;
using Hi_Trade.Services.Interfaces;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Hi_Trade.Services;

public sealed class ScraperMonitorBroadcaster : BackgroundService
{
    private static readonly TimeSpan ThrottleInterval = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan ActiveHeartbeatInterval = TimeSpan.FromSeconds(2);

    private readonly IScraperTaskMonitor _monitor;
    private readonly IHubContext<ScraperMonitorHub> _hubContext;
    private readonly ILogger<ScraperMonitorBroadcaster> _logger;
    private readonly SemaphoreSlim _signal = new(0, 1);

    public ScraperMonitorBroadcaster(
        IScraperTaskMonitor monitor,
        IHubContext<ScraperMonitorHub> hubContext,
        ILogger<ScraperMonitorBroadcaster> logger)
    {
        _monitor = monitor;
        _hubContext = hubContext;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _monitor.Changed += OnMonitorChanged;
        long lastBroadcastVersion = -1;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var hasActiveTasks = _monitor.GetOverview().ActiveCount > 0;
                var waitTimeout = hasActiveTasks ? ActiveHeartbeatInterval : Timeout.InfiniteTimeSpan;

                var signaled = await _signal.WaitAsync(waitTimeout, stoppingToken);

                if (signaled)
                {
                    // Coalesce rapid bursts of scraper progress updates into a single SignalR push.
                    await Task.Delay(ThrottleInterval, stoppingToken);
                    while (_signal.Wait(0))
                    {
                        // Drain any extra signals queued during the throttle window.
                    }
                }

                var currentVersion = _monitor.Version;
                if (currentVersion == lastBroadcastVersion && !hasActiveTasks)
                {
                    continue;
                }

                var overview = _monitor.GetOverview();
                lastBroadcastVersion = overview.Version;

                try
                {
                    await _hubContext.Clients.All.SendAsync(
                        ScraperMonitorHub.StatusUpdatedEvent,
                        overview,
                        stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to broadcast scraper monitor update over SignalR.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            _monitor.Changed -= OnMonitorChanged;
        }
    }

    public override void Dispose()
    {
        _monitor.Changed -= OnMonitorChanged;
        _signal.Dispose();
        base.Dispose();
    }

    private void OnMonitorChanged()
    {
        if (_signal.CurrentCount == 0)
        {
            try
            {
                _signal.Release();
            }
            catch (ObjectDisposedException)
            {
                // Service is shutting down.
            }
            catch (SemaphoreFullException)
            {
                // Already signaled.
            }
        }
    }
}
