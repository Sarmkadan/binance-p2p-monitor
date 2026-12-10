#nullable enable
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using BinanceP2pMonitor.Caching;
using BinanceP2pMonitor.Configuration;
using BinanceP2pMonitor.Integration;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace BinanceP2pMonitor.Tests;

public class TelegramNotificationClientTests
{
    private static readonly DateTime FixedTimestamp = new(2026, 12, 10, 9, 30, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("BTC/USD: PriceChange alert when < 2%", "BTC/USD: PriceChange alert when &lt; 2%")]
    [InlineData("BTC/USD: PriceChange alert when <= 2%", "BTC/USD: PriceChange alert when &lt;= 2%")]
    [InlineData("BTC/USD: PriceChange alert when > 2%", "BTC/USD: PriceChange alert when &gt; 2%")]
    [InlineData("Tom & Jerry", "Tom &amp; Jerry")]
    [InlineData("&lt;already&gt;", "&amp;lt;already&amp;gt;")]
    public void BuildPriceAlertMessage_EscapesDynamicReason(string reason, string expectedFragment)
    {
        var message = TelegramNotificationClient.BuildPriceAlertMessage("BTC", "USD", 1m, 2m, reason, FixedTimestamp);

        message.Should().Contain($"<b>Reason:</b> {expectedFragment}\n");
        message.Should().Contain("<b>Price Alert: BTC/USD</b>");
    }

    [Fact]
    public void BuildPriceAlertMessage_EscapesAssetAndFiat()
    {
        var message = TelegramNotificationClient.BuildPriceAlertMessage("A<B", "C&D>", 1m, 2m, "reason", FixedTimestamp);

        message.Should().Contain("<b>Price Alert: A&lt;B/C&amp;D&gt;</b>");
    }

    [Fact]
    public void BuildPriceAlertMessage_FormatsNumbersWithInvariantCultureUnderDeDe()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");

            var message = TelegramNotificationClient.BuildPriceAlertMessage("BTC", "EUR", 1234.5m, 0.1234m, "reason", FixedTimestamp);

            message.Should().Contain("<b>Buy:</b> 1234.5000\n");
            message.Should().Contain("<b>Sell:</b> 0.1234\n");
            message.Should().Contain("<b>Time:</b> 2026-12-10 09:30:00 UTC");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public async Task SendPriceAlertAsync_InvalidChatId_ReturnsFalseWithoutThrowing()
    {
        var client = CreateClient(botToken: "123456:test-token", adminChatId: "not-a-number");

        var result = await client.SendPriceAlertAsync("BTC", "USD", 1m, 2m, "reason");

        result.Should().BeFalse();
    }

    [Fact]
    public async Task SendPriceAlertAsync_EmptyChatId_ReturnsFalseWithoutThrowing()
    {
        var client = CreateClient(botToken: "123456:test-token", adminChatId: string.Empty);

        var result = await client.SendPriceAlertAsync("BTC", "USD", 1m, 2m, "reason");

        result.Should().BeFalse();
    }

    [Fact]
    public async Task SendMessageAsync_MissingToken_ReturnsFalseWithoutThrowing()
    {
        var client = CreateClient(botToken: string.Empty, adminChatId: "12345");

        var result = await client.SendMessageAsync(12345, "hello");

        result.Should().BeFalse();
    }

    [Fact]
    public async Task SendRateLimitedAsync_MissingToken_ReturnsFalseWithoutThrowing()
    {
        var client = CreateClient(botToken: "   ", adminChatId: "12345");

        var result = await client.SendRateLimitedAsync("key", "hello", TimeSpan.FromMinutes(1));

        result.Should().BeFalse();
    }

    [Fact]
    public void Constructor_MissingToken_DoesNotThrow()
    {
        var act = () => CreateClient(botToken: string.Empty, adminChatId: string.Empty);

        act.Should().NotThrow();
    }

    private static TelegramNotificationClient CreateClient(string botToken, string adminChatId)
    {
        var settings = new AppSettings
        {
            TelegramBotToken = botToken,
            TelegramAdminChatId = adminChatId,
        };

        return new TelegramNotificationClient(
            settings,
            NullLogger<TelegramNotificationClient>.Instance,
            Substitute.For<ICache>());
    }
}
