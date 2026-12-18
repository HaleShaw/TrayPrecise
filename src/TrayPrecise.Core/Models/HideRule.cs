namespace TrayPrecise.Core.Models;

/// <summary>
/// A rule that hides tray icons. A rule is a set of conditions combined with
/// AND/OR semantics. Identity conflict is refused by the rule engine.
/// </summary>
public sealed record HideRule
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public bool IsEnabled { get; init; } = true;

    // Changes only with the matching criteria or action. A hidden instance
    // remains bound across title changes and transient WMI failures.
    public long Revision { get; init; }
    public RuleMatchMode MatchMode { get; init; } = RuleMatchMode.All;
    public IReadOnlyList<RuleCondition> Conditions { get; init; } = Array.Empty<RuleCondition>();
    public HideAction Action { get; init; } = HideAction.Hide;
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public string? Note { get; init; }

    /// <summary>
    /// Convenience accessor for the exe-path condition used by the repository.
    /// </summary>
    public string ExecutablePath =>
        Conditions.FirstOrDefault(c => c.Field == RuleField.ExePath)?.Value ?? string.Empty;
}

public sealed record RuleCondition
{
    public required RuleField Field { get; init; }
    public required RuleOperator Operator { get; init; }
    public required string Value { get; init; } = string.Empty;

    public string Display =>
        $"{Field} {Operator} {Value}";
}

public enum RuleField
{
    ExePath,
    CommandLine,
    WindowTitle,
    InstanceFingerprint,
    ProcessName,
    UiPid,
}

public enum RuleOperator
{
    Equals,
    NotEquals,
    Contains,
    NotContains,
    ContainsAny,
    Regex,
}

public enum RuleMatchMode
{
    All,
    Any,
}

public enum HideAction
{
    Hide,
    HideAfterConfirm,
}

/// <summary>
/// Written before any hide action so an abnormal exit can be rolled back.
/// </summary>
public sealed record RecoveryRecord
{
    public required string IdentityKey { get; init; }
    public required nint HWnd { get; init; }

    /// <summary>
    /// The notification-area id, exactly as the program registered it.
    /// </summary>
    public required uint UId { get; init; }

    /// <summary>
    /// How many notification-area entries the owning process had when the
    /// icon was hidden.
    ///
    /// Programs re-create their tray icon by themselves as soon as it is
    /// deleted - and then the icon is already back, drawn by the program
    /// itself. The count is what tells the two cases apart: if the process
    /// owns at least as many entries as it did before, the icon is back and
    /// must NOT be registered again.
    /// </summary>
    public int ProcessEntryCount { get; init; }
    public required string ProcessName { get; init; }
    public required DateTime HiddenAt { get; init; }
    public HideMethod Method { get; init; }

    // Snapshot captured from TRAYDATA before NIM_DELETE. Required to restore
    // the icon via NIM_ADD from this process (verified on Win11 26H2).
    public uint CallbackMessage { get; init; }
    public nint IconHandle { get; init; }
    public string Tooltip { get; init; } = string.Empty;
    public string? RuleId { get; init; }
    public long RuleRevision { get; init; }
    public string? RuleName { get; init; }
    public string InstanceFingerprint { get; init; } = string.Empty;

    /// <summary>
    /// Human-facing label captured at hide time (QQ account, AHK script name,
    /// or tooltip) so a hidden row still reads intelligibly.
    /// </summary>
    public string InstanceLabel { get; init; } = string.Empty;

    public string? ExecutablePath { get; init; }

    /// <summary>
    /// Shell icons (volume / network / battery) are never hidden, so no record
    /// is ever created for them. Kept for the guard's safety check.
    /// </summary>
    public bool IsShellIcon { get; init; }

    /// <summary>
    /// True when the snapshot's hIcon was a usable cross-process handle.
    /// Explorer stores its own icon handle in TRAYDATA, but for some icons
    /// (notably Electron apps such as QQ) that slot reads back as 0, which
    /// makes a naive NIM_ADD restore register a blank placeholder.
    /// </summary>
    public bool HasUsableIconHandle { get; init; } = true;

    /// <summary>
    /// The process the icon belonged to. The process keeps running while the
    /// icon is hidden, so the row still shows the real pid.
    /// </summary>
    public int Pid { get; init; }

    // Older snapshots only recorded HiddenAt. A PID can be reused, but
    // the new process cannot have started before the original hide.
    public DateTime ProcessStartTime { get; init; }
    public string WindowClass { get; init; } = string.Empty;

    // v1.0.0 only stored the owner class in the fingerprint.
    [System.Text.Json.Serialization.JsonIgnore]
    public string OwnerClass => WindowClass.Length > 0 ? WindowClass :
        InstanceFingerprint.Split('|').ElementAtOrDefault(2) ?? string.Empty;

    public bool SameProcess(int pid, string? path, DateTime started)
    {
        if (Pid <= 0 || Pid != pid || IsShellIcon) return false;
        if (!string.IsNullOrEmpty(ExecutablePath) && !string.IsNullOrEmpty(path) &&
            !string.Equals(ExecutablePath, path, StringComparison.OrdinalIgnoreCase)) return false;
        if (started == default) return ProcessStartTime == default;
        return ProcessStartTime == default
            ? started.ToUniversalTime() <= HiddenAt.ToUniversalTime()
            : started.ToUniversalTime() == ProcessStartTime.ToUniversalTime();
    }
}

public enum HideMethod
{
    NotifyIconDelete,
    ExplorerInternalModel,
    NotifyIconHook,
}
