using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Hi_Trade.DAL;
using Hi_Trade.Models;
using Hi_Trade.Models.DTOs;
using Hi_Trade.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Hi_Trade.Services;

public partial class ProductIngestionService : IProductIngestionService
{
    private const decimal SuspiciousPriceDropRatio = 0.15m;
    private const decimal SuspiciousPriceDropMinBaseline = 50m;
    private const decimal StaleDeactivationMinCoverageRatio = 0.80m;

    private readonly record struct ResolvedCategory(int Id, int? ParentCategoryId);

    private readonly IDbContextFactory<TechScannerContext> _contextFactory;
    private readonly ILogger<ProductIngestionService> _logger;
    private readonly ICacheService? _cacheService;

    private readonly ConcurrentDictionary<string, int> _retailerIdCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _brandIdCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ResolvedCategory> _categoryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, int?> _categoryParentByIdCache = new();

    public ProductIngestionService(
        IDbContextFactory<TechScannerContext> contextFactory,
        ILogger<ProductIngestionService> logger,
        ICacheService? cacheService = null)
    {
        _contextFactory = contextFactory;
        _logger = logger;
        _cacheService = cacheService;
    }

    public async Task<ProductListing> IngestProductAsync(ScrapedProductItem item, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var now = DateTime.UtcNow;

        var retailerId = await GetRetailerIdAsync(context, item.RetailerCode, cancellationToken);
        var cleanSku = item.IsSyntheticSku ? string.Empty : NormalizeSku(item.RetailerSku);
        var normalizedEan = NormalizeEan(item.Ean);

        // 1. Resolve Brand and unified Category if provided (with instance-level cache)
        int? brandId = null;
        if (!string.IsNullOrWhiteSpace(item.Manufacturer))
        {
            brandId = await GetOrCreateBrandIdAsync(context, item.Manufacturer, cancellationToken);
        }

        ResolvedCategory? resolvedCategory = null;
        var categoryDef = CategoryTaxonomy.Resolve(item.RawCategory);
        if (categoryDef != null)
        {
            resolvedCategory = await GetOrCreateCategoryAsync(context, categoryDef, cancellationToken);
        }

        // 2. Lookup existing listing for this retailer & SKU
        var listing = await context.ProductListings
            .Include(l => l.Product)
            .FirstOrDefaultAsync(l => l.RetailerId == retailerId && l.RetailerSku == item.RetailerSku, cancellationToken);

        var (effectiveFinalPrice, effectiveRegularPrice) = NormalizePrices(item, listing);
        var (isNewListing, hasPriceChanged) = ApplyListingState(context, listing, item, retailerId, effectiveFinalPrice, effectiveRegularPrice, now, out listing);

        // 3. Resolve or match Canonical Product (SKU primary, EAN secondary)
        Product? canonicalProduct = listing.Product;

        if (canonicalProduct == null && listing.ProductId.HasValue)
        {
            canonicalProduct = await context.Products.FindAsync(new object[] { listing.ProductId.Value }, cancellationToken);
        }

        if (canonicalProduct == null && !string.IsNullOrWhiteSpace(cleanSku))
        {
            canonicalProduct = await context.Products
                .FirstOrDefaultAsync(p => p.NormalizedSku == cleanSku, cancellationToken);
        }

        if (canonicalProduct == null && !string.IsNullOrWhiteSpace(normalizedEan))
        {
            canonicalProduct = await context.Products
                .FirstOrDefaultAsync(p => p.Ean == normalizedEan, cancellationToken);
        }

        var createdNewCanonical = false;
        if (canonicalProduct == null)
        {
            canonicalProduct = CreateCanonicalProduct(
                item,
                cleanSku,
                normalizedEan,
                brandId,
                resolvedCategory?.Id,
                retailerId,
                effectiveFinalPrice,
                now);
            context.Products.Add(canonicalProduct);
            createdNewCanonical = true;
        }
        else
        {
            await BackfillCanonicalProductAsync(context, canonicalProduct, item, brandId, resolvedCategory, normalizedEan, now, cancellationToken);
        }

        listing.Product = canonicalProduct;

        // 4. Record Price History ONLY when price/stock changed and price is positive
        PriceHistory? history = null;
        if (hasPriceChanged && effectiveFinalPrice > 0m)
        {
            history = new PriceHistory
            {
                ProductListing = listing,
                Product = canonicalProduct,
                RetailerId = retailerId,
                RegularPrice = effectiveRegularPrice,
                FinalPrice = effectiveFinalPrice,
                IsInStock = listing.IsInStock,
                RecordedAt = now
            };

            context.PriceHistories.Add(history);
        }

        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException) when (createdNewCanonical && !string.IsNullOrWhiteSpace(cleanSku))
        {
            // Parallel scraper inserted the same canonical NormalizedSku concurrently; re-query and attach.
            var existingCanonical = await context.Products
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.NormalizedSku == cleanSku, cancellationToken);

            if (existingCanonical == null)
            {
                throw;
            }

            context.Entry(canonicalProduct).State = EntityState.Detached;
            canonicalProduct = await context.Products.FirstAsync(p => p.Id == existingCanonical.Id, cancellationToken);
            await BackfillCanonicalProductAsync(context, canonicalProduct, item, brandId, resolvedCategory, normalizedEan, now, cancellationToken);

            listing.Product = canonicalProduct;
            listing.ProductId = canonicalProduct.Id;
            if (history != null)
            {
                history.Product = canonicalProduct;
                history.ProductId = canonicalProduct.Id;
            }

