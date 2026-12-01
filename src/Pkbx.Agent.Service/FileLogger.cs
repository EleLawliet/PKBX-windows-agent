using System.Collections.Concurrent;
using System.Text;

namespace Pkbx.Agent.Service;

/// <summary>
/// A plain daily log file in <c>%ProgramData%\PKBX\agent\logs</c> (agent-YYYYMMDD.log), kept for
/// <see cref="KeepDays"/> days. Secrets never reach it: the agent logs no credential or key.
/// </summary>
public sealed class FileLoggerProvider(string directory) : ILoggerProvider
{
    public const int KeepDays = 14;

    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new();
    private string? _day;
    private StreamWriter? _writer;

    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PKBX", "agent", "logs");

    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, c => new FileLogger(this, c));

    private void Write(string line)
    {
        lock (_gate)
        {
            try
            {
                var day = DateTime.UtcNow.ToString("yyyyMMdd");
                if (day != _day || _writer is null)
                {
                    _writer?.Dispose();
                    Directory.CreateDirectory(directory);
                    _writer = new StreamWriter(Path.Combine(directory, $"agent-{day}.log"), append: true, Encoding.UTF8)
                    {
                        AutoFlush = true,
                    };
                    _day = day;
                    Prune();
                }
                _writer.WriteLine(line);
            }
            catch (IOException)
            {
                // a full or locked disk must not stop the agent
            }
            catch (UnauthorizedAccessException)
            {
                // same
            }
        }
    }

    private void Prune()
    {
        foreach (var file in Directory.EnumerateFiles(directory, "agent-*.log"))
            if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-KeepDays))
                File.Delete(file);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var line = $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} {logLevel,-11} {category}: {formatter(state, exception)}";
            if (exception is not null) line += Environment.NewLine + exception;
            provider.Write(line);
        }
    }
}
