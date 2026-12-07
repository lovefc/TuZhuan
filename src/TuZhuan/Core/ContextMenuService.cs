using System.Reflection;
using Microsoft.Win32;

namespace TuZhuan.Core;

/// <summary>
/// 右键菜单注册 + 开机启动开关（全部只写 HKCU 当前用户）。
/// 右键菜单的注册/注销就在这里实现，程序内（工具条勾选、托盘菜单）与命令行
/// （--register / --unregister）都调用同一份代码，不再需要随包附带的 PS1 脚本：
///   快速转换：HKCU\Software\Classes\SystemFileAssociations\&lt;.ext&gt;\shell\TuZhuan
///             默认值 = “图转 - 快速转换为 PNG”；command = "exe" --quick "%1"
///   打开面板：HKCU\Software\Classes\SystemFileAssociations\&lt;.ext&gt;\shell\TuZhuanOpen
///             默认值 = “图转 - 打开图转面板…”；command = "exe" --convert "%1"
/// 全部只写 HKCU，不写 HKLM，不要求管理员；幂等：重复注册只更新路径/文字，不产生重复菜单。
/// </summary>
internal static class ContextMenuService
{
    /// <summary>快速转换动词名（默认动作，与脚本一致）。</summary>
    private const string VerbName = "TuZhuan";

    /// <summary>打开面板动词名（与脚本一致）。</summary>
    private const string OpenVerbName = "TuZhuanOpen";

    private const string ClassesRoot = @"Software\Classes\SystemFileAssociations";

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "TuZhuan";

    /// <summary>当前 exe 的完整路径（注册命令与开机启动都用它）。</summary>
    public static string ExePath =>
        Assembly.GetExecutingAssembly().Location ?? ProcessPathFallback();

    private static string ProcessPathFallback()
    {
        using var p = System.Diagnostics.Process.GetCurrentProcess();
        return p.MainModule?.FileName ?? "";
    }

    /// <summary>
    /// 注册右键菜单（覆盖全部预设输入扩展名）。
    /// 默认动作 = 快速转换为 config.QuickConvertFormat；另加“打开图转面板…”。
    /// 返回成功处理的扩展名数量。
    /// </summary>
    public static int Register(AppConfig? config = null)
    {
        config ??= AppConfig.Load();

        var exe = ExePath;
        if (string.IsNullOrEmpty(exe)) return 0;

        var quickExt = (string.IsNullOrWhiteSpace(config.QuickConvertFormat)
                ? "png"
                : config.QuickConvertFormat)
            .TrimStart('.').ToLowerInvariant();
        var quickText = "图转 - 快速转换为 " + FormatCatalog.ShortDisplayName(quickExt);
        var quickCommand = "\"" + exe + "\" --quick \"%1\"";

        const string openText = "图转 - 打开图转面板…";
        var openCommand = "\"" + exe + "\" --convert \"%1\"";

        var registered = 0;
        foreach (var ext in FormatCatalog.AllPresetInputs)
        {
            // 注册即两个动词都写：快速转换（默认动作）+ 打开面板。
            // 不想用右键菜单就是整体注销（面板“启用”取消勾选 / --unregister），
            // 不再有“只保留打开面板”的中间态。
            WriteVerb(ext, VerbName, quickText, quickCommand, exe);
            WriteVerb(ext, OpenVerbName, openText, openCommand, exe);
            registered++;
        }

        Logger.Info($"右键菜单注册完成：{registered} 个扩展名；快速转换=" + quickExt);
        return registered;
    }

    /// <summary>注销右键菜单（只删本工具的 TuZhuan / TuZhuanOpen 动词键，不碰其他右键项）。返回处理的扩展名数量。</summary>
    public static int Unregister()
    {
        var removedExts = 0;
        foreach (var ext in FormatCatalog.AllPresetInputs)
        {
            var removedQuick = DeleteVerb(ext, VerbName);
            var removedOpen = DeleteVerb(ext, OpenVerbName);
            if (removedQuick || removedOpen) removedExts++;
            if (removedQuick || removedOpen) CleanupEmptyShellKey(ext);
        }

        Logger.Info("右键菜单已注销：" + removedExts + " 个扩展名");
        return removedExts;
    }

