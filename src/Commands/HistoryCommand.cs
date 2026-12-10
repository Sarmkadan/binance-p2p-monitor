#nullable enable

using BinanceP2pMonitor.Exceptions;
using BinanceP2pMonitor.Utilities;

namespace BinanceP2pMonitor.Commands;

/// <summary>
/// Command to query historical price data
/// </summary>
public sealed class HistoryCommand : ICommand
{
    private readonly IPriceHistoryService _historyService;
    private readonly ConsoleOutputWriter _output;
    private readonly IEnumerable<IOutputFormatter> _formatters;
    private readonly ILogger<HistoryCommand> _logger;

    public string Name => "history";
    public string Description => "View historical price data and analytics";

    public HistoryCommand(
        IPriceHistoryService historyService,
        ConsoleOutputWriter output,
        IEnumerable<IOutputFormatter> formatters,
        ILogger<HistoryCommand> logger)
    {
        _historyService = historyService ?? throw new ArgumentNullException(nameof(historyService));
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _formatters = formatters ?? throw new ArgumentNullException(nameof(formatters));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string GetHelp()
    {
        return @"
Usage: binance-p2p-monitor history [options]

View historical price data and statistics.

Options:
  --asset=ASSET      Asset name (BTC, ETH, etc.)
  --fiat=FIAT        Fiat currency (USDT, CNY, etc.)
  --from=DATE        Start date (ISO 8601 or relative: 24h, 7d, 30m, 1y)
  --to=DATE          End date (ISO 8601 or relative: 24h, 7d, 30m, 1y)
  --days=DAYS        Number of days to look back (default: 7)
  --format=FORMAT    Output format: table, json, csv, markdown (default: table)
  --stats            Show statistical analysis
  -h, --help         Show this help message

Examples:
  binance-p2p-monitor history --asset=BTC --fiat=USDT
  binance-p2p-monitor history --asset=BTC --fiat=USDT --from=24h --to=now
  binance-p2p-monitor history --asset=BTC --fiat=USDT --from=2024-01-01 --to=2024-01-31
  binance-p2p-monitor history --days=30 --format=csv
  binance-p2p-monitor history --asset=BTC --stats
";
    }

    public List<string> ValidateArguments(CommandContext context)
    {
        var errors = new List<string>();

        if (context.HasOption("days"))
        {
            if (!int.TryParse(context.GetOption("days"), out var days) || days <= 0)
                errors.Add("Days must be a positive number");
        }

        var validFormats = new[] { "table", "json", "csv", "markdown" };
        if (context.HasOption("format"))
        {
            var format = context.GetOption("format", "table");
            if (!validFormats.Contains(format))
                errors.Add($"Format must be one of: {string.Join(", ", validFormats)}");
        }

        // Validate --from and --to if provided
        if (context.HasOption("from") && context.HasOption("to"))
        {
            try
            {
                var from = ParseDateTime(context.GetOption("from")!);
                var to = ParseDateTime(context.GetOption("to")!);
                if (from >= to)
                    errors.Add("--from must be earlier than --to");
            }
            catch (Exception ex)
            {
                errors.Add($"Invalid date format: {ex.Message}");
            }
        }
        else if (context.HasOption("from") || context.HasOption("to"))
        {
            errors.Add("Both --from and --to must be provided together");
        }

        return errors;
    }

    public async Task<int> ExecuteAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var asset = context.GetOption("asset", string.Empty);
            var fiat = context.GetOption("fiat", string.Empty);
            var daysString = context.GetOption("days", "7");
            var format = context.GetOption("format", "table");
            var showStats = context.HasFlag("stats");
            var fromString = context.GetOption("from");
            var toString = context.GetOption("to");

            if (!int.TryParse(daysString, out int days) || days <= 0)
            {
                _output.WriteError("Invalid value for --days. Must be a positive integer.");
                return 1;
            }

            var formatter = _formatters.FirstOrDefault(f => f.FormatType.Equals(format, StringComparison.OrdinalIgnoreCase));
            if (formatter is null)
            {
                _output.WriteError($"Unsupported format: {format}. Available formats: {string.Join(", ", _formatters.Select(f => f.FormatType))}");
                return 1;
            }

            _output.WriteHeader($"Price History");

            // Determine time range
            DateTime? from = null;
            DateTime? to = null;
            int hours = days * 24;

            if (!string.IsNullOrEmpty(fromString) && !string.IsNullOrEmpty(toString))
            {
                try
                {
                    from = ParseDateTime(fromString);
                    to = ParseDateTime(toString);
                }
                catch (Exception ex)
                {
                    _output.WriteError($"Invalid date format: {ex.Message}");
                    return 1;
                }
            }

            // If asset/fiat not provided but we have date range, we can still query all
            // But for stats and detailed analysis, we need asset/fiat
            if (showStats && (string.IsNullOrEmpty(asset) || string.IsNullOrEmpty(fiat)))
            {
                _output.WriteError("--asset and --fiat are required when using --stats");
                return 1;
            }

            if (showStats)
            {
                _output.WriteSection($"Statistical Analysis ({asset}/{fiat})");
                var analysis = await _historyService.GetDetailedAnalysisAsync(asset, fiat, hours).ConfigureAwait(false);
                _output.WriteRaw(formatter.Format(analysis));
            }
            else if (from.HasValue && to.HasValue)
            {
                // Use date range query
                if (string.IsNullOrEmpty(asset) || string.IsNullOrEmpty(fiat))
                {
                    _output.WriteError("--asset and --fiat are required for date range queries");
                    return 1;
                }

                _output.WriteInfo($"Fetching history for {asset}/{fiat} from {from:yyyy-MM-dd HH:mm:ss} to {to:yyyy-MM-dd HH:mm:ss}...");
                var historyRecords = await _historyService.GetHistoryByDateRangeAsync(asset, fiat, from.Value, to.Value).ConfigureAwait(false);

                if (!historyRecords.Any())
                {
                    _output.WriteInfo("No historical data found for the specified range");
                    return 0;
                }

                _output.WriteSection($"Price Data ({asset}/{fiat}) - {from:yyyy-MM-dd} to {to:yyyy-MM-dd}");

                if (format.Equals("csv", StringComparison.OrdinalIgnoreCase))
                {
                    _output.WriteCsv(historyRecords.Cast<object>());
                }
                else
                {
                    _output.WriteRaw(formatter.Format(historyRecords.Cast<object>()));
                }
            }
            else
            {
                // Use hours-based query (existing behavior)
                if (string.IsNullOrEmpty(asset) || string.IsNullOrEmpty(fiat))
                {
                    _output.WriteError("--asset and --fiat are required");
                    return 1;
                }

                _output.WriteInfo($"Fetching {days} days of history for {asset}/{fiat}...");
                var historyRecords = await _historyService.GetHistoryAsync(asset, fiat, hours).ConfigureAwait(false);

                if (!historyRecords.Any())
                {
                    _output.WriteInfo("No historical data found");
                    return 0;
                }

                _output.WriteSection($"Price Data ({asset}/{fiat}) - Last {days} Days");

                if (format.Equals("csv", StringComparison.OrdinalIgnoreCase))
                {
                    _output.WriteCsv(historyRecords.Cast<object>());
                }
                else
                {
                    _output.WriteRaw(formatter.Format(historyRecords.Cast<object>()));
                }
            }

            return 0;
        }
        catch (ArgumentValidationException ex)
        {
            _logger.LogError(ex, "History command validation failed");
            _output.WriteError($"Validation error: {ex.Message}");
            foreach (var error in ex.ValidationErrors)
            {
                _output.WriteError($"  {error.Key}: {error.Value}");
            }
            return 1;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "History command failed");
            _output.WriteError($"Error: {ex.Message}");
            return 1;
        }
    }

    private static DateTime ParseDateTime(string input)
    {
        // Try ISO 8601 first
        if (DateTime.TryParse(input, null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed))
        {
            return parsed.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(parsed, DateTimeKind.Utc) : parsed.ToUniversalTime();
        }

        // Try relative time string
        return input.ParseRelativeTimeString();
    }
}