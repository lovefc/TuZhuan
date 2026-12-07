using System.Text;

namespace TuZhuan.Core;

/// <summary>
/// 极简文件日志：程序同目录 logs\tuzhuan_yyyyMMdd.log，按天追加，线程安全。
/// 复用同一个文件句柄（原来每行 File.AppendAllText 都要 open/close 一次，
/// 1000 个文件约 3000 行日志 = 3000 次文件打开，在杀软环境下是实打实的开销）。
/// 日志失败绝不影响主流程（吞掉异常）。
/// </summary>
internal static class Logger
{
    private static readonly object Sync = new();
    private static StreamWriter? _writer;
    private static string? _writerDate;

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message) => Write("WARN", message);

    public static void Error(string message, Exception? ex = null)
    {
        if (ex == null) Write("ERROR", message);
        else Write("ERROR", $"{message} | {ex.GetType().Name}: {ex.Message}");
    }

    private static void Write(string level, string message)
    {
        try
        {
            // 压平换行，保证一条日志一行
            var text = message.Replace("\r", " ").Replace("\n", " ");
            var now = DateTime.Now;
            var date = now.ToString("yyyyMMdd");
            var line = now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [" + level + "] " + text + Environment.NewLine;

            lock (Sync)
            {
                EnsureWriter(date);
                _writer!.Write(line);
                _writer.Flush(); // 保持“崩溃也不丢最后几行”的原有行为，只是不再重开文件
            }
        }
        catch
        {
            // 日志写入失败（目录只读等）时静默忽略，绝不让程序崩溃
            CloseWriter();
        }
    }

    /// <summary>按天切换日志文件；句柄常开，避免每行 open/close。</summary>
    private static void EnsureWriter(string date)
    {
        if (_writer != null && _writerDate == date) return;

        CloseWriter();
        Directory.CreateDirectory(AppPaths.LogsDir);
        var file = Path.Combine(AppPaths.LogsDir, "tuzhuan_" + date + ".log");
        var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = false };
        _writerDate = date;
    }

    private static void CloseWriter()
    {
        try { _writer?.Flush(); } catch { /* 忽略 */ }
        try { _writer?.Dispose(); } catch { /* 忽略 */ }
        _writer = null;
        _writerDate = null;
    }
}
