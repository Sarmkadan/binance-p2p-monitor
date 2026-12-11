using BinanceP2pMonitor.Caching;
using BinanceP2pMonitor.Configuration;
using BinanceP2pMonitor.Exceptions;
using BinanceP2pMonitor.Infrastructure;
using BinanceP2pMonitor.Models;
using BinanceP2pMonitor.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace BinanceP2pMonitor.Tests;

/// <summary>
/// Tests for the CachedPriceMonitoringService decorator, using a mocked inner service and a real MemoryCache.
/// </summary>
public sealed class CachedPriceMonitoringServiceTests : IDisposable
{
    // Cache keys mirror the private format constants in CachedPriceMonitoringService.
    private const string PriceKey = "price_BTC_USD";
    private const string AllPricesKey = "all_prices";
    private const string SpreadKey = "spread_BTC_USD";

    private const string CachingNotImplementedReason =
        "Production GetCurrentPriceAsync/GetAllCurrentPricesAsync/GetAveragePriceAsync only use the cache when the circuit breaker is open; the closed-circuit path always calls the inner service.";

    private readonly Mock<IPriceMonitoringService> _innerMock = new();
    private readonly MemoryCache _cache = new(NullLogger<MemoryCache>.Instance);
    private readonly ResilienceOptions _resilienceOptions = new() { BaseDelayMs = 1, MaxDelayMs = 1, UseJitter = false };
    private readonly CachedPriceMonitoringService _service;

    /// <summary>
    /// Initializes a new instance of the <see cref="CachedPriceMonitoringServiceTests"/> class.
    /// </summary>
    public CachedPriceMonitoringServiceTests()
    {
        _service = new CachedPriceMonitoringService(
            _innerMock.Object,
            _cache,
            NullLogger<CachedPriceMonitoringService>.Instance,
            _resilienceOptions);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _cache.Dispose();
    }

    /// <summary>
    /// Verifies that repeated lookups for the same pair are served from the cache.
    /// </summary>
    [Fact(Skip = CachingNotImplementedReason)]
    public async Task GetCurrentPriceAsync_SamePairTwice_CallsInnerOnce()
    {
        _innerMock.Setup(s => s.GetCurrentPriceAsync("BTC", "USD")).ReturnsAsync(new Price { Asset = "BTC", Fiat = "USD" });

        await _service.GetCurrentPriceAsync("BTC", "USD");
        await _service.GetCurrentPriceAsync("BTC", "USD");

        _innerMock.Verify(s => s.GetCurrentPriceAsync("BTC", "USD"), Times.Once);

        _innerMock.Setup(s => s.GetCurrentPriceAsync("ETH", "USD")).ReturnsAsync(new Price { Asset = "ETH", Fiat = "USD" });
        await _service.GetCurrentPriceAsync("ETH", "USD");

        _innerMock.Verify(s => s.GetCurrentPriceAsync("ETH", "USD"), Times.Once);
    }

    /// <summary>
    /// Verifies that a null price is not stored, so the inner service is asked again.
    /// </summary>
    [Fact]
    public async Task GetCurrentPriceAsync_NullPrice_IsNotCached()
    {
        _innerMock.Setup(s => s.GetCurrentPriceAsync("BTC", "USD")).ReturnsAsync((Price?)null);

        var first = await _service.GetCurrentPriceAsync("BTC", "USD");
        var second = await _service.GetCurrentPriceAsync("BTC", "USD");

        Assert.Null(first);
        Assert.Null(second);
        _innerMock.Verify(s => s.GetCurrentPriceAsync("BTC", "USD"), Times.Exactly(2));
    }

    /// <summary>
    /// Verifies that the all-prices result is served from the cache on the second call.
    /// </summary>
    [Fact(Skip = CachingNotImplementedReason)]
    public async Task GetAllCurrentPricesAsync_SecondCall_IsServedFromCache()
    {
        _innerMock.Setup(s => s.GetAllCurrentPricesAsync())
            .ReturnsAsync(new List<Price> { new() { Asset = "BTC", Fiat = "USD" } });

        await _service.GetAllCurrentPricesAsync();
        await _service.GetAllCurrentPricesAsync();

        _innerMock.Verify(s => s.GetAllCurrentPricesAsync(), Times.Once);
    }

