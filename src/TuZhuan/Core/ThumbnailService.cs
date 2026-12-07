using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text;

namespace TuZhuan.Core;

/// <summary>
/// 缩略图服务：为文件列表生成小图并缓存。
/// - 优先用 System.Drawing 内存解码缩放（JPG/PNG/BMP/GIF/TIFF/ICO 等），毫秒级、不落盘；
/// - System.Drawing 不支持的格式（WebP/TGA/PDF/PS/EPS/SVG）攒成一批，交给一次 gm.exe 进程批量生成；
/// - 生成全部在后台线程，只有写 ImageList / 回调在 UI 线程，不阻塞界面；
/// - 每张图只生成一次，结果按完整路径缓存；失败项固定回落到占位图，不会反复重试。
/// </summary>
internal sealed class ThumbnailService : IDisposable
{
    /// <summary>占位图在 ImageList 中的固定索引。</summary>
    public const int PlaceholderIndex = 0;

    /// <summary>
    /// 缩略图数量上限。128×128×32bpp = 64 KB/张，不设上限时 5000 张就是 320 MB 常驻内存。
    /// 超过上限的文件固定显示占位图（不排队、不缓存），保证内存有界。
    /// </summary>
    private const int MaxThumbnails = 1200;

    private readonly Control _uiHost;
    private readonly string? _gmPath;
    private readonly int _size;

    /// <summary>详情/缩略图两种视图共用这一个 ImageList（只作为 LargeImageList，避免撑高详情行）。</summary>
    public ImageList Images { get; }

    private readonly object _sync = new();
    private readonly Dictionary<string, int> _indexByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Action<int>> _callbacks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _pending = new();
    private readonly CancellationTokenSource _cts = new();

    private bool _workerRunning;
    private bool _disposed;
    private int _generation;                        // Clear 后自增：丢弃上一批尚未回写的缩略图
    private bool _capWarned;                        // 超上限只记一次日志

    public ThumbnailService(Control uiHost, string? gmPath, int size = 128)
    {
        _uiHost = uiHost;
        _gmPath = gmPath;
        _size = Math.Max(32, Math.Min(256, size));

        Images = new ImageList
        {
            ImageSize = new Size(_size, _size),
            ColorDepth = ColorDepth.Depth32Bit,
        };
        Images.Images.Add(MakePlaceholder(_size)); // 索引 0 = 占位图，永远保留
    }

    /// <summary>
    /// 取缩略图索引。已缓存则立即返回；否则返回占位图索引并入队后台生成，
    /// 就绪后通过 setImageIndex（UI 线程）回写真实索引。
    /// </summary>
    public int GetIndex(string path, Action<int> setImageIndex)
    {
        lock (_sync)
        {
            if (_indexByPath.TryGetValue(path, out var cached)) return cached;

            // 超过上限：固定占位图，不排队、不占内存（缩略图视图下大批量文件仍可用）
            if (_indexByPath.Count >= MaxThumbnails)
            {
                _indexByPath[path] = PlaceholderIndex;
                if (!_capWarned)
                {
                    _capWarned = true;
                    Logger.Warn($"缩略图数量超过 {MaxThumbnails} 张，其余文件显示占位图（内存保护）");
                }
                return PlaceholderIndex;
            }

            _callbacks[path] = setImageIndex;
            _pending.Enqueue(path);
        }
        StartWorker();
        return PlaceholderIndex;
    }

    /// <summary>清空缓存（清空列表 / 重新添加时调用）。调用方需在 UI 线程。</summary>
    public void Clear()
    {
        lock (_sync)
        {
            _generation++;
            _indexByPath.Clear();
            _callbacks.Clear();
            _capWarned = false;
            while (_pending.TryDequeue(out _)) { }
        }
        Images.Images.Clear();
        Images.Images.Add(MakePlaceholder(_size));
    }

    private void StartWorker()
    {
        lock (_sync)
        {
            if (_workerRunning || _disposed) return;
            _workerRunning = true;
        }
        _ = Task.Run(WorkLoop);
    }

