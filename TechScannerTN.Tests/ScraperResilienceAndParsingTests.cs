using Hi_Trade.DAL;
using Hi_Trade.Models;
using Hi_Trade.Models.DTOs;
using Hi_Trade.Services;
using Hi_Trade.Services.DI;
using HtmlAgilityPack;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Hi_Trade.Tests;

public class ScraperResilienceAndParsingTests
{
    private static readonly CategoryDto SampleCategory = new(
        "Informatique",
        "PC Portable",
        "https://example.tn/pc-portable");

    #region ScraperParsingHelpers Tests

    [Fact]
    public void ExtractImageUrl_PrefersLazyAttributesAndSkipsPlaceholders()
    {
        var baseUri = new Uri("https://www.tunisianet.com.tn/");
        var doc = new HtmlDocument();
        doc.LoadHtml("""
            <img src="data:image/gif;base64,R0lGODlhAQABAAAAACw="
                 data-original="/img/placeholder.png"
                 data-src="/img/real-product.jpg" />
            """);

        var url = ScraperParsingHelpers.ExtractImageUrl(doc.DocumentNode.SelectSingleNode("//img"), baseUri);

        Assert.Equal("https://www.tunisianet.com.tn/img/real-product.jpg", url);
    }

    [Fact]
    public void ExtractImageUrl_PrefersFullSizeImageUrlOverDataSrcAndSrc()
    {
        var baseUri = new Uri("https://spacenet.tn/");
        var doc = new HtmlDocument();
        doc.LoadHtml("""
            <img src="/img/thumb.jpg"
                 data-src="/img/medium.jpg"
                 data-full-size-image-url="/img/full.jpg" />
            """);

        var url = ScraperParsingHelpers.ExtractImageUrl(doc.DocumentNode.SelectSingleNode("//img"), baseUri);

        Assert.Equal("https://spacenet.tn/img/full.jpg", url);
    }

    [Theory]
    [InlineData("En stock", null, true, true)]
    [InlineData("Disponible", null, false, true)]
    [InlineData("Rupture de stock", null, true, false)]
    [InlineData("En arrivage", null, true, false)]
    [InlineData("Sur commande", null, true, false)]
    [InlineData("Épuisé", null, true, false)]
    [InlineData("Précommande", null, true, false)]
    [InlineData("Indisponible", null, true, false)]
    [InlineData("", "stock out-of-stock", true, false)]
    [InlineData("", "stock unavailable", true, false)]
    [InlineData("", "badge in-stock", false, true)]
    [InlineData("", null, false, false)]
    [InlineData("", null, true, true)]
    public void ClassifyStockStatus_HandlesFrenchLabelsAndCssClasses(
        string stockText,
        string? cssClasses,
        bool defaultInStock,
        bool expectedInStock)
    {
        var (isInStock, _) = ScraperParsingHelpers.ClassifyStockStatus(stockText, cssClasses, defaultInStock);
        Assert.Equal(expectedInStock, isInStock);
    }

    [Theory]
    [InlineData("?page=2", null, true)]
    [InlineData("https://spacenet.tn/laptops?page=2", "next js-search-link", true)]
    [InlineData("", null, false)]
    [InlineData("#", null, false)]
    [InlineData("javascript:void(0);", null, false)]
    [InlineData("?page=2", "next disabled js-search-link", false)]
    public void IsValidPaginationUrl_FiltersInvalidAndDisabledLinks(string href, string? cssClasses, bool expected)
    {
        Assert.Equal(expected, ScraperParsingHelpers.IsValidPaginationUrl(href, cssClasses));
    }

    [Theory]
    [InlineData("Hewlett-Packard", "Laptop 15", "HP")]
    [InlineData("Asus", "VivoBook", "ASUS")]
    [InlineData("TP Link", "Archer AX55", "TP-Link")]
    [InlineData("WD", "Blue SN580 1TB", "Western Digital")]
    [InlineData("CoolerMaster", "Hyper 212", "Cooler Master")]
    [InlineData("", "PC Portable ASUS VivoBook 15 i5", "ASUS")]
    [InlineData("", "Smartphone Samsung Galaxy A55 5G", "Samsung")]
    [InlineData("", "Écran Gamer Gigabyte G27Q 27\"", "Gigabyte")]
    [InlineData("", "Accessoire Générique Sans Marque", "")]
    public void NormalizeBrand_MapsAliasesAndFallsBackToTitle(string rawManufacturer, string title, string expected)
    {
        Assert.Equal(expected, ScraperParsingHelpers.NormalizeBrand(rawManufacturer, title));
    }

