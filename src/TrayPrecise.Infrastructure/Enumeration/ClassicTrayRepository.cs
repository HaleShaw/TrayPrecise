using System.Runtime.InteropServices;
using TrayPrecise.Core.Abstractions;
using TrayPrecise.Core.Errors;
using TrayPrecise.Core.Models;
using TrayPrecise.Infrastructure.Native;

namespace TrayPrecise.Infrastructure.Enumeration;

/// <summary>
/// Repository implementation using the classic toolbar + TRAYDATA path.
/// Proven working on Windows 11 26H2 (build 26300) via tools/probe/tray_probe.py.
/// </summary>
public sealed class ClassicTrayRepository : ITrayIconRepository
{
    private readonly Win32Gateway _win32;
    private readonly IStructuredLogger _logger;
    private readonly int _maxButtons;

    public ClassicTrayRepository(
        Win32Gateway win32, IStructuredLogger logger, int maxButtons = 256)
    {
        _win32 = win32;
        _logger = logger;
        _maxButtons = maxButtons;
    }

    public ScanSnapshot Scan()
    {
        var raw = new List<TrayIconEntry>();
        raw.AddRange(ScanRegion("visible"));
        raw.AddRange(ScanRegion("overflow"));

        // Win11 exposes the same icon set in both toolbars. Dedupe by identity.
        var seen = new HashSet<string>();
        var started = new Dictionary<int, DateTime>();
        var unique = new List<TrayIconEntry>();
        foreach (var icon in raw)
        {
            if (!seen.Add(icon.IdentityKey)) continue;
            if (!started.TryGetValue(icon.Pid, out var time))
                started[icon.Pid] = time = _win32.ProcessStartedUtc(icon.Pid);
            unique.Add(icon with { ProcessStartTime = time });
        }

        ResolveShellIconRects(unique);

        _logger.Log("info", "scan_completed", new Dictionary<string, object?>
        {
            ["raw"] = raw.Count,
            ["unique"] = unique.Count,
            ["engine"] = "classic",
        });

        return new ScanSnapshot
        {
            CapturedAt = DateTime.UtcNow,
            Engine = "classic",
            Icons = unique,
            Diagnostic = raw.Count != unique.Count
                ? $"deduplicated {raw.Count - unique.Count} entries (unified tray model)"
                : null,
        };
    }

    /// <summary>
    /// Gives every Windows shell icon its own on-screen rectangle.
    ///
    /// Shell_NotifyIconGetRect matches the icon by (hWnd, uID) and several
    /// shell icons share uID 0, so the lookup resolves them all to the first
    /// registered one and reports the whole strip. The shell paints its icons
    /// in a fixed order, so the rectangle of the last icon with a unique id
    /// plus the slot pitch gives the position of each shell entry.
    /// </summary>
    private void ResolveShellIconRects(List<TrayIconEntry> icons)
    {
        var shell = icons.Where(i => i.IsShellIcon).ToList();
        if (shell.Count == 0) return;

        // Slots of the icons the shell could resolve on its own.
        var resolved = icons
            .Where(i => !i.IsShellIcon && i.HasScreenRect)
            .OrderBy(i => i.ScreenLeft)
            .ToList();
        if (resolved.Count == 0) return;

        var pitch = resolved[0].ScreenWidth;
        if (pitch <= 0) return;

        // The shell icons sit after the last third-party icon.
        var lastRight = resolved[^1].ScreenLeft + resolved[^1].ScreenWidth;
        var rowTop = resolved[^1].ScreenTop;
        var rowHeight = resolved[^1].ScreenHeight;

        for (var i = 0; i < shell.Count; i++)
        {
            var entry = shell[i];
            if (entry.HasScreenRect) continue;   // already resolved

            var left = lastRight + i * pitch;
            entry = entry with
            {
                ScreenLeft = left,
                ScreenTop = rowTop,
                ScreenWidth = pitch,
                ScreenHeight = rowHeight,
            };
            var index = icons.IndexOf(shell[i]);
            if (index >= 0) icons[index] = entry;
        }
    }

