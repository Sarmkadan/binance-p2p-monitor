#nullable enable
namespace BinanceP2pMonitor.Infrastructure;

/// <summary>
/// Abstraction over standard input so interactive confirmation prompts can be tested without a real console
/// </summary>
public interface IConsoleInput
{
    /// <summary>
    /// Gets a value indicating whether standard input is redirected, i.e. it is not an interactive terminal
    /// </summary>
    bool IsInputRedirected { get; }

    /// <summary>
    /// Reads the next line of standard input
    /// </summary>
    /// <returns>The next line, or <see langword="null"/> when the end of input has been reached</returns>
    string? ReadLine();
}
