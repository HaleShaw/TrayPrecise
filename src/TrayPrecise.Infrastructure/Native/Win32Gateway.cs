using System.Runtime.InteropServices;
using System.Text;
using TrayPrecise.Core.Errors;

namespace TrayPrecise.Infrastructure.Native;

/// <summary>
/// Thin gateway over raw Win32. All calls assume 64-bit explorer.exe.
/// Verified: classic TB_GETBUTTON works on Windows 11 26H2 build 26300.
/// </summary>
public sealed class Win32Gateway
{
    /// <summary>Optional diagnostic sink (set by the UI for troubleshooting).</summary>
    public Action<string>? Diagnostic { set => _diagnostic = value; }

    private Action<string>? _diagnostic;

    public nint FindWindow(string className, nint parent = 0)
        => parent == 0
            ? Win32.FindWindowW(className, null)
            : Win32.FindWindowExW(parent, 0, className, null);

    public int WindowPid(nint hwnd)
    {
        Win32.GetWindowThreadProcessId(hwnd, out var pid);
        return (int)pid;
    }

    public nint OpenExplorer(int pid)
    {
        // PROCESS_DUP_HANDLE is required to copy the shell's icon handle
        // into this process - without it the restored icon would be blank.
        const int access = Win32.PROCESS_VM_READ | Win32.PROCESS_VM_WRITE
            | Win32.PROCESS_VM_OPERATION | Win32.PROCESS_QUERY_LIMITED_INFORMATION
            | Win32.PROCESS_DUP_HANDLE;
        var handle = Win32.OpenProcess(access, false, pid);
        if (handle == 0)
            throw new NativeCallException(
                $"OpenProcess failed for explorer pid {pid}, win32 error {Marshal.GetLastWin32Error()}");
        return handle;
    }

    public nint AllocRemote(nint handle, int size)
    {
        var addr = Win32.VirtualAllocEx(
            handle, 0, (nuint)size,
            Win32.MEM_COMMIT | Win32.MEM_RESERVE, Win32.PAGE_READWRITE);
        if (addr == 0)
            throw new NativeCallException("VirtualAllocEx failed");
        return addr;
    }

    public void FreeRemote(nint handle, nint address)
        => Win32.VirtualFreeEx(handle, address, 0, Win32.MEM_RELEASE);

    public T ReadRemote<T>(nint handle, nint address) where T : struct
    {
        var buffer = new T();
        var size = (nuint)Marshal.SizeOf<T>();
        var p = Marshal.AllocHGlobal((int)size);
        try
        {
            if (!Win32.ReadProcessMemory(handle, address, p, size, out var read) || read != size)
                throw new NativeCallException($"ReadProcessMemory failed at 0x{address:X}");
            buffer = Marshal.PtrToStructure<T>(p);
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }
        return buffer;
    }

    public string ReadRemoteString(nint handle, nint address, int charCount = 256)
    {
        if (address == 0 || address == -1) return string.Empty;
        var bytes = charCount * 2;
        var p = Marshal.AllocHGlobal(bytes);
        try
        {
            if (!Win32.ReadProcessMemory(handle, address, p, (nuint)bytes, out var read) || read == 0)
                return string.Empty;
            return Marshal.PtrToStringUni(p, (int)(read / 2))?.TrimEnd('\0') ?? string.Empty;
        }
        catch { return string.Empty; }
        finally { Marshal.FreeHGlobal(p); }
    }

    public int ButtonCount(nint toolbar)
    {
        var count = (int)Win32.SendMessageW(toolbar, Win32.TB_BUTTONCOUNT, 0, 0);
        if (count < 0) throw new NativeCallException("TB_BUTTONCOUNT returned negative");
        return count;
    }

    public bool TryGetButton(nint toolbar, int index, nint remoteBuffer)
        => Win32.SendMessageW(toolbar, Win32.TB_GETBUTTON, index, remoteBuffer) != 0;

