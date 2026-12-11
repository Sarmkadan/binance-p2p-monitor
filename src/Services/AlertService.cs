#nullable enable
using System.Globalization;
using BinanceP2pMonitor.Configuration;
using BinanceP2pMonitor.Constants;
using BinanceP2pMonitor.Exceptions;
using BinanceP2pMonitor.Models;
using BinanceP2pMonitor.Repositories;
using BinanceP2pMonitor.Integration;
using Microsoft.Extensions.Logging;

namespace BinanceP2pMonitor.Services;

/// <summary>
/// Service for managing price alerts and sending notifications
/// </summary>
public class AlertService : IAlertService
{
    private readonly IAlertRepository _alertRepository;
    private readonly AppSettings _settings;
    private readonly ILogger<AlertService> _logger;
    private readonly ITelegramNotificationClient _telegramNotificationClient;
    private readonly IWebhookNotificationClient _webhookNotificationClient;

    public AlertService(
        IAlertRepository alertRepository,
        AppSettings settings,
        ILogger<AlertService> logger,
        ITelegramNotificationClient telegramNotificationClient,
        IWebhookNotificationClient webhookNotificationClient)
    {
        _alertRepository = alertRepository ?? throw new ArgumentNullException(nameof(alertRepository));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _telegramNotificationClient = telegramNotificationClient ?? throw new ArgumentNullException(nameof(telegramNotificationClient));
        _webhookNotificationClient = webhookNotificationClient ?? throw new ArgumentNullException(nameof(webhookNotificationClient));
    }

    /// <summary>
    /// Creates a new alert
    /// </summary>
    public async Task<int> CreateAlertAsync(PriceAlert alert)
    {
        try
        {
            if (alert is null || !alert.IsValid())
                throw new InvalidAlertException("Alert configuration is invalid");

            var userAlertCount = await GetActiveAlertCountAsync(alert.UserId).ConfigureAwait(false);
            if (userAlertCount >= _settings.MaxAlertsPerUser)
                throw new InvalidAlertException(
                    $"Maximum number of alerts ({_settings.MaxAlertsPerUser}) reached");

            alert.CreatedAt = DateTime.UtcNow;
            alert.UpdatedAt = DateTime.UtcNow;

            return await _alertRepository.AddAsync(alert).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating alert for user {UserId}", alert?.UserId);
            throw;
        }
    }

    /// <summary>
    /// Updates an existing alert
    /// </summary>
    public async Task<bool> UpdateAlertAsync(PriceAlert alert)
    {
        try
        {
            if (alert is null || alert.Id <= 0 || !alert.IsValid())
                throw new InvalidAlertException("Alert configuration is invalid");

            alert.UpdatedAt = DateTime.UtcNow;
            return await _alertRepository.UpdateAsync(alert).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating alert {AlertId}", alert?.Id);
            throw;
        }
    }

