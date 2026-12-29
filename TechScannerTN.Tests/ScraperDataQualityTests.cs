using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hi_Trade.DAL;
using Hi_Trade.Models;
using Hi_Trade.Models.DTOs;
using Hi_Trade.Services;
using Hi_Trade.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Hi_Trade.Tests;

public class ScraperDataQualityTests
{
    private sealed class TestDbContextFactory : IDbContextFactory<TechScannerContext>
    {
        private readonly DbContextOptions<TechScannerContext> _options;

        public TestDbContextFactory(DbContextOptions<TechScannerContext> options) => _options = options;

        public TechScannerContext CreateDbContext() => new(_options);
    }

    private static IDbContextFactory<TechScannerContext> CreateInMemoryFactory(string dbName)
    {
        var options = new DbContextOptionsBuilder<TechScannerContext>()
            .UseInMemoryDatabase(databaseName: dbName)
            .Options;

        var factory = new TestDbContextFactory(options);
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

        return factory;
    }

    // ---------- 2.2 Deactivate Stale / Removed Listings ----------

    [Fact]
    public async Task DeactivateStaleListingsAsync_DeactivatesUnseenListingsAndRecalculatesAggregates()
    {
        var factory = CreateInMemoryFactory(nameof(DeactivateStaleListingsAsync_DeactivatesUnseenListingsAndRecalculatesAggregates));
        var mockCache = new Mock<ICacheService>();
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance, mockCache.Object);

