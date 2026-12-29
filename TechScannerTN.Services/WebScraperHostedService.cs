using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hi_Trade.Services;

public class WebScraperHostedService : BackgroundService
{
    private readonly ILogger<WebScraperHostedService> _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly ScraperOptions _options;

    public WebScraperHostedService(
        ILogger<WebScraperHostedService> logger,
        IServiceProvider serviceProvider,
        IOptions<ScraperOptions>? options = null)
    {
        _logger = logger;
        _serviceProvider = serviceProvider;
        _options = options?.Value ?? new ScraperOptions();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var scrapeInterval = _options.GetScrapeInterval();
        _logger.LogInformation(
            "WebScraperHostedService starting (runOnStartup={RunOnStartup}, interval={IntervalHours}h)",
            _options.RunOnStartup,
            scrapeInterval.TotalHours);

        if (_options.RunOnStartup)
        {
            await PerformScrapeAsync(stoppingToken);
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

    internal async Task PerformScrapeAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting scheduled multi-site product scraping in parallel");

        try
        {
            (Type Type, string ProviderName)[] scrapers;
            using (var initScope = _serviceProvider.CreateScope())
            {
                scrapers = initScope.ServiceProvider
                    .GetRequiredService<IEnumerable<IWebScraper>>()
                    .DistinctBy(s => s.ProviderName, StringComparer.OrdinalIgnoreCase)
                    .Select(s => (s.GetType(), s.ProviderName))
                    .ToArray();
            }

            var tasks = new List<Task>();
            var staggerDelay = TimeSpan.FromSeconds(Math.Max(0, _options.StartupStaggerSeconds));

            foreach (var (scraperType, providerName) in scrapers)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (!_options.IsRetailerEnabled(providerName))
                {
                    _logger.LogInformation("Skipping disabled scraper {ProviderName}.", providerName);
                    continue;
                }

                tasks.Add(RunScraperInScopeAsync(scraperType, providerName, cancellationToken));

                if (staggerDelay > TimeSpan.Zero && !cancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(staggerDelay, cancellationToken);
                }
            }

            await Task.WhenAll(tasks);

            _logger.LogInformation("All scheduled retailer scrapes completed.");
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

    private async Task RunScraperInScopeAsync(Type scraperType, string providerName, CancellationToken cancellationToken)
    {
        using var scope = _serviceProvider.CreateScope();
        var scraper = scope.ServiceProvider
            .GetServices<IWebScraper>()
            .FirstOrDefault(s => string.Equals(s.ProviderName, providerName, StringComparison.OrdinalIgnoreCase))
            ?? (IWebScraper)ActivatorUtilities.CreateInstance(scope.ServiceProvider, scraperType);
        await ScrapeAsync(scraper, cancellationToken);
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
