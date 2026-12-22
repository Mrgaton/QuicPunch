using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using QuicPunch.Helpers;

namespace QuicPunch
{
    public static class QuicPunchLog
    {
        public static bool EnableLogging { get; set; } = true;
        public static bool EnableErrorLogging { get; set; } = true;
        public static bool EnableFileLogging { get; set; } = true;

        public static Action<string>? LogHandler { get; set; }
        public static Action<string>? ErrorHandler { get; set; }
        internal static event Action<Exception?>? ErrorReported;

        private static RotatingFileLogger? _fileLogger;
        private static readonly object _fileLoggerLock = new();
        private static readonly string Session = Guid.NewGuid().ToString("N")[..8];
        private static long _sequence;

        internal static string FormatEntry(string text) =>
            FormattableString.Invariant($"[{DateTime.Now:HH:mm:ss.fff}] [#{Session}-{System.Threading.Interlocked.Increment(ref _sequence):D5}] {text}");

        public static RotatingFileLogger FileLogger
        {
            get
            {
                if (_fileLogger != null) return _fileLogger;
                lock (_fileLoggerLock)
                {
                    return _fileLogger ??= new RotatingFileLogger();
                }
            }
            set
            {
                lock (_fileLoggerLock)
                {
                    _fileLogger = value;
                }
            }
        }

        public static string LogDirectory
        {
            get => FileLogger.LogDirectory;
            set => FileLogger.LogDirectory = value;
        }

        static QuicPunchLog()
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try { _fileLogger?.Dispose(); } catch { }
            };
        }

        public static void Info(string message)
        {
            if (EnableLogging)
            {
                string formatted = FormatEntry(message);

                if (LogHandler != null)
                    LogHandler(formatted);
                else
                    Console.WriteLine(formatted);

                if (EnableFileLogging)
                {
                    FileLogger.Write(formatted);
                }
            }
        }

        public static void Error(string message, Exception? ex = null)
        {
            ErrorReported?.Invoke(ex);
            if (EnableErrorLogging || EnableLogging)
            {
                string text = ex != null ? $"{message}: {ex}" : message;
                string formatted = FormatEntry($"[ERROR] {text}");

                if (ErrorHandler != null)
                    ErrorHandler(formatted);
                else if (LogHandler != null)
                    LogHandler(formatted);
                else
                    Console.Error.WriteLine(formatted);

                if (EnableFileLogging)
                {
                    FileLogger.Write(formatted);
                }
            }
        }

        private const long RepeatWindowMilliseconds = 30_000;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long At, int Skipped)> Recoveries = new();

        /// <summary>
        /// Records a failure that the caller survives, so that a connection that never completes still explains itself.
        /// Logged as information: expected network failures must not reach automatic error reporting.
        /// Repeats of the same failure are counted for 30 seconds, whatever their target; <paramref name="detail"/> names the first one.
        /// </summary>
        public static void Recovered(string context, Exception ex, object? detail = null)
        {
            if (!EnableLogging) return;
            var cause = ex.GetBaseException();
            string kind = cause is System.Net.Sockets.SocketException socket ? $"SocketException/{socket.SocketErrorCode}" : cause.GetType().Name;
            string key = $"{context}|{kind}"; // Not per target: a port sweep would log hundreds of lines.
            long now = Environment.TickCount64;
            int skipped = 0;
            if (Recoveries.TryGetValue(key, out var last))
            {
                if (now - last.At < RepeatWindowMilliseconds)
                {
                    Recoveries[key] = (last.At, last.Skipped + 1);
                    return;
                }
                skipped = last.Skipped;
            }
            if (Recoveries.Count >= 512) Recoveries.Clear();
            Recoveries[key] = (now, 0);
            Info($"[RECOVERED] {context}{(detail == null ? "" : $" ({detail})")}: {kind}: {cause.Message}" +
                (skipped == 0 ? "" : $" (+{skipped} repeats)"));
        }

        public static void Flush()
        {
            _fileLogger?.Flush();
        }

        public static Task FlushAsync()
        {
            return _fileLogger != null ? _fileLogger.FlushAsync() : Task.CompletedTask;
        }
    }
}
