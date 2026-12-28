using System;
using System.Globalization;
using System.Text;

namespace Hi_Trade.Services;

internal static class SlugHelper
{
    public static string GenerateSlug(string? text, string fallbackPrefix = "item")
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return $"{fallbackPrefix}-{Guid.NewGuid().ToString("N")[..6]}";
        }

        var decomposed = text.Trim().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        var lastWasHyphen = true;

        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            var lower = char.ToLowerInvariant(ch);
            if (lower == 'œ')
            {
                builder.Append("oe");
                lastWasHyphen = false;
                continue;
            }

            if (lower == 'æ')
            {
                builder.Append("ae");
                lastWasHyphen = false;
                continue;
            }

            if (char.IsAsciiLetterOrDigit(lower))
            {
                builder.Append(lower);
                lastWasHyphen = false;
            }
            else if (!lastWasHyphen && builder.Length > 0)
            {
                builder.Append('-');
                lastWasHyphen = true;
            }
        }

        var slug = builder.ToString().Trim('-');
        return string.IsNullOrWhiteSpace(slug)
            ? $"{fallbackPrefix}-{Guid.NewGuid().ToString("N")[..6]}"
            : slug;
    }
}
