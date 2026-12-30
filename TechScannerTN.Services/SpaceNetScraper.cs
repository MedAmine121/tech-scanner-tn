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

public sealed class SpacenetScraperService : BaseCatalogScraper
{
    private const string ClientName = "Spacenet";
    private static readonly Uri SpacenetBaseUri = new("https://spacenet.tn/");

    public override string ProviderName => "SpaceNet";
    protected override string RetailerCode => "SPACENET";
    protected override string HttpClientName => ClientName;
    protected override Uri BaseUri => SpacenetBaseUri;
    protected override string MenuUrl => "https://spacenet.tn/";

    public SpacenetScraperService(
        IHttpClientFactory httpClientFactory,
        ILogger<SpacenetScraperService> logger,
        IProductIngestionService ingestionService,
        IOptions<ScraperOptions>? options = null,
        IScraperTaskMonitor? monitor = null)
        : base(httpClientFactory, logger, ingestionService, options, monitor)
    {
    }

    protected override CategoryParseResult ParseCategoryTreeCore(string html) => ParseCategoryTree(html);

    protected override IEnumerable<HtmlNode> SelectProductCards(HtmlDocument document) =>
        document.DocumentNode.SelectNodes(
            "//div[contains(@class,'field-product-item') and contains(@class,'product-miniature')]")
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

        var parsed = new List<ParsedCategory>();
        var menuNode = document.DocumentNode.SelectSingleNode("//div[@id='sp-vermegamenu' or contains(@class,'sp-vermegamenu')]");
        if (menuNode == null)
        {
            return new CategoryParseResult([], []);
        }

        var topLevelItems = menuNode.SelectNodes(".//li[contains(@class,'item-1')]")
            ?? Enumerable.Empty<HtmlNode>();

