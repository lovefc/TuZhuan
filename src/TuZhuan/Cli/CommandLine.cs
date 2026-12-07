namespace TuZhuan.Cli;

/// <summary>
/// 命令行解析。支持：
///   TuZhuan.exe --convert "C:\a.jpg" "C:\b.png"   （右键“打开面板”）
///   TuZhuan.exe --quick "C:\a.jpg"                （右键“快速转换”：无界面直接转换）
///   TuZhuan.exe --register / --unregister          （注册 / 卸载资源管理器右键菜单，仅 HKCU）
///   TuZhuan.exe --minimized                        （开机启动：静默驻留托盘，不弹主窗口）
///   TuZhuan.exe "C:\a.jpg"                        （直接拖参数也接受）
///   TuZhuan.exe                                   （无参数 → 打开主界面）
/// 路径含空格/中文/特殊字符由 Windows 引号规则与管道逐行传输双重保障。
/// </summary>
internal sealed class CliOptions
{
    /// <summary>要加入队列的文件/文件夹列表（已由 OS 完成去引号）。</summary>
    public List<string> Files { get; } = new();

    /// <summary>是否带了 --minimized（开机启动静默驻留托盘）。</summary>
    public bool Minimized { get; private set; }

    /// <summary>是否带了 --quick（无界面快速转换，不参与单实例、不弹面板）。</summary>
    public bool Quick { get; private set; }

    /// <summary>--register：注册右键菜单后退出（替代原来的注册脚本）。</summary>
    public bool Register { get; private set; }

    /// <summary>--unregister：注销右键菜单后退出（替代原来的卸载脚本）。</summary>
    public bool Unregister { get; private set; }

    /// <summary>--quiet：配合 --register/--unregister，只写日志不弹提示框。</summary>
    public bool Quiet { get; private set; }

    public static CliOptions Parse(string[] args)
    {
        var options = new CliOptions();
        foreach (var raw in args)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;

            if (raw.StartsWith("--", StringComparison.Ordinal))
            {
                // --convert 只是右键“打开面板”的调用标记，其后的路径按普通参数处理；
                // --quick = 右键“快速转换”：无界面直接转换后退出；
                // --register/--unregister = 注册/卸载右键菜单（原两个 PS1 脚本的功能）；
                // --minimized = 开机启动静默驻留托盘；其他未知开关一律忽略，保证向后兼容
                if (raw.Equals("--minimized", StringComparison.OrdinalIgnoreCase))
                    options.Minimized = true;
                else if (raw.Equals("--quick", StringComparison.OrdinalIgnoreCase))
                    options.Quick = true;
                else if (raw.Equals("--register", StringComparison.OrdinalIgnoreCase))
                    options.Register = true;
                else if (raw.Equals("--unregister", StringComparison.OrdinalIgnoreCase))
                    options.Unregister = true;
                else if (raw.Equals("--quiet", StringComparison.OrdinalIgnoreCase))
                    options.Quiet = true;
                continue;
            }

            // 非开关参数一律当作待转换路径（不要求必须带 --convert）
            options.Files.Add(raw);
        }

        return options;
    }
}
