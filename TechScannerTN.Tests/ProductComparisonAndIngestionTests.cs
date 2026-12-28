using System;
using System.Linq;
using System.Threading.Tasks;
using Hi_Trade.DAL;
using Hi_Trade.Models;
using Hi_Trade.Models.DTOs;
using Hi_Trade.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hi_Trade.Tests;

public class ProductComparisonAndIngestionTests
{
    private class TestDbContextFactory : IDbContextFactory<TechScannerContext>
    {
        private readonly DbContextOptions<TechScannerContext> _options;

        public TestDbContextFactory(DbContextOptions<TechScannerContext> options)
        {
            _options = options;
        }

        public TechScannerContext CreateDbContext()
        {
            return new TechScannerContext(_options);
        }
    }

    private static (IDbContextFactory<TechScannerContext> factory, DbContextOptions<TechScannerContext> options) CreateInMemoryFactory(string dbName)
    {
        var options = new DbContextOptionsBuilder<TechScannerContext>()
            .UseInMemoryDatabase(databaseName: dbName)
            .Options;

        var factory = new TestDbContextFactory(options);

        // Seed initial retailers
        using var context = factory.CreateDbContext();
        if (!context.Retailers.Any())
        {
            context.Retailers.AddRange(
                new Retailer { Id = 1, Code = "MYTEK", Name = "MyTek", BaseUrl = "https://www.mytek.tn/" },
                new Retailer { Id = 2, Code = "TUNISIANET", Name = "TunisiaNet", BaseUrl = "https://www.tunisianet.com.tn/" },
                new Retailer { Id = 3, Code = "SPACENET", Name = "SpaceNet", BaseUrl = "https://spacenet.tn/" }
            );
            context.SaveChanges();
        }

        return (factory, options);
    }

    [Fact]
    public async Task MultiSiteIngestion_SameProduct_MatchesCanonicalAndIdentifiesCheapestStore()
    {
        // Arrange
        var (factory, options) = CreateInMemoryFactory(nameof(MultiSiteIngestion_SameProduct_MatchesCanonicalAndIdentifiesCheapestStore));
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance);

