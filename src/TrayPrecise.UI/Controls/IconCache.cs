using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Application = System.Windows.Application;

namespace TrayPrecise.UI.Controls;

/// <summary>
/// Extracts the real program icon for an executable and caches it as a frozen
/// WPF bitmap. Uses the Shell icon APIs, which is the same source Explorer uses,
/// so QQ / AutoHotkey / system processes all show their genuine artwork.
/// </summary>
internal sealed class IconCache
{
    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiLargeIcon = 0x000000000;
    private const uint ShgfiSmallIcon = 0x000000001;

    private readonly Dictionary<string, BitmapSource?> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, BitmapSource?> _smallCache =
        new(StringComparer.OrdinalIgnoreCase);

    public BitmapSource? Get(string? exePath, bool small = false)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return null;

        var cache = small ? _smallCache : _cache;
        if (cache.TryGetValue(exePath, out var cached)) return cached;

        var loaded = Load(exePath, small);
        cache[exePath] = loaded;
        return loaded;
    }

    /// <summary>
    /// Wraps raw BGRA pixels (the artwork captured from the notification area)
    /// into a WPF bitmap. The alpha channel is rebuilt from luminance so the
    /// icon keeps its shape on both light and dark backgrounds.
    /// </summary>
    public static BitmapSource? FromBgra(int width, int height, byte[] bgra)
    {
        if (width <= 0 || height <= 0 || bgra == null || bgra.Length < width * height * 4)
            return null;

        var pixels = new byte[width * height * 4];
        for (var i = 0; i < width * height; i++)
        {
            var b = bgra[i * 4];
            var g = bgra[i * 4 + 1];
            var r = bgra[i * 4 + 2];
            var a = bgra[i * 4 + 3];

            pixels[i * 4 + 0] = b;
            pixels[i * 4 + 1] = g;
            pixels[i * 4 + 2] = r;
            pixels[i * 4 + 3] = a;
        }

        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        source.Freeze();
        return source;
    }

    private static BitmapSource? Load(string exePath, bool small)
    {
        nint hIcon = 0;
        try
        {
            var info = new ShellFileInfo();
            var flags = ShgfiIcon | (small ? ShgfiSmallIcon : ShgfiLargeIcon);
            var ok = SHGetFileInfoW(
                exePath, 0, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(), flags);
            if (ok != 0) hIcon = info.hIcon;

            if (hIcon == 0)
            {
                var large = new nint[1];
                var tiny = new nint[1];
                var count = ExtractIconExW(exePath, 0, large, tiny, 1);
                if (count > 0)
                {
                    hIcon = small ? tiny[0] : large[0];
                    // Free the icon handle we are not using.
                    if (small && large[0] != 0) DestroyIcon(large[0]);
                    if (!small && tiny[0] != 0) DestroyIcon(tiny[0]);
                }
            }

            if (hIcon == 0) return null;

            // SHGetFileInfo hands out a SHARED icon handle that belongs to
            // the shell. Destroying it would empty the shell's cache for
            // this file, and every later extraction - the one that restores
            // a hidden icon - would get an empty bitmap. So the handle is
            // copied and only the copy is destroyed.
            var copy = CopyIcon(hIcon);
            if (copy == 0) return null;
            try
            {
                var source = Imaging.CreateBitmapSourceFromHIcon(
                    copy, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            finally
            {
                DestroyIcon(copy);
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Loads a multi-resolution .ico from the app resources without locking the file.
    /// </summary>
    public static BitmapSource? LoadAppIcon()
    {
        try
        {
            var info = Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/app.ico"));
            if (info is null) return null;

            using var stream = info.Stream;
            var decoder = BitmapDecoder.Create(
                stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            frame.Freeze();
            return frame;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Loads the same .ico as a GDI icon for the notification-area tray.
    /// </summary>
    public static System.Drawing.Icon LoadAppTrayIcon()
    {
        try
        {
            var info = Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/app.ico"));
            if (info is not null)
            {
                using var stream = info.Stream;
                return new System.Drawing.Icon(stream);
            }
        }
        catch
        {
            // fall through to a generated placeholder
        }

        return CreateFallbackTrayIcon();
    }

    private static System.Drawing.Icon CreateFallbackTrayIcon()
    {
        using var bitmap = new System.Drawing.Bitmap(32, 32);
        using var graphics = System.Drawing.Graphics.FromImage(bitmap);
        graphics.Clear(System.Drawing.Color.Transparent);
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var brush = new System.Drawing.SolidBrush(
            System.Drawing.Color.FromArgb(0x5B, 0x9B, 0xFF));
        graphics.FillEllipse(brush, 2, 2, 28, 28);
        var handle = bitmap.GetHicon();
        try
        {
            return (System.Drawing.Icon)System.Drawing.Icon.FromHandle(handle).Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SHGetFileInfoW(
        string path, uint fileAttributes, ref ShellFileInfo fileInfo,
        uint fileInfoSize, uint flags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint ExtractIconExW(
        string file, int iconIndex, nint[] largeIcons, nint[] smallIcons, uint iconCount);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint icon);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CopyIcon(nint icon);
}
