#nullable enable

using System.Globalization;
using Telegram.Bot;
using Telegram.Bot.Types.Enums;
using BinanceP2pMonitor.Caching;
using BinanceP2pMonitor.Configuration;
using BinanceP2pMonitor.Utilities;
using Microsoft.Extensions.Logging;

namespace BinanceP2pMonitor.Integration;

/// <summary>
/// Interface for sending notifications via Telegram.
/// </summary>
public interface ITelegramNotificationClient
{
    /// <summary>
    /// Sends a message to the specified chat ID.
    /// </summary>
    /// <param name="chatId">The ID of the chat to send the message to.</param>
    /// <param name="message">The message to send.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>True if the message was sent successfully, false otherwise.</returns>
    Task<bool> SendMessageAsync(long chatId, string message, CancellationToken ct = default);

    /// <summary>
    /// Sends a price alert message to the Telegram admin chat.
    /// </summary>
    /// <param name="asset">The asset being alerted.</param>
    /// <param name="fiat">The fiat currency being alerted.</param>
    /// <param name="buyPrice">The buy price of the asset.</param>
    /// <param name="sellPrice">The sell price of the asset.</param>
    /// <param name="alertReason">The reason for the alert.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>True if the message was sent successfully, false otherwise.</returns>
    Task<bool> SendPriceAlertAsync(string asset, string fiat, decimal buyPrice, decimal sellPrice, string alertReason, CancellationToken ct = default);

    /// <summary>
    /// Sends a rate-limited message to the Telegram admin chat.
    /// </summary>
    /// <param name="cacheKey">The cache key to check for rate limiting.</param>
    /// <param name="message">The message to send.</param>
    /// <param name="rateLimitWindow">The rate limit window.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>True if the message was sent successfully, false otherwise.</returns>
    Task<bool> SendRateLimitedAsync(string cacheKey, string message, TimeSpan rateLimitWindow, CancellationToken ct = default);
}

/// <summary>
/// Implementation of the ITelegramNotificationClient interface.
/// </summary>
public class TelegramNotificationClient : ITelegramNotificationClient
{
    private const int MaxLogMessageLength = 100;
    private const string RateLimitCacheKeyPrefix = "telegram_ratelimit_";
    private const string PriceAlertMessageFormat =
        "<b>Price Alert: {0}/{1}</b>\n\n" +
        "<b>Buy:</b> {2:F4}\n" +
        "<b>Sell:</b> {3:F4}\n\n" +
        "<b>Reason:</b> {4}\n" +
        "<b>Time:</b> {5:yyyy-MM-dd HH:mm:ss} UTC";

    private readonly Lazy<TelegramBotClient?> _botClient;
    private readonly ILogger<TelegramNotificationClient> _logger;
    private readonly ICache _cache;
    private readonly AppSettings _appSettings;

