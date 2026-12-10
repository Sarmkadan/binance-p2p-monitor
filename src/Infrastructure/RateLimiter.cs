#nullable enable
namespace BinanceP2pMonitor.Infrastructure;

/// <summary>
/// Implements token bucket rate limiting algorithm
/// </summary>
public sealed class RateLimiter
{
	private readonly int _maxRequests;
	private readonly TimeSpan _timeWindow;
	private readonly Dictionary<string, TokenBucket> _buckets = new();
	private readonly ReaderWriterLockSlim _lock = new();
	private const int Zero = 0;
	private static readonly TimeSpan ZeroTimeSpan = TimeSpan.Zero;

	/// <summary>
/// Initializes a new instance of the RateLimiter class with the specified maximum requests and time window.
/// </summary>
/// <param name="maxRequests">The maximum number of requests allowed in the time window.</param>
/// <param name="timeWindow">The time window for the rate limit.</param>
public RateLimiter(int maxRequests, TimeSpan timeWindow)
	{
		if (maxRequests <= Zero)
			throw new ArgumentOutOfRangeException(nameof(maxRequests));

		if (timeWindow <= ZeroTimeSpan)
			throw new ArgumentOutOfRangeException(nameof(timeWindow));

		_maxRequests = maxRequests;
		_timeWindow = timeWindow;
	}

	/// <summary>
	/// Checks if a request is allowed for the given key
	/// </summary>
	public bool IsAllowed(string key)
	{
		if (key == null)
			throw new ArgumentNullException(nameof(key));

		_lock.EnterWriteLock();
		try
		{
			if (!_buckets.TryGetValue(key, out var bucket))
			{
				bucket = new TokenBucket(_maxRequests, _timeWindow);
				_buckets[key] = bucket;
			}

			return bucket.TryConsumeToken();
		}
		finally
		{
			_lock.ExitWriteLock();
		}
	}

	/// <summary>
	/// Gets remaining tokens for a key
	/// </summary>
	public int GetRemainingTokens(string key)
	{
		if (key == null)
			throw new ArgumentNullException(nameof(key));

		// Write lock: reading token state triggers a refill, which mutates the bucket.
		_lock.EnterWriteLock();
		try
		{
			return _buckets.TryGetValue(key, out var bucket)
			? bucket.GetRemainingTokens()
			: _maxRequests;
		}
		finally
		{
			_lock.ExitWriteLock();
		}
	}

	/// <summary>
	/// Resets the bucket for a key
	/// </summary>
	public void Reset(string key)
	{
		if (key == null)
			throw new ArgumentNullException(nameof(key));

		_lock.EnterWriteLock();
		try
		{
			_buckets.Remove(key);
		}
		finally
		{
			_lock.ExitWriteLock();
		}
	}

	/// <summary>
	/// Clears all buckets
	/// </summary>
	public void ClearAll()
	{
		_lock.EnterWriteLock();
		try
		{
			_buckets.Clear();
		}
		finally
		{
			_lock.ExitWriteLock();
		}
	}

	/// <summary>
	/// Removes buckets that have not been accessed within the specified interval
	/// </summary>
	public int CleanupStaleBuckets(TimeSpan maxIdle)
	{
		if (maxIdle < ZeroTimeSpan)
			throw new ArgumentOutOfRangeException(nameof(maxIdle));

		_lock.EnterWriteLock();
		try
		{
			var cutoff = DateTime.UtcNow - maxIdle;
			var staleKeys = _buckets
				.Where(pair => pair.Value.LastAccessTime < cutoff)
				.Select(pair => pair.Key)
				.ToList();

			foreach (var key in staleKeys)
				_buckets.Remove(key);

			return staleKeys.Count;
		}
		finally
		{
			_lock.ExitWriteLock();
		}
	}

	/// <summary>
	/// Gets time until next token is available
	/// </summary>
	public TimeSpan? GetTimeUntilNextToken(string key)
	{
		if (key == null)
			throw new ArgumentNullException(nameof(key));

		// Write lock: reading token state triggers a refill, which mutates the bucket.
		_lock.EnterWriteLock();
		try
		{
			return _buckets.TryGetValue(key, out var bucket)
			? bucket.GetTimeUntilNextToken()
			: null;
		}
		finally
		{
			_lock.ExitWriteLock();
		}
	}

