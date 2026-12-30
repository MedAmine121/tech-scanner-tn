using Hi_Trade.DAL;
using Hi_Trade.DAL.Entities;
using Hi_Trade.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Hi_Trade.Services.Services;

public class AdminSeeder : IAdminSeeder
{
    private readonly TechScannerContext _context;
    private readonly AdminSeedOptions _options;
    private readonly ILogger<AdminSeeder> _logger;

    public AdminSeeder(
        TechScannerContext context,
        IOptions<AdminSeedOptions> options,
        ILogger<AdminSeeder> logger)
    {
        _context = context;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<bool> SeedAdminAsync(CancellationToken ct = default)
    {
        var email = _options.Email?.Trim();
        var password = _options.Password;

        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            _logger.LogWarning(
                "Admin seeding skipped: {SectionName}:Email or {SectionName}:Password is not configured.",
                AdminSeedOptions.SectionName,
                AdminSeedOptions.SectionName);
            return false;
        }

        var normalizedEmail = email.ToLowerInvariant();
        var existingUser = await _context.Users
            .FirstOrDefaultAsync(u => u.Email.ToLower() == normalizedEmail, ct);

        if (existingUser is not null)
        {
            if (existingUser.Role == Roles.Admin)
            {
                _logger.LogInformation("Admin user {Email} already exists. Skipping seed.", existingUser.Email);
            }
            else
            {
                _logger.LogWarning(
                    "User {Email} already exists with role {Role}; skipping admin seed.",
                    existingUser.Email,
                    existingUser.Role);
            }

            return false;
        }

        var fullName = string.IsNullOrWhiteSpace(_options.FullName)
            ? "Administrator"
            : _options.FullName.Trim();

        var admin = new User
        {
            Email = email,
            Password = BCrypt.Net.BCrypt.HashPassword(password),
            FullName = fullName,
            Address = _options.Address?.Trim() ?? string.Empty,
            Role = Roles.Admin,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _context.Users.Add(admin);
        await _context.SaveChangesAsync(ct);

        _logger.LogInformation("Seeded admin user {Email}.", admin.Email);
        return true;
    }
}
