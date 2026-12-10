#nullable enable
namespace BinanceP2pMonitor.Configuration;

/// <summary>
/// Configuration options for resilience policies (retry and circuit breaker)
/// </summary>
public record ResilienceOptions
{
    /// <summary>
    /// Gets or sets the maximum number of retry attempts for transient failures.
    /// Default is 3.
    /// </summary>
    public int MaxRetryAttempts { get; init; } = 3;

    /// <summary>
    /// Gets or sets the base delay for exponential backoff in milliseconds.
    /// Default is 100ms.
    /// </summary>
    public int BaseDelayMs { get; init; } = 100;

    /// <summary>
    /// Gets or sets the maximum delay for exponential backoff in milliseconds.
    /// Default is 5000ms (5 seconds).
    /// </summary>
    public int MaxDelayMs { get; init; } = 5000;

    /// <summary>
    /// Gets or sets whether to use jitter in retry delays.
    /// Default is true.
    /// </summary>
    public bool UseJitter { get; init; } = true;

    /// <summary>
    /// Gets or sets the number of consecutive failures before the circuit breaker opens.
    /// Default is 5.
    /// </summary>
    public int CircuitBreakerFailureThreshold { get; init; } = 5;

    /// <summary>
    /// Gets or sets the duration the circuit breaker stays open before transitioning to half-open.
    /// Default is 30 seconds.
    /// </summary>
    public TimeSpan CircuitBreakerOpenDuration { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets the number of successful calls required in half-open state to close the circuit.
    /// Default is 2.
    /// </summary>
    public int CircuitBreakerSuccessThreshold { get; init; } = 2;

    /// <summary>
    /// Gets or sets whether the circuit breaker is enabled.
    /// Default is true.
    /// </summary>
    public bool CircuitBreakerEnabled { get; init; } = true;

    /// <summary>
    /// Gets or sets whether retry is enabled.
    /// Default is true.
    /// </summary>
    public bool RetryEnabled { get; init; } = true;

    /// <summary>
    /// Validates the resilience options.
    /// </summary>
    /// <exception cref="ConfigurationException">Thrown when validation fails.</exception>
    public void Validate()
    {
        var errors = new List<string>();

        if (MaxRetryAttempts < 0)
            errors.Add("MaxRetryAttempts cannot be negative");

        if (BaseDelayMs < 0)
            errors.Add("BaseDelayMs cannot be negative");

        if (MaxDelayMs < BaseDelayMs)
            errors.Add("MaxDelayMs must be greater than or equal to BaseDelayMs");

        if (CircuitBreakerFailureThreshold <= 0)
            errors.Add("CircuitBreakerFailureThreshold must be positive");

        if (CircuitBreakerOpenDuration <= TimeSpan.Zero)
            errors.Add("CircuitBreakerOpenDuration must be positive");

        if (CircuitBreakerSuccessThreshold <= 0)
            errors.Add("CircuitBreakerSuccessThreshold must be positive");

        if (errors.Any())
            throw new Exceptions.ConfigurationException(
                $"ResilienceOptions validation failed: {string.Join(", ", errors)}");
    }
}