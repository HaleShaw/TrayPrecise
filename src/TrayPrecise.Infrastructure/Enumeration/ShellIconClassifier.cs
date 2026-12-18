using TrayPrecise.Core.Models;

namespace TrayPrecise.Infrastructure.Enumeration;

/// <summary>
/// Identifies the notification-area icons that Windows itself owns.
///
/// On Windows 11 the volume / network / battery / bluetooth icons are
/// registered by explorer.exe, so a naive tray scan reports every one of
/// them as "explorer". Their owning HWND carries a well-known, public
/// window class, which is a far more reliable signal than the uID (the uID
/// values are build-specific 64-bit random numbers).
///
/// These icons must never be hidden: NIM_DELETE removes them from the shell's
/// own icon set, and the shell then keeps a stale entry. The visible
/// symptoms are a white volume icon that no longer reacts to clicks and
/// stops responding to the mouse wheel.
///
/// Measured on Windows 11 26H2 (build 26300):
///   SystemTray_Main                            -> 电池      (title 电池指示器)
///   SIBNetworkIcon                             -> 网络
///   BluetoothNotificationAreaIconWindowClass   -> 蓝牙
///   ATL:...  with uID 100                      -> 音量
///   ATL:...  with uID 0                        -> 时钟 / 输入法
/// </summary>
public static class ShellIconClassifier
{
    /// <summary>
    /// Maps a notification-area entry to a friendly name.
    /// Returns null when the entry does not belong to a shell component.
    /// </summary>
    /// <param name="windowClass">The owning window's class name.</param>
    /// <param name="uid">The notification-area id.</param>
    /// <param name="callbackMessage">The shell's callback message id.</param>
    /// <remarks>
    /// The window class alone is not enough: several shell entries share a
    /// class (both the volume and the clock live in an "ATL:..." window) and
    /// the uID is re-randomised on every explorer restart, so it cannot be
    /// relied on either. The callback message is what actually tells them
    /// apart - measured on Win11 26H2:
    ///   ATL:... + uID 100 + cb 1120 -> 音量
    ///   SystemTray_Main   + cb 1225 -> 电池
    ///   SIBNetworkIcon    + cb 1024 -> 网络
    ///   Bluetooth...      + cb 1027 -> 蓝牙
    /// </remarks>
    public static string? ResolveName(string windowClass, ulong uid, uint callbackMessage)
    {
        if (string.IsNullOrWhiteSpace(windowClass)) return null;

        // The clock and the volume share the generated "ATL:" class.
        if (windowClass.StartsWith("ATL:", StringComparison.Ordinal))
        {
            // The volume icon is identified by its callback message; the uID
            // is only a fallback because it is re-randomised on restart.
            if (callbackMessage == 1120) return "音量";
            if ((uid & 0xFFFFFFFF) == 100) return "音量";
            if (callbackMessage == 1025 || callbackMessage == 1026) return "时钟";
            return "系统";
        }

        switch (windowClass)
        {
            case "SystemTray_Main":
                return "电池";
            case "SIBNetworkIcon":
                return "网络";
            case "BluetoothNotificationAreaIconWindowClass":
                return "蓝牙";
            case "Shell_SecondaryTray":
                return "系统托盘";
        }

        // Some builds host the input-method / IME indicator under this class.
        if (windowClass.Contains("IME", StringComparison.OrdinalIgnoreCase))
            return "输入法";

        return null;
    }

    /// <summary>
    /// Convenience overload for callers that only have the class name.
    /// </summary>
    public static string? ResolveName(string windowClass) => ResolveName(windowClass, 0, 0);

    /// <summary>
    /// Programs that belong to Windows itself and must not be hidden.
    ///
    /// Task Manager registers a notification-area icon of its own, and it is
    /// a system tool - removing it leaves the shell with a stale entry. It
    /// is therefore treated like the shell icons and never listed.
    /// </summary>
    private static readonly string[] SystemProcesses =
    {
        "Taskmgr",
        "Taskhost",
        "ShellExperienceHost",
        "StartMenuExperienceHost",
        "TextInputHost",
        "SearchHost",
        "SearchApp",
    };

    /// <summary>True when the program is a Windows system program.</summary>
    public static bool IsSystemProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        return SystemProcesses.Any(p => processName.Equals(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// True when the icon is a shell-owned icon that must not be hidden.
    /// </summary>
    public static bool IsShellIcon(TrayIconEntry icon)
        => icon.IsShellIcon;

    /// <summary>
    /// Builds the display name shown in the UI for one tray row.
    /// Shell icons get their friendly name; everything else is handled by the
    /// caller (QQ account, AHK script name, ...).
    /// </summary>
    public static string Describe(TrayIconEntry icon)
    {
        if (!string.IsNullOrWhiteSpace(icon.ShellIconName))
            return icon.ShellIconName + "（系统图标）";
        return icon.ProcessName;
    }
}
