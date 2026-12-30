using Hi_Trade.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hi_Trade.Services;

public class WebScraperHostedService : BackgroundService, IScraperTrigger
{
    private readonly ILogger<WebScraperHostedService> _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly ScraperOptions _options;
    private readonly IScraperTaskMonitor? _monitor;
    private readonly ConcurrentDictionary<string, byte> _runningRetailers = new(StringComparer.OrdinalIgnoreCase);
    private CancellationToken _hostStoppingToken = CancellationToken.None;

    public bool IsRunInProgress => !_runningRetailers.IsEmpty;

    public WebScraperHostedService(
        ILogger<WebScraperHostedService> logger,
        IServiceProvider serviceProvider,
        IOptions<ScraperOptions>? options = null,
        IScraperTaskMonitor? monitor = null)
    {
        _logger = logger;
        _serviceProvider = serviceProvider;
        _options = options?.Value ?? new ScraperOptions();
        _monitor = monitor;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _hostStoppingToken = stoppingToken;
        var scrapeInterval = _options.GetScrapeInterval();
        _logger.LogInformation(
            "WebScraperHostedService starting (runOnStartup={RunOnStartup}, interval={IntervalHours}h)",
            _options.RunOnStartup,
            scrapeInterval.TotalHours);

        if (_options.RunOnStartup)
        {
            await PerformScrapeAsync(stoppingToken);
        }
        else
        {
            RegisterDiscoveredScrapers();
        }

        using var timer = new PeriodicTimer(scrapeInterval);
        try
        {
            while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken))
            {
                await PerformScrapeAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("WebScraperHostedService stopping due to cancellation.");
        }
    }

    public ScrapeTriggerResult TriggerAll()
    {
        var scrapers = DiscoverScrapers();
        var toStart = new List<(Type Type, string ProviderName)>();

        foreach (var entry in scrapers)
        {
            var code = entry.ProviderName.ToUpperInvariant();
            _monitor?.RegisterKnownScraper(code, entry.ProviderName);

            if (!_options.IsRetailerEnabled(entry.ProviderName))
            {
                _monitor?.MarkSkipped(
                    code,
                    entry.ProviderName,
                    $"Disabled via configuration ({ScraperOptions.SectionName}:EnabledRetailers:{entry.ProviderName}).");
                continue;
            }

            if (_runningRetailers.TryAdd(code, 0))
            {
                toStart.Add(entry);
            }
        }

        if (toStart.Count == 0)
        {
            if (IsRunInProgress)
            {
                return new ScrapeTriggerResult(
                    ScrapeTriggerOutcome.AlreadyRunning,
                    "All enabled scrapers are already running.",
                    Array.Empty<string>());
            }

            return new ScrapeTriggerResult(
                ScrapeTriggerOutcome.NoEnabledScrapers,
                "No enabled scrapers are configured to run.",
                Array.Empty<string>());
        }

        var triggeredCodes = toStart.Select(s => s.ProviderName.ToUpperInvariant()).ToArray();
        _logger.LogInformation("Manual scrape triggered for: {Retailers}", string.Join(", ", triggeredCodes));

        _ = Task.Run(() => RunReservedScrapersAsync(toStart, _hostStoppingToken), _hostStoppingToken);

        return new ScrapeTriggerResult(
            ScrapeTriggerOutcome.Started,
            $"Started scrape session for {string.Join(", ", toStart.Select(s => s.ProviderName))}.",
            triggeredCodes);
    }

    public ScrapeTriggerResult TriggerRetailer(string retailerCode)
    {
        if (string.IsNullOrWhiteSpace(retailerCode))
        {
            return new ScrapeTriggerResult(
                ScrapeTriggerOutcome.NotFound,
                "Retailer code is required.",
                Array.Empty<string>());
        }

        var normalized = retailerCode.Trim().ToUpperInvariant();
        var entry = DiscoverScrapers()
            .FirstOrDefault(s => string.Equals(s.ProviderName, normalized, StringComparison.OrdinalIgnoreCase));

        if (entry.Type is null)
        {
            return new ScrapeTriggerResult(
                ScrapeTriggerOutcome.NotFound,
                $"Scraper '{normalized}' was not found.",
                Array.Empty<string>());
        }

        _monitor?.RegisterKnownScraper(normalized, entry.ProviderName);

        if (!_runningRetailers.TryAdd(normalized, 0))
        {
            return new ScrapeTriggerResult(
                ScrapeTriggerOutcome.AlreadyRunning,
                $"{entry.ProviderName} scraper is already running.",
                Array.Empty<string>());
        }

        _logger.LogInformation("Manual scrape triggered for {ProviderName}.", entry.ProviderName);
        _ = Task.Run(() => RunReservedScrapersAsync(new[] { entry }, _hostStoppingToken), _hostStoppingToken);

        return new ScrapeTriggerResult(
            ScrapeTriggerOutcome.Started,
            $"Started scrape session for {entry.ProviderName}.",
            new[] { normalized });
    }

    internal async Task PerformScrapeAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting scheduled multi-site product scraping in parallel");

        try
        {
            var scrapers = DiscoverScrapers();
            var reserved = new List<(Type Type, string ProviderName)>();

            foreach (var entry in scrapers)
            {
                var code = entry.ProviderName.ToUpperInvariant();
                _monitor?.RegisterKnownScraper(code, entry.ProviderName);

                if (!_options.IsRetailerEnabled(entry.ProviderName))
                {
                    _logger.LogInformation("Skipping disabled scraper {ProviderName}.", entry.ProviderName);
                    _monitor?.MarkSkipped(
                        code,
                        entry.ProviderName,
                        $"Disabled via configuration ({ScraperOptions.SectionName}:EnabledRetailers:{entry.ProviderName}).");
                    continue;
                }

                if (_runningRetailers.TryAdd(code, 0))
                {
                    reserved.Add(entry);
                }
                else
                {
                    _logger.LogInformation("Skipping {ProviderName} because a scrape is already in progress.", entry.ProviderName);
                }
            }

            await RunReservedScrapersAsync(reserved, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Product scraping cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Fatal error in PerformScrapeAsync");
        }
    }

    private async Task RunReservedScrapersAsync(
        IReadOnlyList<(Type Type, string ProviderName)> scrapers,
        CancellationToken cancellationToken)
    {
        var tasks = new List<Task>();
        var staggerDelay = TimeSpan.FromSeconds(Math.Max(0, _options.StartupStaggerSeconds));

        try
        {
            for (var i = 0; i < scrapers.Count; i++)
            {
                var (scraperType, providerName) = scrapers[i];
                var code = providerName.ToUpperInvariant();

                if (cancellationToken.IsCancellationRequested)
                {
                    _runningRetailers.TryRemove(code, out _);
                    continue;
                }

                tasks.Add(RunScraperInScopeAsync(scraperType, providerName, code, cancellationToken));

                if (staggerDelay > TimeSpan.Zero && i < scrapers.Count - 1 && !cancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(staggerDelay, cancellationToken);
                }
            }

            await Task.WhenAll(tasks);

            if (scrapers.Count > 0)
            {
                _logger.LogInformation("Scrape run completed for: {Retailers}.", string.Join(", ", scrapers.Select(s => s.ProviderName)));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Release any scrapers that were reserved but never launched before cancellation hit.
            for (var i = tasks.Count; i < scrapers.Count; i++)
            {
                _runningRetailers.TryRemove(scrapers[i].ProviderName.ToUpperInvariant(), out _);
            }

            await Task.WhenAll(tasks);
            _logger.LogInformation("Product scraping cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Fatal error in RunReservedScrapersAsync");
        }
    }

    private (Type Type, string ProviderName)[] DiscoverScrapers()
    {
        using var initScope = _serviceProvider.CreateScope();
        return initScope.ServiceProvider
            .GetRequiredService<IEnumerable<IWebScraper>>()
            .DistinctBy(s => s.ProviderName, StringComparer.OrdinalIgnoreCase)
            .Select(s => (s.GetType(), s.ProviderName))
            .ToArray();
    }

    private void RegisterDiscoveredScrapers()
    {
        foreach (var (_, providerName) in DiscoverScrapers())
        {
            _monitor?.RegisterKnownScraper(providerName.ToUpperInvariant(), providerName);
        }
    }

    private async Task RunScraperInScopeAsync(Type scraperType, string providerName, string retailerCode, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var scraper = scope.ServiceProvider
                .GetServices<IWebScraper>()
                .FirstOrDefault(s => string.Equals(s.ProviderName, providerName, StringComparison.OrdinalIgnoreCase))
                ?? (IWebScraper)ActivatorUtilities.CreateInstance(scope.ServiceProvider, scraperType);
            await ScrapeAsync(scraper, cancellationToken);
        }
        finally
        {
            _runningRetailers.TryRemove(retailerCode, out _);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("WebScraperHostedService stopping");
        await base.StopAsync(cancellationToken);
    }

    public async Task ScrapeAsync(IWebScraper? scraper, CancellationToken ct)
    {
        if (scraper is null || ct.IsCancellationRequested)
        {
            return;
        }

        _logger.LogInformation("Beginning scrape for {ProviderName}", scraper.ProviderName);

        try
        {
            var count = await scraper.ScrapeAsync(ct);
            _logger.LogInformation("Completed scrape for {ProviderName}: {Count} products ingested/updated.", scraper.ProviderName, count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation("Scraping cancelled for {ProviderName}", scraper.ProviderName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error scraping {ProviderName}", scraper.ProviderName);
        }
    }
}
