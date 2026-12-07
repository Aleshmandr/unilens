using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Unilens.Daemon;

/// <summary>
/// Writes log lines to the daemon log file. The file is rotated at start when it is larger than 10 MB, unless another
/// program holds it so that it cannot be moved; then it grows until a later start.
/// </summary>
internal sealed class FileLoggerProvider : ILoggerProvider
{
    private const long RotateSize = 10 * 1024 * 1024;

    private readonly StreamWriter _writer;
    private readonly Lock _lock = new();

    public FileLoggerProvider(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string? rotationProblem = null;
        try
        {
            FileInfo info = new(path);
            if (info.Exists && info.Length > RotateSize)
            {
                File.Move(path, path + ".1", overwrite: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // On Windows a program that holds the log without sharing delete (an editor, a viewer) blocks the move. A
            // daemon that failed to start for it would not even say why.
            rotationProblem = exception.Message;
        }

        FileStream stream = new(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        if (rotationProblem is not null)
        {
            Write(LogLevel.Warning, nameof(FileLoggerProvider), $"Cannot rotate the log {path}, so it grows on: {rotationProblem}", exception: null);
        }
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, ShortCategory(categoryName));

    public void Dispose()
    {
        lock (_lock)
        {
            _writer.Dispose();
        }
    }

    private void Write(LogLevel level, string category, string message, Exception? exception)
    {
        StringBuilder line = new();
        line.Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
            .Append(' ').Append(LevelText(level))
            .Append(' ').Append(category)
            .Append(": ").Append(message);
        if (exception is not null)
        {
            line.Append(Environment.NewLine).Append(exception);
        }

        lock (_lock)
        {
            try
            {
                _writer.WriteLine(line.ToString());
            }
            catch (ObjectDisposedException)
            {
                // Logging after shutdown is dropped.
            }
        }
    }

    private static string ShortCategory(string category)
    {
        int dot = category.LastIndexOf('.');
        return dot >= 0 && category.StartsWith("Unilens", StringComparison.Ordinal) ? category[(dot + 1)..] : category;
    }

    private static string LevelText(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRACE",
        LogLevel.Debug => "DEBUG",
        LogLevel.Information => "INFO ",
        LogLevel.Warning => "WARN ",
        LogLevel.Error => "ERROR",
        LogLevel.Critical => "CRIT ",
        _ => "     ",
    };

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                provider.Write(logLevel, category, formatter(state, exception), exception);
            }
        }
    }
}