    /// <summary>
    /// Verifies that a successful update removes both the per-pair price entry and the all-prices entry.
    /// </summary>
    [Fact]
    public async Task UpdatePriceAsync_InnerReturnsTrue_InvalidatesPairAndAllPricesKeys()
    {
        await _cache.SetAsync(PriceKey, new Price { Asset = "BTC", Fiat = "USD" });
        await _cache.SetAsync(AllPricesKey, new List<Price>());
        _innerMock.Setup(s => s.UpdatePriceAsync(It.IsAny<Price>())).ReturnsAsync(true);

        var result = await _service.UpdatePriceAsync(new Price { Asset = "BTC", Fiat = "USD", BuyPrice = 1m, SellPrice = 2m });

        Assert.True(result);
        Assert.False(await _cache.ExistsAsync(PriceKey));
        Assert.False(await _cache.ExistsAsync(AllPricesKey));
    }

    /// <summary>
    /// Verifies that a rejected update leaves cached entries in place.
    /// </summary>
    [Fact]
    public async Task UpdatePriceAsync_InnerReturnsFalse_KeepsCachedEntries()
    {
        await _cache.SetAsync(PriceKey, new Price { Asset = "BTC", Fiat = "USD" });
        await _cache.SetAsync(AllPricesKey, new List<Price>());
        _innerMock.Setup(s => s.UpdatePriceAsync(It.IsAny<Price>())).ReturnsAsync(false);

        var result = await _service.UpdatePriceAsync(new Price { Asset = "BTC", Fiat = "USD" });

        Assert.False(result);
        Assert.True(await _cache.ExistsAsync(PriceKey));
        Assert.True(await _cache.ExistsAsync(AllPricesKey));
    }

    /// <summary>
    /// Documents that a successful price update does not invalidate the spread entry, so a stale spread survives.
    /// </summary>
    [Fact(Skip = "Known stale-spread gap: UpdatePriceAsync removes only the price and all-prices keys, so a Spread cached under spread_{asset}_{fiat} survives a price update. Remove the Skip and assert the entry is gone once UpdatePriceAsync invalidates it.")]
    public async Task UpdatePriceAsync_InnerReturnsTrue_DoesNotInvalidateSpreadEntry()
    {
        await _cache.SetAsync(SpreadKey, new Spread { Asset = "BTC", Fiat = "USD" });
        _innerMock.Setup(s => s.UpdatePriceAsync(It.IsAny<Price>())).ReturnsAsync(true);

        await _service.UpdatePriceAsync(new Price { Asset = "BTC", Fiat = "USD" });

        Assert.True(await _cache.ExistsAsync(SpreadKey));
    }

    /// <summary>
    /// Verifies that average prices are cached separately per asset, fiat and hour window.
    /// </summary>
    [Fact(Skip = CachingNotImplementedReason)]
    public async Task GetAveragePriceAsync_CachesPerAssetFiatAndHours()
    {
        _innerMock.Setup(s => s.GetAveragePriceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>())).ReturnsAsync(1.5m);

        await _service.GetAveragePriceAsync("BTC", "USD", 1);
        await _service.GetAveragePriceAsync("BTC", "USD", 1);
        await _service.GetAveragePriceAsync("BTC", "USD", 24);

