using System.Runtime.InteropServices;
using TrayPrecise.Core.Abstractions;
using TrayPrecise.Core.Errors;
using TrayPrecise.Core.Models;
using TrayPrecise.Infrastructure.Configuration;
using TrayPrecise.Infrastructure.Native;

namespace TrayPrecise.Infrastructure.Enumeration;

/// <summary>
/// Applies hide actions and persists a full recovery snapshot BEFORE each action.
///
/// Verified on Windows 11 26H2 build 26300 (tools/probe/real_icon_roundtrip.py):
///   - NIM_MODIFY/NIS_HIDDEN cross-process returns TRUE but is IGNORED.
///   - NIM_DELETE cross-process WORKS; NIM_ADD with the saved HICON/callback
///     restores the icon. No DLL injection or PDB symbols needed.
/// </summary>
public sealed class HideService : IHideService
{
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private readonly Win32Gateway _win32;
    private readonly AppOptions _options;
    private readonly IStructuredLogger _logger;
    private readonly IActivityRepository _activity;
    private readonly object _gate = new();
    private List<RecoveryRecord> _records = new();

    public IReadOnlyList<RecoveryRecord> ActiveRecords
    {
        get { lock (_gate) return _records.ToArray(); }
    }

    public HideService(
        Win32Gateway win32,
        AppOptions options,
        IStructuredLogger logger,
        IActivityRepository activity,
        bool cleanUpOnStart = true)
    {
        _win32 = win32;
        _options = options;
        _logger = logger;
        _activity = activity;
        LoadRecords();
        if (cleanUpOnStart) CleanupStale();
    }

    public bool Hide(TrayIconEntry icon, HideMethod method, HideRule? rule = null, int processEntryCount = 0)
        => HideCore(icon, method, rule?.Id, rule?.Name, rule?.Revision ?? 0, processEntryCount, null);

    // Transfer ownership without registering the icon in Explorer, losing
    // the original restore data, or resetting the original hide timestamp.
    public RecoveryRecord? AssignRule(RecoveryRecord record, HideRule rule)
    {
        lock (_gate)
        {
            if (!_records.Contains(record) || record.RuleId == null) return null;
            var next = record with { RuleId = rule.Id, RuleName = rule.Name, RuleRevision = rule.Revision };
            if (next != record) ReplaceRecord(record, next);
            return next;
        }
    }

    public bool Reapply(RecoveryRecord previous, TrayIconEntry icon)
    {
        if (!previous.SameProcess(icon.Pid, icon.ExecutablePath, icon.ProcessStartTime)) return false;
        return HideCore(icon, previous.Method, previous.RuleId, previous.RuleName,
            previous.RuleRevision, previous.ProcessEntryCount, previous);
    }

