using InventoryPro.Core.DTOs;
using InventoryPro.Core.Entities;
using InventoryPro.Core.Enums;
using InventoryPro.Core.Interfaces;
using InventoryPro.Infrastructure.Services;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace InventoryPro.Tests.Services;

/// <summary>
/// Unit tests for AssetService.
/// All dependencies are mocked — no database, no HTTP, no I/O.
///
/// Pattern: Arrange → Act → Assert
/// Naming: MethodName_Scenario_ExpectedBehavior
/// </summary>
public class AssetServiceTests
{
    // ── Shared Mocks ──────────────────────────────────────────────────────────
    private readonly Mock<IAssetRepository> _mockAssetRepo = new();
    private readonly Mock<ICategoryRepository> _mockCategoryRepo = new();
    private readonly Mock<IUserRepository> _mockUserRepo = new();
    private readonly Mock<ITransactionRepository> _mockTxRepo = new();
    private readonly Mock<ILogger<AssetService>> _mockLogger = new();

    private AssetService CreateService() => new(
        _mockAssetRepo.Object,
        _mockCategoryRepo.Object,
        _mockUserRepo.Object,
        _mockTxRepo.Object,
        _mockLogger.Object);

    // ── Helper Factories ──────────────────────────────────────────────────────

    private static Asset MakeAsset(int id = 1, AssetStatus status = AssetStatus.Available) => new()
    {
        Id = id,
        Name = $"Asset-{id}",
        CategoryId = 1,
        Category = new Category { Id = 1, Name = "Laptops" },
        Status = status
    };

    private static User MakeUser(int id = 10) => new()
    {
        Id = id,
        Name = "Test User",
        Email = "test@test.com",
        Role = UserRole.Manager
    };

    private static Category MakeCategory(int id = 1) => new()
    {
        Id = id,
        Name = "Laptops"
    };

    // ─────────────────────────────────────────────────────────────────────────
    // CreateAsset Tests
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CreateAssetAsync_ValidRequest_ReturnsAssetDto()
    {
        // Arrange
        var category = MakeCategory();
        var request = new CreateAssetRequest { Name = "Dell XPS 15", CategoryId = 1 };

        _mockCategoryRepo.Setup(r => r.GetByIdAsync(1)).ReturnsAsync(category);
        _mockAssetRepo.Setup(r => r.CreateAsync(It.IsAny<Asset>()))
            .ReturnsAsync((Asset a) => { a.Id = 99; a.Category = category; return a; });

        var service = CreateService();

        // Act
        var result = await service.CreateAssetAsync(request);

        // Assert
        Assert.NotNull(result);
        Assert.Equal("Dell XPS 15", result.Name);
        Assert.Equal("Laptops", result.CategoryName);
        Assert.Equal("Available", result.Status);
        _mockAssetRepo.Verify(r => r.CreateAsync(It.IsAny<Asset>()), Times.Once);
    }

    [Fact]
    public async Task CreateAssetAsync_InvalidCategory_ThrowsInvalidOperationException()
    {
        // Arrange — category doesn't exist
        _mockCategoryRepo.Setup(r => r.GetByIdAsync(999)).ReturnsAsync((Category?)null);
        var service = CreateService();

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateAssetAsync(new CreateAssetRequest { Name = "Test", CategoryId = 999 }));

        // Ensure no asset was persisted
        _mockAssetRepo.Verify(r => r.CreateAsync(It.IsAny<Asset>()), Times.Never);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Assign Tests
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AssignAssetAsync_AvailableAsset_SetsStatusAndCreatesTransaction()
    {
        // Arrange
        var asset = MakeAsset(status: AssetStatus.Available);
        var user = MakeUser();

        _mockAssetRepo.Setup(r => r.GetByIdAsync(1)).ReturnsAsync(asset);
        _mockUserRepo.Setup(r => r.GetByIdAsync(10)).ReturnsAsync(user);
        _mockAssetRepo.Setup(r => r.UpdateAsync(It.IsAny<Asset>())).Returns(Task.CompletedTask);
        _mockTxRepo.Setup(r => r.CreateAsync(It.IsAny<Transaction>()))
            .ReturnsAsync((Transaction t) => t);

        var service = CreateService();

        // Act
        var result = await service.AssignAssetAsync(1, 10);

        // Assert
        Assert.Equal("Assigned", result.Status);
        Assert.Equal(10, result.AssignedToId);
        _mockTxRepo.Verify(
            r => r.CreateAsync(It.Is<Transaction>(t =>
                t.AssetId == 1 &&
                t.UserId == 10 &&
                t.Type == TransactionType.Assign)),
            Times.Once);
    }

