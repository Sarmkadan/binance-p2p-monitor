#nullable enable
using BinanceP2pMonitor.Services;

namespace BinanceP2pMonitor.Workers;

/// <summary>
/// Background worker for cleaning up old records from database
/// </summary>
public class DatabaseCleanupWorker : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<DatabaseCleanupWorker> _logger;
    private readonly AppSettings _appSettings;

    public DatabaseCleanupWorker(
        IServiceProvider serviceProvider,
        ILogger<DatabaseCleanupWorker> logger,
        AppSettings appSettings)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _appSettings = appSettings;
    }

    /// <summary>
    /// Runs cleanup every 6 hours
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Database cleanup worker started");

        // Initial delay to avoid running during startup
        await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken).ConfigureAwait(false);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CleanupOldRecordsAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromHours(6), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Database cleanup worker stopped");
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during database cleanup");
                await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task CleanupOldRecordsAsync(CancellationToken ct)
    {
        _logger.LogInformation("Starting database cleanup. Retention period: {Days} days", _appSettings.HistoryRetentionDays);

        // The cleanup service is scoped; resolve it per run instead of capturing it in this singleton.
        using var scope = _serviceProvider.CreateScope();
        var databaseCleanupService = scope.ServiceProvider.GetRequiredService<IDatabaseCleanupService>();

        var deletedCount = await databaseCleanupService.DeleteOldRecordsAsync(_appSettings.HistoryRetentionDays).ConfigureAwait(false);

        // Enforce the record cap after the age-based delete; the newest rows are the ones kept
        var trimmedCount = await databaseCleanupService.TrimToMaxRecordsAsync(_appSettings.MaxHistoryRecords).ConfigureAwait(false);
        if (trimmedCount > 0)
        {
            _logger.LogInformation("Trimmed {TrimmedCount} oldest records to honour MaxHistoryRecords ({Max})",
                trimmedCount, _appSettings.MaxHistoryRecords);
        }

        var remainingCount = await databaseCleanupService.GetTotalHistoryCountAsync().ConfigureAwait(false);

        _logger.LogInformation("Database cleanup completed. Deleted {DeletedCount} records. Current count: {Count}",
            deletedCount, remainingCount);
    }
}
