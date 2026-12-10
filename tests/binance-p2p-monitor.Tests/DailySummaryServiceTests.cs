#nullable enable

using System.Globalization;
using BinanceP2pMonitor.Configuration;
using BinanceP2pMonitor.Integration;
using BinanceP2pMonitor.Models;
using BinanceP2pMonitor.Repositories;
using BinanceP2pMonitor.Services;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace BinanceP2pMonitor.Tests;

/// <summary>
/// Tests for DailySummaryService: delay calculation, message content, and send-path behaviour.
/// </summary>
public class DailySummaryServiceTests
{
    private const long ChatId = 123456789;

    [Fact]
    public void GetDelayUntilNextRun_BeforeTargetHour_WaitsUntilTodaysTarget()
    {
        var now = new DateTime(2026, 12, 10, 8, 30, 0, DateTimeKind.Utc);

        var delay = DailySummaryService.GetDelayUntilNextRun(9, now);

        delay.Should().Be(TimeSpan.FromMinutes(30));
    }

    [Fact]
    public void GetDelayUntilNextRun_AfterTargetHour_WaitsUntilTomorrowsTarget()
    {
        var now = new DateTime(2026, 12, 10, 10, 15, 0, DateTimeKind.Utc);

        var delay = DailySummaryService.GetDelayUntilNextRun(9, now);

        delay.Should().Be(TimeSpan.FromHours(22) + TimeSpan.FromMinutes(45));
    }

    [Fact]
    public void GetDelayUntilNextRun_ExactlyAtTargetHour_WaitsTwentyFourHours()
    {
        var now = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);

        var delay = DailySummaryService.GetDelayUntilNextRun(9, now);

        delay.Should().Be(TimeSpan.FromHours(24));
    }

    [Fact]
    public void BuildMessage_UnderGermanCulture_FormatsPricesWithDecimalPoint()
    {
        var pairs = new[]
        {
            new DailySummaryService.PairSummary("USDT", "RUB", 91.5m, 93.25m, 92.375m, 92.5m, 91.75m)
        };

        var previous = CultureInfo.CurrentCulture;
        string message;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            message = DailySummaryService.BuildMessage(pairs);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }

        message.Should().Contain("Min: 91.50  Max: 93.25  Avg: 92.38");
        message.Should().Contain("Current — Buy: 92.50  Sell: 91.75");
        message.Should().NotContain(",");
    }

    [Fact]
    public async Task SendDailySummaryAsync_NoHistory_DoesNotSend()
    {
        var history = Substitute.For<IHistoryRepository>();
        history.GetHistoryByAssetAndFiatAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>())
            .Returns(Task.FromResult<IEnumerable<PriceHistory>>(Array.Empty<PriceHistory>()));
        var telegram = Substitute.For<ITelegramNotificationClient>();
        var service = CreateService(history, Substitute.For<IPriceRepository>(), telegram, out _);

        await service.SendDailySummaryAsync(CancellationToken.None);

        await telegram.DidNotReceive().SendMessageAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SendDailySummaryAsync_SendReturnsFalse_IsNotLoggedAsSent()
    {
        var history = Substitute.For<IHistoryRepository>();
        SetupHistory(history, NewestFirst(90m, 91m));
        var telegram = Substitute.For<ITelegramNotificationClient>();
        telegram.SendMessageAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(false);
        var service = CreateService(history, Substitute.For<IPriceRepository>(), telegram, out var logger);

        await service.SendDailySummaryAsync(CancellationToken.None);

        logger.Entries.Should().NotContain(e => e.Message == "Daily price summary sent");
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task SendDailySummaryAsync_WithoutLatestPrice_UsesNewestHistoryRow()
    {
        var history = Substitute.For<IHistoryRepository>();
        SetupHistory(history, Newest2ThenOldest());
        var priceRepository = Substitute.For<IPriceRepository>();
        priceRepository.GetLatestByAssetAndFiatAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromResult<Price?>(null));
        var telegram = Substitute.For<ITelegramNotificationClient>();
        telegram.SendMessageAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        var service = CreateService(history, priceRepository, telegram, out _);

        await service.SendDailySummaryAsync(CancellationToken.None);

        await telegram.Received(1).SendMessageAsync(
            ChatId,
            Arg.Is<string>(m => m.Contains("Current — Buy: 95.00  Sell: 96.00")),
            Arg.Any<CancellationToken>());
    }

    // Mirrors the repository's ORDER BY RecordedAt DESC: index 0 is the newest record.
    private static List<PriceHistory> NewestFirst(decimal buy, decimal sell)
    {
        return new List<PriceHistory>
        {
            new() { Asset = "USDT", Fiat = "RUB", BuyPrice = buy, SellPrice = sell, RecordedAt = DateTime.UtcNow },
        };
    }

    private static List<PriceHistory> Newest2ThenOldest()
    {
        return new List<PriceHistory>
        {
            new() { Asset = "USDT", Fiat = "RUB", BuyPrice = 95m, SellPrice = 96m, RecordedAt = DateTime.UtcNow },
            new() { Asset = "USDT", Fiat = "RUB", BuyPrice = 10m, SellPrice = 11m, RecordedAt = DateTime.UtcNow.AddHours(-20) },
        };
    }

    private static void SetupHistory(IHistoryRepository history, IEnumerable<PriceHistory> rows)
    {
        history.GetHistoryByAssetAndFiatAsync("USDT", "RUB", 24)
            .Returns(Task.FromResult<IEnumerable<PriceHistory>>(rows.ToList()));
    }

    private static DailySummaryService CreateService(
        IHistoryRepository history,
        IPriceRepository priceRepository,
        ITelegramNotificationClient telegram,
        out CapturingLogger logger)
    {
        var services = new ServiceCollection();
        services.AddSingleton(history);
        services.AddSingleton(priceRepository);
        services.AddSingleton(telegram);
        var provider = services.BuildServiceProvider();

        var settings = new AppSettings
        {
            MonitoredAssets = new List<string> { "USDT" },
            MonitoredFiats = new List<string> { "RUB" },
            TelegramAdminChatId = ChatId.ToString(CultureInfo.InvariantCulture),
            EnableTelegramNotifications = true,
            DailySummaryHourUtc = 9,
        };

        logger = new CapturingLogger();
        return new DailySummaryService(provider, settings, logger);
    }

    private sealed class CapturingLogger : ILogger<DailySummaryService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
