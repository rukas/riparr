using Microsoft.Extensions.Logging;

namespace Riparr.Agent;

/// <summary>
/// A plain text log at <c>%LOCALAPPDATA%\Riparr\Agent\agent.log</c>, rolled to <c>agent.old.log</c> at 5 MB, so
/// there's something to look at when a rip goes wrong on a PC with no console.
/// </summary>
public sealed class FileLogger(string path, LogLevel minimum = LogLevel.Information) : ILogger
{
    private const long MaxBytes = 5 * 1024 * 1024;
    private static readonly object Gate = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= minimum;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {logLevel,-11} {formatter(state, exception)}";
        if (exception is not null) line += Environment.NewLine + exception;
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                    File.Move(path, Path.ChangeExtension(path, ".old.log"), overwrite: true);
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch (IOException)
            {
                // Logging must never take the agent down.
            }
        }
    }
}
