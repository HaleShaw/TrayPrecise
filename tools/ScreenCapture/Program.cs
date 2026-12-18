using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

// Captures the TrayPrecise main window to a PNG for visual verification.
//
// Usage: ScreenCapture <output.png> [-top-scan]
//
// NOTE: Graphics.CopyFromScreen fails with "invalid handle" in this agent
// session (it does not own the interactive screen DC), so the capture goes
// through raw GDI BitBlt, which works. PrintWindow with
// PW_RENDERFULLCONTENT is used as a fallback for windows that are covered.
internal static class Program
{
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(nint hWnd, nint hdc, uint flags);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hwnd, nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleBitmap(nint hdc, int w, int h);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, uint rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(nint hdc, nint hbm, uint start, uint count, nint bits, ref BitmapInfoHeader info, uint usage);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize; public int biWidth; public int biHeight;
        public ushort biPlanes; public ushort biBitCount; public uint biCompression;
        public uint biSizeImage; public int biXPelsPerMeter; public int biYPelsPerMeter;
        public uint biClrUsed; public uint biClrImportant;
    }

    private static int Main(string[] args)
    {
        if (args.Length >= 3 && (args[0] is "-exe-icon" or "--exe-icon"))
        {
            // Verify the icon embedded in the built exe by extracting it back out.
            var exePath = args[1];
            var iconOut = args[2];
            using var extracted = Icon.ExtractAssociatedIcon(exePath);
            if (extracted is null)
            {
                Console.Error.WriteLine("NO_ICON_IN_EXE");
                return 5;
            }
            using var big = new Bitmap(256, 256);
            using (var g = Graphics.FromImage(big))
            {
                g.Clear(Color.Transparent);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                g.DrawImage(extracted.ToBitmap(), new Rectangle(0, 0, 256, 256));
            }
            big.Save(iconOut, ImageFormat.Png);
            Console.WriteLine($"EXE ICON OK {extracted.Width}x{extracted.Height} -> {iconOut}");
            return 0;
        }

        var output = args.Length > 0 ? args[0] : "shot.png";

        var process = Process.GetProcessesByName("TrayPrecise")
            .Concat(Process.GetProcessesByName("TrayPrecise.UI"))
            .Where(p => p.MainWindowHandle != 0)
            .OrderByDescending(p => p.ProcessName == "TrayPrecise")
            .ThenByDescending(p => p.MainWindowHandle)
            .FirstOrDefault();

        if (process is null)
        {
            Console.Error.WriteLine("NO_WINDOW");
            return 2;
        }

        SetProcessDPIAware();
        var hwnd = process.MainWindowHandle;

        ShowWindow(hwnd, 9);        // SW_RESTORE
        SetForegroundWindow(hwnd);
        Thread.Sleep(900);

        if (!GetWindowRect(hwnd, out var rect))
        {
            Console.Error.WriteLine("GETWINDOWRECT_FAILED");
            return 3;
        }

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
        {
            Console.Error.WriteLine($"BAD_RECT {width}x{height}");
            return 4;
        }

        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        if (!Capture(hwnd, bitmap))
        {
            Console.Error.WriteLine("CAPTURE_FAILED");
            return 6;
        }

        bitmap.Save(output, ImageFormat.Png);
        Console.WriteLine($"OK {width}x{height} -> {output}");
        Console.WriteLine($"HWND 0x{hwnd.ToInt64():X}  PID {process.Id}");

        if (args.Any(arg => arg is "-top-scan" or "--top-scan"))
        {
            // Sample the middle of each of the first rows: a pale DWM hairline
            // shows up as a row that is noticeably brighter than the title bar.
            var midX = width / 2;
            Console.WriteLine("y  RGB           brightness");
            for (var y = 0; y < Math.Min(8, height); y++)
            {
                var c = bitmap.GetPixel(midX, y);
                var brightness = (c.R * 299 + c.G * 587 + c.B * 114) / 1000;
                Console.WriteLine($"{y}  {c.R,3},{c.G,3},{c.B,3}   {brightness,3}");
            }
        }

        return 0;
    }

    /// <summary>
    /// Copies the window into the bitmap. PrintWindow (PW_RENDERFULLCONTENT)
    /// renders the window even when it is covered by others; a screen BitBlt
    /// is the fallback.
    /// </summary>
    private static bool Capture(nint hwnd, Bitmap target)
    {
        var screenDc = GetDC(0);
        var memDc = CreateCompatibleDC(screenDc);
        var hBitmap = CreateCompatibleBitmap(screenDc, target.Width, target.Height);
        var old = SelectObject(memDc, hBitmap);
        try
        {
            var bi = new BitmapInfoHeader
            {
                biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                biWidth = target.Width, biHeight = -target.Height,
                biPlanes = 1, biBitCount = 32, biCompression = 0,
            };
            var data = target.LockBits(new Rectangle(0, 0, target.Width, target.Height),
                ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                // PW_RENDERFULLCONTENT = 2
                var ok = PrintWindow(hwnd, memDc, 2);
                if (!ok) BitBlt(memDc, 0, 0, target.Width, target.Height, screenDc, 0, 0, 0x00CC0020);
                GetDIBits(memDc, hBitmap, 0, (uint)target.Height, data.Scan0, ref bi, 0);
            }
            finally { target.UnlockBits(data); }
            return true;
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(hBitmap);
            DeleteDC(memDc);
            ReleaseDC(0, screenDc);
        }
    }
}
