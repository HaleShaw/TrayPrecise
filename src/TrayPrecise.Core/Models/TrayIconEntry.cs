namespace TrayPrecise.Core.Models;

/// <summary>
/// Identity of one notification-area icon. Identity key is (HWnd, UId);
/// Pid/Path/StartTime are used for rule matching and cross-validation.
/// </summary>
public sealed record TrayIconEntry
{
    public required nint HWnd { get; init; }

    /// <summary>
    /// The notification-area id. It is a 32 bit UINT - the very value the
    /// program registered with. (Chromium / Electron programs all use a
    /// small id such as 3, which is why the owner HWND - not the id - is
    /// the identity of an entry.)
    /// </summary>
    public required uint UId { get; init; }
    public Guid GuidItem { get; init; }
    public required int Pid { get; init; }
    public required string ProcessName { get; init; }
    public required string ExecutablePath { get; init; }
    public DateTime ProcessStartTime { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string CommandLine { get; init; } = string.Empty;
    public string WindowTitle { get; init; } = string.Empty;
    public string Tooltip { get; init; } = string.Empty;
    public string WindowClass { get; init; } = string.Empty;
    public uint CallbackMessage { get; init; }
    public nint IconHandle { get; init; }
    public IconRegion Region { get; init; }
    public bool IsSystemIcon { get; init; }

    /// <summary>
    /// True when the icon belongs to a Windows shell component (volume,
    /// network, battery, bluetooth, clock). Such icons are owned by
    /// explorer.exe and must never be hidden: deleting them corrupts the
    /// shell's own state, which is why the volume icon turns white and
    /// stops reacting to clicks and the scroll wheel afterwards.
    /// </summary>
    public bool IsShellIcon { get; init; }

    /// <summary>
    /// Human-readable name of a shell icon, e.g. "音量" / "网络" / "电池".
    /// Empty for ordinary third-party icons.
    /// </summary>
    public string ShellIconName { get; init; } = string.Empty;

    /// <summary>
    /// On-screen rectangle of the icon, as reported by
    /// Shell_NotifyIconGetRect. Used to capture the artwork the taskbar
    /// really shows. Zero when the icon could not be located.
    /// </summary>
    public int ScreenLeft { get; init; }
    public int ScreenTop { get; init; }
    public int ScreenWidth { get; init; }
    public int ScreenHeight { get; init; }

    /// <summary>True when the icon's on-screen rectangle is known.</summary>
    public bool HasScreenRect => ScreenWidth > 0 && ScreenHeight > 0;

    /// <summary>
    /// QQ number resolved from the per-account partition directory.
    /// Empty when the process is not QQ or no reliable mapping exists.
    /// </summary>
    public string LoginAccount { get; init; } = string.Empty;

    /// <summary>
    /// AutoHotkey script file name parsed from the hidden script window title
    /// (falls back to the command line). Empty for non-AHK processes.
    /// </summary>
    public string ScriptName { get; init; } = string.Empty;

    /// <summary>
    /// The one label of an instance.
    ///
    /// The label is what the row is sorted by, so it has to be identical
    /// whether the icon is currently visible or hidden - otherwise hiding an
    /// icon would move its row to another place in the list. The recovery
    /// record stores exactly this string, which is why the derivation lives
    /// here and not in the view.
    /// </summary>
    public string InstanceLabel =>
        !string.IsNullOrWhiteSpace(LoginAccount) ? (IsQq ? "QQ " + LoginAccount : LoginAccount)
        : !string.IsNullOrWhiteSpace(ScriptName) ? ScriptName
        : !string.IsNullOrWhiteSpace(ShellIconName) ? ShellIconName
        : !string.IsNullOrWhiteSpace(Tooltip) ? Tooltip
        : ProcessName;

    /// <summary>True for QQ, whose tray icons are per account.</summary>
    public bool IsQq => ProcessName.Equals("QQ", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Stable identity of one notification-area entry.
    ///
    /// The owner HWND is the anchor, not the uID: Chromium / Electron apps
    /// re-register with a NEW uID after their icon was deleted (measured:
    /// 0x3 -> 0x700000003), which made a restored icon impossible to find
    /// again. One HWND owns at most one tray entry, so (HWND) alone is a
    /// stable key; the uID is kept for display and for the shell calls.
    /// </summary>
    public string IdentityKey => $"{HWnd.ToInt64():X}";

    /// <summary>
    /// Keep the legacy path, empty argument slot, class and uID format.
    /// Command lines are matched separately and stay out of recovery.json.
    /// </summary>
    public string InstanceFingerprint => $"{ExecutablePath}||{WindowClass}|{UId}";

    public override string ToString() =>
        $"{ProcessName} hwnd=0x{HWnd.ToInt64():X} uid={UId} pid={Pid}";
}

public enum IconRegion
{
    Unknown,
    Visible,
    Overflow,
}

public sealed record ScanSnapshot
{
    public required DateTime CapturedAt { get; init; }
    public required IReadOnlyList<TrayIconEntry> Icons { get; init; }
    public required string Engine { get; init; }
    public string? Diagnostic { get; init; }
}