    #endregion

    #region Per-Scraper HTML Fixture Tests

    [Fact]
    public void MytekParseProductCard_HandlesLazyImageBrandFallbackAndArrivageStock()
    {
        var doc = new HtmlDocument();
        doc.LoadHtml("""
            <div data-id="1001"
                 data-sku="82RK-009CFE"
                 data-name="PC Portable Hewlett-Packard 15-fd"
                 data-url="/pc-portable-hp-15.html"
                 data-image="/media/placeholder.png"
                 data-erpstock="En arrivage"
                 data-price="1 999,000 DT"
                 data-final-price="1 799,000 DT"
                 data-ean="0197497123456">
              <a href="/pc-portable-hp-15.html">
                <img src="data:image/gif;base64,abc" data-src="/media/hp-15.jpg" />
              </a>
              <div class="stock available">En arrivage</div>
            </div>
            """);

        var item = MytekScraperService.ParseProductCard(doc.DocumentNode.FirstChild, SampleCategory);

        Assert.NotNull(item);
        Assert.Equal("MYTEK", item!.RetailerCode);
        Assert.Equal("82RK-009CFE", item.RetailerSku);
        Assert.Equal("https://www.mytek.tn/media/hp-15.jpg", item.ImageUrl);
        Assert.Equal("HP", item.Manufacturer);
        Assert.Equal(1999m, item.RegularPrice);
        Assert.Equal(1799m, item.FinalPrice);
        Assert.False(item.IsInStock);
        Assert.Equal("En arrivage", item.StockStatusText);
        Assert.Equal("0197497123456", item.Ean);
    }

    [Fact]
    public void MytekParseNextPageUrl_IgnoresDisabledAndResolvesRelative()
    {
        var validDoc = new HtmlDocument();
        validDoc.LoadHtml("""<a class="action next" href="/informatique.html?p=2">Suivant</a>""");
        Assert.Equal("https://www.mytek.tn/informatique.html?p=2", MytekScraperService.ParseNextPageUrl(validDoc));

        var disabledDoc = new HtmlDocument();
        disabledDoc.LoadHtml("""<a class="action next disabled" href="/informatique.html?p=3">Suivant</a>""");
        Assert.Null(MytekScraperService.ParseNextPageUrl(disabledDoc));
    }

    [Fact]
    public void TunisiaNetParseProductCard_HandlesLazyImageBrandFallbackAndOutOfStock()
    {
        var doc = new HtmlDocument();
        doc.LoadHtml("""
            <div class="item-product">
              <article class="product-miniature" data-id-product="555" data-ean="6191234567890">
                <a class="product-thumbnail" href="/pc-portable/555-asus.html">
                  <img class="thumbnail-img"
                       src="data:image/svg+xml;base64,xyz"
                       data-full-size-image-url="/img/p/5/5/5.jpg" />
                </a>
                <h2 class="product-title"><a href="/pc-portable/555-asus.html">PC Portable Asus ZenBook 14</a></h2>
                <span class="product-reference">[UX3405MA]</span>
                <span class="regular-price">3 599,000 DT</span>
                <span class="price">3 299,000 DT</span>
                <span class="product-availability out-of-stock">Rupture de stock</span>
              </article>
            </div>
            """);

        var item = TunisiaNetScraper.ParseProductCard(doc.DocumentNode.SelectSingleNode("//div[@class='item-product']"), SampleCategory);

        Assert.NotNull(item);
        Assert.Equal("TUNISIANET", item!.RetailerCode);
        Assert.Equal("UX3405MA", item.RetailerSku);
        Assert.Equal("https://www.tunisianet.com.tn/img/p/5/5/5.jpg", item.ImageUrl);
        Assert.Equal("ASUS", item.Manufacturer);
        Assert.Equal(3599m, item.RegularPrice);
        Assert.Equal(3299m, item.FinalPrice);
        Assert.False(item.IsInStock);
        Assert.Equal("6191234567890", item.Ean);
    }

