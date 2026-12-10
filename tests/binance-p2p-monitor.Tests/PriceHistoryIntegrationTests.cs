#nullable enable

using BinanceP2pMonitor.Configuration;
using BinanceP2pMonitor.Data;
using BinanceP2pMonitor.Events;
using BinanceP2pMonitor.Models;
using BinanceP2pMonitor.Repositories;
using BinanceP2pMonitor.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

/// <summary>
/// Integration tests for the price pipeline against a real in-memory SQLite database with foreign keys enforced.
/// </summary>
public class PriceHistoryIntegrationTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DatabaseContext _context;
    private readonly PriceRepository _priceRepository;
    private readonly PriceMonitoringService _priceMonitoringService;

    /// <summary>
    /// Initializes a new instance of the <see cref="PriceHistoryIntegrationTests"/> class.
    /// </summary>
    public PriceHistoryIntegrationTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new DatabaseContext(_connection);
        // The connection constructor does not enable foreign keys, so enable them explicitly
        _context.ExecuteCommand("PRAGMA foreign_keys = ON");
        _context.Initialize();

        var settings = new AppSettings
        {
            DatabaseConnectionString = "DataSource=:memory:",
            EnableWebSocket = false
        };
        var alertService = Substitute.For<IAlertService>();
        alertService.CheckTriggersAsync(Arg.Any<Price>()).Returns(new List<PriceAlert>());

        _priceRepository = new PriceRepository(_context);
        _priceMonitoringService = new PriceMonitoringService(
            _priceRepository,
            new PriceHistoryService(new HistoryRepository(_context), settings, Substitute.For<ILogger<PriceHistoryService>>()),
            alertService,
            Substitute.For<ISpreadAnalysisService>(),
            Substitute.For<IEventBus>(),
            Substitute.For<IWebSocketService>(),
            settings,
            Substitute.For<ILogger<PriceMonitoringService>>());
    }

    /// <summary>
    /// Releases the in-memory database connection.
    /// </summary>
    public void Dispose()
    {
        _connection.Close();
        _connection.Dispose();
    }

    /// <summary>
    /// Verifies that updating the same asset/fiat pair twice keeps one Prices row with a stable Id,
    /// records one PriceHistory row per update pointing at that Id, and preserves the original CreatedAt.
    /// </summary>
    [Fact]
    public async Task UpdatePriceAsync_ShouldKeepPriceIdAndRecordHistory_WhenSamePairIsUpdatedTwice()
    {
        var originalCreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var first = CreatePrice(buyPrice: 38.0m, sellPrice: 38.5m, createdAt: originalCreatedAt);
        var second = CreatePrice(buyPrice: 39.0m, sellPrice: 39.5m, createdAt: DateTime.UtcNow);

        var firstResult = await _priceMonitoringService.UpdatePriceAsync(first).ConfigureAwait(false);
        var secondResult = await _priceMonitoringService.UpdatePriceAsync(second).ConfigureAwait(false);

        firstResult.Should().BeTrue();
        secondResult.Should().BeTrue();
        first.Id.Should().BeGreaterThan(0);
        second.Id.Should().Be(first.Id);

        var prices = (await _priceRepository.GetByAssetAsync("USDT").ConfigureAwait(false)).ToList();
        prices.Should().ContainSingle();
        var stored = prices[0];
        stored.Id.Should().Be(first.Id);
        stored.BuyPrice.Should().Be(39.0m);
        stored.CreatedAt.Should().BeCloseTo(originalCreatedAt, TimeSpan.FromSeconds(1));

        var historyPriceIds = ReadHistoryPriceIds();
        historyPriceIds.Should().HaveCount(2);
        historyPriceIds.Should().OnlyContain(priceId => priceId == first.Id);
    }

    /// <summary>
    /// Reads the PriceId column of every PriceHistory row in insertion order.
    /// </summary>
    /// <returns>The PriceId values of all PriceHistory rows.</returns>
    private List<int> ReadHistoryPriceIds()
    {
        var priceIds = new List<int>();
        using var reader = _context.ExecuteReader("SELECT PriceId FROM PriceHistory ORDER BY Id");
        while (reader.Read())
        {
            priceIds.Add(reader.GetInt32(0));
        }
        return priceIds;
    }

    /// <summary>
    /// Creates a valid USDT/UAH price with the given values.
    /// </summary>
    /// <param name="buyPrice">The buy price.</param>
    /// <param name="sellPrice">The sell price.</param>
    /// <param name="createdAt">The CreatedAt value to assign.</param>
    /// <returns>A new price that is not yet stored.</returns>
    private static Price CreatePrice(decimal buyPrice, decimal sellPrice, DateTime createdAt)
    {
        return new Price
        {
            Asset = "USDT",
            Fiat = "UAH",
            BuyPrice = buyPrice,
            SellPrice = sellPrice,
            BuyChangePercent = 0.0m,
            SellChangePercent = 0.0m,
            Timestamp = DateTime.UtcNow,
            CreatedAt = createdAt,
            UpdatedAt = DateTime.UtcNow
        };
    }
}
