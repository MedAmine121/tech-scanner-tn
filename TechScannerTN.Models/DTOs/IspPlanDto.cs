using System;
using System.Collections.Generic;

namespace Hi_Trade.Models.DTOs;

public record IspPlanDto
{
    public int Id { get; init; }
    public int InternetProviderId { get; init; }
    public string ProviderName { get; init; } = string.Empty;
    public string ProviderWebsite { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public double Speed { get; init; }
    public string SpeedUnit { get; init; } = "Mbps";
    public decimal Price { get; init; }
    public string Currency { get; init; } = "TND";
    public string? Description { get; init; }
    public string? DataLimit { get; init; }
    public DateTime? ScrapedAt { get; init; }
}

public record IspPlansResponse
{
    public int Count { get; init; }
    public int ProviderCount { get; init; }
    public IReadOnlyList<IspPlanDto> Plans { get; init; } = Array.Empty<IspPlanDto>();
}
