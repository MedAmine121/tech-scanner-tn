using Hi_Trade.Models.DTOs;
using Hi_Trade.Services.Interfaces;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Hi_Trade.Services;

public abstract class BaseCatalogScraper : IWebScraper
{
    private const int MinHtmlLengthForSelectorWarning = 500;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger _logger;
    private readonly IProductIngestionService _ingestionService;
    private readonly ScraperOptions _options;
    private readonly IScraperTaskMonitor? _monitor;
    private readonly SemaphoreSlim _rateLimitGate = new(1, 1);
    private DateTimeOffset _nextRequestAllowedAt = DateTimeOffset.MinValue;

    public abstract string ProviderName { get; }
    protected abstract string RetailerCode { get; }
    protected abstract string HttpClientName { get; }
    protected abstract Uri BaseUri { get; }
    protected abstract string MenuUrl { get; }

    protected ILogger Logger => _logger;

    protected BaseCatalogScraper(
        IHttpClientFactory httpClientFactory,
        ILogger logger,
        IProductIngestionService ingestionService,
        IOptions<ScraperOptions>? options = null,
        IScraperTaskMonitor? monitor = null)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _ingestionService = ingestionService;
        _options = options?.Value ?? new ScraperOptions();
        _monitor = monitor;
    }

    public async Task<int> ScrapeAsync(CancellationToken cancellationToken = default)
    {
        var session = await _ingestionService.StartScrapeSessionAsync(RetailerCode, cancellationToken);
        var metricsLock = new object();
        var totalMetrics = IngestionResult.Empty;
        _monitor?.StartRun(RetailerCode, ProviderName, session.Id);

        try
        {
            var categoryTree = await GetCategoryTreeAsync(cancellationToken);
            _monitor?.SetCategoriesDiscovered(
                RetailerCode,
                categoryTree.AllCategories.Count,
                categoryTree.CrawlCategories.Count);

            if (categoryTree.AllCategories.Count == 0)
            {
                _logger.LogError(
                    "{ProviderName} category menu parsed 0 categories from {MenuUrl}. Verify HTML selectors.",
                    ProviderName,
                    MenuUrl);
            }
            else if (categoryTree.CrawlCategories.Count == 0)
            {
                _logger.LogWarning(
                    "{ProviderName} discovered {TotalCategories} categories but 0 crawlable leaf categories.",
                    ProviderName,
                    categoryTree.AllCategories.Count);
            }

            await _ingestionService.StoreRetailerCategoriesAsync(RetailerCode, categoryTree.AllCategories, cancellationToken);

            _logger.LogInformation(
                "{ProviderName} discovered {TotalCategories} categories; crawling {LeafCategories} leaf catalog categories (parallelism={Parallelism}).",
                ProviderName,
                categoryTree.AllCategories.Count,
                categoryTree.CrawlCategories.Count,
                _options.GetEffectiveParallelism());

            var processedReferences = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            var failedCategories = 0;
            var emptyProductPages = 0;

            var channel = Channel.CreateBounded<IReadOnlyList<ScrapedProductItem>>(
                new BoundedChannelOptions(_options.GetEffectiveChannelCapacity())
                {
                    SingleReader = true,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.Wait
                });

            using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            var consumerTask = ConsumeIngestionBatchesAsync(
                channel.Reader,
                batchResult =>
                {
                    lock (metricsLock)
                    {
                        totalMetrics += batchResult;
                    }
                    _monitor?.AddIngestionMetrics(
                        RetailerCode,
                        batchResult.IngestedCount,
                        batchResult.NewCount,
                        batchResult.UpdatedCount,
                        batchResult.PriceChangedCount);
                },
                pipelineCts);

            try
            {
                await Parallel.ForEachAsync(
                    categoryTree.CrawlCategories,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = _options.GetEffectiveParallelism(),
                        CancellationToken = pipelineCts.Token
                    },
                    async (category, ct) =>
                    {
                        await ScrapeCategoryAsync(
                            category,
                            processedReferences,
                            channel.Writer,
                            () => Interlocked.Increment(ref failedCategories),
                            () => Interlocked.Increment(ref emptyProductPages),
                            ct);
                    });
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && pipelineCts.IsCancellationRequested)
            {
                // Consumer faulted and cancelled the pipeline; awaiting consumerTask below surfaces the root exception.
            }
            finally
            {
                channel.Writer.TryComplete();
            }

            await consumerTask;

            if (failedCategories == 0)
            {
                _monitor?.SetStatus(
                    RetailerCode,
                    ScraperTaskStatus.DeactivatingStale,
                    "Checking for stale listings to deactivate...");

                await _ingestionService.DeactivateStaleListingsAsync(
                    RetailerCode,
                    session.StartedAt,
                    totalMetrics.IngestedCount,
                    cancellationToken);
            }
            else
            {
                _logger.LogWarning(
                    "Skipping {ProviderName} stale listing deactivation because {FailedCategories} categories failed to fetch.",
                    ProviderName,
                    failedCategories);
            }

            if (emptyProductPages > 0)
            {
                _logger.LogWarning(
                    "{ProviderName} encountered {EmptyPages} non-empty category pages with 0 parsed product cards.",
                    ProviderName,
                    emptyProductPages);
            }

            var errorMessage = failedCategories > 0
                ? $"{failedCategories} of {categoryTree.CrawlCategories.Count} categories failed to fetch."
                : null;

            _logger.LogInformation(
                "{ProviderName} scraping completed. Ingested={IngestedCount}, New={NewCount}, Updated={UpdatedCount}, PriceChanges={PriceChangesCount}, FailedCategories={FailedCategories}.",
                ProviderName,
                totalMetrics.IngestedCount,
                totalMetrics.NewCount,
                totalMetrics.UpdatedCount,
                totalMetrics.PriceChangedCount,
                failedCategories);

            await _ingestionService.CompleteScrapeSessionAsync(
                session.Id,
                totalMetrics.IngestedCount,
                totalMetrics.UpdatedCount,
                totalMetrics.NewCount,
                totalMetrics.PriceChangedCount,
                errorMessage,
                cancellationToken);

            _monitor?.CompleteRun(
                RetailerCode,
                failedCategories > 0 ? ScraperTaskStatus.CompletedWithErrors : ScraperTaskStatus.Completed,
                errorMessage);

            return totalMetrics.IngestedCount;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await _ingestionService.CompleteScrapeSessionAsync(
                session.Id,
                totalMetrics.IngestedCount,
                totalMetrics.UpdatedCount,
                totalMetrics.NewCount,
                totalMetrics.PriceChangedCount,
                "Scrape cancelled.",
                CancellationToken.None);

            _monitor?.CompleteRun(RetailerCode, ScraperTaskStatus.Cancelled, "Scrape cancelled.");
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Error scraping {ProviderName} categories and products.", ProviderName);
            await _ingestionService.CompleteScrapeSessionAsync(
                session.Id,
                totalMetrics.IngestedCount,
                totalMetrics.UpdatedCount,
                totalMetrics.NewCount,
                totalMetrics.PriceChangedCount,
                exception.Message,
                cancellationToken);

            _monitor?.CompleteRun(RetailerCode, ScraperTaskStatus.Failed, exception.Message);
            return totalMetrics.IngestedCount;
        }
    }

    public async Task<IEnumerable<CategoryDto>> GetCategoriesAsync(CancellationToken cancellationToken = default)
    {
        return (await GetCategoryTreeAsync(cancellationToken)).AllCategories;
    }

    protected abstract CategoryParseResult ParseCategoryTreeCore(string html);

    protected abstract IEnumerable<HtmlNode> SelectProductCards(HtmlDocument document);

    protected abstract ScrapedProductItem? ParseProduct(HtmlNode card, CategoryDto category);

    protected abstract string? GetNextPageUrl(HtmlDocument document);

    private async Task ConsumeIngestionBatchesAsync(
        ChannelReader<IReadOnlyList<ScrapedProductItem>> reader,
        Action<IngestionResult> onBatchIngested,
        CancellationTokenSource pipelineCts)
    {
        try
        {
            await foreach (var batch in reader.ReadAllAsync(pipelineCts.Token))
            {
                if (batch.Count == 0)
                {
                    continue;
                }

                var result = await _ingestionService.IngestBatchWithMetricsAsync(batch, pipelineCts.Token);
                onBatchIngested(result);
            }
        }
        catch (OperationCanceledException) when (pipelineCts.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            pipelineCts.Cancel();
            throw;
        }
    }

    private async Task<CategoryParseResult> GetCategoryTreeAsync(CancellationToken cancellationToken)
    {
        var html = await FetchHtmlWithRetryAsync(MenuUrl, isMenuRequest: true, cancellationToken);
        if (html is null)
        {
            throw new HttpRequestException($"Could not retrieve the {ProviderName} menu from {MenuUrl}.");
        }

        try
        {
            return ParseCategoryTreeCore(html);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Could not parse the {ProviderName} menu.", ProviderName);
            throw new InvalidOperationException($"The {ProviderName} menu could not be parsed.", exception);
        }
    }

    private async Task ScrapeCategoryAsync(
        CategoryDto category,
        ConcurrentDictionary<string, byte> processedReferences,
        ChannelWriter<IReadOnlyList<ScrapedProductItem>> batchWriter,
        Action onCategoryFailed,
        Action onEmptyPage,
        CancellationToken cancellationToken)
    {
        var pageUrl = category.Url;
        var visitedPages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var categorySucceeded = true;
        string? categoryError = null;

        _monitor?.CategoryStarted(RetailerCode, category.Title);
        try
        {
            while (!string.IsNullOrWhiteSpace(pageUrl) && visitedPages.Add(pageUrl))
            {
                var html = await FetchHtmlWithRetryAsync(pageUrl, isMenuRequest: false, cancellationToken);
                if (html is null)
                {
                    categorySucceeded = false;
                    categoryError = $"Failed to fetch page {pageUrl} for '{category.Title}'.";
                    onCategoryFailed();
                    return;
                }

                var document = new HtmlDocument();
                document.LoadHtml(html);

                var productCards = SelectProductCards(document).ToList();
                var isEmptyPage = productCards.Count == 0 && html.Length >= MinHtmlLengthForSelectorWarning;
                if (isEmptyPage)
                {
                    _logger.LogWarning(
                        "{ProviderName} parsed 0 product cards on non-empty page {PageUrl} (category='{Category}', htmlLength={HtmlLength}). Possible HTML/CSS change.",
                        ProviderName,
                        pageUrl,
                        category.Title,
                        html.Length);
                    onEmptyPage();
                }

                var pageItems = new List<ScrapedProductItem>();
                foreach (var card in productCards)
                {
                    var item = ParseProduct(card, category);
                    if (item is not null && processedReferences.TryAdd(item.RetailerSku, 0))
                    {
                        pageItems.Add(item);
                    }
                }

                _monitor?.PageFetched(RetailerCode, pageItems.Count, isEmptyPage);

                if (pageItems.Count > 0)
                {
                    await batchWriter.WriteAsync(pageItems, cancellationToken);
                }

                pageUrl = GetNextPageUrl(document);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            categorySucceeded = false;
            categoryError = ex.Message;
            throw;
        }
        finally
        {
            _monitor?.CategoryCompleted(RetailerCode, category.Title, categorySucceeded, categoryError);
        }
    }

    private async Task<string?> FetchHtmlWithRetryAsync(
        string url,
        bool isMenuRequest,
        CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(HttpClientName);
        var maxRetries = _options.GetEffectiveMaxPageRetries();
        var (minDelayMs, maxDelayMs) = _options.GetEffectiveDelayRangeMs();
        var useDelays = maxDelayMs > 0;

        for (var attempt = 0; attempt <= maxRetries; attempt++)
        {
            try
            {
                if (useDelays)
                {
                    await WaitForRateLimitSlotAsync(minDelayMs, maxDelayMs, cancellationToken);
                }

                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    return await response.Content.ReadAsStringAsync(cancellationToken);
                }

                var shouldRetry = IsRetryableStatusCode(response.StatusCode) && attempt < maxRetries;
                if (shouldRetry)
                {
                    _logger.LogWarning(
                        "Transient status {StatusCode} fetching {ProviderName} {Kind} {Url} (attempt {Attempt}/{MaxAttempts}). Retrying...",
                        response.StatusCode,
                        ProviderName,
                        isMenuRequest ? "menu" : "page",
                        url,
                        attempt + 1,
                        maxRetries + 1);

                    if (useDelays)
                    {
                        await DelayForRetryAsync(attempt, cancellationToken);
                    }

                    continue;
                }

                _logger.LogError(
                    "Failed to fetch {ProviderName} {Kind} {Url}. Status code: {StatusCode}",
                    ProviderName,
                    isMenuRequest ? "menu" : "page",
                    url,
                    response.StatusCode);
                return null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (attempt < maxRetries && IsRetryableException(exception))
            {
                _logger.LogWarning(
                    exception,
                    "Transient error fetching {ProviderName} {Kind} {Url} (attempt {Attempt}/{MaxAttempts}). Retrying...",
                    ProviderName,
                    isMenuRequest ? "menu" : "page",
                    url,
                    attempt + 1,
                    maxRetries + 1);

                if (useDelays)
                {
                    await DelayForRetryAsync(attempt, cancellationToken);
                }
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    exception,
                    "Failed to fetch {ProviderName} {Kind} {Url}",
                    ProviderName,
                    isMenuRequest ? "menu" : "page",
                    url);
                if (isMenuRequest)
                {
                    throw;
                }

                return null;
            }
        }

        return null;
    }

    private async Task WaitForRateLimitSlotAsync(int minDelayMs, int maxDelayMs, CancellationToken cancellationToken)
    {
        TimeSpan waitDuration;
        var jitterMs = minDelayMs == maxDelayMs
            ? minDelayMs
            : Random.Shared.Next(minDelayMs, maxDelayMs + 1);

        await _rateLimitGate.WaitAsync(cancellationToken);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var scheduled = _nextRequestAllowedAt > now ? _nextRequestAllowedAt : now;
            waitDuration = scheduled - now;
            _nextRequestAllowedAt = scheduled.AddMilliseconds(jitterMs);
        }
        finally
        {
            _rateLimitGate.Release();
        }

        if (waitDuration > TimeSpan.Zero)
        {
            await Task.Delay(waitDuration, cancellationToken);
        }
    }

    private static Task DelayForRetryAsync(int attempt, CancellationToken cancellationToken)
    {
        var baseMs = 250 * (1 << Math.Min(attempt, 4));
        var jitterMs = Random.Shared.Next(0, 150);
        return Task.Delay(Math.Min(baseMs + jitterMs, 5000), cancellationToken);
    }

    private static bool IsRetryableStatusCode(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.RequestTimeout
        || statusCode == HttpStatusCode.TooManyRequests
        || (int)statusCode >= 500;

    private static bool IsRetryableException(Exception exception) =>
        exception is HttpRequestException or TaskCanceledException or TimeoutException;
}