    /// <summary>
    /// 命令行入口（替代原来的“注册右键菜单.ps1 / 卸载右键菜单.ps1”）：
    /// 执行注册或注销，结果写日志；非 --quiet 时弹一次提示框说明结果。
    /// 返回进程退出码：0 成功 / 1 失败。
    /// </summary>
    public static int RunCli(bool register, bool quiet)
    {
        try
        {
            if (register)
            {
                var config = AppConfig.Load();
                var count = Register(config);

                // 命令行的注册/注销同样写回 config，保证下次打开界面时勾选态与注册表一致
                config.QuickConvertEnabled = true;
                config.Save();

                Logger.Info($"命令行注册右键菜单完成：{count} 个扩展名，快速转换={config.QuickConvertFormat}");
                if (!quiet)
                {
                    MessageBox.Show(
                        "右键菜单已注册（仅当前用户，不要求管理员权限）。\n\n" +
                        $"扩展名数量：{count}\n" +
                        $"快速转换：图转 - 快速转换为 {FormatCatalog.ShortDisplayName(config.QuickConvertFormat)}\n\n" +
                        "在资源管理器中右键任意图片即可看到菜单项。\n" +
                        "移动程序目录后请重新注册（设置面板“启用”或本命令）。",
                        "图转 - 注册右键菜单", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                return count > 0 ? 0 : 1;
            }

            var removed = Unregister();

            var cfg = AppConfig.Load();
            cfg.QuickConvertEnabled = false;
            cfg.Save();

            Logger.Info($"命令行注销右键菜单完成：{removed} 个扩展名");
            if (!quiet)
            {
                MessageBox.Show(
                    "右键菜单已注销。\n\n" +
                    $"清理的扩展名：{removed} 个\n" +
                    "图片、config.json、logs 均未被修改。",
                    "图转 - 卸载右键菜单", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Logger.Error("命令行处理右键菜单失败", ex);
            if (!quiet)
            {
                MessageBox.Show(
                    (register ? "注册" : "卸载") + "右键菜单失败：\n" + ex.Message,
                    "图转", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            return 1;
        }
    }

    /// <summary>指定扩展名的右键菜单是否已注册（快速转换或打开面板任一存在）。</summary>
    public static bool IsRegistered(string ext)
    {
        ext = ext.TrimStart('.').ToLowerInvariant();
        return KeyExists(ClassesRoot + @"\." + ext + @"\shell\" + VerbName) ||
               KeyExists(ClassesRoot + @"\." + ext + @"\shell\" + OpenVerbName);
    }

    /// <summary>任一预设扩展名已注册即视为“已注册”（勾选态显示）。</summary>
    public static bool IsRegisteredAny()
    {
        foreach (var ext in FormatCatalog.AllPresetInputs)
            if (IsRegistered(ext)) return true;
        return false;
    }

    /// <summary>开机启动是否启用（检查 HKCU\...\Run 中的 TuZhuan 项）。</summary>
    public static bool IsStartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(RunValueName) != null;
    }

    /// <summary>
    /// 设置开机启动：写入/删除 HKCU\Software\Microsoft\Windows\CurrentVersion\Run。
    /// 值为 "exe路径" --minimized（启动后驻留托盘、不弹主窗口）。
    /// 仅当前用户、不写 HKLM、不要求管理员。
    /// </summary>
    public static void SetStartupEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (key == null) return;

            if (enabled)
            {
                key.SetValue(RunValueName, "\"" + ExePath + "\" --minimized",
                    RegistryValueKind.String);
                Logger.Info("开机启动已启用（HKCU Run）：" + ExePath);
            }
            else
            {
                key.DeleteValue(RunValueName, false);
                Logger.Info("开机启动已关闭");
            }
        }
        catch (Exception ex)
        {
            Logger.Error("设置开机启动失败", ex);
            throw; // 由 UI 层捕获并提示
        }
    }

    // ---------------- 内部：键读写 ----------------

    private static bool WriteVerb(
        string ext, string verbName, string menuText, string command, string exe)
    {
        try
        {
            using var verb = Registry.CurrentUser.CreateSubKey(
                ClassesRoot + "\\." + ext + "\\shell\\" + verbName);
            if (verb == null) return false;

            verb.SetValue(null, menuText);              // 键默认值 = 菜单显示名
            verb.SetValue("Icon", exe, RegistryValueKind.String);

            using var cmd = verb.CreateSubKey("command");
            if (cmd == null) return false;
            cmd.SetValue(null, command);
            return true;
        }
        catch (Exception ex)
        {
            // 单个扩展名失败（权限/策略限制等）不影响其余
            Logger.Warn("注册右键菜单失败 ." + ext + "\\" + verbName + "：" + ex.Message);
            return false;
        }
    }

    private static bool DeleteVerb(string ext, string verbName)
    {
        try
        {
            var path = ClassesRoot + "\\." + ext + "\\shell\\" + verbName;
            if (!KeyExists(path)) return false;
            Registry.CurrentUser.DeleteSubKeyTree(path, false);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn("注销右键菜单失败 ." + ext + "\\" + verbName + "：" + ex.Message);
            return false;
        }
    }

    private static bool KeyExists(string path)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path);
        return key != null;
    }

    /// <summary>
    /// 注销后顺手清理我们留下的空 shell 键（只剩空壳的 .ext\shell）。
    /// 不碰还有别的右键项的 shell 键——那属于其他软件。
    /// </summary>
    private static void CleanupEmptyShellKey(string ext)
    {
        try
        {
            var shellPath = ClassesRoot + "\\." + ext + "\\shell";
            var empty = false;
            using (var shell = Registry.CurrentUser.OpenSubKey(shellPath))
            {
                if (shell == null) return;
                empty = shell.SubKeyCount == 0 && shell.ValueCount == 0;
            }
            if (empty) Registry.CurrentUser.DeleteSubKey(shellPath, false);
        }
        catch (Exception ex)
        {
            Logger.Warn("清理空 shell 键失败 ." + ext + "：" + ex.Message);
        }
    }
}
