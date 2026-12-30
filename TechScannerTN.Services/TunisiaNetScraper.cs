using Hi_Trade.Models.DTOs;
using Hi_Trade.Services.Interfaces;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;

namespace Hi_Trade.Services;

public sealed class TunisiaNetScraper : BaseCatalogScraper
{
    private const string ClientName = "TunisiaNet";
    private static readonly Uri TunisiaNetBaseUri = new("https://www.tunisianet.com.tn/");

    public override string ProviderName => "TunisiaNet";
    protected override string RetailerCode => "TUNISIANET";
    protected override string HttpClientName => ClientName;
    protected override Uri BaseUri => TunisiaNetBaseUri;
    protected override string MenuUrl => "/";

    public TunisiaNetScraper(
        IHttpClientFactory httpClientFactory,
        ILogger<TunisiaNetScraper> logger,
        IProductIngestionService ingestionService,
        IOptions<ScraperOptions>? options = null,
        IScraperTaskMonitor? monitor = null)
        : base(httpClientFactory, logger, ingestionService, options, monitor)
    {
    }

    protected override CategoryParseResult ParseCategoryTreeCore(string html) => ParseCategoryTree(html);

    protected override IEnumerable<HtmlNode> SelectProductCards(HtmlDocument document) =>
        document.DocumentNode.SelectNodes(
            "//div[contains(concat(' ', normalize-space(@class), ' '), ' products ') and " +
            "contains(concat(' ', normalize-space(@class), ' '), ' wb-product-list ')]" +
            "//div[contains(concat(' ', normalize-space(@class), ' '), ' item-product ')]")
        ?? Enumerable.Empty<HtmlNode>();

    protected override ScrapedProductItem? ParseProduct(HtmlNode card, CategoryDto category) =>
        ParseProductCard(card, category);

