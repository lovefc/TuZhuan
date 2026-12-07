using System.Text;
using System.Text.RegularExpressions;

namespace TuZhuan.Core;

/// <summary>
/// 程序配置。保存在程序同目录 config.json（绝不写注册表；只有右键菜单脚本写 HKCU）。
/// 字段名与属性名一致（PascalCase）。JSON 读写为手写实现：
/// net48 无 System.Text.Json，且不引入任何第三方序列化库（零 NuGet）。
/// </summary>
internal sealed class AppConfig
{
    /// <summary>输出格式扩展名（如 png、jpg；也可能是“其他”里选择的任意可写格式）。</summary>
    public string OutputFormat { get; set; } = "png";

    /// <summary>输出质量 1-100，仅对 JPG/WebP 等有损格式生效。</summary>
    public int Quality { get; set; } = 85;

    /// <summary>压缩模式：none（不压缩）/ quality（按质量）/ targetsize（按目标大小）。</summary>
    public string CompressMode { get; set; } = "none";

    /// <summary>按目标大小压缩时的目标字节数（0 = 未设置）。仅 JPG/WebP 有效。</summary>
    public int TargetSizeBytes { get; set; }

    /// <summary>按目标大小压缩时允许的最低质量（低于它就不再降质量）。</summary>
    public int TargetSizeMinQuality { get; set; } = 40;

    /// <summary>目标大小达不到时是否允许降低分辨率再试。</summary>
    public bool TargetSizeAllowResize { get; set; }

    /// <summary>压缩后比原图还大时丢弃输出（只保留更小的结果）。仅压缩模式生效。</summary>
    public bool KeepSmallerOnly { get; set; } = true;

    /// <summary>JPG 色度采样：420（默认，体积小）或 444（高保真，体积大）。</summary>
    public string JpegChromaSubsampling { get; set; } = "420";

    /// <summary>WebP 是否使用慢速高质量编码（method=6，同质量体积约小 11%~18%）。</summary>
    public bool WebpSlowMethod { get; set; }

    /// <summary>PNG 是否固定使用最高压缩档（zlib 最高级，无损、仅影响体积）。</summary>
    public bool PngMaxCompression { get; set; } = true;

    /// <summary>是否使用自定义输出目录；false = 原图所在目录下的 Converted 子文件夹。</summary>
    public bool UseCustomOutputDir { get; set; }

    public string CustomOutputDir { get; set; } = "";

    /// <summary>输出文件保持原文件名（仅换扩展名）。</summary>
    public bool KeepOriginalFileName { get; set; } = true;

    /// <summary>输出重名时自动加序号 (1)、(2)…（无论开关如何，都绝不覆盖原图）。</summary>
    public bool AutoNumberOnConflict { get; set; } = true;

    /// <summary>保留 EXIF 等元数据；取消勾选时给 gm 加 -strip。</summary>
    public bool KeepExif { get; set; } = true;

    /// <summary>动画/多页文件：false=默认仅第一帧/第一页；true=转换全部帧/页。</summary>
    public bool ConvertAllFrames { get; set; }

    /// <summary>缩放模式：none / width / height / maxedge。</summary>
    public string ResizeMode { get; set; } = "none";

    /// <summary>缩放像素值（按宽=宽、按高=高、最长边=最长边）。</summary>
    public int ResizeValue { get; set; }

    /// <summary>并发数（同时运行的 gm 进程数）。默认按 CPU 核数取，压缩模式收益明显。</summary>
    public int Concurrency { get; set; } = DefaultConcurrency();

    /// <summary>单文件转换超时（秒），默认 120。</summary>
    public int TimeoutSeconds { get; set; } = 120;

    /// <summary>列表视图偏好：true=缩略图，false=详情列表。默认详情列表。</summary>
    public bool ThumbView { get; set; }

    /// <summary>右键“快速转换”是否启用（默认启用；关闭后右键只保留“打开面板”）。</summary>
    public bool QuickConvertEnabled { get; set; } = true;

    /// <summary>右键“快速转换”的目标格式扩展名（默认 png）。</summary>
    public string QuickConvertFormat { get; set; } = "png";