	/// <summary>
	/// Gets a serializable snapshot of the current rate limiter state.
	/// </summary>
	/// <returns>A snapshot containing all bucket states.</returns>
	public RateLimiterSnapshot GetState()
	{
		_lock.EnterReadLock();
		try
		{
			var buckets = new List<TokenBucketSnapshot>(_buckets.Count);
			foreach (var pair in _buckets)
			{
				var bucket = pair.Value;
				lock (bucket.SyncLock)
				{
					buckets.Add(new TokenBucketSnapshot(
						pair.Key,
						bucket.Tokens,
						bucket.LastRefillTime,
						bucket.LastAccessTime));
				}
			}
			return new RateLimiterSnapshot(_maxRequests, _timeWindow, buckets);
		}
		finally
		{
			_lock.ExitReadLock();
		}
	}

	/// <summary>
	/// Creates a new RateLimiter instance from a snapshot, applying clock-skew and stale-timestamp guards.
	/// </summary>
	/// <param name="snapshot">The snapshot to restore from.</param>
	/// <returns>A new RateLimiter instance with restored state.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="snapshot"/> is <see langword="null"/>.</exception>
	public static RateLimiter FromSnapshot(RateLimiterSnapshot snapshot)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		var limiter = new RateLimiter(snapshot.MaxRequests, snapshot.TimeWindow);
		var now = DateTime.UtcNow;
		var refillWindow = snapshot.TimeWindow;

		limiter._lock.EnterWriteLock();
		try
		{
			foreach (var bucketSnapshot in snapshot.Buckets)
			{
				// Clamp lastRefillTime to [now - refillWindow, now] to prevent burst or permanent block
				var clampedRefillTime = bucketSnapshot.LastRefillTime;
				var minRefillTime = now - refillWindow;
				if (clampedRefillTime < minRefillTime)
					clampedRefillTime = minRefillTime;
				if (clampedRefillTime > now)
					clampedRefillTime = now;

				// Clamp lastAccessTime similarly
				var clampedAccessTime = bucketSnapshot.LastAccessTime;
				if (clampedAccessTime < minRefillTime)
					clampedAccessTime = minRefillTime;
				if (clampedAccessTime > now)
					clampedAccessTime = now;

				// Calculate tokens that would have been refilled since clampedRefillTime
				var timePassed = now - clampedRefillTime;
				var tokensToAdd = timePassed >= refillWindow
					? snapshot.MaxRequests
					: (int)Math.Floor((double)timePassed.Ticks / refillWindow.Ticks * snapshot.MaxRequests);

				var restoredTokens = Math.Min(snapshot.MaxRequests, bucketSnapshot.Tokens + tokensToAdd);

				var bucket = new TokenBucket(snapshot.MaxRequests, snapshot.TimeWindow)
				{
					Tokens = restoredTokens,
					LastRefillTime = clampedRefillTime,
					LastAccessTime = clampedAccessTime
				};

				limiter._buckets[bucketSnapshot.Key] = bucket;
			}
		}
		finally
		{
			limiter._lock.ExitWriteLock();
		}