    [Fact]
    public void SpacenetParseProductCard_DetectsDisabledCartAndLazyImage()
    {
        var doc = new HtmlDocument();
        doc.LoadHtml("""
            <div class="field-product-item product-miniature" data-id-product="901">
              <div class="product-reference"><span>MS-901</span></div>
              <h2 class="product_name"><a href="/ecrans/901-msi.html">Écran MSI Optix G241</a></h2>
              <a class="thumbnail" href="/ecrans/901-msi.html">
                <span class="cover_image">
                  <img src="/img/loading.gif" data-original="/img/msi-g241.jpg" />
                </span>
              </a>
              <div class="product-price-and-shipping">
                <span class="price">699,000 DT</span>
              </div>
              <button class="btn add-to-cart" disabled="disabled">Ajouter</button>
            </div>
            """);

        var item = SpacenetScraperService.ParseProductCard(doc.DocumentNode.FirstChild, SampleCategory);

        Assert.NotNull(item);
        Assert.Equal("SPACENET", item!.RetailerCode);
        Assert.Equal("https://spacenet.tn/img/msi-g241.jpg", item.ImageUrl);
        Assert.Equal("MSI", item.Manufacturer);
        Assert.False(item.IsInStock);
        Assert.Equal(699m, item.RegularPrice);
        Assert.Equal(699m, item.FinalPrice);
    }

    [Fact]
    public void SpacenetParseNextPageUrl_ResolvesRelativeAndRejectsDisabledAndJavascript()
    {
        var relativeDoc = new HtmlDocument();
        relativeDoc.LoadHtml("""
            <nav class="pagination">
              <ul class="page-list">
                <li><a class="next js-search-link" href="/pc-portable?page=2">Suivant</a></li>
              </ul>
            </nav>
            """);
        Assert.Equal("https://spacenet.tn/pc-portable?page=2", SpacenetScraperService.ParseNextPageUrl(relativeDoc));

        var disabledDoc = new HtmlDocument();
        disabledDoc.LoadHtml("""
            <nav class="pagination">
              <ul class="page-list">
                <li><a class="next disabled" href="/pc-portable?page=2">Suivant</a></li>
              </ul>
            </nav>
            """);
        Assert.Null(SpacenetScraperService.ParseNextPageUrl(disabledDoc));

        var jsDoc = new HtmlDocument();
        jsDoc.LoadHtml("""
            <nav class="pagination">
              <ul class="page-list">
                <li><a class="next" href="javascript:void(0)">Suivant</a></li>
              </ul>
            </nav>
            """);
        Assert.Null(SpacenetScraperService.ParseNextPageUrl(jsDoc));
    }

    #endregion

    #region Ingestion Metrics Telemetry Tests

    [Fact]
    public async Task IngestBatchWithMetricsAsync_ReportsAccurateNewUpdatedAndPriceChangedCounts()
    {
        var factory = CreateInMemoryDbContextFactory();
        await SeedRetailersAsync(factory);

        var service = new ProductIngestionService(factory, NullLogger<ProductIngestionService>.Instance);

        var firstBatch = new[]
        {
            BuildItem("MYTEK", "SKU-1", "HP Pavilion 15", 2000m),
            BuildItem("MYTEK", "SKU-2", "ASUS VivoBook 15", 1800m)
        };

        var r1 = await service.IngestBatchWithMetricsAsync(firstBatch);
        Assert.Equal(new IngestionResult(2, 2, 0, 0), r1);

        var secondBatch = new[]
        {
            BuildItem("MYTEK", "SKU-1", "HP Pavilion 15", 1899m), // price changed
            BuildItem("MYTEK", "SKU-2", "ASUS VivoBook 15", 1800m) // unchanged
        };

        var r2 = await service.IngestBatchWithMetricsAsync(secondBatch);
        Assert.Equal(new IngestionResult(2, 0, 1, 1), r2);

        var thirdBatch = new[]
        {
            BuildItem("MYTEK", "SKU-2", "ASUS VivoBook 15", 1800m), // unchanged
            BuildItem("MYTEK", "SKU-3", "Lenovo IdeaPad 3", 1500m)  // new
        };

        var r3 = await service.IngestBatchWithMetricsAsync(thirdBatch);
        Assert.Equal(new IngestionResult(2, 1, 0, 0), r3);
    }

