using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Hi_Trade.Models.DTOs;
using Hi_Trade.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Hi_Trade.Controllers;

[ApiController]
[Route("api/brands")]
public sealed class BrandsController : ControllerBase
{
    private readonly IProductCatalogService _catalogService;

    public BrandsController(IProductCatalogService catalogService)
    {
        _catalogService = catalogService;
    }

    /// <summary>
    /// Gets all brands present in the canonical product catalog along with product counts.
    /// </summary>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<FilterOptionDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<FilterOptionDto>>> GetBrands(CancellationToken cancellationToken)
    {
        var options = await _catalogService.GetFilterOptionsAsync(cancellationToken);
        return Ok(options.Brands);
    }
}
