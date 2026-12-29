using HtmlAgilityPack;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Hi_Trade.Services;

internal static partial class ScraperParsingHelpers
{
    private static readonly string[] ImageAttributes =
    [
        "data-full-size-image-url",
        "data-src",
        "data-original",
        "data-lazy-src",
        "data-zoom-image",
        "src"
    ];

    private static readonly string[] PlaceholderImageTokens =
    [
        "placeholder",
        "loading",
        "spacer",
        "blank.gif",
        "no-image",
        "default-image",
        "1x1"
    ];

    private static readonly string[] OutOfStockTextTokens =
    [
        "rupture",
        "hors stock",
        "epuise",
        "indisponible",
        "out of stock",
        "unavailable",
        "non disponible",
        "sold out",
        "en arrivage",
        "arrivage",
        "sur commande",
        "precommande",
        "pre-commande"
    ];

    private static readonly string[] InStockTextTokens =
    [
        "en stock",
        "in stock",
        "disponible",
        "available"
    ];

    private static readonly string[] OutOfStockCssTokens =
    [
        "unavailable",
        "out-of-stock",
        "out_of_stock",
        "rupture",
        "sold-out",
        "sold_out",
        "not-available",
        "hors-stock",
        "indisponible"
    ];

    private static readonly string[] InStockCssTokens =
    [
        "in-stock",
        "in_stock",
        "available",
        "disponible"
    ];

    private static readonly (string AliasNormalized, string Canonical)[] BrandAliases = BuildSortedBrandAliases();

    private static readonly string[] CommonTitlePrefixes =
    [
        "pc portable gamer",
        "pc portable",
        "ordinateur portable",
        "pc de bureau gamer",
        "pc de bureau",
        "pc gamer",
        "all in one",
        "tout en un",
        "mini pc",
        "smartphone",
        "telephone portable",
        "telephone",
        "tablette tactile",
        "tablette",
        "ecran gamer",
        "ecran",
        "moniteur",
        "imprimante multifonction",
        "imprimante laser",
        "imprimante",
        "videoprojecteur",
        "souris sans fil",
        "souris gamer",
        "souris",
        "clavier sans fil",
        "clavier gamer",
        "clavier",
        "casque gamer",
        "casque sans fil",
        "casque",
        "ecouteurs sans fil",
        "ecouteurs",
        "haut parleur",
        "enceinte",
        "carte graphique",
        "carte mere",
        "memoire ram",
        "disque dur externe",
        "disque dur interne",
        "disque dur",
        "ssd interne",
        "ssd externe",
        "ssd",
        "boitier gamer",
        "boitier",
        "alimentation",
        "processeur",
        "routeur",
        "point d acces",
        "switch",
        "onduleur",
        "televiseur",
        "tv",
        "refrigerateur",
        "machine a laver",
        "lave linge",
        "lave vaisselle",
        "climatiseur",
        "micro ondes",
        "aspirateur",
        "montre connectee",
        "bracelet connecte",
        "scanner",
        "webcam"
    ];