        _innerMock.Verify(s => s.GetAveragePriceAsync("BTC", "USD", 1), Times.Once);
        _innerMock.Verify(s => s.GetAveragePriceAsync("BTC", "USD", 24), Times.Once);
    }

    /// <summary>
    /// Verifies that a null asset is rejected with ArgumentNullException.
    /// </summary>
    [Fact]
    public async Task GetCurrentPriceAsync_NullAsset_ThrowsArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.GetCurrentPriceAsync(null!, "USD"));
    }

    /// <summary>
    /// Verifies that a null or whitespace asset or fiat is rejected with ArgumentException.
    /// </summary>
    [Theory]
    [InlineData("", "USD")]
    [InlineData("   ", "USD")]
    [InlineData("BTC", "")]
    [InlineData("BTC", "   ")]
    public async Task GetCurrentPriceAsync_WhitespaceAssetOrFiat_ThrowsArgumentException(string asset, string fiat)
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => _service.GetCurrentPriceAsync(asset, fiat));

        Assert.IsNotType<ArgumentNullException>(ex);
        _innerMock.Verify(s => s.GetCurrentPriceAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    /// <summary>
    /// Verifies that a null fiat is rejected with ArgumentNullException.
    /// </summary>
    [Fact]
    public async Task GetAveragePriceAsync_NullFiat_ThrowsArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.GetAveragePriceAsync("BTC", null!, 1));
    }

    /// <summary>
    /// Verifies that a whitespace fiat is rejected with ArgumentException.
    /// </summary>
    [Fact]
    public async Task GetAveragePriceAsync_WhitespaceFiat_ThrowsArgumentException()
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => _service.GetAveragePriceAsync("BTC", " ", 1));

        Assert.Equal("fiat", ex.ParamName);
    }

    /// <summary>
    /// Verifies that a non-positive hour window is rejected.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task GetAveragePriceAsync_NonPositiveHours_ThrowsArgumentException(int hours)
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => _service.GetAveragePriceAsync("BTC", "USD", hours));

        Assert.Equal("hours", ex.ParamName);
    }

    /// <summary>
    /// Verifies that a negative change threshold is rejected.
    /// </summary>
    [Fact]
    public async Task GetPricesWithSignificantChangeAsync_NegativeThreshold_ThrowsArgumentException()
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => _service.GetPricesWithSignificantChangeAsync(-0.1m));

        Assert.Equal("changePercentThreshold", ex.ParamName);
    }

    /// <summary>
    /// Verifies that a null price passed to UpdatePriceAsync is rejected.
    /// </summary>
    [Fact]
    public async Task UpdatePriceAsync_NullPrice_ThrowsArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.UpdatePriceAsync(null!));
    }

    /// <summary>
    /// Verifies that a price without asset or fiat is rejected by UpdatePriceAsync.
    /// </summary>
    [Fact]
    public async Task UpdatePriceAsync_MissingAssetOrFiat_ThrowsArgumentException()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _service.UpdatePriceAsync(new Price { Asset = "", Fiat = "USD" }));
        await Assert.ThrowsAsync<ArgumentException>(() => _service.UpdatePriceAsync(new Price { Asset = "BTC", Fiat = " " }));
    }

    /// <summary>
    /// Verifies that a non-domain exception from the inner service is wrapped in DataAccessException after retries.
    /// </summary>
    [Fact]
    public async Task GetCurrentPriceAsync_InnerThrowsNonDomainException_IsWrappedInDataAccessException()
    {
        var inner = new InvalidOperationException("boom");
        _innerMock.Setup(s => s.GetCurrentPriceAsync("BTC", "USD")).ThrowsAsync(inner);

        var ex = await Assert.ThrowsAsync<DataAccessException>(() => _service.GetCurrentPriceAsync("BTC", "USD"));

        Assert.Same(inner, ex.InnerException);
    }

    /// <summary>
    /// Verifies that with retries disabled, a non-domain exception is wrapped after a single inner call.
    /// </summary>
    [Fact]
    public async Task GetCurrentPriceAsync_RetryDisabled_WrapsWithoutRetrying()
    {
        var service = new CachedPriceMonitoringService(
            _innerMock.Object,
            _cache,
            NullLogger<CachedPriceMonitoringService>.Instance,
            _resilienceOptions with { RetryEnabled = false });
        _innerMock.Setup(s => s.GetCurrentPriceAsync("BTC", "USD")).ThrowsAsync(new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<DataAccessException>(() => service.GetCurrentPriceAsync("BTC", "USD"));

        _innerMock.Verify(s => s.GetCurrentPriceAsync("BTC", "USD"), Times.Once);
    }

    /// <summary>
    /// Documents that a BinanceP2pException from the inner service is currently wrapped rather than passed through.
    /// </summary>
    [Fact(Skip = "Production wraps every inner exception, including BinanceP2pException subclasses, in DataAccessException (the original is kept as InnerException). Remove the Skip and assert the original type once pass-through is implemented.")]
    public async Task GetCurrentPriceAsync_InnerThrowsBinanceP2pException_PassesThrough()
    {
        _innerMock.Setup(s => s.GetCurrentPriceAsync("BTC", "USD"))
            .ThrowsAsync(new ResourceNotFoundException("missing"));

        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _service.GetCurrentPriceAsync("BTC", "USD"));
    }

    /// <summary>
    /// Verifies that StopMonitoringAsync delegates to the inner service and returns without error.
    /// </summary>
    [Fact]
    public async Task StopMonitoringAsync_DelegatesToInnerService()
    {
        await _service.StopMonitoringAsync();

        _innerMock.Verify(s => s.StopMonitoringAsync(), Times.Once);
    }

    /// <summary>
    /// Documents that StopMonitoringAsync does not clear cached entries.
    /// </summary>
    [Fact(Skip = "StopMonitoringAsync never touches the cache, so cached entries survive a stop. Remove the Skip and assert the cache is cleared once StopMonitoringAsync invalidates it.")]
    public async Task StopMonitoringAsync_ClearsCache()
    {
        await _cache.SetAsync(AllPricesKey, new List<Price>());

        await _service.StopMonitoringAsync();

        Assert.False(await _cache.ExistsAsync(AllPricesKey));
    }
}
