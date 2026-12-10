#nullable enable
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BinanceP2pMonitor.Infrastructure;

/// <summary>
/// Provides JSON serialization and deserialization for <see cref="RateLimiter"/> state,
/// with safeguards against clock-skew and stale-timestamp bugs when restoring across process restarts.
/// </summary>
public static class RateLimiterJsonExtensions
{
    private const string MaxRequestsPropertyName = "maxRequests";
    private const string TimeWindowPropertyName = "timeWindow";
    private const string BucketsPropertyName = "buckets";
    private const string KeyPropertyName = "key";
    private const string TokensPropertyName = "tokens";
    private const string LastRefillTimePropertyName = "lastRefillTime";
    private const string LastAccessTimePropertyName = "lastAccessTime";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Serializes the current state of the rate limiter to a JSON string.
    /// </summary>
    /// <param name="rateLimiter">The rate limiter to serialize.</param>
    /// <returns>A JSON string representing the rate limiter state.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="rateLimiter"/> is <see langword="null"/>.</exception>
    public static string Serialize(this RateLimiter rateLimiter)
    {
        ArgumentNullException.ThrowIfNull(rateLimiter);

        var state = rateLimiter.GetState();
        return JsonSerializer.Serialize(state, SerializerOptions);
    }

    /// <summary>
    /// Deserializes a JSON string into a new <see cref="RateLimiter"/> instance,
    /// applying clock-skew and stale-timestamp guards.
    /// </summary>
    /// <param name="json">The JSON string to deserialize.</param>
    /// <returns>A new <see cref="RateLimiter"/> instance with restored state.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="json"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="json"/> is empty or whitespace.</exception>
    /// <exception cref="JsonException">Thrown when the JSON is malformed or missing required properties.</exception>
    public static RateLimiter Deserialize(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        var state = JsonSerializer.Deserialize<RateLimiterState>(json, SerializerOptions)
            ?? throw new JsonException("Deserialized rate limiter state is null.");

        return state.ToRateLimiter();
    }

    /// <summary>
    /// Attempts to deserialize a JSON string into a new <see cref="RateLimiter"/> instance.
    /// </summary>
    /// <param name="json">The JSON string to deserialize.</param>
    /// <param name="rateLimiter">The deserialized rate limiter, or <see langword="null"/> if deserialization failed.</param>
    /// <returns><see langword="true"/> if deserialization succeeded; otherwise <see langword="false"/>.</returns>
    public static bool TryDeserialize(string? json, out RateLimiter? rateLimiter)
    {
        rateLimiter = null;

        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            rateLimiter = Deserialize(json);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed class RateLimiterState
    {
        [JsonPropertyName(MaxRequestsPropertyName)]
        public int MaxRequests { get; set; }

        [JsonPropertyName(TimeWindowPropertyName)]
        public TimeSpan TimeWindow { get; set; }

        [JsonPropertyName(BucketsPropertyName)]
        public List<TokenBucketState> Buckets { get; set; } = new();

        public RateLimiter ToRateLimiter()
        {
            var snapshot = new RateLimiter.RateLimiterSnapshot(
                MaxRequests,
                TimeWindow,
                Buckets.Select(b => new RateLimiter.TokenBucketSnapshot(b.Key, b.Tokens, b.LastRefillTime, b.LastAccessTime)).ToList());
            return RateLimiter.FromSnapshot(snapshot);
        }
    }

    private sealed class TokenBucketState
    {
        [JsonPropertyName(KeyPropertyName)]
        public string Key { get; set; } = string.Empty;

        [JsonPropertyName(TokensPropertyName)]
        public int Tokens { get; set; }

        [JsonPropertyName(LastRefillTimePropertyName)]
        public DateTime LastRefillTime { get; set; }

        [JsonPropertyName(LastAccessTimePropertyName)]
        public DateTime LastAccessTime { get; set; }
    }
}