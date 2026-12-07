using System.Runtime.InteropServices;

namespace TuZhuan.Core;

/// <summary>
/// 右键“快速转换”的无界面执行器：
/// - 读取 config.json 里的 QuickConvertEnabled / QuickConvertFormat；
/// - 输出到原文件所在目录，保持主文件名、只换后缀；
/// - 重名自动加 (1)(2)…，绝不覆盖原图或已有文件；
/// - 输入已是目标格式则跳过；
/// - 默认只转第一帧/第一页，保证“同名单文件”；
/// - 成功静默（写日志），失败弹一次汇总框；
/// - 不创建 MainForm、不参与单实例管道，主程序在运行时也能独立工作。
///
/// 多个文件被资源管理器分别启动时，用命名信号量把同时运行的转换进程限制在 4 个，
/// 避免一次选中几十张图时开出一大堆 gm 进程。
/// </summary>
internal static class QuickConvertRunner
{
    private const string ThrottleName = "Local\\TuZhuan.QuickConvert.Throttle";
    private const int MaxParallel = 4;

    /// <summary>执行一次快速转换。返回进程退出码：0 正常 / 1 有失败或文件不存在 / 2 缺少 gm。</summary>
    public static int Run(IReadOnlyList<string> files, bool interactive = true)
    {
        var cfg = AppConfig.Load();
        var ext = (string.IsNullOrWhiteSpace(cfg.QuickConvertFormat) ? "png" : cfg.QuickConvertFormat)
            .TrimStart('.').ToLowerInvariant();

        // 压缩模式（含“只压缩不改格式”）：此时目标格式等于源格式也要处理，
        // 否则右键压缩 JPG 会被“已是目标格式”直接跳过，等于功能失效。
        var compression = BuildCompression(cfg);
        var compressSameFormat = compression.Enabled;

        var gm = GmRunner.FindGm();
        if (gm == null)
        {
            if (interactive)
            {
                MessageBox.Show(
                    "转换组件缺失或不完整，无法快速转换。\n\n" +
                    "请重新解压完整的「图转」程序包，确保 TuZhuan.exe 所在目录内容完整。",
                    "图转 - 快速转换", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            Logger.Error("快捷转换失败：转换组件未就绪（" + AppPaths.GmExe + "）");
            return 2;
        }

        if (files == null || files.Count == 0) return 0;

        var jobs = new List<ConversionJob>();
        var skipped = new List<string>();   // 已经是目标格式
        var missing = new List<string>();   // 文件不存在/不可访问

        foreach (var raw in files)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string full;
            try { full = Path.GetFullPath(raw); }
            catch { missing.Add(raw); continue; }

            if (!File.Exists(full)) { missing.Add(raw); continue; }

            var inExt = Path.GetExtension(full).TrimStart('.').ToLowerInvariant();
            if (inExt == ext && !compressSameFormat)
            {
                skipped.Add(Path.GetFileName(full));
                continue;
            }

            var dir = Path.GetDirectoryName(full) ?? AppPaths.BaseDir;
            // 复用统一的重名规则；快速转换强制自动序号，连历史输出也不覆盖。
            var final = OutputPathResolver.ResolveFile(
                dir, full, ext, keepName: true, autoNumber: true);

            long size = 0;
            try { size = new FileInfo(full).Length; } catch { /* 读不到就按 0 处理 */ }

            jobs.Add(new ConversionJob
            {
                InputPath = full,
                OutputPath = final,
                SequencePattern = null, // 快速转换始终“同名不同后缀”单文件
                InputBytes = size,
            });
        }

        Logger.Info($"快捷转换：目标 {ext}，收到 {files.Count} 个，待转 {jobs.Count}，" +
                    $"跳过 {skipped.Count}，缺失 {missing.Count}");

        if (jobs.Count == 0)
        {
            LogNothingToDo(ext, skipped, missing);
            return missing.Count > 0 ? 1 : 0;
        }

        // 跨进程限流：最多 4 个快捷转换进程同时跑 gm。
        Semaphore? gate = null;
        var entered = false;
        try
        {
            try
            {
                gate = new Semaphore(MaxParallel, MaxParallel, ThrottleName);
                entered = gate.WaitOne(TimeSpan.FromMinutes(5));
                if (!entered) Logger.Warn("快捷转换等待并发闸门超时，继续执行");
            }
            catch (Exception ex)
            {
                Logger.Warn("快捷转换并发闸门不可用，继续执行：" + ex.Message);
            }

            var options = new ConversionOptions(
                GmPath: gm,
                Quality: cfg.Quality,
                KeepExif: cfg.KeepExif,
                AllFrames: false, // 保证输出仍是“同名单文件”
                ResizeMode: cfg.ResizeMode,
                ResizeValue: cfg.ResizeValue,
                Concurrency: Math.Min(Math.Max(cfg.Concurrency, 1), MaxParallel),
                TimeoutSeconds: cfg.TimeoutSeconds,
                Compression: compression);

            var service = new ConversionService();
            var summary = service.RunAsync(jobs, options, CancellationToken.None)
                .GetAwaiter().GetResult();

            // 通知资源管理器刷新，让新文件立即可见
            foreach (var job in jobs)
            {
                if (job.Status == "成功" && File.Exists(job.OutputPath))
                    NotifyShellCreated(job.OutputPath);
            }

            if (interactive)
                ShowSummary(summary, missing);

            return summary.Failed == 0 && missing.Count == 0 ? 0 : 1;
        }
        finally
        {
            if (entered)
            {
                try { gate!.Release(); } catch { /* 忽略 */ }
            }
            gate?.Dispose();
        }
    }

    // ---------------- 用户提示 ----------------

    /// <summary>把 config.json 的压缩设置翻译成转换选项（与主界面完全一致）。</summary>
    private static CompressionOptions BuildCompression(AppConfig cfg) => new(
        Mode: cfg.CompressMode,
        TargetBytes: cfg.TargetSizeBytes,
        MinQuality: cfg.TargetSizeMinQuality,
        AllowResize: cfg.TargetSizeAllowResize,
        KeepSmallerOnly: cfg.KeepSmallerOnly,
        ChromaSubsampling: cfg.JpegChromaSubsampling,
        WebpSlowMethod: cfg.WebpSlowMethod,
        PngMaxCompression: cfg.PngMaxCompression);

    /// <summary>
    /// 只在失败或文件缺失时弹一次汇总；其余保持静默（日志留痕）。
    /// 说明：资源管理器多选时每个文件各起一个进程，若把“已达标/原图更小/未达标”
    /// 也弹出来，选 50 张就是 50 个弹窗——这类软结果只写日志。
    /// </summary>
    private static void ShowSummary(ConversionSummary summary, List<string> missing)
    {
        var lines = new List<string>();

        if (summary.Failed > 0)
        {
            lines.Add($"转换失败 {summary.Failed} 项：");
            foreach (var reason in summary.FailureReasons.Take(6)) lines.Add("  · " + reason);
            if (summary.FailureReasons.Count > 6) lines.Add("  · …");
        }
        if (missing.Count > 0)
        {
            lines.Add($"文件不存在/无法访问 {missing.Count} 项：");
            foreach (var f in missing.Take(4)) lines.Add("  · " + f);
        }

        if (lines.Count == 0) return; // 全部成功（含压缩跳过/未达标）→ 静默

        if (summary.InputBytes > 0 && summary.OutputBytes > 0)
        {
            var pct = (1 - (double)summary.OutputBytes / summary.InputBytes) * 100;
            lines.Add("");
            lines.Add($"体积：{ConversionSummary.Fmt(summary.InputBytes)} → " +
                      $"{ConversionSummary.Fmt(summary.OutputBytes)}（{(pct >= 0 ? "-" : "+")}{Math.Abs(pct):0.#}%）");
        }

        lines.Add("");
        lines.Add("日志：" + AppPaths.LogsDir);
        MessageBox.Show(
            string.Join(Environment.NewLine, lines),
            "图转 - 快速转换", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    /// <summary>
    /// 一个文件都没得转（已是目标格式 / 文件不存在）时**不弹窗**，只写日志。
    /// 这类是“正常无事可做”，弹框纯打扰；真要排查去看 logs 就行。
    /// </summary>
    private static void LogNothingToDo(string ext, List<string> skipped, List<string> missing)
    {
        if (missing.Count > 0)
        {
            Logger.Warn("快捷转换：文件不存在或无法访问 " + missing.Count + " 个 —— " +
                        string.Join(" | ", missing.Take(8)));
        }
        if (skipped.Count > 0)
        {
            Logger.Info($"快捷转换：{skipped.Count} 个文件已经是 {FormatCatalog.ShortDisplayName(ext)} 格式，无需转换");
        }
    }

    // ---------------- 资源管理器刷新 ----------------

    private const int SHCNE_CREATE = 0x00000002;
    private const uint SHCNF_PATHW = 0x0005;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);

    private static void NotifyShellCreated(string path)
    {
        try { SHChangeNotify(SHCNE_CREATE, SHCNF_PATHW, path, IntPtr.Zero); }
        catch { /* 刷新失败不影响转换结果 */ }
    }
}
