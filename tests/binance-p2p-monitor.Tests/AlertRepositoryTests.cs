#nullable enable
using BinanceP2pMonitor.Constants;
using BinanceP2pMonitor.Data;
using BinanceP2pMonitor.Models;
using BinanceP2pMonitor.Repositories;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

/// <summary>
/// Tests for the AlertRepository class.
/// </summary>
public class AlertRepositoryTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DatabaseContext _context;
    private readonly AlertRepository _alertRepository;

    /// <summary>
    /// Initializes a new instance of the <see cref="AlertRepositoryTests"/> class.
    /// </summary>
    public AlertRepositoryTests()
    {
        // Use an in-memory SQLite database for testing
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new DatabaseContext(_connection);
        _alertRepository = new AlertRepository(_context);

        // Initialize the database schema
        _context.ExecuteCommand(@"
            CREATE TABLE PriceAlerts (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Asset TEXT NOT NULL,
                Fiat TEXT NOT NULL,
                AlertType INTEGER NOT NULL,
                Threshold REAL NOT NULL,
                Condition INTEGER NOT NULL,
                IsEnabled INTEGER NOT NULL,
                IsMuted INTEGER NOT NULL DEFAULT 0,
                UserId INTEGER NOT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL,
                LastTriggeredAt INTEGER,
                TriggerCount INTEGER NOT NULL,
                Notes TEXT,
                HysteresisThreshold REAL NOT NULL DEFAULT 0,
                LastTriggerDirection INTEGER NOT NULL DEFAULT 0
            );");
        _context.ExecuteCommand(@"
            CREATE TABLE PriceHistory (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Asset TEXT NOT NULL,
                Fiat TEXT NOT NULL,
                BuyPrice REAL NOT NULL,
                SellPrice REAL NOT NULL,
                SpreadPercentage REAL NOT NULL,
                RecordedAt TEXT NOT NULL
            );");
    }

    /// <summary>
    /// Releases unmanaged resources and performs application-defined tasks associated with freeing, releasing, or resetting unmanaged resources.
    /// </summary>
    public void Dispose()
    {
        _connection.Close();
        _connection.Dispose();
    }

    /// <summary>
    /// Creates a test alert with the specified user ID, asset, and fiat.
    /// </summary>
    /// <param name="userId">The ID of the user who owns the alert.</param>
    /// <param name="asset">The asset associated with the alert.</param>
    /// <param name="fiat">The fiat currency associated with the alert.</param>
    /// <returns>A test alert with the specified properties.</returns>
    private PriceAlert CreateTestAlert(int userId = 1, string asset = "USDT", string fiat = "UAH")
    {
        return new PriceAlert
        {
            UserId = userId,
            Asset = asset,
            Fiat = fiat,
            AlertType = AlertType.PriceChange,
            Threshold = 1.0m,
            Condition = AlertCondition.GreaterThan,
            IsEnabled = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            TriggerCount = 0,
            Notes = "Test Alert"
        };
    }

    /// <summary>
    /// Tests that adding an alert and retrieving it by ID returns the correct ID and alert.
    /// </summary>
    [Fact]
    public async Task AddAsync_ShouldAddAlertAndReturnId()
    {
        // Arrange
        var alert = CreateTestAlert();

        // Act
        var id = await _alertRepository.AddAsync(alert).ConfigureAwait(false);

        // Assert
        id.Should().BeGreaterThan(0);
        var storedAlert = await _alertRepository.GetByIdAsync(id).ConfigureAwait(false);
        storedAlert.Should().NotBeNull();
        storedAlert!.Asset.Should().Be(alert.Asset);
        storedAlert.Threshold.Should().Be(alert.Threshold);
    }

    /// <summary>
    /// Tests that retrieving an alert by ID returns the correct alert when the alert exists.
    /// </summary>
    [Fact]
    public async Task GetByIdAsync_ShouldReturnAlert_WhenAlertExists()
    {
        // Arrange
        var alert = CreateTestAlert();
        var id = await _alertRepository.AddAsync(alert).ConfigureAwait(false);

        // Act
        var storedAlert = await _alertRepository.GetByIdAsync(id).ConfigureAwait(false);

        // Assert
        storedAlert.Should().NotBeNull();
        storedAlert!.Id.Should().Be(id);
        storedAlert.Asset.Should().Be(alert.Asset);
    }

    /// <summary>
    /// Tests that retrieving an alert by ID returns null when the alert does not exist.
    /// </summary>
    [Fact]
    public async Task GetByIdAsync_ShouldReturnNull_WhenAlertDoesNotExist()
    {
        // Act
        var storedAlert = await _alertRepository.GetByIdAsync(999).ConfigureAwait(false);

        // Assert
        storedAlert.Should().BeNull();
    }

    /// <summary>
    /// Tests that updating an alert and retrieving it by ID returns the updated alert.
    /// </summary>
    [Fact]
    public async Task UpdateAsync_ShouldUpdateAlertAndReturnTrue()
    {
        // Arrange
        var alert = CreateTestAlert();
        var id = await _alertRepository.AddAsync(alert).ConfigureAwait(false);
        var storedAlert = await _alertRepository.GetByIdAsync(id).ConfigureAwait(false);
        storedAlert!.Threshold = 2.0m;
        storedAlert.Notes = "Updated Test Alert";

        // Act
        var result = await _alertRepository.UpdateAsync(storedAlert).ConfigureAwait(false);

        // Assert
        result.Should().BeTrue();
        var updatedAlert = await _alertRepository.GetByIdAsync(id).ConfigureAwait(false);
        updatedAlert!.Threshold.Should().Be(2.0m);
        updatedAlert.Notes.Should().Be("Updated Test Alert");
    }

    /// <summary>
    /// Tests that updating an alert returns false when the alert does not exist.
    /// </summary>
    [Fact]
    public async Task UpdateAsync_ShouldReturnFalse_WhenAlertDoesNotExist()
    {
        // Arrange
        var alert = CreateTestAlert();
        alert.Id = 999; // Non-existent ID

        // Act
        var result = await _alertRepository.UpdateAsync(alert).ConfigureAwait(false);

        // Assert
        result.Should().BeFalse();
    }

    /// <summary>
    /// Tests that deleting an alert and retrieving it by ID returns null.
    /// </summary>
    [Fact]
    public async Task DeleteAsync_ShouldDeleteAlertAndReturnTrue()
    {
        // Arrange
        var alert = CreateTestAlert();
        var id = await _alertRepository.AddAsync(alert).ConfigureAwait(false);

        // Act
        var result = await _alertRepository.DeleteAsync(id).ConfigureAwait(false);

        // Assert
        result.Should().BeTrue();
        var deletedAlert = await _alertRepository.GetByIdAsync(id).ConfigureAwait(false);
        deletedAlert.Should().BeNull();
    }

    /// <summary>
    /// Tests that deleting an alert returns false when the alert does not exist.
    /// </summary>
    [Fact]
    public async Task DeleteAsync_ShouldReturnFalse_WhenAlertDoesNotExist()
    {
        // Act
        var result = await _alertRepository.DeleteAsync(999).ConfigureAwait(false);

        // Assert
        result.Should().BeFalse();
    }

    /// <summary>
    /// Tests that retrieving user alerts returns the correct alerts for the specified user.
    /// </summary>
    [Fact]
    public async Task GetUserAlertsAsync_ShouldReturnAlertsForUser()
    {
        // Arrange
        var userId = 1;
        await _alertRepository.AddAsync(CreateTestAlert(userId)).ConfigureAwait(false);
        await _alertRepository.AddAsync(CreateTestAlert(userId)).ConfigureAwait(false);
        await _alertRepository.AddAsync(CreateTestAlert(userId: 2)).ConfigureAwait(false); // Another user's alert

        // Act
        var userAlerts = await _alertRepository.GetUserAlertsAsync(userId).ConfigureAwait(false);

        // Assert
        userAlerts.Should().HaveCount(2);
        userAlerts.Should().AllSatisfy(a => a.UserId.Should().Be(userId));
    }

    /// <summary>
    /// Tests that the hysteresis threshold and last trigger direction survive add, update and reload.
    /// </summary>
    [Fact]
    public async Task HysteresisState_ShouldRoundTripThroughAddAndUpdate()
    {
        // Arrange
        var alert = CreateTestAlert();
        alert.HysteresisThreshold = 4.25m;
        alert.LastTriggerDirection = AlertDirection.Up;

        // Act
        var id = await _alertRepository.AddAsync(alert).ConfigureAwait(false);
        var stored = await _alertRepository.GetByIdAsync(id).ConfigureAwait(false);

        // Assert
        stored.Should().NotBeNull();
        stored!.HysteresisThreshold.Should().Be(4.25m);
        stored.LastTriggerDirection.Should().Be(AlertDirection.Up);

        // Arrange
        stored.HysteresisThreshold = 3.5m;
        stored.LastTriggerDirection = AlertDirection.Down;

        // Act
        var updated = await _alertRepository.UpdateAsync(stored).ConfigureAwait(false);
        var reloaded = await _alertRepository.GetByIdAsync(id).ConfigureAwait(false);

        // Assert
        updated.Should().BeTrue();
        reloaded.Should().NotBeNull();
        reloaded!.HysteresisThreshold.Should().Be(3.5m);
        reloaded.LastTriggerDirection.Should().Be(AlertDirection.Down);
    }
}
