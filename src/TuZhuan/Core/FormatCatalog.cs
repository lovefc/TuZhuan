using System.Text;
using System.Text.RegularExpressions;

namespace TuZhuan.Core;

/// <summary>gm -list format 中一个格式的能力。</summary>
internal sealed class GmFormatCapability
{
    public string Name { get; init; } = "";
    public bool CanRead { get; init; }
    public bool CanWrite { get; init; }
    public string Description { get; init; } = "";
}

/// <summary>
/// 格式目录：预设输入/输出清单（用于界面展示、拖拽筛选、右键菜单注册范围）
/// + 运行时通过 gm convert -list format 得到的真实能力（读/写），二者求交后决定 UI 表现。
/// 原则：只保留 GraphicsMagick Windows 版实际提供的常见格式；预设清单只做展示，
/// “当前 gm 是否支持”以运行时探测为准，不硬编码“支持一切”。
/// </summary>
internal sealed class FormatCatalog
{
    // ---------------- 预设输入清单 ----------------

    /// <summary>常见位图（GM Windows 版可解码的常见格式）。</summary>
    public static readonly string[] CommonBitmap =
    {
        "jpg", "jpeg", "jpe", "jfif", "png", "bmp", "gif", "tif", "tiff", "ico",
        "tga", "pcx", "ppm", "pgm", "pbm", "pnm", "xbm", "xpm", "wbmp",
    };

    /// <summary>现代格式：GM Windows 版只提供 WebP（HEIC/AVIF/JXL/JXR 均未编入）。</summary>
    public static readonly string[] ModernFormats = { "webp" };

    /// <summary>文档/矢量：GM 可读 PDF、PostScript、EPS 与 SVG。</summary>
    public static readonly string[] ProDocFormats =
    {
        "pdf", "ps", "eps", "epsf", "epi", "svg", "svgz",
    };

    /// <summary>动画/多帧容器（默认取第一帧，可选全部帧）。</summary>
    public static readonly string[] AnimatedContainers = { "gif", "webp", "mng" };

    private static readonly HashSet<string> PresetInputSet =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>全部预设输入扩展名（不带点、去重、保持插入顺序），供右键菜单注册与文件对话框过滤使用。</summary>
    public static readonly string[] AllPresetInputs = CommonBitmap
        .Concat(ModernFormats)
        .Concat(ProDocFormats)
        .Concat(AnimatedContainers)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    static FormatCatalog()
    {
        foreach (var e in CommonBitmap) PresetInputSet.Add(e);
        foreach (var e in ModernFormats) PresetInputSet.Add(e);
        foreach (var e in ProDocFormats) PresetInputSet.Add(e);
        foreach (var e in AnimatedContainers) PresetInputSet.Add(e);
    }

    /// <summary>扩展名（不带点）是否在预设输入清单中。</summary>
    public static bool IsPresetInput(string ext) => PresetInputSet.Contains(ext);

    // ---------------- 预设输出清单 ----------------

    /// <summary>输出格式下拉的一项。</summary>
    public sealed record OutputOption(string Group, string Ext, string DisplayName);

    /// <summary>
    /// 只列 GM Windows 版确实可写的格式，外加 ICO。
    /// ICO 是唯一“虚拟可写”格式：GM 的 Windows 构建只有解码器（r--），
    /// 由 IcoWriter 用 C# 把临时 PNG 打包成 ICO 容器（PNG 帧，Vista+ 原生支持）。
    /// SVG 在该构建中只读；AVIF/HEIC/JXL/JXR/EXR/QOI/PSD/DPX/HDR 等不再作为预设输出。
    /// 更冷门的可写格式仍可通过“其他”对话框从运行时列表中选择。
    /// </summary>
    public static readonly OutputOption[] PresetOutputs =
    {
        new("基础常用", "jpg", "JPG"),
        new("基础常用", "png", "PNG"),
        new("基础常用", "bmp", "BMP"),
        new("基础常用", "gif", "GIF"),
        new("基础常用", "tiff", "TIFF"),
        new("基础常用", "tga", "TGA"),
        new("基础常用", "ico", "ICO 图标（多尺寸）"),
        new("现代格式", "webp", "WebP"),
        new("文档", "pdf", "PDF"),
    };

    /// <summary>“其他（从可用格式选择）”在下拉框中的固定文案。</summary>
    public const string OtherPickerText = "其他（更多格式…）";

