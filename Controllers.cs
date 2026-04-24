using System.Security.Claims;
using InventoryPro.Core.DTOs;
using InventoryPro.Core.Enums;
using InventoryPro.Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace InventoryPro.API.Controllers;

// ─── Auth Controller ──────────────────────────────────────────────────────────

[ApiController]
[Route("api/auth")]
public class AuthController : ControllerBase
{
    private readonly IAuthService _authService;

    public AuthController(IAuthService authService) => _authService = authService;

    /// <summary>
    /// Authenticate and receive a JWT bearer token.
    /// </summary>
    /// <remarks>
    /// Seed credentials: admin@inventorypro.com / Admin@123
    /// </remarks>
    [HttpPost("login")]
    [ProducesResponseType(typeof(AuthResponse), 200)]
    [ProducesResponseType(401)]
    public async Task<IActionResult> Login([FromBody] LoginRequest request)
    {
        var result = await _authService.LoginAsync(request);
        if (result is null)
            return Unauthorized(new { message = "Invalid email or password." });

        return Ok(result);
    }
}

// ─── Assets Controller ────────────────────────────────────────────────────────

[ApiController]
[Route("api/assets")]
[Authorize] // All asset endpoints require authentication
public class AssetsController : ControllerBase
{
    private readonly IAssetService _assetService;

    public AssetsController(IAssetService assetService) => _assetService = assetService;

    /// <summary>
    /// List assets with optional filtering and pagination.
    /// </summary>
    /// <param name="page">Page number (default: 1)</param>
    /// <param name="pageSize">Items per page (default: 10, max: 100)</param>
    /// <param name="categoryId">Filter by category</param>
    /// <param name="status">Filter by status (0=Available, 1=Assigned, 2=UnderMaintenance, 3=Retired)</param>
    [HttpGet]
    [ProducesResponseType(typeof(PagedResult<AssetDto>), 200)]
    public async Task<IActionResult> GetAll(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        [FromQuery] int? categoryId = null,
        [FromQuery] AssetStatus? status = null)
    {
        // Guard against abuse — cap page size
        pageSize = Math.Clamp(pageSize, 1, 100);
        page = Math.Max(1, page);

        var result = await _assetService.GetAssetsAsync(page, pageSize, categoryId, status);
        return Ok(result);
    }

    /// <summary>Get a single asset by ID.</summary>
    [HttpGet("{id:int}")]
    [ProducesResponseType(typeof(AssetDto), 200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> GetById(int id)
    {
        var asset = await _assetService.GetAssetByIdAsync(id);
        return asset is null ? NotFound() : Ok(asset);
    }

    /// <summary>Create a new asset. Admin only.</summary>
    [HttpPost]
    [Authorize(Roles = "Admin")]
    [ProducesResponseType(typeof(AssetDto), 201)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> Create([FromBody] CreateAssetRequest request)
    {
        var created = await _assetService.CreateAssetAsync(request);
        return CreatedAtAction(nameof(GetById), new { id = created.Id }, created);
    }

    /// <summary>Update an existing asset. Admin only.</summary>
    [HttpPut("{id:int}")]
    [Authorize(Roles = "Admin")]
    [ProducesResponseType(typeof(AssetDto), 200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateAssetRequest request)
    {
        var updated = await _assetService.UpdateAssetAsync(id, request);
        return updated is null ? NotFound() : Ok(updated);
    }

    /// <summary>Delete an asset. Admin only. Asset must not be currently assigned.</summary>
    [HttpDelete("{id:int}")]
    [Authorize(Roles = "Admin")]
    [ProducesResponseType(204)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Delete(int id)
    {
        var deleted = await _assetService.DeleteAssetAsync(id);
        return deleted ? NoContent() : NotFound();
    }

    /// <summary>
    /// Assign an asset to a user.
    /// Creates a Transaction record and flips asset status to Assigned.
    /// </summary>
    [HttpPost("{id:int}/assign")]
    [Authorize(Roles = "Admin,Manager")]
    [ProducesResponseType(typeof(AssetDto), 200)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> Assign(int id, [FromBody] AssignAssetRequest request)
    {
        var updated = await _assetService.AssignAssetAsync(id, request.UserId);
        return Ok(updated);
    }

    /// <summary>
    /// Return an assigned asset.
    /// Creates a Transaction record and flips asset status back to Available.
    /// </summary>
    [HttpPost("{id:int}/return")]
    [Authorize(Roles = "Admin,Manager")]
    [ProducesResponseType(typeof(AssetDto), 200)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> Return(int id, [FromBody] AssignAssetRequest request)
    {
        var updated = await _assetService.ReturnAssetAsync(id, request.UserId);
        return Ok(updated);
    }
}

// ─── Reports Controller ───────────────────────────────────────────────────────

[ApiController]
[Route("api/reports")]
[Authorize]
public class ReportsController : ControllerBase
{
    private readonly IReportService _reportService;

    public ReportsController(IReportService reportService) => _reportService = reportService;

    /// <summary>
    /// Returns a summary dashboard: totals, category breakdown, recent transactions.
    /// Results are cached for 2 minutes.
    /// </summary>
    [HttpGet("summary")]
    [ProducesResponseType(typeof(ReportSummaryDto), 200)]
    public async Task<IActionResult> GetSummary()
    {
        var summary = await _reportService.GetSummaryAsync();
        return Ok(summary);
    }
}
