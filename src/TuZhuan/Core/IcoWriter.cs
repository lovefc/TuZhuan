using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace TuZhuan.Core;

/// <summary>
/// ICO 图标写入器。
/// GraphicsMagick 的 Windows 构建只提供 ICO 解码器（格式表为 r--），没有编码器，
/// 所以这里用纯 C# 把 PNG 图像打包成 ICO 容器：ICONDIR + ICONDIRENTRY[] + PNG 数据块。
/// Vista 及以上的 Windows 原生支持“PNG 压缩的 ICO 条目”，无需任何新依赖或外部工具。
///
/// 一张输入图会生成多个标准尺寸（等比缩放、透明留边），写进同一个 .ico；
/// 超过源图短边的尺寸不生成，避免无意义的放大模糊。
/// </summary>
internal static class IcoWriter
{
    /// <summary>图标标准尺寸，从大到小。</summary>
    private static readonly int[] StandardSizes = { 256, 128, 64, 48, 32, 16 };

    /// <summary>
    /// 把源 PNG 写成多尺寸 ICO。
    /// 源 PNG 应是 GM 已经解码/缩放好的图像（所有输入格式到此都统一为 PNG）。
    /// </summary>
    public static void Write(string sourcePng, string outputIco)
    {
        using var source = Image.FromFile(sourcePng);

        // 只生成不超过源图短边的标准尺寸；源图极小（&lt;16px）时按原尺寸生成一个条目
        var shortEdge = Math.Max(1, Math.Min(source.Width, source.Height));
        var sizes = StandardSizes.Where(s => s <= shortEdge).ToList();
        if (sizes.Count == 0) sizes.Add(shortEdge);

        var entries = new List<(int Size, byte[] Png)>();
        foreach (var size in sizes)
        {
            using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                var scale = Math.Min((double)size / source.Width, (double)size / source.Height);
                var w = Math.Max(1, (int)Math.Round(source.Width * scale));
                var h = Math.Max(1, (int)Math.Round(source.Height * scale));
                g.DrawImage(source, (size - w) / 2, (size - h) / 2, w, h);
            }

            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            entries.Add((size, ms.ToArray()));
        }

        var outDir = Path.GetDirectoryName(outputIco);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

        using var fs = new FileStream(outputIco, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(fs);

        // ICONDIR：保留字=0，类型=1（图标），条目数
        bw.Write((ushort)0);
        bw.Write((ushort)1);
        bw.Write((ushort)entries.Count);

        // ICONDIRENTRY：宽/高（256 记为 0）、颜色数、保留字、平面数、位深、数据长度、数据偏移
        var offset = 6 + 16 * entries.Count;
        foreach (var (size, png) in entries)
        {
            var dim = size >= 256 ? (byte)0 : (byte)size;
            bw.Write(dim);
            bw.Write(dim);
            bw.Write((byte)0);       // 颜色数：真彩色为 0
            bw.Write((byte)0);       // 保留字
            bw.Write((ushort)1);     // 平面数
            bw.Write((ushort)32);    // 位深（含 alpha）
            bw.Write((uint)png.Length);
            bw.Write((uint)offset);
            offset += png.Length;
        }

        foreach (var (_, png) in entries) bw.Write(png);
    }
}
