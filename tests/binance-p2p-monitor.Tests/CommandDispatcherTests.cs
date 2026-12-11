#nullable enable

using BinanceP2pMonitor.CLI;
using BinanceP2pMonitor.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BinanceP2pMonitor.Tests;

/// <summary>
/// Contains unit tests for the <see cref="CommandDispatcher"/> class.
/// </summary>
public class CommandDispatcherTests
{
    private const string CommandName = "fake";

    private sealed record Harness(CommandDispatcher Dispatcher, FakeCommandBehavior Behavior, IServiceProvider Root);

    private static Harness CreateHarness(Action<FakeCommandBehavior>? configure = null)
    {
        var behavior = new FakeCommandBehavior();
        configure?.Invoke(behavior);

        var services = new ServiceCollection();
        services.AddSingleton(behavior);
        var root = services.BuildServiceProvider();

        var factory = new CommandFactory(root, NullLogger<CommandFactory>.Instance);
        factory.RegisterCommand(CommandName, typeof(FakeCommand));

        var dispatcher = new CommandDispatcher(
            factory,
            new CommandParser(NullLogger<CommandParser>.Instance),
            root.GetRequiredService<IServiceScopeFactory>(),
            new ConsoleOutputWriter(),
            NullLoggerFactory.Instance);

        return new Harness(dispatcher, behavior, root);
    }

    [Fact]
    public async Task DispatchAsync_UnknownCommand_ReturnsOneWithoutExecutingAnyCommand()
    {
        // Arrange
        var harness = CreateHarness();

        // Act
        var exitCode = await harness.Dispatcher.DispatchAsync(new[] { "does-not-exist" });

        // Assert
        exitCode.Should().Be(1);
        harness.Behavior.ExecuteCount.Should().Be(0);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public async Task DispatchAsync_HelpFlag_ReturnsZeroAndSkipsValidationAndExecution(string helpArgument)
    {
        // Arrange: validation would fail, so the help flag must short-circuit before it runs
        var harness = CreateHarness(behavior => behavior.ValidationErrors.Add("Required option is missing"));

        // Act
        var exitCode = await harness.Dispatcher.DispatchAsync(new[] { CommandName, helpArgument });

        // Assert
        exitCode.Should().Be(0);
        harness.Behavior.ExecuteCount.Should().Be(0);
    }

    [Fact]
    public async Task DispatchAsync_ValidationErrors_ReturnsOneWithoutExecuting()
    {
        // Arrange
        var harness = CreateHarness(behavior => behavior.ValidationErrors.Add("Interval must be a number >= 5"));

        // Act
        var exitCode = await harness.Dispatcher.DispatchAsync(new[] { CommandName, "--interval=1" });

        // Assert
        exitCode.Should().Be(1);
        harness.Behavior.ExecuteCount.Should().Be(0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(42)]
    public async Task DispatchAsync_CommandReturnsExitCode_PropagatesItUnchanged(int expectedExitCode)
    {
        // Arrange
        var harness = CreateHarness(behavior => behavior.ExitCode = expectedExitCode);

        // Act
        var exitCode = await harness.Dispatcher.DispatchAsync(new[] { CommandName });

        // Assert
        exitCode.Should().Be(expectedExitCode);
        harness.Behavior.ExecuteCount.Should().Be(1);
    }

    [Fact]
    public async Task DispatchAsync_ExecuteThrows_ReturnsOne()
    {
        // Arrange
        var harness = CreateHarness(behavior => behavior.Exception = new InvalidOperationException("boom"));

        // Act
        var exitCode = await harness.Dispatcher.DispatchAsync(new[] { CommandName });

        // Assert
        exitCode.Should().Be(1);
        harness.Behavior.ExecuteCount.Should().Be(1);
    }

    [Fact]
    public async Task DispatchAsync_ValidArguments_ParsesOptionsAndPositionalsIntoContext()
    {
        // Arrange
        var harness = CreateHarness();

        // Act
        await harness.Dispatcher.DispatchAsync(new[] { CommandName, "BTC", "--format=json" });

        // Assert
        var context = harness.Behavior.LastContext;
        context.Should().NotBeNull();
        context!.CommandName.Should().Be(CommandName);
        context.Arguments.Should().Equal("BTC");
        context.GetOption("format").Should().Be("json");
    }

    [Fact]
    public async Task DispatchAsync_Command_RunsInScopeAndReceivesCancellationToken()
    {
        // Arrange
        var harness = CreateHarness();
        using var cancellation = new CancellationTokenSource();

        // Act
        await harness.Dispatcher.DispatchAsync(new[] { CommandName }, cancellation.Token);

        // Assert
        var context = harness.Behavior.LastContext;
        context.Should().NotBeNull();
        context!.ServiceProvider.Should().NotBeSameAs(harness.Root);
        context.CancellationToken.Should().Be(cancellation.Token);
    }

    /// <summary>
    /// Shared state that the fake command reads (configuration) and writes (observations).
    /// </summary>
    public sealed class FakeCommandBehavior
    {
        public int ExitCode { get; set; }
        public Exception? Exception { get; set; }
        public List<string> ValidationErrors { get; } = new();
        public int ExecuteCount { get; set; }
        public CommandContext? LastContext { get; set; }
    }

    /// <summary>
    /// Fake command whose behaviour is supplied by the <see cref="FakeCommandBehavior"/> registered in DI.
    /// </summary>
    public sealed class FakeCommand : ICommand
    {
        private readonly FakeCommandBehavior _behavior;

        public FakeCommand(FakeCommandBehavior behavior)
        {
            _behavior = behavior;
        }

        public string Name => CommandName;
        public string Description => "Fake command for dispatcher tests";

        public string GetHelp() => "Usage: fake";

        public List<string> ValidateArguments(CommandContext context) => new(_behavior.ValidationErrors);

        public async Task<int> ExecuteAsync(CommandContext context, CancellationToken cancellationToken = default)
        {
            _behavior.ExecuteCount++;
            _behavior.LastContext = context;

            if (_behavior.Exception is not null)
            {
                throw _behavior.Exception;
            }

            await Task.CompletedTask;
            return _behavior.ExitCode;
        }
    }
}
