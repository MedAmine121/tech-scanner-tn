using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Hi_Trade.Models;
using Hi_Trade.Models.DTOs;

namespace Hi_Trade.Services;

public sealed record IngestionResult(
    int IngestedCount,
    int NewCount,
    int UpdatedCount,
    int PriceChangedCount)
{
    public static readonly IngestionResult Empty = new(0, 0, 0, 0);

    public static IngestionResult operator +(IngestionResult left, IngestionResult right) =>
        new(
            left.IngestedCount + right.IngestedCount,
            left.NewCount + right.NewCount,
            left.UpdatedCount + right.UpdatedCount,
            left.PriceChangedCount + right.PriceChangedCount);
}

public interface IProductIngestionService
{
    /// <summary>
    /// Ingests a single scraped product: handles retailer lookup, SKU normalization,
    /// canonical product matching/creation, idempotent listing upsert, price change detection,
    /// price history logging, and precomputed price aggregate updates.
    /// </summary>
    Task<ProductListing> IngestProductAsync(ScrapedProductItem item, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ingests a collection of scraped items within a single database transaction/batch.
    /// </summary>
    Task<int> IngestBatchAsync(IEnumerable<ScrapedProductItem> items, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ingests a collection of scraped items and returns detailed counters for session telemetry.
    /// </summary>
    Task<IngestionResult> IngestBatchWithMetricsAsync(IEnumerable<ScrapedProductItem> items, CancellationToken cancellationToken = default)
        => IngestBatchAsync(items, cancellationToken).ContinueWith(
            task => new IngestionResult(task.Result, 0, 0, 0),
            cancellationToken,
            TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnRanToCompletion,
            TaskScheduler.Default);

    /// <summary>
    /// Persists store categories for a given retailer without duplication.
    /// </summary>
    Task StoreRetailerCategoriesAsync(string retailerCode, IEnumerable<CategoryDto> categories, CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts a scrape audit session for tracking scraper health and metrics.
    /// </summary>
    Task<ScrapeSession> StartScrapeSessionAsync(string retailerCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Completes a scrape session recording metrics and potential errors.
    /// </summary>
    Task CompleteScrapeSessionAsync(
        int sessionId,
        int itemsScraped,
        int itemsUpdated,
        int newItemsCount,
        int priceChangesCount,
        string? errorMessage = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deactivates active listings for a retailer that were not seen since <paramref name="seenSinceUtc"/>,
    /// guarded by a minimum coverage threshold so partial or broken scrapes cannot wipe the catalog.
    /// Recalculates affected canonical product aggregates and invalidates the catalog cache.
    /// </summary>
    Task<int> DeactivateStaleListingsAsync(
        string retailerCode,
        DateTime seenSinceUtc,
        int itemsScraped,
        CancellationToken cancellationToken = default);
}

