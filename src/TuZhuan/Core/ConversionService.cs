using System.Collections.Concurrent;

namespace TuZhuan.Core;

/// <summary>单个文件的转换任务。</summary>
internal sealed class ConversionJob
{
    public string InputPath { get; init; } = "";

    /// <summary>最终输出文件路径（全部帧且目标支持多帧时即为它）。</summary>
    public string OutputPath { get; init; } = "";

    /// <summary>序号序列模式（name-%d.ext）；非序列输出为 null。</summary>
    public string? SequencePattern { get; init; }

    /// <summary>待转换 / 转换中 / 成功 / 失败 / 已停止 / 已跳过 / 未达标。</summary>
    public string Status { get; set; } = "待转换";

    /// <summary>失败原因或附加说明（含体积变化、未达标原因等）。</summary>
    public string? Message { get; set; }

    /// <summary>输入文件字节数（0 = 未知）。用于统计节省比例与“只保留更小的结果”。</summary>
    public long InputBytes { get; init; }

    /// <summary>输出文件字节数（0 = 未产出）。</summary>
    public long OutputBytes { get; set; }

    /// <summary>最终采用的质量值（按目标大小压缩时由迭代决定；0 = 不适用）。</summary>
    public int FinalQuality { get; set; }

    /// <summary>按目标大小压缩时实际试编的次数（日志与调参用）。</summary>
    public int Passes { get; set; }

    /// <summary>输入扩展名（失败归因用）。</summary>
    public string InputExt => Path.GetExtension(InputPath).TrimStart('.').ToLowerInvariant();

    /// <summary>输出扩展名。</summary>
    public string OutputExt => Path.GetExtension(OutputPath).TrimStart('.').ToLowerInvariant();
}

/// <summary>
/// 压缩选项（与格式转换在同一次 gm 调用里完成，不额外多一遍解码）。
/// 只有 Mode=targetsize 需要多遍试编：GraphicsMagick 没有 target-size 能力
/// （实测 webp:target-size / png:compression-level / jpeg:optimize-coding 全部被忽略）。
/// </summary>
internal sealed record CompressionOptions(
    string Mode,
    long TargetBytes,
    int MinQuality,
    bool AllowResize,
    bool KeepSmallerOnly,
    string ChromaSubsampling,
    bool WebpSlowMethod,
    bool PngMaxCompression)
{
    /// <summary>是否启用了压缩（none 时保持原来的纯转换行为）。</summary>
    public bool Enabled => !string.Equals(Mode, "none", StringComparison.OrdinalIgnoreCase);

    /// <summary>是否为“按目标大小”模式。</summary>
    public bool IsTargetSize =>
        string.Equals(Mode, "targetsize", StringComparison.OrdinalIgnoreCase) && TargetBytes > 0;
}

/// <summary>一次批量转换的全部选项（开始转换时从 UI 快照，运行中修改不影响本批）。</summary>
internal sealed record ConversionOptions(
    string GmPath,
    int Quality,
    bool KeepExif,
    bool AllFrames,
    string ResizeMode,
    int ResizeValue,
    int Concurrency,
    int TimeoutSeconds,
    CompressionOptions Compression);

/// <summary>批量转换统计。</summary>
internal sealed class ConversionSummary
{
    public int Success;
    public int Failed;
    public int Stopped;

    /// <summary>已跳过（原图已达标 / 压缩后反而更大）。</summary>
    public int Skipped;

    /// <summary>按目标大小压缩但未达标（已按最低质量输出，不算失败）。</summary>
    public int NotReached;

    /// <summary>输入总字节（成功与未达标的项）。</summary>
    public long InputBytes;

    /// <summary>输出总字节。</summary>
    public long OutputBytes;

    public readonly List<string> FailureReasons = new();

    public override string ToString()
    {
        var text = $"成功 {Success}，失败 {Failed}，停止 {Stopped}";
        if (Skipped > 0) text += $"，跳过 {Skipped}";
        if (NotReached > 0) text += $"，未达标 {NotReached}";
        if (InputBytes > 0 && OutputBytes > 0)
            text += $"，体积 {Fmt(InputBytes)} → {Fmt(OutputBytes)}";
        return text;
    }

    internal static string Fmt(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
        if (bytes < 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024.0).ToString("0.##") + " MB";
        return (bytes / 1024.0 / 1024.0 / 1024.0).ToString("0.##") + " GB";
    }
}