    /// <summary>右键菜单里用的短格式名（如 PNG、JPG、WebP、ICO）。</summary>
    public static string ShortDisplayName(string ext)
    {
        ext = ext.TrimStart('.').ToLowerInvariant();
        return ext switch
        {
            "jpg" or "jpeg" or "jpe" or "jfif" => "JPG",
            "tif" or "tiff" => "TIFF",
            "webp" => "WebP",
            "ico" => "ICO",
            "pdf" => "PDF",
            _ => ext.ToUpperInvariant(),
        };
    }

    // ---------------- 运行时探测 ----------------

    // gm convert -list format 输出布局（GraphicsMagick 1.3.x）：
    //   Format L Mode Description
    // 其中 L 为编码等级 P/S/U，Mode 为 rwx 三个字符（如 rw-）。
    // 现有正则的“可选第二列 + Mode”恰好能同时兼容 IM7 的 Module 列与 GM 的 L 列。
    private static readonly Regex LineRegex = new(
        @"^\s*([A-Za-z0-9][A-Za-z0-9_.+\-*]{0,31})\s+(?:([A-Za-z0-9][A-Za-z0-9_+\-]{0,31})\s+)?([rwx+\-*]{1,6})\s*(.*)$",
        RegexOptions.Compiled | RegexOptions.Multiline);

    private readonly Dictionary<string, GmFormatCapability> _formats =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>是否成功解析出 gm 的格式列表。</summary>
    public bool ProbeSucceeded { get; private set; }

    /// <summary>探测失败原因（用于界面/日志提示）。</summary>
    public string? ProbeError { get; private set; }

    /// <summary>当前 gm 支持写入的格式数量。</summary>
    public int WritableCount
    {
        get { lock (_formats) return _formats.Values.Count(f => f.CanWrite); }
    }

