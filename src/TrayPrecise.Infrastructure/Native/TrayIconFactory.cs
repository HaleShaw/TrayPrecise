using System.Runtime.InteropServices;

namespace TrayPrecise.Infrastructure.Native;

/// <summary>
/// Builds the HICON that is handed to the shell when a hidden icon is
/// restored.
///
/// The icon has to belong to THIS process: the shell copies the picture
/// out of the caller, so a handle that lives in the explorer or in the
/// owning application comes back as a blank placeholder.
///
/// Two sources:
///   1. ExtractIconEx - a fresh icon taken from the icon resources of the
///      executable. Measured: this is the source the notification area
///      accepts, it draws QQ's penguin again.
///   2. SHGFI_ICON - the shell's shared icon for the file. It has to be
///      copied before it may be used, and even then it is the weaker
///      source, so it is only the fallback.
/// </summary>
public static class TrayIconFactory
{
    /// <summary>
    /// Extracts the icon resource of an executable. ExtractIconEx hands out
    /// a fresh icon that belongs to this process, which is what the shell
    /// needs in order to copy the picture out of us.
    /// </summary>
    public static nint FromExecutable(string? path, bool small = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return 0;
        try
        {
            if (!File.Exists(path)) return 0;

            var large = new nint[1];
            var tiny = new nint[1];
            var count = Win32.ExtractIconExW(path, 0, large, tiny, 1);
            if (count <= 0) return 0;

            if (small)
            {
                if (large[0] != 0) Win32.DestroyIcon(large[0]);
                return tiny[0];
            }

            if (tiny[0] != 0) Win32.DestroyIcon(tiny[0]);
            return large[0];
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// The shell's own icon for a file (SHGFI_ICON). The handle is shared
    /// with the shell and must be copied before it may be destroyed.
    /// </summary>
    public static nint FromShell(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return 0;
        try
        {
            var info = new Win32.ShellFileInfo();
            const uint flags = 0x000000100;   // SHGFI_ICON | SHGFI_LARGEICON
            if (Win32.SHGetFileInfoW(path, 0, ref info,
                    (uint)Marshal.SizeOf<Win32.ShellFileInfo>(), flags) == 0)
                return 0;
            if (info.hIcon == 0) return 0;

            var copy = Win32.CopyIcon(info.hIcon);
            return copy;
        }
        catch
        {
            return 0;
        }
    }

}
