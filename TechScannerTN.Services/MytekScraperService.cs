using Hi_Trade.Models.DTOs;
using HtmlAgilityPack;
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

public sealed class MytekScraperService : IMytekScraperService, IWebScraper
{
    private const string ClientName = "Mytek";
    private const int MaxDegreeOfParallelism = 3;
    private static readonly Uri MytekBaseUri = new("https://www.mytek.tn/");
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<MytekScraperService> _logger;
    private readonly IProductIngestionService _ingestionService;

    public string ProviderName { get; } = "MyTek";

    public MytekScraperService(
        IHttpClientFactory httpClientFactory,
        ILogger<MytekScraperService> logger,
        IProductIngestionService ingestionService)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _ingestionService = ingestionService;
    }

    public async Task<int> ScrapeAsync(CancellationToken cancellationToken = default)
    {
        var session = await _ingestionService.StartScrapeSessionAsync("MYTEK", cancellationToken);
        var totalIngested = 0;

        try
        {
            var categoryTree = await GetCategoryTreeAsync(cancellationToken);
            await _ingestionService.StoreRetailerCategoriesAsync("MYTEK", categoryTree.AllCategories, cancellationToken);

            _logger.LogInformation(
                "Mytek discovered {TotalCategories} categories; crawling {LeafCategories} leaf catalog categories.",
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
                await _ingestionService.DeactivateStaleListingsAsync("MYTEK", session.StartedAt, totalIngested, cancellationToken);
            }
            else
            {
                _logger.LogWarning(
                    "Skipping Mytek stale listing deactivation because {FailedCategories} categories failed to fetch.",
                    failedCategories);
            }

            _logger.LogInformation("Mytek scraping completed. Ingested {ProductCount} unique products.", totalIngested);
            await _ingestionService.CompleteScrapeSessionAsync(session.Id, totalIngested, 0, 0, 0, null, cancellationToken);
            return totalIngested;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Error scraping Mytek categories and products.");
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
            using var response = await client.GetAsync("https://mytek.tn", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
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
            _logger.LogError(exception, "Could not retrieve the Mytek menu.");
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Could not parse the Mytek menu.");
            throw new InvalidOperationException("The Mytek menu could not be parsed.", exception);
        }
    }

    internal static IReadOnlyList<CategoryDto> ParseCategories(string html) =>
        ParseCategoryTree(html).AllCategories;

    internal static CategoryParseResult ParseCategoryTree(string html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);

        var parsed = new List<ParsedCategory>();
        var roots = document.DocumentNode.SelectNodes(
            "//li[contains(concat(' ', normalize-space(@class), ' '), ' rootverticalnav ')]")
            ?? Enumerable.Empty<HtmlNode>();

        foreach (var root in roots)
        {
            var parentCategory = CleanText(root.SelectSingleNode(
                ".//span[contains(concat(' ', normalize-space(@class), ' '), ' main-category-name ')]/em")?.InnerText);

            if (string.IsNullOrWhiteSpace(parentCategory))
            {
                continue;
            }

            var titleDivs = root.SelectNodes(
                ".//div[contains(concat(' ', normalize-space(@class), ' '), ' title_normal ')]")
                ?? Enumerable.Empty<HtmlNode>();

            foreach (var titleDiv in titleDivs)
            {
                var links = titleDiv.SelectNodes(".//a[@href]") ?? Enumerable.Empty<HtmlNode>();
                var titleDtos = new List<CategoryDto>();
                var titleUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var link in links)
                {
                    var dto = TryCreateCategory(parentCategory, CleanText(link.InnerText), link.GetAttributeValue("href", string.Empty));
                    if (dto is null)
                    {
                        continue;
                    }

                    titleDtos.Add(dto);
                    if (!string.IsNullOrWhiteSpace(dto.Url))
                    {
                        titleUrls.Add(dto.Url);
                    }
                }

                if (titleDtos.Count == 0)
                {
                    continue;
                }

                var hasCatalogLevelThreeChildren = HasCatalogLevelThreeChildren(titleDiv, root, parentCategory, titleUrls);
                foreach (var dto in titleDtos)
                {
                    parsed.Add(new ParsedCategory(dto, IsLeaf: !hasCatalogLevelThreeChildren));
                }
            }

            var levelThreeItems = root.SelectNodes(
                ".//ul[contains(concat(' ', normalize-space(@class), ' '), ' level3-popup ')]//span[contains(concat(' ', normalize-space(@class), ' '), ' level3-name ')]")
                ?? Enumerable.Empty<HtmlNode>();

            foreach (var item in levelThreeItems)
            {
                var dto = CreateLevelThreeCategory(item, parentCategory);
                if (dto is not null)
                {
                    parsed.Add(new ParsedCategory(dto, IsLeaf: true));
                }
            }
        }

        var allCategories = parsed
            .Select(p => p.Category)
            .DistinctBy(category => new { category.ParentCategory, category.Title, category.Url })
            .ToArray();

        var crawlCategories = CategoryCrawlFilter.SelectCrawlCategories(parsed);

        return new CategoryParseResult(allCategories, crawlCategories);
    }

    private static bool HasCatalogLevelThreeChildren(
        HtmlNode titleDiv,
        HtmlNode root,
        string parentCategory,
        HashSet<string> titleUrls)
    {
        var container = titleDiv;
        while (container.ParentNode is not null
            && container.ParentNode != root
            && CountTitleNormalNodes(container.ParentNode) == 1)
        {
            container = container.ParentNode;
        }

        var descendantPopups = container.SelectNodes(
            ".//ul[contains(concat(' ', normalize-space(@class), ' '), ' level3-popup ')]");
        if (PopupNodesContainCatalogChild(descendantPopups, parentCategory, titleUrls))
        {
            return true;
        }

        for (var sibling = container.NextSibling; sibling is not null; sibling = sibling.NextSibling)
        {
            if (sibling.NodeType != HtmlNodeType.Element)
            {
                continue;
            }

            if (HasClass(sibling, "title_normal")
                || sibling.SelectSingleNode(".//div[contains(concat(' ', normalize-space(@class), ' '), ' title_normal ')]") is not null)
            {
                break;
            }

            if (sibling.Name.Equals("ul", StringComparison.OrdinalIgnoreCase) && HasClass(sibling, "level3-popup"))
            {
                if (PopupNodesContainCatalogChild([sibling], parentCategory, titleUrls))
                {
                    return true;
                }
            }
            else
            {
                var siblingPopups = sibling.SelectNodes(
                    ".//ul[contains(concat(' ', normalize-space(@class), ' '), ' level3-popup ')]");
                if (PopupNodesContainCatalogChild(siblingPopups, parentCategory, titleUrls))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool PopupNodesContainCatalogChild(
        IEnumerable<HtmlNode>? popupNodes,
        string parentCategory,
        HashSet<string> titleUrls)
    {
        if (popupNodes is null)
        {
            return false;
        }

        foreach (var popup in popupNodes)
        {
            var levelThreeItems = popup.SelectNodes(
                ".//span[contains(concat(' ', normalize-space(@class), ' '), ' level3-name ')]");
            if (levelThreeItems is null)
            {
                continue;
            }

            foreach (var item in levelThreeItems)
            {
                var dto = CreateLevelThreeCategory(item, parentCategory);
                if (dto is null || string.IsNullOrWhiteSpace(dto.Url))
                {
                    continue;
                }

                if (titleUrls.Any(titleUrl => CategoryCrawlFilter.IsSameUrl(dto.Url, titleUrl)))
                {
                    continue;
                }

                if (!CategoryCrawlFilter.IsNonCatalogCategory(dto))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static CategoryDto? CreateLevelThreeCategory(HtmlNode item, string parentCategory)
    {
        var link = item.Ancestors("a").FirstOrDefault(node => node.Attributes["href"] is not null)
            ?? item.SelectSingleNode("ancestor::li[1]//a[@href]");

        return TryCreateCategory(parentCategory, CleanText(item.InnerText), link?.GetAttributeValue("href", string.Empty));
    }

    private static int CountTitleNormalNodes(HtmlNode node) =>
        node.SelectNodes(".//div[contains(concat(' ', normalize-space(@class), ' '), ' title_normal ')]")?.Count ?? 0;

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
            string? html;
            try
            {
                using var response = await client.GetAsync(pageUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogError(
                        "Failed to fetch Mytek category page {PageUrl}. Status code: {StatusCode}",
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
                _logger.LogWarning(exception, "Failed to fetch Mytek category page {PageUrl}", pageUrl);
                onCategoryFailed();
                return;
            }

            var document = new HtmlDocument();
            document.LoadHtml(html);

            var pageItems = new List<ScrapedProductItem>();
            foreach (var card in document.DocumentNode.SelectNodes("//div[@data-id]") ?? Enumerable.Empty<HtmlNode>())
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
        var productId = card.GetAttributeValue("data-id", string.Empty);
        var reference = card.GetAttributeValue("data-sku", string.Empty);

        var link = card.SelectSingleNode(".//a[@href]");

        reference = FirstNonEmpty(
            reference,
            card.GetAttributeValue("data-product-sku", string.Empty),
            link?.GetAttributeValue("data-product-sku", string.Empty));

        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        var title = FirstNonEmpty(
            card.GetAttributeValue("data-name", string.Empty),
            link?.InnerText);

        var productUrl = FirstNonEmpty(
            card.GetAttributeValue("data-url", string.Empty),
            link?.GetAttributeValue("href", string.Empty));

        var imageUrl = card.GetAttributeValue("data-image", string.Empty);
        var erpStock = card.GetAttributeValue("data-erpstock", string.Empty);
        var manufacturer = card.GetAttributeValue("data-manufacturer", string.Empty);
        var description = card.GetAttributeValue("data-description", string.Empty);

        var priceStr = card.GetAttributeValue("data-price", string.Empty);
        var finalPriceStr = card.GetAttributeValue("data-final-price", string.Empty);

        if (string.IsNullOrWhiteSpace(finalPriceStr))
        {
            var priceNode = card.SelectSingleNode(".//*[@data-price-amount]")
                ?? card.SelectSingleNode(".//*[@itemprop='price']");

            finalPriceStr = priceNode?.GetAttributeValue("data-price-amount", string.Empty);

            if (string.IsNullOrWhiteSpace(finalPriceStr))
            {
                finalPriceStr = priceNode?.InnerText;
            }
        }

        var stockClass = card.SelectSingleNode(
            ".//*[contains(concat(' ', normalize-space(@class), ' '), ' stock ')]")
            ?.GetAttributeValue("class", string.Empty) ?? string.Empty;

        var isInStock =
            !stockClass.Contains("unavailable", StringComparison.OrdinalIgnoreCase)
            && !stockClass.Contains("out-of-stock", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(erpStock))
        {
            isInStock = !erpStock.Equals("Rupture de stock", StringComparison.OrdinalIgnoreCase)
                && !erpStock.Equals("Out of stock", StringComparison.OrdinalIgnoreCase)
                && !erpStock.Equals("Indisponible", StringComparison.OrdinalIgnoreCase);
        }

        var regularPrice = PriceParser.Parse(priceStr);
        var finalPrice = PriceParser.Parse(finalPriceStr);
        var ean = FirstNonEmpty(
            card.GetAttributeValue("data-ean", string.Empty),
            card.GetAttributeValue("data-gtin", string.Empty),
            card.SelectSingleNode(".//*[@itemprop='gtin13' or @itemprop='gtin']")?.GetAttributeValue("content", string.Empty));

        return new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerProductId = CleanText(productId),
            RetailerSku = CleanText(reference),
            Ean = string.IsNullOrWhiteSpace(ean) ? null : CleanText(ean),
            Title = CleanText(title),
            ProductUrl = ToAbsoluteUrl(productUrl),
            ImageUrl = ToAbsoluteUrl(imageUrl),
            RegularPrice = regularPrice > 0 && regularPrice >= finalPrice ? regularPrice : finalPrice,
            FinalPrice = finalPrice,
            IsInStock = isInStock,
            StockStatusText = CleanText(erpStock),
            Manufacturer = CleanText(manufacturer),
            Description = CleanText(description),
            RawCategory = category.Title,
            CategoryUrl = category.Url
        };
    }

    private static string? GetNextPageUrl(HtmlDocument document)
    {
        var next = document.DocumentNode.SelectSingleNode(
            "//a[contains(concat(' ', normalize-space(@class), ' '), ' action ') and contains(concat(' ', normalize-space(@class), ' '), ' next ')][@href]");

        return next is null ? null : ToAbsoluteUrl(next.GetAttributeValue("href", string.Empty));
    }

    private static string ToAbsoluteUrl(string? url) =>
        string.IsNullOrWhiteSpace(url) ? string.Empty : new Uri(MytekBaseUri, url).AbsoluteUri;

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

    private static CategoryDto? TryCreateCategory(string parentCategory, string title, string? url)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        return new CategoryDto(
            parentCategory,
            title,
            CategoryCrawlFilter.IsValidCategoryUrl(url) ? ToAbsoluteUrl(url) : string.Empty);
    }

    private static string CleanText(string? value) => HtmlEntity.DeEntitize(value ?? string.Empty).Trim();
}