    /// <summary>
    /// 执行 gm convert -list format 并解析出每个格式的读/写能力。
    /// 解析失败不抛异常，只记录 ProbeError。
    /// </summary>
    public void Probe(string? gmExe)
    {
        lock (_formats) _formats.Clear();
        ProbeSucceeded = false;
        ProbeError = null;

        if (gmExe == null)
        {
            ProbeError = "转换组件未就绪：请重新解压完整的程序包";
            return;
        }

        try
        {
            var result = GmRunner.Run(gmExe, "convert -list format", timeoutSeconds: 30);
            if (!result.Success)
            {
                ProbeError = "格式支持检测失败（错误码 " + result.ExitCode + "）";
                return;
            }

            var parsed = 0;
            foreach (Match m in LineRegex.Matches(result.Stdout))
            {
                var name = m.Groups[1].Value.TrimEnd('*');
                var mode = m.Groups[3].Value;
                var desc = m.Groups[4].Value.Trim();
                if (name.Equals("Format", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.StartsWith("-")) continue;

                var cap = new GmFormatCapability
                {
                    Name = name,
                    CanRead = mode.Contains('r'),
                    CanWrite = mode.Contains('w'),
                    Description = desc,
                };
                lock (_formats) _formats[name] = cap;
                parsed++;
            }

            if (parsed == 0)
            {
                ProbeError = "格式支持检测失败（无法识别检测结果）";
                return;
            }

            ProbeSucceeded = true;
            Logger.Info($"格式探测完成：共 {parsed} 种，可写 {WritableCount} 种");
        }
        catch (Exception ex)
        {
            ProbeError = "格式检测异常：" + ex.Message;
            Logger.Error("格式列表探测失败", ex);
        }
    }

    /// <summary>
    /// 某扩展名在当前 gm 下是否可写。
    /// 返回 null 表示“未知”（探测失败/未找到 gm），界面此时不做置灰标注。
    /// </summary>
    public bool? CanWrite(string ext)
    {
        // ICO 由内置 IcoWriter 支持（不依赖 gm 编码器），始终视为可写
        if (ext.TrimStart('.').Equals("ico", StringComparison.OrdinalIgnoreCase)) return true;

        if (!ProbeSucceeded) return null;
        foreach (var candidate in CandidateNames(ext))
        {
            GmFormatCapability? cap;
            lock (_formats)
            {
                if (!_formats.TryGetValue(candidate, out cap)) continue;
            }
            return cap.CanWrite;
        }
        return false;
    }

    /// <summary>当前 gm 全部可写格式（按名称排序），供“其他”对话框展示。</summary>
    public List<GmFormatCapability> WritableFormats()
    {
        lock (_formats)
        {
            return _formats.Values
                .Where(f => f.CanWrite)
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>同一格式的常见别名（GM 只列出 JPG/JPEG、TIF/TIFF 等主名）。</summary>
    private static string[] CandidateNames(string ext) => ext.TrimStart('.').ToLowerInvariant() switch
    {
        "jpg" or "jpeg" or "jpe" or "jfif" => new[] { "JPG", "JPEG" },
        "tif" or "tiff" => new[] { "TIF", "TIFF" },
        "svg" or "svgz" => new[] { "SVG", "SVGZ" },
        "eps" or "epsf" or "epi" => new[] { "EPS", "EPSF", "EPI" },
        _ => new[] { ext.TrimStart('.').ToUpperInvariant() },
    };

    // ---------------- 失败归因（stderr → 用户能看懂的提示） ----------------

    /// <summary>
    /// 把 gm 的 stderr + 退出码翻译成友好原因。
    /// GraphicsMagick 的 “No decode/encode delegate for this image format” 与 IM 用词一致，
    /// 但不再有 HEIC/AVIF/JXL/LibRaw 这些委托分支。
    /// </summary>
    public static string FriendlyError(string inputExt, string outputExt, GmRunResult result)
    {
        var stderr = result.Stderr ?? "";
        var lower = stderr.ToLowerInvariant();
        var inExt = inputExt.TrimStart('.').ToLowerInvariant();
        var outExt = outputExt.TrimStart('.').ToLowerInvariant();

        if (result.Canceled) return "已被用户停止";
        if (result.TimedOut) return "转换超时，进程已被终止";

        var noDelegate =
            lower.Contains("no decode delegate") ||
            lower.Contains("no delegate for") ||
            lower.Contains("unsupported image type") ||
            lower.Contains("no handler for") ||
            lower.Contains("delegate failed");

        if (noDelegate)
        {
            if (inExt is "svg" or "svgz" || lower.Contains("svg"))
                return "SVG 转换失败：缺少必要的矢量渲染或字体支持";
            if (inExt is "pdf" or "eps" or "epsf" or "epi" or "ps" ||
                outExt is "pdf" or "eps" || lower.Contains("ghostscript"))
                return "PDF/EPS/PS 转换失败：缺少 PDF 渲染组件，当前环境无法转换";
            if (outExt != inExt)
                return $"当前版本不支持该输入格式（缺少解码支持）：.{inExt}";
            return "当前版本不支持该格式（缺少编解码支持）";
        }

        if (lower.Contains("no encode delegate"))
            return $"当前版本不支持输出 .{outExt} 格式（缺少编码支持）";

        if (lower.Contains("unable to open image") || lower.Contains("no such file"))
            return "无法打开输入文件（文件可能被占用、移动或路径过长）";

        // 截断/损坏的图片：GM 只报 “Insufficient image data in file”，对用户毫无意义
        if (lower.Contains("insufficient image data") || lower.Contains("corrupt") ||
            lower.Contains("premature end") || lower.Contains("unexpected end"))
            return "文件已损坏或不完整（无法解码完整的图像数据）";

        if (lower.Contains("permission denied") || lower.Contains("access denied"))
            return "没有权限读写该文件/目录";

        var key = ExtractKeyStderr(stderr);
        if (key.Length > 0)
            return "转换失败（错误码 " + result.ExitCode + "）：" + key;
        return "转换失败（错误码 " + result.ExitCode + "），详情见日志";
    }

    /// <summary>从 stderr 提取关键行（优先含 error/delegate/unsupported 等词的行，否则取最后几行）。</summary>
    public static string ExtractKeyStderr(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return "";

        var lines = stderr
            .Split('\n')
            .Select(l => l.Trim().TrimEnd('\r'))
            .Where(l => l.Length > 0)
            .ToList();
        if (lines.Count == 0) return "";

        string[] keywords =
        {
            "error", "exception", "delegate", "unsupported", "no such", "unable",
            "not supported", "failed", "warning", "missing",
        };
        var keyLines = lines
            .Where(l => keywords.Any(k => l.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0))
            .ToList();
        if (keyLines.Count == 0) keyLines = lines.Skip(Math.Max(0, lines.Count - 3)).ToList();

        var text = string.Join("；", keyLines.Take(3));
        return text.Length > 300 ? text.Substring(0, 300) + "…" : text;
    }
}
