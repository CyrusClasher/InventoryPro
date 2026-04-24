using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using InventoryPro.Core.DTOs;
using InventoryPro.Core.Entities;
using InventoryPro.Core.Enums;
using InventoryPro.Core.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace InventoryPro.Infrastructure.Services;

// ─── Asset Service ────────────────────────────────────────────────────────────

public class AssetService : IAssetService
{
    private readonly IAssetRepository _assets;
    private readonly ICategoryRepository _categories;
    private readonly IUserRepository _users;
    private readonly ITransactionRepository _transactions;
    private readonly ILogger<AssetService> _logger;

    public AssetService(
        IAssetRepository assets,
        ICategoryRepository categories,
        IUserRepository users,
        ITransactionRepository transactions,
        ILogger<AssetService> logger)
    {
        _assets = assets;
        _categories = categories;
        _users = users;
        _transactions = transactions;
        _logger = logger;
    }

    public async Task<PagedResult<AssetDto>> GetAssetsAsync(
        int page, int pageSize, int? categoryId, AssetStatus? status)
    {
        var result = await _assets.GetAllAsync(page, pageSize, categoryId, status);
        return new PagedResult<AssetDto>
        {
            Items = result.Items.Select(MapToDto).ToList(),
            TotalCount = result.TotalCount,
            Page = result.Page,
            PageSize = result.PageSize
        };
    }

    public async Task<AssetDto?> GetAssetByIdAsync(int id)
    {
        var asset = await _assets.GetByIdAsync(id);
        return asset is null ? null : MapToDto(asset);
    }

    public async Task<AssetDto> CreateAssetAsync(CreateAssetRequest request)
    {
        // Validate category exists before creating asset
        var category = await _categories.GetByIdAsync(request.CategoryId)
            ?? throw new InvalidOperationException($"Category {request.CategoryId} not found.");

        var asset = new Asset
        {
            Name = request.Name,
            CategoryId = request.CategoryId,
            Status = AssetStatus.Available
        };

        var created = await _assets.CreateAsync(asset);
        created.Category = category; // attach for DTO mapping

        _logger.LogInformation("Asset created: {AssetId} - {AssetName}", created.Id, created.Name);
        return MapToDto(created);
    }

    public async Task<AssetDto?> UpdateAssetAsync(int id, UpdateAssetRequest request)
    {
        var asset = await _assets.GetByIdAsync(id);
        if (asset is null) return null;

        if (request.Name is not null) asset.Name = request.Name;
        if (request.CategoryId.HasValue)
        {
            _ = await _categories.GetByIdAsync(request.CategoryId.Value)
                ?? throw new InvalidOperationException($"Category {request.CategoryId} not found.");
            asset.CategoryId = request.CategoryId.Value;
        }
        if (request.Status.HasValue) asset.Status = request.Status.Value;

        await _assets.UpdateAsync(asset);

        // Re-fetch with navigation properties for DTO mapping
        var updated = await _assets.GetByIdAsync(id);
        return updated is null ? null : MapToDto(updated);
    }

    public async Task<bool> DeleteAssetAsync(int id)
    {
        var asset = await _assets.GetByIdAsync(id);
        if (asset is null) return false;

        if (asset.Status == AssetStatus.Assigned)
            throw new InvalidOperationException("Cannot delete an assigned asset. Return it first.");

        await _assets.DeleteAsync(asset);
        _logger.LogInformation("Asset deleted: {AssetId}", id);
        return true;
    }

    public async Task<AssetDto> AssignAssetAsync(int assetId, int userId)
    {
        var asset = await _assets.GetByIdAsync(assetId)
            ?? throw new InvalidOperationException($"Asset {assetId} not found.");

        if (asset.Status != AssetStatus.Available)
            throw new InvalidOperationException($"Asset '{asset.Name}' is not available for assignment (current status: {asset.Status}).");

        var user = await _users.GetByIdAsync(userId)
            ?? throw new InvalidOperationException($"User {userId} not found.");

        asset.Status = AssetStatus.Assigned;
        asset.AssignedToId = userId;
        await _assets.UpdateAsync(asset);

        // Write immutable audit record
        await _transactions.CreateAsync(new Transaction
        {
            AssetId = assetId,
            UserId = userId,
            Type = TransactionType.Assign,
            Timestamp = DateTimeOffset.UtcNow
        });

        _logger.LogInformation(
            "Asset {AssetId} assigned to user {UserId}", assetId, userId);

        asset.AssignedTo = user; // attach for DTO
        return MapToDto(asset);
    }

    public async Task<AssetDto> ReturnAssetAsync(int assetId, int userId)
    {
        var asset = await _assets.GetByIdAsync(assetId)
            ?? throw new InvalidOperationException($"Asset {assetId} not found.");

        if (asset.Status != AssetStatus.Assigned)
            throw new InvalidOperationException($"Asset '{asset.Name}' is not currently assigned.");

        var user = await _users.GetByIdAsync(userId)
            ?? throw new InvalidOperationException($"User {userId} not found.");

        asset.Status = AssetStatus.Available;
        asset.AssignedToId = null;
        await _assets.UpdateAsync(asset);

        await _transactions.CreateAsync(new Transaction
        {
            AssetId = assetId,
            UserId = userId,
            Type = TransactionType.Return,
            Timestamp = DateTimeOffset.UtcNow
        });

        _logger.LogInformation(
            "Asset {AssetId} returned by user {UserId}", assetId, userId);

        asset.AssignedTo = null;
        return MapToDto(asset);
    }

