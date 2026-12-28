using HtmlAgilityPack;
using Hi_Trade.Models.DTOs;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Hi_Trade.Services;

public sealed class TunisiaNetScraper : IWebScraper
{
    private const string ClientName = "TunisiaNet";
    private const int MaxDegreeOfParallelism = 3;
    private static readonly Uri TunisiaNetBaseUri = new("https://www.tunisianet.com.tn/");
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<TunisiaNetScraper> _logger;
    private readonly IProductIngestionService _ingestionService;

    public TunisiaNetScraper(
        IHttpClientFactory httpClientFactory,
        ILogger<TunisiaNetScraper> logger,
        IProductIngestionService ingestionService)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _ingestionService = ingestionService;
    }

    public string ProviderName => "TunisiaNet";

    public async Task<int> ScrapeAsync(CancellationToken cancellationToken = default)
    {
        var session = await _ingestionService.StartScrapeSessionAsync("TUNISIANET", cancellationToken);
        var totalIngested = 0;

        try
        {
            var categoryTree = await GetCategoryTreeAsync(cancellationToken);
            await _ingestionService.StoreRetailerCategoriesAsync("TUNISIANET", categoryTree.AllCategories, cancellationToken);

            _logger.LogInformation(
                "TunisiaNet discovered {TotalCategories} categories; crawling {LeafCategories} leaf catalog categories.",
                categoryTree.AllCategories.Count,
                categoryTree.CrawlCategories.Count);

            var processedReferences = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            var failedCategories = 0;

            await Parallel.ForEachAsync(
                categoryTree.CrawlCategories,
                new ParallelOptions { MaxDegreeOfParallelism = MaxDegreeOfParallelism, CancellationToken = cancellationToken },
                async (category, ct) =>
                {
                    await ScrapeCategoryAsync(
                        category,
                        processedReferences,
                        count => Interlocked.Add(ref totalIngested, count),
                        () => Interlocked.Increment(ref failedCategories),
                        ct);
                });

            if (failedCategories == 0)
            {
                await _ingestionService.DeactivateStaleListingsAsync("TUNISIANET", session.StartedAt, totalIngested, cancellationToken);
            }
            else
            {
                _logger.LogWarning(
                    "Skipping TunisiaNet stale listing deactivation because {FailedCategories} categories failed to fetch.",
                    failedCategories);
            }

            _logger.LogInformation(
                "TunisiaNet scraping completed. Stored {CategoryCount} categories and ingested {ProductCount} unique products.",
                categoryTree.AllCategories.Count,
                totalIngested);

            await _ingestionService.CompleteScrapeSessionAsync(session.Id, totalIngested, 0, 0, 0, null, cancellationToken);
            return totalIngested;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Error scraping and storing TunisiaNet products.");
            await _ingestionService.CompleteScrapeSessionAsync(session.Id, totalIngested, 0, 0, 0, exception.Message, cancellationToken);
            return totalIngested;
        }
    }

    public async Task<IEnumerable<CategoryDto>> GetCategoriesAsync(CancellationToken cancellationToken = default)
    {
        return (await GetCategoryTreeAsync(cancellationToken)).AllCategories;
    }

    private async Task<CategoryParseResult> GetCategoryTreeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _httpClientFactory.CreateClient(ClientName);
            using var response = await client.GetAsync("/", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            var html = await response.Content.ReadAsStringAsync(cancellationToken);
            return ParseCategoryTree(html);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Could not retrieve or parse the TunisiaNet menu.");
            throw;
        }
    }

    internal static IReadOnlyList<CategoryDto> ParseCategories(string html) =>
        ParseCategoryTree(html).AllCategories;

    internal static CategoryParseResult ParseCategoryTree(string html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);

        var menu = document.DocumentNode.SelectSingleNode(
            "//div[contains(concat(' ', normalize-space(@class), ' '), ' menu-vertical ')]");
        if (menu is null)
        {
            return new CategoryParseResult([], []);
        }

        var parsed = new List<ParsedCategory>();
        var topLevelItems = menu.SelectNodes(
            "./ul[contains(concat(' ', normalize-space(@class), ' '), ' menu-content ')]/li[contains(concat(' ', normalize-space(@class), ' '), ' level-1 ')]")
            ?? Enumerable.Empty<HtmlNode>();

        foreach (var item in topLevelItems)
        {
            var menuLabel = CleanText(item.SelectSingleNode(
                "./div[contains(concat(' ', normalize-space(@class), ' '), ' icon-drop-mobile ')]")?.InnerText);
            if (string.IsNullOrWhiteSpace(menuLabel))
            {
                continue;
            }

            var subMenu = item.SelectSingleNode(
                "./div[contains(concat(' ', normalize-space(@class), ' '), ' wb-sub-menu ')]");
            var visitedLinks = new HashSet<HtmlNode>();
            var foundChild = false;

            if (subMenu is not null)
            {
                var columns = subMenu.SelectNodes(
                    ".//ul[./li[contains(concat(' ', normalize-space(@class), ' '), ' item-header ') or contains(concat(' ', normalize-space(@class), ' '), ' item-line ')]]")
                    ?? Enumerable.Empty<HtmlNode>();

                foreach (var column in columns)
                {
                    int? currentHeaderIndex = null;
                    string? currentHeaderUrl = null;

                    var listItems = column.SelectNodes("./li") ?? Enumerable.Empty<HtmlNode>();
                    foreach (var li in listItems)
                    {
                        if (HasClass(li, "item-header"))
                        {
                            currentHeaderIndex = null;
                            currentHeaderUrl = null;

                            var link = li.SelectSingleNode(".//a[@href]");
                            if (link is null)
                            {
                                continue;
                            }

                            visitedLinks.Add(link);
                            var dto = TryCreateCategory(menuLabel, CleanText(link.InnerText), link.GetAttributeValue("href", string.Empty));
                            if (dto is not null)
                            {
                                parsed.Add(new ParsedCategory(dto, IsLeaf: true));
                                currentHeaderIndex = parsed.Count - 1;
                                currentHeaderUrl = dto.Url;
                                foundChild = true;
                            }
                        }
                        else if (HasClass(li, "item-line"))
                        {
                            var lineLinks = li.SelectNodes(".//a[@href]") ?? Enumerable.Empty<HtmlNode>();
                            foreach (var link in lineLinks)
                            {
                                visitedLinks.Add(link);
                                var dto = TryCreateCategory(menuLabel, CleanText(link.InnerText), link.GetAttributeValue("href", string.Empty));
                                if (dto is null)
                                {
                                    continue;
                                }

                                parsed.Add(new ParsedCategory(dto, IsLeaf: true));
                                foundChild = true;

                                if (currentHeaderIndex.HasValue
                                    && !CategoryCrawlFilter.IsSameUrl(dto.Url, currentHeaderUrl)
                                    && !CategoryCrawlFilter.IsNonCatalogCategory(dto))
                                {
                                    parsed[currentHeaderIndex.Value] = parsed[currentHeaderIndex.Value] with { IsLeaf = false };
                                }
                            }
                        }
                        else
                        {
                            currentHeaderIndex = null;
                            currentHeaderUrl = null;

                            var otherLinks = li.SelectNodes(".//a[@href]") ?? Enumerable.Empty<HtmlNode>();
                            foreach (var link in otherLinks)
                            {
                                visitedLinks.Add(link);
                                var dto = TryCreateCategory(menuLabel, CleanText(link.InnerText), link.GetAttributeValue("href", string.Empty));
                                if (dto is not null)
                                {
                                    parsed.Add(new ParsedCategory(dto, IsLeaf: true));
                                    foundChild = true;
                                }
                            }
                        }
                    }
                }

                var remainingLinks = subMenu.SelectNodes(".//a[@href]") ?? Enumerable.Empty<HtmlNode>();
                foreach (var link in remainingLinks)
                {
                    if (!visitedLinks.Add(link))
                    {
                        continue;
                    }

                    var dto = TryCreateCategory(menuLabel, CleanText(link.InnerText), link.GetAttributeValue("href", string.Empty));
                    if (dto is not null)
                    {
                        parsed.Add(new ParsedCategory(dto, IsLeaf: true));
                        foundChild = true;
                    }
                }
            }

            if (!foundChild)
            {
                var standaloneLink = item.SelectSingleNode(
                    "./div[contains(concat(' ', normalize-space(@class), ' '), ' icon-drop-mobile ')]//a[@href]");
                var dto = TryCreateCategory(menuLabel, menuLabel, standaloneLink?.GetAttributeValue("href", string.Empty));
                if (dto is not null)
                {
                    parsed.Add(new ParsedCategory(dto, IsLeaf: true));
                }
            }
        }

        var allCategories = parsed
            .Select(p => p.Category)
            .DistinctBy(category => category.Url, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var crawlCategories = CategoryCrawlFilter.SelectCrawlCategories(parsed);

        return new CategoryParseResult(allCategories, crawlCategories);
    }

    private static bool HasClass(HtmlNode node, string className)
    {
        var classAttr = node.GetAttributeValue("class", string.Empty);
        if (string.IsNullOrWhiteSpace(classAttr))
        {
            return false;
        }

        foreach (var token in classAttr.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Equals(className, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private async Task ScrapeCategoryAsync(
        CategoryDto category,
        ConcurrentDictionary<string, byte> processedReferences,
        Action<int> onProductsIngested,
        Action onCategoryFailed,
        CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(ClientName);
        var pageUrl = category.Url;
        var visitedPages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (!string.IsNullOrWhiteSpace(pageUrl) && visitedPages.Add(pageUrl))
        {
            string html;
            try
            {
                using var response = await client.GetAsync(pageUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning(
                        "Failed to fetch TunisiaNet category page {PageUrl}. Status code: {StatusCode}",
                        pageUrl,
                        response.StatusCode);
                    onCategoryFailed();
                    return;
                }

                html = await response.Content.ReadAsStringAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Failed to fetch TunisiaNet category page {PageUrl}", pageUrl);
                onCategoryFailed();
                return;
            }

            var document = new HtmlDocument();
            document.LoadHtml(html);

            var productCards = document.DocumentNode.SelectNodes(
                "//div[contains(concat(' ', normalize-space(@class), ' '), ' products ') and " +
                "contains(concat(' ', normalize-space(@class), ' '), ' wb-product-list ')]" +
                "//div[contains(concat(' ', normalize-space(@class), ' '), ' item-product ')]")
                ?? Enumerable.Empty<HtmlNode>();

            var pageItems = new List<ScrapedProductItem>();
            foreach (var card in productCards)
            {
                var item = ParseProduct(card, category);
                if (item is not null && processedReferences.TryAdd(item.RetailerSku, 0))
                {
                    pageItems.Add(item);
                }
            }

            if (pageItems.Count > 0)
            {
                var ingestedCount = await _ingestionService.IngestBatchAsync(pageItems, cancellationToken);
                onProductsIngested(ingestedCount);
            }

            pageUrl = GetNextPageUrl(document);
        }
    }

    private static ScrapedProductItem? ParseProduct(HtmlNode card, CategoryDto category)
    {
        var article = card.SelectSingleNode(".//article[contains(concat(' ', normalize-space(@class), ' '), ' product-miniature ')]");
        var productId = article?.GetAttributeValue("data-id-product", string.Empty) ?? string.Empty;
        var reference = CleanText(card.SelectSingleNode(".//*[contains(concat(' ', normalize-space(@class), ' '), ' product-reference ')]")?.InnerText)
            .Trim('[', ']');
        var titleLink = card.SelectSingleNode(
            ".//h2[contains(concat(' ', normalize-space(@class), ' '), ' product-title ')]//a[@href]");
        var image = card.SelectSingleNode(
            ".//a[contains(concat(' ', normalize-space(@class), ' '), ' product-thumbnail ')]//img[contains(concat(' ', normalize-space(@class), ' '), ' thumbnail-img ')]");

        if (string.IsNullOrWhiteSpace(productId) || string.IsNullOrWhiteSpace(reference) || titleLink is null)
        {
            return null;
        }

        var priceNode = card.SelectSingleNode(".//span[contains(concat(' ', normalize-space(@class), ' '), ' price ')]");
        var regularPriceNode = card.SelectSingleNode(".//span[contains(concat(' ', normalize-space(@class), ' '), ' regular-price ')]");

        var description = CleanText(card.SelectSingleNode(
            ".//*[contains(concat(' ', normalize-space(@class), ' '), ' descrip ')]")?.InnerText);
        var manufacturer = CleanText(card.SelectSingleNode(
            ".//*[contains(concat(' ', normalize-space(@class), ' '), ' manufacturer-logo ')]")?.GetAttributeValue("alt", string.Empty));

        var finalPrice = PriceParser.Parse(priceNode?.InnerText);
        var regularPrice = regularPriceNode != null ? PriceParser.Parse(regularPriceNode.InnerText) : finalPrice;
        if (regularPrice <= 0 || regularPrice < finalPrice) regularPrice = finalPrice;

        var isInStock = card.SelectSingleNode(".//*[contains(concat(' ', normalize-space(@class), ' '), ' in-stock ')]") is not null;
        var ean = CleanText(article?.GetAttributeValue("data-ean", string.Empty));
        if (string.IsNullOrWhiteSpace(ean))
        {
            ean = CleanText(card.SelectSingleNode(".//*[@itemprop='gtin13' or @itemprop='gtin']")?.GetAttributeValue("content", string.Empty));
        }

        return new ScrapedProductItem
        {
            RetailerCode = "TUNISIANET",
            RetailerProductId = productId,
            RetailerSku = reference,
            Ean = string.IsNullOrWhiteSpace(ean) ? null : ean,
            Title = CleanText(titleLink.InnerText),
            ProductUrl = ToAbsoluteUrl(titleLink.GetAttributeValue("href", string.Empty)),
            ImageUrl = ToAbsoluteUrl(image?.GetAttributeValue("src", string.Empty)),
            RegularPrice = regularPrice,
            FinalPrice = finalPrice,
            IsInStock = isInStock,
            StockStatusText = isInStock ? "En stock" : "Hors stock",
            Manufacturer = manufacturer,
            Description = description,
            RawCategory = category.Title,
            CategoryUrl = category.Url
        };
    }

    private static string? GetNextPageUrl(HtmlDocument document)
    {
        var nextLink = document.DocumentNode.SelectSingleNode(
            "//*[contains(concat(' ', normalize-space(@class), ' '), ' pagination ')]//a[@rel='next' and @href]");
        return nextLink is null ? null : ToAbsoluteUrl(nextLink.GetAttributeValue("href", string.Empty));
    }

    private static CategoryDto? TryCreateCategory(string parentCategory, string title, string? url)
    {
        if (string.IsNullOrWhiteSpace(title) || !CategoryCrawlFilter.IsValidCategoryUrl(url))
        {
            return null;
        }

        return new CategoryDto(parentCategory, title, new Uri(TunisiaNetBaseUri, url!).AbsoluteUri);
    }

    private static string ToAbsoluteUrl(string? url) =>
        string.IsNullOrWhiteSpace(url) ? string.Empty : new Uri(TunisiaNetBaseUri, url).AbsoluteUri;

    private static string CleanText(string? value) => HtmlEntity.DeEntitize(value ?? string.Empty).Trim();
}

