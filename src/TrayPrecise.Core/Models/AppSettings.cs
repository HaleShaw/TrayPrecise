namespace TrayPrecise.Core.Models;

/// <summary>
/// User-configurable application behavior. Persisted as JSON.
/// </summary>
public sealed record AppSettings
{
    public AppTheme Theme { get; init; } = AppTheme.System;
    public bool StartWithWindows { get; init; } = true;
    public bool MinimizeToTray { get; init; } = true;
    public bool RestoreOnExit { get; init; } = false;
    public bool HideSelfTrayIcon { get; init; } = false;
    public bool ReduceMotion { get; init; } = false;
    public int PollIntervalMs { get; init; } = 2500;
    public bool GuardEnabled { get; init; } = true;
    public HotkeySettings Hotkeys { get; init; } = new();

    /// <summary>
    /// The column widths the user pinned by dragging a divider in the icon
    /// table. A column that is not listed follows its content again.
    /// </summary>
    public Dictionary<string, double>? ColumnWidths { get; init; }

    public AppSettings Validate()
    {
        if (PollIntervalMs < 500 || PollIntervalMs > 60_000)
            throw new ArgumentOutOfRangeException(nameof(PollIntervalMs));
        return this;
    }
}

public enum AppTheme
{
    System,
    Dark,
    Light,
}

public sealed record HotkeySettings
{
    public string OpenWindow { get; init; } = "Ctrl+Alt+M";
    public string RestoreAll { get; init; } = "Ctrl+Alt+S";
    public string ApplyRules { get; init; } = "Ctrl+Alt+H";
}

/// <summary>
/// An entry in the activity timeline. Persisted as JSON (capped).
/// </summary>
public sealed record ActivityEvent
{
    public required string Id { get; init; }
    public required DateTime Timestamp { get; init; }
    public required ActivityType Type { get; init; }
    public required string Title { get; init; }
    public string Detail { get; init; } = string.Empty;
    public IReadOnlyDictionary<string, string> Metadata { get; init; } =
        new Dictionary<string, string>();
}

public enum ActivityType
{
    Hide,
    Restore,
    RestoreAll,
    RuleHit,
    GuardReapply,
    ConflictRefused,
    RuleCreated,
    RuleUpdated,
    RuleDeleted,
    SettingsChanged,
    SelfTest,
    Startup,
}

/// <summary>
/// Result of a capability/health probe shown on the Diagnostics page.
/// </summary>
public sealed record DiagnosticReport
{
    public required string CapturedAt { get; init; }
    public required string OsCaption { get; init; }
    public required string OsVersion { get; init; }
    public required int BuildNumber { get; init; }
    public required string Architecture { get; init; }
    public required bool ShellTrayFound { get; init; }
    public required bool OverflowWindowFound { get; init; }
    public required bool ClassicEnumerationWorks { get; init; }
    public required int IconCount { get; init; }
    public required int UniqueIdentityCount { get; init; }
    public required bool CrossProcessDeleteVerified { get; init; }
    public required bool NisHiddenIgnored { get; init; }
    public required bool SnapshotRestoreVerified { get; init; }
    public required bool NoInjectionRequired { get; init; }
    public required string Engine { get; init; }
    public required string Diagnostic { get; init; }
    public required string RecoveryPath { get; init; }
    public required bool RecoveryPathWritable { get; init; }
}