    // ── Private Helpers ───────────────────────────────────────────────────────

    private static AssetDto MapToDto(Asset a) => new()
    {
        Id = a.Id,
        Name = a.Name,
        CategoryId = a.CategoryId,
        CategoryName = a.Category?.Name ?? string.Empty,
        Status = a.Status.ToString(),
        AssignedToId = a.AssignedToId,
        AssignedToName = a.AssignedTo?.Name
    };
}

// ─── Auth Service ─────────────────────────────────────────────────────────────

public class AuthService : IAuthService
{
    private readonly IUserRepository _users;
    private readonly IConfiguration _config;
    private readonly ILogger<AuthService> _logger;

    public AuthService(IUserRepository users, IConfiguration config, ILogger<AuthService> logger)
    {
        _users = users;
        _config = config;
        _logger = logger;
    }

    public async Task<AuthResponse?> LoginAsync(LoginRequest request)
    {
        var user = await _users.GetByEmailAsync(request.Email);
        if (user is null || !BCrypt.Net.BCrypt.Verify(request.Password, user.PasswordHash))
        {
            _logger.LogWarning("Failed login attempt for email: {Email}", request.Email);
            return null; // caller returns 401
        }

        var token = GenerateJwtToken(user);

        _logger.LogInformation("User {Email} logged in successfully", user.Email);
        return token;
    }

    private AuthResponse GenerateJwtToken(User user)
    {
        var jwtSettings = _config.GetSection("Jwt");
        var key = new SymmetricSecurityKey(
            Encoding.UTF8.GetBytes(jwtSettings["Key"]!));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var expiry = DateTime.UtcNow.AddMinutes(
            double.Parse(jwtSettings["ExpiryMinutes"] ?? "60"));

        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new Claim(JwtRegisteredClaimNames.Email, user.Email),
            new Claim(ClaimTypes.Role, user.Role.ToString()),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };

        var token = new JwtSecurityToken(
            issuer: jwtSettings["Issuer"],
            audience: jwtSettings["Audience"],
            claims: claims,
            expires: expiry,
            signingCredentials: credentials);

        return new AuthResponse
        {
            Token = new JwtSecurityTokenHandler().WriteToken(token),
            Email = user.Email,
            Role = user.Role.ToString(),
            ExpiresAt = expiry
        };
    }
}

// ─── Report Service ───────────────────────────────────────────────────────────

public class ReportService : IReportService
{
    private readonly IAssetRepository _assets;
    private readonly ITransactionRepository _transactions;
    private readonly IMemoryCache _cache;
    private readonly ILogger<ReportService> _logger;

    // Cache key and TTL — reports are expensive aggregations; 2 min is a good balance
    private const string CacheKey = "report_summary";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(2);

    public ReportService(
        IAssetRepository assets,
        ITransactionRepository transactions,
        IMemoryCache cache,
        ILogger<ReportService> logger)
    {
        _assets = assets;
        _transactions = transactions;
        _cache = cache;
        _logger = logger;
    }

    public async Task<ReportSummaryDto> GetSummaryAsync()
    {
        // Try to serve from cache first — avoids DB hits on repeated requests
        if (_cache.TryGetValue(CacheKey, out ReportSummaryDto? cached) && cached is not null)
        {
            _logger.LogDebug("Report summary served from cache");
            return cached;
        }

        _logger.LogDebug("Generating fresh report summary from DB");

        // Fetch all assets (no page limit) for aggregation
        var allAssets = await _assets.GetAllAsync(1, int.MaxValue, null, null);
        var recentTx = await _transactions.GetRecentAsync(10);

        var summary = new ReportSummaryDto
        {
            TotalAssets = allAssets.TotalCount,
            AvailableAssets = allAssets.Items.Count(a => a.Status == AssetStatus.Available),
            AssignedAssets = allAssets.Items.Count(a => a.Status == AssetStatus.Assigned),
            ByCategory = allAssets.Items
                .GroupBy(a => a.Category?.Name ?? "Unknown")
                .Select(g => new CategorySummary { CategoryName = g.Key, Count = g.Count() })
                .OrderBy(c => c.CategoryName)
                .ToList(),
            RecentTransactions = recentTx.Select(t => new RecentTransactionDto
            {
                Id = t.Id,
                AssetName = t.Asset?.Name ?? string.Empty,
                UserName = t.User?.Name ?? string.Empty,
                Type = t.Type.ToString(),
                Timestamp = t.Timestamp
            }).ToList()
        };

        _cache.Set(CacheKey, summary, CacheTtl);
        return summary;
    }
}
