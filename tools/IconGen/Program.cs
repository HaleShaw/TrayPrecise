using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace IconGen;

/// <summary>
/// Generates the TrayPrecise application icon: a rounded gradient tile holding a
/// white tray with two dots — one solid, one faded, meaning "hide selected instances".
/// Renders once at 1024px with supersampling, then downsamples to every ICO size.
/// </summary>
internal static class Program
{
    private const int Master = 1024;
    private static readonly int[] Sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };

    private static int Main(string[] args)
    {
        var repoRoot = args.Length > 0
            ? args[0]
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

        var assetDir = Path.Combine(repoRoot, "src", "TrayPrecise.UI", "Assets");
        Directory.CreateDirectory(assetDir);

        using var master = RenderMaster();

        var icoPath = Path.Combine(assetDir, "app.ico");
        var frames = new List<(int Size, byte[] Png)>();
        foreach (var size in Sizes)
        {
            using var scaled = Downsample(master, size);
            using var ms = new MemoryStream();
            scaled.Save(ms, ImageFormat.Png);
            frames.Add((size, ms.ToArray()));
        }

        WriteIco(icoPath, frames);

        var previewDir = Path.Combine(repoRoot, "tools", "IconGen");
        foreach (var previewSize in new[] { 16, 24, 32, 48, 256 })
        {
            using var preview = Downsample(master, previewSize);
            preview.Save(Path.Combine(previewDir, $"preview_{previewSize}.png"), ImageFormat.Png);
        }
        var previewPath = Path.Combine(previewDir, "preview_256.png");

        Console.WriteLine($"ICO  : {icoPath}  ({new FileInfo(icoPath).Length} bytes, {frames.Count} frames)");
        Console.WriteLine($"PNG  : {previewPath}");
        foreach (var (size, png) in frames)
            Console.WriteLine($"  {size,3}x{size,-3} -> {png.Length,6} bytes");
        return 0;
    }

    private static Bitmap RenderMaster()
    {
        var bmp = new Bitmap(Master, Master, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;

        // 1) rounded gradient tile
        var tile = new RectangleF(32, 32, 960, 960);
        using var tilePath = RoundedRect(tile, 224);
        using (var gradient = new LinearGradientBrush(
                   new PointF(64, 64), new PointF(960, 960),
                   Color.FromArgb(0x5B, 0x9B, 0xFF),
                   Color.FromArgb(0x7B, 0x61, 0xFF)))
        {
            g.FillPath(gradient, tilePath);
        }

        // 2) soft top highlight, keeps the tile from looking flat
        using (var highlight = new SolidBrush(Color.FromArgb(26, 255, 255, 255)))
        {
            using var clip = (GraphicsPath)tilePath.Clone();
            g.SetClip(clip);
            g.FillEllipse(highlight, -180, -420, 1380, 900);
            g.ResetClip();
        }

        // 3) a 2x2 grid of icon tiles; the bottom-right one fades away, meaning
        //    "one icon in the set is hidden". Reads well down to 16px.
        var tileSize = 272f;
        var tileRadius = 78f;
        var positions = new[]
        {
            new PointF(196, 196), new PointF(556, 196),
            new PointF(196, 556), new PointF(556, 556),
        };

        for (var i = 0; i < positions.Length; i++)
        {
            var faded = i == 3;
            using var cell = RoundedRect(new RectangleF(positions[i], new SizeF(tileSize, tileSize)), tileRadius);
            using var brush = new SolidBrush(
                faded ? Color.FromArgb(74, 255, 255, 255) : Color.White);
            g.FillPath(brush, cell);
        }

        return bmp;
    }

    private static Bitmap Downsample(Bitmap source, int size)
    {
        var target = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(target);
        g.Clear(Color.Transparent);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.DrawImage(source, new Rectangle(0, 0, size, size));
        return target;
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>
    /// Writes a PNG-framed ICO. Windows Vista and later read PNG entries natively,
    /// which keeps every size crisp without hand-rolling DIB masks.
    /// </summary>
    private static void WriteIco(string path, List<(int Size, byte[] Png)> frames)
    {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);

        bw.Write((ushort)0);              // reserved
        bw.Write((ushort)1);              // type: icon
        bw.Write((ushort)frames.Count);

        var offset = 6 + 16 * frames.Count;
        foreach (var (size, png) in frames)
        {
            bw.Write((byte)(size >= 256 ? 0 : size));  // width  (0 => 256)
            bw.Write((byte)(size >= 256 ? 0 : size));  // height
            bw.Write((byte)0);                          // palette count
            bw.Write((byte)0);                          // reserved
            bw.Write((ushort)1);                        // color planes
            bw.Write((ushort)32);                       // bits per pixel
            bw.Write((uint)png.Length);
            bw.Write((uint)offset);
            offset += png.Length;
        }

        foreach (var (_, png) in frames) bw.Write(png);
    }
}
