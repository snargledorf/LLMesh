namespace LLMesh.Hosting;

public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _filePath;
    private readonly Lock _writeLock = new Lock();

    public FileLoggerProvider(string filePath)
    {
        _filePath = Path.GetFullPath(filePath);
        string? directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);
    }

    public ILogger CreateLogger(string categoryName)
    {
        return new FileLogger(categoryName, this);
    }

    public void Dispose()
    {
    }

    internal void WriteLine(string line)
    {
        lock (_writeLock)
            File.AppendAllText(_filePath, line + Environment.NewLine);
    }

    private sealed class FileLogger(string categoryName, FileLoggerProvider provider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return logLevel >= LogLevel.Information;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;

            string timestamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
            string message = formatter(state, exception);
            string line = $"{timestamp} [{logLevel}] {categoryName}: {message}";
            if (exception != null)
                line = $"{line}{Environment.NewLine}{exception}";

            provider.WriteLine(line);
        }
    }
}
