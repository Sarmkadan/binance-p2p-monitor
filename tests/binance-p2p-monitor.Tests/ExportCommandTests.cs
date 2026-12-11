using System.IO.Compression;
using System.Text;
using BinanceP2pMonitor.CLI;
using BinanceP2pMonitor.Commands;
using BinanceP2pMonitor.Formatters;
using BinanceP2pMonitor.Infrastructure;
using BinanceP2pMonitor.Models;
using BinanceP2pMonitor.Repositories;
using Microsoft.Extensions.Logging;
using Moq;

namespace BinanceP2pMonitor.Tests;

/// <summary>
/// Tests for the ExportCommand class, using mocked repositories, real formatters and a temporary directory.
/// </summary>
public sealed class ExportCommandTests : IDisposable
{
    private readonly Mock<IPriceRepository> _priceRepositoryMock = new();
    private readonly Mock<IHistoryRepository> _historyRepositoryMock = new();
    private readonly Mock<ConsoleOutputWriter> _outputMock = new();
    private readonly Mock<ILogger<ExportCommand>> _loggerMock = new();
    private readonly Mock<ILogger<CommandParser>> _parserLoggerMock = new();
    private readonly Mock<IServiceProvider> _serviceProviderMock = new();
    private readonly CommandParser _commandParser;
    private readonly ExportCommand _command;
    private readonly string _tempDirectory = Path.Combine(Path.GetTempPath(), "export-command-tests-" + Guid.NewGuid().ToString("N"));

    /// <summary>
    /// Initializes a new instance of the <see cref="ExportCommandTests"/> class.
    /// </summary>
    public ExportCommandTests()
    {
        Directory.CreateDirectory(_tempDirectory);

        var formatters = new List<IOutputFormatter>
        {
            new CsvOutputFormatter(),
            new JsonOutputFormatter(),
            new MarkdownOutputFormatter()
        };

        _command = new ExportCommand(
            _priceRepositoryMock.Object,
            _historyRepositoryMock.Object,
            _outputMock.Object,
            formatters,
            _loggerMock.Object);

        _commandParser = new CommandParser(_parserLoggerMock.Object);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
            Directory.Delete(_tempDirectory, recursive: true);
    }

    /// <summary>
    /// Verifies that ValidateArguments reports a missing --output.
    /// </summary>
    [Fact]
    public void ValidateArguments_MissingOutput_ReturnsError()
    {
        var context = _commandParser.Parse(new[] { "export" }, _serviceProviderMock.Object);

        var errors = _command.ValidateArguments(context);

        Assert.Contains("--output is required", errors);
    }

    /// <summary>
    /// Verifies that ValidateArguments reports an unsupported --format.
    /// </summary>
    [Fact]
    public void ValidateArguments_UnsupportedFormat_ReturnsError()
    {
        var context = _commandParser.Parse(new[] { "export", "--output=out.xml", "--format=xml" }, _serviceProviderMock.Object);

        var errors = _command.ValidateArguments(context);

        Assert.Contains("Format must be csv, json, or markdown", errors);
    }

    /// <summary>
    /// Verifies that ValidateArguments accepts a supported format regardless of case.
    /// </summary>
    [Fact]
    public void ValidateArguments_FormatInUpperCase_IsAccepted()
    {
        var context = _commandParser.Parse(new[] { "export", "--output=out.json", "--format=JSON" }, _serviceProviderMock.Object);

        var errors = _command.ValidateArguments(context);

        Assert.Empty(errors);
    }

