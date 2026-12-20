using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hi_Trade.Models;
using Hi_Trade.Models.DTOs;
using Hi_Trade.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Hi_Trade.Tests;

public class LeafCategoryScrapingTests
{
    [Theory]
    [InlineData("Promotions")]
    [InlineData("Nouveautés")]
    [InlineData("Meilleures ventes")]
    [InlineData("Ventes Flash")]
    [InlineData("Déstockage")]
    [InlineData("Soldes")]
    [InlineData("Voir tout Informatique")]
    [InlineData("Nos Marques")]
    public void IsNonCatalogCategory_FiltersNonCatalogTitles(string title)
    {
        var category = new CategoryDto("Informatique", title, "https://example.tn/100-some-category");
        Assert.True(CategoryCrawlFilter.IsNonCatalogCategory(category));
    }

    [Theory]
    [InlineData("https://example.tn/promotions")]
    [InlineData("https://example.tn/123-nouveautes")]
    [InlineData("https://example.tn/prices-drop")]
    [InlineData("https://example.tn/meilleures-ventes")]
    [InlineData("https://example.tn/promotions/pc-portable.html")]
    public void IsNonCatalogCategory_FiltersNonCatalogUrls(string url)
    {
        var category = new CategoryDto("Informatique", "PC Portable", url);
        Assert.True(CategoryCrawlFilter.IsNonCatalogCategory(category));
    }

    [Theory]
    [InlineData("Promotions")]
    [InlineData("Nouveautés")]
    public void IsNonCatalogCategory_FiltersChildrenUnderNonCatalogParent(string parent)
    {
        var category = new CategoryDto(parent, "PC Portable", "https://example.tn/74-pc-portable");
        Assert.True(CategoryCrawlFilter.IsNonCatalogCategory(category));
    }

    [Theory]
    [InlineData("Informatique", "PC Portable", "https://spacenet.tn/74-pc-portable-tunisie")]
    [InlineData("Téléphonie", "Smartphones", "https://example.tn/smartphones.html")]
    [InlineData("Accessoires", "Pack Clavier + Souris", "https://example.tn/pack-clavier-souris")]
    [InlineData("Moniteurs", "Écrans Gaming", "https://example.tn/ecrans-gaming")]
    public void IsNonCatalogCategory_PreservesValidCatalogCategories(string parent, string title, string url)
    {
        var category = new CategoryDto(parent, title, url);
        Assert.False(CategoryCrawlFilter.IsNonCatalogCategory(category));
    }

    [Fact]
    public void SelectCrawlCategories_ExcludesParentUrlsDeduplicatesAndRejectsInvalidSchemes()
    {
        var parent = new CategoryDto("", "Informatique", "https://example.tn/informatique/");
        var duplicateParentAsLeaf = new CategoryDto("Menu", "Informatique Copy", "https://example.tn/INFORMATIQUE");
        var validLeaf = new CategoryDto("Informatique", "PC Portable", "https://example.tn/pc-portable");
        var duplicateLeaf = new CategoryDto("Gaming", "PC Portable Alt", "https://example.tn/PC-PORTABLE/");
        var emptyUrl = new CategoryDto("Informatique", "Empty", "");
        var jsUrl = new CategoryDto("Informatique", "JS", "javascript:void(0)");
        var ftpUrl = new CategoryDto("Informatique", "FTP", "ftp://example.tn/items");

        var result = CategoryCrawlFilter.SelectCrawlCategories(
        [
            new ParsedCategory(parent, IsLeaf: false),
            new ParsedCategory(duplicateParentAsLeaf, IsLeaf: true),
            new ParsedCategory(validLeaf, IsLeaf: true),
            new ParsedCategory(duplicateLeaf, IsLeaf: true),
            new ParsedCategory(emptyUrl, IsLeaf: true),
            new ParsedCategory(jsUrl, IsLeaf: true),
            new ParsedCategory(ftpUrl, IsLeaf: true)
        ]);

        Assert.Single(result);
        Assert.Equal("https://example.tn/pc-portable", result[0].Url);
    }