        // Act - Ingest the same laptop from 3 different stores with slight formatting differences in reference
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "82RK009CFE",
            Title = "PC Portable Lenovo IdeaPad 3 15IAU7 - Gris",
            ProductUrl = "https://www.mytek.tn/pc-lenovo-82rk009cfe.html",
            RegularPrice = 1489m,
            FinalPrice = 1450m,
            IsInStock = true,
            Manufacturer = "Lenovo"
        });

        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "TUNISIANET",
            RetailerSku = "[82RK009CFE]", // TunisiaNet wraps in brackets
            Title = "PC Portable Lenovo IdeaPad 3 15IAU7 / i5 12è Gén / 8 Go",
            ProductUrl = "https://www.tunisianet.com.tn/pc-portable/lenovo-82rk009cfe.html",
            RegularPrice = 1499m,
            FinalPrice = 1429m, // Cheapest!
            IsInStock = true,
            Manufacturer = "Lenovo"
        });

        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "SPACENET",
            RetailerSku = " 82RK009CFE ", // Extra whitespace
            Title = "Pc Portable Lenovo Ideapad 3 15IAU7 I5 12è Gén 8Go",
            ProductUrl = "https://spacenet.tn/pc-portable/lenovo-ideapad-3-82rk009cfe.html",
            RegularPrice = 1499m,
            FinalPrice = 1499m,
            IsInStock = true,
            Manufacturer = "Lenovo"
        });

        // Assert
        await using var context = factory.CreateDbContext();
        var products = await context.Products
            .Include(p => p.Listings)
            .Include(p => p.CheapestRetailer)
            .ToListAsync();

        Assert.Single(products); // Perfectly matched into 1 single canonical product!
        var canonical = products.First();

        Assert.Equal("82RK009CFE", canonical.NormalizedSku);
        Assert.Equal(3, canonical.OffersCount);
        Assert.Equal(3, canonical.Listings.Count);

        // Verification of cheapest price tracking
        Assert.Equal(1429m, canonical.MinPrice);
        Assert.Equal(1499m, canonical.MaxPrice);
        Assert.NotNull(canonical.CheapestRetailer);
        Assert.Equal("TUNISIANET", canonical.CheapestRetailer!.Code);
        Assert.Equal(1429m, canonical.HistoricalLowPrice);
    }

    [Fact]
    public async Task Ingestion_IdempotentScrape_DoesNotDuplicateListingsOrPriceHistory()
    {
        // Arrange
        var (factory, options) = CreateInMemoryFactory(nameof(Ingestion_IdempotentScrape_DoesNotDuplicateListingsOrPriceHistory));
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance);

        var item = new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "20UD000RFE",
            Title = "ThinkPad E14 Gen 2",
            ProductUrl = "https://www.mytek.tn/thinkpad-e14.html",
            RegularPrice = 2100m,
            FinalPrice = 1999m,
            IsInStock = true,
            Manufacturer = "Lenovo"
        };

        // Act - First scrape
        await ingestionService.IngestProductAsync(item);

        // Second scrape (identical prices)
        await ingestionService.IngestProductAsync(item);

        // Assert
        await using var context = factory.CreateDbContext();
        var listings = await context.ProductListings.ToListAsync();
        var histories = await context.PriceHistories.ToListAsync();

        Assert.Single(listings); // No duplicate listing
        Assert.Single(histories); // No duplicate price history record
    }

    [Fact]
    public async Task Ingestion_PriceChange_RecordsPriceHistoryAndUpdatesAggregates()
    {
        // Arrange
        var (factory, options) = CreateInMemoryFactory(nameof(Ingestion_PriceChange_RecordsPriceHistoryAndUpdatesAggregates));
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance);

        // 1. Initial ingestion at 1450 DT
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "TEST-SKU-1",
            Title = "Test Laptop",
            ProductUrl = "https://www.mytek.tn/test-laptop.html",
            RegularPrice = 1500m,
            FinalPrice = 1450m,
            IsInStock = true
        });

        // 2. Price drop at MyTek to 1380 DT
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "TEST-SKU-1",
            Title = "Test Laptop",
            ProductUrl = "https://www.mytek.tn/test-laptop.html",
            RegularPrice = 1500m,
            FinalPrice = 1380m,
            IsInStock = true
        });

        // Assert
        await using var context = factory.CreateDbContext();
        var histories = await context.PriceHistories.OrderBy(h => h.RecordedAt).ToListAsync();
        var product = await context.Products.FirstAsync();

        Assert.Equal(2, histories.Count); // Price change recorded!
        Assert.Equal(1450m, histories[0].FinalPrice);
        Assert.Equal(1380m, histories[1].FinalPrice);

        Assert.Equal(1380m, product.MinPrice);
        Assert.Equal(1380m, product.HistoricalLowPrice);
    }

    [Fact]
    public async Task ProductCatalogService_ReturnsComparisonWithCorrectDifferences()
    {
        // Arrange
        var (factory, options) = CreateInMemoryFactory(nameof(ProductCatalogService_ReturnsComparisonWithCorrectDifferences));
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance);

        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "DIFF-TEST-SKU",
            Title = "Dell Inspiron 15",
            ProductUrl = "https://www.mytek.tn/dell-inspiron.html",
            RegularPrice = 1600m,
            FinalPrice = 1500m,
            IsInStock = true,
            Manufacturer = "Dell"
        });

        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "TUNISIANET",
            RetailerSku = "DIFF-TEST-SKU",
            Title = "Dell Inspiron 15",
            ProductUrl = "https://www.tunisianet.com.tn/dell-inspiron.html",
            RegularPrice = 1550m,
            FinalPrice = 1400m, // Cheapest (100 DT cheaper than MyTek)
            IsInStock = true,
            Manufacturer = "Dell"
        });

        await using var context = factory.CreateDbContext();
        var catalogService = new ProductCatalogService(context);
        var product = await context.Products.FirstAsync();

        // Act
        var details = await catalogService.GetProductDetailsAsync(product.Id);

        // Assert
        Assert.NotNull(details);
        Assert.Equal(1400m, details!.CheapestPrice);
        Assert.Equal(1500m, details.HighestPrice);
        Assert.Equal(100m, details.MaxSavingsAmount);
        Assert.Equal(6.67m, details.MaxSavingsPercentage);

        var cheapestOffer = details.Offers.First(o => o.IsCheapest);
        Assert.Equal("TUNISIANET", cheapestOffer.RetailerCode);
        Assert.Equal(0m, cheapestOffer.DifferenceVsCheapest);
        Assert.Equal(0m, cheapestOffer.DifferencePercentage);

        var expensiveOffer = details.Offers.First(o => !o.IsCheapest);
        Assert.Equal("MYTEK", expensiveOffer.RetailerCode);
        Assert.Equal(100m, expensiveOffer.DifferenceVsCheapest);
        Assert.Equal(7.14m, expensiveOffer.DifferencePercentage); // (1500 - 1400) / 1400 * 100
    }

    [Fact]
    public async Task ProductCatalogService_MarketOverview_CalculatesRetailerCompetitiveness()
    {
        // Arrange
        var (factory, options) = CreateInMemoryFactory(nameof(ProductCatalogService_MarketOverview_CalculatesRetailerCompetitiveness));
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance);

        // TunisiaNet cheapest for SKU-1
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "TUNISIANET",
            RetailerSku = "OVERVIEW-SKU-1",
            Title = "Product 1",
            ProductUrl = "https://tunisianet.tn/1",
            FinalPrice = 100m,
            IsInStock = true
        });
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "OVERVIEW-SKU-1",
            Title = "Product 1",
            ProductUrl = "https://mytek.tn/1",
            FinalPrice = 120m,
            IsInStock = true
        });

        // MyTek cheapest for SKU-2
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "OVERVIEW-SKU-2",
            Title = "Product 2",
            ProductUrl = "https://mytek.tn/2",
            FinalPrice = 200m,
            IsInStock = true
        });
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "TUNISIANET",
            RetailerSku = "OVERVIEW-SKU-2",
            Title = "Product 2",
            ProductUrl = "https://tunisianet.tn/2",
            FinalPrice = 250m,
            IsInStock = true
        });

        await using var context = factory.CreateDbContext();
        var catalogService = new ProductCatalogService(context);

        // Act
        var overview = await catalogService.GetMarketOverviewAsync();

        // Assert
        Assert.Equal(2, overview.TotalCanonicalProducts);
        Assert.Equal(4, overview.TotalListingsTracked);

        var mytekStats = overview.RetailerStats.First(s => s.RetailerCode == "MYTEK");
        var tunisianetStats = overview.RetailerStats.First(s => s.RetailerCode == "TUNISIANET");

        Assert.Equal(1, mytekStats.CheapestOffersCount);
        Assert.Equal(50m, mytekStats.CheapestMarketSharePercentage);

        Assert.Equal(1, tunisianetStats.CheapestOffersCount);
        Assert.Equal(50m, tunisianetStats.CheapestMarketSharePercentage);
    }

    [Fact]
    public async Task GetPriceHistoryAsync_FiltersByDaysWindow()
    {
        // Arrange
        var (factory, options) = CreateInMemoryFactory(nameof(GetPriceHistoryAsync_FiltersByDaysWindow));
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance);

        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "HISTORY-SKU-1",
            Title = "History Test Product",
            ProductUrl = "https://mytek.tn/history-1",
            RegularPrice = 500m,
            FinalPrice = 500m,
            IsInStock = true
        });

        await using var context = factory.CreateDbContext();
        var product = await context.Products.FirstAsync();
        var recentEntry = await context.PriceHistories.FirstAsync(ph => ph.ProductId == product.Id);
        recentEntry.RecordedAt = DateTime.UtcNow.AddDays(-1);

        var oldEntry = new PriceHistory
        {
            ProductId = product.Id,
            RetailerId = recentEntry.RetailerId,
            RegularPrice = 550m,
            FinalPrice = 550m,
            IsInStock = true,
            RecordedAt = DateTime.UtcNow.AddDays(-45)
        };
        context.PriceHistories.Add(oldEntry);
        await context.SaveChangesAsync();

        var catalogService = new ProductCatalogService(context);

        // Act
        var history7 = await catalogService.GetPriceHistoryAsync(product.Id, days: 7);
        var history60 = await catalogService.GetPriceHistoryAsync(product.Id, days: 60);

        // Assert
        Assert.Single(history7);
        Assert.Equal(500m, history7[0].FinalPrice);

        Assert.Equal(2, history60.Count);
        Assert.Contains(history60, h => h.FinalPrice == 550m);
        Assert.Contains(history60, h => h.FinalPrice == 500m);
    }

    [Fact]
    public async Task IngestionAndCatalog_ResolvesCategoryAndFiltersByBrandCategoryAndPriceRange()
    {
        // Arrange
        var (factory, _) = CreateInMemoryFactory(nameof(IngestionAndCatalog_ResolvesCategoryAndFiltersByBrandCategoryAndPriceRange));
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance);

        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "LAPTOP-LEN-1",
            Title = "Lenovo IdeaPad 3",
            ProductUrl = "https://mytek.tn/lenovo-1",
            FinalPrice = 1500m,
            IsInStock = true,
            Manufacturer = "Lenovo",
            RawCategory = "Laptops"
        });

        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "TUNISIANET",
            RetailerSku = "GPU-MSI-1",
            Title = "MSI RTX 4060",
            ProductUrl = "https://tunisianet.com.tn/msi-1",
            FinalPrice = 1300m,
            IsInStock = true,
            Manufacturer = "MSI",
            RawCategory = "Graphics Cards"
        });

        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "SPACENET",
            RetailerSku = "LAPTOP-ASUS-1",
            Title = "ASUS ROG G16",
            ProductUrl = "https://spacenet.tn/asus-1",
            FinalPrice = 4200m,
            IsInStock = true,
            Manufacturer = "ASUS",
            RawCategory = "Laptops"
        });

        await using var context = factory.CreateDbContext();
        var catalogService = new ProductCatalogService(context);

        // Act
        var filterOptions = await catalogService.GetFilterOptionsAsync();
        var lenovoBrand = filterOptions.Brands.First(b => b.Name == "Lenovo");
        var laptopsCategory = filterOptions.Categories.First(c => c.Name == "Ordinateurs portables");

        var byBrand = await catalogService.GetProductsAsync(new ProductFilterRequest { BrandId = lenovoBrand.Id });
        var byCategoryId = await catalogService.GetProductsAsync(new ProductFilterRequest { CategoryId = laptopsCategory.Id });
        var byPriceRange = await catalogService.GetProductsAsync(new ProductFilterRequest { MinPrice = 1200m, MaxPrice = 1600m });
        var byCombined = await catalogService.GetProductsAsync(new ProductFilterRequest
        {
            Category = "Laptops",
            MinPrice = 1000m,
            MaxPrice = 2000m
        });

        // Assert
        Assert.Equal(3, filterOptions.Brands.Count);
        Assert.Equal(2, filterOptions.Categories.Count);
        Assert.Equal(2, laptopsCategory.ProductCount);
        Assert.Equal(1300m, filterOptions.MinPrice);
        Assert.Equal(4200m, filterOptions.MaxPrice);

        Assert.Single(byBrand.Items);
        Assert.Equal("Lenovo IdeaPad 3", byBrand.Items[0].Title);

        Assert.Equal(2, byCategoryId.TotalCount);
        Assert.Equal(2, byPriceRange.TotalCount);

        Assert.Single(byCombined.Items);
        Assert.Equal("Lenovo IdeaPad 3", byCombined.Items[0].Title);
    }

    [Fact]
    public async Task GetFilterOptionsAsync_FallsBackToRawCategoryWhenUnifiedCategoriesUnlinked()
    {
        // Arrange
        var (factory, _) = CreateInMemoryFactory(nameof(GetFilterOptionsAsync_FallsBackToRawCategoryWhenUnifiedCategoriesUnlinked));
        await using var context = factory.CreateDbContext();

        var product = new Product
        {
            Title = "Legacy Unlinked Monitor",
            NormalizedSku = "MON-LEG-1",
            MinPrice = 750m,
            MaxPrice = 750m,
            HistoricalLowPrice = 750m,
            HistoricalHighPrice = 750m,
            OffersCount = 1,
            CategoryId = null
        };
        context.Products.Add(product);
        await context.SaveChangesAsync();

        context.ProductListings.Add(new ProductListing
        {
            ProductId = product.Id,
            RetailerId = 1,
            RetailerSku = "MON-LEG-1",
            Title = product.Title,
            ProductUrl = "https://mytek.tn/mon-leg-1",
            RegularPrice = 750m,
            FinalPrice = 750m,
            IsInStock = true,
            IsActive = true,
            RawCategory = "Monitors"
        });
        await context.SaveChangesAsync();

        var catalogService = new ProductCatalogService(context);

        // Act
        var options = await catalogService.GetFilterOptionsAsync();
        var byRawCategory = await catalogService.GetProductsAsync(new ProductFilterRequest { Category = "Monitors" });

        // Assert
        var monitorCategory = Assert.Single(options.Categories);
        Assert.Null(monitorCategory.Id);
        Assert.Equal("Monitors", monitorCategory.Name);
        Assert.Equal(1, monitorCategory.ProductCount);

        Assert.Single(byRawCategory.Items);
        Assert.Equal("Legacy Unlinked Monitor", byRawCategory.Items[0].Title);
    }

    [Fact]
    public async Task ProductQueries_ExcludeZeroPriceAndOutOfStockProductsAndOffers()
    {
        // Arrange
        var (factory, _) = CreateInMemoryFactory(nameof(ProductQueries_ExcludeZeroPriceAndOutOfStockProductsAndOffers));
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance);

        // 1. Valid in-stock product (MyTek in stock at 1500, TunisiaNet out of stock at 1400, SpaceNet 0 price)
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "VALID-SKU-1",
            Title = "Valid Laptop",
            ProductUrl = "https://mytek.tn/valid-1",
            RegularPrice = 1600m,
            FinalPrice = 1500m,
            IsInStock = true,
            Manufacturer = "Lenovo",
            RawCategory = "Laptops"
        });
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "TUNISIANET",
            RetailerSku = "VALID-SKU-1",
            Title = "Valid Laptop",
            ProductUrl = "https://tunisianet.com.tn/valid-1",
            RegularPrice = 1500m,
            FinalPrice = 1400m,
            IsInStock = false,
            Manufacturer = "Lenovo",
            RawCategory = "Laptops"
        });
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "SPACENET",
            RetailerSku = "VALID-SKU-1",
            Title = "Valid Laptop",
            ProductUrl = "https://spacenet.tn/valid-1",
            RegularPrice = 0m,
            FinalPrice = 0m,
            IsInStock = true,
            Manufacturer = "Lenovo",
            RawCategory = "Laptops"
        });

        // 2. Zero-price product (in stock, price 0)
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "ZERO-SKU-1",
            Title = "Zero Price Mouse",
            ProductUrl = "https://mytek.tn/zero-1",
            RegularPrice = 0m,
            FinalPrice = 0m,
            IsInStock = true,
            Manufacturer = "ZeroBrand",
            RawCategory = "ZeroCategory"
        });

        // 3. Out-of-stock product (priced > 0, out of stock)
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "TUNISIANET",
            RetailerSku = "OOS-SKU-1",
            Title = "Out Of Stock Monitor",
            ProductUrl = "https://tunisianet.com.tn/oos-1",
            RegularPrice = 900m,
            FinalPrice = 850m,
            IsInStock = false,
            Manufacturer = "OosBrand",
            RawCategory = "OosCategory"
        });

        // 4. Mixed trap product: 1 out-of-stock priced listing + 1 in-stock 0-price listing
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "TRAP-SKU-1",
            Title = "Trap Keyboard",
            ProductUrl = "https://mytek.tn/trap-1",
            RegularPrice = 300m,
            FinalPrice = 250m,
            IsInStock = false,
            Manufacturer = "TrapBrand",
            RawCategory = "TrapCategory"
        });
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "SPACENET",
            RetailerSku = "TRAP-SKU-1",
            Title = "Trap Keyboard",
            ProductUrl = "https://spacenet.tn/trap-1",
            RegularPrice = 0m,
            FinalPrice = 0m,
            IsInStock = true,
            Manufacturer = "TrapBrand",
            RawCategory = "TrapCategory"
        });

        await using var context = factory.CreateDbContext();
        var zeroProduct = await context.Products.FirstAsync(p => p.NormalizedSku == "ZEROSKU1");
        var oosProduct = await context.Products.FirstAsync(p => p.NormalizedSku == "OOSSKU1");
        var trapProduct = await context.Products.FirstAsync(p => p.NormalizedSku == "TRAPSKU1");
        var validProduct = await context.Products.FirstAsync(p => p.NormalizedSku == "VALIDSKU1");

        var catalogService = new ProductCatalogService(context);

        // Act
        var allProducts = await catalogService.GetProductsAsync(new ProductFilterRequest());
        var onlyInStockFalse = await catalogService.GetProductsAsync(new ProductFilterRequest { OnlyInStock = false });
        var byMytek = await catalogService.GetProductsAsync(new ProductFilterRequest { RetailerId = 1 });
        var byTunisianet = await catalogService.GetProductsAsync(new ProductFilterRequest { RetailerId = 2 });
        var bySpacenet = await catalogService.GetProductsAsync(new ProductFilterRequest { RetailerId = 3 });
        var priceDrops = await catalogService.GetPriceDropsAsync();
        var filterOptions = await catalogService.GetFilterOptionsAsync();
        var overview = await catalogService.GetMarketOverviewAsync();

        var validDetails = await catalogService.GetProductDetailsAsync(validProduct.Id);
        var zeroDetails = await catalogService.GetProductDetailsAsync(zeroProduct.Id);
        var oosDetails = await catalogService.GetProductDetailsAsync(oosProduct.Id);
        var trapDetails = await catalogService.GetProductDetailsAsync(trapProduct.Id);
        var zeroHistory = await catalogService.GetPriceHistoryAsync(zeroProduct.Id);
        var oosHistory = await catalogService.GetPriceHistoryAsync(oosProduct.Id);
        var validHistory = await catalogService.GetPriceHistoryAsync(validProduct.Id);

        // Assert - Catalog list
        var listed = Assert.Single(allProducts.Items);
        Assert.Equal("VALIDSKU1", listed.NormalizedSku);
        Assert.Equal(1, listed.OffersCount);
        var listedOffer = Assert.Single(listed.Offers);
        Assert.Equal("MYTEK", listedOffer.RetailerCode);
        Assert.Equal(1500m, listedOffer.FinalPrice);
        Assert.True(listedOffer.IsInStock);

        Assert.Single(onlyInStockFalse.Items);
        Assert.Single(byMytek.Items);
        Assert.Empty(byTunisianet.Items);
        Assert.Empty(bySpacenet.Items);

        // Assert - Price drops
        var drop = Assert.Single(priceDrops);
        Assert.Equal("VALIDSKU1", drop.NormalizedSku);
        Assert.Single(drop.Offers);

        // Assert - Filter options
        var brand = Assert.Single(filterOptions.Brands);
        Assert.Equal("Lenovo", brand.Name);
        Assert.Equal(1, brand.ProductCount);

        var category = Assert.Single(filterOptions.Categories);
        Assert.Equal("Ordinateurs portables", category.Name);
        Assert.Equal(1, category.ProductCount);

        Assert.Equal(1500m, filterOptions.MinPrice);
        Assert.Equal(1500m, filterOptions.MaxPrice);

        // Assert - Product details
        Assert.NotNull(validDetails);
        Assert.Equal(1, validDetails!.OffersCount);
        Assert.Single(validDetails.Offers);
        Assert.Null(zeroDetails);
        Assert.Null(oosDetails);
        Assert.Null(trapDetails);

        // Assert - Price history
        Assert.Empty(zeroHistory);
        Assert.Empty(oosHistory);
        Assert.Equal(2, validHistory.Count); // MyTek (1500) + TunisiaNet (1400); SpaceNet (0) excluded

        // Assert - Market overview
        Assert.Equal(1, overview.TotalCanonicalProducts);
        Assert.Equal(1, overview.TotalListingsTracked);
        Assert.Equal(1, overview.ProductsAtAllTimeLow);
    }

    [Fact]
    public async Task Ingestion_PriceUpdatedToZero_ResetsProductPriceAndExcludesFromQueries()
    {
        // Arrange
        var (factory, _) = CreateInMemoryFactory(nameof(Ingestion_PriceUpdatedToZero_ResetsProductPriceAndExcludesFromQueries));
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance);

        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "DROP-TO-ZERO",
            Title = "GPU Card",
            ProductUrl = "https://mytek.tn/gpu-zero",
            RegularPrice = 1200m,
            FinalPrice = 1200m,
            IsInStock = true
        });

        // Act - Price becomes 0 on subsequent scrape
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "DROP-TO-ZERO",
            Title = "GPU Card",
            ProductUrl = "https://mytek.tn/gpu-zero",
            RegularPrice = 0m,
            FinalPrice = 0m,
            IsInStock = true
        });

        await using var context = factory.CreateDbContext();
        var product = await context.Products.FirstAsync();
        var catalogService = new ProductCatalogService(context);
        var results = await catalogService.GetProductsAsync(new ProductFilterRequest());
        var details = await catalogService.GetProductDetailsAsync(product.Id);

        // Assert
        Assert.Equal(0m, product.MinPrice);
        Assert.Equal(0m, product.MaxPrice);
        Assert.Null(product.CheapestRetailerId);
        Assert.Empty(results.Items);
        Assert.Null(details);
    }

    [Fact]
    public async Task Ingestion_ZeroRegularPriceFallback_DoesNotDuplicatePriceHistoryOnRescrape()
    {
        // Arrange
        var (factory, _) = CreateInMemoryFactory(nameof(Ingestion_ZeroRegularPriceFallback_DoesNotDuplicatePriceHistoryOnRescrape));
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance);

        var item = new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "REG-ZERO-1",
            Title = "SSD NVMe 1TB",
            ProductUrl = "https://www.mytek.tn/ssd-1tb.html",
            RegularPrice = 0m,
            FinalPrice = 500m,
            IsInStock = true
        };

        // Act - Ingest twice via IngestProductAsync and again via IngestBatchAsync
        await ingestionService.IngestProductAsync(item);
        await ingestionService.IngestProductAsync(item);
        await ingestionService.IngestBatchAsync(new[] { item });

        // Assert
        await using var context = factory.CreateDbContext();
        var listing = await context.ProductListings.SingleAsync();
        var histories = await context.PriceHistories.ToListAsync();

        Assert.Equal(500m, listing.RegularPrice);
        Assert.Equal(500m, listing.FinalPrice);
        Assert.Single(histories);
    }

    [Fact]
    public async Task Ingestion_SuspiciousNonZeroPriceDrop_PreservesPreviousPrice()
    {
        // Arrange
        var (factory, _) = CreateInMemoryFactory(nameof(Ingestion_SuspiciousNonZeroPriceDrop_PreservesPreviousPrice));
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance);

        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "GUARD-SKU-1",
            Title = "Gaming Laptop",
            ProductUrl = "https://www.mytek.tn/gaming-laptop.html",
            RegularPrice = 1500m,
            FinalPrice = 1500m,
            IsInStock = true
        });

        // Act 1 - Suspicious decimal-shift drop (1500 -> 1.5)
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "GUARD-SKU-1",
            Title = "Gaming Laptop",
            ProductUrl = "https://www.mytek.tn/gaming-laptop.html",
            RegularPrice = 1.5m,
            FinalPrice = 1.5m,
            IsInStock = true
        });

        await using (var midContext = factory.CreateDbContext())
        {
            var midListing = await midContext.ProductListings.SingleAsync();
            var midProduct = await midContext.Products.SingleAsync();
            var midHistories = await midContext.PriceHistories.ToListAsync();

            Assert.Equal(1500m, midListing.FinalPrice);
            Assert.Equal(1500m, midProduct.HistoricalLowPrice);
            Assert.Single(midHistories);
        }

        // Act 2 - Legitimate discount (1500 -> 900)
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "GUARD-SKU-1",
            Title = "Gaming Laptop",
            ProductUrl = "https://www.mytek.tn/gaming-laptop.html",
            RegularPrice = 1500m,
            FinalPrice = 900m,
            IsInStock = true
        });

        await using var context = factory.CreateDbContext();
        var listing = await context.ProductListings.SingleAsync();
        var product = await context.Products.SingleAsync();
        var histories = await context.PriceHistories.OrderBy(h => h.RecordedAt).ToListAsync();

        Assert.Equal(900m, listing.FinalPrice);
        Assert.Equal(900m, product.HistoricalLowPrice);
        Assert.Equal(2, histories.Count);
        Assert.Equal(1500m, histories[0].FinalPrice);
        Assert.Equal(900m, histories[1].FinalPrice);
    }

    [Fact]
    public async Task IngestBatchAsync_HandlesNewUpdatedUnchangedAndMultiRetailerMatching()
    {
        // Arrange
        var (factory, _) = CreateInMemoryFactory(nameof(IngestBatchAsync_HandlesNewUpdatedUnchangedAndMultiRetailerMatching));
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance);

        var initialBatch = new[]
        {
            new ScrapedProductItem
            {
                RetailerCode = "MYTEK",
                RetailerSku = "BATCH-SKU-1",
                Title = "Dell Latitude 5440",
                ProductUrl = "https://www.mytek.tn/dell-5440.html",
                RegularPrice = 3000m,
                FinalPrice = 2800m,
                IsInStock = true,
                Manufacturer = "Dell",
                RawCategory = "Laptops"
            },
            // Duplicate SKU in the same batch should be deduplicated
            new ScrapedProductItem
            {
                RetailerCode = "MYTEK",
                RetailerSku = "BATCH-SKU-1",
                Title = "Dell Latitude 5440 Duplicate",
                ProductUrl = "https://www.mytek.tn/dell-5440-dup.html",
                RegularPrice = 9999m,
                FinalPrice = 9999m,
                IsInStock = true,
                Manufacturer = "Dell",
                RawCategory = "Laptops"
            },
            new ScrapedProductItem
            {
                RetailerCode = "TUNISIANET",
                RetailerSku = "[BATCH-SKU-1]",
                Title = "Dell Latitude 5440",
                ProductUrl = "https://www.tunisianet.com.tn/dell-5440.html",
                RegularPrice = 2900m,
                FinalPrice = 2700m,
                IsInStock = true,
                Manufacturer = "Dell",
                RawCategory = "Laptops"
            },
            new ScrapedProductItem
            {
                RetailerCode = "MYTEK",
                RetailerSku = "BATCH-SKU-2",
                Title = "Logitech MX Master 3S",
                ProductUrl = "https://www.mytek.tn/mx-master-3s.html",
                RegularPrice = 350m,
                FinalPrice = 320m,
                IsInStock = true,
                Manufacturer = "Logitech",
                RawCategory = "Mice"
            }
        };

        // Act 1 - Initial batch
        var firstCount = await ingestionService.IngestBatchAsync(initialBatch);

        // Act 2 - Re-ingest batch: 1 price change on BATCH-SKU-1 (MYTEK), 1 unchanged BATCH-SKU-2
        var secondBatch = new[]
        {
            new ScrapedProductItem
            {
                RetailerCode = "MYTEK",
                RetailerSku = "BATCH-SKU-1",
                Title = "Dell Latitude 5440",
                ProductUrl = "https://www.mytek.tn/dell-5440.html",
                RegularPrice = 3000m,
                FinalPrice = 2600m, // Now cheaper than TunisiaNet (2700)!
                IsInStock = true,
                Manufacturer = "Dell",
                RawCategory = "Laptops"
            },
            new ScrapedProductItem
            {
                RetailerCode = "MYTEK",
                RetailerSku = "BATCH-SKU-2",
                Title = "Logitech MX Master 3S",
                ProductUrl = "https://www.mytek.tn/mx-master-3s.html",
                RegularPrice = 350m,
                FinalPrice = 320m,
                IsInStock = true,
                Manufacturer = "Logitech",
                RawCategory = "Mice"
            }
        };

        var secondCount = await ingestionService.IngestBatchAsync(secondBatch);

        // Assert
        await using var context = factory.CreateDbContext();
        var products = await context.Products
            .Include(p => p.Listings)
            .Include(p => p.CheapestRetailer)
            .ToListAsync();
        var histories = await context.PriceHistories.ToListAsync();

        Assert.Equal(3, firstCount);
        Assert.Equal(2, secondCount);
        Assert.Equal(2, products.Count);

        var laptop = products.Single(p => p.NormalizedSku == "BATCHSKU1");
        Assert.Equal(2, laptop.OffersCount);
        Assert.Equal(2, laptop.Listings.Count);
        Assert.Equal(2600m, laptop.MinPrice);
        Assert.Equal(2700m, laptop.MaxPrice);
        Assert.Equal("MYTEK", laptop.CheapestRetailer!.Code);
        Assert.Equal(2600m, laptop.HistoricalLowPrice);

        var mouse = products.Single(p => p.NormalizedSku == "BATCHSKU2");
        Assert.Equal(1, mouse.OffersCount);
        Assert.Equal(320m, mouse.MinPrice);

        // Histories: laptop MyTek (2800 -> 2600 = 2), laptop TunisiaNet (2700 = 1), mouse MyTek (320 = 1)
        Assert.Equal(4, histories.Count);
        Assert.Equal(1, histories.Count(h => h.ProductId == mouse.Id));
        Assert.Equal(3, histories.Count(h => h.ProductId == laptop.Id));
    }
}

