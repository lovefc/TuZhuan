using System.Drawing;
using System.Reflection;

namespace TuZhuan.Core;

/// <summary>
/// 程序图标（多尺寸 ICO，内嵌为资源）。
/// 为什么要单独加载，而不是直接用 Form.Icon / 提取 exe 图标：
/// - 托盘图标在 100% DPI 下是 16×16、125% 是 20×20、150% 是 24×24。
///   若只给一个 32×32 的 HICON，Windows 会自己缩小，16px 下就糊成一团。
/// - 所以按需要的尺寸从内嵌 ICO 里挑对应帧：托盘用 SmallIconSize，窗口用 IconSize。
/// ICO 内含 16/20/24/32/48（DIB）与 64/128/256（PNG），图案是蓝底白“转”，
/// 与 exe 图标、资源管理器右键菜单里显示的图标完全一致。
/// </summary>
internal static class AppIcon
{
    private const string ResourceName = "TuZhuan.app.ico";

    /// <summary>
    /// 取最接近 size 的一帧。失败返回 null（调用方回退到系统默认图标，绝不崩）。
    /// 返回的 Icon 由调用方负责释放。
    /// </summary>
    public static Icon? Load(Size size)
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName);
            if (stream != null)
            {
                // Icon(Stream, Size) 会挑最匹配的帧；不指定尺寸时默认取 32×32
                return new Icon(stream, size);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("读取内嵌图标失败，回退到系统默认图标：" + ex.Message);
        }

        // 兜底：从 exe 关联图标提取（只有 32×32，但至少不是空白）
        try
        {
            var path = ContextMenuService.ExePath;
            if (!string.IsNullOrEmpty(path)) return Icon.ExtractAssociatedIcon(path);
        }
        catch (Exception ex)
        {
            Logger.Warn("提取 exe 图标失败：" + ex.Message);
        }

        return null;
    }
}
