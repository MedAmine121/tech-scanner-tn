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

public sealed class MytekScraperService : BaseCatalogScraper, IMytekScraperService
{
    private const string ClientName = "Mytek";
    private static readonly Uri MytekBaseUri = new("https://www.mytek.tn/");

    public override string ProviderName => "MyTek";
    protected override string RetailerCode => "MYTEK";
    protected override string HttpClientName => ClientName;
    protected override Uri BaseUri => MytekBaseUri;
    protected override string MenuUrl => "https://mytek.tn";

    public MytekScraperService(
        IHttpClientFactory httpClientFactory,
        ILogger<MytekScraperService> logger,
        IProductIngestionService ingestionService,
        IOptions<ScraperOptions>? options = null,
        IScraperTaskMonitor? monitor = null)
        : base(httpClientFactory, logger, ingestionService, options, monitor)
    {
    }

    protected override CategoryParseResult ParseCategoryTreeCore(string html) => ParseCategoryTree(html);

    protected override IEnumerable<HtmlNode> SelectProductCards(HtmlDocument document) =>
        document.DocumentNode.SelectNodes("//div[@data-id]") ?? Enumerable.Empty<HtmlNode>();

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
        var roots = document.DocumentNode.SelectNodes(
            "//li[contains(concat(' ', normalize-space(@class), ' '), ' rootverticalnav ')]")
            ?? Enumerable.Empty<HtmlNode>();

        foreach (var root in roots)
        {
            var parentCategory = ScraperParsingHelpers.CleanText(root.SelectSingleNode(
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
                    var dto = TryCreateCategory(
                        parentCategory,
                        ScraperParsingHelpers.CleanText(link.InnerText),
                        link.GetAttributeValue("href", string.Empty));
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

    internal static ScrapedProductItem? ParseProductCard(HtmlNode card, CategoryDto category)
    {
        var productId = card.GetAttributeValue("data-id", string.Empty);
        var reference = card.GetAttributeValue("data-sku", string.Empty);

        var link = card.SelectSingleNode(".//a[@href]");

        reference = ScraperParsingHelpers.FirstNonEmpty(
            reference,
            card.GetAttributeValue("data-product-sku", string.Empty),
            link?.GetAttributeValue("data-product-sku", string.Empty));

        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        var title = ScraperParsingHelpers.CleanText(ScraperParsingHelpers.FirstNonEmpty(
            card.GetAttributeValue("data-name", string.Empty),
            link?.InnerText));

        var productUrl = ScraperParsingHelpers.FirstNonEmpty(
            card.GetAttributeValue("data-url", string.Empty),
            link?.GetAttributeValue("href", string.Empty));

        var imageUrl = ScraperParsingHelpers.ToAbsoluteUrl(MytekBaseUri, card.GetAttributeValue("data-image", string.Empty));
        if (ScraperParsingHelpers.IsPlaceholderImageUrl(imageUrl))
        {
            var imgNode = card.SelectSingleNode(".//img");
            imageUrl = ScraperParsingHelpers.ExtractImageUrl(imgNode, MytekBaseUri);
        }

        var erpStock = card.GetAttributeValue("data-erpstock", string.Empty);
        var rawManufacturer = card.GetAttributeValue("data-manufacturer", string.Empty);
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

        var stockNode = card.SelectSingleNode(
            ".//*[contains(concat(' ', normalize-space(@class), ' '), ' stock ')]");
        var stockClass = stockNode?.GetAttributeValue("class", string.Empty);
        var stockText = ScraperParsingHelpers.FirstNonEmpty(erpStock, stockNode?.InnerText);
        var (isInStock, statusText) = ScraperParsingHelpers.ClassifyStockStatus(
            stockText,
            stockClass,
            defaultInStock: true);

        var regularPrice = PriceParser.Parse(priceStr);
        var finalPrice = PriceParser.Parse(finalPriceStr);
        var ean = ScraperParsingHelpers.ExtractEan(card);
        var manufacturer = ScraperParsingHelpers.NormalizeBrand(rawManufacturer, title);

        return new ScrapedProductItem
        {
            RetailerCode = "MYTEK",
            RetailerProductId = ScraperParsingHelpers.CleanText(productId),
            RetailerSku = ScraperParsingHelpers.CleanText(reference),
            Ean = ean,
            Title = title,
            ProductUrl = ScraperParsingHelpers.ToAbsoluteUrl(MytekBaseUri, productUrl),
            ImageUrl = imageUrl,
            RegularPrice = regularPrice > 0 && regularPrice >= finalPrice ? regularPrice : finalPrice,
            FinalPrice = finalPrice,
            IsInStock = isInStock,
            StockStatusText = statusText,
            Manufacturer = manufacturer,
            Description = ScraperParsingHelpers.CleanText(description),
            RawCategory = category.Title,
            CategoryUrl = category.Url
        };
    }

    internal static string? ParseNextPageUrl(HtmlDocument document)
    {
        var next = document.DocumentNode.SelectSingleNode(
            "//a[contains(concat(' ', normalize-space(@class), ' '), ' action ') and contains(concat(' ', normalize-space(@class), ' '), ' next ')][@href]");

        if (next is null)
        {
            return null;
        }

        var href = next.GetAttributeValue("href", string.Empty);
        var classAttr = next.GetAttributeValue("class", string.Empty);
        return ScraperParsingHelpers.IsValidPaginationUrl(href, classAttr)
            ? ScraperParsingHelpers.ToAbsoluteUrl(MytekBaseUri, href)
            : null;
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

            if (ScraperParsingHelpers.HasClass(sibling, "title_normal")
                || sibling.SelectSingleNode(".//div[contains(concat(' ', normalize-space(@class), ' '), ' title_normal ')]") is not null)
            {
                break;
            }

            if (sibling.Name.Equals("ul", StringComparison.OrdinalIgnoreCase) && ScraperParsingHelpers.HasClass(sibling, "level3-popup"))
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

        return TryCreateCategory(
            parentCategory,
            ScraperParsingHelpers.CleanText(item.InnerText),
            link?.GetAttributeValue("href", string.Empty));
    }

    private static int CountTitleNormalNodes(HtmlNode node) =>
        node.SelectNodes(".//div[contains(concat(' ', normalize-space(@class), ' '), ' title_normal ')]")?.Count ?? 0;

    private static CategoryDto? TryCreateCategory(string parentCategory, string title, string? url)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        return new CategoryDto(
            parentCategory,
            title,
            CategoryCrawlFilter.IsValidCategoryUrl(url)
                ? ScraperParsingHelpers.ToAbsoluteUrl(MytekBaseUri, url)
                : string.Empty);
    }
}