        foreach (var topItem in topLevelItems)
        {
            var parentLink = topItem.SelectSingleNode("./a") ?? topItem.SelectSingleNode(".//a");
            if (parentLink == null)
            {
                continue;
            }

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
                {
                    continue;
                }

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

    internal static ScrapedProductItem? ParseProductCard(HtmlNode card, CategoryDto category)
    {
        var productId = card.GetAttributeValue("data-id-product", string.Empty);
        var referenceNode = card.SelectSingleNode(".//div[contains(@class,'product-reference')]//span");
        var reference = referenceNode?.InnerText?.Trim() ?? string.Empty;

        var titleNode = card.SelectSingleNode(".//h2[contains(@class,'product_name')]//a");
        var title = ScraperParsingHelpers.CleanText(titleNode?.InnerText);
        var productUrl = titleNode?.GetAttributeValue("href", string.Empty) ?? string.Empty;

        var imageNode = card.SelectSingleNode(".//a[contains(@class,'thumbnail')]//span[contains(@class,'cover_image')]//img")
            ?? card.SelectSingleNode(".//a[contains(@class,'thumbnail')]//img");
        var imageUrl = ScraperParsingHelpers.ExtractImageUrl(imageNode, SpacenetBaseUri);

        var priceSpan = card.SelectSingleNode(".//div[contains(@class,'product-price-and-shipping')]//span[contains(@class,'price')]");
        var regularPriceSpan = card.SelectSingleNode(".//div[contains(@class,'product-price-and-shipping')]//span[contains(@class,'regular-price')]");

        var finalPrice = PriceParser.Parse(priceSpan?.InnerText);
        var regularPrice = PriceParser.Parse(regularPriceSpan?.InnerText);
        if (regularPrice <= 0 || regularPrice < finalPrice)
        {
            regularPrice = finalPrice;
        }

        var (isInStock, statusText) = ResolveStockStatus(card);

        var manufacturerNode = card.SelectSingleNode(".//div[contains(@class,'product-manufacturer')]//img");
        var rawManufacturer = manufacturerNode?.GetAttributeValue("alt", string.Empty) ?? string.Empty;
        var manufacturer = ScraperParsingHelpers.NormalizeBrand(rawManufacturer, title);

        var descriptionNode = card.SelectSingleNode(".//div[contains(@class,'decriptions-short')]");
        var description = ScraperParsingHelpers.CleanText(descriptionNode?.InnerText);

        var isSyntheticSku = false;
        if (string.IsNullOrWhiteSpace(reference))
        {
            reference = productId;
            isSyntheticSku = true;
        }

        if (string.IsNullOrWhiteSpace(reference) || string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var ean = ScraperParsingHelpers.ExtractEan(card);

        return new ScrapedProductItem
        {
            RetailerCode = "SPACENET",
            RetailerProductId = ScraperParsingHelpers.CleanText(productId),
            RetailerSku = ScraperParsingHelpers.CleanText(reference),
            IsSyntheticSku = isSyntheticSku,
            Ean = ean,
            Title = title,
            ProductUrl = ScraperParsingHelpers.ToAbsoluteUrl(SpacenetBaseUri, productUrl),
            ImageUrl = imageUrl,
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
            "//nav[contains(@class,'pagination')]//ul[contains(@class,'page-list')]//li//a[contains(@class,'next')][@href]");
        if (nextLink is null)
        {
            return null;
        }

        var href = nextLink.GetAttributeValue("href", string.Empty);
        var classAttr = nextLink.GetAttributeValue("class", string.Empty);
        return ScraperParsingHelpers.IsValidPaginationUrl(href, classAttr)
            ? ScraperParsingHelpers.ToAbsoluteUrl(SpacenetBaseUri, href)
            : null;
    }

    private static (bool IsInStock, string StatusText) ResolveStockStatus(HtmlNode card)
    {
        var stockLabel = card.SelectSingleNode(".//div[contains(@class,'product-quantities')]//label")
            ?? card.SelectSingleNode(".//*[contains(@class,'product-availability')]");

        var badgeNode = card.SelectSingleNode(
            ".//*[contains(@class,'out-of-stock') or contains(@class,'rupture') or contains(@class,'unavailable') or contains(@class,'sold-out')]");

        var stockText = ScraperParsingHelpers.FirstNonEmpty(stockLabel?.InnerText, badgeNode?.InnerText);
        var cssClasses = string.Join(
            ' ',
            new[]
            {
                card.GetAttributeValue("class", string.Empty),
                stockLabel?.GetAttributeValue("class", string.Empty),
                badgeNode?.GetAttributeValue("class", string.Empty)
            }.Where(s => !string.IsNullOrWhiteSpace(s)));

        if (badgeNode is not null)
        {
            return ScraperParsingHelpers.ClassifyStockStatus(stockText, cssClasses, defaultInStock: false);
        }

        var addToCartButton = card.SelectSingleNode(
            ".//button[contains(@class,'add-to-cart') or @data-button-action='add-to-cart']");
        if (addToCartButton is not null
            && (addToCartButton.Attributes["disabled"] is not null
                || ScraperParsingHelpers.HasClass(addToCartButton, "disabled")))
        {
            return (false, string.IsNullOrWhiteSpace(stockText) ? "Hors stock" : ScraperParsingHelpers.CleanText(stockText));
        }

        return ScraperParsingHelpers.ClassifyStockStatus(stockText, cssClasses, defaultInStock: true);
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
            ScraperParsingHelpers.ToAbsoluteUrl(SpacenetBaseUri, url));
    }

    private static string ExtractTitle(HtmlNode linkNode)
    {
        var titleAttr = linkNode.GetAttributeValue("title", string.Empty);
        if (!string.IsNullOrWhiteSpace(titleAttr))
        {
            return ScraperParsingHelpers.CleanText(titleAttr);
        }

        var titleSpan = linkNode.SelectSingleNode(".//span[contains(@class,'sp_megamenu_title')]");
        if (titleSpan != null && !string.IsNullOrWhiteSpace(titleSpan.InnerText))
        {
            return ScraperParsingHelpers.CleanText(titleSpan.InnerText);
        }

        return ScraperParsingHelpers.CleanText(linkNode.InnerText);
    }
}
