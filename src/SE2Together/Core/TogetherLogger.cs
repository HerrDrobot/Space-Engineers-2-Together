using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;

namespace SE2Together.Core;

/// <summary>
/// Bounded, idempotent file logger writing to SE2Together.log.
/// </summary>
public sealed class TogetherLogger : IDisposable
{
    private const int MaxPendingLines = 2048;

    private readonly string _logFilePath;
    private readonly ConcurrentQueue<string> _queue = new();
    private readonly object _flushLock = new();
    private readonly Timer _flushTimer;
    private int _pendingCount;
    private int _droppedCount;
    private int _disposed;

    public string LogFilePath => _logFilePath;

    public TogetherLogger(string pluginDirectory)
    {
        _logFilePath = Path.Combine(pluginDirectory, TogetherProductInfo.LogFileName);
        _flushTimer = new Timer(_ => Flush(), null, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500));
    }

    public void Info(string message) => Enqueue("INFO", message);
    public void Warn(string message) => Enqueue("WARN", message);
    public void Error(string message) => Enqueue("ERROR", message);

    private void Enqueue(string level, string message)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Interlocked.Increment(ref _pendingCount) > MaxPendingLines)
        {
            Interlocked.Decrement(ref _pendingCount);
            Interlocked.Increment(ref _droppedCount);
            return;
        }

        string line = $"{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
        _queue.Enqueue(line);
    }

    public void Flush()
    {
        lock (_flushLock)
        {
            if (_queue.IsEmpty && Volatile.Read(ref _droppedCount) == 0)
            {
                return;
            }

            StringBuilder sb = new();
            int flushed = 0;
            while (_queue.TryDequeue(out string? line))
            {
                sb.AppendLine(line);
                flushed++;
            }

            if (flushed > 0)
            {
                Interlocked.Add(ref _pendingCount, -flushed);
            }

            int dropped = Interlocked.Exchange(ref _droppedCount, 0);
            if (dropped > 0)
            {
                sb.AppendLine($"{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss.fff} [WARN] Dropped {dropped} log lines due to queue bound ({MaxPendingLines}).");
            }

            if (sb.Length == 0)
            {
                return;
            }

            try
            {
                string? dir = Path.GetDirectoryName(_logFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                File.AppendAllText(_logFilePath, sb.ToString(), Encoding.UTF8);
            }
            catch
            {
                // Avoid throwing from background log flush.
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _flushTimer.Dispose();
        Flush();
    }
}