    [Fact]
    public async Task AssignAssetAsync_AssetAlreadyAssigned_ThrowsInvalidOperationException()
    {
        // Arrange — asset is already assigned
        var asset = MakeAsset(status: AssetStatus.Assigned);
        _mockAssetRepo.Setup(r => r.GetByIdAsync(1)).ReturnsAsync(asset);
        _mockUserRepo.Setup(r => r.GetByIdAsync(10)).ReturnsAsync(MakeUser());

        var service = CreateService();

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.AssignAssetAsync(1, 10));

        // Should not write a transaction for a failed assign
        _mockTxRepo.Verify(r => r.CreateAsync(It.IsAny<Transaction>()), Times.Never);
    }

    [Fact]
    public async Task AssignAssetAsync_AssetNotFound_ThrowsInvalidOperationException()
    {
        _mockAssetRepo.Setup(r => r.GetByIdAsync(999)).ReturnsAsync((Asset?)null);
        var service = CreateService();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.AssignAssetAsync(999, 10));
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Return Tests
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ReturnAssetAsync_AssignedAsset_SetsStatusAvailableAndCreatesTransaction()
    {
        var asset = MakeAsset(status: AssetStatus.Assigned);
        asset.AssignedToId = 10;

        _mockAssetRepo.Setup(r => r.GetByIdAsync(1)).ReturnsAsync(asset);
        _mockUserRepo.Setup(r => r.GetByIdAsync(10)).ReturnsAsync(MakeUser());
        _mockAssetRepo.Setup(r => r.UpdateAsync(It.IsAny<Asset>())).Returns(Task.CompletedTask);
        _mockTxRepo.Setup(r => r.CreateAsync(It.IsAny<Transaction>()))
            .ReturnsAsync((Transaction t) => t);

        var service = CreateService();

        var result = await service.ReturnAssetAsync(1, 10);

        Assert.Equal("Available", result.Status);
        Assert.Null(result.AssignedToId);
        _mockTxRepo.Verify(
            r => r.CreateAsync(It.Is<Transaction>(t =>
                t.Type == TransactionType.Return)),
            Times.Once);
    }

    [Fact]
    public async Task ReturnAssetAsync_NotAssigned_ThrowsInvalidOperationException()
    {
        var asset = MakeAsset(status: AssetStatus.Available);
        _mockAssetRepo.Setup(r => r.GetByIdAsync(1)).ReturnsAsync(asset);
        _mockUserRepo.Setup(r => r.GetByIdAsync(10)).ReturnsAsync(MakeUser());

        var service = CreateService();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ReturnAssetAsync(1, 10));
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Delete Tests
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task DeleteAssetAsync_AvailableAsset_ReturnsTrue()
    {
        var asset = MakeAsset(status: AssetStatus.Available);
        _mockAssetRepo.Setup(r => r.GetByIdAsync(1)).ReturnsAsync(asset);
        _mockAssetRepo.Setup(r => r.DeleteAsync(asset)).Returns(Task.CompletedTask);

        var service = CreateService();

        var result = await service.DeleteAssetAsync(1);

        Assert.True(result);
        _mockAssetRepo.Verify(r => r.DeleteAsync(asset), Times.Once);
    }

    [Fact]
    public async Task DeleteAssetAsync_AssignedAsset_ThrowsInvalidOperationException()
    {
        var asset = MakeAsset(status: AssetStatus.Assigned);
        _mockAssetRepo.Setup(r => r.GetByIdAsync(1)).ReturnsAsync(asset);

        var service = CreateService();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.DeleteAssetAsync(1));

        _mockAssetRepo.Verify(r => r.DeleteAsync(It.IsAny<Asset>()), Times.Never);
    }

    [Fact]
    public async Task DeleteAssetAsync_NotFound_ReturnsFalse()
    {
        _mockAssetRepo.Setup(r => r.GetByIdAsync(999)).ReturnsAsync((Asset?)null);

        var service = CreateService();

        var result = await service.DeleteAssetAsync(999);

        Assert.False(result);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Pagination Tests
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task GetAssetsAsync_ReturnsPagedResult()
    {
        var assets = Enumerable.Range(1, 3).Select(i => MakeAsset(i)).ToList();
        _mockAssetRepo.Setup(r => r.GetAllAsync(1, 10, null, null))
            .ReturnsAsync(new PagedResult<Asset>
            {
                Items = assets,
                TotalCount = 25,
                Page = 1,
                PageSize = 10
            });

        var service = CreateService();

        var result = await service.GetAssetsAsync(1, 10, null, null);

        Assert.Equal(25, result.TotalCount);
        Assert.Equal(3, result.Items.Count);
        Assert.Equal(3, result.TotalPages); // ceil(25/10)
    }
}
