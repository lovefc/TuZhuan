using System.IO.Pipes;
using System.Text;

namespace TuZhuan.Core;

/// <summary>
/// 单实例 + 命名管道 + 500ms 聚合（右键多选核心机制）。
///
/// 背景：Windows 资源器右键多选时会对每个文件分别启动一次 TuZhuan.exe --convert "%1"，
/// 因此一次进程可能只收到 1 个文件。解决办法：
///   1) 第一个启动的进程抢到互斥体成为“主实例”，创建命名管道 TuZhuan.SingleInstance 并显示窗口；
///   2) 后续进程连接管道，把文件逐行发过去，收到 OK 后立即退出（不再开窗口）；
///   3) 主实例收到第一批文件后等待 500ms 聚合窗口，把窗口期内到达的所有批次合并、
///      规范化、去重后一次性加入转换队列并把窗口带到前台。
/// 任何情况下都以“不丢文件、不崩溃”为第一优先：管道连不上时宁可多开窗口。
/// </summary>
internal static class SingleInstanceService
{
    /// <summary>管道名与互斥体名（固定名称，见方案 2.1）。</summary>
    public const string PipeName = "TuZhuan.SingleInstance";

    private const string MutexName = "TuZhuan.SingleInstance";

    private static Mutex? _mutex;
    private static CancellationTokenSource? _cts;

    /// <summary>尝试成为主实例（抢命名互斥体，非阻塞）。</summary>
    public static bool TryBecomePrimary()
    {
        try
        {
            _mutex = new Mutex(initiallyOwned: true, name: MutexName, out var createdNew);
            if (!createdNew)
            {
                // 已有主实例
                _mutex.Dispose();
                _mutex = null;
            }
            IsPrimary = createdNew;
            return createdNew;
        }
        catch (Exception ex)
        {
            // 互斥体创建失败（极罕见）：按主实例运行，保证程序可用，最坏只是多开窗口
            Logger.Error("创建单实例互斥体失败，按独立实例运行", ex);
            IsPrimary = true;
            return true;
        }
    }

    /// <summary>本进程是否为主实例（决定是否启动管道服务端）。</summary>
    public static bool IsPrimary { get; private set; }

    /// <summary>
    /// 把文件发送给已运行的主实例（空列表 = 仅激活主窗口）。
    /// 带 3 次重试，覆盖“主实例刚抢到互斥体、管道尚未监听”的竞态窗口。
    /// </summary>
    public static bool TrySendToPrimary(IReadOnlyList<string> files)
    {
        const int attempts = 3;
        for (var i = 1; i <= attempts; i++)
        {
            try
            {
                using var client = new NamedPipeClientStream(
                    ".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                client.Connect(700);

                // 协议：每个文件一行 UTF-8 文本，最后以 END 行结束；主实例回 OK
                using (var writer = new StreamWriter(
                           client, new UTF8Encoding(false), 1024, leaveOpen: true)
                       { AutoFlush = true, NewLine = "\n" })
                {
                    foreach (var f in files)
                    {
                        if (!string.IsNullOrWhiteSpace(f)) writer.WriteLine(f);
                    }
                    writer.WriteLine("END");
                }

                using var reader = new StreamReader(client, Encoding.UTF8);
                var readTask = reader.ReadLineAsync();
                if (readTask.Wait(2000) && readTask.Result == "OK")
                {
                    Logger.Info($"已把 {files.Count} 个文件交给主实例");
                    return true;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"连接主实例失败（第 {i}/{attempts} 次）：{ex.Message}");
            }

            Thread.Sleep(150);
        }

        return false;
    }

    /// <summary>主实例启动管道服务端，持续接收后续实例发来的文件。</summary>
    public static void StartServer(Action<IReadOnlyList<string>> onFiles)
    {
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                NamedPipeServerStream? server = null;
                try
                {
                    // 允许多个客户端并发连接（右键 N 个文件 = N 个进程几乎同时启动）
                    server = new NamedPipeServerStream(
                        PipeName,
                        PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(token).ConfigureAwait(false);

                    var accepted = server;
                    server = null; // 所有权转移给客户端处理任务
                    _ = Task.Run(() => HandleClientAsync(accepted, onFiles), token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Logger.Error("命名管道监听异常", ex);
                    try { server?.Dispose(); } catch { /* 忽略 */ }
                    try { await Task.Delay(300, token).ConfigureAwait(false); }
                    catch { break; }
                }
            }
        }, token);
    }

    private static async Task HandleClientAsync(
        NamedPipeServerStream server, Action<IReadOnlyList<string>> onFiles)
    {
        using (server)
        {
            try
            {
                var files = new List<string>();
                using var reader = new StreamReader(server, Encoding.UTF8);
                while (true)
                {
                    var line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line == null || line == "END") break;
                    if (line.Length > 0) files.Add(line);
                }

                // 空列表也回调：用于“双击已运行的程序”时激活窗口
                onFiles(files);

                using var writer = new StreamWriter(
                    server, new UTF8Encoding(false), 1024, leaveOpen: true)
                { AutoFlush = true, NewLine = "\n" };
                await writer.WriteLineAsync("OK").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Warn("处理外部实例消息失败：" + ex.Message);
            }
        }
    }

    /// <summary>程序退出时释放管道与互斥体。</summary>
    public static void Shutdown()
    {
        try { _cts?.Cancel(); } catch { /* 忽略 */ }
        try { _cts?.Dispose(); } catch { /* 忽略 */ }
        _cts = null;
        try { _mutex?.ReleaseMutex(); } catch { /* 忽略 */ }
        try { _mutex?.Dispose(); } catch { /* 忽略 */ }
        _mutex = null;
    }
}