    /// <summary>读取配置；任何异常都回退到默认值（程序目录不可读时不崩溃）。</summary>
    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(AppPaths.ConfigFile))
            {
                var json = File.ReadAllText(AppPaths.ConfigFile, Encoding.UTF8);
                var cfg = Parse(json);
                if (cfg != null)
                {
                    cfg.Normalize();
                    return cfg;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("读取 config.json 失败，使用默认配置：" + ex.Message);
        }

        return new AppConfig();
    }

    /// <summary>保存配置到程序同目录；失败只记日志。</summary>
    public void Save()
    {
        try
        {
            Normalize();
            File.WriteAllText(AppPaths.ConfigFile, ToJson(), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Logger.Warn("写入 config.json 失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 从 JSON 文本解析。只提取本配置认识的键；未知键/缺键一律保留默认值，
    /// 因此手改配置文件（或旧版本配置）都不会导致加载失败。
    /// </summary>
    private static AppConfig? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        var cfg = new AppConfig
        {
            OutputFormat = ReadString(json, "OutputFormat") ?? cfg_OutputFormatDefault,
            Quality = ReadInt(json, "Quality") ?? 85,
            CompressMode = ReadString(json, "CompressMode") ?? "none",
            TargetSizeBytes = ReadInt(json, "TargetSizeBytes") ?? 0,
            TargetSizeMinQuality = ReadInt(json, "TargetSizeMinQuality") ?? 40,
            TargetSizeAllowResize = ReadBool(json, "TargetSizeAllowResize") ?? false,
            KeepSmallerOnly = ReadBool(json, "KeepSmallerOnly") ?? true,
            JpegChromaSubsampling = ReadString(json, "JpegChromaSubsampling") ?? "420",
            WebpSlowMethod = ReadBool(json, "WebpSlowMethod") ?? false,
            PngMaxCompression = ReadBool(json, "PngMaxCompression") ?? true,
            UseCustomOutputDir = ReadBool(json, "UseCustomOutputDir") ?? false,
            CustomOutputDir = ReadString(json, "CustomOutputDir") ?? "",
            KeepOriginalFileName = ReadBool(json, "KeepOriginalFileName") ?? true,
            AutoNumberOnConflict = ReadBool(json, "AutoNumberOnConflict") ?? true,
            KeepExif = ReadBool(json, "KeepExif") ?? true,
            ConvertAllFrames = ReadBool(json, "ConvertAllFrames") ?? false,
            ResizeMode = ReadString(json, "ResizeMode") ?? "none",
            ResizeValue = ReadInt(json, "ResizeValue") ?? 0,
            Concurrency = ReadInt(json, "Concurrency") ?? DefaultConcurrency(),
            TimeoutSeconds = ReadInt(json, "TimeoutSeconds") ?? 120,
            ThumbView = ReadBool(json, "ThumbView") ?? false,
            QuickConvertEnabled = ReadBool(json, "QuickConvertEnabled") ?? true,
            QuickConvertFormat = ReadString(json, "QuickConvertFormat") ?? "png",
        };
        return cfg;
    }

    private const string cfg_OutputFormatDefault = "png";

    /// <summary>
    /// 默认并发数：图片编解码是 CPU 密集型，单进程只吃一个核。
    /// 取 核数-1（上限 4、下限 2）：留一个核给界面，机械硬盘/杀软扫描时不至于互相拖慢。
    /// </summary>
    private static int DefaultConcurrency()
        => Math.Min(4, Math.Max(2, Environment.ProcessorCount - 1));

    /// <summary>"Key": "value"（字符串值，支持转义）。</summary>
    private static string? ReadString(string json, string key)
    {
        var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.Singleline);
        return m.Success ? Unescape(m.Groups[1].Value) : null;
    }

    /// <summary>"Key": 123</summary>
    private static int? ReadInt(string json, string key)
    {
        var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*(-?\\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out var v) ? v : null;
    }

    /// <summary>"Key": true / false</summary>
    private static bool? ReadBool(string json, string key)
    {
        var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*(true|false)", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        return string.Equals(m.Groups[1].Value, "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>序列化为带缩进的 JSON（字段顺序固定，便于 diff / 手改）。</summary>
    private string ToJson()
    {
        var sb = new StringBuilder();
        sb.AppendLine("{");
        sb.AppendLine("  \"OutputFormat\": \"" + Escape(OutputFormat) + "\",");
        sb.AppendLine("  \"Quality\": " + Quality + ",");
        sb.AppendLine("  \"CompressMode\": \"" + Escape(CompressMode) + "\",");
        sb.AppendLine("  \"TargetSizeBytes\": " + TargetSizeBytes + ",");
        sb.AppendLine("  \"TargetSizeMinQuality\": " + TargetSizeMinQuality + ",");
        sb.AppendLine("  \"TargetSizeAllowResize\": " + (TargetSizeAllowResize ? "true" : "false") + ",");
        sb.AppendLine("  \"KeepSmallerOnly\": " + (KeepSmallerOnly ? "true" : "false") + ",");
        sb.AppendLine("  \"JpegChromaSubsampling\": \"" + Escape(JpegChromaSubsampling) + "\",");
        sb.AppendLine("  \"WebpSlowMethod\": " + (WebpSlowMethod ? "true" : "false") + ",");
        sb.AppendLine("  \"PngMaxCompression\": " + (PngMaxCompression ? "true" : "false") + ",");
        sb.AppendLine("  \"UseCustomOutputDir\": " + (UseCustomOutputDir ? "true" : "false") + ",");
        sb.AppendLine("  \"CustomOutputDir\": \"" + Escape(CustomOutputDir) + "\",");
        sb.AppendLine("  \"KeepOriginalFileName\": " + (KeepOriginalFileName ? "true" : "false") + ",");
        sb.AppendLine("  \"AutoNumberOnConflict\": " + (AutoNumberOnConflict ? "true" : "false") + ",");
        sb.AppendLine("  \"KeepExif\": " + (KeepExif ? "true" : "false") + ",");
        sb.AppendLine("  \"ConvertAllFrames\": " + (ConvertAllFrames ? "true" : "false") + ",");
        sb.AppendLine("  \"ResizeMode\": \"" + Escape(ResizeMode) + "\",");
        sb.AppendLine("  \"ResizeValue\": " + ResizeValue + ",");
        sb.AppendLine("  \"Concurrency\": " + Concurrency + ",");
        sb.AppendLine("  \"TimeoutSeconds\": " + TimeoutSeconds + ",");
        sb.AppendLine("  \"ThumbView\": " + (ThumbView ? "true" : "false") + ",");
        sb.AppendLine("  \"QuickConvertEnabled\": " + (QuickConvertEnabled ? "true" : "false") + ",");
        sb.AppendLine("  \"QuickConvertFormat\": \"" + Escape(QuickConvertFormat) + "\"");
        sb.Append("}");
        return sb.ToString();
    }

    /// <summary>JSON 字符串转义（Windows 路径的反斜杠是重点）。</summary>
    private static string Escape(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length + 8);
        foreach (var c in s)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>反转义（只处理本配置可能出现的序列）。</summary>
    private static string Unescape(string s)
    {
        if (s.IndexOf('\\') < 0) return s;
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] != '\\' || i + 1 >= s.Length) { sb.Append(s[i]); continue; }
            i++;
            switch (s[i])
            {
                case '\\': sb.Append('\\'); break;
                case '"': sb.Append('"'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'u' when i + 4 < s.Length &&
                              int.TryParse(s.Substring(i + 1, 4), System.Globalization.NumberStyles.HexNumber, null, out var code):
                    sb.Append((char)code);
                    i += 4;
                    break;
                default: sb.Append(s[i]); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>越界/非法值修正，保证任何来源的配置都安全可用。</summary>
    private void Normalize()
    {
        if (string.IsNullOrWhiteSpace(OutputFormat)) OutputFormat = "png";
        OutputFormat = OutputFormat.Trim().TrimStart('.').ToLowerInvariant();

        Quality = Math.Min(Math.Max(Quality, 1), 100);
        Concurrency = Math.Min(Math.Max(Concurrency, 1), 16);
        TimeoutSeconds = Math.Min(Math.Max(TimeoutSeconds, 10), 3600);
        if (ResizeValue < 0) ResizeValue = 0;
        if (ResizeValue > 20000) ResizeValue = 20000;
        if (ResizeMode == "none") ResizeValue = 0; // 不缩放时不留无意义的脏值

        CompressMode = CompressMode switch
        {
            "quality" => "quality",
            "targetsize" => "targetsize",
            _ => "none",
        };
        // 目标大小：0 ~ 1 GB；小于 1 KB 视为未设置
        if (TargetSizeBytes < 1024) TargetSizeBytes = 0;
        if (TargetSizeBytes > 1024 * 1024 * 1024) TargetSizeBytes = 0;
        TargetSizeMinQuality = Math.Min(Math.Max(TargetSizeMinQuality, 1), 95);

        JpegChromaSubsampling = string.Equals(JpegChromaSubsampling, "444", StringComparison.OrdinalIgnoreCase)
            ? "444"
            : "420";

        ResizeMode = ResizeMode switch
        {
            "width" or "height" or "maxedge" => ResizeMode,
            _ => "none",
        };

        CustomOutputDir ??= "";

        if (string.IsNullOrWhiteSpace(QuickConvertFormat)) QuickConvertFormat = "png";
        QuickConvertFormat = QuickConvertFormat.Trim().TrimStart('.').ToLowerInvariant();
    }
}