        // Shared product at MyTek (cheaper = 1200) and TunisiaNet (1400)
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "STALE-SHARED-1",
            Title = "Shared Monitor",
            ProductUrl = "https://www.mytek.tn/shared-monitor.html",
            FinalPrice = 1200m,
            IsInStock = true
        });
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "TUNISIANET",
            RetailerSku = "STALE-SHARED-1",
            Title = "Shared Monitor",
            ProductUrl = "https://www.tunisianet.com.tn/shared-monitor.html",
            FinalPrice = 1400m,
            IsInStock = true
        });

        // 4 more MyTek listings so total active MyTek = 5
        for (var i = 1; i <= 4; i++)
        {
            await ingestionService.IngestProductAsync(new ScrapedProductItem
            {
                RetailerCode = "MYTEK",
                RetailerSku = $"ACTIVE-MYTEK-{i}",
                Title = $"Active Product {i}",
                ProductUrl = $"https://www.mytek.tn/active-{i}.html",
                FinalPrice = 300m + i,
                IsInStock = true
            });
        }

        var scrapeStart = DateTime.UtcNow;
        await using (var ctx = factory.CreateDbContext())
        {
            // Mark the shared listing as older than scrapeStart; the other 4 are fresh
            var stale = await ctx.ProductListings.SingleAsync(l => l.RetailerId == 1 && l.RetailerSku == "STALE-SHARED-1");
            stale.LastScrapedAt = scrapeStart.AddHours(-2);

            var fresh = await ctx.ProductListings
                .Where(l => l.RetailerId == 1 && l.RetailerSku != "STALE-SHARED-1")
                .ToListAsync();
            foreach (var f in fresh)
            {
                f.LastScrapedAt = scrapeStart.AddMinutes(1);
            }

            await ctx.SaveChangesAsync();
        }

        mockCache.Invocations.Clear();

        // Act: 4 out of 5 scraped = 80% exact threshold -> proceeds!
        var deactivated = await ingestionService.DeactivateStaleListingsAsync("MYTEK", scrapeStart, itemsScraped: 4);

        // Assert
        Assert.Equal(1, deactivated);
        mockCache.Verify(c => c.InvalidateScopeAsync("catalog", It.IsAny<CancellationToken>()), Times.Once);

        await using var verifyCtx = factory.CreateDbContext();
        var mytekStale = await verifyCtx.ProductListings.SingleAsync(l => l.RetailerId == 1 && l.RetailerSku == "STALE-SHARED-1");
        Assert.False(mytekStale.IsActive);
        Assert.False(mytekStale.IsInStock);

        var sharedProduct = await verifyCtx.Products.Include(p => p.CheapestRetailer).SingleAsync(p => p.NormalizedSku == "STALESHARED1");
        Assert.Equal(1, sharedProduct.OffersCount);
        Assert.Equal(1400m, sharedProduct.MinPrice);
        Assert.Equal("TUNISIANET", sharedProduct.CheapestRetailer!.Code);
        Assert.Equal(1200m, sharedProduct.HistoricalLowPrice); // Historical low preserved
    }

    [Fact]
    public async Task DeactivateStaleListingsAsync_WhenAllOffersRemoved_ResetsProductPricesToZero()
    {
        var factory = CreateInMemoryFactory(nameof(DeactivateStaleListingsAsync_WhenAllOffersRemoved_ResetsProductPricesToZero));
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance);

        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "ONLY-OFFER-1",
            Title = "Sole Product",
            ProductUrl = "https://www.mytek.tn/sole.html",
            FinalPrice = 999m,
            IsInStock = true
        });

        var scrapeStart = DateTime.UtcNow;
        await using (var ctx = factory.CreateDbContext())
        {
            var listing = await ctx.ProductListings.SingleAsync();
            listing.LastScrapedAt = scrapeStart.AddDays(-1);
            await ctx.SaveChangesAsync();
        }

        // Act: 100% threshold met (1 scraped, 1 previous active)
        var deactivated = await ingestionService.DeactivateStaleListingsAsync("MYTEK", scrapeStart, itemsScraped: 1);

        Assert.Equal(1, deactivated);
        await using var verifyCtx = factory.CreateDbContext();
        var product = await verifyCtx.Products.SingleAsync();
        Assert.Equal(0, product.OffersCount);
        Assert.Equal(0m, product.MinPrice);
        Assert.Equal(0m, product.MaxPrice);
        Assert.Null(product.CheapestRetailerId);
        Assert.Equal(999m, product.HistoricalLowPrice);
    }

    [Fact]
    public async Task DeactivateStaleListingsAsync_BelowCoverageThreshold_SkipsDeactivation()
    {
        var factory = CreateInMemoryFactory(nameof(DeactivateStaleListingsAsync_BelowCoverageThreshold_SkipsDeactivation));
        var mockCache = new Mock<ICacheService>();
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance, mockCache.Object);

        for (var i = 1; i <= 5; i++)
        {
            await ingestionService.IngestProductAsync(new ScrapedProductItem
            {
                RetailerCode = "MYTEK",
                RetailerSku = $"GUARD-{i}",
                Title = $"Guard Product {i}",
                ProductUrl = $"https://www.mytek.tn/guard-{i}.html",
                FinalPrice = 100m + i,
                IsInStock = true
            });
        }

        var scrapeStart = DateTime.UtcNow;
        await using (var ctx = factory.CreateDbContext())
        {
            foreach (var listing in await ctx.ProductListings.ToListAsync())
            {
                listing.LastScrapedAt = scrapeStart.AddDays(-1);
            }
            await ctx.SaveChangesAsync();
        }

        mockCache.Invocations.Clear();

        // 3 out of 5 = 60% < 80% threshold -> must NOT deactivate
        var deactivated = await ingestionService.DeactivateStaleListingsAsync("MYTEK", scrapeStart, itemsScraped: 3);

        Assert.Equal(0, deactivated);
        mockCache.Verify(c => c.InvalidateScopeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        await using var verifyCtx = factory.CreateDbContext();
        Assert.Equal(5, await verifyCtx.ProductListings.CountAsync(l => l.IsActive));
    }

    [Fact]
    public async Task SpacenetScraper_SkipsStaleDeactivation_WhenCategoryFetchFails()
    {
        var menuHtml = """
            <div id="sp-vermegamenu">
                <ul class="level-1">
                    <li class="item-1">
                        <a href="/1-informatique">Informatique</a>
                        <div class="dropdown-menu">
                            <ul class="level-2">
                                <li class="item-2">
                                    <a href="/10-pc-portable">PC Portable</a>
                                </li>
                            </ul>
                        </div>
                    </li>
                </ul>
            </div>
            """;

        var handler = new DelegateHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(menuHtml, Encoding.UTF8, "text/html")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });

        var client = new HttpClient(handler) { BaseAddress = new Uri("https://spacenet.tn/") };
        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory.Setup(f => f.CreateClient("Spacenet")).Returns(client);

        var ingestionMock = new Mock<IProductIngestionService>();
        ingestionMock.Setup(s => s.StartScrapeSessionAsync("SPACENET", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScrapeSession { Id = 1, RetailerId = 3, StartedAt = DateTime.UtcNow });

        var scraper = new SpacenetScraperService(httpFactory.Object, NullLogger<SpacenetScraperService>.Instance, ingestionMock.Object);
        await scraper.ScrapeAsync();

        ingestionMock.Verify(
            s => s.DeactivateStaleListingsAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ---------- 2.3 NormalizeSku, Unique Index, Synthetic SKU, EAN & Backfill ----------

    [Theory]
    [InlineData("82RK-009CFE", "82RK009CFE")]
    [InlineData("[82RK_009CFE]", "82RK009CFE")]
    [InlineData("NX.K6TEF.002", "NXK6TEF002")]
    [InlineData(" abc/123 - X ", "ABC123X")]
    [InlineData("---", "")]
    [InlineData("   ", "")]
    [InlineData(null, "")]
    public void NormalizeSku_StripsAllSeparatorsAndUppercases(string? raw, string expected)
    {
        Assert.Equal(expected, ProductIngestionService.NormalizeSku(raw));
    }

    [Fact]
    public async Task CrossStoreMatching_MatchesAcrossSeparatorDifferences_AndBackfillsMetadata()
    {
        var factory = CreateInMemoryFactory(nameof(CrossStoreMatching_MatchesAcrossSeparatorDifferences_AndBackfillsMetadata));
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance);

        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "NX.K6TEF.002",
            Title = "Acer Aspire 5",
            ProductUrl = "https://www.mytek.tn/acer.html",
            ImageUrl = null,
            Description = null,
            Ean = null,
            FinalPrice = 1800m,
            IsInStock = true
        });

        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "TUNISIANET",
            RetailerSku = "[NX-K6TEF_002]",
            Title = "Acer Aspire 5",
            ProductUrl = "https://www.tunisianet.com.tn/acer.html",
            ImageUrl = "https://cdn.example.com/acer.jpg",
            Description = "Intel Core i5, 16GB RAM",
            Ean = "4710886123456",
            FinalPrice = 1750m,
            IsInStock = true
        });

        await using var ctx = factory.CreateDbContext();
        var product = await ctx.Products.Include(p => p.Listings).SingleAsync();
        Assert.Equal("NXK6TEF002", product.NormalizedSku);
        Assert.Equal(2, product.Listings.Count);
        Assert.Equal("https://cdn.example.com/acer.jpg", product.PrimaryImageUrl);
        Assert.Equal("Intel Core i5, 16GB RAM", product.Description);
        Assert.Equal("4710886123456", product.Ean);
    }

    [Fact]
    public async Task SyntheticSku_DoesNotCrossStoreMatchOrPopulateNormalizedSku()
    {
        var factory = CreateInMemoryFactory(nameof(SyntheticSku_DoesNotCrossStoreMatchOrPopulateNormalizedSku));
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance);

        var spacenetItem = new ScrapedProductItem
        {
            RetailerCode = "SPACENET",
            RetailerSku = "12345",
            IsSyntheticSku = true,
            RetailerProductId = "12345",
            Title = "SpaceNet Unreferenced Mouse",
            ProductUrl = "https://spacenet.tn/mouse.html",
            FinalPrice = 45m,
            IsInStock = true
        };

        await ingestionService.IngestProductAsync(spacenetItem);
        // Re-scrape updates the same listing idempotently
        await ingestionService.IngestProductAsync(spacenetItem with { FinalPrice = 40m });

        // Another retailer happens to have SKU "12345" — must NOT merge!
        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "12345",
            IsSyntheticSku = false,
            Title = "MyTek Keyboard",
            ProductUrl = "https://www.mytek.tn/keyboard.html",
            FinalPrice = 120m,
            IsInStock = true
        });

        await using var ctx = factory.CreateDbContext();
        var products = await ctx.Products.Include(p => p.Listings).ToListAsync();
        Assert.Equal(2, products.Count);

        var spacenetProduct = products.Single(p => p.Listings.Any(l => l.RetailerId == 3));
        Assert.Null(spacenetProduct.NormalizedSku);
        Assert.Single(spacenetProduct.Listings);
        Assert.Equal(40m, spacenetProduct.MinPrice);

        var mytekProduct = products.Single(p => p.Listings.Any(l => l.RetailerId == 1));
        Assert.Equal("12345", mytekProduct.NormalizedSku);
    }

    [Fact]
    public async Task EanSecondaryMatching_MatchesListingsWithDifferentSkus()
    {
        var factory = CreateInMemoryFactory(nameof(EanSecondaryMatching_MatchesListingsWithDifferentSkus));
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance);

        await ingestionService.IngestBatchAsync(new[]
        {
            new ScrapedProductItem
            {
                RetailerCode = "MYTEK",
                RetailerSku = "MYT-SKU-AAA",
                Ean = "0194253081449",
                Title = "iPhone 14",
                ProductUrl = "https://www.mytek.tn/iphone14.html",
                FinalPrice = 3200m,
                IsInStock = true
            },
            new ScrapedProductItem
            {
                RetailerCode = "SPACENET",
                RetailerSku = "SN-SKU-BBB",
                Ean = "0194253081449",
                Title = "Apple iPhone 14 128Go",
                ProductUrl = "https://spacenet.tn/iphone14.html",
                FinalPrice = 3150m,
                IsInStock = true
            }
        });

        await using var ctx = factory.CreateDbContext();
        var product = await ctx.Products.Include(p => p.Listings).SingleAsync();
        Assert.Equal(2, product.Listings.Count);
        Assert.Equal("0194253081449", product.Ean);
        Assert.Equal(3150m, product.MinPrice);
    }

    [Fact]
    public void ProductModel_NormalizedSku_HasFilteredUniqueIndex()
    {
        var options = new DbContextOptionsBuilder<TechScannerContext>()
            .UseInMemoryDatabase(nameof(ProductModel_NormalizedSku_HasFilteredUniqueIndex))
            .Options;

        using var ctx = new TechScannerContext(options);
        var productEntity = ctx.Model.FindEntityType(typeof(Product))!;
        var skuIndex = productEntity.GetIndexes()
            .Single(i => i.Properties.Count == 1 && i.Properties[0].Name == nameof(Product.NormalizedSku));

        Assert.True(skuIndex.IsUnique);
        Assert.Equal("[NormalizedSku] IS NOT NULL AND [NormalizedSku] <> ''", skuIndex.GetFilter());
    }

    [Fact]
    public async Task SpacenetScraper_ParseProduct_WithoutReference_SetsIsSyntheticSkuTrue()
    {
        var html = """
            <div id="sp-vermegamenu">
                <ul class="level-1">
                    <li class="item-1">
                        <a href="/1-informatique">Informatique</a>
                    </li>
                </ul>
            </div>
            """;

        var categoryPageHtml = """
            <div class="field-product-item product-miniature" data-id-product="98765" data-ean="6191234567890">
                <h2 class="product_name"><a href="/p/98765.html">Test Product</a></h2>
                <div class="product-price-and-shipping"><span class="price">150,000 DT</span></div>
            </div>
            """;

        var captured = new List<ScrapedProductItem>();
        var handler = new DelegateHttpMessageHandler(req =>
        {
            var body = req.RequestUri!.AbsolutePath == "/" ? html : categoryPageHtml;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/html")
            };
        });

        var client = new HttpClient(handler) { BaseAddress = new Uri("https://spacenet.tn/") };
        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory.Setup(f => f.CreateClient("Spacenet")).Returns(client);

        var ingestionMock = new Mock<IProductIngestionService>();
        ingestionMock.Setup(s => s.StartScrapeSessionAsync("SPACENET", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScrapeSession { Id = 1, RetailerId = 3, StartedAt = DateTime.UtcNow });
        ingestionMock.Setup(s => s.IngestBatchWithMetricsAsync(It.IsAny<IEnumerable<ScrapedProductItem>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<ScrapedProductItem>, CancellationToken>((items, _) => captured.AddRange(items))
            .ReturnsAsync((IEnumerable<ScrapedProductItem> items, CancellationToken _) =>
            {
                var count = items.Count();
                return new IngestionResult(count, count, 0, 0);
            });

        var scraper = new SpacenetScraperService(httpFactory.Object, NullLogger<SpacenetScraperService>.Instance, ingestionMock.Object);
        await scraper.ScrapeAsync();

        var item = Assert.Single(captured);
        Assert.Equal("98765", item.RetailerSku);
        Assert.True(item.IsSyntheticSku);
        Assert.Equal("6191234567890", item.Ean);
    }

    // ---------- 2.4 Category Taxonomy, Accent Slugs & Leaf-First Categorization ----------

    [Theory]
    [InlineData("Téléphone", "telephone")]
    [InlineData("Écran", "ecran")]
    [InlineData("Périphériques & Accessoires", "peripheriques-accessoires")]
    [InlineData("Œuvre d'art", "oeuvre-d-art")]
    [InlineData("Mémoires RAM", "memoires-ram")]
    public void SlugHelper_GenerateSlug_PreservesDecomposedAccentedLetters(string input, string expected)
    {
        Assert.Equal(expected, SlugHelper.GenerateSlug(input, "category"));
    }

    [Fact]
    public async Task CategoryTaxonomy_UnifiesAliasesAndLinksRetailerCategoriesWithHierarchy()
    {
        var factory = CreateInMemoryFactory(nameof(CategoryTaxonomy_UnifiesAliasesAndLinksRetailerCategoriesWithHierarchy));
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance);

        await ingestionService.StoreRetailerCategoriesAsync("MYTEK", new[]
        {
            new CategoryDto("Informatique", "PC Portable", "https://www.mytek.tn/pc-portable"),
            new CategoryDto("", "Promotions", "https://www.mytek.tn/promotions")
        });

        await ingestionService.StoreRetailerCategoriesAsync("TUNISIANET", new[]
        {
            new CategoryDto("Ordinateurs", "Ordinateur Portable", "https://www.tunisianet.com.tn/ordinateur-portable")
        });

        await ingestionService.StoreRetailerCategoriesAsync("SPACENET", new[]
        {
            new CategoryDto("Informatique", "PC Portables", "https://spacenet.tn/pc-portables")
        });

        await ingestionService.IngestBatchAsync(new[]
        {
            new ScrapedProductItem
            {
                RetailerCode = "MYTEK",
                RetailerSku = "UNI-CAT-1",
                Title = "Laptop 1",
                ProductUrl = "https://www.mytek.tn/l1.html",
                FinalPrice = 1500m,
                IsInStock = true,
                RawCategory = "PC Portable"
            },
            new ScrapedProductItem
            {
                RetailerCode = "TUNISIANET",
                RetailerSku = "UNI-CAT-2",
                Title = "Laptop 2",
                ProductUrl = "https://www.tunisianet.com.tn/l2.html",
                FinalPrice = 1600m,
                IsInStock = true,
                RawCategory = "Ordinateur Portable"
            }
        });

        await using var ctx = factory.CreateDbContext();
        var retailerCategories = await ctx.RetailerCategories.ToListAsync();

        var promoCat = retailerCategories.Single(rc => rc.Title == "Promotions");
        Assert.Null(promoCat.CategoryId);

        var laptopRetailerCats = retailerCategories.Where(rc => rc.Title != "Promotions").ToList();
        Assert.Equal(3, laptopRetailerCats.Count);
        Assert.All(laptopRetailerCats, rc => Assert.NotNull(rc.CategoryId));
        Assert.Single(laptopRetailerCats.Select(rc => rc.CategoryId).Distinct());

        var unifiedLaptopCat = await ctx.Categories
            .Include(c => c.ParentCategory)
            .SingleAsync(c => c.Id == laptopRetailerCats[0].CategoryId!.Value);

        Assert.Equal("Ordinateurs portables", unifiedLaptopCat.Name);
        Assert.Equal("ordinateurs-portables", unifiedLaptopCat.Slug);
        Assert.NotNull(unifiedLaptopCat.ParentCategory);
        Assert.Equal("Informatique", unifiedLaptopCat.ParentCategory!.Name);

        var productCategoryIds = await ctx.Products.Select(p => p.CategoryId).Distinct().ToListAsync();
        Assert.Equal(unifiedLaptopCat.Id, Assert.Single(productCategoryIds));
    }

    [Fact]
    public async Task LeafFirstCategorization_UpgradesRootCategoryToSpecificChildCategory()
    {
        var factory = CreateInMemoryFactory(nameof(LeafFirstCategorization_UpgradesRootCategoryToSpecificChildCategory));
        var ingestionService = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance);

        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerSku = "LEAF-UPGRADE-1",
            Title = "ASUS ROG Zephyrus",
            ProductUrl = "https://www.mytek.tn/rog.html",
            FinalPrice = 4500m,
            IsInStock = true,
            RawCategory = "Informatique" // Root category
        });

        await ingestionService.IngestProductAsync(new ScrapedProductItem
        {
            RetailerCode = "SPACENET",
            RetailerSku = "LEAF-UPGRADE-1",
            Title = "ASUS ROG Zephyrus",
            ProductUrl = "https://spacenet.tn/rog.html",
            FinalPrice = 4400m,
            IsInStock = true,
            RawCategory = "PC Portable Gamer" // More specific child category
        });

        await using var ctx = factory.CreateDbContext();
        var product = await ctx.Products.Include(p => p.Category).ThenInclude(c => c!.ParentCategory).SingleAsync();
        Assert.NotNull(product.Category);
        Assert.Equal("PC Portable Gamer", product.Category!.Name);
        Assert.NotNull(product.Category.ParentCategory);
        Assert.Equal("Informatique", product.Category.ParentCategory!.Name);
    }

    private sealed class DelegateHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public DelegateHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }
}
