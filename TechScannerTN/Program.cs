using Hi_Trade.BLL.DI;
using Hi_Trade.DAL;
using Hi_Trade.DAL.DI;
using Hi_Trade.Endpoints;
using Hi_Trade.Hubs;
using Hi_Trade.Models.Common;
using Hi_Trade.Models.Validators;
using Hi_Trade.Services;
using Hi_Trade.Services.DI;
using Hi_Trade.Services.Interfaces;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Serilog;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddControllers();
builder.Services.AddSignalR();

// Add DbContext with SQL Server
builder.Services.AddDbContext<TechScannerContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection")),
    optionsLifetime: ServiceLifetime.Singleton);
builder.Services.AddDbContextFactory<TechScannerContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection")));

// Add Redis Distributed Cache (fallback to in-memory distributed cache if Redis connection string is not configured)
var redisConnectionString = builder.Configuration.GetConnectionString("Redis");
if (!string.IsNullOrWhiteSpace(redisConnectionString))
{
    builder.Services.AddStackExchangeRedisCache(options =>
    {
        options.Configuration = redisConnectionString;
        options.InstanceName = builder.Configuration["Redis:InstanceName"] ?? "TechScannerTN:";
    });
}
else
{
    builder.Services.AddDistributedMemoryCache();
}

// CORS Policy
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAngular", policy =>
    {
        policy.SetIsOriginAllowed(_ => true)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

// Configure JWT Options & Authentication
builder.Services.Configure<JWTOptions>(builder.Configuration.GetSection("JWTOptions"));
builder.Services.Configure<AdminSeedOptions>(builder.Configuration.GetSection(AdminSeedOptions.SectionName));
var jwtSecret = builder.Configuration["JWTOptions:Secret"] ?? "TechScannerTN_SuperSecretKey_2026_SecureAuthentication_DevKey_AtLeast32BytesLong";
var jwtIssuer = builder.Configuration["JWTOptions:Issuer"] ?? "TechScannerTN";
var jwtAudience = builder.Configuration["JWTOptions:Audience"] ?? "TechScannerTN.Client";

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtIssuer,
            ValidAudience = jwtAudience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret))
        };

        // Allow SignalR WebSocket connections to authenticate via access_token query parameter
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var accessToken = context.Request.Query["access_token"];
                var path = context.HttpContext.Request.Path;
                if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs"))
                {
                    context.Token = accessToken;
                }
                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddAuthorization();

// Register Layer Services via DI Extensions
builder.Services
    .AddDALServices()
    .AddBLLServices()
    .RegisterValidators()
    .AddServices();

// Scrapers
builder.Services.AddScraperClients(builder.Configuration);

// Register hosted service for web scraping and live SignalR monitor broadcasts
builder.Services.AddSingleton<WebScraperHostedService>();
builder.Services.AddSingleton<IScraperTrigger>(sp => sp.GetRequiredService<WebScraperHostedService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<WebScraperHostedService>());
builder.Services.AddHostedService<ScraperMonitorBroadcaster>();

// Serilog
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .CreateLogger();
builder.Host.UseSerilog();

// Swagger with Bearer Support
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo { Title = "TechScannerTN API", Version = "v1" });
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Enter your JWT token directly in the text input below (without 'Bearer ' prefix)."
    });

    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
});

var app = builder.Build();

// Ensure database is migrated and admin user is seeded
using (var scope = app.Services.CreateScope())
{
    var context = scope.ServiceProvider.GetRequiredService<TechScannerContext>();
    context.Database.Migrate();

    var adminSeeder = scope.ServiceProvider.GetRequiredService<IAdminSeeder>();
    await adminSeeder.SeedAdminAsync();
}

// Configure HTTP request pipeline
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();

app.UseCors("AllowAngular");

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapInternetProviderEndpoints();
app.MapHub<ScraperMonitorHub>(ScraperMonitorHub.HubPath);

app.Run();

