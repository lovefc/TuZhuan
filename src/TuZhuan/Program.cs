using TuZhuan.Cli;
using TuZhuan.Core;
using TuZhuan.UI;

namespace TuZhuan;

/// <summary>
/// “图转”程序入口。
/// 启动流程（单实例 + 命名管道聚合，见 SingleInstanceService）：
///   1) 抢互斥体：抢到 → 本进程为主实例，创建管道服务端、显示窗口；
///   2) 没抢到 → 把 --convert 的文件通过管道发给主实例后退出（不再开第二个窗口）；
///   3) 极端竞态（对方持锁但管道未起）→ 重试发送；仍失败则自己开窗口，绝不丢文件；
///   4) 无参数且已有实例 → 发送空消息激活已有窗口后退出。
/// 退出码：0 正常 / 1 本会话存在失败项 / 2 缺少 gm.exe。
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var options = CliOptions.Parse(args);

        // 右键“快速转换”：无界面直接转换，不参与单实例、不创建 MainForm、不弹面板。
        // 必须放在单实例判断之前，否则主程序在运行时会被管道接管并弹出窗口。
        if (options.Quick)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            return QuickConvertRunner.Run(options.Files);
        }

        // 注册 / 卸载右键菜单：无界面执行后退出（替代原来的两个 PS1 脚本）。
        // 同样放在单实例之前：主程序在运行时也能独立完成注册，不受管道影响。
        if (options.Register || options.Unregister)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            return ContextMenuService.RunCli(options.Register, options.Quiet);
        }

        // ① 已有主实例：交给它（空列表 = 仅激活窗口），本进程退出
        if (!SingleInstanceService.TryBecomePrimary())
        {
            if (SingleInstanceService.TrySendToPrimary(options.Files))
                return 0;

            // 极端竞态：主实例刚持锁、管道还没起来 → 再抢一次机会；
            // 仍失败则降级为独立窗口（宁可多开窗口，绝不丢文件）
            Logger.Warn("无法连接主实例，将以独立窗口运行（可能重复打开）");
        }

        // net48 的 WinForms 初始化（替代 .NET 6+ 的 ApplicationConfiguration.Initialize()）
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        var form = new MainForm(options.Files, startMinimized: options.Minimized);
        if (SingleInstanceService.IsPrimary)
        {
            // 主实例：启动管道服务端，接收后续右键菜单进程发来的文件
            SingleInstanceService.StartServer(form.PostFilesFromOtherInstance);
        }

        Application.Run(form);

        SingleInstanceService.Shutdown();
        return form.SessionExitCode;
    }
}
