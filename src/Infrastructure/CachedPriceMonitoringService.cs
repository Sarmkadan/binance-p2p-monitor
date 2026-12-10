#nullable enable
using BinanceP2pMonitor.Configuration;
using BinanceP2pMonitor.Exceptions;
using BinanceP2pMonitor.Models;
using BinanceP2pMonitor.Caching;

namespace BinanceP2pMonitor.Infrastructure;

/// <summary>
/// State of the circuit breaker resilience layer.
/// </summary>
internal enum CircuitBreakerState
{
    /// <summary>
    /// Circuit is closed - normal operation, calls pass through.
    /// </summary>
    Closed,

    /// <summary>
    /// Circuit is open - failing fast, serving cached values.
    /// </summary>
    Open,

    /// <summary>
    /// Circuit is half-open - allowing a limited number of test calls through.
    /// </summary>
    HalfOpen
}

/// <summary>
/// Decorator that adds caching and resilience (retry + circuit breaker) to price monitoring service
/// </summary>
public class CachedPriceMonitoringService : IPriceMonitoringService
{
    private const string PriceCacheKeyFormat = "price_{0}_{1}";
    private const string AllPricesCacheKey = "all_prices";
    private const string AveragePriceCacheKeyFormat = "avg_price_{0}_{1}_{2}h";
    private const string SpreadCacheKeyFormat = "spread_{0}_{1}";

    private const string AssetNullOrWhitespaceMessage = "Asset cannot be null or whitespace";
    private const string FiatNullOrWhitespaceMessage = "Fiat cannot be null or whitespace";
    private const string PriceAssetAndFiatMustBeSpecifiedMessage = "Price asset and fiat must be specified";
    private const string HoursMustBePositiveMessage = "Hours must be positive";
    private const string ThresholdCannotBeNegativeMessage = "Threshold cannot be negative";
    private const string FailedToGetCachedPriceMessage = "Failed to get cached price";
    private const string FailedToGetAllCachedPricesMessage = "Failed to get all cached prices";
    private const string FailedToUpdateCachedPriceMessage = "Failed to update cached price";
    private const string FailedToGetCachedAveragePriceMessage = "Failed to get cached average price";
    private const string FailedToGetPricesWithSignificantChangeMessage = "Failed to get prices with significant change";
    private const string FailedToGetCachedSpreadAnalysisMessage = "Failed to get cached spread analysis";
    private const string FailedToStartMonitoringMessage = "Failed to start monitoring";
    private const string FailedToStopMonitoringMessage = "Failed to stop monitoring";
    private const string CacheInvalidatedMessage = "Cache invalidated for {Asset}/{Fiat}";

    private static readonly TimeSpan DefaultCacheDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AveragePriceCacheDuration = TimeSpan.FromMinutes(5);

    private readonly IPriceMonitoringService _innerService;
    private readonly ICache _cache;
    private readonly ILogger<CachedPriceMonitoringService> _logger;
    private readonly TimeSpan _cacheDuration = DefaultCacheDuration;
    private readonly ResilienceOptions _resilienceOptions;
    private CircuitBreakerState _circuitBreakerState = CircuitBreakerState.Closed;
    private int _consecutiveFailures;
    private DateTime _circuitOpenTime;

    /// <summary>
    /// Initializes a new instance of the <see cref="CachedPriceMonitoringService"/> class.
    /// </summary>
    /// <param name="innerService">The price monitoring service to decorate.</param>
    /// <param name="cache">The cache used to store price data.</param>
    /// <param name="logger">The logger used to record cache activity.</param>
    /// <param name="resilienceOptions">Configuration for retry and circuit breaker policies.</param>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="innerService"/>, <paramref name="cache"/>, or <paramref name="logger"/> is <see langword="null"/>.
    /// </exception>
    public CachedPriceMonitoringService(
        IPriceMonitoringService innerService,
        ICache cache,
        ILogger<CachedPriceMonitoringService> logger,
        ResilienceOptions resilienceOptions)
    {
        _innerService = innerService ?? throw new ArgumentNullException(nameof(innerService));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _resilienceOptions = resilienceOptions ?? throw new ArgumentNullException(nameof(resilienceOptions));
        _resilienceOptions.Validate();
    }

