#nullable enable
namespace BinanceP2pMonitor.CLI;

/// <summary>
/// Runs a one-shot CLI command: parses the arguments, resolves the command inside its own DI scope,
/// and maps the outcome to a process exit code. Does not start hosted services.
/// </summary>
public sealed class CommandDispatcher
{
    private const int UsageErrorExitCode = 1;

    private readonly CommandFactory _commandFactory;
    private readonly CommandParser _parser;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ConsoleOutputWriter _output;
    private readonly ILoggerFactory _loggerFactory;

    public CommandDispatcher(
        CommandFactory commandFactory,
        CommandParser parser,
        IServiceScopeFactory scopeFactory,
        ConsoleOutputWriter output,
        ILoggerFactory loggerFactory)
    {
        _commandFactory = commandFactory;
        _parser = parser;
        _scopeFactory = scopeFactory;
        _output = output;
        _loggerFactory = loggerFactory;
    }

    /// <summary>
    /// Runs the command named by the first argument.
    /// </summary>
    /// <param name="args">Raw command-line arguments, with the command name first.</param>
    /// <param name="cancellationToken">Cancellation token passed to the command through <see cref="CommandContext.CancellationToken"/>.</param>
    /// <returns>
    /// The command's exit code. Returns 0 for <c>-h</c>/<c>--help</c> output; 1 for an unknown command, a validation
    /// failure, or an exception thrown by the command; 130 when the command throws <see cref="OperationCanceledException"/>.
    /// </returns>
    public async Task<int> DispatchAsync(string[] args, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);

        using var scope = _scopeFactory.CreateScope();
        var serviceProvider = scope.ServiceProvider;

        var context = _parser.Parse(args, serviceProvider);
        context.CancellationToken = cancellationToken;

        if (!_commandFactory.IsCommandRegistered(context.CommandName))
        {
            _output.WriteError($"Unknown command: {context.CommandName}");
            await ShowGeneralHelpAsync(serviceProvider, cancellationToken).ConfigureAwait(false);
            return UsageErrorExitCode;
        }

        var command = _commandFactory.CreateCommand(context.CommandName, serviceProvider);
        if (command is null)
        {
            _output.WriteError($"Command '{context.CommandName}' could not be created");
            return UsageErrorExitCode;
        }

        if (IsHelpRequested(context))
        {
            Console.WriteLine(command.GetHelp());
            return 0;
        }

        var validation = new ValidationMiddleware(
            _loggerFactory.CreateLogger<ValidationMiddleware>(),
            (ctx, cmd) => cmd!.ExecuteAsync(ctx, cancellationToken));
        var exceptionHandling = new ExceptionHandlingMiddleware(
            _loggerFactory.CreateLogger<ExceptionHandlingMiddleware>(),
            ctx => validation.InvokeAsync(ctx, command));

        return await exceptionHandling.InvokeAsync(context).ConfigureAwait(false);
    }

    private static bool IsHelpRequested(CommandContext context) =>
        context.HasFlag("h") || context.HasFlag("help") || context.HasOption("h") || context.HasOption("help");

    private async Task ShowGeneralHelpAsync(IServiceProvider serviceProvider, CancellationToken cancellationToken)
    {
        var help = _commandFactory.CreateCommand("help", serviceProvider);
        if (help is null)
        {
            return;
        }

        var helpContext = _parser.Parse(Array.Empty<string>(), serviceProvider);
        await help.ExecuteAsync(helpContext, cancellationToken).ConfigureAwait(false);
    }
}
