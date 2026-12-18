using System.Runtime.InteropServices;

namespace TrayPrecise.Infrastructure.Native;

/// <summary>
/// Raw Win32 declarations. 64-bit layouts are explicit and must not be guessed.
/// All public wrappers live in Win32Gateway, not here.
/// </summary>
internal static class Win32
{
    // Process access
    public const int PROCESS_VM_READ = 0x0010;
    public const int PROCESS_VM_WRITE = 0x0020;
    public const int PROCESS_VM_OPERATION = 0x0008;
    public const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    /// <summary>
    /// Needed to copy a GDI object (an icon) out of explorer.exe: the shell
    /// owns the icon handle, so it has to be duplicated into our process
    /// before it can be read or re-registered.
    /// </summary>
    public const int PROCESS_DUP_HANDLE = 0x0040;

    public const uint DUPLICATE_SAME_ATTRIBUTES = 0x00000002;

    // Virtual memory
    public const uint MEM_COMMIT = 0x1000;
    public const uint MEM_RESERVE = 0x2000;
    public const uint MEM_RELEASE = 0x8000;
    public const uint PAGE_READWRITE = 0x04;

    // Toolbar messages
    public const uint TB_BUTTONCOUNT = 0x0418;
    public const uint TB_GETBUTTON = 0x0417;

    /// <summary>
    /// TB_GETBUTTONRECT returns a RECT in the toolbar's client coordinates.
    /// The message is &gt;= WM_USER, so Windows does NOT marshal the pointer
    /// across the process boundary: the RECT must live in the target
    /// process' memory (explorer.exe), not in ours.
    /// </summary>
    public const uint TB_GETBUTTONRECT = 0x041D;

    // WM_PRINT - asks a window to render itself into a device context.
    public const uint WM_PRINT = 0x0317;
    public const uint PRF_NONCLIENT = 0x00000002;
    public const uint PRF_CLIENT = 0x00000004;
    public const uint PRF_ERASEBKGND = 0x00000008;
    public const uint PRF_CHILDREN = 0x00000010;
    public const uint PRF_OWNED = 0x00000020;

    // GDI helpers for turning raw pixels into an icon we own.
    public const uint DIB_RGB_COLORS = 0;
    public const uint SRCCOPY = 0x00CC0020;
    public const uint BI_RGB = 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public nint hbmMask;
        public nint hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth; public int biHeight;
        public ushort biPlanes; public ushort biBitCount; public uint biCompression;
        public uint biSizeImage; public int biXPelsPerMeter; public int biYPelsPerMeter;
        public uint biClrUsed; public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TBBUTTON
    {
        public int iBitmap;
        public int idCommand;
        public byte fsState;
        public byte fsStyle;
        public byte bReserved0;
        public byte bReserved1;
        public byte bReserved2;
        public byte bReserved3;
        public byte bReserved4;
        public byte bReserved5;
        public nint dwData;
        public nint iString;
    }