    private bool HideCore(TrayIconEntry icon, HideMethod method, string? ruleId, string? ruleName,
        long ruleRevision, int processEntryCount, RecoveryRecord? previous)
    {
        if (method != HideMethod.NotifyIconDelete)
            throw new NativeCallException(
                $"Hide method {method} is not implemented in this build; use NotifyIconDelete.");

        // Windows' own tray icons (volume / network / battery / bluetooth) are
        // owned by explorer.exe. Deleting one corrupts the shell's icon set:
        // the volume icon comes back white, stops reacting to clicks and the
        // scroll wheel stops changing the volume. They are never hidden.
        if (icon.IsShellIcon)
        {
            _logger.Log("warn", "hide_refused_shell_icon",
                new Dictionary<string, object?>
                {
                    ["hwnd"] = $"0x{icon.HWnd.ToInt64():X}",
                    ["name"] = icon.ShellIconName,
                    ["class"] = icon.WindowClass,
                });
            return false;
        }

        if (icon.Pid <= 0 || _win32.WindowPid(icon.HWnd) != icon.Pid ||
            (icon.ProcessStartTime != default && _win32.ProcessStartedUtc(icon.Pid) != icon.ProcessStartTime))
        {
            _logger.Log("warn", "hide_skipped_dead_window",
                new Dictionary<string, object?> { ["hwnd"] = $"0x{icon.HWnd.ToInt64():X}" });
            return false;
        }

        var record = new RecoveryRecord
        {
            IdentityKey = icon.IdentityKey,
            HWnd = icon.HWnd,
            UId = icon.UId,
            ProcessName = icon.ProcessName,
            HiddenAt = previous?.HiddenAt ?? DateTime.UtcNow,
            ProcessStartTime = icon.ProcessStartTime,
            WindowClass = icon.WindowClass,
            Method = method,
            CallbackMessage = icon.CallbackMessage,
            IconHandle = icon.IconHandle,
            Tooltip = icon.Tooltip,
            RuleId = ruleId,
            RuleRevision = ruleRevision,
            RuleName = ruleName,
            InstanceFingerprint = icon.InstanceFingerprint,
            InstanceLabel = !string.IsNullOrWhiteSpace(previous?.InstanceLabel)
                ? previous.InstanceLabel : icon.InstanceLabel,
            ExecutablePath = icon.ExecutablePath,
            IsShellIcon = icon.IsShellIcon,
            // Explorer stores the owning process's icon handle in TRAYDATA.
            // For most apps that handle is usable across processes, but some
            // (Electron apps such as QQ) leave the slot empty. Remember which
            // case we hit so the restore path can pick the right strategy.
            HasUsableIconHandle = icon.IconHandle != 0,
            Pid = icon.Pid,
            ProcessEntryCount = processEntryCount,
        };

        // Persist BEFORE the destructive call.
        lock (_gate)
        {
            // A restore can cancel a pending replay. Never replace an unrelated
            // record when a handle has been reused by another window.
            previous ??= _records.FirstOrDefault(r => r.IdentityKey == icon.IdentityKey);
            if (previous != null && (!_records.Contains(previous) ||
                !previous.SameProcess(icon.Pid, icon.ExecutablePath, icon.ProcessStartTime))) return false;
            if (_records.Any(r => r.IdentityKey == record.IdentityKey && r != previous)) return false;
            ReplaceRecord(previous, record);
        }

        var nid = new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hwnd = icon.HWnd,
            uID = icon.UId,
        };
        var ok = Shell_NotifyIcon(NIM_DELETE, ref nid) != 0;

        // Verify the icon actually disappeared; Win11 can silently ignore calls.
        if (ok)
        {
            Thread.Sleep(80);
            ok = !IsPresent(icon.HWnd, icon.UId);
        }

        if (!ok)
        {
            lock (_gate)
            {
                if (_records.Contains(record)) ReplaceRecord(record, previous);
            }
            _logger.Log("error", "hide_failed", new Dictionary<string, object?>
            {
                ["hwnd"] = $"0x{icon.HWnd.ToInt64():X}",
                ["uid"] = icon.UId,
                ["pid"] = icon.Pid,
            });
        }
        else
        {
            _activity.Append(new ActivityEvent
            {
                Id = Guid.NewGuid().ToString("N"),
                Timestamp = DateTime.UtcNow,
                Type = previous == null ? ActivityType.Hide : ActivityType.GuardReapply,
                Title = previous == null ? $"隐藏图标 · {icon.ProcessName}" : $"重新隐藏 · {icon.ProcessName}",
                Detail = previous != null ? "检测到托盘图标重新出现，已按原设置隐藏并更新恢复快照。"
                    : string.IsNullOrEmpty(record.RuleName)
                    ? "手动隐藏，已保存完整恢复快照。"
                    : $"规则「{record.RuleName}」命中，已保存完整恢复快照。",
                Metadata = new Dictionary<string, string>
                {
                    ["PID"] = icon.Pid.ToString(),
                    ["HWND"] = $"0x{icon.HWnd.ToInt64():X}",
                    ["uID"] = icon.UId.ToString(),
                },
            });
        }