    [Fact]
    public void Spacenet_ParseCategoryTree_StoresFullHierarchyAndCrawlsOnlyLeafCatalogCategories()
    {
        const string html = """
            <div id="sp-vermegamenu">
                <ul class="level-1">
                    <li class="item-1">
                        <a href="/4-informatique" title="Informatique">Informatique</a>
                        <div class="dropdown-menu">
                            <ul class="level-2">
                                <li class="item-2">
                                    <a href="/18-ordinateur-portable" title="Ordinateur portable">Ordinateur portable</a>
                                    <div class="dropdown-menu">
                                        <ul class="level-3">
                                            <li class="item-3">
                                                <a href="/74-pc-portable-tunisie" title="PC Portable">PC Portable</a>
                                            </li>
                                            <li class="item-3">
                                                <a href="/204-pc-portable-gamer-tunisie" title="Pc Portable Gamer">Pc Portable Gamer</a>
                                            </li>
                                        </ul>
                                    </div>
                                </li>
                                <li class="item-2">
                                    <a href="/1125-bricolage" title="Bricolage">Bricolage</a>
                                </li>
                                <li class="item-2">
                                    <a href="/999-promotions" title="Promotions">Promotions</a>
                                </li>
                                <li class="item-2">
                                    <a href="/1000-nouveautes" title="Nouveautés">Nouveautés</a>
                                </li>
                            </ul>
                        </div>
                    </li>
                </ul>
            </div>
            """;

        var result = SpacenetScraperService.ParseCategoryTree(html);

        Assert.Equal(7, result.AllCategories.Count);
        Assert.Equal(
            [
                "https://spacenet.tn/74-pc-portable-tunisie",
                "https://spacenet.tn/204-pc-portable-gamer-tunisie",
                "https://spacenet.tn/1125-bricolage"
            ],
            result.CrawlCategories.Select(c => c.Url));
    }

    [Fact]
    public void Spacenet_ParseCategoryTree_SelfLinkChildDoesNotHideParentLeaf()
    {
        const string html = """
            <div id="sp-vermegamenu">
                <ul class="level-1">
                    <li class="item-1">
                        <a href="/4-informatique" title="Informatique">Informatique</a>
                        <div class="dropdown-menu">
                            <ul class="level-2">
                                <li class="item-2">
                                    <a href="/50-imprimantes" title="Imprimantes">Imprimantes</a>
                                    <div class="dropdown-menu">
                                        <ul class="level-3">
                                            <li class="item-3">
                                                <a href="/50-imprimantes/" title="Voir tout">Voir tout</a>
                                            </li>
                                        </ul>
                                    </div>
                                </li>
                            </ul>
                        </div>
                    </li>
                </ul>
            </div>
            """;

        var result = SpacenetScraperService.ParseCategoryTree(html);

        Assert.Single(result.CrawlCategories);
        Assert.Equal("https://spacenet.tn/50-imprimantes", result.CrawlCategories[0].Url);
    }

    [Fact]
    public void Mytek_ParseCategoryTree_HandlesNestedAndFlatSiblingLayoutsAndFiltersNonCatalog()
    {
        const string html = """
            <ul>
                <li class="rootverticalnav">
                    <span class="main-category-name"><em>Informatique</em></span>
                    <ul>
                        <li class="level2">
                            <div class="title_normal"><a href="/ordinateurs-portables.html">Ordinateurs Portables</a></div>
                            <ul class="level3-popup">
                                <li><a href="/pc-portable.html"><span class="level3-name">PC Portable</span></a></li>
                                <li><a href="/pc-gamer.html"><span class="level3-name">PC Gamer</span></a></li>
                            </ul>
                        </li>
                        <li class="level2">
                            <div class="title_normal"><a href="/tablettes.html">Tablettes</a></div>
                        </li>
                    </ul>
                    <div class="col">
                        <div class="title_normal"><a href="/impression.html">Impression</a></div>
                        <ul class="level3-popup">
                            <li><a href="/imprimantes.html"><span class="level3-name">Imprimantes</span></a></li>
                            <li><a href="/meilleures-ventes.html"><span class="level3-name">Meilleures ventes</span></a></li>
                        </ul>
                        <div class="title_normal"><a href="/scanners.html">Scanners</a></div>
                        <div class="title_normal"><a href="/promotions.html">Promotions</a></div>
                    </div>
                </li>
            </ul>
            """;

        var result = MytekScraperService.ParseCategoryTree(html);

        Assert.Equal(9, result.AllCategories.Count);
        Assert.Equal(
            [
                "https://www.mytek.tn/tablettes.html",
                "https://www.mytek.tn/scanners.html",
                "https://www.mytek.tn/pc-portable.html",
                "https://www.mytek.tn/pc-gamer.html",
                "https://www.mytek.tn/imprimantes.html"
            ],
            result.CrawlCategories.Select(c => c.Url));
    }

