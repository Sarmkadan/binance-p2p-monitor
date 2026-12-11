#nullable enable
using BinanceP2pMonitor.Backtesting;
using BinanceP2pMonitor.Configuration;
using BinanceP2pMonitor.Exceptions;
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

    private static readonly DateTime SeriesStart = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly (decimal Buy, decimal Sell) WarmupPrices = (99.25m, 100.75m);

    /// <summary>
    /// Builds <paramref name="count"/> hourly bars where bar <c>i</c> takes its prices from <paramref name="priceAt"/>.
    /// </summary>
    private static List<PriceHistory> BuildSeries(int count, Func<int, (decimal Buy, decimal Sell)> priceAt) =>
        Enumerable.Range(0, count)
            .Select(i =>
            {
                var (buy, sell) = priceAt(i);
                return Bar(SeriesStart + TimeSpan.FromHours(i), buy, sell);
            })
            .ToList();

    private void UseHistory(List<PriceHistory> bars) =>
        _mockHistoryRepository.GetHistoryByAssetAndFiatAsync(Asset, Fiat, Arg.Any<int>()).Returns(bars);

    /// <summary>
    /// Runs a single-slot backtest on a 60-bar series: warmup at ~1.5% spread for bars 0–49, an entry at bar 50
    /// (mid 100, spread ~2.02%), and then <paramref name="barAfterEntry"/> for bars 51–59.
    /// </summary>
    private async Task<BacktestResult> RunSingleEntryAsync(Func<int, (decimal Buy, decimal Sell)> barAfterEntry)
    {
        UseHistory(BuildSeries(60, i => i < 50 ? WarmupPrices : i == 50 ? (99m, 101m) : barAfterEntry(i)));
        return await _engine.RunBacktestAsync(Asset, Fiat, SingleSlotOptions()).ConfigureAwait(false);
    }

    [Fact]
    public async Task RunBacktestAsync_FewerBarsThanLookbackPeriod_ThrowsNamingPairAndCounts()
    {
        UseHistory(BuildSeries(30, _ => WarmupPrices));

        var act = () => _engine.RunBacktestAsync(Asset, Fiat, SingleSlotOptions());

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*USDT/UAH*need ≥50 bars, got 30*")
            .ConfigureAwait(false);
    }

    [Fact]
    public async Task RunBacktestWithMonteCarloAsync_NoSpreadAboveThreshold_ReturnsNoTradesAndEmptyMonteCarlo()
    {
        // Spread 0.2% on every bar, below the 1.0% default EntrySpreadThreshold
        UseHistory(BuildSeries(60, _ => (99.9m, 100.1m)));

        var result = await _engine.RunBacktestWithMonteCarloAsync(Asset, Fiat, SingleSlotOptions()).ConfigureAwait(false);

        result.TotalTrades.Should().Be(0);
        result.Trades.Should().BeEmpty();
        result.MonteCarloResult.Should().NotBeNull();
        var mc = result.MonteCarloResult!;
        mc.Iterations.Should().Be(0);
        mc.MedianFinalEquity.Should().Be(10_000m);
        mc.MeanFinalEquity.Should().Be(10_000m);
        mc.LowerConfidenceBound.Should().Be(10_000m);
        mc.UpperConfidenceBound.Should().Be(10_000m);
        mc.ProbabilityOfProfit.Should().Be(0m);
        mc.Paths.Should().BeEmpty();
    }

    [Fact]
    public async Task RunBacktestAsync_MidPriceFallsBeyondStopLoss_ClosesWithStopLoss()
    {
        var result = await RunSingleEntryAsync(i => i == 51 ? (96.5m, 96.5m) : (99.9m, 100.1m)).ConfigureAwait(false);

        result.TotalTrades.Should().Be(1);
        result.Trades[0].CloseReason.Should().Be(CloseReason.StopLoss);
        result.Trades[0].ExitTime.Should().Be(SeriesStart.AddHours(51));
    }

    [Fact]
    public async Task RunBacktestAsync_MidPriceRisesBeyondTakeProfit_ClosesWithTakeProfit()
    {
        var result = await RunSingleEntryAsync(i => i == 51 ? (104.5m, 104.5m) : (99.9m, 100.1m)).ConfigureAwait(false);

        result.TotalTrades.Should().Be(1);
        result.Trades[0].CloseReason.Should().Be(CloseReason.TakeProfit);
        result.Trades[0].ExitTime.Should().Be(SeriesStart.AddHours(51));
    }

    [Fact]
    public async Task RunBacktestAsync_SpreadDropsBelowExitThreshold_ClosesWithSpreadExit()
    {
        // Mid 100.05 (+0.05%) is inside both stops; spread 0.1% is below the 0.3% ExitSpreadThreshold
        var result = await RunSingleEntryAsync(i => i == 51 ? (100m, 100.1m) : (99.9m, 100.1m)).ConfigureAwait(false);

        result.TotalTrades.Should().Be(1);
        result.Trades[0].CloseReason.Should().Be(CloseReason.SpreadExit);
        result.Trades[0].ExitTime.Should().Be(SeriesStart.AddHours(51));
    }

    [Fact]
    public async Task RunBacktestAsync_PositionOpenAtLastBar_ClosesWithEndOfData()
    {
        // Mid stays at 100 and spread 0.8% sits between the exit (0.3%) and entry (1.0%) thresholds
        var result = await RunSingleEntryAsync(_ => (99.6m, 100.4m)).ConfigureAwait(false);

        result.TotalTrades.Should().Be(1);
        result.Trades[0].CloseReason.Should().Be(CloseReason.EndOfData);
        result.Trades[0].EntryTime.Should().Be(SeriesStart.AddHours(50));
        result.Trades[0].ExitTime.Should().Be(result.PeriodEnd);
    }

    [Fact]
    public async Task RunBacktestAsync_SpreadAboveThresholdButNotAboveAverage_OpensNoPosition()
    {
        // Warmup at ~3.05% lifts the rolling average above the ~2.02% spread that follows
        UseHistory(BuildSeries(60, i => i < 50 ? (98.5m, 101.5m) : (99m, 101m)));

        var result = await _engine.RunBacktestAsync(Asset, Fiat, SingleSlotOptions()).ConfigureAwait(false);

        result.TotalTrades.Should().Be(0);
    }

    [Fact]
    public async Task RunBacktestAsync_SameSpreadWithLowerAverage_OpensPosition()
    {
        // Control for the momentum test: identical post-warmup bars, warmup at ~1.51% so the average is lower
        UseHistory(BuildSeries(60, i => i < 50 ? WarmupPrices : (99m, 101m)));

        var result = await _engine.RunBacktestAsync(Asset, Fiat, SingleSlotOptions()).ConfigureAwait(false);

        result.TotalTrades.Should().Be(1);
    }

    [Fact]
    public async Task RunBacktestAsync_RisingSpreads_NeverExceedsMaxConcurrentPositions()
    {
        // Spread rises on every bar (so momentum always confirms) while the mid stays at 100 (no stops or targets).
        // Positions are never closed, so the number of trades equals the number of simultaneously open positions.
        var options = SingleSlotOptions();
        options.MaxConcurrentPositions = 2;
        UseHistory(BuildSeries(60, i =>
        {
            if (i < 50)
                return WarmupPrices;
            decimal d = 1.0m + 0.05m * (i - 50);
            return (100m - d, 100m + d);
        }));

        var result = await _engine.RunBacktestAsync(Asset, Fiat, options).ConfigureAwait(false);
        var signals = await _engine.GenerateSignalsAsync(Asset, Fiat, options).ConfigureAwait(false);

        signals.Count.Should().BeGreaterThan(options.MaxConcurrentPositions, "the cap must be the binding constraint");
        result.TotalTrades.Should().Be(options.MaxConcurrentPositions);
        result.Trades.Should().OnlyContain(t => t.CloseReason == CloseReason.EndOfData);
    }

    [Fact]
    public async Task RunBacktestAsync_KnownTakeProfitTrade_NetPnlEqualsGrossMinusEntryAndExitCost()
    {
        // Entry at mid 100, exit at mid 104.5 (+4.5%); 25% of 10,000 = 2,500 position, cost 0.2% per side
        var result = await RunSingleEntryAsync(i => i == 51 ? (104.5m, 104.5m) : (99.9m, 100.1m)).ConfigureAwait(false);

        var trade = result.Trades.Should().ContainSingle().Subject;
        trade.PositionValue.Should().Be(2_500m);
        trade.GrossPnL.Should().Be(112.5m);
        decimal entryCost = 2_500m * 0.2m / 100m;
        decimal exitCost = 2_500m * 0.2m / 100m;
        trade.NetPnL.Should().Be(trade.GrossPnL - entryCost - exitCost);
        trade.NetPnL.Should().Be(102.5m);
    }

    [Fact]
    public async Task RunBacktestWithMonteCarloAsync_SameSeed_ProducesIdenticalSimulation()
    {
        // Ten entry/exit cycles alternating take-profit and stop-loss outcomes, so the trade returns have spread
        UseHistory(BuildSeries(80, i =>
        {
            if (i < 50)
                return WarmupPrices;
            int k = i - 50;
            return (k % 3) switch
            {
                0 => (99m, 101m),
                1 => (k / 3) % 2 == 0 ? (104.5m, 104.5m) : (96.5m, 96.5m),
                _ => (99.9m, 100.1m)
            };
        }));
        var options = SingleSlotOptions();
        options.MonteCarloIterations = 200;
        options.RandomSeed = 42;

        var first = await _engine.RunBacktestWithMonteCarloAsync(Asset, Fiat, options).ConfigureAwait(false);
        var second = await _engine.RunBacktestWithMonteCarloAsync(Asset, Fiat, options).ConfigureAwait(false);

        first.TotalTrades.Should().BeGreaterThan(1);
        first.MonteCarloResult.Should().NotBeNull();
        second.MonteCarloResult.Should().BeEquivalentTo(first.MonteCarloResult);

        var mc = first.MonteCarloResult!;
        mc.Paths.Should().HaveCount(options.MonteCarloIterations);
        mc.LowerConfidenceBound.Should().BeLessThanOrEqualTo(mc.MedianFinalEquity);
        mc.MedianFinalEquity.Should().BeLessThanOrEqualTo(mc.UpperConfidenceBound);
        mc.ProbabilityOfProfit.Should().BeInRange(0m, 1m);
    }

    [Fact]
    public async Task GenerateSignalsAsync_ReturnsOnlyBarsAboveThresholdAndAverage_InAscendingOrder()
    {
        // Bars 50 and 52 are above the 1.0% threshold but below the ~1.51% average, so they must not signal.
        // Bars 51 and 54 are above both conditions. The repository returns history newest-first.
        var bars = BuildSeries(60, i => i switch
        {
            50 => (99.4m, 100.6m),
            51 => (99m, 101m),
            52 => (99.4m, 100.6m),
            54 => (99m, 101m),
            _ when i < 50 => WarmupPrices,
            _ => (99.9m, 100.1m)
        });
        _mockHistoryRepository.GetHistoryByAssetAndFiatAsync(Asset, Fiat, Arg.Any<int>())
            .Returns(bars.AsEnumerable().Reverse().ToList());

        var signals = await _engine.GenerateSignalsAsync(Asset, Fiat, SingleSlotOptions()).ConfigureAwait(false);

        signals.Select(s => s.Timestamp).Should().Equal(bars[51].RecordedAt, bars[54].RecordedAt);
        signals.Should().OnlyContain(s => s.Direction == SignalDirection.Long);
    }

    [Fact]
    public void Validate_OutOfRangeOptions_ThrowsConfigurationException()
    {
        var invalid = new List<(string Name, Action<BacktestOptions> Mutate)>
        {
            (nameof(BacktestOptions.InitialEquity), o => o.InitialEquity = 0m),
            (nameof(BacktestOptions.PositionSizeFraction), o => o.PositionSizeFraction = 0m),
            (nameof(BacktestOptions.PositionSizeFraction), o => o.PositionSizeFraction = 1.5m),
            (nameof(BacktestOptions.EntrySpreadThreshold), o => o.EntrySpreadThreshold = -1m),
            (nameof(BacktestOptions.ExitSpreadThreshold), o => o.ExitSpreadThreshold = -1m),
            (nameof(BacktestOptions.StopLossPercent), o => o.StopLossPercent = -1m),
            (nameof(BacktestOptions.TakeProfitPercent), o => o.TakeProfitPercent = -1m),
            (nameof(BacktestOptions.TransactionCostPercent), o => o.TransactionCostPercent = -1m),
            (nameof(BacktestOptions.MaxConcurrentPositions), o => o.MaxConcurrentPositions = 0),
            (nameof(BacktestOptions.LookbackPeriod), o => o.LookbackPeriod = 1),
            (nameof(BacktestOptions.MonteCarloIterations), o => o.MonteCarloIterations = 9),
            (nameof(BacktestOptions.ConfidenceLevel), o => o.ConfidenceLevel = 0m),
            (nameof(BacktestOptions.ConfidenceLevel), o => o.ConfidenceLevel = 1m),
            (nameof(BacktestOptions.VolatilityScaleFactor), o => o.VolatilityScaleFactor = 0m),
        };

        foreach (var (name, mutate) in invalid)
        {
            var options = new BacktestOptions();
            mutate(options);

            var act = () => options.Validate();

            act.Should().Throw<ConfigurationException>(because: name);
        }
    }

    [Fact]
    public async Task RunBacktestAsync_InvalidOptions_ThrowsConfigurationException()
    {
        var options = SingleSlotOptions();
        options.PositionSizeFraction = 0m;

        var act = () => _engine.RunBacktestAsync(Asset, Fiat, options);

        await act.Should().ThrowAsync<ConfigurationException>().ConfigureAwait(false);
    }

    [Fact]
    public void Validate_DefaultOptions_DoesNotThrow()
    {
        var act = () => BacktestOptions.Default.Validate();

        act.Should().NotThrow();
    }
}
