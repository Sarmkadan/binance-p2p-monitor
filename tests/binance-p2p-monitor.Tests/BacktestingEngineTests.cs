#nullable enable
using BinanceP2pMonitor.Backtesting;
using BinanceP2pMonitor.Configuration;
using BinanceP2pMonitor.Models;
using BinanceP2pMonitor.Repositories;
using BinanceP2pMonitor.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace BinanceP2pMonitor.Tests;

/// <summary>
/// Provides unit tests for the risk metrics produced by <see cref="BacktestingEngine"/>.
/// </summary>
public class BacktestingEngineTests
{
    private const string Asset = "USDT";
    private const string Fiat = "UAH";

    private readonly IHistoryRepository _mockHistoryRepository;
    private readonly BacktestingEngine _engine;

    /// <summary>
    /// Initializes a new instance of the <see cref="BacktestingEngineTests"/> class with a mocked history repository.
    /// </summary>
    public BacktestingEngineTests()
    {
        _mockHistoryRepository = Substitute.For<IHistoryRepository>();
        _engine = new BacktestingEngine(
            _mockHistoryRepository,
            Substitute.For<IHistoricalSpreadAnalysisService>(),
            new AppSettings(),
            Substitute.For<ILogger<BacktestingEngine>>());
    }

    private static PriceHistory Bar(DateTime recordedAt, decimal buy, decimal sell) => new()
    {
        Asset = Asset,
        Fiat = Fiat,
        RecordedAt = recordedAt,
        BuyPrice = buy,
        SellPrice = sell
    };

    /// <summary>
    /// Builds <paramref name="count"/> bars. The first <paramref name="warmupBars"/> bars have a 1.5% spread
    /// and the remaining bars have the spread and mid-price given by the arguments, so that the
    /// momentum filter fires on the first post-warmup bar.
    /// </summary>
    private static List<PriceHistory> BuildHistory(
        int count, int warmupBars, DateTime start, TimeSpan step,
        Func<int, (decimal Buy, decimal Sell)> postWarmupPrices)
    {
        var bars = new List<PriceHistory>(count);
        for (int i = 0; i < count; i++)
        {
            var at = start + step * i;
            if (i < warmupBars)
                bars.Add(Bar(at, 99.25m, 100.75m));
            else
            {
                var (buy, sell) = postWarmupPrices(i);
                bars.Add(Bar(at, buy, sell));
            }
        }

        return bars;
    }

    private static BacktestOptions SingleSlotOptions() => new()
    {
        InitialEquity = 10_000m,
        PositionSizeFraction = 0.25m,
        TransactionCostPercent = 0.2m,
        MaxConcurrentPositions = 1,
        LookbackPeriod = 50,
        MonteCarloIterations = 10
    };

    /// <summary>
    /// With flat prices the only loss is the round-trip transaction cost, so max drawdown must equal
    /// 2 × (PositionSizeFraction × TransactionCostPercent) rather than the 25% the cash-based figure produced.
    /// </summary>
    [Fact]
    public async Task RunBacktestAsync_FlatPricesWithOpenPosition_MaxDrawdownEqualsTransactionCosts()
    {
        // Arrange — mid is 100 throughout, spread 2% after warmup, so one position opens and stays open
        var bars = BuildHistory(60, 50, DateTime.UtcNow.AddDays(-3), TimeSpan.FromHours(1),
            _ => (99m, 101m));
        _mockHistoryRepository.GetHistoryByAssetAndFiatAsync(Asset, Fiat, Arg.Any<int>()).Returns(bars);

        // Act
        var result = await _engine.RunBacktestAsync(Asset, Fiat, SingleSlotOptions()).ConfigureAwait(false);

        // Assert — position 2,500 (25% of 10,000); entry cost 5 + exit cost 5 = 10 lost
        result.TotalTrades.Should().Be(1);
        result.Trades[0].NetPnL.Should().BeApproximately(-10m, 0.0001m);
        result.MaxDrawdownPercent.Should().BeApproximately(0.1m, 0.0001m);
    }

    /// <summary>
    /// A 1% price drop against a 25% position should produce a drawdown of about 0.25 × 1% = 0.25%,
    /// plus the round-trip transaction cost of 0.1%.
    /// </summary>
    [Fact]
    public async Task RunBacktestAsync_PriceDropWithQuarterPosition_DrawdownApproximatesPositionFractionTimesMove()
    {
        // Arrange — entry mid 100, then mid falls to 99 (−1%) and stays there until end of data
        var bars = BuildHistory(60, 50, DateTime.UtcNow.AddDays(-3), TimeSpan.FromHours(1),
            i => i == 50 ? (99m, 101m) : (98m, 100m));
        _mockHistoryRepository.GetHistoryByAssetAndFiatAsync(Asset, Fiat, Arg.Any<int>()).Returns(bars);

        // Act
        var result = await _engine.RunBacktestAsync(Asset, Fiat, SingleSlotOptions()).ConfigureAwait(false);

        // Assert — 0.25 × 1.0% (market move) + 0.1% (entry + exit cost) = 0.35%
        result.TotalTrades.Should().Be(1);
        result.MaxDrawdownPercent.Should().BeApproximately(0.35m, 0.01m);
        result.MaxDrawdownPercent.Should().BeLessThan(1m, "drawdown must not be inflated by treating cash as equity");
    }

    /// <summary>
    /// A profitable history spanning only minutes must not throw when annualising, and the annualised return is
    /// reported as 0. The +3.9% move keeps the position open below the 4% take-profit, so the growth factor is
    /// large enough to overflow an unguarded annualisation over a ~1 hour window.
    /// </summary>
    [Fact]
    public async Task RunBacktestAsync_HistorySpanningMinutes_DoesNotThrowAndDoesNotAnnualise()
    {
        // Arrange — 60 bars one minute apart: roughly 1 hour of data; mid 100 at entry, then 103.9
        var bars = BuildHistory(60, 50, DateTime.UtcNow.AddHours(-1), TimeSpan.FromMinutes(1),
            i => i == 50 ? (99m, 101m) : (102.9m, 104.9m));
        _mockHistoryRepository.GetHistoryByAssetAndFiatAsync(Asset, Fiat, Arg.Any<int>()).Returns(bars);

        // Act
        BacktestResult? result = null;
        var act = async () => result = await _engine.RunBacktestAsync(Asset, Fiat, SingleSlotOptions()).ConfigureAwait(false);

        // Assert
        await act.Should().NotThrowAsync().ConfigureAwait(false);
        result.Should().NotBeNull();
        result!.AnnualisedReturnPercent.Should().Be(0m);
    }
}