    /// <summary>
    /// Verifies that ValidateArguments rejects zero, negative and non-numeric --days values.
    /// </summary>
    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("abc")]
    public void ValidateArguments_NonPositiveDays_ReturnsError(string days)
    {
        var context = _commandParser.Parse(new[] { "export", "--output=out.csv", $"--days={days}" }, _serviceProviderMock.Object);

        var errors = _command.ValidateArguments(context);

        Assert.Contains("--days must be a positive integer", errors);
    }

    /// <summary>
    /// Verifies that ValidateArguments reports --asset given without --fiat.
    /// </summary>
    [Fact]
    public void ValidateArguments_AssetWithoutFiat_ReturnsError()
    {
        var context = _commandParser.Parse(new[] { "export", "--output=out.csv", "--asset=BTC" }, _serviceProviderMock.Object);

        var errors = _command.ValidateArguments(context);

        Assert.Single(errors);
        Assert.Contains("--asset and --fiat must be provided together", errors[0]);
    }

    /// <summary>
    /// Verifies that ValidateArguments reports --fiat given without --asset.
    /// </summary>
    [Fact]
    public void ValidateArguments_FiatWithoutAsset_ReturnsError()
    {
        var context = _commandParser.Parse(new[] { "export", "--output=out.csv", "--fiat=USD" }, _serviceProviderMock.Object);

        var errors = _command.ValidateArguments(context);

        Assert.Single(errors);
        Assert.Contains("--asset and --fiat must be provided together", errors[0]);
    }

    /// <summary>
    /// Verifies that ExecuteAsync returns zero and creates no file when there is no history.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_NoHistory_ReturnsZeroAndCreatesNoFile()
    {
        var outputPath = Path.Combine(_tempDirectory, "empty.csv");
        _historyRepositoryMock.Setup(r => r.GetRecentHistoryAsync(It.IsAny<int>()))
            .ReturnsAsync(new List<PriceHistory>());

        var context = _commandParser.Parse(new[] { "export", $"--output={outputPath}" }, _serviceProviderMock.Object);
        var result = await _command.ExecuteAsync(context);

        Assert.Equal(0, result);
        Assert.False(File.Exists(outputPath));
        _outputMock.Verify(o => o.WriteInfo("No historical data found for the specified criteria."), Times.Once);
    }

    /// <summary>
    /// Verifies that --asset and --fiat select the date-range history query.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WithAssetAndFiat_QueriesDateRange()
    {
        var outputPath = Path.Combine(_tempDirectory, "btc.csv");
        var history = CreateHistory(DateTime.UtcNow.AddHours(-1));
        _historyRepositoryMock.Setup(r => r.GetHistoryByDateRangeAsync("BTC", "USD", It.IsAny<DateTime>(), It.IsAny<DateTime>()))
            .ReturnsAsync(history);

        var context = _commandParser.Parse(
            new[] { "export", $"--output={outputPath}", "--asset=BTC", "--fiat=USD", "--days=5" },
            _serviceProviderMock.Object);
        var result = await _command.ExecuteAsync(context);

        Assert.Equal(0, result);
        _historyRepositoryMock.Verify(r => r.GetHistoryByDateRangeAsync("BTC", "USD", It.IsAny<DateTime>(), It.IsAny<DateTime>()), Times.Once);
        _historyRepositoryMock.Verify(r => r.GetRecentHistoryAsync(It.IsAny<int>()), Times.Never);
        Assert.Equal(new CsvOutputFormatter().Format(history.Cast<object>()), File.ReadAllText(outputPath));
    }

    /// <summary>
    /// Verifies that without --asset and --fiat the recent history query is used with days converted to minutes,
    /// and records older than the requested window are excluded.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_WithoutAssetAndFiat_QueriesRecentHistoryAndFiltersByDays()
    {
        var outputPath = Path.Combine(_tempDirectory, "all.csv");
        var recent = CreateHistory(DateTime.UtcNow.AddHours(-1));
        var stale = CreateHistory(DateTime.UtcNow.AddDays(-10));
        _historyRepositoryMock.Setup(r => r.GetRecentHistoryAsync(3 * 24 * 60))
            .ReturnsAsync(recent.Concat(stale).ToList());

        var context = _commandParser.Parse(new[] { "export", $"--output={outputPath}", "--days=3" }, _serviceProviderMock.Object);
        var result = await _command.ExecuteAsync(context);

        Assert.Equal(0, result);
        _historyRepositoryMock.Verify(r => r.GetRecentHistoryAsync(4320), Times.Once);
        _historyRepositoryMock.Verify(r => r.GetHistoryByDateRangeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()), Times.Never);
        Assert.Equal(new CsvOutputFormatter().Format(recent.Cast<object>()), File.ReadAllText(outputPath));
    }

    /// <summary>
    /// Verifies that a missing output directory is created before the file is written.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_MissingOutputDirectory_CreatesIt()
    {
        var outputPath = Path.Combine(_tempDirectory, "nested", "deeper", "prices.csv");
        _historyRepositoryMock.Setup(r => r.GetRecentHistoryAsync(It.IsAny<int>()))
            .ReturnsAsync(CreateHistory(DateTime.UtcNow.AddHours(-1)));

        var context = _commandParser.Parse(new[] { "export", $"--output={outputPath}" }, _serviceProviderMock.Object);
        var result = await _command.ExecuteAsync(context);

        Assert.Equal(0, result);
        Assert.True(Directory.Exists(Path.Combine(_tempDirectory, "nested", "deeper")));
        Assert.True(File.Exists(outputPath));
    }

    /// <summary>
    /// Verifies that --compress appends .gz when missing and the file decompresses to exactly the formatter output.
    /// </summary>
    [Theory]
    [InlineData("prices.csv", "prices.csv.gz")]
    [InlineData("prices.csv.gz", "prices.csv.gz")]
    public async Task ExecuteAsync_Compress_WritesGzipWithExpectedName(string requestedName, string expectedName)
    {
        var requestedPath = Path.Combine(_tempDirectory, requestedName);
        var expectedPath = Path.Combine(_tempDirectory, expectedName);
        var history = CreateHistory(DateTime.UtcNow.AddHours(-1));
        _historyRepositoryMock.Setup(r => r.GetRecentHistoryAsync(It.IsAny<int>())).ReturnsAsync(history);

        var context = _commandParser.Parse(
            new[] { "export", $"--output={requestedPath}", "--compress" },
            _serviceProviderMock.Object);
        var result = await _command.ExecuteAsync(context);

        Assert.Equal(0, result);
        Assert.True(File.Exists(expectedPath));
        Assert.False(File.Exists(Path.Combine(_tempDirectory, "prices.csv.gz.gz")));
        Assert.Equal(new CsvOutputFormatter().Format(history.Cast<object>()), ReadGzip(expectedPath));
    }

    /// <summary>
    /// Verifies that a repository exception is reported and yields exit code 1.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_RepositoryThrows_ReturnsOne()
    {
        var outputPath = Path.Combine(_tempDirectory, "failed.csv");
        _historyRepositoryMock.Setup(r => r.GetRecentHistoryAsync(It.IsAny<int>()))
            .ThrowsAsync(new InvalidOperationException("database unavailable"));

        var context = _commandParser.Parse(new[] { "export", $"--output={outputPath}" }, _serviceProviderMock.Object);
        var result = await _command.ExecuteAsync(context);

        Assert.Equal(1, result);
        Assert.False(File.Exists(outputPath));
        _outputMock.Verify(o => o.WriteError("Error: database unavailable"), Times.Once);
    }

    private static List<PriceHistory> CreateHistory(DateTime recordedAt)
    {
        return new List<PriceHistory>
        {
            new()
            {
                Asset = "BTC",
                Fiat = "USD",
                BuyPrice = 100m,
                SellPrice = 101m,
                SpreadPercentage = 1m,
                RecordedAt = recordedAt,
                CreatedAt = recordedAt
            }
        };
    }

    private static string ReadGzip(string path)
    {
        using var fileStream = File.OpenRead(path);
        using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
        using var reader = new StreamReader(gzipStream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