    /// <summary>
    /// Deletes an alert
    /// </summary>
    public async Task<bool> DeleteAlertAsync(int alertId)
    {
        try
        {
            return await _alertRepository.DeleteAsync(alertId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting alert {AlertId}", alertId);
            throw;
        }
    }

    /// <summary>
    /// Gets user's alerts
    /// </summary>
    public async Task<IEnumerable<PriceAlert>> GetUserAlertsAsync(int userId)
    {
        try
        {
            return await _alertRepository.GetUserAlertsAsync(userId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving alerts for user {UserId}", userId);
            throw;
        }
    }

    /// <summary>
    /// Checks which alerts should trigger for a price update
    /// </summary>
    public async Task<IEnumerable<PriceAlert>> CheckTriggersAsync(Price currentPrice)
    {
        try
        {
            if (currentPrice is null || !currentPrice.IsValid())
                return Enumerable.Empty<PriceAlert>();

            var alerts = await _alertRepository.GetAlertsByAssetAndFiatAsync(currentPrice.Asset, currentPrice.Fiat).ConfigureAwait(false);
            var triggeredAlerts = new List<PriceAlert>();

            foreach (var alert in alerts)
            {
                var changePercent = alert.AlertType switch
                {
                    AlertType.PriceChange => currentPrice.BuyChangePercent,
                    AlertType.HighSpreadAlert or AlertType.LowSpreadAlert => currentPrice.CalculateSpread(),
                    _ => 0
                };

                // Re-arm before the cooldown/mute checks so a retreat is never missed
                if (TryRearm(alert, changePercent))
                {
                    await UpdateAlertAsync(alert).ConfigureAwait(false);
                }

                if (alert.IsInCooldownPeriod(_settings.AlertCooldownMinutes))
                    continue;

                if (alert.IsMuted)
                    continue;

                if (ShouldTriggerWithHysteresis(alert, changePercent))
                {
                    alert.RecordTrigger(changePercent);
                    await UpdateAlertAsync(alert).ConfigureAwait(false);
                    triggeredAlerts.Add(alert);

                    _logger.LogInformation("Alert triggered: {AlertDescription}", alert.GetDescription());

                    var reason = $"{alert.GetDescription()} (measured {changePercent.ToString("F4", CultureInfo.InvariantCulture)}%)";
                    await DeliverTriggeredAlertAsync(alert, currentPrice, reason).ConfigureAwait(false);
                }
            }

            return triggeredAlerts;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error checking alert triggers");
            throw;
        }
    }

    /// <summary>
    /// Sends a triggered alert over the Telegram and webhook channels concurrently.
    /// A failure in one channel is logged and does not affect the other channel or the caller.
    /// </summary>
    /// <param name="alert">The alert that fired.</param>
    /// <param name="price">The price update that caused the alert to fire.</param>
    /// <param name="reason">The human-readable reason, including the measured value.</param>
    private async Task DeliverTriggeredAlertAsync(PriceAlert alert, Price price, string reason)
    {
        var deliveries = new List<Task>();

        if (_settings.EnableTelegramNotifications)
            deliveries.Add(SendTelegramAlertSafelyAsync(alert, price, reason));

        if (_settings.EnableWebhookNotifications && !string.IsNullOrWhiteSpace(_settings.WebhookUrl))
            deliveries.Add(SendWebhookAlertSafelyAsync(alert, price, reason));

        await Task.WhenAll(deliveries).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a triggered alert to the owner's chat when the owner is loaded and accepts notifications;
    /// otherwise sends it to the admin chat. Exceptions are logged and not rethrown.
    /// </summary>
    /// <param name="alert">The alert that fired.</param>
    /// <param name="price">The price update that caused the alert to fire.</param>
    /// <param name="reason">The human-readable reason, including the measured value.</param>
    private async Task SendTelegramAlertSafelyAsync(PriceAlert alert, Price price, string reason)
    {
        try
        {
            var owner = alert.User;
            if (owner is not null && owner.ReceiveNotifications)
            {
                var text = $"<b>Price Alert</b>\n{TelegramNotificationClient.EscapeHtml(reason)}";
                await _telegramNotificationClient.SendMessageAsync(owner.TelegramChatId, text).ConfigureAwait(false);
            }
            else
            {
                await _telegramNotificationClient.SendPriceAlertAsync(
                    price.Asset,
                    price.Fiat,
                    price.BuyPrice,
                    price.SellPrice,
                    reason).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Failed to deliver alert {AlertId} via {Channel}: {ExceptionType}", alert.Id, "Telegram", ex.GetType().Name);
        }
    }

    /// <summary>
    /// Sends a triggered alert to the configured webhook. Exceptions are logged and not rethrown.
    /// </summary>
    /// <param name="alert">The alert that fired.</param>
    /// <param name="price">The price update that caused the alert to fire.</param>
    /// <param name="reason">The human-readable reason, including the measured value.</param>
    private async Task SendWebhookAlertSafelyAsync(PriceAlert alert, Price price, string reason)
    {
        try
        {
            await _webhookNotificationClient.SendPriceAlertAsync(
                price.Asset,
                price.Fiat,
                price.BuyPrice,
                price.SellPrice,
                reason).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Failed to deliver alert {AlertId} via {Channel}: {ExceptionType}", alert.Id, "Webhook", ex.GetType().Name);
        }
    }

    /// <summary>
    /// Re-arms a disarmed alert once the observed change has retreated beyond the hysteresis band
    /// (below threshold minus margin for upward alerts, above threshold plus margin for downward alerts).
    /// </summary>
    /// <param name="alert">The alert to evaluate; modified in place when re-armed.</param>
    /// <param name="currentChange">Current price change or spread percentage.</param>
    /// <returns>True if the alert was re-armed and must be persisted; otherwise false.</returns>
    private bool TryRearm(PriceAlert alert, decimal currentChange)
    {
        if (alert.IsArmed)
            return false;

        var margin = GetHysteresisMargin(alert);
        var retreated = alert.LastTriggerDirection switch
        {
            AlertDirection.Up => currentChange < alert.Threshold - margin,
            AlertDirection.Down => currentChange > alert.Threshold + margin,
            _ => true
        };

        if (!retreated)
            return false;

        alert.Rearm();
        return true;
    }

    /// <summary>
    /// Gets the hysteresis margin, in percentage points, that the value must retreat past before a disarmed alert re-arms.
    /// </summary>
    /// <param name="alert">The alert whose margin is requested.</param>
    /// <returns>The spread margin for spread alerts; the price change margin otherwise.</returns>
    private decimal GetHysteresisMargin(PriceAlert alert)
    {
        return alert.AlertType is AlertType.HighSpreadAlert or AlertType.LowSpreadAlert
            ? _settings.SpreadHysteresisPercent
            : _settings.PriceChangeHysteresisPercent;
    }

    /// <summary>
    /// Determines if an alert should fire: it must be armed and its condition must hold.
    /// Re-arming is handled separately by <see cref="TryRearm"/>.
    /// </summary>
    /// <param name="alert">The alert to check</param>
    /// <param name="currentChange">Current price change percentage</param>
    /// <returns>True if the alert should trigger</returns>
    private static bool ShouldTriggerWithHysteresis(PriceAlert alert, decimal currentChange)
    {
        return alert.IsArmed && alert.ShouldTrigger(currentChange);
    }

    /// <summary>
    /// Sends a notification via Telegram
    /// </summary>
    public async Task SendNotificationAsync(long telegramChatId, string message)
    {
        try
        {
            if (!_settings.EnableTelegramNotifications)
                return;

            if (string.IsNullOrWhiteSpace(message))
                throw new ArgumentException("Message cannot be empty");

            // For per-user alerts, ensure _telegramNotificationClient.SendMessageAsync accepts and uses the chatId.
            var sent = await _telegramNotificationClient.SendMessageAsync(telegramChatId, message).ConfigureAwait(false);
            if (sent)
                _logger.LogInformation("Notification sent to {ChatId}: {Message}", telegramChatId, message);
            else
                _logger.LogWarning("Notification not delivered to {ChatId}", telegramChatId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending notification to {ChatId}", telegramChatId);
            throw;
        }
    }

    /// <summary>
    /// Sends notifications to multiple users
    /// </summary>
    public async Task SendBulkNotificationsAsync(IEnumerable<long> chatIds, string message)
    {
        try
        {
            var tasks = chatIds.Select(chatId => SendNotificationAsync(chatId, message));
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending bulk notifications");
            throw;
        }
    }

    /// <summary>
    /// Tests an alert by sending a test notification
    /// </summary>
    public async Task<bool> TestAlertAsync(int alertId)
    {
        try
        {
            var alert = await _alertRepository.GetByIdAsync(alertId).ConfigureAwait(false);
            if (alert is null)
                throw new ResourceNotFoundException($"Alert {alertId} not found");

            var testMessage = $"Test notification for {TelegramNotificationClient.EscapeHtml(alert.GetDescription())}";
            await SendNotificationAsync(alert.User?.TelegramChatId ?? 0, testMessage).ConfigureAwait(false);

            _logger.LogInformation("Alert test sent for alert {AlertId}", alertId);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error testing alert {AlertId}", alertId);
            throw;
        }
    }

    /// <summary>
    /// Gets count of active alerts for a user
    /// </summary>
    public async Task<int> GetActiveAlertCountAsync(int userId)
    {
        try
        {
            return await _alertRepository.GetUserAlertCountAsync(userId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting alert count for user {UserId}", userId);
            throw;
        }
    }

    /// <summary>
    /// Sets the muted status of an alert.
    /// </summary>
    /// <param name="alertId">The ID of the alert.</param>
    /// <param name="isMuted">True to mute the alert; false to unmute it.</param>
    /// <returns>True if the operation was successful; otherwise, false.</returns>
    public async Task<bool> SetMutedAsync(int alertId, bool isMuted)
    {
        try
        {
            return await _alertRepository.SetMutedAsync(alertId, isMuted).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error setting muted status for alert {AlertId}", alertId);
            throw;
        }
    }
}
