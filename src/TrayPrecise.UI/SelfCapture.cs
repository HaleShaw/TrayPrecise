using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ContextMenu = System.Windows.Controls.ContextMenu;
using Size = System.Windows.Size;

namespace TrayPrecise.UI;

/// <summary>
/// Renders the app's own visual tree to a PNG.
///
/// Screen capture from outside the process returns a black frame here (the
/// agent session cannot read the interactive screen DC, and PrintWindow does
/// not work for a hardware-accelerated WPF window). Rendering the visual
/// tree directly is exact and independent of the desktop.
///
/// Usage: -capture=&lt;out.png&gt; [-page=N]
/// </summary>
internal static class SelfCapture
{
    public static void Capture(Window window, string path, int dpi = 96)
    {
        window.UpdateLayout();

        var width = (int)Math.Ceiling(window.ActualWidth);
        var height = (int)Math.Ceiling(window.ActualHeight);
        if (width <= 0 || height <= 0)
        {
            width = (int)window.Width;
            height = (int)window.Height;
        }

        var visual = (Visual)window.Content;
        var target = new RenderTargetBitmap(
            Math.Max(1, width), Math.Max(1, height), dpi, dpi, PixelFormats.Pbgra32);
        target.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    /// <summary>
    /// Renders a context menu (which lives in its own popup window) to a PNG.
    /// The menu must be open for its visual tree to be measurable.
    /// </summary>
    public static void CaptureMenu(ContextMenu menu, string path, int dpi = 96)
    {
        if (!menu.IsOpen) throw new InvalidOperationException("menu is not open");

        var visual = (Visual)menu;
        var size = Measure(visual);
        if (size.Width <= 0 || size.Height <= 0)
        {
            // Fall back to the last known popup size.
            size = new Size(200, 220);
        }

        var target = new RenderTargetBitmap(
            (int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height), dpi, dpi, PixelFormats.Pbgra32);
        target.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    /// <summary>
    /// Copies a region of the screen into a bitmap.
    ///
    /// The overflow flyout of the notification area is a separate surface that
    /// lives on top of the desktop, so it can only be photographed - and the
    /// coordinates have to be the physical ones (the application is
    /// PerMonitorV2 aware, so the window rectangles are physical as well).
    /// </summary>
    public static BitmapSource? CaptureScreenRegion(int left, int top, int width, int height)
    {
        if (width <= 0 || height <= 0 || width > 4096 || height > 4096) return null;

        using var bitmap = new System.Drawing.Bitmap(width, height);
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(left, top, 0, 0, new System.Drawing.Size(width, height));
        }

        var data = bitmap.LockBits(
            new System.Drawing.Rectangle(0, 0, width, height),
            System.Drawing.Imaging.ImageLockMode.ReadOnly,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        var pixels = new byte[width * height * 4];
        System.Runtime.InteropServices.Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
        bitmap.UnlockBits(data);

        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        source.Freeze();
        return source;
    }

    /// <summary>
    /// True when the picture carries more than one colour.
    ///
    /// A screenshot of a region where the overflow panel should be, but
    /// which is only the desktop behind it, is completely flat. That is
    /// the sign of a click that missed the chevron.
    /// </summary>
    public static bool HasVariety(BitmapSource? bitmap)
    {
        if (bitmap is null) return false;
        if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0) return false;

        var stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);

        var first = BitConverter.ToInt32(pixels, 0);
        var different = 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            if (BitConverter.ToInt32(pixels, i) == first) continue;
            different++;
            if (different > 64) return true;
        }

        return false;
    }

    private static Size Measure(Visual visual)
    {
        try
        {
            if (visual is not FrameworkElement fe) return new Size(200, 220);
            if (fe.ActualWidth > 0 && fe.ActualHeight > 0)
                return new Size(fe.ActualWidth, fe.ActualHeight);

            fe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return fe.DesiredSize;
        }
        catch
        {
            return new Size(200, 220);
        }
    }
}
