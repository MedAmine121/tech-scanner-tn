using Hi_Trade.DAL;
using Hi_Trade.DAL.Entities;
using Hi_Trade.Services;
using Hi_Trade.Services.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System;
using System.Threading.Tasks;
using Xunit;

namespace Hi_Trade.Tests;

public class AdminSeederTests
{
    private static TechScannerContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<TechScannerContext>()
            .UseInMemoryDatabase($"AdminSeederTests_{Guid.NewGuid()}")
            .Options;

        return new TechScannerContext(options);
    }

    [Fact]
    public async Task SeedAdminAsync_CreatesAdminWithHashedPassword_WhenNotExisting()
    {
        await using var context = CreateContext();
        var options = Options.Create(new AdminSeedOptions
        {
            Email = "  admin@techscanner.tn  ",
            Password = "StrongAdminPassword!2026",
            FullName = "Site Admin",
            Address = "Tunis"
        });

        var seeder = new AdminSeeder(context, options, NullLogger<AdminSeeder>.Instance);

        var created = await seeder.SeedAdminAsync();

        Assert.True(created);
        var admin = await context.Users.SingleAsync();
        Assert.Equal("admin@techscanner.tn", admin.Email);
        Assert.Equal("Site Admin", admin.FullName);
        Assert.Equal("Tunis", admin.Address);
        Assert.Equal(Roles.Admin, admin.Role);
        Assert.NotEqual(options.Value.Password, admin.Password);
        Assert.True(BCrypt.Net.BCrypt.Verify(options.Value.Password, admin.Password));
    }

    [Fact]
    public async Task SeedAdminAsync_DefaultsFullNameToAdministrator_WhenBlank()
    {
        await using var context = CreateContext();
        var options = Options.Create(new AdminSeedOptions
        {
            Email = "admin@techscanner.tn",
            Password = "StrongAdminPassword!2026",
            FullName = "   "
        });

        var seeder = new AdminSeeder(context, options, NullLogger<AdminSeeder>.Instance);

        var created = await seeder.SeedAdminAsync();

        Assert.True(created);
        var admin = await context.Users.SingleAsync();
        Assert.Equal("Administrator", admin.FullName);
        Assert.Equal(string.Empty, admin.Address);
    }

    [Theory]
    [InlineData("", "StrongAdminPassword!2026")]
    [InlineData("   ", "StrongAdminPassword!2026")]
    [InlineData("admin@techscanner.tn", "")]
    [InlineData("admin@techscanner.tn", "   ")]
    public async Task SeedAdminAsync_Skips_WhenCredentialsMissing(string email, string password)
    {
        await using var context = CreateContext();
        var options = Options.Create(new AdminSeedOptions
        {
            Email = email,
            Password = password
        });

        var seeder = new AdminSeeder(context, options, NullLogger<AdminSeeder>.Instance);

        var created = await seeder.SeedAdminAsync();

        Assert.False(created);
        Assert.Empty(context.Users);
    }

    [Fact]
    public async Task SeedAdminAsync_Skips_WhenAdminAlreadyExists_CaseInsensitive()
    {
        await using var context = CreateContext();
        var existingHash = BCrypt.Net.BCrypt.HashPassword("ExistingPassword!2026");
        context.Users.Add(new User
        {
            Email = "Admin@TechScanner.tn",
            Password = existingHash,
            FullName = "Existing Admin",
            Role = Roles.Admin
        });
        await context.SaveChangesAsync();

        var options = Options.Create(new AdminSeedOptions
        {
            Email = "admin@techscanner.tn",
            Password = "DifferentPassword!2026"
        });

        var seeder = new AdminSeeder(context, options, NullLogger<AdminSeeder>.Instance);

        var created = await seeder.SeedAdminAsync();

        Assert.False(created);
        var user = await context.Users.SingleAsync();
        Assert.Equal(existingHash, user.Password);
        Assert.Equal(Roles.Admin, user.Role);
    }

    [Fact]
    public async Task SeedAdminAsync_SkipsAndPreservesRole_WhenNonAdminUserAlreadyExists()
    {
        await using var context = CreateContext();
        context.Users.Add(new User
        {
            Email = "admin@techscanner.tn",
            Password = BCrypt.Net.BCrypt.HashPassword("UserPassword!2026"),
            FullName = "Regular User",
            Role = Roles.User
        });
        await context.SaveChangesAsync();

        var options = Options.Create(new AdminSeedOptions
        {
            Email = "admin@techscanner.tn",
            Password = "AdminPassword!2026"
        });

        var seeder = new AdminSeeder(context, options, NullLogger<AdminSeeder>.Instance);

        var created = await seeder.SeedAdminAsync();

        Assert.False(created);
        var user = await context.Users.SingleAsync();
        Assert.Equal(Roles.User, user.Role);
    }
}
