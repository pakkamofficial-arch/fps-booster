using System.Collections.Concurrent;
using APZZ.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace APZZ.Infrastructure.Logging;

public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _logsDirectory;
    private readonly LogLevel _minimumLevel;
    private readonly object _writeLock = new();
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new(StringComparer.OrdinalIgnoreCase);

    public FileLoggerProvider(IAppPathProvider pathProvider, LogLevel minimumLevel = LogLevel.Information)
    {
        _logsDirectory = pathProvider.LogsDirectory;
        _minimumLevel = minimumLevel;
        Directory.CreateDirectory(_logsDirectory);
    }

    public ILogger CreateLogger(string categoryName) =>
        _loggers.GetOrAdd(categoryName, name => new FileLogger(name, _logsDirectory, _minimumLevel, _writeLock));

    public void Dispose()
    {
        _loggers.Clear();
    }

    private sealed class FileLogger : ILogger
    {
        private readonly string _category;
        private readonly string _logsDirectory;
        private readonly LogLevel _minimumLevel;
        private readonly object _writeLock;

        public FileLogger(string category, string logsDirectory, LogLevel minimumLevel, object writeLock)
        {
            _category = category;
            _logsDirectory = logsDirectory;
            _minimumLevel = minimumLevel;
            _writeLock = writeLock;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= _minimumLevel && logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var message = formatter(state, exception);
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{logLevel}] [{_category}] {message}";
            if (exception is not null)
            {
                line += Environment.NewLine + exception;
            }

            var filePath = Path.Combine(_logsDirectory, $"apzz-{DateTime.Now:yyyy-MM-dd}.log");
            lock (_writeLock)
            {
                try
                {
                    File.AppendAllText(filePath, line + Environment.NewLine);
                }
                catch
                {
                    // Avoid cascading logger failures when disk/file is temporarily locked.
                }
            }
        }
    }
}
