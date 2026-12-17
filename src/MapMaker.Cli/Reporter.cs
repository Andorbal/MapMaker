using MapMaker.Engine;

namespace MapMaker.Cli;

public interface IReporter
{
    void Info(string message);
    void Verbose(string message);
    void Warning(string message);
    void Error(string message);
    void Diagnostic(MapDiagnostic diagnostic);
}

/// <summary>Console output in the "file: severity id: message" shape build tools and editors recognize.</summary>
public sealed class ConsoleReporter(bool verbose, string? configLabel) : IReporter
{
    private readonly string _prefix = configLabel is null ? "" : configLabel + ": ";

    public void Info(string message) => Console.Out.WriteLine(message);

    public void Verbose(string message)
    {
        if (verbose) Console.Out.WriteLine("  " + message);
    }

    public void Warning(string message) => Write(ConsoleColor.Yellow, $"{_prefix}warning: {message}");

    public void Error(string message) => Write(ConsoleColor.Red, $"{_prefix}error: {message}", Console.Error);

    public void Diagnostic(MapDiagnostic diagnostic)
    {
        switch (diagnostic.Severity)
        {
            case Severity.Error:
                Write(ConsoleColor.Red, _prefix + diagnostic, Console.Error);
                break;
            case Severity.Warning:
                Write(ConsoleColor.Yellow, _prefix + diagnostic);
                break;
            default:
                if (verbose) Console.Out.WriteLine(_prefix + diagnostic);
                break;
        }
    }

    private static void Write(ConsoleColor color, string text, TextWriter? writer = null)
    {
        writer ??= Console.Out;
        var redirected = writer == Console.Error ? Console.IsErrorRedirected : Console.IsOutputRedirected;
        if (redirected)
        {
            writer.WriteLine(text);
            return;
        }
        var previous = Console.ForegroundColor;
        Console.ForegroundColor = color;
        writer.WriteLine(text);
        Console.ForegroundColor = previous;
    }
}