    /// <summary>
    /// Undocumented TRAYDATA - the layout the shell really uses.
    ///
    /// The id is a 32-bit UINT (exactly like the NOTIFYICONDATA the app
    /// registered with) and the callback message follows it. Reading the id
    /// as 64 bits mixes the two fields together: 0x800100000003 is not a
    /// 64-bit id, it is the id 3 with the callback message 0x8001 shifted
    /// into the high word.
    ///
    /// The consequence of getting this wrong is not cosmetic: the shell
    /// compares the LOW 32 bits of the id, so an id that was truncated to
    /// zero (Everything) collides with the shell's own icons, and the
    /// restored icon comes back with the wrong identity.
    ///
    /// Do not use hIcon as identity - it is not part of the key.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TRAYDATA
    {
        public nint hwnd;
        public uint uId;
        public uint uCallbackMessage;
        public uint reserved0;
        public uint reserved1;
        public nint hIcon;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern nint OpenProcess(int access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetProcessTimes(nint process, out long creation,
        out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern nint VirtualAllocEx(
        nint handle, nint address, nuint size, uint allocationType, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool VirtualFreeEx(nint handle, nint address, nuint size, uint freeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ReadProcessMemory(
        nint handle, nint baseAddress, nint buffer, nuint size, out nuint bytesRead);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool QueryFullProcessImageNameW(
        nint handle, uint flags, System.Text.StringBuilder exeName, ref uint size);

    // GDI / printing helpers used to capture the notification area and to
    // rebuild an icon that belongs to this process.
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DuplicateHandle(
        nint sourceProcess, nint sourceHandle, nint targetProcess,
        out nint targetHandle, uint desiredAccess, bool inherit, uint options);
    [DllImport("kernel32.dll")] public static extern nint GetCurrentProcess();
    [DllImport("user32.dll")] public static extern bool GetIconInfo(nint icon, out ICONINFO info);
    [DllImport("gdi32.dll")] public static extern uint GetObjectType(nint handle);
    [DllImport("gdi32.dll")] public static extern int GetObject(nint handle, int size, nint buffer);
    [DllImport("user32.dll")] public static extern bool DestroyIcon(nint icon);
    [DllImport("gdi32.dll")] public static extern bool BitBlt(nint dst, int x, int y, int w, int h,
        nint src, int sx, int sy, uint rop);
    [DllImport("user32.dll")] public static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] public static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("user32.dll")] public static extern bool GetClientRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("gdi32.dll")] public static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] public static extern nint CreateCompatibleBitmap(nint hdc, int width, int height);
    [DllImport("gdi32.dll")] public static extern nint SelectObject(nint hdc, nint obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] public static extern int GetDIBits(nint hdc, nint hbm, uint start, uint count,
        nint bits, ref BITMAPINFOHEADER bi, uint usage);
    [DllImport("gdi32.dll")] public static extern nint CreateDIBSection(nint hdc, ref BITMAPINFOHEADER bi,
        uint usage, out nint bits, nint hSection, uint offset);
    [DllImport("user32.dll")] public static extern nint CreateIcon(nint inst, int width, int height,
        int planes, int bitCount, nint andBits, nint xorBits);
    [DllImport("kernel32.dll")] public static extern nint GetModuleHandle(string? name);

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern uint ExtractIconExW(
        string file, int iconIndex, nint[] largeIcons, nint[] smallIcons, uint iconCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern nint FindWindowW(string? className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern nint FindWindowExW(
        nint parent, nint childAfter, string? className, string? windowName);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern nint SendMessageW(nint hwnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)]
    public static extern nint SendMessageTimeoutW(nint hwnd, uint msg, nint wParam, nint lParam,
        uint flags, uint timeoutMs, out nuint result);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern uint RegisterWindowMessageW(string message);

    public delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int GetClassNameW(nint hwnd, System.Text.StringBuilder name, int max);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct ShellFileInfo
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern nint SHGetFileInfoW(
        string path, uint fileAttributes, ref ShellFileInfo fileInfo,
        uint fileInfoSize, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern nint CopyIcon(nint icon);

    [DllImport("shell32.dll", SetLastError = true)]
    public static extern int Shell_NotifyIconGetRect(
        ref NotifyIconIdentifier identifier, out NotifyIconRect rect);

    /// <summary>
    /// Shell_NotifyIconGetRect's identifier.
    ///
    /// The shell matches the icon by (hWnd, uID) and the id it compares
    /// against is the LOW 32 BITS of the registered id. Measured on Win11
    /// 26H2: the shell's own icons answer to 100 / 1225 / 0, while Chromium
    /// and Electron entries register a 64-bit id whose low half is 3 - so
    /// those cannot be located this way and fall back to the exe icon.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NotifyIconIdentifier
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NotifyIconRect
    {
        public int Left, Top, Right, Bottom;
    }
}
