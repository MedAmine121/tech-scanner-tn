using System.Threading;
using System.Threading.Tasks;

namespace Hi_Trade.Services.Interfaces;

public interface IAdminSeeder
{
    Task<bool> SeedAdminAsync(CancellationToken ct = default);
}