            await context.SaveChangesAsync(cancellationToken);
        }

        // 5. Recalculate canonical product aggregates only when listing is new or changed
        if (isNewListing || hasPriceChanged)
        {
            await RecalculateProductAggregatesBatchAsync(context, new[] { canonicalProduct }, now, cancellationToken);

            if (_cacheService != null)
            {
                await _cacheService.InvalidateScopeAsync("catalog", cancellationToken);
            }
        }

        return listing;
    }

    public async Task<int> IngestBatchAsync(IEnumerable<ScrapedProductItem> items, CancellationToken cancellationToken = default) =>
        (await IngestBatchWithMetricsAsync(items, cancellationToken)).IngestedCount;

    public async Task<IngestionResult> IngestBatchWithMetricsAsync(IEnumerable<ScrapedProductItem> items, CancellationToken cancellationToken = default)
    {
        var deduplicated = DeduplicateBatch(items);
        if (deduplicated.Count == 0)
        {
            return IngestionResult.Empty;
        }

        var groups = deduplicated
            .GroupBy(i => i.RetailerCode.ToUpperInvariant(), StringComparer.OrdinalIgnoreCase);

        var totalResult = IngestionResult.Empty;
        var anyCatalogChange = false;

        foreach (var group in groups)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var groupItems = group.ToList();
            try
            {
                var (groupResult, groupChanged) = await IngestRetailerBatchAsync(group.Key, groupItems, cancellationToken);
                totalResult += groupResult;
                anyCatalogChange |= groupChanged;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (DbUpdateException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Batch ingestion failed for retailer {Retailer} ({Count} items). Falling back to per-item ingestion.",
                    group.Key,
                    groupItems.Count);

                foreach (var item in groupItems)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    try
                    {
                        await IngestProductAsync(item, cancellationToken);
                        totalResult += new IngestionResult(1, 0, 1, 0);
                        anyCatalogChange = true;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception itemEx)
                    {
                        _logger.LogWarning(itemEx, "Failed to ingest item {Sku} for {Retailer}", item.RetailerSku, item.RetailerCode);
                    }
                }
            }
        }

        if (_cacheService != null && anyCatalogChange)
        {
            await _cacheService.InvalidateScopeAsync("catalog", cancellationToken);
        }

        return totalResult;
    }

    private async Task<(IngestionResult Result, bool AnyCatalogChange)> IngestRetailerBatchAsync(
        string retailerCode,
        List<ScrapedProductItem> groupItems,
        CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var now = DateTime.UtcNow;

        var retailerId = await GetRetailerIdAsync(context, retailerCode, cancellationToken);

        // Batch-resolve Brands and unified Categories from cache + single IN query for misses
        var brandIdsBySlug = await ResolveBrandIdsBatchAsync(
            context,
            groupItems.Select(i => i.Manufacturer),
            cancellationToken);

        var categoryDefs = groupItems
            .Select(i => CategoryTaxonomy.Resolve(i.RawCategory))
            .Where(d => d != null)
            .Cast<CanonicalCategoryDefinition>()
            .ToList();

        var categoriesBySlug = await ResolveCategoriesBatchAsync(context, categoryDefs, cancellationToken);

        // 1. Prefetch existing ProductListings for this retailer & batch SKUs
        var batchSkus = groupItems
            .Select(i => i.RetailerSku)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var existingListingsList = await context.ProductListings
            .Include(l => l.Product)
            .Where(l => l.RetailerId == retailerId && batchSkus.Contains(l.RetailerSku))
            .ToListAsync(cancellationToken);

        var listingsBySku = new Dictionary<string, ProductListing>(StringComparer.OrdinalIgnoreCase);
        foreach (var existing in existingListingsList)
        {
            listingsBySku.TryAdd(existing.RetailerSku, existing);
        }

        // 2. Prefetch matching canonical Products by NormalizedSku and Ean for items needing matching
        var neededCleanSkus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var neededEans = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in groupItems)
        {
            if (!listingsBySku.TryGetValue(item.RetailerSku, out var existing) || existing.Product == null)
            {
                if (!item.IsSyntheticSku)
                {
                    var cleanSku = NormalizeSku(item.RetailerSku);
                    if (!string.IsNullOrWhiteSpace(cleanSku))
                    {
                        neededCleanSkus.Add(cleanSku);
                    }
                }

                var normalizedEan = NormalizeEan(item.Ean);
                if (!string.IsNullOrWhiteSpace(normalizedEan))
                {
                    neededEans.Add(normalizedEan);
                }
            }
        }

        var productsBySku = new Dictionary<string, Product>(StringComparer.OrdinalIgnoreCase);
        if (neededCleanSkus.Count > 0)
        {
            var skuList = neededCleanSkus.ToList();
            var matchedProducts = await context.Products
                .Where(p => p.NormalizedSku != null && skuList.Contains(p.NormalizedSku))
                .ToListAsync(cancellationToken);

            foreach (var product in matchedProducts)
            {
                if (!string.IsNullOrWhiteSpace(product.NormalizedSku))
                {
                    productsBySku.TryAdd(product.NormalizedSku, product);
                }
            }
        }

        var productsByEan = new Dictionary<string, Product>(StringComparer.OrdinalIgnoreCase);
        if (neededEans.Count > 0)
        {
            var eanList = neededEans.ToList();
            var matchedByEan = await context.Products
                .Where(p => p.Ean != null && eanList.Contains(p.Ean))
                .ToListAsync(cancellationToken);

            foreach (var product in matchedByEan)
            {
                if (!string.IsNullOrWhiteSpace(product.Ean))
                {
                    productsByEan.TryAdd(product.Ean, product);
                }
            }
        }

        // Preload parent info for existing products whose CategoryId might be upgraded to a more specific leaf category
        var existingCategoryIdsToCheck = listingsBySku.Values
            .Select(l => l.Product?.CategoryId)
            .Concat(productsBySku.Values.Select(p => p.CategoryId))
            .Concat(productsByEan.Values.Select(p => p.CategoryId))
            .Where(id => id.HasValue && !_categoryParentByIdCache.ContainsKey(id.Value))
            .Select(id => id!.Value)
            .Distinct()
            .ToList();

        if (existingCategoryIdsToCheck.Count > 0)
        {
            var existingCategories = await context.Categories
                .AsNoTracking()
                .Where(c => existingCategoryIdsToCheck.Contains(c.Id))
                .Select(c => new { c.Id, c.ParentCategoryId })
                .ToListAsync(cancellationToken);

            foreach (var cat in existingCategories)
            {
                _categoryParentByIdCache[cat.Id] = cat.ParentCategoryId;
            }
        }

        // 3. Apply all upserts, canonical product links, and price history entries in memory
        var anyCatalogChange = false;
        var newCount = 0;
        var updatedCount = 0;
        var priceChangedCount = 0;
        var productsNeedingAggregateRecalc = new HashSet<Product>();

        foreach (var item in groupItems)
        {
            var cleanSku = item.IsSyntheticSku ? string.Empty : NormalizeSku(item.RetailerSku);
            var normalizedEan = NormalizeEan(item.Ean);

            int? brandId = null;
            if (!string.IsNullOrWhiteSpace(item.Manufacturer))
            {
                var brandSlug = SlugHelper.GenerateSlug(item.Manufacturer.Trim(), "brand");
                if (brandIdsBySlug.TryGetValue(brandSlug, out var resolvedBrandId))
                {
                    brandId = resolvedBrandId;
                }
            }

            ResolvedCategory? resolvedCategory = null;
            var categoryDef = CategoryTaxonomy.Resolve(item.RawCategory);
            if (categoryDef != null && categoriesBySlug.TryGetValue(categoryDef.Slug, out var foundCategory))
            {
                resolvedCategory = foundCategory;
            }

            listingsBySku.TryGetValue(item.RetailerSku, out var existingListing);
            var (effectiveFinalPrice, effectiveRegularPrice) = NormalizePrices(item, existingListing);
            var (isNewListing, hasPriceChanged) = ApplyListingState(
                context,
                existingListing,
                item,
                retailerId,
                effectiveFinalPrice,
                effectiveRegularPrice,
                now,
                out var listing);

            if (isNewListing)
            {
                listingsBySku.TryAdd(listing.RetailerSku, listing);
            }

            Product? canonicalProduct = listing.Product;
            if (canonicalProduct == null && !string.IsNullOrWhiteSpace(cleanSku))
            {
                productsBySku.TryGetValue(cleanSku, out canonicalProduct);
            }

            if (canonicalProduct == null && !string.IsNullOrWhiteSpace(normalizedEan))
            {
                productsByEan.TryGetValue(normalizedEan, out canonicalProduct);
            }

            if (canonicalProduct == null)
            {
                canonicalProduct = CreateCanonicalProduct(
                    item,
                    cleanSku,
                    normalizedEan,
                    brandId,
                    resolvedCategory?.Id,
                    retailerId,
                    effectiveFinalPrice,
                    now);
                context.Products.Add(canonicalProduct);

                if (!string.IsNullOrWhiteSpace(cleanSku))
                {
                    productsBySku[cleanSku] = canonicalProduct;
                }

                if (!string.IsNullOrWhiteSpace(normalizedEan))
                {
                    productsByEan[normalizedEan] = canonicalProduct;
                }
            }
            else
            {
                BackfillCanonicalProduct(canonicalProduct, item, brandId, resolvedCategory, normalizedEan, now);
            }

            listing.Product = canonicalProduct;

            if (hasPriceChanged && effectiveFinalPrice > 0m)
            {
                context.PriceHistories.Add(new PriceHistory
                {
                    ProductListing = listing,
                    Product = canonicalProduct,
                    RetailerId = retailerId,
                    RegularPrice = effectiveRegularPrice,
                    FinalPrice = effectiveFinalPrice,
                    IsInStock = listing.IsInStock,
                    RecordedAt = now
                });
            }

            if (isNewListing)
            {
                newCount++;
            }
            else if (hasPriceChanged)
            {
                updatedCount++;
                if (effectiveFinalPrice > 0m)
                {
                    priceChangedCount++;
                }
            }

            if (isNewListing || hasPriceChanged)
            {
                anyCatalogChange = true;
                productsNeedingAggregateRecalc.Add(canonicalProduct);
            }
        }

        // 4. Single SaveChangesAsync for all new products, listings, updates, and histories
        await context.SaveChangesAsync(cancellationToken);

        // 5. Batched aggregate recalculation ONLY for new or changed products
        if (productsNeedingAggregateRecalc.Count > 0)
        {
            await RecalculateProductAggregatesBatchAsync(context, productsNeedingAggregateRecalc, now, cancellationToken);
        }

        return (new IngestionResult(groupItems.Count, newCount, updatedCount, priceChangedCount), anyCatalogChange);
    }

    public async Task StoreRetailerCategoriesAsync(
        string retailerCode,
        IEnumerable<CategoryDto> categories,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var retailerId = await GetRetailerIdAsync(context, retailerCode, cancellationToken);
        var now = DateTime.UtcNow;

        var categoryList = categories
            .Where(c => !string.IsNullOrWhiteSpace(c.Url))
            .ToList();

        // Resolve canonical unified Categories for real catalog categories (skip non-catalog links like "Promotions")
        var canonicalDefs = new List<CanonicalCategoryDefinition>();
        var resolvedDefByUrl = new Dictionary<string, CanonicalCategoryDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var category in categoryList)
        {
            if (CategoryCrawlFilter.IsNonCatalogCategory(category))
            {
                continue;
            }

            var def = CategoryTaxonomy.Resolve(category.Title, category.ParentCategory);
            if (def != null)
            {
                canonicalDefs.Add(def);
                resolvedDefByUrl[category.Url] = def;
            }
        }

        var categoriesBySlug = await ResolveCategoriesBatchAsync(context, canonicalDefs, cancellationToken);

        var existingCategories = await context.RetailerCategories
            .Where(rc => rc.RetailerId == retailerId)
            .ToDictionaryAsync(rc => rc.Url, StringComparer.OrdinalIgnoreCase, cancellationToken);

        foreach (var category in categoryList)
        {
            int? unifiedCategoryId = null;
            if (resolvedDefByUrl.TryGetValue(category.Url, out var def)
                && categoriesBySlug.TryGetValue(def.Slug, out var resolved))
            {
                unifiedCategoryId = resolved.Id;
            }

            if (existingCategories.TryGetValue(category.Url, out var existing))
            {
                existing.Title = category.Title;
                existing.ParentCategoryName = category.ParentCategory;
                existing.CategoryId = unifiedCategoryId;
                existing.LastScrapedAt = now;
                existing.UpdatedAt = now;
            }
            else
            {
                var created = new RetailerCategory
                {
                    RetailerId = retailerId,
                    Url = category.Url,
                    Title = category.Title,
                    ParentCategoryName = category.ParentCategory,
                    CategoryId = unifiedCategoryId,
                    LastScrapedAt = now,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                context.RetailerCategories.Add(created);
                existingCategories[category.Url] = created;
            }
        }

        await context.SaveChangesAsync(cancellationToken);

        if (_cacheService != null)
        {
            await _cacheService.InvalidateScopeAsync("categories", cancellationToken);
        }
    }

    public async Task<ScrapeSession> StartScrapeSessionAsync(string retailerCode, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var retailerId = await GetRetailerIdAsync(context, retailerCode, cancellationToken);

        var session = new ScrapeSession
        {
            RetailerId = retailerId,
            StartedAt = DateTime.UtcNow,
            Status = ScrapeSessionStatus.Running
        };

        context.ScrapeSessions.Add(session);
        await context.SaveChangesAsync(cancellationToken);
        return session;
    }

    public async Task CompleteScrapeSessionAsync(
        int sessionId,
        int itemsScraped,
        int itemsUpdated,
        int newItemsCount,
        int priceChangesCount,
        string? errorMessage = null,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var session = await context.ScrapeSessions.FindAsync(new object[] { sessionId }, cancellationToken);
        if (session != null)
        {
            session.FinishedAt = DateTime.UtcNow;
            session.Status = string.IsNullOrWhiteSpace(errorMessage)
                ? ScrapeSessionStatus.Completed
                : (itemsScraped > 0 ? ScrapeSessionStatus.Partial : ScrapeSessionStatus.Failed);
            session.ItemsScraped = itemsScraped;
            session.ItemsUpdated = itemsUpdated;
            session.NewItemsCount = newItemsCount;
            session.PriceChangesCount = priceChangesCount;
            session.ErrorMessage = errorMessage;

            await context.SaveChangesAsync(cancellationToken);

            if (_cacheService != null)
            {
                await _cacheService.InvalidateScopeAsync("catalog", cancellationToken);
            }
        }
    }

    public async Task<int> DeactivateStaleListingsAsync(
        string retailerCode,
        DateTime seenSinceUtc,
        int itemsScraped,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var retailerId = await GetRetailerIdAsync(context, retailerCode, cancellationToken);

        var previousActiveCount = await context.ProductListings
            .CountAsync(l => l.RetailerId == retailerId && l.IsActive, cancellationToken);

        if (previousActiveCount == 0)
        {
            return 0;
        }

        var minimumRequired = (int)Math.Ceiling(previousActiveCount * StaleDeactivationMinCoverageRatio);
        if (itemsScraped <= 0 || itemsScraped < minimumRequired)
        {
            _logger.LogWarning(
                "Skipping stale listing deactivation for {Retailer}: scraped {ScrapedCount} items, below 80% threshold ({MinRequired}/{PreviousActive}).",
                retailerCode,
                itemsScraped,
                minimumRequired,
                previousActiveCount);
            return 0;
        }

        var staleQuery = context.ProductListings
            .Where(l => l.RetailerId == retailerId && l.IsActive && l.LastScrapedAt < seenSinceUtc);

        var staleInfo = await staleQuery
            .Select(l => new { l.Id, l.ProductId })
            .ToListAsync(cancellationToken);

        if (staleInfo.Count == 0)
        {
            return 0;
        }

        if (context.Database.IsRelational())
        {
            await staleQuery.ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(l => l.IsActive, false)
                    .SetProperty(l => l.IsInStock, false),
                cancellationToken);
        }
        else
        {
            var staleEntities = await staleQuery.ToListAsync(cancellationToken);
            foreach (var listing in staleEntities)
            {
                listing.IsActive = false;
                listing.IsInStock = false;
            }

            await context.SaveChangesAsync(cancellationToken);
        }

        var affectedProductIds = staleInfo
            .Where(s => s.ProductId.HasValue)
            .Select(s => s.ProductId!.Value)
            .Distinct()
            .ToList();

        if (affectedProductIds.Count > 0)
        {
            var affectedProducts = await context.Products
                .Where(p => affectedProductIds.Contains(p.Id))
                .ToListAsync(cancellationToken);

            await RecalculateProductAggregatesBatchAsync(context, affectedProducts, DateTime.UtcNow, cancellationToken);
        }

        if (_cacheService != null)
        {
            await _cacheService.InvalidateScopeAsync("catalog", cancellationToken);
        }

        _logger.LogInformation(
            "Deactivated {StaleCount} stale listings for {Retailer} (not seen since {SeenSinceUtc:O}) and recalculated {ProductCount} canonical products.",
            staleInfo.Count,
            retailerCode,
            seenSinceUtc,
            affectedProductIds.Count);

        return staleInfo.Count;
    }

    private (decimal FinalPrice, decimal RegularPrice) NormalizePrices(
        ScrapedProductItem item,
        ProductListing? existingListing)
    {
        var finalPrice = item.FinalPrice > 0m ? item.FinalPrice : 0m;
        var regularPrice = item.RegularPrice > 0m && item.RegularPrice >= finalPrice
            ? item.RegularPrice
            : finalPrice;

        // Guard against suspicious non-zero drops (e.g. decimal shift "1500" -> "1.5" or broken template).
        // Zero-price updates are intentionally allowed through so Product aggregates reset and hide the item.
        if (existingListing != null
            && existingListing.FinalPrice >= SuspiciousPriceDropMinBaseline
            && finalPrice > 0m
            && finalPrice < existingListing.FinalPrice * SuspiciousPriceDropRatio)
        {
            _logger.LogWarning(
                "Suspicious price drop rejected for {Retailer} SKU {Sku}: {OldPrice} -> {NewPrice}. Preserving previous price.",
                item.RetailerCode,
                item.RetailerSku,
                existingListing.FinalPrice,
                finalPrice);

            var preservedRegular = existingListing.RegularPrice > 0m && existingListing.RegularPrice >= existingListing.FinalPrice
                ? existingListing.RegularPrice
                : existingListing.FinalPrice;
            return (existingListing.FinalPrice, preservedRegular);
        }

        return (finalPrice, regularPrice);
    }

    private static (bool IsNewListing, bool HasPriceChanged) ApplyListingState(
        TechScannerContext context,
        ProductListing? existingListing,
        ScrapedProductItem item,
        int retailerId,
        decimal effectiveFinalPrice,
        decimal effectiveRegularPrice,
        DateTime now,
        out ProductListing listing)
    {
        if (existingListing == null)
        {
            listing = new ProductListing
            {
                RetailerId = retailerId,
                RetailerSku = item.RetailerSku,
                RetailerProductId = item.RetailerProductId,
                Title = item.Title,
                ProductUrl = item.ProductUrl,
                ImageUrl = item.ImageUrl,
                RegularPrice = effectiveRegularPrice,
                FinalPrice = effectiveFinalPrice,
                DiscountPercentage = CalculateDiscount(effectiveRegularPrice, effectiveFinalPrice),
                IsInStock = item.IsInStock,
                StockStatusText = item.StockStatusText,
                RawManufacturer = item.Manufacturer,
                RawCategory = item.RawCategory,
                FirstScrapedAt = now,
                LastScrapedAt = now,
                LastPriceChangedAt = now,
                IsActive = true
            };

            context.ProductListings.Add(listing);
            return (true, true);
        }

        listing = existingListing;
        var hasPriceChanged = listing.FinalPrice != effectiveFinalPrice
            || listing.RegularPrice != effectiveRegularPrice
            || listing.IsInStock != item.IsInStock
            || !listing.IsActive;

        listing.Title = item.Title;
        listing.ProductUrl = item.ProductUrl;
        if (!string.IsNullOrWhiteSpace(item.ImageUrl))
        {
            listing.ImageUrl = item.ImageUrl;
        }
        listing.RetailerProductId = !string.IsNullOrWhiteSpace(item.RetailerProductId)
            ? item.RetailerProductId
            : listing.RetailerProductId;
        listing.RegularPrice = effectiveRegularPrice;
        listing.FinalPrice = effectiveFinalPrice;
        listing.DiscountPercentage = CalculateDiscount(effectiveRegularPrice, effectiveFinalPrice);
        listing.IsInStock = item.IsInStock;
        listing.StockStatusText = item.StockStatusText;
        listing.RawManufacturer = item.Manufacturer ?? listing.RawManufacturer;
        listing.RawCategory = item.RawCategory ?? listing.RawCategory;
        listing.LastScrapedAt = now;
        listing.IsActive = true;

        if (hasPriceChanged)
        {
            listing.LastPriceChangedAt = now;
        }

        return (false, hasPriceChanged);
    }

    private static Product CreateCanonicalProduct(
        ScrapedProductItem item,
        string cleanSku,
        string? normalizedEan,
        int? brandId,
        int? categoryId,
        int retailerId,
        decimal effectiveFinalPrice,
        DateTime now)
    {
        var hasValidPrice = effectiveFinalPrice > 0m;
        return new Product
        {
            Title = CleanProductTitle(item.Title),
            NormalizedSku = string.IsNullOrEmpty(cleanSku) ? null : cleanSku,
            Ean = normalizedEan,
            BrandId = brandId,
            CategoryId = categoryId,
            PrimaryImageUrl = item.ImageUrl,
            Description = item.Description,
            MinPrice = hasValidPrice ? effectiveFinalPrice : 0m,
            MaxPrice = hasValidPrice ? effectiveFinalPrice : 0m,
            CheapestRetailerId = hasValidPrice ? retailerId : null,
            HistoricalLowPrice = hasValidPrice ? effectiveFinalPrice : 0m,
            HistoricalHighPrice = hasValidPrice ? effectiveFinalPrice : 0m,
            OffersCount = 1,
            LastPriceCheckAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    private async Task BackfillCanonicalProductAsync(
        TechScannerContext context,
        Product canonicalProduct,
        ScrapedProductItem item,
        int? brandId,
        ResolvedCategory? resolvedCategory,
        string? normalizedEan,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (canonicalProduct.CategoryId.HasValue
            && resolvedCategory.HasValue
            && resolvedCategory.Value.ParentCategoryId.HasValue
            && !_categoryParentByIdCache.ContainsKey(canonicalProduct.CategoryId.Value))
        {
            var existingParentId = await context.Categories
                .AsNoTracking()
                .Where(c => c.Id == canonicalProduct.CategoryId.Value)
                .Select(c => c.ParentCategoryId)
                .FirstOrDefaultAsync(cancellationToken);

            _categoryParentByIdCache[canonicalProduct.CategoryId.Value] = existingParentId;
        }

        BackfillCanonicalProduct(canonicalProduct, item, brandId, resolvedCategory, normalizedEan, now);
    }

    private void BackfillCanonicalProduct(
        Product canonicalProduct,
        ScrapedProductItem item,
        int? brandId,
        ResolvedCategory? resolvedCategory,
        string? normalizedEan,
        DateTime now)
    {
        canonicalProduct.BrandId ??= brandId;

        if (resolvedCategory.HasValue)
        {
            if (!canonicalProduct.CategoryId.HasValue)
            {
                canonicalProduct.CategoryId = resolvedCategory.Value.Id;
            }
            else if (resolvedCategory.Value.ParentCategoryId.HasValue
                && _categoryParentByIdCache.TryGetValue(canonicalProduct.CategoryId.Value, out var currentParentId)
                && !currentParentId.HasValue)
            {
                // Prefer a more specific child/leaf category over a root/parent category.
                canonicalProduct.CategoryId = resolvedCategory.Value.Id;
            }
        }

        if (string.IsNullOrWhiteSpace(canonicalProduct.PrimaryImageUrl) && !string.IsNullOrWhiteSpace(item.ImageUrl))
        {
            canonicalProduct.PrimaryImageUrl = item.ImageUrl;
        }

        if (string.IsNullOrWhiteSpace(canonicalProduct.Description) && !string.IsNullOrWhiteSpace(item.Description))
        {
            canonicalProduct.Description = item.Description;
        }

        if (string.IsNullOrWhiteSpace(canonicalProduct.Ean) && !string.IsNullOrWhiteSpace(normalizedEan))
        {
            canonicalProduct.Ean = normalizedEan;
        }

        canonicalProduct.LastPriceCheckAt = now;
    }

    private static List<ScrapedProductItem> DeduplicateBatch(IEnumerable<ScrapedProductItem> items)
    {
        var seen = new HashSet<(string RetailerCode, string RetailerSku)>();
        var result = new List<ScrapedProductItem>();

        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.RetailerCode) || string.IsNullOrWhiteSpace(item.RetailerSku))
            {
                continue;
            }

            var key = (item.RetailerCode.ToUpperInvariant(), item.RetailerSku.ToUpperInvariant());
            if (seen.Add(key))
            {
                result.Add(item);
            }
        }

        return result;
    }

    private static async Task RecalculateProductAggregatesBatchAsync(
        TechScannerContext context,
        ICollection<Product> products,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (products.Count == 0)
        {
            return;
        }

        var productIds = products.Select(p => p.Id).ToList();
        var activeOffers = await context.ProductListings
            .AsNoTracking()
            .Where(l => l.ProductId.HasValue && productIds.Contains(l.ProductId.Value) && l.IsActive)
            .ToListAsync(cancellationToken);

        var offersByProductId = activeOffers
            .GroupBy(l => l.ProductId!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (var product in products)
        {
            offersByProductId.TryGetValue(product.Id, out var productOffers);
            ApplyProductAggregates(product, productOffers ?? new List<ProductListing>(), now);
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    private static void ApplyProductAggregates(Product product, List<ProductListing> activeOffers, DateTime now)
    {
        if (activeOffers.Count == 0)
        {
            product.OffersCount = 0;
            product.MinPrice = 0;
            product.MaxPrice = 0;
            product.CheapestRetailerId = null;
            product.LastPriceCheckAt = now;
            product.UpdatedAt = now;
            return;
        }

        product.OffersCount = activeOffers.Count;

        // In-stock offers have priority for cheapest price selection
        var inStockOffers = activeOffers.Where(o => o.IsInStock && o.FinalPrice > 0).ToList();
        var poolForCheapest = inStockOffers.Count > 0 ? inStockOffers : activeOffers.Where(o => o.FinalPrice > 0).ToList();

        if (poolForCheapest.Count > 0)
        {
            var cheapest = poolForCheapest.OrderBy(o => o.FinalPrice).First();
            product.MinPrice = cheapest.FinalPrice;
            product.CheapestRetailerId = cheapest.RetailerId;
            product.MaxPrice = poolForCheapest.Max(o => o.FinalPrice);

            // Historical lowest tracking
            if (product.HistoricalLowPrice == 0 || product.MinPrice < product.HistoricalLowPrice)
            {
                product.HistoricalLowPrice = product.MinPrice;
            }

            // Historical highest tracking
            if (product.MaxPrice > product.HistoricalHighPrice)
            {
                product.HistoricalHighPrice = product.MaxPrice;
            }
        }
        else
        {
            product.MinPrice = 0;
            product.MaxPrice = 0;
            product.CheapestRetailerId = null;
        }

        product.LastPriceCheckAt = now;
        product.UpdatedAt = now;
    }

    private async Task<int> GetRetailerIdAsync(
        TechScannerContext context,
        string retailerCode,
        CancellationToken cancellationToken)
    {
        var code = retailerCode.ToUpperInvariant();
        if (_retailerIdCache.TryGetValue(code, out var cachedId))
        {
            return cachedId;
        }

        var retailer = await context.Retailers.FirstOrDefaultAsync(r => r.Code == code, cancellationToken);
        if (retailer == null)
        {
            retailer = new Retailer
            {
                Code = code,
                Name = code,
                BaseUrl = string.Empty,
                IsActive = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.Retailers.Add(retailer);
            await context.SaveChangesAsync(cancellationToken);
        }

        _retailerIdCache[code] = retailer.Id;
        return retailer.Id;
    }

    private async Task<Dictionary<string, int>> ResolveBrandIdsBatchAsync(
        TechScannerContext context,
        IEnumerable<string?> manufacturers,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var namesBySlug = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in manufacturers)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var cleanName = raw.Trim();
            var slug = SlugHelper.GenerateSlug(cleanName, "brand");
            namesBySlug.TryAdd(slug, cleanName);
        }

        if (namesBySlug.Count == 0)
        {
            return result;
        }

        var missingSlugs = new List<string>();
        foreach (var slug in namesBySlug.Keys)
        {
            if (_brandIdCache.TryGetValue(slug, out var cachedId))
            {
                result[slug] = cachedId;
            }
            else
            {
                missingSlugs.Add(slug);
            }
        }

        if (missingSlugs.Count == 0)
        {
            return result;
        }

        var existingBrands = await context.Brands
            .AsNoTracking()
            .Where(b => missingSlugs.Contains(b.Slug))
            .ToListAsync(cancellationToken);

        foreach (var brand in existingBrands)
        {
            _brandIdCache[brand.Slug] = brand.Id;
            result[brand.Slug] = brand.Id;
        }

        var toCreate = missingSlugs
            .Where(slug => !result.ContainsKey(slug))
            .Select(slug => new Brand
            {
                Name = namesBySlug[slug],
                Slug = slug,
                CreatedAt = DateTime.UtcNow
            })
            .ToList();

        if (toCreate.Count > 0)
        {
            context.Brands.AddRange(toCreate);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                foreach (var brand in toCreate)
                {
                    _brandIdCache[brand.Slug] = brand.Id;
                    result[brand.Slug] = brand.Id;
                }
            }
            catch (DbUpdateException)
            {
                foreach (var brand in toCreate)
                {
                    context.Entry(brand).State = EntityState.Detached;
                }

                foreach (var brand in toCreate)
                {
                    result[brand.Slug] = await GetOrCreateBrandIdAsync(context, brand.Name, cancellationToken);
                }
            }
        }

        return result;
    }

    private async Task<Dictionary<string, ResolvedCategory>> ResolveCategoriesBatchAsync(
        TechScannerContext context,
        IReadOnlyCollection<CanonicalCategoryDefinition> categoryDefs,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, ResolvedCategory>(StringComparer.OrdinalIgnoreCase);
        if (categoryDefs.Count == 0)
        {
            return result;
        }

        // First ensure all parent definitions exist so child ParentCategoryId values are populated.
        var parentDefsBySlug = new Dictionary<string, CanonicalCategoryDefinition>(StringComparer.OrdinalIgnoreCase);
        var childDefsBySlug = new Dictionary<string, CanonicalCategoryDefinition>(StringComparer.OrdinalIgnoreCase);

        foreach (var def in categoryDefs)
        {
            if (def.Parent != null)
            {
                parentDefsBySlug.TryAdd(def.Parent.Slug, def.Parent);
                childDefsBySlug.TryAdd(def.Slug, def);
            }
            else
            {
                parentDefsBySlug.TryAdd(def.Slug, def);
            }
        }

        var resolvedParents = await ResolveCategoryLevelAsync(context, parentDefsBySlug.Values.ToList(), null, cancellationToken);
        foreach (var (slug, resolved) in resolvedParents)
        {
            result[slug] = resolved;
        }

        if (childDefsBySlug.Count > 0)
        {
            var resolvedChildren = await ResolveCategoryLevelAsync(context, childDefsBySlug.Values.ToList(), resolvedParents, cancellationToken);
            foreach (var (slug, resolved) in resolvedChildren)
            {
                result[slug] = resolved;
            }
        }

        return result;
    }

    private async Task<Dictionary<string, ResolvedCategory>> ResolveCategoryLevelAsync(
        TechScannerContext context,
        IReadOnlyCollection<CanonicalCategoryDefinition> definitions,
        Dictionary<string, ResolvedCategory>? parentLookup,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, ResolvedCategory>(StringComparer.OrdinalIgnoreCase);
        if (definitions.Count == 0)
        {
            return result;
        }

        var defsBySlug = new Dictionary<string, CanonicalCategoryDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var def in definitions)
        {
            defsBySlug.TryAdd(def.Slug, def);
        }

        var missingSlugs = new List<string>();
        foreach (var slug in defsBySlug.Keys)
        {
            if (_categoryCache.TryGetValue(slug, out var cached))
            {
                result[slug] = cached;
            }
            else
            {
                missingSlugs.Add(slug);
            }
        }

        if (missingSlugs.Count == 0)
        {
            return result;
        }

        var existingCategories = await context.Categories
            .Where(c => missingSlugs.Contains(c.Slug))
            .ToListAsync(cancellationToken);

        var updatedParentLinks = false;
        var now = DateTime.UtcNow;

        foreach (var category in existingCategories)
        {
            if (!category.ParentCategoryId.HasValue
                && defsBySlug.TryGetValue(category.Slug, out var def)
                && def.Parent != null
                && parentLookup != null
                && parentLookup.TryGetValue(def.Parent.Slug, out var parent))
            {
                category.ParentCategoryId = parent.Id;
                category.UpdatedAt = now;
                updatedParentLinks = true;
            }

            var resolved = new ResolvedCategory(category.Id, category.ParentCategoryId);
            _categoryCache[category.Slug] = resolved;
            _categoryParentByIdCache[category.Id] = category.ParentCategoryId;
            result[category.Slug] = resolved;
        }

        if (updatedParentLinks)
        {
            await context.SaveChangesAsync(cancellationToken);
        }

        var toCreate = new List<Category>();
        foreach (var slug in missingSlugs)
        {
            if (result.ContainsKey(slug))
            {
                continue;
            }

            var def = defsBySlug[slug];
            int? parentId = null;
            if (def.Parent != null && parentLookup != null && parentLookup.TryGetValue(def.Parent.Slug, out var parent))
            {
                parentId = parent.Id;
            }

            toCreate.Add(new Category
            {
                Name = def.Name,
                Slug = def.Slug,
                ParentCategoryId = parentId,
                CreatedAt = now,
                UpdatedAt = now
            });
        }

        if (toCreate.Count > 0)
        {
            context.Categories.AddRange(toCreate);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                foreach (var category in toCreate)
                {
                    var resolved = new ResolvedCategory(category.Id, category.ParentCategoryId);
                    _categoryCache[category.Slug] = resolved;
                    _categoryParentByIdCache[category.Id] = category.ParentCategoryId;
                    result[category.Slug] = resolved;
                }
            }
            catch (DbUpdateException)
            {
                foreach (var category in toCreate)
                {
                    context.Entry(category).State = EntityState.Detached;
                }

                foreach (var category in toCreate)
                {
                    result[category.Slug] = await GetOrCreateCategoryAsync(context, defsBySlug[category.Slug], cancellationToken);
                }
            }
        }

        return result;
    }

    private async Task<int> GetOrCreateBrandIdAsync(
        TechScannerContext context,
        string manufacturer,
        CancellationToken cancellationToken)
    {
        var cleanName = manufacturer.Trim();
        var slug = SlugHelper.GenerateSlug(cleanName, "brand");

        if (_brandIdCache.TryGetValue(slug, out var cachedId))
        {
            return cachedId;
        }

        var brand = await context.Brands.FirstOrDefaultAsync(b => b.Slug == slug, cancellationToken);
        if (brand == null)
        {
            brand = new Brand
            {
                Name = cleanName,
                Slug = slug,
                CreatedAt = DateTime.UtcNow
            };
            context.Brands.Add(brand);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                context.Entry(brand).State = EntityState.Detached;
                brand = await context.Brands.FirstOrDefaultAsync(b => b.Slug == slug, cancellationToken)
                    ?? throw new InvalidOperationException($"Failed to resolve brand '{cleanName}'.");
            }
        }

        _brandIdCache[slug] = brand.Id;
        return brand.Id;
    }

    private async Task<ResolvedCategory> GetOrCreateCategoryAsync(
        TechScannerContext context,
        CanonicalCategoryDefinition definition,
        CancellationToken cancellationToken)
    {
        if (_categoryCache.TryGetValue(definition.Slug, out var cached))
        {
            return cached;
        }

        int? parentId = null;
        if (definition.Parent != null)
        {
            var parent = await GetOrCreateCategoryAsync(context, definition.Parent, cancellationToken);
            parentId = parent.Id;
        }

        var category = await context.Categories.FirstOrDefaultAsync(c => c.Slug == definition.Slug, cancellationToken);
        if (category == null)
        {
            var now = DateTime.UtcNow;
            category = new Category
            {
                Name = definition.Name,
                Slug = definition.Slug,
                ParentCategoryId = parentId,
                CreatedAt = now,
                UpdatedAt = now
            };
            context.Categories.Add(category);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                context.Entry(category).State = EntityState.Detached;
                category = await context.Categories.FirstOrDefaultAsync(c => c.Slug == definition.Slug, cancellationToken)
                    ?? throw new InvalidOperationException($"Failed to resolve category '{definition.Name}'.");
            }
        }
        else if (!category.ParentCategoryId.HasValue && parentId.HasValue)
        {
            category.ParentCategoryId = parentId;
            category.UpdatedAt = DateTime.UtcNow;
            await context.SaveChangesAsync(cancellationToken);
        }

        var resolved = new ResolvedCategory(category.Id, category.ParentCategoryId);
        _categoryCache[definition.Slug] = resolved;
        _categoryParentByIdCache[category.Id] = category.ParentCategoryId;
        return resolved;
    }

    public static string NormalizeSku(string? rawSku)
    {
        if (string.IsNullOrWhiteSpace(rawSku))
        {
            return string.Empty;
        }

        return NonAlphanumericRegex().Replace(rawSku.Trim().ToUpperInvariant(), string.Empty);
    }

    internal static string? NormalizeEan(string? rawEan)
    {
        if (string.IsNullOrWhiteSpace(rawEan))
        {
            return null;
        }

        var digits = NonDigitRegex().Replace(rawEan.Trim(), string.Empty);
        return digits.Length is >= 8 and <= 14 ? digits : null;
    }

    private static string CleanProductTitle(string title) =>
        WhitespaceRegex().Replace(title, " ").Trim();

    private static decimal CalculateDiscount(decimal regularPrice, decimal finalPrice)
    {
        if (regularPrice > finalPrice && regularPrice > 0)
        {
            return Math.Round(((regularPrice - finalPrice) / regularPrice) * 100m, 2);
        }
        return 0;
    }

    [GeneratedRegex(@"[^A-Z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex NonAlphanumericRegex();

    [GeneratedRegex(@"\D+", RegexOptions.CultureInvariant)]
    private static partial Regex NonDigitRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
