using BinanceP2pMonitor.CLI;
using BinanceP2pMonitor.Commands;
using BinanceP2pMonitor.Infrastructure;
using BinanceP2pMonitor.Services;
using Microsoft.Extensions.Logging;
using Moq;

namespace BinanceP2pMonitor.Tests;

/// <summary>
/// Tests for the PruneCommand class, using a mocked cleanup service and a mocked console input.
/// </summary>
public sealed class PruneCommandTests
{
    private readonly Mock<IDatabaseCleanupService> _cleanupServiceMock = new();
    private readonly Mock<ConsoleOutputWriter> _outputMock = new();
    private readonly Mock<ILogger<PruneCommand>> _loggerMock = new();
    private readonly Mock<ILogger<CommandParser>> _parserLoggerMock = new();
    private readonly Mock<IConsoleInput> _consoleInputMock = new();
    private readonly Mock<IServiceProvider> _serviceProviderMock = new();
    private readonly CommandParser _commandParser;
    private readonly PruneCommand _command;

    /// <summary>
    /// Initializes a new instance of the <see cref="PruneCommandTests"/> class with an interactive console by default.
    /// </summary>
    public PruneCommandTests()
    {
        _consoleInputMock.SetupGet(c => c.IsInputRedirected).Returns(false);
        _cleanupServiceMock.Setup(s => s.GetTotalHistoryCountAsync()).ReturnsAsync(100L);
        _cleanupServiceMock.Setup(s => s.DeleteOldRecordsAsync(It.IsAny<int>())).ReturnsAsync(25);

        _command = new PruneCommand(
            _cleanupServiceMock.Object,
            _outputMock.Object,
            _loggerMock.Object,
            _consoleInputMock.Object);

        _commandParser = new CommandParser(_parserLoggerMock.Object);
    }

    /// <summary>
    /// Verifies that ValidateArguments reports a missing --days.
    /// </summary>
    [Fact]
    public void ValidateArguments_MissingDays_ReturnsError()
    {
        var context = _commandParser.Parse(new[] { "prune" }, _serviceProviderMock.Object);

        var errors = _command.ValidateArguments(context);

        Assert.Contains("--days parameter is required", errors);
    }

    /// <summary>
    /// Verifies that ValidateArguments rejects values that are not positive integers.
    /// </summary>
    /// <param name="value">The invalid --days value.</param>
    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("abc")]
    public void ValidateArguments_InvalidDays_ReturnsError(string value)
    {
        var context = _commandParser.Parse(new[] { "prune", $"--days={value}" }, _serviceProviderMock.Object);

        var errors = _command.ValidateArguments(context);

        Assert.Contains("Days must be a positive integer", errors);
    }

    /// <summary>
    /// Verifies that execution with a missing --days fails without touching the database.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_MissingDays_ReturnsOneWithoutDeleting()
    {
        var context = _commandParser.Parse(new[] { "prune", "--yes" }, _serviceProviderMock.Object);

        var exitCode = await _command.ExecuteAsync(context);

        Assert.Equal(1, exitCode);
        _cleanupServiceMock.Verify(s => s.DeleteOldRecordsAsync(It.IsAny<int>()), Times.Never);
    }

    /// <summary>
    /// Verifies that answering "no" cancels the prune with exit code 0 and deletes nothing.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_AnswerNo_CancelsWithoutDeleting()
    {
        _consoleInputMock.Setup(c => c.ReadLine()).Returns("no");
        var context = _commandParser.Parse(new[] { "prune", "--days=30" }, _serviceProviderMock.Object);

        var exitCode = await _command.ExecuteAsync(context);

        Assert.Equal(0, exitCode);
        _cleanupServiceMock.Verify(s => s.DeleteOldRecordsAsync(It.IsAny<int>()), Times.Never);
    }

    /// <summary>
    /// Verifies that answering "yes" deletes records older than the requested number of days exactly once.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_AnswerYes_DeletesOnce()
    {
        _consoleInputMock.Setup(c => c.ReadLine()).Returns("yes");
        var context = _commandParser.Parse(new[] { "prune", "--days=30" }, _serviceProviderMock.Object);

        var exitCode = await _command.ExecuteAsync(context);

        Assert.Equal(0, exitCode);
        _cleanupServiceMock.Verify(s => s.DeleteOldRecordsAsync(30), Times.Once);
    }

    /// <summary>
    /// Verifies that --yes and -y skip the confirmation prompt entirely and still delete.
    /// </summary>
    /// <param name="flag">The long or short form of the confirmation flag.</param>
    [Theory]
    [InlineData("--yes")]
    [InlineData("-y")]
    public async Task ExecuteAsync_YesFlag_SkipsPromptAndDeletes(string flag)
    {
        var context = _commandParser.Parse(new[] { "prune", "--days=30", flag }, _serviceProviderMock.Object);

        var exitCode = await _command.ExecuteAsync(context);

        Assert.Equal(0, exitCode);
        _consoleInputMock.Verify(c => c.ReadLine(), Times.Never);
        _cleanupServiceMock.Verify(s => s.DeleteOldRecordsAsync(30), Times.Once);
    }

    /// <summary>
    /// Verifies that --dry-run reports the counts and cutoff without deleting or prompting.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_DryRun_DoesNotDeleteOrPrompt()
    {
        var context = _commandParser.Parse(new[] { "prune", "--days=30", "--dry-run" }, _serviceProviderMock.Object);

        var exitCode = await _command.ExecuteAsync(context);

        Assert.Equal(0, exitCode);
        _cleanupServiceMock.Verify(s => s.DeleteOldRecordsAsync(It.IsAny<int>()), Times.Never);
        _consoleInputMock.Verify(c => c.ReadLine(), Times.Never);
    }

    /// <summary>
    /// Verifies that without --yes in a redirected (non-interactive) stdin the command fails with exit code 1 and deletes nothing.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_NonInteractiveWithoutYes_ReturnsOneWithoutPromptOrDelete()
    {
        _consoleInputMock.SetupGet(c => c.IsInputRedirected).Returns(true);
        var context = _commandParser.Parse(new[] { "prune", "--days=30" }, _serviceProviderMock.Object);

        var exitCode = await _command.ExecuteAsync(context);

        Assert.Equal(1, exitCode);
        _consoleInputMock.Verify(c => c.ReadLine(), Times.Never);
        _cleanupServiceMock.Verify(s => s.DeleteOldRecordsAsync(It.IsAny<int>()), Times.Never);
    }

    /// <summary>
    /// Verifies that a failure from the cleanup service is reported with exit code 1.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_ServiceThrows_ReturnsOne()
    {
        _cleanupServiceMock.Setup(s => s.DeleteOldRecordsAsync(It.IsAny<int>()))
            .ThrowsAsync(new InvalidOperationException("database is locked"));
        var context = _commandParser.Parse(new[] { "prune", "--days=30", "--yes" }, _serviceProviderMock.Object);

        var exitCode = await _command.ExecuteAsync(context);

        Assert.Equal(1, exitCode);
    }
}
