#nullable enable
namespace BinanceP2pMonitor.Caching;

/// <summary>
/// In-memory cache implementation with expiration support
/// </summary>
public class MemoryCache : ICache, IDisposable
{
    private readonly Dictionary<string, CacheEntry> _cache = new();
    private readonly ReaderWriterLockSlim _lock = new();
    private readonly ILogger<MemoryCache> _logger;
    private readonly Dictionary<string, KeyGate> _gates = new();
    private Timer? _cleanupTimer;
    private int _disposed;

    public MemoryCache(ILogger<MemoryCache> logger)
    {
        _logger = logger;
        // Start cleanup timer to remove expired entries every 5 minutes
        _cleanupTimer = new Timer(RemoveExpiredEntries, null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
    }

    public Task<T?> GetAsync<T>(string key, CancellationToken ct = default)
    {
        return Task.FromResult(TryGet<T>(key).Value);
    }

    public Task SetAsync<T>(string key, T value, TimeSpan? expiration = null, CancellationToken ct = default)
    {
        _lock.EnterWriteLock();
        try
        {
            _cache[key] = new CacheEntry { Value = value, ExpiresAt = expiration.HasValue ? DateTime.UtcNow.Add(expiration.Value) : null };
            _logger.LogDebug("Cache set for key: {Key}, expiration: {Expiration}", key, expiration);
        }
        finally
        {
            _lock.ExitWriteLock();
        }

        return Task.CompletedTask;
    }

    public Task RemoveAsync(string key, CancellationToken ct = default)
    {
        _lock.EnterWriteLock();
        try
        {
            _cache.Remove(key);
            _logger.LogDebug("Cache removed for key: {Key}", key);
        }
        finally
        {
            _lock.ExitWriteLock();
        }

        return Task.CompletedTask;
    }

    public Task<bool> ExistsAsync(string key, CancellationToken ct = default)
    {
        return Task.FromResult(TryGet<object>(key).Found);
    }

    public Task ClearAsync(CancellationToken ct = default)
    {
        _lock.EnterWriteLock();
        try
        {
            var count = _cache.Count;
            _cache.Clear();
            _logger.LogInformation("Cache cleared, removed {Count} entries", count);
        }
        finally
        {
            _lock.ExitWriteLock();
        }

        return Task.CompletedTask;
    }

    public async Task<T> GetOrCreateAsync<T>(string key, Func<CancellationToken, Task<T>> factory, TimeSpan? expiration = null, CancellationToken ct = default)
    {
        var (found, cached) = TryGet<T>(key);
        if (found)
            return cached!;

        // Serialise factory calls per key so concurrent misses create the value only once.
        var gate = AcquireGate(key);
        try
        {
            await gate.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // Another caller may have stored the value while this one was waiting.
                (found, cached) = TryGet<T>(key);
                if (found)
                    return cached!;

                var value = await factory(ct).ConfigureAwait(false);
                await SetAsync(key, value, expiration, ct).ConfigureAwait(false);
                return value;
            }
            finally
            {
                gate.Semaphore.Release();
            }
        }
        finally
        {
            ReleaseGate(key, gate);
        }
    }

    /// <summary>
    /// Looks up a live entry. Returns <c>Found = true</c> for any stored entry, including one holding null or default.
    /// An expired entry is reported as not found and removed, but only if it is still the same instance.
    /// </summary>
    private (bool Found, T? Value) TryGet<T>(string key)
    {
        CacheEntry? expiredEntry = null;
        _lock.EnterReadLock();
        try
        {
            if (_cache.TryGetValue(key, out var entry))
            {
                if (!entry.IsExpired)
                {
                    _logger.LogDebug("Cache hit for key: {Key}", key);
                    return (true, (T?)entry.Value);
                }

                expiredEntry = entry;
            }
        }
        finally
        {
            _lock.ExitReadLock();
        }

        if (expiredEntry is not null)
            RemoveIfSame(key, expiredEntry);

        return (false, default);
    }

    private void RemoveIfSame(string key, CacheEntry expected)
    {
        _lock.EnterWriteLock();
        try
        {
            if (_cache.TryGetValue(key, out var current) && ReferenceEquals(current, expected))
                _cache.Remove(key);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    private KeyGate AcquireGate(string key)
    {
        lock (_gates)
        {
            if (!_gates.TryGetValue(key, out var gate))
            {
                gate = new KeyGate();
                _gates.Add(key, gate);
            }

            gate.Refs++;
            return gate;
        }
    }

    private void ReleaseGate(string key, KeyGate gate)
    {
        lock (_gates)
        {
            if (--gate.Refs == 0)
            {
                _gates.Remove(key);
                gate.Semaphore.Dispose();
            }
        }
    }

    private void RemoveExpiredEntries(object? state)
    {
        _lock.EnterWriteLock();
        try
        {
            var expiredKeys = _cache
                .Where(kvp => kvp.Value.IsExpired)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var key in expiredKeys)
                _cache.Remove(key);

            if (expiredKeys.Any())
                _logger.LogDebug("Removed {Count} expired cache entries", expiredKeys.Count);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _cleanupTimer?.Dispose();
        _cleanupTimer = null;
        _lock.Dispose();
    }

    private sealed class KeyGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        /// <summary>Callers currently holding or waiting on this gate; guarded by <c>_gates</c>.</summary>
        public int Refs { get; set; }
    }

    private class CacheEntry
    {
        public object? Value { get; set; }
        public DateTime? ExpiresAt { get; set; }
        public bool IsExpired => ExpiresAt.HasValue && DateTime.UtcNow > ExpiresAt.Value;
    }
}
