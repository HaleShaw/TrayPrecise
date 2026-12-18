using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace TrayPrecise.Infrastructure.Native;

/// <summary>
/// Opens and closes the notification area's overflow panel ("^").
///
/// The panel is a separate surface that only exists while it is open, so the
/// icons inside it cannot be measured while it is closed. Opening it gives
/// the shell the real on-screen rectangle of every overflow icon, which is
/// what the artwork capture needs.
///
/// The chevron is a small button (class SIBTrayButton, 24 pixels wide) at the
/// left edge of the notification area. A click that misses leaves the panel
/// closed - and a screenshot then shows whatever happens to be on the screen
/// instead of the panel. So every candidate is clicked until the panel REALLY
/// opens, and the caller can verify the picture afterwards.
/// </summary>
public sealed class TrayOverflow
{
    public delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string? windowName);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumProc callback, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;

    /// <summary>True while the overflow panel is open.</summary>
    public bool IsOpen
    {
        get
        {
            var overflow = FindWindow("NotifyIconOverflowWindow", null);
            return overflow != IntPtr.Zero && IsWindowVisible(overflow);
        }
    }

    /// <summary>
    /// Clicks the chevron of the notification area and waits for the panel
    /// to open. Returns false when no candidate reacted.
    /// </summary>
    public bool Open()
    {
        if (IsOpen) return true;

        foreach (var candidate in FindChevronCandidates())
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (!GetWindowRect(candidate, out var rect)) break;
                if (rect.Right - rect.Left <= 0) break;

                // The chevron is a small target - the click has to land on it.
                var x = rect.Left + (rect.Right - rect.Left) / 2;
                var y = rect.Top + (rect.Bottom - rect.Top) / 2;

                SetCursorPos(x, y);
                mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);

                for (var i = 0; i < 30; i++)
                {
                    System.Threading.Thread.Sleep(50);
                    if (IsOpen) return true;
                }
            }
        }

        return false;
    }

    /// <summary>Closes the panel again.</summary>
    public void Close()
    {
        if (!IsOpen) return;

        // First try the chevron itself - the same click that opened it.
        foreach (var candidate in FindChevronCandidates())
        {
            if (!GetWindowRect(candidate, out var rect)) continue;

            var x = rect.Left + (rect.Right - rect.Left) / 2;
            var y = rect.Top + (rect.Bottom - rect.Top) / 2;
            SetCursorPos(x, y);
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);

            for (var i = 0; i < 10 && IsOpen; i++) System.Threading.Thread.Sleep(60);
            if (!IsOpen) return;
        }

        // The click can be swallowed while the panel has the focus, so the
        // keyboard closes it as a fallback.
        var overflow = FindWindow("NotifyIconOverflowWindow", null);
        if (overflow != IntPtr.Zero) SetForegroundWindow(overflow);
        keybd_event(0x1B, 0, 0, UIntPtr.Zero);
        keybd_event(0x1B, 0, 0x0002, UIntPtr.Zero);
    }

    /// <summary>
    /// Every window that could be the chevron, best candidate first.
    ///
    /// The chevron is the SIBTrayButton whose caption carries the V shape;
    /// the other buttons of the taskbar are the fallback, because the caption
    /// changes with the system language.
    /// </summary>
    private List<IntPtr> FindChevronCandidates()
    {
        var result = new List<IntPtr>();
        var tray = FindWindow("Shell_TrayWnd", null);
        if (tray == IntPtr.Zero) return result;

        var withV = new List<IntPtr>();
        var buttons = new List<IntPtr>();

        EnumChildWindows(tray, (hwnd, _) =>
        {
            var className = new StringBuilder(128);
            GetClassName(hwnd, className, className.Capacity);
            if (className.ToString() == "SIBTrayButton") buttons.Add(hwnd);

            var caption = new StringBuilder(256);
            GetWindowText(hwnd, caption, caption.Capacity);
            var text = caption.ToString();
            if (text.Contains('V') || text.Contains('v')) withV.Add(hwnd);

            return true;
        }, IntPtr.Zero);

        // The chevron sits at the left edge of the notification area, so the
        // leftmost button of the taskbar is the first candidate.
        buttons.Sort((a, b) =>
        {
            if (!GetWindowRect(a, out var ra)) return 0;
            if (!GetWindowRect(b, out var rb)) return 0;
            return ra.Left.CompareTo(rb.Left);
        });

        result.AddRange(withV);
        foreach (var button in buttons)
            if (!result.Contains(button)) result.Add(button);

        return result;
    }
}