/// <summary>
/// 转换队列：固定 worker 数（= 并发数）从队列取任务调用 gm.exe，
/// 单文件失败不影响其他文件，支持整体停止，逐项回报状态。
/// 压缩与格式转换在同一次 gm 调用里完成；仅“按目标大小”模式会多遍试编。
/// </summary>
internal sealed class ConversionService
{
    /// <summary>目标大小模式最多试编次数（含首轮与缩放兜底），防止病态文件无限试。</summary>
    private const int MaxTargetAttempts = 8;

    /// <summary>单项状态变化（可能在线程池线程上触发，UI 侧自行封送）。</summary>
    public event Action<ConversionJob>? JobUpdated;

    public async Task<ConversionSummary> RunAsync(
        IReadOnlyList<ConversionJob> jobs, ConversionOptions opt, CancellationToken ct)
    {
        var summary = new ConversionSummary();
        var statLock = new object();
        var queue = new ConcurrentQueue<ConversionJob>(jobs);

        // 固定 worker 数：任务数恒等于并发数，不会为 1 万个文件创建 1 万个 Task
        var workerCount = Math.Max(1, Math.Min(opt.Concurrency, Math.Max(1, jobs.Count)));
        var workers = new Task[workerCount];
        for (var i = 0; i < workerCount; i++)
        {
            workers[i] = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && queue.TryDequeue(out var job))
                    await RunOneAsync(job, opt, ct, summary, statLock).ConfigureAwait(false);
            });
        }

        await Task.WhenAll(workers).ConfigureAwait(false);

        // 取消后队列里没轮到的任务统一标记“已停止”，保证计数完整
        while (queue.TryDequeue(out var rest)) MarkStopped(rest, summary, statLock);

        Logger.Info($"批量转换结束：{summary}（共 {jobs.Count} 项）");
        return summary;
    }

    private async Task RunOneAsync(
        ConversionJob job,
        ConversionOptions opt,
        CancellationToken ct,
        ConversionSummary summary,
        object statLock)
    {
        if (ct.IsCancellationRequested)
        {
            MarkStopped(job, summary, statLock);
            return;
        }

        // ICO：GM 无编码器，先转成临时 PNG，再由 IcoWriter 打包成多尺寸图标。
        // 临时目录走出 finally 清理，绝不落在程序目录/原图目录。
        string? icoTempDir = null;
        string? icoTempPng = null;
        var startedAt = DateTime.Now;

        try
        {
            job.Status = "转换中";
            job.Message = null;
            JobUpdated?.Invoke(job);
            Logger.Info($"开始转换：{job.InputPath} -> {(job.SequencePattern ?? job.OutputPath)}");

            var isIco = job.OutputExt.Equals("ico", StringComparison.OrdinalIgnoreCase);
            if (isIco)
            {
                icoTempDir = Path.Combine(Path.GetTempPath(), "tuzhuan-ico-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(icoTempDir);
                icoTempPng = Path.Combine(icoTempDir, "source.png");
            }

            // ICO 只取第一帧生成多尺寸图标（多帧语义不适用），其余格式按原配置
            var effectiveOpt = isIco ? opt with { AllFrames = false } : opt;
            var gmOutput = icoTempPng ?? job.SequencePattern ?? job.OutputPath;

            // “按目标大小”只对单文件的有损目标有意义：
            // 序列输出/ICO/无损格式退回单次编码（按质量模式的参数）。
            var canTarget = !isIco
                            && job.SequencePattern == null
                            && opt.Compression.IsTargetSize
                            && OutputPathResolver.SupportsTargetSize(job.OutputExt);

            if (canTarget)
            {
                await RunTargetSizeAsync(job, effectiveOpt, gmOutput, ct, summary, statLock)
                    .ConfigureAwait(false);
                return;
            }

            var arguments = BuildArguments(job, effectiveOpt, gmOutput);
            var result = await GmRunner.RunAsync(opt.GmPath, arguments, opt.TimeoutSeconds, ct)
                .ConfigureAwait(false);

            if (result.Canceled)
            {
                CleanupPartialOutputs(job, startedAt);
                MarkStopped(job, summary, statLock);
                return;
            }

            if (!result.Success)
            {
                CleanupPartialOutputs(job, startedAt);
                ApplyFailure(job, opt, result, summary, statLock);
                return;
            }

            // GM 缺编码器时可能“退出码 0 + stderr 警告 + 写成别的格式”，
            // 必须判为失败，绝不静默成功。
            var silentFailure = DetectSilentDelegateFailure(result.Stderr);
            if (silentFailure != null)
            {
                CleanupPartialOutputs(job, startedAt);
                ApplyFailure(job, opt, result, summary, statLock, silentFailure);
                return;
            }

            // ICO：把临时 PNG 打包成多尺寸图标，并确认文件确实写出
            if (isIco)
            {
                if (!File.Exists(icoTempPng))
                {
                    ApplyFailure(job, opt, result, summary, statLock, "图标源图生成失败：未写出临时 PNG");
                    return;
                }

                IcoWriter.Write(icoTempPng!, job.OutputPath);
            }
            else if (job.SequencePattern != null)
            {
                // 序列输出：只产生第 0 帧时提升为最终文件名
                OutputPathResolver.TryPromoteSingleFrame(job.SequencePattern, job.OutputPath);
            }

            // 统一校验“确实写出了非空文件”：退出码 0 不等于有输出
            // （磁盘满、被外部清理、引擎异常都可能留下空文件或干脆没有文件）。
            if (!VerifyOutput(job, out var producedBytes, out var verifyReason))
            {
                CleanupPartialOutputs(job, startedAt);
                ApplyFailure(job, opt, result, summary, statLock, verifyReason);
                return;
            }

            job.OutputBytes = producedBytes;
            job.FinalQuality = OutputPathResolver.IsLossyTarget(job.OutputExt)
                ? Clamp(opt.Quality, 1, 100)
                : 0;

            // 压缩模式下“只保留更小的结果”：避免用户点压缩反而得到更大的文件
            if (opt.Compression.Enabled && opt.Compression.KeepSmallerOnly && ShouldDropLarger(job, producedBytes, opt.Compression))
            {
                TryDelete(job.OutputPath);
                job.OutputBytes = 0;
                ApplySkipped(job,
                    $"原图已更小（{ConversionSummary.Fmt(job.InputBytes)} ≤ {ConversionSummary.Fmt(producedBytes)}），已丢弃输出",
                    summary, statLock);
                return;
            }

            ApplySuccess(job, opt, result.ElapsedMs, summary, statLock);
        }
        catch (Exception ex)
        {
            CleanupPartialOutputs(job, startedAt);
            job.Status = "失败";
            job.Message = "内部错误：" + ex.Message;
            Interlocked.Increment(ref summary.Failed);
            lock (statLock)
            {
                summary.FailureReasons.Add($"{Path.GetFileName(job.InputPath)} —— 内部错误：{ex.Message}");
            }
            JobUpdated?.Invoke(job);
            Logger.Error("转换任务内部异常：" + job.InputPath, ex);
        }
        finally
        {
            if (icoTempDir != null)
            {
                try { Directory.Delete(icoTempDir, true); } catch { /* 清理失败不影响转换结果 */ }
            }
        }
    }

    /// <summary>
    /// 按目标大小压缩（仅 JPG/WebP）：对 quality 做二分搜索，必要时降低分辨率兜底。
    /// 每轮都编到临时文件，命中目标才把“已接受”的副本落成最终文件，
    /// 中途取消/失败不会留下半成品。
    /// </summary>
    private async Task RunTargetSizeAsync(
        ConversionJob job,
        ConversionOptions opt,
        string gmOutput,
        CancellationToken ct,
        ConversionSummary summary,
        object statLock)
    {
        var comp = opt.Compression;
        var target = comp.TargetBytes;
        var minQ = Clamp(comp.MinQuality, 1, 95);
        var dir = Path.GetDirectoryName(gmOutput) ?? AppPaths.BaseDir;
        var tag = Guid.NewGuid().ToString("N").Substring(0, 8);
        var stem = Path.GetFileNameWithoutExtension(gmOutput);
        var ext = Path.GetExtension(gmOutput);
        var tempFile = Path.Combine(dir, $"{stem}.tuzhuan-{tag}{ext}");
        var acceptedFile = Path.Combine(dir, $"{stem}.tuzhuan-{tag}.ok{ext}");

        var attempts = 0;
        var acceptedQ = -1;
        var acceptedSize = 0L;
        var inputBytes = job.InputBytes > 0 ? job.InputBytes : TryFileLength(job.InputPath);
        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            // 已经小于目标：不动原图、不产出文件
            if (inputBytes > 0 && inputBytes <= target)
            {
                ApplySkipped(job,
                    $"已达标（{ConversionSummary.Fmt(inputBytes)} ≤ 目标 {ConversionSummary.Fmt(target)}）",
                    summary, statLock);
                return;
            }

            // 首轮：q=85
            var first = await EncodeAsync(85).ConfigureAwait(false);
            if (first.Canceled) { MarkStopped(job, summary, statLock); return; }
            if (!first.Success) { ApplyFailure(job, opt, first, summary, statLock); return; }

            var size = TryFileLength(tempFile);
            if (size <= target)
            {
                Accept(85, size);
                // 向上试探一次：还有余量就提质量，避免“能更大却压太狠”
                var higher = Math.Min(95, 85 + 10);
                if (attempts < MaxTargetAttempts)
                {
                    var up = await EncodeAsync(higher).ConfigureAwait(false);
                    if (up.Canceled) { MarkStopped(job, summary, statLock); return; }
                    if (up.Success)
                    {
                        var upSize = TryFileLength(tempFile);
                        if (upSize <= target) Accept(higher, upSize);
                    }
                }
            }
            else
            {
                // 先探底：最低质量都超标，二分再多次也没用，直接交给缩放兜底
                var floor = await EncodeAsync(minQ).ConfigureAwait(false);
                if (floor.Canceled) { MarkStopped(job, summary, statLock); return; }
                if (!floor.Success) { ApplyFailure(job, opt, floor, summary, statLock); return; }

                var floorSize = TryFileLength(tempFile);
                Accept(minQ, floorSize); // 先记下“目前能压到的最小结果”

                if (floorSize <= target)
                {
                    // 二分：找“仍不超过目标”的最大质量
                    var lo = minQ + 1;
                    var hi = 84;
                    while (lo <= hi && attempts < MaxTargetAttempts)
                    {
                        var mid = (lo + hi) / 2;
                        var r = await EncodeAsync(mid).ConfigureAwait(false);
                        if (r.Canceled) { MarkStopped(job, summary, statLock); return; }
                        if (!r.Success) { ApplyFailure(job, opt, r, summary, statLock); return; }

                        var midSize = TryFileLength(tempFile);
                        if (midSize <= target)
                        {
                            Accept(mid, midSize);
                            lo = mid + 1;
                        }
                        else
                        {
                            hi = mid - 1;
                        }
                    }
                }
                else
                {
                    Logger.Info($"目标大小：最低质量 {minQ} 仍有 {ConversionSummary.Fmt(floorSize)}，跳过二分，尝试降分辨率");
                }
            }

            if (acceptedQ < 0 || !File.Exists(acceptedFile))
            {
                ApplyFailure(job, opt,
                    new GmRunResult(false, false, false, 0, "", "未能产出可用输出", 0),
                    summary, statLock, "压缩未产出可用文件");
                return;
            }

            // 仍超标：允许降分辨率时按面积比例逐级缩，最多 3 次，取最接近目标的可用结果
            if (acceptedSize > target && comp.AllowResize)
            {
                var q = acceptedQ > 0 ? acceptedQ : minQ;
                var pct = Clamp((int)Math.Round(Math.Sqrt((double)target / acceptedSize) * 100), 5, 95);

                for (var round = 0; round < 3 && acceptedSize > target && pct >= 5; round++)
                {
                    attempts++;
                    var args = BuildArguments(job, opt, tempFile, q, pct);
                    var r = await GmRunner.RunAsync(opt.GmPath, args, opt.TimeoutSeconds, ct).ConfigureAwait(false);
                    if (r.Canceled) { MarkStopped(job, summary, statLock); return; }

                    if (!r.Success)
                    {
                        Logger.Warn($"目标大小：{pct}% 分辨率重编失败，保留当前结果");
                        break;
                    }

                    var resized = TryFileLength(tempFile);
                    Logger.Info($"目标大小：按 {pct}% 分辨率重编，结果 {ConversionSummary.Fmt(resized)}");
                    if (resized <= 0) break;

                    if (resized < acceptedSize) Accept(q, resized); // 至少更接近目标
                    if (resized <= target) break;

                    // 还没达标：按剩余比例继续缩（面积近似线性，再留 10% 余量）
                    var next = (int)Math.Floor(pct * Math.Sqrt((double)target / resized) * 0.9);
                    if (next >= pct) next = pct - 10;
                    pct = Clamp(next, 5, pct - 1);
                }
            }

            // 落最终文件
            if (File.Exists(job.OutputPath)) TryDelete(job.OutputPath);
            File.Move(acceptedFile, job.OutputPath);

            job.OutputBytes = acceptedSize;
            job.FinalQuality = acceptedQ;
            job.Passes = attempts;

            // 只保留更小的结果：压缩后反而更大就丢弃
            if (comp.KeepSmallerOnly && ShouldDropLarger(job, acceptedSize, comp))
            {
                TryDelete(job.OutputPath);
                job.OutputBytes = 0;
                ApplySkipped(job,
                    $"原图已更小（{ConversionSummary.Fmt(job.InputBytes)} ≤ {ConversionSummary.Fmt(acceptedSize)}），已丢弃输出",
                    summary, statLock);
                return;
            }

            if (acceptedSize <= target)
            {
                ApplySuccess(job, opt, sw.ElapsedMilliseconds, summary, statLock);
            }
            else
            {
                job.Status = "未达标";
                job.Message = $"目标 {ConversionSummary.Fmt(target)} 未达成，已按最低质量输出 {ConversionSummary.Fmt(acceptedSize)}";
                Interlocked.Increment(ref summary.NotReached);
                lock (statLock)
                {
                    summary.InputBytes += job.InputBytes;
                    summary.OutputBytes += acceptedSize;
                }
                JobUpdated?.Invoke(job);
                Logger.Warn($"目标大小未达成：{job.InputPath} | 目标 {target} B，实际 {acceptedSize} B（q={acceptedQ}，{attempts} 次）");
            }
        }
        finally
        {
            TryDelete(tempFile);
            TryDelete(acceptedFile);
        }

        void Accept(int q, long size)
        {
            if (size <= 0) return;
            acceptedQ = q;
            acceptedSize = size;
            try { File.Copy(tempFile, acceptedFile, overwrite: true); } catch { /* 副本失败时保留上一份 */ }
        }

        Task<GmRunResult> EncodeAsync(int q)
        {
            attempts++;
            var args = BuildArguments(job, opt, tempFile, q);
            Logger.Info($"目标大小试编 #{attempts}：q={q} -> {job.OutputPath}");
            return GmRunner.RunAsync(opt.GmPath, args, opt.TimeoutSeconds, ct);
        }
    }

    /// <summary>成功落库：统计 + 状态 + 日志（含体积变化）。</summary>
    private void ApplySuccess(
        ConversionJob job, ConversionOptions opt, long elapsedMs, ConversionSummary summary, object statLock)
    {
        job.Status = "成功";
        var delta = SizeDeltaText(job.InputBytes, job.OutputBytes);
        job.Message = delta;
        Interlocked.Increment(ref summary.Success);
        lock (statLock)
        {
            summary.InputBytes += job.InputBytes;
            summary.OutputBytes += job.OutputBytes;
        }
        JobUpdated?.Invoke(job);
        Logger.Info($"转换成功（{elapsedMs} ms{(job.Passes > 0 ? $"，{job.Passes} 次试编，q={job.FinalQuality}" : "")}）：" +
                    $"{job.InputPath} -> {job.OutputPath}{delta}");
    }

    private void ApplySkipped(ConversionJob job, string reason, ConversionSummary summary, object statLock)
    {
        job.Status = "已跳过";
        job.Message = reason;
        Interlocked.Increment(ref summary.Skipped);
        JobUpdated?.Invoke(job);
        Logger.Info($"已跳过：{job.InputPath} | {reason}");
    }

    private void ApplyFailure(
        ConversionJob job,
        ConversionOptions opt,
        GmRunResult result,
        ConversionSummary summary,
        object statLock,
        string? reasonOverride = null)
    {
        var reason = reasonOverride ?? FormatCatalog.FriendlyError(job.InputExt, job.OutputExt, result);
        if (result.TimedOut) reason = $"转换超时（超过 {opt.TimeoutSeconds} 秒）已终止";

        job.Status = "失败";
        job.Message = reason;
        job.OutputBytes = 0;
        Interlocked.Increment(ref summary.Failed);
        lock (statLock)
        {
            summary.FailureReasons.Add($"{Path.GetFileName(job.InputPath)} —— {reason}");
        }
        JobUpdated?.Invoke(job);
        Logger.Error(
            $"转换失败（退出码 {result.ExitCode}，{result.ElapsedMs} ms）：{job.InputPath} | {reason} | " +
            $"stderr: {FormatCatalog.ExtractKeyStderr(result.Stderr)}");
    }

    /// <summary>成功判定的一部分：输出文件必须存在且非空（序列模式看编号文件）。</summary>
    private static bool VerifyOutput(ConversionJob job, out long bytes, out string reason)
    {
        bytes = 0;
        reason = "";

        if (job.SequencePattern != null)
        {
            var files = OutputPathResolver.ExistingSequenceFiles(job.SequencePattern);
            if (files.Count == 0)
            {
                reason = "未写出任何帧文件（输出为空）";
                return false;
            }
            foreach (var f in files) bytes += TryFileLength(f);
            if (bytes <= 0)
            {
                reason = "输出帧文件为空";
                return false;
            }
            return true;
        }

        if (!File.Exists(job.OutputPath))
        {
            reason = "未写出输出文件（转换组件返回成功但目标文件不存在）";
            return false;
        }

        bytes = TryFileLength(job.OutputPath);
        if (bytes <= 0)
        {
            reason = "输出文件为空（磁盘空间不足或被其他程序占用）";
            return false;
        }
        return true;
    }

    /// <summary>
    /// 压缩模式下“输出不比原图小”就该丢弃。
    /// 只在“同格式重压缩”或“按目标大小”时判断：PNG→JPG 这种换格式转换的目的是兼容性，
    /// 体积变大也要保留结果，不能把用户的文件吞掉。
    /// </summary>
    private static bool ShouldDropLarger(ConversionJob job, long outputBytes, CompressionOptions comp)
    {
        if (job.SequencePattern != null) return false;
        if (job.InputBytes <= 0 || outputBytes <= 0) return false;
        if (outputBytes < job.InputBytes) return false;
        return comp.IsTargetSize || SameFormatFamily(job.InputExt, job.OutputExt);
    }

    /// <summary>jpg/jpeg/jpe/jfif 视为同一格式族；tif/tiff 同理。</summary>
    private static bool SameFormatFamily(string a, string b)
    {
        static string Norm(string e) => e.TrimStart('.').ToLowerInvariant() switch
        {
            "jpeg" or "jpe" or "jfif" => "jpg",
            "tif" => "tiff",
            _ => e.TrimStart('.').ToLowerInvariant(),
        };
        return string.Equals(Norm(a), Norm(b), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>失败/停止后清理本次可能写出的半成品（只删本次新写的，避免误删历史输出）。</summary>
    private static void CleanupPartialOutputs(ConversionJob job, DateTime startedAt)
    {
        try
        {
            if (job.SequencePattern != null)
            {
                foreach (var f in OutputPathResolver.ExistingSequenceFiles(job.SequencePattern))
                {
                    try
                    {
                        if (File.GetLastWriteTime(f) >= startedAt.AddSeconds(-2)) TryDelete(f);
                    }
                    catch { /* 忽略 */ }
                }
                return;
            }

            if (!File.Exists(job.OutputPath)) return;
            // 只删“本次刚写出”的，历史输出（更早时间戳）保留
            if (File.GetLastWriteTime(job.OutputPath) >= startedAt.AddSeconds(-2)) TryDelete(job.OutputPath);
        }
        catch
        {
            // 清理失败不影响结果归因
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* 忽略 */ }
    }

    /// <summary>net48 没有 Math.Clamp，自己来。</summary>
    private static int Clamp(int value, int min, int max)
        => value < min ? min : value > max ? max : value;

    private static long TryFileLength(string path)
    {
        try { return new FileInfo(path).Length; } catch { return 0; }
    }

    private static string SizeDeltaText(long inputBytes, long outputBytes)
    {
        if (inputBytes <= 0 || outputBytes <= 0) return "";
        var pct = (1 - (double)outputBytes / inputBytes) * 100;
        var sign = pct >= 0 ? "-" : "+";
        return $"（{ConversionSummary.Fmt(inputBytes)} → {ConversionSummary.Fmt(outputBytes)}，{sign}{Math.Abs(pct):0.#}%）";
    }

    /// <summary>
    /// 捕获“退出码 0 但实际没写成目标格式”的静默失败：GM 遇到缺失编码器时
    /// 只给 warning 并可能回退成其他格式。命中时按失败处理，避免误报成功。
    /// </summary>
    private static string? DetectSilentDelegateFailure(string stderr)
    {
        if (string.IsNullOrEmpty(stderr)) return null;
        if (stderr.IndexOf("no encode delegate", StringComparison.OrdinalIgnoreCase) < 0)
            return null;
        return "当前版本缺少该格式的编码支持，生成的文件不是目标格式；" +
               "请更换目标格式或使用完整程序包";
    }

    private static void MarkStopped(ConversionJob job, ConversionSummary summary, object statLock)
    {
        job.Status = "已停止";
        job.Message = null;
        Interlocked.Increment(ref summary.Stopped);
    }

    /// <summary>
    /// 组装 gm 参数（关键逻辑）：
    ///   gm convert "输入[0]" [-strip] [-quality N] [-sampling-factor ...] [-coalesce]
    ///               [-resize ...] [-define webp:method=6] [+adjoin] "输出"
    /// - 默认 [0] 取第一帧/第一页；“全部帧/页”时去掉 [0]；
    /// - 不保留 EXIF 时 -strip（注意：-strip 同时会移除 ICC 色彩配置）；
    /// - 压缩参数按目标格式的实测能力拼装，不对无效参数做无效承诺：
    ///   JPG → -quality / -sampling-factor；WebP → -quality / webp:method；
    ///   PNG → -quality（GM 把 quality 当 zlib 档位，90 以上等同最高档）。
    /// - GM 的 %d 序列输出必须配 +adjoin 才会拆成多个文件。
    /// </summary>
    public static string BuildArguments(
        ConversionJob job,
        ConversionOptions opt,
        string? outputOverride = null,
        int? qualityOverride = null,
        int? resizePercentOverride = null)
    {
        var comp = opt.Compression;
        var outExt = job.OutputExt;
        var isJpeg = outExt is "jpg" or "jpeg" or "jpe" or "jfif";
        var isWebp = outExt == "webp";
        var isPng = outExt == "png";

        // GM 必须显式带 convert 子命令（gm.exe convert ...），否则把输入路径当成命令解析。
        var input = GmRunner.Quote(job.InputPath) + (opt.AllFrames ? "" : "[0]");
        var parts = new List<string> { "convert", input };

        if (!opt.KeepExif) parts.Add("-strip");

        // 质量：有损格式用配置值（目标大小模式用迭代值）；PNG 用最高压缩档（无损，仅影响体积）
        int? quality = null;
        if (isJpeg || isWebp) quality = qualityOverride ?? opt.Quality;
        else if (isPng && comp.PngMaxCompression) quality = 95;
        if (quality.HasValue) parts.Add("-quality " + Clamp(quality.Value, 1, 100));

        // JPG 色度采样：4:2:0 是引擎默认（体积更小），4:4:4 仅在“高保真”时显式指定
        if (isJpeg && string.Equals(comp.ChromaSubsampling, "444", StringComparison.Ordinal))
            parts.Add("-sampling-factor 1x1,1x1,1x1");

        // WebP 慢速高质量编码（实测同质量体积约小 11%~18%，耗时约 2~3 倍）
        if (isWebp && comp.WebpSlowMethod) parts.Add("-define webp:method=6");

        // 全部帧时先合成完整帧（动画 GIF/WebP 的增量帧需 coalesce 才完整）
        if (opt.AllFrames) parts.Add("-coalesce");

        if (resizePercentOverride is > 0 and < 100)
        {
            // 目标大小兜底：按百分比缩放，不需要知道原始尺寸
            parts.Add("-resize " + resizePercentOverride.Value + "%");
        }
        else
        {
            switch (opt.ResizeMode)
            {
                case "width" when opt.ResizeValue > 0:
                    parts.Add("-resize " + opt.ResizeValue + "x");
                    break;
                case "height" when opt.ResizeValue > 0:
                    parts.Add("-resize x" + opt.ResizeValue);
                    break;
                case "maxedge" when opt.ResizeValue > 0:
                    parts.Add("-resize " + opt.ResizeValue + "x" + opt.ResizeValue + ">");
                    break;
            }
        }

        // GM 与 IM 不同：%d 不会自动拆帧，必须显式 +adjoin。
        if (job.SequencePattern != null) parts.Add("+adjoin");

        parts.Add(GmRunner.Quote(outputOverride ?? job.SequencePattern ?? job.OutputPath));
        return string.Join(" ", parts);
    }
}
