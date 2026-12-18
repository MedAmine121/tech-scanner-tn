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

    private readonly IDbContextFactory<TechScannerContext> _contextFactory;
    private readonly ILogger<ProductIngestionService> _logger;
    private readonly ICacheService? _cacheService;

    private readonly ConcurrentDictionary<string, int> _retailerIdCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _brandIdCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _categoryIdCache = new(StringComparer.OrdinalIgnoreCase);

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
        var cleanSku = NormalizeSku(item.RetailerSku);

        // 1. Resolve Brand and Category if provided (with instance-level cache)
        int? brandId = null;
        if (!string.IsNullOrWhiteSpace(item.Manufacturer))
        {
            brandId = await GetOrCreateBrandIdAsync(context, item.Manufacturer, cancellationToken);
        }

        int? categoryId = null;
        if (!string.IsNullOrWhiteSpace(item.RawCategory))
        {
            categoryId = await GetOrCreateCategoryIdAsync(context, item.RawCategory, cancellationToken);
        }

        // 2. Lookup existing listing for this retailer & SKU
        var listing = await context.ProductListings
            .Include(l => l.Product)
            .FirstOrDefaultAsync(l => l.RetailerId == retailerId && l.RetailerSku == item.RetailerSku, cancellationToken);

        var (effectiveFinalPrice, effectiveRegularPrice) = NormalizePrices(item, listing);
        var (isNewListing, hasPriceChanged) = ApplyListingState(context, listing, item, retailerId, effectiveFinalPrice, effectiveRegularPrice, now, out listing);

        // 3. Resolve or match Canonical Product
        Product? canonicalProduct = listing.Product;

        if (canonicalProduct == null && listing.ProductId.HasValue)
        {
            canonicalProduct = await context.Products.FindAsync(new object[] { listing.ProductId.Value }, cancellationToken);
        }

        if (canonicalProduct == null && !string.IsNullOrWhiteSpace(cleanSku))
        {
            // Auto-match across websites by Normalized SKU
            canonicalProduct = await context.Products
                .FirstOrDefaultAsync(p => p.NormalizedSku == cleanSku, cancellationToken);
        }

        if (canonicalProduct == null)
        {
            canonicalProduct = CreateCanonicalProduct(item, cleanSku, brandId, categoryId, retailerId, effectiveFinalPrice, now);
            context.Products.Add(canonicalProduct);
        }
        else
        {
            canonicalProduct.BrandId ??= brandId;
            canonicalProduct.CategoryId ??= categoryId;
            canonicalProduct.LastPriceCheckAt = now;
        }

        listing.Product = canonicalProduct;

        // 4. Record Price History ONLY when price/stock changed and price is positive
        if (hasPriceChanged && effectiveFinalPrice > 0m)
        {
            var history = new PriceHistory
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

        await context.SaveChangesAsync(cancellationToken);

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

    public async Task<int> IngestBatchAsync(IEnumerable<ScrapedProductItem> items, CancellationToken cancellationToken = default)
    {
        var deduplicated = DeduplicateBatch(items);
        if (deduplicated.Count == 0)
        {
            return 0;
        }

        var groups = deduplicated
            .GroupBy(i => i.RetailerCode.ToUpperInvariant(), StringComparer.OrdinalIgnoreCase);

        var totalIngested = 0;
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
                var (ingestedCount, groupChanged) = await IngestRetailerBatchAsync(group.Key, groupItems, cancellationToken);
                totalIngested += ingestedCount;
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
                        totalIngested++;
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

        return totalIngested;
    }

    private async Task<(int IngestedCount, bool AnyCatalogChange)> IngestRetailerBatchAsync(
        string retailerCode,
        List<ScrapedProductItem> groupItems,
        CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var now = DateTime.UtcNow;

        var retailerId = await GetRetailerIdAsync(context, retailerCode, cancellationToken);

        // Batch-resolve Brands and Categories from cache + single IN query for misses
        var brandIdsBySlug = await ResolveBrandIdsBatchAsync(
            context,
            groupItems.Select(i => i.Manufacturer),
            cancellationToken);

        var categoryIdsBySlug = await ResolveCategoryIdsBatchAsync(
            context,
            groupItems.Select(i => i.RawCategory),
            cancellationToken);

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

        // 2. Prefetch matching canonical Products for items needing matching
        var neededCleanSkus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in groupItems)
        {
            if (!listingsBySku.TryGetValue(item.RetailerSku, out var existing) || existing.Product == null)
            {
                var cleanSku = NormalizeSku(item.RetailerSku);
                if (!string.IsNullOrWhiteSpace(cleanSku))
                {
                    neededCleanSkus.Add(cleanSku);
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

        // 3. Apply all upserts, canonical product links, and price history entries in memory
        var anyCatalogChange = false;
        var productsNeedingAggregateRecalc = new HashSet<Product>();

        foreach (var item in groupItems)
        {
            var cleanSku = NormalizeSku(item.RetailerSku);

            int? brandId = null;
            if (!string.IsNullOrWhiteSpace(item.Manufacturer))
            {
                var brandSlug = GenerateSlug(item.Manufacturer.Trim(), "brand");
                if (brandIdsBySlug.TryGetValue(brandSlug, out var resolvedBrandId))
                {
                    brandId = resolvedBrandId;
                }
            }

            int? categoryId = null;
            if (!string.IsNullOrWhiteSpace(item.RawCategory))
            {
                var categorySlug = GenerateSlug(CleanProductTitle(item.RawCategory), "category");
                if (categoryIdsBySlug.TryGetValue(categorySlug, out var resolvedCategoryId))
                {
                    categoryId = resolvedCategoryId;
                }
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

            if (canonicalProduct == null)
            {
                canonicalProduct = CreateCanonicalProduct(item, cleanSku, brandId, categoryId, retailerId, effectiveFinalPrice, now);
                context.Products.Add(canonicalProduct);

                if (!string.IsNullOrWhiteSpace(cleanSku))
                {
                    productsBySku[cleanSku] = canonicalProduct;
                }
            }
            else
            {
                canonicalProduct.BrandId ??= brandId;
                canonicalProduct.CategoryId ??= categoryId;
                canonicalProduct.LastPriceCheckAt = now;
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

        return (groupItems.Count, anyCatalogChange);
    }

    public async Task StoreRetailerCategoriesAsync(
        string retailerCode,
        IEnumerable<CategoryDto> categories,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var retailerId = await GetRetailerIdAsync(context, retailerCode, cancellationToken);
        var now = DateTime.UtcNow;

        var existingCategories = await context.RetailerCategories
            .Where(rc => rc.RetailerId == retailerId)
            .ToDictionaryAsync(rc => rc.Url, StringComparer.OrdinalIgnoreCase, cancellationToken);

        foreach (var category in categories.Where(c => !string.IsNullOrWhiteSpace(c.Url)))
        {
            if (existingCategories.TryGetValue(category.Url, out var existing))
            {
                existing.Title = category.Title;
                existing.ParentCategoryName = category.ParentCategory;
                existing.LastScrapedAt = now;
                existing.UpdatedAt = now;
            }
            else
            {
                context.RetailerCategories.Add(new RetailerCategory
                {
                    RetailerId = retailerId,
                    Url = category.Url,
                    Title = category.Title,
                    ParentCategoryName = category.ParentCategory,
                    LastScrapedAt = now,
                    CreatedAt = now,
                    UpdatedAt = now
                });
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
            || listing.IsInStock != item.IsInStock;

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
            NormalizedSku = cleanSku,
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
            var slug = GenerateSlug(cleanName, "brand");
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

    private async Task<Dictionary<string, int>> ResolveCategoryIdsBatchAsync(
        TechScannerContext context,
        IEnumerable<string?> rawCategories,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var namesBySlug = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in rawCategories)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var cleanName = CleanProductTitle(raw);
            var slug = GenerateSlug(cleanName, "category");
            namesBySlug.TryAdd(slug, cleanName);
        }

        if (namesBySlug.Count == 0)
        {
            return result;
        }

        var missingSlugs = new List<string>();
        foreach (var slug in namesBySlug.Keys)
        {
            if (_categoryIdCache.TryGetValue(slug, out var cachedId))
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

        var existingCategories = await context.Categories
            .AsNoTracking()
            .Where(c => missingSlugs.Contains(c.Slug))
            .ToListAsync(cancellationToken);

        foreach (var category in existingCategories)
        {
            _categoryIdCache[category.Slug] = category.Id;
            result[category.Slug] = category.Id;
        }

        var now = DateTime.UtcNow;
        var toCreate = missingSlugs
            .Where(slug => !result.ContainsKey(slug))
            .Select(slug => new Category
            {
                Name = namesBySlug[slug],
                Slug = slug,
                CreatedAt = now,
                UpdatedAt = now
            })
            .ToList();

        if (toCreate.Count > 0)
        {
            context.Categories.AddRange(toCreate);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                foreach (var category in toCreate)
                {
                    _categoryIdCache[category.Slug] = category.Id;
                    result[category.Slug] = category.Id;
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
                    result[category.Slug] = await GetOrCreateCategoryIdAsync(context, category.Name, cancellationToken);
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
        var slug = GenerateSlug(cleanName, "brand");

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

    private async Task<int> GetOrCreateCategoryIdAsync(
        TechScannerContext context,
        string rawCategory,
        CancellationToken cancellationToken)
    {
        var cleanName = CleanProductTitle(rawCategory);
        var slug = GenerateSlug(cleanName, "category");

        if (_categoryIdCache.TryGetValue(slug, out var cachedId))
        {
            return cachedId;
        }

        var category = await context.Categories.FirstOrDefaultAsync(c => c.Slug == slug, cancellationToken);
        if (category == null)
        {
            var now = DateTime.UtcNow;
            category = new Category
            {
                Name = cleanName,
                Slug = slug,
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
                category = await context.Categories.FirstOrDefaultAsync(c => c.Slug == slug, cancellationToken)
                    ?? throw new InvalidOperationException($"Failed to resolve category '{cleanName}'.");
            }
        }

        _categoryIdCache[slug] = category.Id;
        return category.Id;
    }

    public static string NormalizeSku(string? rawSku)
    {
        if (string.IsNullOrWhiteSpace(rawSku)) return string.Empty;

        // Remove brackets, dashes, underscores, spaces for consistent comparison
        var cleaned = rawSku.Trim('[', ']', ' ', '\t', '\r', '\n');
        // Strip common store prefixes or suffixes
        cleaned = Regex.Replace(cleaned, @"\s+", "");
        return cleaned.ToUpperInvariant();
    }

    private static string CleanProductTitle(string title)
    {
        return Regex.Replace(title, @"\s+", " ").Trim();
    }

    private static decimal CalculateDiscount(decimal regularPrice, decimal finalPrice)
    {
        if (regularPrice > finalPrice && regularPrice > 0)
        {
            return Math.Round(((regularPrice - finalPrice) / regularPrice) * 100m, 2);
        }
        return 0;
    }

    private static string GenerateSlug(string text, string fallbackPrefix = "item")
    {
        var str = text.ToLowerInvariant();
        str = Regex.Replace(str, @"[^a-z0-9\s-]", "");
        str = Regex.Replace(str, @"\s+", "-").Trim('-');
        return string.IsNullOrWhiteSpace(str) ? $"{fallbackPrefix}-" + Guid.NewGuid().ToString("N")[..6] : str;
    }
}
