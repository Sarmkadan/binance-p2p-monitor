#nullable enable
using BinanceP2pMonitor.Services;
using Microsoft.Extensions.Logging;

namespace BinanceP2pMonitor.Tests;

/// <summary>
/// Unit tests for <see cref="WebSocketService.TryParseTicker"/> covering Binance ticker frames,
/// acknowledgements, error replies and invalid input.
/// </summary>
public class WebSocketServiceTests
{
    private const long EventTimeMs = 1700000000123;

    private static WebSocketService CreateService() =>
        new(Mock.Of<ILogger<WebSocketService>>());

    private static string TickerWithStringPrices() =>
        $"{{\"e\":\"24hrTicker\",\"E\":{EventTimeMs},\"s\":\"BNBUSDT\",\"b\":\"600.10\",\"a\":\"600.40\"}}";

    /// <summary>
    /// Tests that a ticker with prices encoded as JSON strings is parsed into the expected event arguments.
    /// </summary>
    [Fact]
    public void TryParseTicker_StringEncodedPrices_ReturnsTrueWithPrices()
    {
        using var service = CreateService();

        var parsed = service.TryParseTicker(TickerWithStringPrices(), out var args);

        parsed.Should().BeTrue();
        args.Should().NotBeNull();
        args!.Asset.Should().Be("BNB");
        args.Fiat.Should().Be("USDT");
        args.BuyPrice.Should().Be(600.10m);
        args.SellPrice.Should().Be(600.40m);
    }

    /// <summary>
    /// Tests that a ticker with prices encoded as JSON numbers is parsed the same way as string-encoded prices.
    /// </summary>
    [Fact]
    public void TryParseTicker_NumericPrices_ReturnsTrueWithPrices()
    {
        using var service = CreateService();
        var json = $"{{\"e\":\"24hrTicker\",\"E\":{EventTimeMs},\"s\":\"BNBUSDT\",\"b\":600.10,\"a\":600.40}}";

        var parsed = service.TryParseTicker(json, out var args);

        parsed.Should().BeTrue();
        args!.Asset.Should().Be("BNB");
        args.Fiat.Should().Be("USDT");
        args.BuyPrice.Should().Be(600.10m);
        args.SellPrice.Should().Be(600.40m);
    }

    /// <summary>
    /// Tests that the event time is converted from epoch milliseconds to a UTC <see cref="DateTime"/>.
    /// </summary>
    [Fact]
    public void TryParseTicker_ValidTicker_UpdateTimeIsUtcFromEpochMilliseconds()
    {
        using var service = CreateService();

        service.TryParseTicker(TickerWithStringPrices(), out var args);

        args!.UpdateTime.Should().Be(new DateTime(2023, 11, 14, 22, 13, 20, 123, DateTimeKind.Utc));
        args.UpdateTime.Kind.Should().Be(DateTimeKind.Utc);
    }

    /// <summary>
    /// Tests that a subscription acknowledgement is not treated as a ticker.
    /// </summary>
    [Fact]
    public void TryParseTicker_AckFrame_ReturnsFalse()
    {
        using var service = CreateService();

        var parsed = service.TryParseTicker("{\"result\":null,\"id\":123}", out var args);

        parsed.Should().BeFalse();
        args.Should().BeNull();
    }

    /// <summary>
    /// Tests that an error reply from the server is not treated as a ticker.
    /// </summary>
    [Fact]
    public void TryParseTicker_ErrorFrame_ReturnsFalse()
    {
        using var service = CreateService();

        var parsed = service.TryParseTicker("{\"error\":{\"code\":2,\"msg\":\"Invalid request\"},\"id\":1}", out var args);

        parsed.Should().BeFalse();
        args.Should().BeNull();
    }

    /// <summary>
    /// Tests that text which is not valid JSON is rejected without throwing.
    /// </summary>
    [Fact]
    public void TryParseTicker_InvalidJson_ReturnsFalse()
    {
        using var service = CreateService();

        var parsed = service.TryParseTicker("{\"s\":\"BNBUSDT\",\"b\":", out var args);

        parsed.Should().BeFalse();
        args.Should().BeNull();
    }

    /// <summary>
    /// Tests that a ticker without a symbol is rejected.
    /// </summary>
    [Fact]
    public void TryParseTicker_MissingSymbol_ReturnsFalse()
    {
        using var service = CreateService();
        var json = $"{{\"e\":\"24hrTicker\",\"E\":{EventTimeMs},\"b\":\"600.10\",\"a\":\"600.40\"}}";

        var parsed = service.TryParseTicker(json, out var args);

        parsed.Should().BeFalse();
        args.Should().BeNull();
    }

    /// <summary>
    /// Tests that a ticker with a zero bid price is rejected.
    /// </summary>
    [Fact]
    public void TryParseTicker_ZeroBid_ReturnsFalse()
    {
        using var service = CreateService();
        var json = $"{{\"e\":\"24hrTicker\",\"E\":{EventTimeMs},\"s\":\"BNBUSDT\",\"b\":\"0\",\"a\":\"600.40\"}}";

        var parsed = service.TryParseTicker(json, out var args);

        parsed.Should().BeFalse();
        args.Should().BeNull();
    }

    /// <summary>
    /// Tests that a ticker with an event time of zero is rejected.
    /// </summary>
    [Fact]
    public void TryParseTicker_ZeroEventTime_ReturnsFalse()
    {
        using var service = CreateService();
        var json = "{\"e\":\"24hrTicker\",\"E\":0,\"s\":\"BNBUSDT\",\"b\":\"600.10\",\"a\":\"600.40\"}";

        var parsed = service.TryParseTicker(json, out var args);

        parsed.Should().BeFalse();
        args.Should().BeNull();
    }
}