		return limiter;
	}

	private class TokenBucket
	{
		private readonly int _capacity;
		private readonly TimeSpan _refillPeriod;
		private int _tokens;
		private DateTime _lastRefillTime;
		private DateTime _lastAccessTime;
		private readonly object _syncLock = new object();

		public DateTime LastAccessTime { get => _lastAccessTime; internal set => _lastAccessTime = value; }
		public int Tokens { get => _tokens; internal set => _tokens = value; }
		public DateTime LastRefillTime { get => _lastRefillTime; internal set => _lastRefillTime = value; }
		public object SyncLock => _syncLock;

		public TokenBucket(int capacity, TimeSpan refillPeriod)
		{
			_capacity = capacity;
			_refillPeriod = refillPeriod;
			_tokens = capacity;
			_lastRefillTime = DateTime.UtcNow;
			_lastAccessTime = _lastRefillTime;
		}

		public bool TryConsumeToken()
		{
			lock (_syncLock)
			{
				_lastAccessTime = DateTime.UtcNow;
				Refill();
				if (_tokens > Zero)
				{
					_tokens--;
					return true;
				}
				return false;
			}
		}

		public int GetRemainingTokens()
		{
			lock (_syncLock)
			{
				_lastAccessTime = DateTime.UtcNow;
				Refill();
				return _tokens;
			}
		}

		public TimeSpan? GetTimeUntilNextToken()
		{
			lock (_syncLock)
			{
				_lastAccessTime = DateTime.UtcNow;
				Refill();
				if (_tokens > Zero)
					return ZeroTimeSpan;

				return _lastRefillTime.Add(_refillPeriod) - DateTime.UtcNow;
			}
		}

		private void Refill()
		{
			var now = DateTime.UtcNow;
			var timePassed = now - _lastRefillTime;

			if (timePassed >= _refillPeriod)
			{
				_tokens = _capacity;
				_lastRefillTime = now;
			}
		}
	}

	/// <summary>
	/// Immutable snapshot of a rate limiter's configuration and bucket states.
	/// </summary>
	public sealed class RateLimiterSnapshot
	{
		/// <summary>
		/// Gets the maximum number of requests allowed in the time window.
		/// </summary>
		public int MaxRequests { get; }

		/// <summary>
		/// Gets the time window for the rate limit.
		/// </summary>
		public TimeSpan TimeWindow { get; }

		/// <summary>
		/// Gets the collection of bucket snapshots.
		/// </summary>
		public IReadOnlyList<TokenBucketSnapshot> Buckets { get; }

		/// <summary>
		/// Initializes a new instance of the <see cref="RateLimiterSnapshot"/> class.
		/// </summary>
		/// <param name="maxRequests">The maximum number of requests allowed in the time window.</param>
		/// <param name="timeWindow">The time window for the rate limit.</param>
		/// <param name="buckets">The collection of bucket snapshots.</param>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="buckets"/> is <see langword="null"/>.</exception>
		public RateLimiterSnapshot(int maxRequests, TimeSpan timeWindow, IReadOnlyList<TokenBucketSnapshot> buckets)
		{
			MaxRequests = maxRequests;
			TimeWindow = timeWindow;
			Buckets = buckets ?? throw new ArgumentNullException(nameof(buckets));
		}
	}

	/// <summary>
	/// Immutable snapshot of a single token bucket's state.
	/// </summary>
	public sealed class TokenBucketSnapshot
	{
		/// <summary>
		/// Gets the key identifying this bucket.
		/// </summary>
		public string Key { get; }

		/// <summary>
		/// Gets the number of tokens in the bucket at snapshot time.
		/// </summary>
		public int Tokens { get; }

		/// <summary>
		/// Gets the last refill timestamp (UTC).
		/// </summary>
		public DateTime LastRefillTime { get; }

		/// <summary>
		/// Gets the last access timestamp (UTC).
		/// </summary>
		public DateTime LastAccessTime { get; }

		/// <summary>
		/// Initializes a new instance of the <see cref="TokenBucketSnapshot"/> class.
		/// </summary>
		/// <param name="key">The key identifying this bucket.</param>
		/// <param name="tokens">The number of tokens in the bucket.</param>
		/// <param name="lastRefillTime">The last refill timestamp (UTC).</param>
		/// <param name="lastAccessTime">The last access timestamp (UTC).</param>
		/// <exception cref="ArgumentNullException">Thrown when <paramref name="key"/> is <see langword="null"/>.</exception>
		public TokenBucketSnapshot(string key, int tokens, DateTime lastRefillTime, DateTime lastAccessTime)
		{
			Key = key ?? throw new ArgumentNullException(nameof(key));
			Tokens = tokens;
			LastRefillTime = lastRefillTime;
			LastAccessTime = lastAccessTime;
		}
	}
}
