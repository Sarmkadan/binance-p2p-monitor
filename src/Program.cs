#nullable enable
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using BinanceP2pMonitor.Backtesting;
using BinanceP2pMonitor.Configuration;
using BinanceP2pMonitor.Extensions;
using BinanceP2pMonitor.Integration;
using BinanceP2pMonitor.Infrastructure;
using BinanceP2pMonitor.Services;
using BinanceP2pMonitor.Repositories;
using BinanceP2pMonitor.Data;

namespace BinanceP2pMonitor;

/// <summary>
/// Configures and runs the Binance P2P monitoring application
/// </summary>
sealed class Program
{
    private static readonly (string Name, Type CommandType)[] Commands =
    [
        ("monitor", typeof(MonitorCommand)),
        ("status", typeof(StatusCommand)),
        ("help", typeof(HelpCommand)),
        ("alert", typeof(AlertCommand)),
        ("summary", typeof(SummaryCommand)),
        ("history", typeof(HistoryCommand)),
        ("export", typeof(ExportCommand)),
        ("version", typeof(VersionCommand)),
        ("backtest", typeof(BacktestCommand)),
        ("spread", typeof(SpreadCommand)),
        ("compare", typeof(CompareCommand)),
        ("doctor", typeof(DoctorCommand)),
        ("prune", typeof(PruneCommand))
    ];

    /// <summary>
    /// Serves as the application entry point
    /// </summary>
    /// <param name="args">Command-line arguments used to configure the application.</param>
    /// <returns>A task that represents the lifetime of the application.</returns>
    static async Task Main(string[] args)
    {
        var host = Host.CreateDefaultBuilder(args)
            .ConfigureAppConfiguration((context, config) =>
            {
                config.SetBasePath(Directory.GetCurrentDirectory())
                    .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
                    .AddJsonFile($"appsettings.{context.HostingEnvironment.EnvironmentName}.json", optional: true)
                    .AddEnvironmentVariables();
            })
            .ConfigureServices(ConfigureServices)
            .Build();

        try
        {
            InitializeDatabase(host.Services);

            // Register commands after host is built
            var commandFactory = host.Services.GetRequiredService<CommandFactory>();
            RegisterCommands(commandFactory);

            await host.RunAsync();
        }
        catch (Exception ex)
        {
            try
            {
                var logger = host.Services.GetRequiredService<ILogger<Program>>();
                logger.LogError(ex, "Application terminated with error");
            }
            catch
            {
                // Preserve the original application exception if logging fails.
            }

            throw;
        }
        finally
        {
            host.Dispose();
        }
    }

    private static void RegisterCommands(CommandFactory factory)
    {
        foreach (var (name, commandType) in Commands)
        {
            factory.RegisterCommand(name, commandType);
        }
    }

    private static void InitializeDatabase(IServiceProvider services)
    {
        var dbContext = services.GetRequiredService<DatabaseContext>();
        dbContext.Initialize();
    }

    private static void ConfigureServices(HostBuilderContext context, IServiceCollection services)
    {
        // Register configuration
        var appSettings = context.Configuration.GetSection("AppSettings").Get<AppSettings>()
            ?? throw new InvalidOperationException("AppSettings section not found in configuration");
        services.AddSingleton(appSettings);

        // Register resilience options
        var resilienceOptions = context.Configuration.GetSection("Resilience").Get<ResilienceOptions>()
            ?? new ResilienceOptions();
        resilienceOptions.Validate();
        services.AddSingleton(resilienceOptions);

        // Register database
        services.AddSingleton<DatabaseContext>();
        services.AddScoped<IDbConnection>(_ => new SqliteConnection(appSettings.DatabaseConnectionString));

        // Register repositories
        services.AddScoped<IPriceRepository, PriceRepository>();
        services.AddScoped<ITradeOfferRepository, TradeOfferRepository>();
        services.AddScoped<IAlertRepository, AlertRepository>();
        services.AddScoped<IHistoryRepository, HistoryRepository>();

        // Register services
        services.AddScoped<IDatabaseCleanupService, DatabaseCleanupService>();

        // Register core services
        services.AddScoped<PriceMonitoringService>();
        services.AddScoped<IAlertService, AlertService>();
        services.AddScoped<ISpreadAnalysisService, SpreadAnalysisService>();
        services.AddScoped<IPriceHistoryService, PriceHistoryService>();
        services.AddScoped<IWebSocketService, WebSocketService>();
        services.AddScoped<IHistoricalSpreadAnalysisService, HistoricalSpreadAnalysisService>();

        // Register caching
        services.AddSingleton<ICache, MemoryCache>();

        // Register decorated price monitoring service with caching and resilience
        services.AddScoped<IPriceMonitoringService>(sp =>
            new CachedPriceMonitoringService(
                sp.GetRequiredService<PriceMonitoringService>(),
                sp.GetRequiredService<ICache>(),
                sp.GetRequiredService<ILogger<CachedPriceMonitoringService>>(),
                sp.GetRequiredService<ResilienceOptions>()));

        // Register event bus
        services.AddSingleton<IEventBus, EventBus>();

        // Register CLI infrastructure
        services.AddSingleton<CommandParser>();
        services.AddSingleton<CommandFactory>();
        services.AddSingleton<ConsoleOutputWriter>();

        // Register HTTP client and integration services
        services.AddHttpClient();
        services.AddSingleton<BinanceP2pMonitor.Integration.HttpClientFactory>();
        services.AddSingleton<ITelegramNotificationClient, TelegramNotificationClient>();
        services.AddSingleton<IWebhookNotificationClient, WebhookNotificationClient>();

        // Register rate limiter
        services.AddSingleton(new RateLimiter(100, TimeSpan.FromMinutes(1)));

        // Register output formatters
        services.AddSingleton<IOutputFormatter, JsonOutputFormatter>();
        services.AddSingleton<IOutputFormatter, TableOutputFormatter>();
        services.AddSingleton<IOutputFormatter, CsvOutputFormatter>();
        services.AddSingleton<IOutputFormatter, MarkdownOutputFormatter>();

        // Register infrastructure utilities
        services.AddSingleton<ConfigurationValidator>();
        services.AddSingleton<DataExporter>();
        services.AddSingleton<PerformanceMetrics>();

        // Register backtesting
        services.AddBacktesting();

        // Register hosted services
        services.AddHostedService<MonitoringHostedService>();
        services.AddHostedService<StatisticsCollectorWorker>();
        services.AddHostedService<DatabaseCleanupWorker>();
        services.AddHostedService<DailySummaryService>();

        // Register logging
        services.AddLogging(builder =>
        {
            builder.AddConsole();
            builder.SetMinimumLevel(LogLevel.Information);
        });
    }
}
