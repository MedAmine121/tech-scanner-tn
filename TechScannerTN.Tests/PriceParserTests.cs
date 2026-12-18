using Hi_Trade.Services;
using Xunit;

namespace Hi_Trade.Tests;

public class PriceParserTests
{
    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("   ", 0)]
    [InlineData("Prix sur demande", 0)]
    [InlineData("-150 DT", 0)]
    [InlineData("-1 299,000 DT", 0)]
    [InlineData("0,000 DT", 0)]
    public void Parse_InvalidOrNonPositive_ReturnsZero(string? input, decimal expected)
    {
        Assert.Equal(expected, PriceParser.Parse(input));
    }

    [Theory]
    [InlineData("1 299,000 DT", 1299)]
    [InlineData("1\u00a0299,000 DT", 1299)]
    [InlineData("1\u202f299,000 DT", 1299)]
    [InlineData("1&nbsp;499,500&nbsp;DT", 1499.5)]
    [InlineData("2\u2009499,000 TND", 2499)]
    [InlineData("1\u2007199,250 DTN", 1199.25)]
    public void Parse_FrenchWhitespaceFormats_ParsesFullAmount(string input, decimal expected)
    {
        Assert.Equal(expected, PriceParser.Parse(input));
    }

    [Theory]
    [InlineData("1.299,000 DT", 1299)]
    [InlineData("2.499,50 TND", 2499.5)]
    [InlineData("1,299.000", 1299)]
    [InlineData("1,299.50", 1299.5)]
    [InlineData("1.299.000", 1299000)]
    [InlineData("1,299,000", 1299000)]
    public void Parse_ThousandsAndDecimalSeparators_NormalizesCorrectly(string input, decimal expected)
    {
        Assert.Equal(expected, PriceParser.Parse(input));
    }

    [Theory]
    [InlineData("12,500 DT", 12.5)]
    [InlineData("1299.000", 1299)]
    [InlineData("1299.5", 1299.5)]
    [InlineData("890", 890)]
    [InlineData("349,900 دينار", 349.9)]
    public void Parse_SingleSeparatorAndCurrencyVariants_ParsesCorrectly(string input, decimal expected)
    {
        Assert.Equal(expected, PriceParser.Parse(input));
    }
}