    private void WorkLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var batch = new List<string>();
                int generation;
                lock (_sync)
                {
                    generation = _generation;
                    while (batch.Count < 16 && _pending.TryDequeue(out var p)) batch.Add(p);
                    if (batch.Count == 0)
                    {
                        _workerRunning = false;
                        return;
                    }
                }

                var ready = new List<(string Path, Bitmap Image)>();
                var fallback = new List<string>();

                // 第一步：System.Drawing 快速路径
                foreach (var path in batch)
                {
                    if (_cts.IsCancellationRequested) break;
                    var bmp = RenderWithDrawing(path, _size);
                    if (bmp != null) ready.Add((path, bmp));
                    else fallback.Add(path);
                }

                // 第二步：GM 批量补（一次进程处理多个文件，避免 78ms/张的进程启动开销）
                if (fallback.Count > 0 && !_cts.IsCancellationRequested && _gmPath != null)
                    ready.AddRange(RenderWithGmBatch(fallback, _size));

                // 第三步：仍失败的固定映射到占位图，避免每次刷新都重试
                foreach (var path in batch)
                {
                    if (ready.Any(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase))) continue;
                    ready.Add((path, null!));
                }

                if (_cts.IsCancellationRequested)
                {
                    foreach (var r in ready) r.Image?.Dispose();
                    return;
                }

                Publish(ready, generation);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("缩略图后台生成异常：" + ex.Message);
        }
        finally
        {
            lock (_sync) { _workerRunning = false; }
        }
    }

    /// <summary>回 UI 线程写入 ImageList 并通知行刷新索引。</summary>
    private void Publish(List<(string Path, Bitmap Image)> ready, int generation)
    {
        try
        {
            if (_uiHost.IsDisposed || !_uiHost.IsHandleCreated)
            {
                foreach (var r in ready) r.Image?.Dispose();
                return;
            }

            _uiHost.BeginInvoke(new Action(() =>
            {
                if (_disposed || _uiHost.IsDisposed || generation != _generation)
                {
                    foreach (var r in ready) r.Image?.Dispose();
                    return;
                }

                foreach (var (path, image) in ready)
                {
                    int index;
                    if (image == null)
                    {
                        index = PlaceholderIndex;
                    }
                    else
                    {
                        // ImageList 内部会复制位图，Add 之后即可释放源 Bitmap
                        Images.Images.Add(image);
                        index = Images.Images.Count - 1;
                        image.Dispose();
                    }

                    lock (_sync) _indexByPath[path] = index;
                    if (_callbacks.TryGetValue(path, out var cb))
                    {
                        _callbacks.Remove(path);
                        try { cb(index); } catch { /* 行可能已被移除 */ }
                    }
                }
            }));
        }
        catch
        {
            // 窗体关闭过程中 BeginInvoke 可能失败：丢弃本次结果
            foreach (var r in ready) r.Image?.Dispose();
        }
    }

    /// <summary>
    /// System.Drawing 内存解码 + 等比缩放，失败返回 null（交给 GM）。
    /// 缩放后统一画到 size×size 方画布上（留边），因为 ImageList 会把每帧
    /// 强制缩放到 ImageSize，直接塞非方形图会导致变形。
    /// </summary>
    private static Bitmap? RenderWithDrawing(string path, int size)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var source = Image.FromStream(fs, false, false);
            if (source.Width <= 0 || source.Height <= 0) return null;
            return RenderPadded(source, size);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 把任意尺寸图片等比缩放到 size×size 的方画布中央（两侧留边，绝不拉伸变形）。
    /// ImageList 的每帧必须是 ImageSize 大小的方图，否则显示时会被强制拉伸。
    /// </summary>
    private static Bitmap? RenderPadded(Image source, int size)
    {
        var result = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        try
        {
            using var g = Graphics.FromImage(result);
            g.Clear(Color.FromArgb(244, 244, 244));
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            var scale = Math.Min((double)size / source.Width, (double)size / source.Height);
            var w = Math.Max(1, (int)Math.Round(source.Width * scale));
            var h = Math.Max(1, (int)Math.Round(source.Height * scale));
            g.DrawImage(source, (size - w) / 2, (size - h) / 2, w, h);
            return result;
        }
        catch
        {
            result.Dispose();
            return null;
        }
    }

    /// <summary>
    /// 用一次 gm.exe 进程批量生成缩略图，输出编号 PNG 后按输入顺序映射回来。
    /// 关键点：GM 遇到单个坏文件会整体非零退出，但**已成功的输出仍然写出来了**。
    /// 所以不能一看到 exit!=0 就丢弃整批（那样同批的 WebP 会被 SVG 拖累成占位图），
    /// 而应逐个检查 t-N.png 是否存在；缺的再单进程重试一次，仍失败才回落占位图。
    /// </summary>
    private List<(string Path, Bitmap Image)> RenderWithGmBatch(List<string> paths, int size)
    {
        var result = new List<(string, Bitmap)>();
        if (paths.Count == 0 || string.IsNullOrEmpty(_gmPath)) return result;

        var tmp = Path.Combine(Path.GetTempPath(), "tuzhuan-thumbs-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmp);
            var sb = new StringBuilder("convert ");
            foreach (var path in paths)
                sb.Append(GmRunner.Quote(path + "[0]")).Append(' ');
            sb.Append("-thumbnail ").Append(size).Append('x').Append(size)
              .Append(" -strip +adjoin ")
              .Append(GmRunner.Quote(Path.Combine(tmp, "t-%d.png")));

            var run = GmRunner.Run(_gmPath!, sb.ToString(), 60, _cts.Token);

            for (var i = 0; i < paths.Count; i++)
            {
                if (_cts.IsCancellationRequested) break;
                var file = Path.Combine(tmp, "t-" + i + ".png");

                // 批量整体失败时，已写出的编号文件依旧有效；缺失的逐个补一次
                if (!File.Exists(file))
                {
                    var single = Path.Combine(tmp, "r-" + i + ".png");
                    var args = "convert " + GmRunner.Quote(paths[i] + "[0]") + " -thumbnail " + size + "x" + size +
                               " -strip " + GmRunner.Quote(single);
                    var retry = GmRunner.Run(_gmPath!, args, 30, _cts.Token);
                    if (!retry.Success || !File.Exists(single)) continue;
                    file = single;
                }

                try
                {
                    using var fs = File.OpenRead(file);
                    using var img = Image.FromStream(fs);
                    // GM 的 -thumbnail 保持原始宽高比（如 128×72），
                    // 必须补成方形画布再交给 ImageList，否则会被强制拉伸变形。
                    var square = RenderPadded(img, size);
                    if (square != null) result.Add((paths[i], square));
                }
                catch
                {
                    // 单个缩略图损坏：忽略，回落占位图
                }
            }

            if (!run.Success && !string.IsNullOrWhiteSpace(run.Stderr))
                Logger.Warn("批量缩略图部分失败（已逐项重试）：" + run.Stderr.Split('\n')[0]);
        }
        catch (Exception ex)
        {
            Logger.Warn("批量缩略图失败：" + ex.Message);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { /* 临时目录清理失败不影响功能 */ }
        }
        return result;
    }

    /// <summary>占位图：浅灰底 + 简单相框轮廓，避免加载中一片空白。</summary>
    private static Bitmap MakePlaceholder(int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(238, 238, 238));
            using var pen = new Pen(Color.FromArgb(176, 176, 176), Math.Max(1f, size / 48f));
            var pad = size / 5f;
            g.DrawRectangle(pen, pad, pad, size - 2 * pad, size - 2 * pad);
            g.DrawEllipse(pen, pad + size * 0.18f, pad + size * 0.12f, size * 0.16f, size * 0.16f);
            g.DrawLine(pen, pad, size - pad - size * 0.12f,
                pad + size * 0.42f, pad + size * 0.48f);
            g.DrawLine(pen, pad + size * 0.42f, pad + size * 0.48f,
                size - pad, size - pad - size * 0.12f);
        }
        return bmp;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { /* 忽略 */ }
        _cts.Dispose();
        Images.Dispose();
    }
}
