using HtmlAgilityPack;
using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Hi_Trade.Services;

internal static partial class PriceParser
{
    public static decimal Parse(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return 0m;
        }

        var decoded = HtmlEntity.DeEntitize(rawValue).Trim();
        if (decoded.StartsWith('-'))
        {
            return 0m;
        }

        var withoutCurrency = CurrencyRegex().Replace(decoded, string.Empty);
        var compact = WhitespaceRegex().Replace(withoutCurrency, string.Empty);

        var match = NumberTokenRegex().Match(compact);
        if (!match.Success)
        {
            return 0m;
        }

        var normalized = NormalizeSeparators(match.Value);
        return decimal.TryParse(
            normalized,
            NumberStyles.Number,
            CultureInfo.InvariantCulture,
            out var price) && price > 0m
            ? price
            : 0m;
    }

    private static string NormalizeSeparators(string token)
    {
        var lastDot = token.LastIndexOf('.');
        var lastComma = token.LastIndexOf(',');

        if (lastDot >= 0 && lastComma >= 0)
        {
            if (lastComma > lastDot)
            {
                return token.Replace(".", string.Empty).Replace(',', '.');
            }

            return token.Replace(",", string.Empty);
        }

        var sep = lastDot >= 0 ? '.' : (lastComma >= 0 ? ',' : '\0');
        if (sep == '\0')
        {
            return token;
        }

        var parts = token.Split(sep);
        if (parts.Length == 2)
        {
            return sep == ',' ? token.Replace(',', '.') : token;
        }

        // Multiple occurrences of the same separator:
        // If the final group has length 3 (e.g. "1.299.000" or "1,299,000"), treat all as thousands separators.
        if (parts[^1].Length == 3)
        {
            return string.Concat(parts);
        }

        return string.Concat(parts[..^1]) + "." + parts[^1];
    }

    [GeneratedRegex(@"(?:TND|DTN|DT|دينار)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyRegex();

    [GeneratedRegex(@"[\s\u00A0\u202F\u2007\u2009]+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\d+(?:[.,]\d+)*")]
    private static partial Regex NumberTokenRegex();
}
