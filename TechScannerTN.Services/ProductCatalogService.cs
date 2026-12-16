using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hi_Trade.DAL;
using Hi_Trade.Models;
using Hi_Trade.Models.DTOs;
using Hi_Trade.Services.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Hi_Trade.Services;

public class ProductCatalogService : IProductCatalogService
{
    private const string CatalogCacheScope = "catalog";
    private static readonly TimeSpan ProductListTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ProductDetailsTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan PriceHistoryTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan PriceDropsTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MarketOverviewTtl = TimeSpan.FromMinutes(15);

    private readonly TechScannerContext _context;
    private readonly ICacheService? _cacheService;

    public ProductCatalogService(TechScannerContext context, ICacheService? cacheService = null)
    {
        _context = context;
        _cacheService = cacheService;
    }

    public async Task<PagedResult<ProductComparisonDto>> GetProductsAsync(
        ProductFilterRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_cacheService == null)
        {
            return await FetchProductsAsync(request, cancellationToken);
        }

        var version = await _cacheService.GetVersionTokenAsync(CatalogCacheScope, cancellationToken);
        var cacheKey = BuildProductsCacheKey(version, request);

        return await _cacheService.GetOrSetAsync(
            cacheKey,
            ct => FetchProductsAsync(request, ct),
            ProductListTtl,
            cancellationToken);
    }

    public async Task<ProductComparisonDto?> GetProductDetailsAsync(
        int productId,
        CancellationToken cancellationToken = default)
    {
        string? cacheKey = null;
        if (_cacheService != null)
        {
            var version = await _cacheService.GetVersionTokenAsync(CatalogCacheScope, cancellationToken);
            cacheKey = $"products:v={version}:details:{productId}";

            var cached = await _cacheService.GetAsync<ProductComparisonDto>(cacheKey, cancellationToken);
            if (cached != null)
            {
                return cached;
            }
        }

        var product = await ApplyAvailableProductFilter(
                _context.Products
                    .AsNoTracking()
                    .Include(p => p.Brand)
                    .Include(p => p.Category)
                    .Include(p => p.CheapestRetailer)
                    .Include(p => p.Listings)
                        .ThenInclude(l => l.Retailer))
            .FirstOrDefaultAsync(p => p.Id == productId, cancellationToken);

        if (product == null)
        {
            return null;
        }

        var dto = MapToComparisonDto(product);
        if (_cacheService != null && cacheKey != null)
        {
            await _cacheService.SetAsync(cacheKey, dto, ProductDetailsTtl, cancellationToken);
        }

        return dto;
    }

    public async Task<IReadOnlyList<PriceHistoryDto>> GetPriceHistoryAsync(
        int productId,
        int days = 30,
        CancellationToken cancellationToken = default)
    {
        var clampedDays = Math.Clamp(days, 1, 365);
        if (_cacheService == null)
        {
            return await FetchPriceHistoryAsync(productId, clampedDays, cancellationToken);
        }

        var version = await _cacheService.GetVersionTokenAsync(CatalogCacheScope, cancellationToken);
        var cacheKey = $"products:v={version}:history:{productId}:days={clampedDays}";

        return await _cacheService.GetOrSetAsync(
            cacheKey,
            ct => FetchPriceHistoryAsync(productId, clampedDays, ct),
            PriceHistoryTtl,
            cancellationToken);
    }

    public async Task<IReadOnlyList<ProductComparisonDto>> GetPriceDropsAsync(
        int limit = 20,
        CancellationToken cancellationToken = default)
    {
        var clampedLimit = Math.Clamp(limit, 1, 100);
        if (_cacheService == null)
        {
            return await FetchPriceDropsAsync(clampedLimit, cancellationToken);
        }

        var version = await _cacheService.GetVersionTokenAsync(CatalogCacheScope, cancellationToken);
        var cacheKey = $"products:v={version}:pricedrops:limit={clampedLimit}";

        return await _cacheService.GetOrSetAsync(
            cacheKey,
            ct => FetchPriceDropsAsync(clampedLimit, ct),
            PriceDropsTtl,
            cancellationToken);
    }

    public async Task<MarketOverviewDto> GetMarketOverviewAsync(CancellationToken cancellationToken = default)
    {
        if (_cacheService == null)
        {
            return await FetchMarketOverviewAsync(cancellationToken);
        }

        var version = await _cacheService.GetVersionTokenAsync(CatalogCacheScope, cancellationToken);
        var cacheKey = $"analytics:v={version}:overview";

        return await _cacheService.GetOrSetAsync(
            cacheKey,
            FetchMarketOverviewAsync,
            MarketOverviewTtl,
            cancellationToken);
    }

    public async Task<CatalogFilterOptionsDto> GetFilterOptionsAsync(CancellationToken cancellationToken = default)
    {
        if (_cacheService == null)
        {
            return await FetchFilterOptionsAsync(cancellationToken);
        }

        var version = await _cacheService.GetVersionTokenAsync(CatalogCacheScope, cancellationToken);
        var cacheKey = $"products:v={version}:filters";

        return await _cacheService.GetOrSetAsync(
            cacheKey,
            FetchFilterOptionsAsync,
            MarketOverviewTtl,
            cancellationToken);
    }

    private async Task<PagedResult<ProductComparisonDto>> FetchProductsAsync(
        ProductFilterRequest request,
        CancellationToken cancellationToken)
    {
        var query = ApplyAvailableProductFilter(
            _context.Products
                .AsNoTracking()
                .Include(p => p.Brand)
                .Include(p => p.Category)
                .Include(p => p.CheapestRetailer)
                .Include(p => p.Listings)
                    .ThenInclude(l => l.Retailer));

        // Search
        if (!string.IsNullOrWhiteSpace(request.SearchTerm))
        {
            var term = request.SearchTerm.Trim();
            query = query.Where(p => p.Title.Contains(term) || (p.NormalizedSku != null && p.NormalizedSku.Contains(term)));
        }

        // Filters
        if (request.BrandId.HasValue)
        {
            query = query.Where(p => p.BrandId == request.BrandId.Value);
        }

        if (request.CategoryId.HasValue)
        {
            query = query.Where(p => p.CategoryId == request.CategoryId.Value);
        }

        if (!string.IsNullOrWhiteSpace(request.Category))
        {
            var categoryName = request.Category.Trim();
            query = query.Where(p =>
                (p.Category != null && p.Category.Name == categoryName)
                || p.Listings.Any(l => l.IsActive && l.IsInStock && l.FinalPrice > 0 && l.RawCategory == categoryName));
        }

        if (request.RetailerId.HasValue)
        {
            query = query.Where(p => p.Listings.Any(l =>
                l.RetailerId == request.RetailerId.Value
                && l.IsActive
                && l.IsInStock
                && l.FinalPrice > 0));
        }

        if (request.MinPrice.HasValue)
        {
            query = query.Where(p => p.MinPrice >= request.MinPrice.Value);
        }

        if (request.MaxPrice.HasValue)
        {
            query = query.Where(p => p.MinPrice <= request.MaxPrice.Value);
        }

        if (request.OnlyHistoricalLows == true)
        {
            query = query.Where(p => p.MinPrice <= p.HistoricalLowPrice);
        }

        // Sorting
        query = request.SortBy?.ToLowerInvariant() switch
        {
            "expensive" => query.OrderByDescending(p => p.MinPrice),
            "savings" => query.OrderByDescending(p => p.MaxPrice - p.MinPrice),
            "newest" => query.OrderByDescending(p => p.CreatedAt),
            "name" => query.OrderBy(p => p.Title),
            _ => query.OrderBy(p => p.MinPrice) // Default to cheapest first
        };

        var totalCount = await query.CountAsync(cancellationToken);
        var page = Math.Max(1, request.Page);
        var pageSize = Math.Clamp(request.PageSize, 1, 100);

        var products = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var items = products.Select(MapToComparisonDto).ToList();

        return new PagedResult<ProductComparisonDto>
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };
    }

    private async Task<List<PriceHistoryDto>> FetchPriceHistoryAsync(
        int productId,
        int clampedDays,
        CancellationToken cancellationToken)
    {
        var cutoff = DateTime.UtcNow.AddDays(-clampedDays);

        return await _context.PriceHistories
            .AsNoTracking()
            .Where(ph =>
                ph.ProductId == productId
                && ph.RecordedAt >= cutoff
                && ph.FinalPrice > 0
                && ph.Product != null
                && ph.Product.MinPrice > 0
                && ph.Product.Listings.Any(l => l.IsActive && l.IsInStock && l.FinalPrice > 0))
            .OrderBy(ph => ph.RecordedAt)
            .Select(ph => new PriceHistoryDto
            {
                Id = ph.Id,
                RetailerId = ph.RetailerId,
                RetailerName = ph.Retailer.Name,
                RetailerCode = ph.Retailer.Code,
                RegularPrice = ph.RegularPrice,
                FinalPrice = ph.FinalPrice,
                IsInStock = ph.IsInStock,
                RecordedAt = ph.RecordedAt
            })
            .ToListAsync(cancellationToken);
    }

    private async Task<List<ProductComparisonDto>> FetchPriceDropsAsync(
        int clampedLimit,
        CancellationToken cancellationToken)
    {
        var products = await ApplyAvailableProductFilter(_context.Products.AsNoTracking())
            .Where(p => p.MinPrice <= p.HistoricalLowPrice)
            .Include(p => p.Brand)
            .Include(p => p.Category)
            .Include(p => p.CheapestRetailer)
            .Include(p => p.Listings)
                .ThenInclude(l => l.Retailer)
            .OrderByDescending(p => p.MaxPrice - p.MinPrice)
            .Take(clampedLimit)
            .ToListAsync(cancellationToken);

        return products.Select(MapToComparisonDto).ToList();
    }

    private async Task<MarketOverviewDto> FetchMarketOverviewAsync(CancellationToken cancellationToken)
    {
        var availableProducts = ApplyAvailableProductFilter(_context.Products.AsNoTracking());
        var totalCanonicalProducts = await availableProducts.CountAsync(cancellationToken);
        var totalListings = await _context.ProductListings.CountAsync(
            l => l.IsActive && l.IsInStock && l.FinalPrice > 0,
            cancellationToken);

        var past24h = DateTime.UtcNow.AddHours(-24);
        var priceChangesLast24h = await _context.PriceHistories.CountAsync(
            h => h.RecordedAt >= past24h && h.FinalPrice > 0,
            cancellationToken);

        var atAllTimeLow = await availableProducts
            .CountAsync(p => p.MinPrice <= p.HistoricalLowPrice, cancellationToken);

        var retailers = await _context.Retailers.Where(r => r.IsActive).ToListAsync(cancellationToken);
        var statsList = new List<RetailerCompetitivenessDto>();

        foreach (var retailer in retailers)
        {
            var totalOffers = await _context.ProductListings.CountAsync(
                l => l.RetailerId == retailer.Id && l.IsActive && l.FinalPrice > 0,
                cancellationToken);
            var inStockOffers = await _context.ProductListings.CountAsync(
                l => l.RetailerId == retailer.Id && l.IsActive && l.IsInStock && l.FinalPrice > 0,
                cancellationToken);
            var cheapestCount = await availableProducts.CountAsync(p => p.CheapestRetailerId == retailer.Id, cancellationToken);

            var avgDiscount = totalOffers > 0
                ? await _context.ProductListings
                    .Where(l => l.RetailerId == retailer.Id && l.IsActive && l.IsInStock && l.FinalPrice > 0 && l.DiscountPercentage > 0)
                    .AverageAsync(l => (decimal?)l.DiscountPercentage, cancellationToken) ?? 0
                : 0;

            statsList.Add(new RetailerCompetitivenessDto
            {
                RetailerId = retailer.Id,
                RetailerCode = retailer.Code,
                RetailerName = retailer.Name,
                TotalOffersCount = totalOffers,
                InStockOffersCount = inStockOffers,
                CheapestOffersCount = cheapestCount,
                CheapestMarketSharePercentage = totalCanonicalProducts > 0 ? Math.Round(((decimal)cheapestCount / totalCanonicalProducts) * 100, 1) : 0,
                OutOfStockRatePercentage = totalOffers > 0 ? Math.Round(((decimal)(totalOffers - inStockOffers) / totalOffers) * 100, 1) : 0,
                AverageDiscountPercentage = Math.Round(avgDiscount, 1)
            });
        }

        return new MarketOverviewDto
        {
            TotalCanonicalProducts = totalCanonicalProducts,
            TotalListingsTracked = totalListings,
            PriceChangesRecordedLast24h = priceChangesLast24h,
            ProductsAtAllTimeLow = atAllTimeLow,
            RetailerStats = statsList
        };
    }

    private async Task<CatalogFilterOptionsDto> FetchFilterOptionsAsync(CancellationToken cancellationToken)
    {
        var brands = await _context.Brands
            .AsNoTracking()
            .Where(b => b.Products.Any(p =>
                p.MinPrice > 0 && p.Listings.Any(l => l.IsActive && l.IsInStock && l.FinalPrice > 0)))
            .Select(b => new FilterOptionDto
            {
                Id = b.Id,
                Name = b.Name,
                Slug = b.Slug,
                ProductCount = b.Products.Count(p =>
                    p.MinPrice > 0 && p.Listings.Any(l => l.IsActive && l.IsInStock && l.FinalPrice > 0))
            })
            .OrderByDescending(b => b.ProductCount)
            .ThenBy(b => b.Name)
            .ToListAsync(cancellationToken);

        var categories = await _context.Categories
            .AsNoTracking()
            .Where(c => c.Products.Any(p =>
                p.MinPrice > 0 && p.Listings.Any(l => l.IsActive && l.IsInStock && l.FinalPrice > 0)))
            .Select(c => new FilterOptionDto
            {
                Id = c.Id,
                Name = c.Name,
                Slug = c.Slug,
                ProductCount = c.Products.Count(p =>
                    p.MinPrice > 0 && p.Listings.Any(l => l.IsActive && l.IsInStock && l.FinalPrice > 0))
            })
            .OrderByDescending(c => c.ProductCount)
            .ThenBy(c => c.Name)
            .ToListAsync(cancellationToken);

        if (categories.Count == 0)
        {
            categories = await _context.ProductListings
                .AsNoTracking()
                .Where(l =>
                    l.IsActive
                    && l.IsInStock
                    && l.FinalPrice > 0
                    && l.ProductId != null
                    && l.Product != null
                    && l.Product.MinPrice > 0
                    && !string.IsNullOrWhiteSpace(l.RawCategory))
                .GroupBy(l => l.RawCategory!)
                .Select(g => new FilterOptionDto
                {
                    Id = null,
                    Name = g.Key,
                    Slug = string.Empty,
                    ProductCount = g.Select(x => x.ProductId!.Value).Distinct().Count()
                })
                .OrderByDescending(c => c.ProductCount)
                .ThenBy(c => c.Name)
                .ToListAsync(cancellationToken);
        }

        var availableProducts = ApplyAvailableProductFilter(_context.Products.AsNoTracking());
        decimal minPrice = 0;
        decimal maxPrice = 0;
        if (await availableProducts.AnyAsync(cancellationToken))
        {
            minPrice = await availableProducts.MinAsync(p => p.MinPrice, cancellationToken);
            maxPrice = await availableProducts.MaxAsync(p => p.MinPrice, cancellationToken);
        }

        return new CatalogFilterOptionsDto
        {
            Brands = brands,
            Categories = categories,
            MinPrice = minPrice,
            MaxPrice = maxPrice
        };
    }

    private static IQueryable<Product> ApplyAvailableProductFilter(IQueryable<Product> query) =>
        query.Where(p => p.MinPrice > 0 && p.Listings.Any(l => l.IsActive && l.IsInStock && l.FinalPrice > 0));

    private static string BuildProductsCacheKey(string version, ProductFilterRequest request)
    {
        var search = Uri.EscapeDataString(request.SearchTerm?.Trim() ?? string.Empty);
        var category = Uri.EscapeDataString(request.Category?.Trim() ?? string.Empty);
        var sort = Uri.EscapeDataString(request.SortBy?.Trim().ToLowerInvariant() ?? "cheapest");
        var page = Math.Max(1, request.Page);
        var pageSize = Math.Clamp(request.PageSize, 1, 100);

        return $"products:v={version}:list:q={search}:b={request.BrandId}:c={request.CategoryId}:cat={category}:r={request.RetailerId}:min={request.MinPrice}:max={request.MaxPrice}:stock={request.OnlyInStock}:low={request.OnlyHistoricalLows}:sort={sort}:p={page}:ps={pageSize}";
    }

    private static ProductComparisonDto MapToComparisonDto(Product product)
    {
        var activeListings = product.Listings
            .Where(l => l.IsActive && l.IsInStock && l.FinalPrice > 0)
            .ToList();
        var lowestPrice = product.MinPrice;

        var offers = activeListings
            .OrderBy(l => l.FinalPrice)
            .Select(l =>
            {
                var diff = lowestPrice > 0 ? l.FinalPrice - lowestPrice : 0;
                var diffPct = lowestPrice > 0 && diff > 0 ? Math.Round((diff / lowestPrice) * 100, 2) : 0;

                return new RetailerOfferDto
                {
                    ListingId = l.Id,
                    RetailerId = l.RetailerId,
                    RetailerCode = l.Retailer?.Code ?? string.Empty,
                    RetailerName = l.Retailer?.Name ?? string.Empty,
                    RetailerLogoUrl = l.Retailer?.LogoUrl,
                    RetailerSku = l.RetailerSku,
                    Title = l.Title,
                    ProductUrl = l.ProductUrl,
                    ImageUrl = l.ImageUrl,
                    RegularPrice = l.RegularPrice,
                    FinalPrice = l.FinalPrice,
                    DiscountPercentage = l.DiscountPercentage,
                    IsInStock = l.IsInStock,
                    StockStatusText = l.StockStatusText,
                    IsCheapest = lowestPrice > 0 && l.FinalPrice == lowestPrice,
                    DifferenceVsCheapest = diff,
                    DifferencePercentage = diffPct,
                    LastScrapedAt = l.LastScrapedAt
                };
            })
            .ToList();

        return new ProductComparisonDto
        {
            Id = product.Id,
            Title = product.Title,
            NormalizedSku = product.NormalizedSku,
            Ean = product.Ean,
            BrandName = product.Brand?.Name,
            CategoryName = product.Category?.Name,
            PrimaryImageUrl = product.PrimaryImageUrl,
            Description = product.Description,
            Specifications = product.Specifications,
            CheapestPrice = product.MinPrice,
            HighestPrice = product.MaxPrice,
            CheapestRetailerName = product.CheapestRetailer?.Name,
            CheapestRetailerId = product.CheapestRetailerId,
            HistoricalLowPrice = product.HistoricalLowPrice,
            HistoricalHighPrice = product.HistoricalHighPrice,
            OffersCount = offers.Count,
            Offers = offers
        };
    }
}