    #endregion

    #region BaseCatalogScraper Orchestration Tests

    [Fact]
    public async Task BaseCatalogScraper_RetriesTransientFailuresAndPersistsRealMetrics()
    {
        var attempts = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var handler = new DelegateHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            var attempt = attempts.AddOrUpdate(url, 1, (_, count) => count + 1);

            if (req.RequestUri!.AbsolutePath == "/")
            {
                return HtmlResponse(BuildMytekMenuHtml());
            }

            if (url.Contains("laptops", StringComparison.OrdinalIgnoreCase))
            {
                if (attempt == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }

                return HtmlResponse(BuildMytekProductPageHtml("SKU-RETRY-1", 1200m));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var factoryMock = CreateHttpClientFactoryMock("Mytek", "https://www.mytek.tn/", handler);
        var ingestionMock = new Mock<IProductIngestionService>();
        ingestionMock.Setup(s => s.StartScrapeSessionAsync("MYTEK", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScrapeSession { Id = 42, StartedAt = DateTime.UtcNow });
        ingestionMock.Setup(s => s.IngestBatchWithMetricsAsync(It.IsAny<IEnumerable<ScrapedProductItem>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IngestionResult(1, 1, 0, 0));

        var scraper = new MytekScraperService(
            factoryMock.Object,
            NullLogger<MytekScraperService>.Instance,
            ingestionMock.Object,
            Options.Create(new ScraperOptions
            {
                MaxPageRetries = 2,
                MinRequestDelayMs = 0,
                MaxRequestDelayMs = 0,
                MaxDegreeOfParallelism = 2
            }));

        var count = await scraper.ScrapeAsync();

        Assert.Equal(1, count);
        Assert.Equal(2, attempts["https://www.mytek.tn/laptops"]);
        ingestionMock.Verify(s => s.DeactivateStaleListingsAsync("MYTEK", It.IsAny<DateTime>(), 1, It.IsAny<CancellationToken>()), Times.Once);
        ingestionMock.Verify(s => s.CompleteScrapeSessionAsync(42, 1, 0, 1, 0, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task BaseCatalogScraper_SkipsStaleDeactivationAndRecordsErrorWhenCategoryFails()
    {
        var handler = new DelegateHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (req.RequestUri!.AbsolutePath == "/")
            {
                return HtmlResponse(BuildMytekMenuHtml());
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var factoryMock = CreateHttpClientFactoryMock("Mytek", "https://www.mytek.tn/", handler);
        var ingestionMock = new Mock<IProductIngestionService>();
        ingestionMock.Setup(s => s.StartScrapeSessionAsync("MYTEK", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScrapeSession { Id = 99, StartedAt = DateTime.UtcNow });

        var scraper = new MytekScraperService(
            factoryMock.Object,
            NullLogger<MytekScraperService>.Instance,
            ingestionMock.Object,
            Options.Create(new ScraperOptions { MaxPageRetries = 0, MinRequestDelayMs = 0, MaxRequestDelayMs = 0 }));

        var count = await scraper.ScrapeAsync();

        Assert.Equal(0, count);
        ingestionMock.Verify(s => s.DeactivateStaleListingsAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        ingestionMock.Verify(
            s => s.CompleteScrapeSessionAsync(
                99,
                0,
                0,
                0,
                0,
                It.Is<string>(msg => msg.Contains("failed to fetch", StringComparison.OrdinalIgnoreCase)),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task BaseCatalogScraper_LogsSelectorBreakWarningsOnEmptyMenuAndEmptyPage()
    {
        var logger = new CapturingLogger<MytekScraperService>();
        var largeEmptyHtml = "<html><body>" + new string('x', 600) + "</body></html>";

        var handler = new DelegateHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/")
            {
                return HtmlResponse(BuildMytekMenuHtml());
            }

            return HtmlResponse(largeEmptyHtml);
        });

        var factoryMock = CreateHttpClientFactoryMock("Mytek", "https://www.mytek.tn/", handler);
        var ingestionMock = new Mock<IProductIngestionService>();
        ingestionMock.Setup(s => s.StartScrapeSessionAsync("MYTEK", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScrapeSession { Id = 7, StartedAt = DateTime.UtcNow });

        var scraper = new MytekScraperService(
            factoryMock.Object,
            logger,
            ingestionMock.Object,
            Options.Create(new ScraperOptions { MaxPageRetries = 0, MinRequestDelayMs = 0, MaxRequestDelayMs = 0 }));

        await scraper.ScrapeAsync();

        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("0 product cards", StringComparison.OrdinalIgnoreCase));

        // Now test empty menu
        var emptyMenuLogger = new CapturingLogger<MytekScraperService>();
        var emptyMenuHandler = new DelegateHttpMessageHandler(_ => HtmlResponse("<html><body></body></html>"));
        var emptyMenuFactory = CreateHttpClientFactoryMock("Mytek", "https://www.mytek.tn/", emptyMenuHandler);
        var emptyMenuScraper = new MytekScraperService(
            emptyMenuFactory.Object,
            emptyMenuLogger,
            ingestionMock.Object,
            Options.Create(new ScraperOptions { MaxPageRetries = 0, MinRequestDelayMs = 0, MaxRequestDelayMs = 0 }));

        await emptyMenuScraper.ScrapeAsync();

        Assert.Contains(emptyMenuLogger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("0 categories", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task BaseCatalogScraper_HandlesConsumerExceptionWithoutDeadlock()
    {
        var handler = new DelegateHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/")
            {
                return HtmlResponse(BuildMytekMenuHtml());
            }

            return HtmlResponse(BuildMytekProductPageHtml("SKU-BOOM", 1000m));
        });

        var factoryMock = CreateHttpClientFactoryMock("Mytek", "https://www.mytek.tn/", handler);
        var ingestionMock = new Mock<IProductIngestionService>();
        ingestionMock.Setup(s => s.StartScrapeSessionAsync("MYTEK", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScrapeSession { Id = 55, StartedAt = DateTime.UtcNow });
        ingestionMock.Setup(s => s.IngestBatchWithMetricsAsync(It.IsAny<IEnumerable<ScrapedProductItem>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("DB unavailable"));

        var scraper = new MytekScraperService(
            factoryMock.Object,
            NullLogger<MytekScraperService>.Instance,
            ingestionMock.Object,
            Options.Create(new ScraperOptions { MaxPageRetries = 0, MinRequestDelayMs = 0, MaxRequestDelayMs = 0, IngestionChannelCapacity = 1 }));

        var count = await scraper.ScrapeAsync();

        Assert.Equal(0, count);
        ingestionMock.Verify(
            s => s.CompleteScrapeSessionAsync(55, 0, 0, 0, 0, "DB unavailable", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    #endregion

    #region ScraperOptions & DI Tests

    [Fact]
    public void ScraperOptions_IsRetailerEnabled_IsCaseInsensitiveAndDefaultsTrue()
    {
        var options = new ScraperOptions
        {
            EnabledRetailers = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                ["MyTek"] = false,
                ["TunisiaNet"] = true
            }
        };

        Assert.False(options.IsRetailerEnabled("mytek"));
        Assert.True(options.IsRetailerEnabled("TUNISIANET"));
        Assert.True(options.IsRetailerEnabled("SpaceNet"));
    }

    [Fact]
    public async Task WebScraperHostedService_SkipsDisabledRetailers()
    {
        var executed = new ConcurrentBag<string>();
        var services = new ServiceCollection();
        services.AddSingleton<IWebScraper>(new FakeScraper("MyTek", () => executed.Add("MyTek")));
        services.AddSingleton<IWebScraper>(new FakeScraper("SpaceNet", () => executed.Add("SpaceNet")));
        var provider = services.BuildServiceProvider();

        var options = Options.Create(new ScraperOptions
        {
            StartupStaggerSeconds = 0,
            EnabledRetailers = new Dictionary<string, bool>
            {
                ["MyTek"] = false,
                ["SpaceNet"] = true
            }
        });

        var hostedService = new WebScraperHostedService(
            NullLogger<WebScraperHostedService>.Instance,
            provider,
            options);

        await hostedService.PerformScrapeAsync(CancellationToken.None);

        Assert.Equal(["SpaceNet"], executed.ToArray());
    }

    [Fact]
    public void AddScraperClients_BindsOptionsAndConfiguresNamedHttpClients()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Scraper:MaxDegreeOfParallelism"] = "4",
                ["Scraper:RequestTimeoutSeconds"] = "25",
                ["Scraper:EnabledRetailers:MyTek"] = "false"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => Mock.Of<IProductIngestionService>());
        services.AddScraperClients(config);

        var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<ScraperOptions>>().Value;
        Assert.Equal(4, options.MaxDegreeOfParallelism);
        Assert.Equal(25, options.RequestTimeoutSeconds);
        Assert.False(options.IsRetailerEnabled("MyTek"));

        var factory = provider.GetRequiredService<IHttpClientFactory>();
        var mytek = factory.CreateClient("Mytek");
        var tunisiaNet = factory.CreateClient("TunisiaNet");
        var spacenet = factory.CreateClient("Spacenet");

        Assert.Equal(new Uri("https://www.mytek.tn/"), mytek.BaseAddress);
        Assert.Equal(new Uri("https://www.tunisianet.com.tn/"), tunisiaNet.BaseAddress);
        Assert.Equal(new Uri("https://spacenet.tn/"), spacenet.BaseAddress);
        Assert.Equal(Timeout.InfiniteTimeSpan, mytek.Timeout);
    }

    #endregion

    #region Helpers

    private static string BuildMytekMenuHtml() => """
        <ul>
          <li class="rootverticalnav">
            <span class="main-category-name"><em>Informatique</em></span>
            <div class="title_normal"><a href="/laptops">PC Portable</a></div>
          </li>
        </ul>
        """;

    private static string BuildMytekProductPageHtml(string sku, decimal price) => $"""
        <div data-id="1"
             data-sku="{sku}"
             data-name="HP Test Laptop"
             data-url="/p/{sku}"
             data-price="{price}"
             data-final-price="{price}"
             data-erpstock="En stock">
        </div>
        """;

    private static HttpResponseMessage HtmlResponse(string html) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(html, Encoding.UTF8, "text/html")
        };

    private static Mock<IHttpClientFactory> CreateHttpClientFactoryMock(
        string clientName,
        string baseUrl,
        HttpMessageHandler handler)
    {
        var mock = new Mock<IHttpClientFactory>();
        mock.Setup(f => f.CreateClient(clientName))
            .Returns(() => new HttpClient(handler, disposeHandler: false)
            {
                BaseAddress = new Uri(baseUrl)
            });
        return mock;
    }

    private static ScrapedProductItem BuildItem(string retailerCode, string sku, string title, decimal price) =>
        new()
        {
            RetailerCode = retailerCode,
            RetailerProductId = sku,
            RetailerSku = sku,
            Title = title,
            ProductUrl = $"https://example.tn/{sku}",
            ImageUrl = $"https://example.tn/{sku}.jpg",
            RegularPrice = price,
            FinalPrice = price,
            IsInStock = true,
            StockStatusText = "En stock",
            Manufacturer = "HP",
            RawCategory = "PC Portable"
        };

    private static IDbContextFactory<TechScannerContext> CreateInMemoryDbContextFactory()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<TechScannerContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        return new SimpleTestDbContextFactory(options);
    }

    private static async Task SeedRetailersAsync(IDbContextFactory<TechScannerContext> factory)
    {
        await using var context = await factory.CreateDbContextAsync();
        context.Retailers.AddRange(
            new Retailer { Id = 1, Code = "MYTEK", Name = "MyTek", BaseUrl = "https://www.mytek.tn" },
            new Retailer { Id = 2, Code = "TUNISIANET", Name = "TunisiaNet", BaseUrl = "https://www.tunisianet.com.tn" },
            new Retailer { Id = 3, Code = "SPACENET", Name = "SpaceNet", BaseUrl = "https://spacenet.tn" });
        await context.SaveChangesAsync();
    }

    private sealed class SimpleTestDbContextFactory(DbContextOptions<TechScannerContext> options) : IDbContextFactory<TechScannerContext>
    {
        public TechScannerContext CreateDbContext() => new(options);
        public Task<TechScannerContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TechScannerContext(options));
    }

    private sealed class DelegateHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class FakeScraper(string providerName, Action onRun) : IWebScraper
    {
        public string ProviderName => providerName;

        public Task<int> ScrapeAsync(CancellationToken ct = default)
        {
            onRun();
            return Task.FromResult(1);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }

    #endregion
}
