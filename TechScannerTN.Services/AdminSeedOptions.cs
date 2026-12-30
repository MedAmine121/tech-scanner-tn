namespace Hi_Trade.Services;

public sealed class AdminSeedOptions
{
    public const string SectionName = "AdminSeed";

    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string FullName { get; set; } = "Administrator";
    public string Address { get; set; } = string.Empty;
}
