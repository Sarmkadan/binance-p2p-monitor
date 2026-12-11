#nullable enable
using BinanceP2pMonitor.Repositories;
using BinanceP2pMonitor.Services;
using Microsoft.Extensions.Logging;

namespace BinanceP2pMonitor.Tests;

/// <summary>
/// Contains unit tests for the <see cref="DatabaseCleanupService"/> class.
/// </summary>
public class DatabaseCleanupServiceTests
{
    private readonly Mock<IHistoryRepository> _repoMock = new();
    private readonly ILogger<DatabaseCleanupService> _logger = Mock.Of<ILogger<DatabaseCleanupService>>();

    private DatabaseCleanupService CreateService() => new(_repoMock.Object, _logger);

    /// <summary>
    /// Verifies that <see cref="DatabaseCleanupService.DeleteOldRecordsAsync"/> reports the repository's affected-row count
    /// rather than deriving it from a before/after count difference.
    /// </summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous test execution.</returns>
    [Fact]
    public async Task DeleteOldRecordsAsync_ReturnsAffectedRowCountFromRepository()
    {
        // Arrange: the total stays constant, so a before/after diff would report 0
        _repoMock.Setup(r => r.DeleteOldRecordsCountAsync(30)).ReturnsAsync(7);
        _repoMock.Setup(r => r.GetTotalHistoryCountAsync()).ReturnsAsync(93L);

        // Act
        var deleted = await CreateService().DeleteOldRecordsAsync(30).ConfigureAwait(false);

        // Assert
        deleted.Should().Be(7);
        _repoMock.Verify(r => r.DeleteOldRecordsCountAsync(30), Times.Once);
    }

    /// <summary>
    /// Verifies that <see cref="DatabaseCleanupService.TrimToMaxRecordsAsync"/> passes the cap to the repository and returns its trim count.
    /// </summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous test execution.</returns>
    [Fact]
    public async Task TrimToMaxRecordsAsync_ReturnsRepositoryTrimCount()
    {
        // Arrange
        _repoMock.Setup(r => r.TrimToMaxRecordsAsync(100)).ReturnsAsync(4);

        // Act
        var trimmed = await CreateService().TrimToMaxRecordsAsync(100).ConfigureAwait(false);

        // Assert
        trimmed.Should().Be(4);
        _repoMock.Verify(r => r.TrimToMaxRecordsAsync(100), Times.Once);
    }
}
