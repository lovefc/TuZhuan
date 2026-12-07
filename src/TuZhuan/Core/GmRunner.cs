using System.Diagnostics;
using System.Text;

namespace TuZhuan.Core;

/// <summary>gm.exe 一次调用的结果。</summary>
internal sealed record GmRunResult(
    bool Success,
    bool TimedOut,
    bool Canceled,
    int ExitCode,
    string Stdout,
    string Stderr,
    long ElapsedMs);

/// <summary>
/// gm.exe 进程封装。所有图片编解码都交给 GraphicsMagick，本类只负责：
/// 查找、引号化参数（支持中文/空格/特殊字符路径）、捕获 stdout/stderr、超时保护、用户停止。
/// </summary>
internal static class GmRunner
{
    /// <summary>只在程序同目录的 gm\ 子目录查找 gm.exe（不查 PATH、不联网下载，行为可预期）。</summary>
    public static string? FindGm()
    {
        try
        {
            return File.Exists(AppPaths.GmExe) ? AppPaths.GmExe : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 给路径加双引号。Windows 文件名不允许包含 "，因此直接包裹即可；
    /// 中文、空格、&amp;、() 等在带引号后都能被 CreateProcess 正确传递。
    /// </summary>
    public static string Quote(string path) => "\"" + path + "\"";

    /// <summary>同步执行（启动探测用：gm convert -list format，通常几十毫秒）。</summary>
    public static GmRunResult Run(string gmExe, string arguments, int timeoutSeconds, CancellationToken ct = default)
        => RunAsync(gmExe, arguments, timeoutSeconds, ct).GetAwaiter().GetResult();

    /// <summary>
    /// 异步执行 gm.exe。
    /// - 同时异步读取 stdout/stderr，避免管道死锁；
    /// - 用 Exited 事件 + TaskCompletionSource 等待退出（不做 100ms 轮询：
    ///   实测单张小图转换本身才 80ms，轮询平均白等 50ms，批量下累计可观）；
    /// - timeoutSeconds 内未结束则 Kill 整棵进程树并标记 TimedOut；
    /// - 用户点击“停止”（ct 取消）则标记 Canceled。
    /// </summary>
    public static async Task<GmRunResult> RunAsync(
        string gmExe, string arguments, int timeoutSeconds, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var psi = new ProcessStartInfo
        {
            FileName = gmExe,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // GraphicsMagick 的 Windows 输出走系统 ANSI 代码页（中文路径不会再被 UTF-8 解码成乱码）。
            StandardOutputEncoding = Encoding.Default,
            StandardErrorEncoding = Encoding.Default,
        };

        // 退出信号：Exited 事件置 true；超时/取消置 false（由下面统一判定原因）
        var exitSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var process = new Process { StartInfo = psi };
        process.Exited += (_, _) => exitSignal.TrySetResult(true);
        try
        {
            process.EnableRaisingEvents = true; // 必须在 Start 之前订阅，避免极短进程漏掉事件
            process.Start();
        }
        catch (Exception ex)
        {
            return new GmRunResult(false, false, false, -1, "", "启动转换组件失败：" + ex.Message, 0);
        }

        // 进程可能在订阅与 Start 之间就已退出：补一次判断
        try { if (process.HasExited) exitSignal.TrySetResult(true); } catch { /* 忽略 */ }

        // 必须在等待退出前就开始读流，否则输出超过管道缓冲区会互相死锁
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        var timedOut = false;
        var canceled = false;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeoutSeconds > 0) timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        using var reg = timeoutCts.Token.Register(() => exitSignal.TrySetResult(false));

        var exited = await exitSignal.Task.ConfigureAwait(false);
        if (!exited)
        {
            if (ct.IsCancellationRequested) canceled = true;
            else timedOut = true;
            KillTree(process);
            try { process.WaitForExit(3000); } catch { /* 已被强杀 */ }
        }
        else
        {
            try { process.WaitForExit(); } catch { /* 进程可能已被强杀 */ }
        }

        string stdout = "";
        string stderr = "";
        try { stdout = await stdoutTask.ConfigureAwait(false); } catch { /* 流被强杀时忽略 */ }
        try { stderr = await stderrTask.ConfigureAwait(false); } catch { }

        sw.Stop();
        var exitCode = -1;
        try { exitCode = process.ExitCode; } catch { }

        var success = !timedOut && !canceled && exitCode == 0;
        return new GmRunResult(success, timedOut, canceled, exitCode, stdout, stderr, sw.ElapsedMilliseconds);
    }

    /// <summary>
    /// 结束进程及其整棵子进程树。
    /// net48 没有 Kill(bool entireProcessTree)，用 taskkill /T 实现
    /// （PDF/EPS 委托可能派生 Ghostscript 等子进程）；失败则退化为只杀本进程。
    /// </summary>
    private static void KillTree(Process process)
    {
        try
        {
            var killer = Process.Start(new ProcessStartInfo
            {
                FileName = "taskkill",
                Arguments = "/T /F /PID " + process.Id,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (killer != null)
            {
                if (!killer.WaitForExit(5000)) { /* 超时则走下面的兜底 */ }
                killer.Dispose();
            }
        }
        catch
        {
            // taskkill 不可用等极端情况：走兜底
        }

        try { if (!process.HasExited) process.Kill(); } catch { /* 已退出 */ }
    }
}
