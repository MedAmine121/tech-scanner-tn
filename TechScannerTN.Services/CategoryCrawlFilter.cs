using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Hi_Trade.Services;

internal sealed record ParsedCategory(CategoryDto Category, bool IsLeaf);

internal sealed record CategoryParseResult(
    IReadOnlyList<CategoryDto> AllCategories,
    IReadOnlyList<CategoryDto> CrawlCategories);

internal static partial class CategoryCrawlFilter
{
    private static readonly HashSet<string> NonCatalogExactTitles = new(StringComparer.Ordinal)
    {
        "promo",
        "promos",
        "promotion",
        "promotions",
        "nos promotions",
        "en promo",
        "offre speciale",
        "offres speciales",
        "bon plan",
        "bons plans",
        "vente flash",
        "ventes flash",
        "flash sale",
        "flash sales",
        "solde",
        "soldes",
        "destockage",
        "liquidation",
        "offre du jour",
        "offres du jour",
        "deal",
        "deals",
        "hot deals",
        "nouveaute",
        "nouveautes",
        "nouveaux produits",
        "nouvel arrivage",
        "nouveaux arrivages",
        "arrivage",
        "arrivages",
        "new arrivals",
        "meilleure vente",
        "meilleures ventes",
        "top vente",
        "top ventes",
        "best seller",
        "best sellers",
        "les plus vendus",
        "produits populaires",
        "coup de coeur",
        "coups de coeur",
        "voir tout",
        "tout voir",
        "tous les produits",
        "toutes les categories",
        "view all",
        "all products",
        "marques",
        "nos marques",
        "brands",
        "magasins",
        "nos magasins",
        "points de vente",
        "contact",
        "contactez nous",
        "blog",
        "actualites",
        "a propos",
        "sav",
        "service apres vente"
    };

    private static readonly string[] NonCatalogTitlePrefixes =
    [
        "promo ",
        "promos ",
        "promotion ",
        "promotions ",
        "voir tout ",
        "tout voir ",
        "tous les ",
        "toutes les ",
        "meilleures ventes ",
        "nouveautes ",
        "ventes flash ",
        "destockage ",
        "soldes "
    ];

    private static readonly HashSet<string> NonCatalogUrlSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "promo",
        "promos",
        "promotion",
        "promotions",
        "prices-drop",
        "nouveautes",
        "nouveaux-produits",
        "new-products",
        "meilleures-ventes",
        "best-sales",
        "ventes-flash",
        "vente-flash",
        "flash-sales",
        "soldes",
        "destockage",
        "bons-plans",
        "marques",
        "nos-marques",
        "brands",
        "fabricants",
        "magasins",
        "nos-magasins",
        "stores",
        "contact",
        "contact-us",
        "contactez-nous",
        "blog"
    };

    public static bool IsValidCategoryUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var trimmed = url.Trim();
        return !trimmed.StartsWith('#')
            && !trimmed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("tel:", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSameUrl(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        return string.Equals(
            NormalizeUrlKey(left),
            NormalizeUrlKey(right),
            StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsNonCatalogCategory(CategoryDto category)
    {
        var normalizedTitle = NormalizeLabel(category.Title);
        if (NonCatalogExactTitles.Contains(normalizedTitle))
        {
            return true;
        }

        foreach (var prefix in NonCatalogTitlePrefixes)
        {
            if (normalizedTitle.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        var normalizedParent = NormalizeLabel(category.ParentCategory);
        if (NonCatalogExactTitles.Contains(normalizedParent))
        {
            return true;
        }

        if (Uri.TryCreate(category.Url, UriKind.Absolute, out var uri))
        {
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            foreach (var rawSegment in segments)
            {
                var segment = Uri.UnescapeDataString(rawSegment);
                if (segment.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                {
                    segment = segment[..^5];
                }
                else if (segment.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
                {
                    segment = segment[..^4];
                }

                segment = LeadingNumericIdRegex().Replace(segment, string.Empty);

                if (NonCatalogUrlSegments.Contains(segment))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static IReadOnlyList<CategoryDto> SelectCrawlCategories(IReadOnlyList<ParsedCategory> parsedCategories)
    {
        var parentUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in parsedCategories)
        {
            if (!entry.IsLeaf && !string.IsNullOrWhiteSpace(entry.Category.Url))
            {
                parentUrls.Add(NormalizeUrlKey(entry.Category.Url));
            }
        }

        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var crawlCategories = new List<CategoryDto>();

        foreach (var entry in parsedCategories)
        {
            if (!entry.IsLeaf)
            {
                continue;
            }

            if (!Uri.TryCreate(entry.Category.Url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                continue;
            }

            var normalizedUrl = NormalizeUrlKey(entry.Category.Url);
            if (parentUrls.Contains(normalizedUrl))
            {
                continue;
            }

            if (IsNonCatalogCategory(entry.Category))
            {
                continue;
            }

            if (seenUrls.Add(normalizedUrl))
            {
                crawlCategories.Add(entry.Category);
            }
        }

        return crawlCategories;
    }

    internal static string NormalizeLabel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        var lastWasSpace = true;

        foreach (var ch in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(char.ToLowerInvariant(ch));
                lastWasSpace = false;
            }
            else if (!lastWasSpace)
            {
                builder.Append(' ');
                lastWasSpace = true;
            }
        }

        return builder.ToString().Trim();
    }

    private static string NormalizeUrlKey(string url) => url.Trim().TrimEnd('/');

    [GeneratedRegex(@"^\d+-", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingNumericIdRegex();
}