        return ok;
    }

    public bool Restore(RecoveryRecord record)
    {
        if (!ActiveRecords.Contains(record)) return false;
        if (!IsCurrentProcess(record))
        {
            Forget(record);
            return false;
        }
        // During a resume the process can be alive while its owner window
        // is unavailable. Keep the snapshot until the icon actually returns.
        if (_win32.WindowPid(record.HWnd) != record.Pid) return false;

        // A program re-creates its tray icon by itself as soon as the icon
        // is deleted - and then the icon is ALREADY back, with the picture
        // the program drew. Registering our own icon on top of that replaces
        // the good entry with one the notification area does not paint:
        // that is exactly the transparent placeholder that was reported.
        if (IsIconBack(record))
        {
            Forget(record);
            LogRestored(record, "程序已自行重建图标，保留其原始图像");
            return true;
        }

        // Ask the program to re-create the icon. "TaskbarCreated" is the
        // message the shell broadcasts when the taskbar comes back, and the
        // programs that keep their icon in sync with the shell answer it by
        // registering the icon again - with their own picture.
        // A process may own multiple tray windows. Do not ask its other
        // hidden windows to re-register when restoring a single instance.
        bool siblingHidden = ActiveRecords.Any(r => r != record && r.Pid == record.Pid);
        _win32.BroadcastTaskbarCreated(record.HWnd, record.Pid, ownerOnly: siblingHidden);
        // Most owners respond synchronously. Keep the full grace period
        // for slow ones without imposing it on every icon in a large rule.
        foreach (int delay in new[] { 40, 160, 500 })
        {
            Thread.Sleep(delay);
            if (!IsIconBack(record)) continue;
            Forget(record);
            LogRestored(record, "程序已按通知重建图标");
            return true;
        }

        // A window could have exited or changed ownership during the wait.
        if (_win32.WindowPid(record.HWnd) != record.Pid || !IsCurrentProcess(record)) return false;

        // The hIcon stored in TRAYDATA belongs to explorer.exe. The shell
        // copies the icon out of the SENDER's address space when the entry
        // is created, and a handle that explorer owns can never be duplicated
        // out of our process - registering it restores the icon as a blank /
        // transparent placeholder. That is exactly the symptom reported for
        // QQ and a few other apps.
        //
        // The only correct source is an icon THIS process owns:
        //   1. the icon resource of the owning executable (ExtractIconEx)
        //   2. otherwise the shell's own icon for that file
        // The foreign handle is never registered.
        var flags = NIF_MESSAGE | NIF_TIP;
        var iconHandle = nint.Zero;
        var strategy = "none";

        // ExtractIconEx hands out an icon that belongs to THIS process,
        // which is what the shell needs: it copies the picture out of the
        // caller. SHGetFileInfo returns the shell's shared handle, and a
        // copy of that one comes back as a blank placeholder - which is
        // exactly what the notification area showed for QQ.
        iconHandle = TrayIconFactory.FromExecutable(record.ExecutablePath);
        if (iconHandle != 0) strategy = "rebuilt_from_exe";

        if (iconHandle == 0)
        {
            iconHandle = TrayIconFactory.FromShell(record.ExecutablePath);
            if (iconHandle != 0) strategy = "rebuilt_from_shell";
        }

        if (iconHandle != 0) flags |= NIF_ICON;
        else strategy = "no_icon";

        var nid = new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hwnd = record.HWnd,
            uID = record.UId,
            uFlags = flags,
            uCallbackMessage = record.CallbackMessage,
            hIcon = iconHandle,
            szTip = record.Tooltip,
        };
        var ok = Shell_NotifyIcon(NIM_ADD, ref nid) != 0;

        if (ok)
        {
            Thread.Sleep(80);
            ok = IsPresent(record.HWnd, record.UId);
        }

        if (ok)
        {
            Forget(record);
            _activity.Append(new ActivityEvent
            {
                Id = Guid.NewGuid().ToString("N"),
                Timestamp = DateTime.UtcNow,
                Type = ActivityType.Restore,
                Title = $"恢复图标 · {record.ProcessName}",
                Detail = $"通过 NIM_ADD 重建（图标来源：{strategy}）。",
                Metadata = new Dictionary<string, string>
                {
                    ["HWND"] = $"0x{record.HWnd.ToInt64():X}",
                    ["uID"] = record.UId.ToString(),
                    ["icon"] = strategy,
                },
            });
        }
        else
        {
            _logger.Log("error", "restore_failed", new Dictionary<string, object?>
            {
                ["identity"] = record.IdentityKey,
                ["strategy"] = strategy,
            });
        }

        if (iconHandle != 0)
            DestroyIcon(iconHandle);

        return ok;
    }

    /// <summary>
    /// True when the program has the icon back on its own.
    ///
    /// Either the very same owner window owns an entry again, or the
    /// single-icon process has a replacement window (Electron). A sibling
    /// icon alone cannot establish that a multi-icon restore succeeded.
    /// </summary>
    private bool IsIconBack(RecoveryRecord record)
    {
        if (_win32.FindCurrentUid(record.HWnd) is not null) return true;

        if (record.ProcessEntryCount == 1 && !ActiveRecords.Any(r => r != record && r.Pid == record.Pid) &&
            _win32.CountEntriesForProcess(record.Pid) >= 1)
            return true;

        return false;
    }

    /// <summary>Writes the restore event with the way the icon came back.</summary>
    private void LogRestored(RecoveryRecord record, string how)
    {
        _activity.Append(new ActivityEvent
        {
            Id = Guid.NewGuid().ToString("N"),
            Timestamp = DateTime.UtcNow,
            Type = ActivityType.Restore,
            Title = $"恢复图标 · {record.ProcessName}",
            Detail = how,
            Metadata = new Dictionary<string, string>
            {
                ["HWND"] = $"0x{record.HWnd.ToInt64():X}",
                ["uID"] = record.UId.ToString(),
            },
        });
    }

    public void RestoreAll()
    {
        var count = 0;
        foreach (var record in ActiveRecords.ToArray())
            if (Restore(record)) count++;

        _activity.Append(new ActivityEvent
        {
            Id = Guid.NewGuid().ToString("N"),
            Timestamp = DateTime.UtcNow,
            Type = ActivityType.RestoreAll,
            Title = "全部恢复",
            Detail = $"本次恢复 {count} 个图标。",
        });
    }

    public bool IsHidden(string identityKey)
    {
        lock (_gate) return _records.Any(r => r.IdentityKey == identityKey);
    }

    // An HWND can disappear during sleep, while the same process is still
    // about to register a replacement. Only a confirmed exit or PID reuse
    // retires its intent. A transient access failure is not evidence of exit.
    public int CleanupStale()
    {
        int removed = 0;
        foreach (var record in ActiveRecords)
        {
            if (IsCurrentProcess(record) || !Forget(record)) continue;
            removed++;
            _activity.Append(new ActivityEvent
            {
                Id = Guid.NewGuid().ToString("N"),
                Timestamp = DateTime.UtcNow,
                Type = ActivityType.RestoreAll,
                Title = $"图标消失 · {record.ProcessName}",
                Detail = "原进程已退出，已清理对应的隐藏记录。",
            });
        }
        return removed;
    }

    private bool IsCurrentProcess(RecoveryRecord record)
    {
        if (record.Pid <= 0 || record.IsShellIcon) return false;
        var started = _win32.ProcessStartedUtc(record.Pid);
        if (started != default) return record.SameProcess(record.Pid, null, started);
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(record.Pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; }
        catch (InvalidOperationException) { return true; }
    }

    public bool Forget(RecoveryRecord record)
    {
        lock (_gate)
        {
            if (!_records.Contains(record)) return false;
            ReplaceRecord(record, null);
            return true;
        }
    }

    private void ReplaceRecord(RecoveryRecord? oldRecord, RecoveryRecord? newRecord)
    {
        var next = new List<RecoveryRecord>(_records);
        if (oldRecord != null) next.Remove(oldRecord);
        if (newRecord != null) next.Add(newRecord);
        JsonStore.Save(_options.RecoveryPath, next);
        _records = next;
    }

    private void LoadRecords()
    {
        _records = JsonStore.Load<List<RecoveryRecord>>(_options.RecoveryPath, new List<RecoveryRecord>());
    }

    private static bool IsPresent(nint hwnd, uint uid)
    {
        var ident = new NotifyIconIdentifier
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconIdentifier>(),
            hWnd = hwnd,
            uID = uid,
        };
        return Shell_NotifyIconGetRect(ref ident, out _) == 0;
    }

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int Shell_NotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern int Shell_NotifyIconGetRect(
        ref NotifyIconIdentifier identifier, out Rect rect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint icon);

    /// <summary>
    /// NOTIFYICONDATA as the shell expects it.
    ///
    /// The id is a 32 bit UINT. When the field was 64 bits wide the shell
    /// read the FLAGS out of the high word of the id - so an id such as
    /// 0x800100000003 turned into the flags 0x8001, which do not contain
    /// NIF_ICON, and the restored icon came back as a transparent
    /// placeholder. That is the reason the icons of the other programs
    /// came back blank while the ones with a "lucky" id did not.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public nint hwnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }
}
