using InventoryPro.Core.DTOs;
using InventoryPro.Core.Entities;
using InventoryPro.Core.Enums;
using InventoryPro.Core.Interfaces;
using InventoryPro.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace InventoryPro.Infrastructure.Repositories;

// ─── Asset Repository ─────────────────────────────────────────────────────────

public class AssetRepository : IAssetRepository
{
    private readonly AppDbContext _db;

    public AssetRepository(AppDbContext db) => _db = db;

    public async Task<PagedResult<Asset>> GetAllAsync(
        int page, int pageSize, int? categoryId, AssetStatus? status)
    {
        // Start with a base query that eager-loads navigation properties
        // needed by the service layer to build DTOs — one query, no N+1.
        var query = _db.Assets
            .Include(a => a.Category)
            .Include(a => a.AssignedTo)
            .AsNoTracking() // read-only path — skip change tracking for perf
            .AsQueryable();

        // Apply optional server-side filters
        if (categoryId.HasValue)
            query = query.Where(a => a.CategoryId == categoryId.Value);

        if (status.HasValue)
            query = query.Where(a => a.Status == status.Value);

        var totalCount = await query.CountAsync();

        var items = await query
            .OrderBy(a => a.Id)                      // stable ordering required for pagination
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        return new PagedResult<Asset>
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };
    }

    public async Task<Asset?> GetByIdAsync(int id) =>
        await _db.Assets
            .Include(a => a.Category)
            .Include(a => a.AssignedTo)
            .FirstOrDefaultAsync(a => a.Id == id);

    public async Task<Asset> CreateAsync(Asset asset)
    {
        _db.Assets.Add(asset);
        await _db.SaveChangesAsync();
        return asset;
    }

    public async Task UpdateAsync(Asset asset)
    {
        _db.Assets.Update(asset);
        await _db.SaveChangesAsync();
    }

    public async Task DeleteAsync(Asset asset)
    {
        _db.Assets.Remove(asset);
        await _db.SaveChangesAsync();
    }
}

// ─── User Repository ──────────────────────────────────────────────────────────

public class UserRepository : IUserRepository
{
    private readonly AppDbContext _db;

    public UserRepository(AppDbContext db) => _db = db;

    public async Task<User?> GetByEmailAsync(string email) =>
        await _db.Users.FirstOrDefaultAsync(u => u.Email == email.ToLower());

    public async Task<User?> GetByIdAsync(int id) =>
        await _db.Users.FindAsync(id);

    public async Task<User> CreateAsync(User user)
    {
        _db.Users.Add(user);
        await _db.SaveChangesAsync();
        return user;
    }
}

// ─── Category Repository ──────────────────────────────────────────────────────

public class CategoryRepository : ICategoryRepository
{
    private readonly AppDbContext _db;

    public CategoryRepository(AppDbContext db) => _db = db;

    public async Task<List<Category>> GetAllAsync() =>
        await _db.Categories.AsNoTracking().OrderBy(c => c.Name).ToListAsync();

    public async Task<Category?> GetByIdAsync(int id) =>
        await _db.Categories.FindAsync(id);
}

// ─── Transaction Repository ───────────────────────────────────────────────────

public class TransactionRepository : ITransactionRepository
{
    private readonly AppDbContext _db;

    public TransactionRepository(AppDbContext db) => _db = db;

    public async Task<Transaction> CreateAsync(Transaction transaction)
    {
        _db.Transactions.Add(transaction);
        await _db.SaveChangesAsync();
        return transaction;
    }

    /// <summary>
    /// Fetches the most recent transactions ordered by timestamp descending.
    /// Joins Asset and User to avoid N+1 when building report DTOs.
    /// </summary>
    public async Task<List<Transaction>> GetRecentAsync(int count) =>
        await _db.Transactions
            .Include(t => t.Asset)
            .Include(t => t.User)
            .AsNoTracking()
            .OrderByDescending(t => t.Timestamp)
            .Take(count)
            .ToListAsync();
}