    /// <summary>
    /// Initializes a new instance of the TelegramNotificationClient class.
    /// </summary>
    /// <param name="appSettings">The application settings.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="cache">The cache.</param>
    public TelegramNotificationClient(
        AppSettings appSettings,
        ILogger<TelegramNotificationClient> logger,
        ICache cache)
    {
        _appSettings = appSettings ?? throw new ArgumentNullException(nameof(appSettings));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));

        var botToken = _appSettings.TelegramBotToken;
        _botClient = new Lazy<TelegramBotClient?>(() =>
            string.IsNullOrWhiteSpace(botToken) ? null : new TelegramBotClient(botToken));
    }

    /// <summary>
    /// Escapes text for use inside Telegram HTML parse mode by replacing '&amp;', '&lt;' and '&gt;'.
    /// </summary>
    /// <param name="text">The text to escape; must not be <see langword="null"/>.</param>
    /// <returns>The escaped text, safe to embed in an HTML-formatted message.</returns>
    internal static string EscapeHtml(string text)
    {
        return text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
    }

    /// <summary>
    /// Builds the HTML price alert message. Dynamic values are HTML-escaped; numbers and the timestamp use invariant culture.
    /// </summary>
    /// <param name="asset">The asset symbol; escaped before insertion.</param>
    /// <param name="fiat">The fiat currency code; escaped before insertion.</param>
    /// <param name="buyPrice">The buy price, formatted with four decimal places.</param>
    /// <param name="sellPrice">The sell price, formatted with four decimal places.</param>
    /// <param name="alertReason">The alert description; escaped before insertion.</param>
    /// <param name="timestampUtc">The UTC time shown in the message.</param>
    /// <returns>The HTML message text.</returns>
    internal static string BuildPriceAlertMessage(string asset, string fiat, decimal buyPrice, decimal sellPrice, string alertReason, DateTime timestampUtc)
    {
        return string.Format(
            CultureInfo.InvariantCulture,
            PriceAlertMessageFormat,
            EscapeHtml(asset),
            EscapeHtml(fiat),
            buyPrice,
            sellPrice,
            EscapeHtml(alertReason),
            timestampUtc);
    }

    /// <summary>
    /// Sends a message to the specified chat ID.
    /// </summary>
    /// <param name="chatId">The ID of the chat to send the message to.</param>
    /// <param name="message">The message to send.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>True if the message was sent successfully, false otherwise.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is <see langword="null"/>.</exception>
    public async Task<bool> SendMessageAsync(long chatId, string message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        var botClient = _botClient.Value;
        if (botClient is null)
        {
            _logger.LogWarning("Telegram message not sent: TelegramBotToken is not configured");
            return false;
        }

        try
        {
            _logger.LogDebug("Sending Telegram message to {ChatId}: {Message}", chatId, message.Truncate(MaxLogMessageLength));
            var sentMessage = await botClient.SendTextMessageAsync(
                chatId: chatId,
                text: message,
                parseMode: ParseMode.Html,
                cancellationToken: ct);

            _logger.LogInformation("Message sent. MessageId: {MessageId}", sentMessage.MessageId);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send Telegram message to {ChatId}", chatId);
            return false;
        }
    }

    /// <summary>
    /// Sends a price alert message to the Telegram admin chat.
    /// </summary>
    /// <param name="asset">The asset being alerted.</param>
    /// <param name="fiat">The fiat currency being alerted.</param>
    /// <param name="buyPrice">The buy price of the asset.</param>
    /// <param name="sellPrice">The sell price of the asset.</param>
    /// <param name="alertReason">The reason for the alert.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>True if the message was sent successfully, false otherwise.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="asset"/>, <paramref name="fiat"/> or <paramref name="alertReason"/> is <see langword="null"/>.</exception>
    public async Task<bool> SendPriceAlertAsync(string asset, string fiat, decimal buyPrice, decimal sellPrice, string alertReason, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(fiat);
        ArgumentNullException.ThrowIfNull(alertReason);

        if (!TryGetAdminChatId(out var chatId))
            return false;

        var message = BuildPriceAlertMessage(asset, fiat, buyPrice, sellPrice, alertReason, DateTime.UtcNow);
        return await SendMessageAsync(chatId, message, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a rate-limited message to the Telegram admin chat.
    /// </summary>
    /// <param name="cacheKey">The cache key to check for rate limiting.</param>
    /// <param name="message">The message to send.</param>
    /// <param name="rateLimitWindow">The rate limit window.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>True if the message was sent successfully, false otherwise.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="cacheKey"/> or <paramref name="message"/> is <see langword="null"/>.</exception>
    public async Task<bool> SendRateLimitedAsync(string cacheKey, string message, TimeSpan rateLimitWindow, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cacheKey);
        ArgumentNullException.ThrowIfNull(message);

        var lastSentKey = $"{RateLimitCacheKeyPrefix}{cacheKey}";
        var exists = await _cache.ExistsAsync(lastSentKey, ct).ConfigureAwait(false);
        if (exists)
        {
            _logger.LogWarning("Message rate limited for key: {CacheKey}", cacheKey);
            return false;
        }

        if (!TryGetAdminChatId(out var chatId))
            return false;

        var success = await SendMessageAsync(chatId, message, ct).ConfigureAwait(false);
        if (success)
            await _cache.SetAsync(lastSentKey, DateTime.UtcNow, rateLimitWindow, ct).ConfigureAwait(false);

        return success;
    }

    /// <summary>
    /// Parses <c>TelegramAdminChatId</c> from settings and logs a warning when it is not a valid integer.
    /// </summary>
    /// <param name="chatId">The parsed chat ID when the method returns true; otherwise 0.</param>
    /// <returns>True if the configured value parsed as a 64-bit integer; otherwise false.</returns>
    private bool TryGetAdminChatId(out long chatId)
    {
        if (long.TryParse(_appSettings.TelegramAdminChatId, NumberStyles.Integer, CultureInfo.InvariantCulture, out chatId))
            return true;

        _logger.LogWarning("Telegram message not sent: TelegramAdminChatId is missing or not a valid chat ID");
        return false;
    }
}