    protected override string? GetNextPageUrl(HtmlDocument document) =>
        ParseNextPageUrl(document);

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
            var menuLabel = ScraperParsingHelpers.CleanText(item.SelectSingleNode(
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
                        if (ScraperParsingHelpers.HasClass(li, "item-header"))
                        {
                            currentHeaderIndex = null;
                            currentHeaderUrl = null;

                            var link = li.SelectSingleNode(".//a[@href]");
                            if (link is null)
                            {
                                continue;
                            }

                            visitedLinks.Add(link);
                            var dto = TryCreateCategory(
                                menuLabel,
                                ScraperParsingHelpers.CleanText(link.InnerText),
                                link.GetAttributeValue("href", string.Empty));
                            if (dto is not null)
                            {
                                parsed.Add(new ParsedCategory(dto, IsLeaf: true));
                                currentHeaderIndex = parsed.Count - 1;
                                currentHeaderUrl = dto.Url;
                                foundChild = true;
                            }
                        }
                        else if (ScraperParsingHelpers.HasClass(li, "item-line"))
                        {
                            var lineLinks = li.SelectNodes(".//a[@href]") ?? Enumerable.Empty<HtmlNode>();
                            foreach (var link in lineLinks)
                            {
                                visitedLinks.Add(link);
                                var dto = TryCreateCategory(
                                    menuLabel,
                                    ScraperParsingHelpers.CleanText(link.InnerText),
                                    link.GetAttributeValue("href", string.Empty));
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
                                var dto = TryCreateCategory(
                                    menuLabel,
                                    ScraperParsingHelpers.CleanText(link.InnerText),
                                    link.GetAttributeValue("href", string.Empty));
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

                    var dto = TryCreateCategory(
                        menuLabel,
                        ScraperParsingHelpers.CleanText(link.InnerText),
                        link.GetAttributeValue("href", string.Empty));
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

    internal static ScrapedProductItem? ParseProductCard(HtmlNode card, CategoryDto category)
    {
        var article = card.SelectSingleNode(".//article[contains(concat(' ', normalize-space(@class), ' '), ' product-miniature ')]");
        var productId = article?.GetAttributeValue("data-id-product", string.Empty) ?? string.Empty;
        var reference = ScraperParsingHelpers.CleanText(
            card.SelectSingleNode(".//*[contains(concat(' ', normalize-space(@class), ' '), ' product-reference ')]")?.InnerText)
            .Trim('[', ']');
        var titleLink = card.SelectSingleNode(
            ".//h2[contains(concat(' ', normalize-space(@class), ' '), ' product-title ')]//a[@href]");
        var image = card.SelectSingleNode(
            ".//a[contains(concat(' ', normalize-space(@class), ' '), ' product-thumbnail ')]//img[contains(concat(' ', normalize-space(@class), ' '), ' thumbnail-img ')]")
            ?? card.SelectSingleNode(".//a[contains(concat(' ', normalize-space(@class), ' '), ' product-thumbnail ')]//img");

        if (string.IsNullOrWhiteSpace(productId) || string.IsNullOrWhiteSpace(reference) || titleLink is null)
        {
            return null;
        }

        var title = ScraperParsingHelpers.CleanText(titleLink.InnerText);
        var priceNode = card.SelectSingleNode(".//span[contains(concat(' ', normalize-space(@class), ' '), ' price ')]");
        var regularPriceNode = card.SelectSingleNode(".//span[contains(concat(' ', normalize-space(@class), ' '), ' regular-price ')]");

        var description = ScraperParsingHelpers.CleanText(card.SelectSingleNode(
            ".//*[contains(concat(' ', normalize-space(@class), ' '), ' descrip ')]")?.InnerText);
        var rawManufacturer = ScraperParsingHelpers.CleanText(card.SelectSingleNode(
            ".//*[contains(concat(' ', normalize-space(@class), ' '), ' manufacturer-logo ')]")?.GetAttributeValue("alt", string.Empty));
        var manufacturer = ScraperParsingHelpers.NormalizeBrand(rawManufacturer, title);

        var finalPrice = PriceParser.Parse(priceNode?.InnerText);
        var regularPrice = regularPriceNode != null ? PriceParser.Parse(regularPriceNode.InnerText) : finalPrice;
        if (regularPrice <= 0 || regularPrice < finalPrice)
        {
            regularPrice = finalPrice;
        }

        var stockNode = card.SelectSingleNode(".//*[contains(concat(' ', normalize-space(@class), ' '), ' in-stock ')]")
            ?? card.SelectSingleNode(".//*[contains(concat(' ', normalize-space(@class), ' '), ' out-of-stock ')]")
            ?? card.SelectSingleNode(".//*[contains(concat(' ', normalize-space(@class), ' '), ' product-availability ')]");
        var (isInStock, statusText) = ScraperParsingHelpers.ClassifyStockStatus(
            stockNode?.InnerText,
            stockNode?.GetAttributeValue("class", string.Empty),
            defaultInStock: false);

        var ean = ScraperParsingHelpers.ExtractEan(card, article);

        return new ScrapedProductItem
        {
            RetailerCode = "TUNISIANET",
            RetailerProductId = productId,
            RetailerSku = reference,
            Ean = ean,
            Title = title,
            ProductUrl = ScraperParsingHelpers.ToAbsoluteUrl(TunisiaNetBaseUri, titleLink.GetAttributeValue("href", string.Empty)),
            ImageUrl = ScraperParsingHelpers.ExtractImageUrl(image, TunisiaNetBaseUri),
            RegularPrice = regularPrice,
            FinalPrice = finalPrice,
            IsInStock = isInStock,
            StockStatusText = statusText,
            Manufacturer = manufacturer,
            Description = description,
            RawCategory = category.Title,
            CategoryUrl = category.Url
        };
    }

    internal static string? ParseNextPageUrl(HtmlDocument document)
    {
        var nextLink = document.DocumentNode.SelectSingleNode(
            "//*[contains(concat(' ', normalize-space(@class), ' '), ' pagination ')]//a[@rel='next' and @href]");
        if (nextLink is null)
        {
            return null;
        }

        var href = nextLink.GetAttributeValue("href", string.Empty);
        var classAttr = nextLink.GetAttributeValue("class", string.Empty);
        return ScraperParsingHelpers.IsValidPaginationUrl(href, classAttr)
            ? ScraperParsingHelpers.ToAbsoluteUrl(TunisiaNetBaseUri, href)
            : null;
    }

    private static CategoryDto? TryCreateCategory(string parentCategory, string title, string? url)
    {
        if (string.IsNullOrWhiteSpace(title) || !CategoryCrawlFilter.IsValidCategoryUrl(url))
        {
            return null;
        }

        return new CategoryDto(
            parentCategory,
            title,
            ScraperParsingHelpers.ToAbsoluteUrl(TunisiaNetBaseUri, url));
    }
}
