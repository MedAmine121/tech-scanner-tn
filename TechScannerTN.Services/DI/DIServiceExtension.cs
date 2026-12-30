using Hi_Trade.Services.Interfaces;
using Hi_Trade.Services.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Polly;
using System;
using System.Net;
using System.Net.Http;
using System.Threading;

namespace Hi_Trade.Services.DI;

public static class DIServiceExtension
{
    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";

    public static IServiceCollection AddServices(this IServiceCollection services)
    {
        services.AddSingleton<ICacheService, RedisCacheService>();
        services.AddSingleton<IScraperTaskMonitor, ScraperTaskMonitor>();
        services.AddScoped<IUserService, UserService>();
        services.AddScoped<IAdminSeeder, AdminSeeder>();
        services.AddScoped<IProductIngestionService, ProductIngestionService>();
        services.AddScoped<IProductCatalogService, ProductCatalogService>();
        return services;
    }

    public static IServiceCollection AddScraperClients(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(ScraperOptions.SectionName);
        services.Configure<ScraperOptions>(section);

        var options = section.Get<ScraperOptions>() ?? new ScraperOptions();
        var timeoutSeconds = options.GetEffectiveTimeoutSeconds();

        RegisterRetailerClient(services, "Mytek", "https://www.mytek.tn/", timeoutSeconds);
        RegisterRetailerClient(services, "TunisiaNet", "https://www.tunisianet.com.tn/", timeoutSeconds);
        RegisterRetailerClient(services, "Spacenet", "https://spacenet.tn/", timeoutSeconds);

        services.AddScoped<MytekScraperService>();
        services.AddScoped<IMytekScraperService>(sp => sp.GetRequiredService<MytekScraperService>());
        services.AddScoped<IWebScraper, MytekScraperService>();
        services.AddScoped<IWebScraper, TunisiaNetScraper>();
        services.AddScoped<IWebScraper, SpacenetScraperService>();

        return services;
    }

    private static void RegisterRetailerClient(
        IServiceCollection services,
        string clientName,
        string baseAddress,
        int timeoutSeconds)
    {
        var attemptTimeout = TimeSpan.FromSeconds(timeoutSeconds);

        services.AddHttpClient(clientName, client =>
        {
            client.BaseAddress = new Uri(baseAddress);
            client.Timeout = Timeout.InfiniteTimeSpan; // Managed by the resilience handler below
            client.DefaultRequestHeaders.UserAgent.ParseAdd(DefaultUserAgent);
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            EnableMultipleHttp2Connections = true
        })
        .AddStandardResilienceHandler(resilience =>
        {
            resilience.AttemptTimeout.Timeout = attemptTimeout;
            resilience.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(timeoutSeconds * 3);
            resilience.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(Math.Max(60, timeoutSeconds * 2));
            resilience.Retry.MaxRetryAttempts = 2;
            resilience.Retry.Delay = TimeSpan.FromMilliseconds(300);
            resilience.Retry.BackoffType = DelayBackoffType.Exponential;
            resilience.Retry.UseJitter = true;
        });
    }
}
