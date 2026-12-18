using TrayPrecise.Core.Models;

namespace TrayPrecise.Core.Abstractions;

/// <summary>Repository: enumerates tray icons from the OS.</summary>
public interface ITrayIconRepository
{
    ScanSnapshot Scan();
}

/// <summary>Service: decides which icons a rule applies to.</summary>
public interface IRuleService
{
    IReadOnlyList<TrayIconEntry> Match(
        IReadOnlyList<TrayIconEntry> icons, HideRule rule);
}

/// <summary>Service: applies/reverts visibility and keeps recovery records.</summary>
public interface IHideService
{
    /// <summary>
    /// Hides an icon and stores everything that is needed to restore it.
    ///
    /// processEntryCount is how many notification-area entries the owning
    /// process had at that moment. Programs re-create their icon by
    /// themselves once it is deleted, and the count is what tells the
    /// restore path "the icon is already back" from "the icon is gone".
    /// </summary>
    bool Hide(TrayIconEntry icon, HideMethod method, HideRule? rule = null, int processEntryCount = 0);
    RecoveryRecord? AssignRule(RecoveryRecord record, HideRule rule);
    bool Reapply(RecoveryRecord previous, TrayIconEntry icon);
    bool Forget(RecoveryRecord record);
    int CleanupStale();
    bool Restore(RecoveryRecord record);
    IReadOnlyList<RecoveryRecord> ActiveRecords { get; }
    void RestoreAll();
    bool IsHidden(string identityKey);
}

/// <summary>Persistence for rules.</summary>
public interface IRuleRepository
{
    IReadOnlyList<HideRule> GetAll();
    HideRule? Get(string id);
    void Add(HideRule rule);
    void Update(HideRule rule);
    void Remove(string id);
}

/// <summary>Persistence for user settings.</summary>
public interface ISettingsRepository
{
    AppSettings Get();
    void Save(AppSettings settings);
}

/// <summary>Persistence for the activity timeline.</summary>
public interface IActivityRepository
{
    IReadOnlyList<ActivityEvent> GetAll(int limit = 200);
    void Append(ActivityEvent item);
    void Clear();
}

/// <summary>Structured JSON logger with request id.</summary>
public interface IStructuredLogger
{
    void Log(string level, string message, IReadOnlyDictionary<string, object?>? fields = null);
}
