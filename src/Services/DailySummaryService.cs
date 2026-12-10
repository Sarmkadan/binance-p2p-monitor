#nullable enable
using BinanceP2pMonitor.Configuration;
using BinanceP2pMonitor.Integration;
using BinanceP2pMonitor.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Globalization;

namespace BinanceP2pMonitor.Services;

/// <summary>
/// Background service that sends a daily price summary via Telegram at a configurable UTC hour.
/// Configure the send time with <c>AppSettings.DailySummaryHourUtc</c> (0–23).
/// Set it to <c>-1</c> to disable this service entirely.
/// </summary>
public class DailySummaryService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly AppSettings _settings;
    private readonly ILogger<DailySummaryService> _logger;

    public DailySummaryService(
        IServiceProvider serviceProvider,
        AppSettings settings,
        ILogger<DailySummaryService> logger)
    {
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_settings.DailySummaryHourUtc < 0)
        {
            _logger.LogInformation("Daily summary service disabled (DailySummaryHourUtc = -1)");
            return;
        }

        if (!_settings.EnableTelegramNotifications)
        {
            _logger.LogInformation("Daily summary service disabled (Telegram notifications are off)");
            return;
        }

        _logger.LogInformation("Daily summary service started. Summary will be sent at {Hour:D2}:00 UTC",
            _settings.DailySummaryHourUtc);

        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = GetDelayUntilNextRun(_settings.DailySummaryHourUtc, DateTime.UtcNow);
            _logger.LogDebug("Next daily summary in {Delay}", delay);

            try
            {
                await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                await SendDailySummaryAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error sending daily price summary");
            }
        }

        _logger.LogInformation("Daily summary service stopped");
    }

    internal async Task SendDailySummaryAsync(CancellationToken ct)
    {
        using var scope = _serviceProvider.CreateScope();
        var historyRepository = scope.ServiceProvider.GetRequiredService<IHistoryRepository>();
        var priceRepository = scope.ServiceProvider.GetRequiredService<IPriceRepository>();
        var telegram = scope.ServiceProvider.GetRequiredService<ITelegramNotificationClient>();

        var pairs = new List<PairSummary>();

        foreach (var asset in _settings.MonitoredAssets)
        {
            foreach (var fiat in _settings.MonitoredFiats)
            {
                try
                {
                    // Repository returns rows ordered by RecordedAt DESC, so history[0] is the newest record.
                    var history = (await historyRepository
                        .GetHistoryByAssetAndFiatAsync(asset, fiat, 24)
                        .ConfigureAwait(false)).ToList();

                    if (history.Count == 0)
                        continue;

                    var allPrices = history.Select(h => h.BuyPrice)
                        .Concat(history.Select(h => h.SellPrice))
                        .ToList();

                    var latest = await priceRepository
                        .GetLatestByAssetAndFiatAsync(asset, fiat)
                        .ConfigureAwait(false);

                    pairs.Add(new PairSummary(
                        asset,
                        fiat,
                        allPrices.Min(),
                        allPrices.Max(),
                        allPrices.Average(),
                        latest?.BuyPrice ?? history[0].BuyPrice,
                        latest?.SellPrice ?? history[0].SellPrice));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to collect summary data for {Asset}/{Fiat}", asset, fiat);
                }
            }
        }

        if (pairs.Count == 0)
        {
            _logger.LogInformation("No price history available for daily summary — skipping Telegram message");
            return;
        }

        if (!long.TryParse(_settings.TelegramAdminChatId, out var chatId))
        {
            _logger.LogWarning("Invalid TelegramAdminChatId — cannot send daily summary");
            return;
        }

        var sent = await telegram.SendMessageAsync(chatId, BuildMessage(pairs), ct).ConfigureAwait(false);

        if (sent)
            _logger.LogInformation("Daily price summary sent");
        else
            _logger.LogWarning("Daily price summary was not delivered: Telegram send returned false");
    }

    /// <summary>
    /// Builds the HTML message body for the daily summary from the collected per-pair statistics.
    /// Prices are rendered with two decimals using <see cref="CultureInfo.InvariantCulture"/>, so the
    /// output does not depend on the host's current culture. The date header is the current UTC date.
    /// </summary>
    /// <param name="pairs">The statistics for each asset/fiat pair that had history data.</param>
    /// <returns>The message text; contains only the header when <paramref name="pairs"/> is empty.</returns>
    internal static string BuildMessage(IReadOnlyList<PairSummary> pairs)
    {
        var lines = new System.Text.StringBuilder();
        lines.AppendLine("<b>📊 Daily Price Summary</b>");
        lines.AppendLine(FormattableString.Invariant($"<i>{DateTime.UtcNow:yyyy-MM-dd} · 24 h window · UTC</i>"));
        lines.AppendLine();

        foreach (var pair in pairs)
        {
            lines.AppendLine(FormattableString.Invariant($"<b>{pair.Asset}/{pair.Fiat}</b>"));
            lines.AppendLine(FormattableString.Invariant(
                $"  Min: {pair.MinPrice:F2}  Max: {pair.MaxPrice:F2}  Avg: {pair.AvgPrice:F2}"));
            lines.AppendLine(FormattableString.Invariant(
                $"  Current — Buy: {pair.CurrentBuy:F2}  Sell: {pair.CurrentSell:F2}"));
            lines.AppendLine();
        }

        return lines.ToString();
    }

    /// <summary>
    /// Returns the <see cref="TimeSpan"/> to wait from <paramref name="nowUtc"/> until the next occurrence of <paramref name="targetHour"/> UTC.
    /// If <paramref name="nowUtc"/> is exactly at <paramref name="targetHour"/>:00:00, the result is 24 hours, not zero.
    /// </summary>
    /// <param name="targetHour">Hour of the day in UTC, 0–23.</param>
    /// <param name="nowUtc">The current time in UTC.</param>
    /// <returns>A positive span no longer than 24 hours.</returns>
    internal static TimeSpan GetDelayUntilNextRun(int targetHour, DateTime nowUtc)
    {
        var next = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, targetHour, 0, 0, DateTimeKind.Utc);

        if (next <= nowUtc)
            next = next.AddDays(1);

        return next - nowUtc;
    }

    /// <summary>
    /// Statistics for one asset/fiat pair over the 24 h window. Prices are in fiat per unit of asset.
    /// </summary>
    /// <param name="Asset">The asset symbol, e.g. <c>USDT</c>.</param>
    /// <param name="Fiat">The fiat symbol, e.g. <c>RUB</c>.</param>
    /// <param name="MinPrice">Lowest buy or sell price in the window.</param>
    /// <param name="MaxPrice">Highest buy or sell price in the window.</param>
    /// <param name="AvgPrice">Mean of all buy and sell prices in the window.</param>
    /// <param name="CurrentBuy">Latest buy price, or the newest history record's buy price when no latest price exists.</param>
    /// <param name="CurrentSell">Latest sell price, or the newest history record's sell price when no latest price exists.</param>
    internal sealed record PairSummary(
        string Asset,
        string Fiat,
        decimal MinPrice,
        decimal MaxPrice,
        decimal AvgPrice,
        decimal CurrentBuy,
        decimal CurrentSell);
}
