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

public sealed class SpacenetScraperService : IWebScraper
{
    private const string ClientName = "Spacenet";
    private const int MaxDegreeOfParallelism = 3;
    private static readonly Uri SpacenetBaseUri = new("https://spacenet.tn/");

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<SpacenetScraperService> _logger;
    private readonly IProductIngestionService _ingestionService;

    public string ProviderName { get; } = "SpaceNet";

    public SpacenetScraperService(
        IHttpClientFactory httpClientFactory,
        ILogger<SpacenetScraperService> logger,
        IProductIngestionService ingestionService)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _ingestionService = ingestionService;
    }

    public async Task<int> ScrapeAsync(CancellationToken cancellationToken = default)
    {
        var session = await _ingestionService.StartScrapeSessionAsync("SPACENET", cancellationToken);
        var totalIngested = 0;

        try
        {
            var categoryTree = await GetCategoryTreeAsync(cancellationToken);
            await _ingestionService.StoreRetailerCategoriesAsync("SPACENET", categoryTree.AllCategories, cancellationToken);

            _logger.LogInformation(
                "Spacenet discovered {TotalCategories} categories; crawling {LeafCategories} leaf catalog categories.",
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
                await _ingestionService.DeactivateStaleListingsAsync("SPACENET", session.StartedAt, totalIngested, cancellationToken);
            }
            else
            {
                _logger.LogWarning(
                    "Skipping Spacenet stale listing deactivation because {FailedCategories} categories failed to fetch.",
                    failedCategories);
            }

            _logger.LogInformation("Spacenet scraping completed. Ingested {ProductCount} unique products.", totalIngested);
            await _ingestionService.CompleteScrapeSessionAsync(session.Id, totalIngested, 0, 0, 0, null, cancellationToken);
            return totalIngested;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Error scraping Spacenet categories and products.");
            await _ingestionService.CompleteScrapeSessionAsync(session.Id, totalIngested, 0, 0, 0, exception.Message, cancellationToken);
            return totalIngested;
        }
    }

    public async Task<IEnumerable<CategoryDto>> GetCategoriesAsync(
        CancellationToken cancellationToken = default)
    {
        return (await GetCategoryTreeAsync(cancellationToken)).AllCategories;
    }

    private async Task<CategoryParseResult> GetCategoryTreeAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _httpClientFactory.CreateClient(ClientName);
            using var response = await client.GetAsync("https://spacenet.tn/", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            var html = await response.Content.ReadAsStringAsync(cancellationToken);
            return ParseCategoryTree(html);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException exception)
        {
            _logger.LogError(exception, "Could not retrieve the Spacenet menu.");
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Could not parse the Spacenet menu.");
            throw new InvalidOperationException("The Spacenet menu could not be parsed.", exception);
        }
    }

    internal static IReadOnlyList<CategoryDto> ParseCategories(string html) =>
        ParseCategoryTree(html).AllCategories;

    internal static CategoryParseResult ParseCategoryTree(string html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);

        var parsed = new List<ParsedCategory>();
        var menuNode = document.DocumentNode.SelectSingleNode("//div[@id='sp-vermegamenu' or contains(@class,'sp-vermegamenu')]");
        if (menuNode == null)
            return new CategoryParseResult([], []);

        var topLevelItems = menuNode.SelectNodes(".//li[contains(@class,'item-1')]")
            ?? Enumerable.Empty<HtmlNode>();

        foreach (var topItem in topLevelItems)
        {
            var parentLink = topItem.SelectSingleNode("./a") ?? topItem.SelectSingleNode(".//a");
            if (parentLink == null)
                continue;

            var parentCategory = ExtractTitle(parentLink);
            var parentUrl = parentLink.GetAttributeValue("href", string.Empty);
            var parentDto = TryCreateCategory(string.Empty, parentCategory, parentUrl);

            var topChildren = new List<ParsedCategory>();
            var topItemHasCatalogChild = false;

            var subItems = topItem.SelectNodes(".//ul[contains(@class,'level-2')]/li[contains(@class,'item-2')]")
                ?? topItem.SelectNodes(".//div[contains(@class,'dropdown-menu')]//li[contains(@class,'cat-child')]")
                ?? Enumerable.Empty<HtmlNode>();

            foreach (var subItem in subItems)
            {
                var subLink = subItem.SelectSingleNode("./a") ?? subItem.SelectSingleNode(".//a");
                if (subLink == null)
                    continue;

                var subTitle = ExtractTitle(subLink);
                var subUrl = subLink.GetAttributeValue("href", string.Empty);
                var subDto = TryCreateCategory(parentCategory, subTitle, subUrl);

                var thirdParsed = new List<ParsedCategory>();
                var subHasCatalogChild = false;

                var thirdLevelItems = subItem.SelectNodes(".//ul[contains(@class,'level-3')]//li[contains(@class,'item-3')]//a[@href]")
                    ?? Enumerable.Empty<HtmlNode>();

                foreach (var thirdLink in thirdLevelItems)
                {
                    var thirdTitle = ExtractTitle(thirdLink);
                    var thirdUrl = thirdLink.GetAttributeValue("href", string.Empty);
                    var thirdDto = TryCreateCategory(subTitle, thirdTitle, thirdUrl);

                    if (thirdDto is null)
                    {
                        continue;
                    }

                    thirdParsed.Add(new ParsedCategory(thirdDto, IsLeaf: true));

                    if (!CategoryCrawlFilter.IsSameUrl(thirdDto.Url, subDto?.Url)
                        && !CategoryCrawlFilter.IsNonCatalogCategory(thirdDto))
                    {
                        subHasCatalogChild = true;
                        topItemHasCatalogChild = true;
                    }
                }

                if (subDto is not null)
                {
                    topChildren.Add(new ParsedCategory(subDto, IsLeaf: !subHasCatalogChild));

                    if (!CategoryCrawlFilter.IsSameUrl(subDto.Url, parentDto?.Url)
                        && !CategoryCrawlFilter.IsNonCatalogCategory(subDto))
                    {
                        topItemHasCatalogChild = true;
                    }
                }

                topChildren.AddRange(thirdParsed);
            }

            if (parentDto is not null)
            {
                parsed.Add(new ParsedCategory(parentDto, IsLeaf: !topItemHasCatalogChild));
            }

            parsed.AddRange(topChildren);
        }

        var allCategories = parsed
            .Select(p => p.Category)
            .DistinctBy(c => c.Url, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var crawlCategories = CategoryCrawlFilter.SelectCrawlCategories(parsed);

        return new CategoryParseResult(allCategories, crawlCategories);
    }

    private static CategoryDto? TryCreateCategory(
        string parentCategory,
        string title,
        string? url)
    {
        if (string.IsNullOrWhiteSpace(title) || !CategoryCrawlFilter.IsValidCategoryUrl(url))
        {
            return null;
        }

        return new CategoryDto(
            parentCategory,
            title,
            ToAbsoluteUrl(url));
    }

    private static string ExtractTitle(HtmlNode linkNode)
    {
        var titleAttr = linkNode.GetAttributeValue("title", string.Empty);
        if (!string.IsNullOrWhiteSpace(titleAttr))
        {
            return CleanText(titleAttr);
        }

        var titleSpan = linkNode.SelectSingleNode(".//span[contains(@class,'sp_megamenu_title')]");
        if (titleSpan != null && !string.IsNullOrWhiteSpace(titleSpan.InnerText))
        {
            return CleanText(titleSpan.InnerText);
        }

        return CleanText(linkNode.InnerText);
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
            string? html;
            try
            {
                using var response = await client.GetAsync(pageUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogError(
                        "Failed to fetch Spacenet category page {PageUrl}. Status code: {StatusCode}",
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
                _logger.LogWarning(exception, "Failed to fetch Spacenet category page {PageUrl}", pageUrl);
                onCategoryFailed();
                return;
            }

            var document = new HtmlDocument();
            document.LoadHtml(html);

            var productNodes = document.DocumentNode.SelectNodes(
                "//div[contains(@class,'field-product-item') and contains(@class,'product-miniature')]")
                ?? Enumerable.Empty<HtmlNode>();

            var pageItems = new List<ScrapedProductItem>();
            foreach (var card in productNodes)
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
        var productId = card.GetAttributeValue("data-id-product", string.Empty);
        var referenceNode = card.SelectSingleNode(".//div[contains(@class,'product-reference')]//span");
        var reference = referenceNode?.InnerText?.Trim() ?? string.Empty;

        var titleNode = card.SelectSingleNode(".//h2[contains(@class,'product_name')]//a");
        var title = CleanText(titleNode?.InnerText);
        var productUrl = titleNode?.GetAttributeValue("href", string.Empty) ?? string.Empty;

        var imageNode = card.SelectSingleNode(".//a[contains(@class,'thumbnail')]//span[contains(@class,'cover_image')]//img");
        var imageUrl = imageNode?.GetAttributeValue("src", string.Empty) ?? string.Empty;

        var priceSpan = card.SelectSingleNode(".//div[contains(@class,'product-price-and-shipping')]//span[contains(@class,'price')]");
        var regularPriceSpan = card.SelectSingleNode(".//div[contains(@class,'product-price-and-shipping')]//span[contains(@class,'regular-price')]");

        decimal price = PriceParser.Parse(priceSpan?.InnerText);
        decimal regularPrice = PriceParser.Parse(regularPriceSpan?.InnerText);
        decimal finalPrice = price;
        if (regularPrice <= 0 || regularPrice < price)
        {
            regularPrice = price;
        }

        bool isInStock = true;
        var stockLabel = card.SelectSingleNode(".//div[contains(@class,'product-quantities')]//label");
        if (stockLabel != null)
        {
            string stockText = CleanText(stockLabel.InnerText);
            isInStock = stockText.Contains("En stock", StringComparison.OrdinalIgnoreCase);
        }

        var manufacturerNode = card.SelectSingleNode(".//div[contains(@class,'product-manufacturer')]//img");
        var manufacturer = manufacturerNode?.GetAttributeValue("alt", string.Empty) ?? string.Empty;

        var descriptionNode = card.SelectSingleNode(".//div[contains(@class,'decriptions-short')]");
        var description = CleanText(descriptionNode?.InnerText);

        var isSyntheticSku = false;
        if (string.IsNullOrWhiteSpace(reference))
        {
            reference = productId;
            isSyntheticSku = true;
        }

        if (string.IsNullOrWhiteSpace(reference) || string.IsNullOrWhiteSpace(title))
            return null;

        var ean = CleanText(card.GetAttributeValue("data-ean", string.Empty));
        if (string.IsNullOrWhiteSpace(ean))
        {
            ean = CleanText(card.SelectSingleNode(".//*[@itemprop='gtin13' or @itemprop='gtin']")?.GetAttributeValue("content", string.Empty));
        }

        return new ScrapedProductItem
        {
            RetailerCode = "SPACENET",
            RetailerProductId = CleanText(productId),
            RetailerSku = CleanText(reference),
            IsSyntheticSku = isSyntheticSku,
            Ean = string.IsNullOrWhiteSpace(ean) ? null : ean,
            Title = CleanText(title),
            ProductUrl = ToAbsoluteUrl(productUrl),
            ImageUrl = ToAbsoluteUrl(imageUrl),
            RegularPrice = regularPrice,
            FinalPrice = finalPrice,
            IsInStock = isInStock,
            StockStatusText = isInStock ? "En stock" : "Hors stock",
            Manufacturer = CleanText(manufacturer),
            Description = CleanText(description),
            RawCategory = category.Title,
            CategoryUrl = category.Url
        };
    }

    private static string? GetNextPageUrl(HtmlDocument document)
    {
        var nextLink = document.DocumentNode.SelectSingleNode(
            "//nav[contains(@class,'pagination')]//ul[contains(@class,'page-list')]//li//a[contains(@class,'next')][@href]");
        return nextLink?.GetAttributeValue("href", null);
    }

    private static string ToAbsoluteUrl(string? url) =>
        string.IsNullOrWhiteSpace(url) ? string.Empty : new Uri(SpacenetBaseUri, url).AbsoluteUri;

    private static string CleanText(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : Regex.Replace(HtmlEntity.DeEntitize(value), @"\s+", " ").Trim();
}