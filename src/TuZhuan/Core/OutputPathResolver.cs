namespace TuZhuan.Core;

/// <summary>
/// 输出路径规划：
/// - 默认输出到“原图所在目录\Converted”，也可用自定义目录；
/// - 输出文件绝不覆盖原图；重名按配置自动加序号；
/// - “转换全部帧/页”且目标格式不支持多帧时，输出 name-%d.ext 序列。
/// </summary>
internal static class OutputPathResolver
{
    /// <summary>
    /// 支持把多帧写进单个文件的目标格式（其余格式的全部帧用序号序列输出）。
    /// ICO 由 IcoWriter 把多尺寸图标写进单个文件，同样不走 %d 序列。
    /// </summary>
    private static readonly string[] MultiFrameTargets = { "gif", "tif", "tiff", "ico" };

    /// <summary>有损（会用到 -quality）的输出扩展名。GM Windows 版常见输出里只有 JPG 与 WebP。</summary>
    private static readonly string[] LossyExt = { "jpg", "jpeg", "jpe", "jfif", "webp" };

    /// <summary>该输出格式是否适合应用质量参数。</summary>
    public static bool IsLossyTarget(string ext) =>
        LossyExt.Contains(ext.TrimStart('.').ToLowerInvariant());

    /// <summary>
    /// 该格式是否支持“按目标大小压缩”。
    /// 只有 JPG/WebP 的 quality 能单调影响体积；PNG 的 quality 是 zlib 档位，
    /// 拿它做二分没有意义（实测 q90 以上体积完全一致）。
    /// </summary>
    public static bool SupportsTargetSize(string ext) =>
        IsLossyTarget(ext);

    /// <summary>该格式是否有任何可用的压缩参数（界面据此禁用压缩设置）。</summary>
    public static bool HasCompressionKnobs(string ext)
    {
        var e = ext.TrimStart('.').ToLowerInvariant();
        return e is "jpg" or "jpeg" or "jpe" or "jfif" or "webp" or "png";
    }

    /// <summary>按配置取输出目录：自定义目录 或 原目录\Converted。</summary>
    public static string GetOutputDir(string inputPath, bool useCustom, string customDir)
    {
        if (useCustom && !string.IsNullOrWhiteSpace(customDir))
            return customDir.Trim();
        var dir = Path.GetDirectoryName(Path.GetFullPath(inputPath));
        return Path.Combine(dir ?? AppPaths.BaseDir, "Converted");
    }

    /// <summary>
    /// 解析最终输出文件完整路径。
    /// 规则：
    /// 1) 输出 == 原图路径时强制改名（绝不覆盖原图）；
    /// 2) autoNumber 开启：目标已存在则依次尝试 name (1).ext、name (2).ext…；
    /// 3) autoNumber 关闭：允许覆盖历史输出文件（但仍不覆盖原图）；
    /// 4) reserved 不为空时把“本批已占用的输出名”也视为冲突，
    ///    避免自定义输出目录下不同来源的同名文件互相覆盖（C2）。
    /// </summary>
    public static string ResolveFile(
        string outputDir, string inputPath, string ext, bool keepName, bool autoNumber,
        ISet<string>? reserved = null)
    {
        Directory.CreateDirectory(outputDir);
        ext = ext.TrimStart('.').ToLowerInvariant();

        var inputFull = Path.GetFullPath(inputPath);
        var baseName = keepName
            ? Path.GetFileNameWithoutExtension(inputPath)
            : DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "output";

        var candidate = Path.Combine(outputDir, baseName + "." + ext);
        var i = 0;
        while (true)
        {
            var isOriginal = PathEquals(candidate, inputFull);
            var takenByBatch = reserved != null && reserved.Contains(candidate);
            if (isOriginal)
            {
                // 永不覆盖原图 → 强制加序号
            }
            else if (takenByBatch)
            {
                // 本批已占用（自定义目录 + 同名不同源）→ 强制加序号，绝不静默覆盖
            }
            else if (autoNumber)
            {
                if (!File.Exists(candidate)) break; // 找到可用名称
            }
            else
            {
                break; // 不自动编号：允许覆盖历史输出（原图除外）
            }

            i++;
            if (i > 9999) break; // 安全阀
            candidate = Path.Combine(outputDir, $"{baseName} ({i}).{ext}");
        }

        return candidate;
    }

    /// <summary>“全部帧/页”且目标格式不支持多帧时使用序号序列。</summary>
    public static bool UsesSequence(string ext, bool allFrames) =>
        allFrames && !MultiFrameTargets.Contains(ext.TrimStart('.').ToLowerInvariant());

    /// <summary>把最终输出名转成 gm 的 %d 序列模式，如 name-%d.png。</summary>
    public static string SequencePattern(string finalOutput)
    {
        var dir = Path.GetDirectoryName(finalOutput) ?? "";
        var name = Path.GetFileNameWithoutExtension(finalOutput);
        var ext = Path.GetExtension(finalOutput);
        return Path.Combine(dir, name + "-%d" + ext);
    }

    /// <summary>
    /// 找出序列模式下实际写出的编号文件（前缀 + 纯数字 + 后缀）。
    /// 供“成功校验”“单帧提升”“失败清理”共用，避免三处各写一遍扫描逻辑。
    /// </summary>
    public static List<string> ExistingSequenceFiles(string sequencePattern)
    {
        var result = new List<string>();
        try
        {
            if (!sequencePattern.Contains("%d")) return result;

            var dir = Path.GetDirectoryName(sequencePattern) ?? "";
            var fileName = Path.GetFileName(sequencePattern);
            var star = fileName.IndexOf("%d", StringComparison.Ordinal);
            var prefix = fileName.Substring(0, star);
            var suffix = fileName.Substring(star + 2);
            if (!Directory.Exists(dir)) return result;

            foreach (var f in Directory.GetFiles(dir))
            {
                var n = Path.GetFileName(f);
                if (!n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (!n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
                if (n.Length <= prefix.Length + suffix.Length) continue;
                var middle = n.Substring(prefix.Length, n.Length - prefix.Length - suffix.Length);
                if (middle.Length > 0 && middle.All(char.IsDigit)) result.Add(f);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("扫描帧序列文件失败：" + ex.Message);
        }
        return result;
    }

    /// <summary>
    /// 序列输出后处理：若实际只产生了单个编号帧（单帧输入开了“全部帧”），
    /// 把 name-0.ext（或任意单个编号文件）提升为 name.ext，避免莫名其妙的序号后缀。
    /// 多帧（序列中编号文件不止一个）时绝不移动。
    /// </summary>
    public static void TryPromoteSingleFrame(string sequencePattern, string finalOutput)
    {
        try
        {
            if (!sequencePattern.Contains("%d")) return;
            if (File.Exists(finalOutput)) return;

            var numbered = ExistingSequenceFiles(sequencePattern);
            if (numbered.Count == 1) // 只有一帧 → 提升为最终文件名
                File.Move(numbered[0], finalOutput);
        }
        catch (Exception ex)
        {
            Logger.Warn("帧序列文件重命名失败：" + ex.Message);
        }
    }

    private static bool PathEquals(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