    [Fact]
    public void TunisiaNet_ParseCategoryTree_HandlesHeadersLinesChildlessHeadersStandaloneAndNonCatalog()
    {
        const string html = """
            <div class="menu-vertical">
                <ul class="menu-content top-menu">
                    <li class="level-1 parent">
                        <div class="icon-drop-mobile"><span>Informatique</span></div>
                        <div class="wb-sub-menu">
                            <ul class="ul-column">
                                <li class="menu-item item-header">
                                    <a href="https://www.tunisianet.com.tn/702-ordinateur-portable">Ordinateur Portable</a>
                                </li>
                                <li class="menu-item item-line">
                                    <a href="https://www.tunisianet.com.tn/301-pc-portable-tunisie">Pc Portable</a>
                                </li>
                                <li class="menu-item item-line">
                                    <a href="https://www.tunisianet.com.tn/681-pc-portable-gamer">Pc Portable Gamer</a>
                                </li>
                                <li class="menu-item item-header">
                                    <a href="https://www.tunisianet.com.tn/900-promotions">Promotions</a>
                                </li>
                                <li class="menu-item item-line">
                                    <a href="https://www.tunisianet.com.tn/901-nouveautes">Nouveautés</a>
                                </li>
                            </ul>
                        </div>
                    </li>
                    <li class="level-1 parent">
                        <div class="icon-drop-mobile"><span>Mobilités &amp; Loisirs</span></div>
                        <div class="wb-sub-menu">
                            <ul class="ul-column">
                                <li class="menu-item item-header">
                                    <a href="https://www.tunisianet.com.tn/800-trottinettes">Trottinettes</a>
                                </li>
                            </ul>
                        </div>
                    </li>
                    <li class="level-1">
                        <div class="icon-drop-mobile">
                            <a href="https://www.tunisianet.com.tn/850-gaming">Gaming</a>
                        </div>
                    </li>
                </ul>
            </div>
            """;

        var result = TunisiaNetScraper.ParseCategoryTree(html);

        Assert.Equal(7, result.AllCategories.Count);
        Assert.Equal(
            [
                "https://www.tunisianet.com.tn/301-pc-portable-tunisie",
                "https://www.tunisianet.com.tn/681-pc-portable-gamer",
                "https://www.tunisianet.com.tn/800-trottinettes",
                "https://www.tunisianet.com.tn/850-gaming"
            ],
            result.CrawlCategories.Select(c => c.Url));
    }