    public static string CleanText(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : WhitespaceRegex().Replace(HtmlEntity.DeEntitize(value), " ").Trim();

    public static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

    public static string ToAbsoluteUrl(Uri baseUri, string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        var trimmed = url.Trim();
        if (trimmed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith('#')
            || trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return Uri.TryCreate(baseUri, trimmed, out var absoluteUri)
            ? absoluteUri.AbsoluteUri
            : string.Empty;
    }

    public static string ExtractImageUrl(HtmlNode? imageNode, Uri baseUri)
    {
        if (imageNode is null)
        {
            return string.Empty;
        }

        string? fallbackUrl = null;
        foreach (var attribute in ImageAttributes)
        {
            var raw = imageNode.GetAttributeValue(attribute, string.Empty);
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var absolute = ToAbsoluteUrl(baseUri, raw);
            if (string.IsNullOrWhiteSpace(absolute))
            {
                continue;
            }

            fallbackUrl ??= absolute;
            if (!IsPlaceholderImageUrl(absolute))
            {
                return absolute;
            }
        }

        return fallbackUrl ?? string.Empty;
    }

    public static bool IsPlaceholderImageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return true;
        }

        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return PlaceholderImageTokens.Any(token => url.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsValidPaginationUrl(string? href, string? classAttr = null)
    {
        if (string.IsNullOrWhiteSpace(href))
        {
            return false;
        }

        var trimmed = href.Trim();
        if (trimmed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith('#'))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(classAttr))
        {
            foreach (var token in classAttr.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (token.Equals("disabled", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return true;
    }

    public static bool HasClass(HtmlNode node, string className)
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

    public static (bool IsInStock, string StatusText) ClassifyStockStatus(
        string? stockText,
        string? cssClasses = null,
        bool defaultInStock = true)
    {
        var cleanedText = CleanText(stockText);
        var normalizedText = NormalizeForMatching(cleanedText);

        if (!string.IsNullOrWhiteSpace(normalizedText))
        {
            if (OutOfStockTextTokens.Any(token => normalizedText.Contains(token, StringComparison.Ordinal)))
            {
                return (false, string.IsNullOrWhiteSpace(cleanedText) ? "Hors stock" : cleanedText);
            }

            if (InStockTextTokens.Any(token => normalizedText.Contains(token, StringComparison.Ordinal)))
            {
                return (true, string.IsNullOrWhiteSpace(cleanedText) ? "En stock" : cleanedText);
            }
        }

        if (!string.IsNullOrWhiteSpace(cssClasses))
        {
            var classTokens = cssClasses.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (classTokens.Any(token => OutOfStockCssTokens.Contains(token, StringComparer.OrdinalIgnoreCase)))
            {
                return (false, string.IsNullOrWhiteSpace(cleanedText) ? "Hors stock" : cleanedText);
            }

            if (classTokens.Any(token => InStockCssTokens.Contains(token, StringComparer.OrdinalIgnoreCase)))
            {
                return (true, string.IsNullOrWhiteSpace(cleanedText) ? "En stock" : cleanedText);
            }
        }

        var fallbackText = string.IsNullOrWhiteSpace(cleanedText)
            ? (defaultInStock ? "En stock" : "Hors stock")
            : cleanedText;
        return (defaultInStock, fallbackText);
    }

    public static string? ExtractEan(HtmlNode card, HtmlNode? article = null)
    {
        var raw = FirstNonEmpty(
            article?.GetAttributeValue("data-ean", string.Empty),
            article?.GetAttributeValue("data-gtin", string.Empty),
            card.GetAttributeValue("data-ean", string.Empty),
            card.GetAttributeValue("data-gtin", string.Empty),
            card.SelectSingleNode(".//*[@itemprop='gtin13' or @itemprop='gtin']")?.GetAttributeValue("content", string.Empty));

        var cleaned = CleanText(raw);
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    public static string NormalizeBrand(string? rawManufacturer, string? productTitle)
    {
        var cleanedManufacturer = CleanText(rawManufacturer);
        if (!string.IsNullOrWhiteSpace(cleanedManufacturer))
        {
            var normalized = NormalizeForMatching(cleanedManufacturer);
            foreach (var (alias, canonical) in BrandAliases)
            {
                if (normalized == alias)
                {
                    return canonical;
                }
            }

            return cleanedManufacturer;
        }

        return ExtractBrandFromTitle(productTitle) ?? string.Empty;
    }

    public static string? ExtractBrandFromTitle(string? productTitle)
    {
        var normalizedTitle = NormalizeForMatching(CleanText(productTitle));
        if (string.IsNullOrWhiteSpace(normalizedTitle))
        {
            return null;
        }

        // Check direct match at start of title first
        var direct = MatchLeadingBrand(normalizedTitle);
        if (direct is not null)
        {
            return direct;
        }

        // Strip common French product-type prefix (e.g., "PC Portable ASUS VivoBook...")
        foreach (var prefix in CommonTitlePrefixes)
        {
            if (normalizedTitle.StartsWith(prefix, StringComparison.Ordinal)
                && normalizedTitle.Length > prefix.Length
                && normalizedTitle[prefix.Length] == ' ')
            {
                var remainder = normalizedTitle[(prefix.Length + 1)..].TrimStart();
                var afterPrefix = MatchLeadingBrand(remainder);
                if (afterPrefix is not null)
                {
                    return afterPrefix;
                }
            }
        }

        return null;
    }

    private static string? MatchLeadingBrand(string normalizedText)
    {
        foreach (var (alias, canonical) in BrandAliases)
        {
            if (!normalizedText.StartsWith(alias, StringComparison.Ordinal))
            {
                continue;
            }

            if (normalizedText.Length == alias.Length || !char.IsAsciiLetterOrDigit(normalizedText[alias.Length]))
            {
                return canonical;
            }
        }

        return null;
    }

    private static string NormalizeForMatching(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var decomposed = value.Trim().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        var lastWasSpace = true;

        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            var lower = char.ToLowerInvariant(ch);
            if (char.IsAsciiLetterOrDigit(lower))
            {
                builder.Append(lower);
                lastWasSpace = false;
            }
            else if (lower == '-')
            {
                builder.Append('-');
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

    private static (string AliasNormalized, string Canonical)[] BuildSortedBrandAliases()
    {
        var map = new (string Alias, string Canonical)[]
        {
            ("hp", "HP"),
            ("hewlett-packard", "HP"),
            ("hewlett packard", "HP"),
            ("asus", "ASUS"),
            ("msi", "MSI"),
            ("micro-star", "MSI"),
            ("dell", "Dell"),
            ("lenovo", "Lenovo"),
            ("acer", "Acer"),
            ("apple", "Apple"),
            ("samsung", "Samsung"),
            ("lg", "LG"),
            ("sony", "Sony"),
            ("xiaomi", "Xiaomi"),
            ("redmi", "Xiaomi"),
            ("realme", "Realme"),
            ("oppo", "Oppo"),
            ("huawei", "Huawei"),
            ("honor", "Honor"),
            ("canon", "Canon"),
            ("epson", "Epson"),
            ("brother", "Brother"),
            ("logitech", "Logitech"),
            ("razer", "Razer"),
            ("corsair", "Corsair"),
            ("hyperx", "HyperX"),
            ("steelseries", "SteelSeries"),
            ("gigabyte", "Gigabyte"),
            ("asrock", "ASRock"),
            ("intel", "Intel"),
            ("amd", "AMD"),
            ("nvidia", "NVIDIA"),
            ("kingston", "Kingston"),
            ("western digital", "Western Digital"),
            ("wd", "Western Digital"),
            ("seagate", "Seagate"),
            ("crucial", "Crucial"),
            ("sandisk", "SanDisk"),
            ("tp-link", "TP-Link"),
            ("tp link", "TP-Link"),
            ("tplink", "TP-Link"),
            ("d-link", "D-Link"),
            ("d link", "D-Link"),
            ("ubiquiti", "Ubiquiti"),
            ("microsoft", "Microsoft"),
            ("nokia", "Nokia"),
            ("infinix", "Infinix"),
            ("tecno", "Tecno"),
            ("tcl", "TCL"),
            ("hisense", "Hisense"),
            ("bosch", "Bosch"),
            ("whirlpool", "Whirlpool"),
            ("beko", "Beko"),
            ("moulinex", "Moulinex"),
            ("tefal", "Tefal"),
            ("philips", "Philips"),
            ("panasonic", "Panasonic"),
            ("benq", "BenQ"),
            ("viewsonic", "ViewSonic"),
            ("aoc", "AOC"),
            ("thermaltake", "Thermaltake"),
            ("cooler master", "Cooler Master"),
            ("coolermaster", "Cooler Master"),
            ("nzxt", "NZXT"),
            ("redragon", "Redragon"),
            ("genius", "Genius"),
            ("apc", "APC"),
            ("eaton", "Eaton"),
            ("kodak", "Kodak"),
            ("jbl", "JBL"),
            ("bose", "Bose"),
            ("sennheiser", "Sennheiser"),
            ("anker", "Anker"),
            ("ugreen", "UGREEN"),
            ("baseus", "Baseus"),
            ("motorola", "Motorola"),
            ("oneplus", "OnePlus"),
            ("google", "Google"),
            ("lexmark", "Lexmark"),
            ("kyocera", "Kyocera"),
            ("zotac", "Zotac"),
            ("palit", "Palit"),
            ("pny", "PNY"),
            ("sapphire", "Sapphire"),
            ("seasonic", "Seasonic"),
            ("toshiba", "Toshiba"),
            ("nikon", "Nikon"),
            ("gopro", "GoPro"),
            ("dji", "DJI"),
            ("condor", "Condor"),
            ("saba", "SABA"),
            ("brandt", "Brandt"),
            ("telefunken", "Telefunken"),
            ("bianca", "Bianca"),
            ("rowenta", "Rowenta"),
            ("krups", "Krups"),
            ("delonghi", "DeLonghi"),
            ("de longhi", "DeLonghi")
        };

        return map
            .Select(entry => (AliasNormalized: NormalizeForMatching(entry.Alias), entry.Canonical))
            .DistinctBy(entry => entry.AliasNormalized, StringComparer.Ordinal)
            .OrderByDescending(entry => entry.AliasNormalized.Length)
            .ToArray();
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