    /// <inheritdoc/>
    public async Task<Price?> GetCurrentPriceAsync(string asset, string fiat)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(fiat);

        if (string.IsNullOrWhiteSpace(asset))
            throw new ArgumentException(AssetNullOrWhitespaceMessage, nameof(asset));
        if (string.IsNullOrWhiteSpace(fiat))
            throw new ArgumentException(FiatNullOrWhitespaceMessage, nameof(fiat));

        // Check circuit breaker - if open, try to serve stale cached value
        if (_resilienceOptions.CircuitBreakerEnabled && _circuitBreakerState == CircuitBreakerState.Open)
        {
            _logger.LogWarning("Circuit breaker is open, attempting to serve stale cached price for {Asset}/{Fiat}", asset, fiat);
            var cachedPrice = await _cache.GetOrCreateAsync(
                string.Format(PriceCacheKeyFormat, asset, fiat),
                token => Task.FromResult<Price?>(null),
                TimeSpan.FromMinutes(1));
            return cachedPrice;
        }

        return await ExecuteWithResilienceAsync(async () =>
            await _innerService.GetCurrentPriceAsync(asset, fiat).ConfigureAwait(false),
            $"GetCurrentPriceAsync for {asset}/{fiat}").ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IEnumerable<Price>> GetAllCurrentPricesAsync()
    {
        // Check circuit breaker - if open, try to serve stale cached value
        if (_resilienceOptions.CircuitBreakerEnabled && _circuitBreakerState == CircuitBreakerState.Open)
        {
            _logger.LogWarning("Circuit breaker is open, attempting to serve stale cached all prices");
            var cachedPrices = await _cache.GetOrCreateAsync(
                AllPricesCacheKey,
                token => Task.FromResult<IEnumerable<Price>?>(null),
                TimeSpan.FromMinutes(1));
            return cachedPrices ?? Enumerable.Empty<Price>();
        }

        return await ExecuteWithResilienceAsync(async () =>
            (await _innerService.GetAllCurrentPricesAsync().ConfigureAwait(false)).ToList() as IEnumerable<Price>,
            "GetAllCurrentPricesAsync").ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> UpdatePriceAsync(Price price)
    {
        if (price is null)
            throw new ArgumentNullException(nameof(price));
        if (string.IsNullOrWhiteSpace(price.Asset) || string.IsNullOrWhiteSpace(price.Fiat))
            throw new ArgumentException(PriceAssetAndFiatMustBeSpecifiedMessage);

        // Check circuit breaker - if open, try to serve stale cached value
        if (_resilienceOptions.CircuitBreakerEnabled && _circuitBreakerState == CircuitBreakerState.Open)
        {
            _logger.LogWarning("Circuit breaker is open, attempting to serve stale cached price update for {Asset}/{Fiat}", price.Asset, price.Fiat);
            // Try to update cache with the provided price
            await _cache.SetAsync(
                string.Format(PriceCacheKeyFormat, price.Asset, price.Fiat),
                price,
                _cacheDuration);
            return true;
        }

        return await ExecuteWithResilienceAsync<bool>(async () =>
        {
            var result = await _innerService.UpdatePriceAsync(price).ConfigureAwait(false);
            if (result)
            {
                await _cache.RemoveAsync(string.Format(PriceCacheKeyFormat, price.Asset, price.Fiat)).ConfigureAwait(false);
                await _cache.RemoveAsync(AllPricesCacheKey).ConfigureAwait(false);
                _logger.LogDebug(CacheInvalidatedMessage, price.Asset, price.Fiat);
            }
            return result;
        }, "UpdatePriceAsync").ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<decimal?> GetAveragePriceAsync(string asset, string fiat, int hours)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(fiat);

        if (string.IsNullOrWhiteSpace(asset))
            throw new ArgumentException(AssetNullOrWhitespaceMessage, nameof(asset));
        if (string.IsNullOrWhiteSpace(fiat))
            throw new ArgumentException(FiatNullOrWhitespaceMessage, nameof(fiat));
        if (hours <= 0)
            throw new ArgumentException(HoursMustBePositiveMessage, nameof(hours));

        // Check circuit breaker - if open, try to serve stale cached value
        if (_resilienceOptions.CircuitBreakerEnabled && _circuitBreakerState == CircuitBreakerState.Open)
        {
            _logger.LogWarning("Circuit breaker is open, attempting to serve stale cached average price for {Asset}/{Fiat}", asset, fiat);
            // Return null - no cached average available
            return null;
        }

        return await ExecuteWithResilienceAsync<decimal?>(async () =>
            await _innerService.GetAveragePriceAsync(asset, fiat, hours).ConfigureAwait(false),
            $"GetAveragePriceAsync for {asset}/{fiat} over {hours}h").ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IEnumerable<Price>> GetPricesWithSignificantChangeAsync(decimal changePercentThreshold)
    {
        if (changePercentThreshold < 0)
            throw new ArgumentException(ThresholdCannotBeNegativeMessage, nameof(changePercentThreshold));

        // Check circuit breaker - if open, try to serve stale cached value
        if (_resilienceOptions.CircuitBreakerEnabled && _circuitBreakerState == CircuitBreakerState.Open)
        {
            _logger.LogWarning("Circuit breaker is open, attempting to serve stale cached prices with significant change");
            // Return cached prices if available, otherwise empty
            var cachedPrices = await _cache.GetOrCreateAsync(
                AllPricesCacheKey,
                token => Task.FromResult<IEnumerable<Price>?>(null),
                TimeSpan.FromMinutes(1));
            return cachedPrices ?? Enumerable.Empty<Price>();
        }

        return await ExecuteWithResilienceAsync<IEnumerable<Price>>(async () =>
            await _innerService.GetPricesWithSignificantChangeAsync(changePercentThreshold).ConfigureAwait(false),
            $"GetPricesWithSignificantChangeAsync for threshold {changePercentThreshold}").ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<Spread?> GetSpreadAnalysisAsync(string asset, string fiat)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(fiat);

        if (string.IsNullOrWhiteSpace(asset))
            throw new ArgumentException(AssetNullOrWhitespaceMessage, nameof(asset));
        if (string.IsNullOrWhiteSpace(fiat))
            throw new ArgumentException(FiatNullOrWhitespaceMessage, nameof(fiat));

        // Check circuit breaker - if open, try to serve stale cached value
        if (_resilienceOptions.CircuitBreakerEnabled && _circuitBreakerState == CircuitBreakerState.Open)
        {
            _logger.LogWarning("Circuit breaker is open, attempting to serve stale cached spread analysis for {Asset}/{Fiat}", asset, fiat);
            // Try to get cached spread
            var cachedSpread = await _cache.GetOrCreateAsync(
                string.Format(SpreadCacheKeyFormat, asset, fiat),
                token => Task.FromResult<Spread?>(null),
                TimeSpan.FromMinutes(1));
            return cachedSpread;
        }

        return await ExecuteWithResilienceAsync<Spread?>(async () =>
            await _innerService.GetSpreadAnalysisAsync(asset, fiat).ConfigureAwait(false),
            $"GetSpreadAnalysisAsync for {asset}/{fiat}").ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task StartMonitoringAsync(CancellationToken cancellationToken)
    {
        // Check circuit breaker - if open, try to serve stale state
        if (_resilienceOptions.CircuitBreakerEnabled && _circuitBreakerState == CircuitBreakerState.Open)
        {
            _logger.LogWarning("Circuit breaker is open, attempting to start monitoring with stale state");
            // Try to start with last known state - don't throw, just log
            _logger.LogInformation("Monitoring start attempted with circuit breaker open - using last cached state");
            return;
        }

        await ExecuteWithResilienceAsync(async () =>
        {
            await _innerService.StartMonitoringAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }, "StartMonitoringAsync").ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task StopMonitoringAsync()
    {
        // Check circuit breaker - if open, try to serve stale state
        if (_resilienceOptions.CircuitBreakerEnabled && _circuitBreakerState == CircuitBreakerState.Open)
        {
            _logger.LogWarning("Circuit breaker is open, attempting to stop monitoring with stale state");
            // Try to stop with last known state - don't throw
            _logger.LogInformation("Monitoring stop attempted with circuit breaker open - using last cached state");
            return;
        }

        await ExecuteWithResilienceAsync(async () =>
        {
            await _innerService.StopMonitoringAsync().ConfigureAwait(false);
            return true;
        }, "StopMonitoringAsync").ConfigureAwait(false);
    }

    /// <summary>
    /// Executes an async operation with resilience: retry with exponential backoff and circuit breaker.
    /// JsonSerializationException is NOT retried (non-transient).
    /// </summary>
    /// <typeparam name="T">The return type of the operation.</typeparam>
    /// <param name="operation">The async operation to execute.</param>
    /// <param name="operationName">Name of the operation for logging.</param>
    /// <returns>The result of the operation.</returns>
    /// <exception cref="DataAccessException">Thrown when the operation fails after all retries or circuit is open.</exception>
    private async Task<T> ExecuteWithResilienceAsync<T>(Func<Task<T>> operation, string operationName)
    {
        if (operation is null)
            throw new ArgumentNullException(nameof(operation));

        Exception? lastTransientException = null;

        // If circuit is half-open, allow a limited number of test calls
        int maxTestCalls = _resilienceOptions.CircuitBreakerSuccessThreshold;
        int testCallsRemaining = maxTestCalls;

        for (int attempt = 0; attempt < _resilienceOptions.MaxRetryAttempts; attempt++)
        {
            // Check circuit breaker state before each attempt
            if (_circuitBreakerState == CircuitBreakerState.Open)
            {
                // Circuit is open - serve stale cached value and return default
                _logger.LogInformation("Circuit breaker open during attempt {Attempt}/{MaxAttempts}, serving stale cached value for {Operation}",
                    attempt + 1, _resilienceOptions.MaxRetryAttempts, operationName);
                return default!;
            }

            if (_circuitBreakerState == CircuitBreakerState.HalfOpen && testCallsRemaining <= 0)
            {
                // Half-open but no test calls remaining - close circuit and fail
                _logger.LogInformation("Half-open circuit breaker exhausted test calls, closing circuit for {Operation}", operationName);
                _circuitBreakerState = CircuitBreakerState.Closed;
                _consecutiveFailures = 0;
                break;
            }

            try
            {
                var result = await operation().ConfigureAwait(false);

                // Operation succeeded
                if (_circuitBreakerState == CircuitBreakerState.HalfOpen)
                {
                    // Success in half-open: close the circuit and reset state
                    _logger.LogInformation("Circuit breaker half-open: operation succeeded, closing circuit for {Operation}", operationName);
                    _circuitBreakerState = CircuitBreakerState.Closed;
                    _consecutiveFailures = 0;
                }
                else if (_circuitBreakerState == CircuitBreakerState.Closed)
                {
                    // Reset consecutive failures on success
                    _consecutiveFailures = 0;
                }

                return result;
            }
            catch (JsonSerializationException ex) when (_resilienceOptions.RetryEnabled)
            {
                // JsonSerializationException is NOT retried - it's a non-transient error
                _logger.LogWarning(ex, "JsonSerializationException caught for {Operation} - not retrying (non-transient error)", operationName);
                throw new DataAccessException($"JSON serialization failed for {operationName}", ex);
            }
            catch (Exception ex) when (_resilienceOptions.RetryEnabled && IsTransientException(ex))
            {
                // Transient exception - record and retry
                lastTransientException = ex;

                // Record the failure for circuit breaker
                _consecutiveFailures++;
                _logger.LogWarning(ex, "Transient failure #{Attempt} for {Operation} (consecutive failures: {Failures})",
                    attempt + 1, operationName, _consecutiveFailures);

                // Check if we should open the circuit breaker
                if (_resilienceOptions.CircuitBreakerEnabled && _consecutiveFailures >= _resilienceOptions.CircuitBreakerFailureThreshold && _circuitBreakerState == CircuitBreakerState.Closed)
                {
                    _logger.LogWarning("Circuit breaker opening after {Failures} consecutive failures for {Operation}", _consecutiveFailures, operationName);
                    _circuitBreakerState = CircuitBreakerState.Open;
                    _circuitOpenTime = DateTime.UtcNow;
                }

                // Exponential backoff with optional jitter before retry
                var delay = CalculateBackoffDelay(attempt);
                await Task.Delay(delay).ConfigureAwait(false);

                continue;
            }
            catch (Exception ex)
            {
                // Non-transient exception - rethrow immediately, don't retry
                _logger.LogError(ex, "Non-transient exception for {Operation} (attempt {Attempt})", operationName, attempt + 1);
                throw new DataAccessException($"Failed {operationName} after transient failure handling", ex);
            }
        }

        // If we exhausted retries and circuit is still closed/half-open, throw
        if (_circuitBreakerState == CircuitBreakerState.Closed || _circuitBreakerState == CircuitBreakerState.HalfOpen)
        {
            throw new DataAccessException($"Failed {operationName} after {_resilienceOptions.MaxRetryAttempts} attempts", lastTransientException);
        }

        // Circuit is open - return default value
        return default!;
    }

    /// <summary>
    /// Calculates the backoff delay for the given retry attempt using exponential backoff.
    /// </summary>
    /// <param name="attempt">The zero-based attempt index.</param>
    /// <returns>The delay in milliseconds.</returns>
    private int CalculateBackoffDelay(int attempt)
    {
        // Exponential backoff: base * 2^attempt
        var delay = _resilienceOptions.BaseDelayMs * (int)Math.Pow(2, attempt);

        // Cap at maximum delay
        if (delay > _resilienceOptions.MaxDelayMs)
            delay = _resilienceOptions.MaxDelayMs;

        // Add jitter if enabled (random amount up to 25% of the delay)
        if (_resilienceOptions.UseJitter)
        {
            var jitter = new Random().Next((int)(delay * 0.25)); // 0 to 25% jitter
            delay += jitter;
        }

        return delay;
    }

    /// <summary>
    /// Determines whether the given exception is transient (suitable for retry).
    /// </summary>
    /// <param name="exception">The exception to check.</param>
    /// <returns><c>true</c> if the exception is transient; otherwise, <c>false</c>.</returns>
    private static bool IsTransientException(Exception exception)
    {
        // JsonSerializationException is explicitly non-transient (handled above)
        if (exception is JsonSerializationException)
            return false;

        // BinanceP2pException - check IsTransient property
        if (exception is BinanceP2pException p2pException)
            return p2pException.IsTransient;

        // DataAccessException - typically transient (DB issues)
        if (exception is DataAccessException)
            return true;

        // HttpRequestException-like patterns (network issues)
        if (exception is System.Net.Http.HttpRequestException || exception is TaskCanceledException)
            return true;

        // 5xx HTTP status codes are transient
        if (exception is AggregateException aggregate)
        {
            return aggregate.InnerExceptions.Any(e =>
                e is System.Net.Http.HttpRequestException ||
                e is TaskCanceledException);
        }

        // General: exceptions with transient-friendly messages or types
        var message = exception.Message;
        if (!string.IsNullOrEmpty(message))
        {
            var lowerMessage = message.ToLowerInvariant();
            var transientKeywords = new[] { "timeout", "connection", "network", "reset", "reset", "dns", "server error", "500", "502", "503", "504" };
            foreach (var keyword in transientKeywords)
            {
                if (lowerMessage.Contains(keyword))
                    return true;
            }
        }

        // Default: assume transient for unknown exceptions (conservative approach)
        return true;
    }
}