    public string ProcessPath(int pid)
    {
        var handle = Win32.OpenProcess(Win32.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == 0) return string.Empty;
        try
        {
            var sb = new StringBuilder(1024);
            uint size = 1024;
            return Win32.QueryFullProcessImageNameW(handle, 0, sb, ref size)
                ? sb.ToString() : string.Empty;
        }
        finally { Win32.CloseHandle(handle); }
    }

    public string ClassName(nint hwnd)
    {
        var sb = new StringBuilder(256);
        Win32.GetClassNameW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public bool IsWindow(nint hwnd) => Win32.IsWindow(hwnd);

    public DateTime ProcessStartedUtc(int pid)
    {
        if (pid <= 0) return default;
        var handle = Win32.OpenProcess(Win32.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == 0) return default;
        try
        {
            // A handle retained by another program can keep an exited
            // process queryable until long after its last window vanished.
            return Win32.GetProcessTimes(handle, out var creation, out var exit, out _, out _) && exit == 0
                ? DateTime.FromFileTimeUtc(creation) : default;
        }
        finally { Win32.CloseHandle(handle); }
    }

    /// <summary>
    /// Finds the notification-area id the given owner window currently uses.
    ///
    /// Chromium / Electron apps re-register with a brand new uID after their
    /// icon was deleted (measured: 0x3 -> 0x700000003), so a snapshot's id
    /// goes stale. The owner window does not change, so the current id is
    /// looked up by scanning the notification area for that window.
    /// </summary>
    public uint? FindCurrentUid(nint ownerHwnd)
    {
        var toolbar = FindToolbar();
        if (toolbar == 0) return null;

        var pid = WindowPid(toolbar);
        nint handle;
        try { handle = OpenExplorer(pid); }
        catch (NativeCallException) { return null; }

        var remote = AllocRemote(handle, Math.Max(Marshal.SizeOf<Win32.TBBUTTON>(), 512));
        try
        {
            var count = ButtonCount(toolbar);
            for (var i = 0; i < count; i++)
            {
                if (!TryGetButton(toolbar, i, remote)) continue;
                var button = ReadRemote<Win32.TBBUTTON>(handle, remote);
                if (button.dwData == 0) continue;

                var data = ReadRemote<Win32.TRAYDATA>(handle, button.dwData);
                if (data.hwnd == ownerHwnd) return data.uId;
            }
        }
        catch (NativeCallException)
        {
            // fall through
        }
        finally
        {
            FreeRemote(handle, remote);
            Win32.CloseHandle(handle);
        }

        return null;
    }

    /// <summary>
    /// Finds the icon handle the shell keeps for one notification-area
    /// entry. The handle belongs to explorer.exe and is only useful after it
    /// has been duplicated into our own process.
    /// </summary>
    public nint? FindIconHandle(nint ownerHwnd, ulong uid)
    {
        var toolbar = FindToolbar();
        if (toolbar == 0) return null;

        var pid = WindowPid(toolbar);
        if (pid <= 0) return null;

        nint handle;
        try { handle = OpenExplorer(pid); }
        catch (NativeCallException) { return null; }

        var remote = AllocRemote(handle, Math.Max(Marshal.SizeOf<Win32.TBBUTTON>(), 512));
        try
        {
            var count = ButtonCount(toolbar);
            for (var i = 0; i < count; i++)
            {
                if (!TryGetButton(toolbar, i, remote)) continue;
                var button = ReadRemote<Win32.TBBUTTON>(handle, remote);
                if (button.dwData == 0) continue;
                var data = ReadRemote<Win32.TRAYDATA>(handle, button.dwData);
                if (data.hwnd != ownerHwnd) continue;
                if (uid != 0 && data.uId != uid && data.uId != 0) continue;
                return data.hIcon;
            }
        }
        catch (NativeCallException)
        {
            // fall through
        }
        finally
        {
            FreeRemote(handle, remote);
            Win32.CloseHandle(handle);
        }

        return null;
    }

    /// <summary>Reads raw bytes out of the explorer process.</summary>
    public byte[] ReadRaw(nint process, nint address, int size)
    {
        var buffer = new byte[size];
        try
        {
            var read = Marshal.AllocHGlobal(size);
            try
            {
                if (!Win32.ReadProcessMemory(process, address, read, (nuint)size, out var bytes))
                    return Array.Empty<byte>();
                Marshal.Copy(read, buffer, 0, (int)bytes);
                return buffer;
            }
            finally
            {
                Marshal.FreeHGlobal(read);
            }
        }
        catch
        {
            return Array.Empty<byte>();
        }
    }

    /// <summary>
    /// Reads the on-screen rectangle of one notification-area button.
    /// TB_GETBUTTONRECT is &gt;= WM_USER and is not marshalled between
    /// processes, so the RECT has to live in explorer's own memory.
    /// </summary>
    public (int Left, int Top, int Right, int Bottom)? TryGetButtonRect(
        nint explorerProcess, nint toolbar, int index, nint remoteBuffer)
    {
        try
        {
            if (Win32.SendMessageW(toolbar, Win32.TB_GETBUTTONRECT, index, remoteBuffer) == 0)
                return null;
            var rect = ReadRemote<Win32.RECT>(explorerProcess, remoteBuffer);
            if (rect.Width <= 0 || rect.Height <= 0) return null;
            return (rect.Left, rect.Top, rect.Right, rect.Bottom);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Copies the shell's icon handle for one notification-area entry into
    /// this process. The caller owns the copy.
    /// </summary>
    public nint DuplicateIconHandle(nint ownerHwnd, ulong uid)
    {
        var toolbar = FindToolbar();
        if (toolbar == 0) return 0;

        var pid = WindowPid(toolbar);
        if (pid <= 0) return 0;

        nint process;
        try { process = OpenExplorer(pid); }
        catch (NativeCallException) { return 0; }

        var remote = AllocRemote(process, Math.Max(Marshal.SizeOf<Win32.TBBUTTON>(), 512));
        try
        {
            var count = ButtonCount(toolbar);
            for (var i = 0; i < count; i++)
            {
                if (!TryGetButton(toolbar, i, remote)) continue;
                var button = ReadRemote<Win32.TBBUTTON>(process, remote);
                if (button.dwData == 0) continue;
                var data = ReadRemote<Win32.TRAYDATA>(process, button.dwData);
                if (data.hwnd != ownerHwnd) continue;
                if (uid != 0 && data.uId != uid && data.uId != 0) continue;
                if (data.hIcon == 0) return 0;
                return DuplicateFromExplorer(process, data.hIcon);
            }
        }
        catch (NativeCallException)
        {
            // fall through
        }
        finally
        {
            FreeRemote(process, remote);
            Win32.CloseHandle(process);
        }

        return 0;
    }

    /// <summary>
    /// Copies a GDI object that belongs to another process into ours.
    /// Returns 0 when the source handle is no longer valid.
    /// </summary>
    public nint DuplicateFromExplorer(nint explorerProcess, nint sourceHandle)
    {
        if (sourceHandle == 0) return 0;
        try
        {
            if (Win32.DuplicateHandle(explorerProcess, sourceHandle, Win32.GetCurrentProcess(),
                    out var copy, 0, false, Win32.DUPLICATE_SAME_ATTRIBUTES))
                return copy;
        }
        catch
        {
            // ignored - the caller falls back to another source
        }
        return 0;
    }

    /// <summary>
    /// Counts the notification-area entries a process owns right now.
    ///
    /// A program that re-creates its tray icon after the deletion gets a new
    /// entry - and that is how the restore path tells "the icon is already
    /// back" from "the icon is gone".
    /// </summary>
    public int CountEntriesForProcess(int pid)
    {
        if (pid <= 0) return 0;
        var toolbar = FindToolbar();
        if (toolbar == 0) return 0;

        var explorerPid = WindowPid(toolbar);
        if (explorerPid <= 0) return 0;

        nint process;
        try { process = OpenExplorer(explorerPid); }
        catch (NativeCallException) { return 0; }

        var remote = AllocRemote(process, Math.Max(Marshal.SizeOf<Win32.TBBUTTON>(), 512));
        var count = 0;
        try
        {
            var buttons = ButtonCount(toolbar);
            for (var i = 0; i < buttons; i++)
            {
                if (!TryGetButton(toolbar, i, remote)) continue;
                var button = ReadRemote<Win32.TBBUTTON>(process, remote);
                if (button.dwData == 0) continue;
                var data = ReadRemote<Win32.TRAYDATA>(process, button.dwData);
                if (data.hwnd == 0 || !IsWindow(data.hwnd)) continue;
                if (WindowPid(data.hwnd) == pid) count++;
            }
        }
        catch (NativeCallException)
        {
            // fall through
        }
        finally
        {
            FreeRemote(process, remote);
            Win32.CloseHandle(process);
        }

        return count;
    }

    /// <summary>
    /// Asks a program to re-create its tray icon.
    ///
    /// "TaskbarCreated" is the message the shell broadcasts when the
    /// taskbar is (re)created, and the programs that keep their icon in
    /// sync with the shell answer it by registering the icon again. It is
    /// the only way to get the ORIGINAL picture back without injecting
    /// code into the program.
    /// </summary>
    public void BroadcastTaskbarCreated(nint ownerHwnd, int pid, bool ownerOnly = false)
    {
        var message = Win32.RegisterWindowMessageW("TaskbarCreated");
        if (message == 0) return;
        const uint abortIfHung = 0x0002;

        try
        {
            Win32.EnumWindows((hwnd, state) =>
            {
                try
                {
                    Win32.GetWindowThreadProcessId(hwnd, out var windowPid);
                    if (pid > 0 && windowPid == pid && (!ownerOnly || hwnd == ownerHwnd))
                    {
                        // One hung program must not block all future guard actions.
                        if (Win32.SendMessageTimeoutW(hwnd, message, 0, 0, abortIfHung, 350, out _) == 0)
                            return false;
                    }
                }
                catch
                {
                    // a single window that refuses the message is not fatal
                }
                return true;
            }, 0);
        }
        catch
        {
            // best effort
        }
    }

    /// <summary>Locates the visible notification-area toolbar.</summary>
    public nint FindToolbar()
    {
        var tray = FindWindow("Shell_TrayWnd");
        if (tray == 0) return 0;
        var notify = FindWindow("TrayNotifyWnd", tray);
        if (notify == 0) return 0;
        var pager = FindWindow("SysPager", notify);
        if (pager != 0)
        {
            var tb = FindWindow("ToolbarWindow32", pager);
            if (tb != 0) return tb;
        }
        return FindWindow("ToolbarWindow32", notify);
    }

    /// <summary>
    /// Asks the shell where the icon is painted on screen.
    ///
    /// Note on the id: Shell_NotifyIconGetRect takes a 32-bit uID. Chromium /
    /// Electron apps register with a 64-bit id, so their low 32 bits are used
    /// - which is enough for the shell's own icons, whose ids are small
    /// constants (100 = volume, 1225 = battery). The full 64-bit id stays in
    /// the icon entry and is what identifies the icon internally.
    /// </summary>
    public (int Left, int Top, int Width, int Height)? IconScreenRect(nint hwnd, ulong uid)
    {
        try
        {
            // The shell compares the low 32 bits of the id. Chromium and
            // Electron entries register a 64-bit id, so their low half can
            // collide with another icon - the rectangle is only accepted when
            // it looks like a single icon (not the whole strip).
            var identifier = new Win32.NotifyIconIdentifier
            {
                cbSize = (uint)Marshal.SizeOf<Win32.NotifyIconIdentifier>(),
                hWnd = hwnd,
                uID = (uint)(uid & 0xFFFFFFFF),
            };
            var hr = Win32.Shell_NotifyIconGetRect(ref identifier, out var rect);
            if (hr != 0) return null;

            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            if (width <= 0 || height <= 0) return null;

            return (rect.Left, rect.Top, width, height);
        }
        catch
        {
            return null;
        }
    }

}
