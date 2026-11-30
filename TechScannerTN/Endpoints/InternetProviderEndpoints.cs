using Microsoft.EntityFrameworkCore;
using Hi_Trade.DAL;
using Hi_Trade.Models.DTOs;

namespace Hi_Trade.Endpoints;

public static class InternetProviderEndpoints
{
    public static void MapInternetProviderEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/providers").WithOpenApi();

        group.MapGet("/", GetAllProviders)
            .WithName("GetAllProviders")
            .WithDescription("Get all internet providers with their plans");

        group.MapGet("/plans", GetAllPlans)
            .WithName("GetAllProviderPlans")
            .WithDescription("Get all internet plans across all providers ordered by price");

        group.MapGet("/{id:int}", GetProviderById)
            .WithName("GetProviderById")
            .WithDescription("Get a specific provider with its plans");

        group.MapGet("/{id:int}/plans", GetProviderPlans)
            .WithName("GetProviderPlans")
            .WithDescription("Get all plans for a specific provider");
    }

    private static async Task<IResult> GetAllProviders(TechScannerContext context, CancellationToken cancellationToken)
    {
        var providers = await context.InternetProviders
            .AsNoTracking()
            .Include(p => p.Plans)
            .OrderBy(p => p.Name)
            .ToListAsync(cancellationToken);

        return Results.Ok(new
        {
            count = providers.Count,
            providers = providers.Select(p => new
            {
                p.Id,
                p.Name,
                p.Website,
                planCount = p.Plans.Count,
                lastUpdated = p.UpdatedAt,
                p.CreatedAt
            })
        });
    }

    private static async Task<IResult> GetAllPlans(TechScannerContext context, CancellationToken cancellationToken)
    {
        var providerCount = await context.InternetProviders
            .AsNoTracking()
            .CountAsync(cancellationToken);

        var plans = await context.Plans
            .AsNoTracking()
            .Include(p => p.InternetProvider)
            .OrderBy(p => p.Price)
            .ThenByDescending(p => p.Speed)
            .Select(p => new IspPlanDto
            {
                Id = p.Id,
                InternetProviderId = p.InternetProviderId,
                ProviderName = p.InternetProvider != null ? p.InternetProvider.Name : string.Empty,
                ProviderWebsite = p.InternetProvider != null ? p.InternetProvider.Website : string.Empty,
                Name = p.Name,
                Speed = p.Speed,
                SpeedUnit = p.SpeedUnit,
                Price = p.Price,
                Currency = p.Currency,
                Description = p.Description,
                DataLimit = p.DataLimit,
                ScrapedAt = p.ScrapedAt
            })
            .ToListAsync(cancellationToken);

        return Results.Ok(new IspPlansResponse
        {
            Count = plans.Count,
            ProviderCount = providerCount,
            Plans = plans
        });
    }

    private static async Task<IResult> GetProviderById(int id, TechScannerContext context, CancellationToken cancellationToken)
    {
        var provider = await context.InternetProviders
            .AsNoTracking()
            .Include(p => p.Plans)
            .FirstOrDefaultAsync(p => p.Id == id, cancellationToken);

        if (provider == null)
            return Results.NotFound();

        return Results.Ok(new
        {
            provider.Id,
            provider.Name,
            provider.Website,
            planCount = provider.Plans.Count,
            lastUpdated = provider.UpdatedAt,
            provider.CreatedAt,
            plans = provider.Plans.Select(pl => new
            {
                pl.Id,
                pl.Name,
                pl.Speed,
                pl.SpeedUnit,
                pl.Price,
                pl.Currency,
                pl.Description,
                pl.DataLimit,
                pl.ScrapedAt
            })
        });
    }

    private static async Task<IResult> GetProviderPlans(int id, TechScannerContext context, CancellationToken cancellationToken)
    {
        var plans = await context.Plans
            .AsNoTracking()
            .Where(p => p.InternetProviderId == id)
            .OrderBy(p => p.Price)
            .ToListAsync(cancellationToken);

        if (plans.Count == 0)
            return Results.NotFound("No plans found for this provider");

        return Results.Ok(new
        {
            count = plans.Count,
            plans = plans.Select(p => new
            {
                p.Id,
                p.Name,
                p.Speed,
                p.SpeedUnit,
                p.Price,
                p.Currency,
                p.Description,
                p.DataLimit,
                p.ScrapedAt
            })
        });
    }
}
