#nullable enable
using BinanceP2pMonitor.Data;
using BinanceP2pMonitor.Models;
using BinanceP2pMonitor.Repositories;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BinanceP2pMonitor.Tests;

/// <summary>
/// Contains unit tests for the <see cref="HistoryRepository"/> class.
/// </summary>
public class HistoryRepositoryTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DatabaseContext _context;
    private readonly HistoryRepository _historyRepository;

    /// <summary>
    /// Initializes a new instance of <see cref="HistoryRepositoryTests"/> and sets up an in‑memory SQLite database.
    /// </summary>
    public HistoryRepositoryTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new DatabaseContext(_connection);
        _historyRepository = new HistoryRepository(_context);

        _context.ExecuteCommand(@"
            CREATE TABLE PriceHistory (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                PriceId INTEGER NOT NULL,
                Asset TEXT NOT NULL,
                Fiat TEXT NOT NULL,
                BuyPrice REAL NOT NULL,
                SellPrice REAL NOT NULL,
                RecordedAt TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                SpreadPercentage REAL NOT NULL,
                PriceChangePercent REAL NOT NULL,
                Notes TEXT
            );");
        _context.ExecuteCommand(@"
            CREATE TABLE PriceAlerts (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Asset TEXT NOT NULL,
                Fiat TEXT NOT NULL,
                AlertType INTEGER NOT NULL,
                Threshold REAL NOT NULL,
                Condition INTEGER NOT NULL,
                IsEnabled INTEGER NOT NULL,
                UserId INTEGER NOT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL,
                LastTriggeredAt INTEGER,
                TriggerCount INTEGER NOT NULL,
                Notes TEXT
            );");
    }

    /// <summary>
    /// Disposes the SQLite connection and releases resources.
    /// </summary>
    public void Dispose()
    {
        _connection.Close();
        _connection.Dispose();
    }

    private PriceHistory CreateTestPriceHistory(
        string asset = "USDT",
        string fiat = "UAH",
        decimal buyPrice = 38.0m,
        decimal sellPrice = 38.5m,
        DateTime? recordedAt = null)
    {
        return new PriceHistory
        {
            PriceId = 1,
            Asset = asset,
            Fiat = fiat,
            BuyPrice = buyPrice,
            SellPrice = sellPrice,
            RecordedAt = recordedAt ?? DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            SpreadPercentage = 1.0m,
            PriceChangePercent = 0.5m,
            Notes = "Test History"
        };
    }

    /// <summary>
    /// Verifies that <see cref="HistoryRepository.AddAsync"/> adds a history record and returns a generated identifier.
    /// </summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous test execution.</returns>
    [Fact]
    public async Task AddAsync_ShouldAddHistoryAndReturnId()
    {
        // Arrange
        var history = CreateTestPriceHistory();

        // Act
        var id = await _historyRepository.AddAsync(history).ConfigureAwait(false);

        // Assert
        id.Should().BeGreaterThan(0);
        var storedHistory = await _historyRepository.GetByIdAsync(id).ConfigureAwait(false);
        storedHistory.Should().NotBeNull();
        storedHistory!.Asset.Should().Be(history.Asset);
        storedHistory.BuyPrice.Should().Be(history.BuyPrice);
    }

    /// <summary>
    /// Ensures that <see cref="HistoryRepository.GetByIdAsync"/> returns the stored history when it exists.
    /// </summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous test execution.</returns>
    [Fact]
    public async Task GetByIdAsync_ShouldReturnHistory_WhenHistoryExists()
    {
        // Arrange
        var history = CreateTestPriceHistory();
        var id = await _historyRepository.AddAsync(history).ConfigureAwait(false);

        // Act
        var storedHistory = await _historyRepository.GetByIdAsync(id).ConfigureAwait(false);

        // Assert
        storedHistory.Should().NotBeNull();
        storedHistory!.Id.Should().Be(id);
    }

    /// <summary>
    /// Ensures that <see cref="HistoryRepository.GetByIdAsync"/> returns <c>null</c> when the requested history does not exist.
    /// </summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous test execution.</returns>
    [Fact]
    public async Task GetByIdAsync_ShouldReturnNull_WhenHistoryDoesNotExist()
    {
        // Act
        var storedHistory = await _historyRepository.GetByIdAsync(999).ConfigureAwait(false);

        // Assert
        storedHistory.Should().BeNull();
    }

    /// <summary>
    /// Verifies that <see cref="HistoryRepository.GetHistoryByAssetAndFiatAsync"/> returns only records for the specified asset and fiat within the given time window.
    /// </summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous test execution.</returns>
    [Fact]
    public async Task GetHistoryByAssetAndFiatAsync_ShouldReturnHistoryForAssetAndFiatWithinHours()
    {
        // Arrange
        var asset = "USDT";
        var fiat = "UAH";
        await _historyRepository.AddAsync(CreateTestPriceHistory(asset, fiat, recordedAt: DateTime.UtcNow.AddHours(-1))).ConfigureAwait(false);
        await _historyRepository.AddAsync(CreateTestPriceHistory(asset, fiat, recordedAt: DateTime.UtcNow.AddHours(-3))).ConfigureAwait(false);
        await _historyRepository.AddAsync(CreateTestPriceHistory("BTC", "USD", recordedAt: DateTime.UtcNow.AddHours(-1))).ConfigureAwait(false); // Different asset/fiat
        await _historyRepository.AddAsync(CreateTestPriceHistory(asset, fiat, recordedAt: DateTime.UtcNow.AddHours(-25))).ConfigureAwait(false); // Too old

        // Act
        var history = await _historyRepository.GetHistoryByAssetAndFiatAsync(asset, fiat, hours: 24).ConfigureAwait(false);

        // Assert
        history.Should().HaveCount(2);
        history.Should().AllSatisfy(h =>
        {
            h.Asset.Should().Be(asset);
            h.Fiat.Should().Be(fiat);
            h.RecordedAt.Should().BeAfter(DateTime.UtcNow.AddHours(-25));
        });
    }

    /// <summary>
    /// Confirms that <see cref="HistoryRepository.DeleteOldRecordsAsync"/> removes records older than the specified number of days.
    /// </summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous test execution.</returns>
    [Fact]
    public async Task DeleteOldRecordsAsync_ShouldDeleteRecordsOlderThanDays()
    {
        // Arrange
        await _historyRepository.AddAsync(CreateTestPriceHistory(recordedAt: DateTime.UtcNow.AddDays(-5))).ConfigureAwait(false);
        await _historyRepository.AddAsync(CreateTestPriceHistory(recordedAt: DateTime.UtcNow.AddDays(-1))).ConfigureAwait(false);

        // Act
        var result = await _historyRepository.DeleteOldRecordsAsync(daysOld: 3).ConfigureAwait(false);

        // Assert
        result.Should().BeTrue();
        var count = await _historyRepository.GetTotalHistoryCountAsync().ConfigureAwait(false);
        count.Should().Be(1);
    }

    /// <summary>
    /// Checks that <see cref="HistoryRepository.GetTotalHistoryCountAsync"/> returns the correct total number of history records.
    /// </summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous test execution.</returns>
    [Fact]
    public async Task GetTotalHistoryCountAsync_ShouldReturnCorrectCount()
    {
        // Arrange
        await _historyRepository.AddAsync(CreateTestPriceHistory()).ConfigureAwait(false);
        await _historyRepository.AddAsync(CreateTestPriceHistory()).ConfigureAwait(false);

        // Act
        var count = await _historyRepository.GetTotalHistoryCountAsync().ConfigureAwait(false);

        // Assert
        count.Should().Be(2);
    }

    /// <summary>
    /// Validates that <see cref="HistoryRepository.GetHighestPriceAsync"/> returns the highest sell price within the specified time window.
    /// </summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous test execution.</returns>
    [Fact]
    public async Task GetHighestPriceAsync_ShouldReturnHighestPrice_WithinHours()
    {
        // Arrange
        var asset = "USDT";
        var fiat = "UAH";
        await _historyRepository.AddAsync(CreateTestPriceHistory(asset, fiat, buyPrice: 38.0m, sellPrice: 38.5m, recordedAt: DateTime.UtcNow.AddHours(-1))).ConfigureAwait(false);
        await _historyRepository.AddAsync(CreateTestPriceHistory(asset, fiat, buyPrice: 39.0m, sellPrice: 39.5m, recordedAt: DateTime.UtcNow.AddHours(-2))).ConfigureAwait(false);
        await _historyRepository.AddAsync(CreateTestPriceHistory(asset, fiat, buyPrice: 37.0m, sellPrice: 37.5m, recordedAt: DateTime.UtcNow.AddHours(-3))).ConfigureAwait(false);

        // Act
        var highestPrice = await _historyRepository.GetHighestPriceAsync(asset, fiat, 24).ConfigureAwait(false);

        // Assert
        highestPrice.Should().Be(39.5m);
    }

    /// <summary>
    /// Confirms that <see cref="HistoryRepository.DeleteOldRecordsCountAsync"/> returns the number of rows the DELETE removed.
    /// </summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous test execution.</returns>
    [Fact]
    public async Task DeleteOldRecordsCountAsync_ReturnsNumberOfRowsRemoved()
    {
        // Arrange
        await _historyRepository.AddAsync(CreateTestPriceHistory(recordedAt: DateTime.UtcNow.AddDays(-10))).ConfigureAwait(false);
        await _historyRepository.AddAsync(CreateTestPriceHistory(recordedAt: DateTime.UtcNow.AddDays(-6))).ConfigureAwait(false);
        await _historyRepository.AddAsync(CreateTestPriceHistory(recordedAt: DateTime.UtcNow.AddDays(-1))).ConfigureAwait(false);

        // Act
        var removed = await _historyRepository.DeleteOldRecordsCountAsync(daysOld: 3).ConfigureAwait(false);

        // Assert
        removed.Should().Be(2);
        var count = await _historyRepository.GetTotalHistoryCountAsync().ConfigureAwait(false);
        count.Should().Be(1);
    }

    /// <summary>
    /// Verifies that <see cref="HistoryRepository.TrimToMaxRecordsAsync"/> removes only the rows beyond the cap and returns that count
    /// for a cap below, equal to and above the number of rows.
    /// </summary>
    /// <param name="maxRecords">The cap passed to the trim.</param>
    /// <param name="expectedRemoved">The number of rows the trim should remove.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous test execution.</returns>
    [Theory]
    [InlineData(2, 3)]
    [InlineData(5, 0)]
    [InlineData(10, 0)]
    public async Task TrimToMaxRecordsAsync_RemovesOnlyRowsBeyondCap(int maxRecords, int expectedRemoved)
    {
        // Arrange
        for (var i = 0; i < 5; i++)
        {
            await _historyRepository.AddAsync(CreateTestPriceHistory(recordedAt: DateTime.UtcNow.AddMinutes(-i))).ConfigureAwait(false);
        }

        // Act
        var removed = await _historyRepository.TrimToMaxRecordsAsync(maxRecords).ConfigureAwait(false);

        // Assert
        removed.Should().Be(expectedRemoved);
        var count = await _historyRepository.GetTotalHistoryCountAsync().ConfigureAwait(false);
        count.Should().Be(5 - expectedRemoved);
    }

    /// <summary>
    /// Ensures <see cref="HistoryRepository.TrimToMaxRecordsAsync"/> keeps the most recent rows by <c>RecordedAt</c>, not by insertion order.
    /// </summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous test execution.</returns>
    [Fact]
    public async Task TrimToMaxRecordsAsync_KeepsNewestRecords()
    {
        // Arrange: inserted out of chronological order so Id order differs from RecordedAt order
        var offsetsHours = new[] { -3, -1, -5, -2, -4 };
        foreach (var hours in offsetsHours)
        {
            await _historyRepository.AddAsync(CreateTestPriceHistory(recordedAt: DateTime.UtcNow.AddHours(hours))).ConfigureAwait(false);
        }

        // Act
        var removed = await _historyRepository.TrimToMaxRecordsAsync(2).ConfigureAwait(false);

        // Assert: ids 2 (-1h) and 4 (-2h) are the newest two
        removed.Should().Be(3);
        (await _historyRepository.GetByIdAsync(2).ConfigureAwait(false)).Should().NotBeNull();
        (await _historyRepository.GetByIdAsync(4).ConfigureAwait(false)).Should().NotBeNull();
        (await _historyRepository.GetByIdAsync(1).ConfigureAwait(false)).Should().BeNull();
        (await _historyRepository.GetByIdAsync(3).ConfigureAwait(false)).Should().BeNull();
        (await _historyRepository.GetByIdAsync(5).ConfigureAwait(false)).Should().BeNull();
    }
}
