namespace TuZhuan.Core;

/// <summary>
/// 程序相关路径。绿色版原则：所有数据（配置、日志、临时文件）都放在程序自身目录，
/// 不写 Program Files、不写系统目录、不写 HKLM。
/// </summary>
internal static class AppPaths
{
    /// <summary>程序所在目录（TuZhuan.exe 同目录）。</summary>
    public static string BaseDir { get; } =
        AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>配置文件（程序同目录 config.json，不写注册表）。</summary>
    public static string ConfigFile => Path.Combine(BaseDir, "config.json");

    /// <summary>日志目录（程序同目录 logs\）。</summary>
    public static string LogsDir => Path.Combine(BaseDir, "logs");

    /// <summary>GraphicsMagick 运行时目录（程序同目录 gm\，DLL / modules / 配置 mgk 都在里面）。</summary>
    public static string GmDir => Path.Combine(BaseDir, "gm");

    /// <summary>GraphicsMagick 可执行文件（gm\gm.exe）。</summary>
    public static string GmExe => Path.Combine(GmDir, "gm.exe");
}
