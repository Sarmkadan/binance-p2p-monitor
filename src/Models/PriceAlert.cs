#nullable enable
using System.ComponentModel.DataAnnotations;
using BinanceP2pMonitor.Constants;

namespace BinanceP2pMonitor.Models;

/// <summary>
/// Represents a price alert configuration for monitoring
/// </summary>
public class PriceAlert
{
    [Key]
    public int Id { get; set; }

    [Required]
    [StringLength(20)]
    public string Asset { get; set; } = string.Empty;

    [Required]
    [StringLength(10)]
    public string Fiat { get; set; } = string.Empty;

    [Required]
    public AlertType AlertType { get; set; }

    [Required]
    [Range(0, 100)]
    public decimal Threshold { get; set; }

    [Required]
    public AlertCondition Condition { get; set; }

    [Required]
    public bool IsEnabled { get; set; }

    [Required]
    public bool IsMuted { get; set; } = false;

    [Required]
    public int UserId { get; set; }

    [Required]
    public DateTime CreatedAt { get; set; }

    [Required]
    public DateTime UpdatedAt { get; set; }

    [Range(0, long.MaxValue)]
    public long? LastTriggeredAt { get; set; }

    [Range(1, int.MaxValue)]
    public int TriggerCount { get; set; } = 0;

    [Range(0, 100)]
    public decimal HysteresisThreshold { get; set; }

    public AlertDirection LastTriggerDirection { get; set; }

    [StringLength(500)]
    public string? Notes { get; set; }

    public UserProfile? User { get; set; }

    /// <summary>
    /// Determines if this alert should trigger based on current price change
    /// </summary>
    public bool ShouldTrigger(decimal currentChange)
    {
        if (!IsEnabled)
            return false;

        return Condition switch
        {
            AlertCondition.GreaterThan => currentChange > Threshold,
            AlertCondition.LessThan => currentChange < Threshold,
            AlertCondition.Equals => Math.Abs(currentChange - Threshold) < 0.01m,
            AlertCondition.GreaterThanOrEqual => currentChange >= Threshold,
            AlertCondition.LessThanOrEqual => currentChange <= Threshold,
            _ => false
        };
    }

    /// <summary>
    /// Checks if enough time has passed since last trigger (cooldown period in minutes)
    /// </summary>
    public bool IsInCooldownPeriod(int cooldownMinutes = 5)
    {
        if (LastTriggeredAt is null)
            return false;

        var lastTrigger = DateTime.FromBinary(LastTriggeredAt.Value);
        var elapsed = DateTime.UtcNow - lastTrigger;

        return elapsed.TotalMinutes < cooldownMinutes;
    }

    /// <summary>
    /// Determines if this alert should trigger based on current price change, evaluating all gating conditions.
    /// This is a pure function with no side effects, suitable for unit testing.
    /// </summary>
    /// <param name="currentChange">The current price change or spread percentage to evaluate.</param>
    /// <param name="nowUtc">The current UTC time to use for cooldown evaluation.</param>
    /// <param name="cooldownMinutes">The cooldown period in minutes (default 5).</param>
    /// <returns>
    /// <c>true</c> if the alert is enabled, not in cooldown, armed (hysteresis satisfied), and the trigger condition is met;
    /// otherwise, <c>false</c>.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if <paramref name="cooldownMinutes"/> is negative.</exception>
    public bool ShouldTrigger(decimal currentChange, DateTime nowUtc, int cooldownMinutes = 5)
    {
        if (cooldownMinutes < 0)
            throw new ArgumentOutOfRangeException(nameof(cooldownMinutes), "Cooldown minutes cannot be negative.");

        if (!IsEnabled)
            return false;

        if (LastTriggeredAt is not null)
        {
            var lastTrigger = DateTime.FromBinary(LastTriggeredAt.Value);
            var elapsed = nowUtc - lastTrigger;
            if (elapsed.TotalMinutes < cooldownMinutes)
                return false;
        }

        if (!IsArmed)
            return false;

        return ShouldTrigger(currentChange);
    }

    /// <summary>
    /// Updates the last triggered timestamp and increments counter
    /// </summary>
    public void RecordTrigger()
    {
        LastTriggeredAt = DateTime.UtcNow.ToBinary();
        TriggerCount++;
        UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Updates the last triggered timestamp, increments counter, and disarms the alert for hysteresis
    /// </summary>
    /// <param name="currentChange">The current price change percentage that triggered the alert</param>
    public void RecordTrigger(decimal currentChange)
    {
        LastTriggeredAt = DateTime.UtcNow.ToBinary();
        TriggerCount++;

        HysteresisThreshold = currentChange;
        LastTriggerDirection = GetTriggerDirection();

        UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Gets the direction in which this alert fires; <see cref="AlertDirection.Unknown"/> for alerts without hysteresis
    /// </summary>
    /// <returns>
    /// <see cref="AlertDirection.Up"/> for high spread alerts and for price change alerts with a greater-than condition;
    /// <see cref="AlertDirection.Down"/> for low spread alerts and for price change alerts with a less-than condition;
    /// otherwise <see cref="AlertDirection.Unknown"/>.
    /// </returns>
    public AlertDirection GetTriggerDirection()
    {
        return AlertType switch
        {
            AlertType.HighSpreadAlert => AlertDirection.Up,
            AlertType.LowSpreadAlert => AlertDirection.Down,
            AlertType.PriceChange => Condition switch
            {
                AlertCondition.GreaterThan or AlertCondition.GreaterThanOrEqual => AlertDirection.Up,
                AlertCondition.LessThan or AlertCondition.LessThanOrEqual => AlertDirection.Down,
                _ => AlertDirection.Unknown
            },
            _ => AlertDirection.Unknown
        };
    }

    /// <summary>
    /// Gets a value indicating whether the alert may fire; false while it is disarmed after a trigger
    /// </summary>
    public bool IsArmed => LastTriggerDirection == AlertDirection.Unknown;

    /// <summary>
    /// Re-arms a disarmed alert so that it can fire again on the next crossing
    /// </summary>
    public void Rearm()
    {
        LastTriggerDirection = AlertDirection.Unknown;
        UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Validates alert configuration
    /// </summary>
    public bool IsValid()
    {
        return Threshold >= 0 && Threshold <= 100 &&
            !string.IsNullOrWhiteSpace(Asset) && !string.IsNullOrWhiteSpace(Fiat) &&
            UserId > 0;
    }

    /// <summary>
    /// Gets a human-readable description of the alert
    /// </summary>
    public string GetDescription()
    {
        var conditionText = Condition switch
        {
            AlertCondition.GreaterThan => ">",
            AlertCondition.LessThan => "<",
            AlertCondition.Equals => "=",
            AlertCondition.GreaterThanOrEqual => ">=",
            AlertCondition.LessThanOrEqual => "<=",
            _ => "?"
        };

        return $"{Asset}/{Fiat}: {AlertType} alert when {conditionText} {Threshold}%";
    }

    /// <summary>
    /// Toggles the enabled state of the alert
    /// </summary>
    public void Toggle()
    {
        IsEnabled = !IsEnabled;
        UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Toggles the muted state of the alert
    /// </summary>
    public void ToggleMute()
    {
        IsMuted = !IsMuted;
        UpdatedAt = DateTime.UtcNow;
    }
}
