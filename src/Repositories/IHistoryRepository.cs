#nullable enable
using BinanceP2pMonitor.Models;

namespace BinanceP2pMonitor.Repositories;

/// <summary>
/// Repository interface for PriceHistory entity operations
/// </summary>
public interface IHistoryRepository
{
    Task<PriceHistory?> GetByIdAsync(int id);
    Task<IEnumerable<PriceHistory>> GetHistoryByAssetAndFiatAsync(string asset, string fiat, int hours = 24);
    Task<IEnumerable<PriceHistory>> GetRecentHistoryAsync(int minutes = 60);
    Task<IEnumerable<PriceHistory>> GetHistoryByDateRangeAsync(string asset, string fiat, DateTime from, DateTime to);
    Task<int> AddAsync(PriceHistory history);
    Task<bool> DeleteOldRecordsAsync(int daysOld);

    /// <summary>
    /// Deletes records recorded more than <paramref name="daysOld"/> days ago.
    /// </summary>
    /// <param name="daysOld">Retention window in days; must be non-negative.</param>
    /// <returns>Number of rows removed by the DELETE statement.</returns>
    /// <exception cref="ArgumentException"><paramref name="daysOld"/> is negative.</exception>
    Task<int> DeleteOldRecordsCountAsync(int daysOld);

    /// <summary>
    /// Deletes the oldest records (by <c>RecordedAt</c>, then <c>Id</c>) beyond the newest <paramref name="maxRecords"/> rows.
    /// </summary>
    /// <param name="maxRecords">Number of most recent records to keep; must be non-negative. Zero deletes every row.</param>
    /// <returns>Number of rows removed; zero when the table already holds <paramref name="maxRecords"/> rows or fewer.</returns>
    /// <exception cref="ArgumentException"><paramref name="maxRecords"/> is negative.</exception>
    Task<int> TrimToMaxRecordsAsync(int maxRecords);

    Task<long> GetTotalHistoryCountAsync();
    Task<decimal> GetHighestPriceAsync(string asset, string fiat, int hours);
    Task<decimal> GetLowestPriceAsync(string asset, string fiat, int hours);
}