    [Fact]
    public async Task Spacenet_ScrapeAsync_StoresAllCategoriesButFetchesOnlyLeafCatalogUrls()
    {
        const string menuHtml = """
            <div id="sp-vermegamenu">
                <ul class="level-1">
                    <li class="item-1">
                        <a href="/4-informatique" title="Informatique">Informatique</a>
                        <div class="dropdown-menu">
                            <ul class="level-2">
                                <li class="item-2">
                                    <a href="/18-ordinateurs" title="Ordinateurs">Ordinateurs</a>
                                    <div class="dropdown-menu">
                                        <ul class="level-3">
                                            <li class="item-3"><a href="/74-pc-portable" title="PC Portable">PC Portable</a></li>
                                        </ul>
                                    </div>
                                </li>
                                <li class="item-2"><a href="/999-promotions" title="Promotions">Promotions</a></li>
                            </ul>
                        </div>
                    </li>
                </ul>
            </div>
            """;

        var requestedUrls = new ConcurrentBag<string>();
        var clientFactory = CreateMockClientFactory("Spacenet", "https://spacenet.tn/", menuHtml, requestedUrls);
        var (ingestionMock, storedCategories) = CreateMockIngestionService("SPACENET");

        var scraper = new SpacenetScraperService(
            clientFactory,
            NullLogger<SpacenetScraperService>.Instance,
            ingestionMock.Object);

        await scraper.ScrapeAsync();

        Assert.Equal(4, storedCategories.Count);
        Assert.Equal(
            ["https://spacenet.tn/", "https://spacenet.tn/74-pc-portable"],
            requestedUrls.OrderBy(u => u, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Mytek_ScrapeAsync_StoresAllCategoriesButFetchesOnlyLeafCatalogUrls()
    {
        const string menuHtml = """
            <ul>
                <li class="rootverticalnav">
                    <span class="main-category-name"><em>Informatique</em></span>
                    <ul>
                        <li class="level2">
                            <div class="title_normal"><a href="/ordinateurs.html">Ordinateurs</a></div>
                            <ul class="level3-popup">
                                <li><a href="/pc-portable.html"><span class="level3-name">PC Portable</span></a></li>
                            </ul>
                        </li>
                        <li class="level2">
                            <div class="title_normal"><a href="/promotions.html">Promotions</a></div>
                        </li>
                    </ul>
                </li>
            </ul>
            """;

        var requestedUrls = new ConcurrentBag<string>();
        var clientFactory = CreateMockClientFactory("Mytek", "https://www.mytek.tn/", menuHtml, requestedUrls);
        var (ingestionMock, storedCategories) = CreateMockIngestionService("MYTEK");

        var scraper = new MytekScraperService(
            clientFactory,
            NullLogger<MytekScraperService>.Instance,
            ingestionMock.Object);

        await scraper.ScrapeAsync();

        Assert.Equal(3, storedCategories.Count);
        Assert.Equal(
            ["https://mytek.tn/", "https://www.mytek.tn/pc-portable.html"],
            requestedUrls.OrderBy(u => u, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TunisiaNet_ScrapeAsync_StoresAllCategoriesButFetchesOnlyLeafCatalogUrls()
    {
        const string menuHtml = """
            <div class="menu-vertical">
                <ul class="menu-content top-menu">
                    <li class="level-1 parent">
                        <div class="icon-drop-mobile"><span>Informatique</span></div>
                        <div class="wb-sub-menu">
                            <ul class="ul-column">
                                <li class="menu-item item-header">
                                    <a href="https://www.tunisianet.com.tn/702-ordinateur-portable">Ordinateur Portable</a>
                                </li>
                                <li class="menu-item item-line">
                                    <a href="https://www.tunisianet.com.tn/301-pc-portable-tunisie">Pc Portable</a>
                                </li>
                                <li class="menu-item item-header">
                                    <a href="https://www.tunisianet.com.tn/900-promotions">Promotions</a>
                                </li>
                            </ul>
                        </div>
                    </li>
                </ul>
            </div>
            """;

        var requestedUrls = new ConcurrentBag<string>();
        var clientFactory = CreateMockClientFactory("TunisiaNet", "https://www.tunisianet.com.tn/", menuHtml, requestedUrls);
        var (ingestionMock, storedCategories) = CreateMockIngestionService("TUNISIANET");

        var scraper = new TunisiaNetScraper(
            clientFactory,
            NullLogger<TunisiaNetScraper>.Instance,
            ingestionMock.Object);

        await scraper.ScrapeAsync();

        Assert.Equal(3, storedCategories.Count);
        Assert.Equal(
            ["https://www.tunisianet.com.tn/", "https://www.tunisianet.com.tn/301-pc-portable-tunisie"],
            requestedUrls.OrderBy(u => u, StringComparer.OrdinalIgnoreCase));
    }

    private static IHttpClientFactory CreateMockClientFactory(
        string clientName,
        string baseUrl,
        string menuHtml,
        ConcurrentBag<string> requestedUrls)
    {
        var handler = new RecordingHttpMessageHandler(request =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            requestedUrls.Add(url);

            var isHomePage = url.Equals(baseUrl, StringComparison.OrdinalIgnoreCase)
                || url.Equals("https://mytek.tn/", StringComparison.OrdinalIgnoreCase);
            var body = isHomePage ? menuHtml : "<html><body></body></html>";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/html")
            };
        });

        var client = new HttpClient(handler) { BaseAddress = new Uri(baseUrl) };
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient(clientName)).Returns(client);
        return factoryMock.Object;
    }

    private static (Mock<IProductIngestionService> mock, List<CategoryDto> storedCategories) CreateMockIngestionService(string retailerCode)
    {
        var storedCategories = new List<CategoryDto>();
        var mock = new Mock<IProductIngestionService>();

        mock.Setup(s => s.StartScrapeSessionAsync(retailerCode, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScrapeSession { Id = 1, RetailerId = 1, Status = ScrapeSessionStatus.Running });

        mock.Setup(s => s.StoreRetailerCategoriesAsync(retailerCode, It.IsAny<IEnumerable<CategoryDto>>(), It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<CategoryDto>, CancellationToken>((_, cats, _) => storedCategories.AddRange(cats))
            .Returns(Task.CompletedTask);

        mock.Setup(s => s.CompleteScrapeSessionAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        return (mock, storedCategories);
    }

    private sealed class RecordingHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public RecordingHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_responder(request));
        }
    }
}
