using System;
using System.Collections.Generic;

namespace Hi_Trade.Models.DTOs;

public record FilterOptionDto
{
    public int? Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Slug { get; init; } = string.Empty;
    public int ProductCount { get; init; }
}

public record CatalogFilterOptionsDto
{
    public IReadOnlyList<FilterOptionDto> Brands { get; init; } = Array.Empty<FilterOptionDto>();
    public IReadOnlyList<FilterOptionDto> Categories { get; init; } = Array.Empty<FilterOptionDto>();
    public decimal MinPrice { get; init; }
    public decimal MaxPrice { get; init; }
}
