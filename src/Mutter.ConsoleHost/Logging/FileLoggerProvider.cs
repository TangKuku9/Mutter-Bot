using System.IO;
using Microsoft.Extensions.Logging;
using Mutter.Web.Hubs;

namespace Mutter.ConsoleHost.Logging;

/// <summary>
/// 简易文件日志提供程序：将所有日志写入指定文件；
/// 同时推送到 LiveLogBus 供 TUI 实时显示。
/// 从 Windows 版 FileLoggerProvider 迁移而来，代码完全跨平台。
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _path;
    private readonly long _maxBytes;
    private readonly int _days;
    private readonly object _lock = new();
    private readonly LiveLogBus? _liveLogBus;
    private StreamWriter? _writer;
    private DateTime _day;
    private bool _disposed;

    public FileLoggerProvider(string filePath, LiveLogBus? liveLogBus = null, int maxFileMb = 16, int retentionDays = 14)
    {
        _path = Path.GetFullPath(filePath);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        _maxBytes = Math.Clamp(maxFileMb, 1, 1024) * 1024L * 1024;
        _days = Math.Clamp(retentionDays, 1, 365);
        _liveLogBus = liveLogBus;
        _day = File.Exists(_path) ? File.GetLastWriteTime(_path).Date : DateTime.Today;
        _writer = Open();
        Cleanup();
    }

    private StreamWriter Open() => new(new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read))
        { AutoFlush = true };

    private void Cleanup()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-_days);
            var prefix = Path.GetFileName(_path) + ".";
            foreach (var file in new DirectoryInfo(Path.GetDirectoryName(_path)!).EnumerateFiles(prefix + "*"))
            {
                if (!file.Name.StartsWith(prefix, StringComparison.Ordinal) || file.LastWriteTimeUtc >= cutoff
                    || !DateTime.TryParseExact(file.Name[prefix.Length..],
                    "yyyyMMdd-HHmmss-fffffff", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out _)) continue;
                try { file.Delete(); } catch (IOException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Write(string message)
    {
        lock (_lock)
        {
            if (_disposed) return;
            try
            {
                _writer ??= Open();
                var today = DateTime.Today;
                if (_day != today || _writer.BaseStream.Length >= _maxBytes)
                {
                    _writer.Dispose();
                    _writer = null;
                    try
                    {
                        File.Move(_path, _path + "." + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff",
                            System.Globalization.CultureInfo.InvariantCulture));
                        _day = today;
                        Cleanup();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    _writer = Open();
                }
                _writer.WriteLine(message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(categoryName, this);

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _writer?.Dispose();
        }
    }

    private sealed class FileLogger(string categoryName, FileLoggerProvider owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;

            var shortCat = categoryName.Length > 40
                ? categoryName[..37] + "..."
                : categoryName;
            var now = DateTime.Now;
            var levelStr = logLevel.ToString();
            var messageText = formatter(state, exception);

            var msg = $"[{now:yyyy-MM-dd HH:mm:ss.fff}] [{levelStr,-5}] [{shortCat}] {messageText}";
            if (exception != null)
                msg += Environment.NewLine + exception;

            owner.Write(msg);

            if (owner._liveLogBus is not null)
            {
                try
                {
                    owner._liveLogBus.Emit(new LogEntry
                    {
                        Timestamp = now,
                        Level = levelStr,
                        Category = shortCat,
                        Message = messageText,
                        Exception = exception?.ToString()
                    });
                }
                catch { }
            }
        }
    }
}