    private IEnumerable<TrayIconEntry> ScanRegion(string region)
    {
        var toolbars = FindToolbars(region);
        if (toolbars.Count == 0)
        {
            _logger.Log("warn", "toolbar_not_found",
                new Dictionary<string, object?> { ["region"] = region });
            yield break;
        }

        var toolbar = toolbars[0];
        int count;
        try { count = _win32.ButtonCount(toolbar); }
        catch (NativeCallException ex)
        {
            _logger.Log("error", "button_count_failed",
                new Dictionary<string, object?> { ["error"] = ex.Message });
            yield break;
        }
        if (count == 0) yield break;
        count = Math.Min(count, _maxButtons);

        var explorerPid = _win32.WindowPid(toolbar);
        var handle = _win32.OpenExplorer(explorerPid);
        var remote = _win32.AllocRemote(handle, Math.Max(
            Marshal.SizeOf<Win32.TBBUTTON>(), 512));
        try
        {
            for (var i = 0; i < count; i++)
            {
                if (!_win32.TryGetButton(toolbar, i, remote)) continue;

                var button = _win32.ReadRemote<Win32.TBBUTTON>(handle, remote);
                if (button.dwData == 0) continue;

                var data = _win32.ReadRemote<Win32.TRAYDATA>(handle, button.dwData);
                if (data.hwnd == 0 || !_win32.IsWindow(data.hwnd)) continue;

                var pid = _win32.WindowPid(data.hwnd);
                var path = pid > 0 ? _win32.ProcessPath(pid) : string.Empty;
                var tooltip = _win32.ReadRemoteString(handle, button.iString);
                var windowClass = _win32.ClassName(data.hwnd);

                // Windows' own tray icons (volume / network / battery / bluetooth)
                // are registered by explorer.exe. Their owner window carries a
                // public shell class name, which is how we tell them apart from
                // a third-party app that merely happens to run under explorer.
                var shellName = ShellIconClassifier.ResolveName(windowClass, data.uId, data.uCallbackMessage);
                var processName = Path.GetFileNameWithoutExtension(path);

                // Windows' own programs (Task Manager, the shell host, ...)
                // cannot be hidden either.
                if (shellName is null && ShellIconClassifier.IsSystemProcess(processName))
                    shellName = processName + "（系统）";

                var rect = _win32.IconScreenRect(data.hwnd, data.uId);
                var hasRect = rect is not null && rect.Value.Width <= 96 && rect.Value.Height <= 96;

                yield return new TrayIconEntry
                {
                    HWnd = data.hwnd,
                    UId = data.uId,
                    CallbackMessage = data.uCallbackMessage,
                    IconHandle = data.hIcon,
                    Pid = pid,
                    ProcessName = processName,
                    ExecutablePath = path,
                    Tooltip = tooltip,
                    WindowClass = windowClass,
                    Region = region == "overflow" ? IconRegion.Overflow : IconRegion.Visible,
                    IsSystemIcon = string.Equals(
                        Path.GetFileName(path), "explorer.exe", StringComparison.OrdinalIgnoreCase),
                    IsShellIcon = shellName is not null,
                    ShellIconName = shellName ?? string.Empty,
                    ScreenLeft = hasRect ? rect!.Value.Left : 0,
                    ScreenTop = hasRect ? rect!.Value.Top : 0,
                    ScreenWidth = hasRect ? rect!.Value.Width : 0,
                    ScreenHeight = hasRect ? rect!.Value.Height : 0,
                };
            }
        }
        finally
        {
            _win32.FreeRemote(handle, remote);
            Win32.CloseHandle(handle);
        }
    }

    private List<nint> FindToolbars(string region)
    {
        var result = new List<nint>();
        if (region == "visible")
        {
            var tray = _win32.FindWindow("Shell_TrayWnd");
            if (tray == 0) return result;
            var notify = _win32.FindWindow("TrayNotifyWnd", tray);
            if (notify == 0) return result;
            var pager = _win32.FindWindow("SysPager", notify);
            if (pager != 0)
            {
                var tb = _win32.FindWindow("ToolbarWindow32", pager);
                if (tb != 0) result.Add(tb);
            }
            var direct = _win32.FindWindow("ToolbarWindow32", notify);
            if (direct != 0 && !result.Contains(direct)) result.Add(direct);
        }
        else
        {
            var overflow = _win32.FindWindow("NotifyIconOverflowWindow");
            if (overflow != 0)
            {
                var tb = _win32.FindWindow("ToolbarWindow32", overflow);
                if (tb != 0) result.Add(tb);
            }
        }
        return result;
    }
}
