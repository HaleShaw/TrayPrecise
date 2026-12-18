using System.Runtime.InteropServices;
using System.Text;

namespace TrayPrecise.Infrastructure.Native;

/// <summary>One top-level window owned by a process.</summary>
public readonly record struct WindowInfo(int Pid, nint HWnd, string ClassName, string Title, bool Visible);

/// <summary>
/// Single-pass EnumWindows snapshot. Used to resolve human-facing instance labels
/// (AutoHotkey script names, QQ main-process ids) without WMI or process injection.
/// </summary>
public static class WindowEnumerator
{
    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassNameW(nint hWnd, StringBuilder name, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextW(nint hWnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowTextLengthW(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    /// <summary>
    /// Enumerates every top-level window, including hidden ones.
    /// Hidden windows still carry the AutoHotkey script title, which is exactly what we need.
    /// </summary>
    public static IReadOnlyList<WindowInfo> Enumerate(IReadOnlySet<int>? onlyPids = null)
    {
        var result = new List<WindowInfo>(256);
        var classBuffer = new StringBuilder(256);

        bool Callback(nint hWnd, nint _)
        {
            try
            {
                GetWindowThreadProcessId(hWnd, out var pid);
                if (pid == 0 || (onlyPids != null && !onlyPids.Contains((int)pid))) return true;

                classBuffer.Clear();
                var cn = GetClassNameW(hWnd, classBuffer, classBuffer.Capacity);
                var className = cn > 0 ? classBuffer.ToString() : string.Empty;

                var titleLength = GetWindowTextLengthW(hWnd);
                string title;
                if (titleLength > 0)
                {
                    var titleBuffer = new StringBuilder(titleLength + 1);
                    var tl = GetWindowTextW(hWnd, titleBuffer, titleBuffer.Capacity);
                    title = tl > 0 ? titleBuffer.ToString() : string.Empty;
                }
                else
                {
                    title = string.Empty;
                }

                // Skip windows that carry neither class nor title: pure noise.
                if (className.Length == 0 && title.Length == 0) return true;

                result.Add(new WindowInfo(
                    (int)pid, hWnd, className, title, IsWindowVisible(hWnd)));
            }
            catch
            {
                // A single bad window must never abort the whole enumeration.
            }
            return true;
        }

        var callback = new EnumWindowsProc(Callback);
        EnumWindows(callback, 0);
        GC.KeepAlive(callback);
        return result;
    }
}
