using TrayPrecise.Core.Abstractions;
using TrayPrecise.Core.Errors;
using TrayPrecise.Core.Models;
using TrayPrecise.Infrastructure.Native;

namespace TrayPrecise.Infrastructure.Enumeration;

public readonly record struct GuardResult(int Hidden, int Reapplied, int Failed,
    int Restored = 0, int Retained = 0, int Manual = 0);
public readonly record struct IconChangeResult(bool Success, string? LinkedRule = null, bool InstanceOnly = false);

/// <summary>Serializes scans, manual operations and rule application.</summary>
public sealed class GuardService : IDisposable
{
    private readonly ITrayIconRepository _repository;
    private readonly IRuleService _ruleService;
    private readonly IHideService _hideService;
    private readonly IRuleRepository _ruleRepository;
    private readonly IActivityRepository _activity;
    private readonly ISettingsRepository _settings;
    private readonly IStructuredLogger _logger;
    private readonly Win32Gateway _win32;
    private readonly object _gate = new();
    private readonly Dictionary<string, RecoveryRecord> _restored = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile bool _safeMode;

    public event EventHandler? StateChanged;
    public bool IsRunning => _cts != null;
    public bool IsSafeMode => _safeMode;
    public DateTime LastScanAt { get; private set; }
    public int ScanCount { get; private set; }
    public string LastError { get; private set; } = string.Empty;

    public GuardService(ITrayIconRepository repository, IRuleService ruleService,
        IHideService hideService, IRuleRepository ruleRepository, IActivityRepository activity,
        ISettingsRepository settings, IStructuredLogger logger, Win32Gateway win32, bool safeMode = false)
    {
        _repository = repository;
        _ruleService = ruleService;
        _hideService = hideService;
        _ruleRepository = ruleRepository;
        _activity = activity;
        _settings = settings;
        _logger = logger;
        _win32 = win32;
        _safeMode = safeMode;
    }

    public void Start()
    {
        if (IsSafeMode || IsRunning || !_settings.Get().GuardEnabled) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loop = Task.Run(() => LoopAsync(token));
        _logger.Log("info", "guard_started");
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Stop()
    {
        if (_cts is not { } cts) return;
        _cts = null;
        cts.Cancel();
        _loop?.Wait(TimeSpan.FromSeconds(2));
        cts.Dispose();
        _loop = null;
        _logger.Log("info", "guard_stopped");
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetEnabled(bool enabled)
    {
        if (enabled) Start(); else Stop();
    }

    public void EnterSafeMode()
    {
        if (IsSafeMode) return;
        _safeMode = true;
        Stop();
    }

    // A resume or taskbar recreation may be reported before the toolbar
    // exists. Wake immediately, then check again after icons trickle back.
    public void NotifyTrayReset()
    {
        if (!IsRunning) return;
        try { _wake.Release(); }
        catch (SemaphoreFullException) { /* A wake-up is already queued. */ }
    }

    public bool HideManually(TrayIconEntry icon, int processEntryCount)
    {
        lock (_gate)
        {
            if (!_hideService.Hide(icon, HideMethod.NotifyIconDelete, processEntryCount: processEntryCount))
                return false;
            _restored.Remove(icon.IdentityKey);
            return true;
        }
    }

    public bool RestoreManually(RecoveryRecord record)
    {
        lock (_gate)
        {
            if (!_hideService.Restore(record)) return false;
            _restored[record.IdentityKey] = record;
            return true;
        }
    }

    // A tray switch describes visibility. Only change a persistent rule when
    // this instance is its only target and no other active rule competes.
    public IconChangeResult SetIconVisible(TrayIconEntry target, bool visible)
    {
        lock (_gate)
        {
            if (target.IsShellIcon) return default;
            _hideService.CleanupStale();
            var records = _hideService.ActiveRecords;
            var live = _repository.Scan().Icons.Where(i => !i.IsShellIcon).ToList();
            var record = records.FirstOrDefault(r => r.IdentityKey == target.IdentityKey &&
                r.SameProcess(target.Pid, target.ExecutablePath, target.ProcessStartTime));
            var current = live.FirstOrDefault(i => i.IdentityKey == target.IdentityKey && i.Pid == target.Pid &&
                (target.ProcessStartTime == default || target.ProcessStartTime == i.ProcessStartTime));
            if (visible ? record == null : current == null) return default;

            var all = live.Concat(records.Where(r => FindReturned(r, live, records) == null)
                .Select(FromRecord)).ToList();
            if (IsSafeMode)
            {
                return new(visible ? RestoreManually(record!) :
                    HideManually(current! with { LoginAccount = target.LoginAccount, ScriptName = target.ScriptName },
                        all.Count(i => i.Pid == target.Pid)));
            }

            var candidates = new List<(HideRule Rule, bool Single)>();
            foreach (var rule in _ruleRepository.GetAll().Where(r => r.Action == HideAction.Hide))
            {
                // Include stored ownership even when, for example, a window
                // title has changed since this instance was hidden.
                var keys = _ruleService.Match(all, rule with { IsEnabled = true })
                    .Select(i => i.IdentityKey).ToHashSet();
                foreach (var owned in records.Where(r => r.RuleId == rule.Id))
                    keys.Add(owned.IdentityKey);
                if (keys.Contains(target.IdentityKey)) candidates.Add((rule, keys.Count == 1));
            }
            var active = candidates.Where(c => c.Rule.IsEnabled).ToList();
            if (visible)
            {
                if (!RestoreManually(record!)) return default;
                if (active.Count == 1 && active[0].Single &&
                    (record!.RuleId == null || active[0].Rule.Id == record.RuleId))
                {
                    var rule = active[0].Rule;
                    _ruleRepository.Update(rule with { IsEnabled = false });
                    return new(true, rule.Name);
                }
                return new(true, InstanceOnly: active.Count > 0);
            }

            var enable = active.Count == 0 && candidates.Count == 1 && candidates[0].Single;
            var owner = enable ? candidates[0].Rule with { IsEnabled = true } :
                active.Count > 0 ? active[0].Rule : null;
            var count = all.Count(i => i.Pid == target.Pid);
            if (!_hideService.Hide(current! with { LoginAccount = target.LoginAccount, ScriptName = target.ScriptName },
                HideMethod.NotifyIconDelete, owner, count)) return default;
            _restored.Remove(target.IdentityKey);
            if (enable) _ruleRepository.Update(owner!);
            return new(true, enable ? owner!.Name : null);
        }
    }

    public TrayIconEntry FromRecord(RecoveryRecord record) => new()
    {
        HWnd = record.HWnd, UId = record.UId, Pid = record.Pid,
        ProcessName = record.ProcessName, ExecutablePath = record.ExecutablePath ?? "",
        Tooltip = record.Tooltip, WindowClass = record.OwnerClass, IsShellIcon = record.IsShellIcon,
        CallbackMessage = record.CallbackMessage, IconHandle = record.IconHandle,
        ProcessStartTime = record.ProcessStartTime == default
            ? _win32.ProcessStartedUtc(record.Pid) : record.ProcessStartTime,
    };

    // Persist under the scan lock so a background tick cannot apply an old
    // rule after its switch has changed. The next scan can retry a failed restore.
    public GuardResult SaveRule(HideRule rule)
    {
        lock (_gate)
        {
            _ruleRepository.Update(rule);
            return IsSafeMode ? default : ReconcileRule(rule);
        }
    }

    public GuardResult DeleteRule(string id)
    {
        lock (_gate)
        {
            if (_ruleRepository.Get(id) is not { } rule) return default;
            _ruleRepository.Remove(id);
            return IsSafeMode ? default : ReconcileRule(rule);
        }
    }

    private GuardResult ReconcileRule(HideRule rule)
    {
        var previouslyOwned = _hideService.ActiveRecords.Where(r => r.RuleId == rule.Id)
            .Select(r => r.IdentityKey).ToHashSet();
        var result = Scan(savedRuleId: rule.Id);
        // An already hidden icon may be independent of this switch. Explain
        // why it stays hidden without changing its source or restore data.
        var independent = _hideService.ActiveRecords.Where(r => r.RuleId != rule.Id).ToArray();
        if (independent.Length == 0) return result;
        var matches = _ruleService.Match(independent.Select(FromRecord).ToList(), rule with { IsEnabled = true })
            .Select(i => i.IdentityKey).ToHashSet();
        var manual = independent.Count(r => r.RuleId == null && matches.Contains(r.IdentityKey));
        var other = independent.Count(r => r.RuleId != null && matches.Contains(r.IdentityKey) &&
            !previouslyOwned.Contains(r.IdentityKey));
        return result with { Manual = manual, Retained = result.Retained + other };
    }

    public void RestoreAll()
    {
        lock (_gate)
        {
            var records = _hideService.ActiveRecords;
            _hideService.RestoreAll();
            foreach (var record in records.Where(r => !_hideService.IsHidden(r.IdentityKey)))
                _restored[record.IdentityKey] = record;
        }
    }

    // Explicit application is also a request to override manual exceptions.
    // Saving one rule must not cancel the exceptions for unrelated icons.
    public GuardResult ApplyRulesNow(bool confirmed = false) =>
        Scan(applyAll: true, confirmed: confirmed);
    public GuardResult Refresh(string? savedRuleId = null) => Scan(savedRuleId: savedRuleId);

    private void UpdateRestoredWindows(IReadOnlyList<TrayIconEntry> icons)
    {
        var restored = _restored.Values.ToArray();
        foreach (var record in restored)
        {
            var current = FindReturned(record, icons, restored);
            if (current != null)
            {
                if (current.HWnd == record.HWnd) continue;
                _restored.Remove(record.IdentityKey);
                _restored[current.IdentityKey] = record with
                {
                    HWnd = current.HWnd, IdentityKey = current.IdentityKey,
                    UId = current.UId, WindowClass = current.WindowClass,
                };
            }
            else
            {
                var started = _win32.ProcessStartedUtc(record.Pid);
                if (started == default || !record.SameProcess(record.Pid, null, started))
                    _restored.Remove(record.IdentityKey);
            }
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        int followUps = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Scan(background: true, notifyRefresh: followUps > 0, ct: ct);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _logger.Log("error", "guard_tick_failed",
                    new Dictionary<string, object?> { ["error"] = ex.Message });
            }

            var interval = Math.Clamp(_settings.Get().PollIntervalMs, 500, 60_000);
            if (followUps > 0)
            {
                interval = Math.Min(interval, followUps == 2 ? 800 : 2500);
                followUps--;
            }
            try { if (await _wake.WaitAsync(interval, ct)) followUps = 2; }
            catch (OperationCanceledException) { break; }
        }
    }

    private GuardResult Scan(bool applyAll = false, bool confirmed = false, string? savedRuleId = null,
        bool background = false, bool notifyRefresh = false, CancellationToken ct = default)
    {
        bool changed;
        GuardResult result;
        lock (_gate)
        {
            if (IsSafeMode || ct.IsCancellationRequested) return default;
            var snapshot = _repository.Scan();
            LastScanAt = DateTime.UtcNow;
            ScanCount++;
            LastError = string.Empty;
            if (IsSafeMode || ct.IsCancellationRequested) return default;
            changed = _hideService.CleanupStale() > 0;
            var icons = snapshot.Icons.Where(i => !i.IsShellIcon).ToList();
            // A single switch must not initiate new hides from unrelated
            // rules. Other owners still participate in overlap resolution.
            var useRules = applyAll || (IsRunning && savedRuleId == null);
            var enabled = _ruleRepository.GetAll().Where(r => r.IsEnabled).ToList();
            var allowed = enabled.Where(r => r.Action == HideAction.Hide || confirmed).ToList();
            var hidden = 0;
            var reapplied = 0;
            var restored = 0;
            var retained = 0;
            var failed = 0;
            var handled = new HashSet<string>();
            var records = _hideService.ActiveRecords;
            if (applyAll) _restored.Clear();
            else UpdateRestoredWindows(icons);

            // Explorer cannot enumerate a deleted icon. Check the saved owner
            // first, then re-match the snapshot only when the owner went away
            // or its criteria changed. Untouched hides survive an empty scan.
            var candidates = new List<TrayIconEntry>(icons);
            var pending = new List<(RecoveryRecord Record, TrayIconEntry Icon, bool Returned)>();
            foreach (var record in records)
            {
                var returned = FindReturned(record, icons, records);
                if (returned != null)
                {
                    pending.Add((record, returned, true));
                    continue;
                }
                if (record.RuleId == null) continue;
                var source = enabled.FirstOrDefault(r => r.Id == record.RuleId);
                if (source != null && source.Revision == record.RuleRevision)
                {
                    if (source.Name != record.RuleName)
                        changed |= _hideService.AssignRule(record, source) != null;
                    continue;
                }
                var saved = FromRecord(record);
                candidates.Add(saved);
                pending.Add((record, saved, false));
            }

            var matches = new Dictionary<string, List<HideRule>>();
            foreach (var rule in allowed)
            {
                if (IsSafeMode || ct.IsCancellationRequested) return default;
                if (!useRules && rule.Id != savedRuleId && pending.Count == 0) continue;
                try
                {
                    foreach (var icon in _ruleService.Match(candidates, rule))
                    {
                        if (!matches.TryGetValue(icon.IdentityKey, out var owners))
                            matches[icon.IdentityKey] = owners = new();
                        owners.Add(rule);
                    }
                }
                catch (IdentityConflictException ex)
                {
                    LastError = ex.Message;
                    failed++;
                    _activity.Append(new ActivityEvent
                    {
                        Id = Guid.NewGuid().ToString("N"), Timestamp = DateTime.UtcNow,
                        Type = ActivityType.ConflictRefused, Title = "身份冲突已拒绝", Detail = ex.Message,
                    });
                }
            }

            foreach (var (previous, icon, returned) in pending)
            {
                if (IsSafeMode || ct.IsCancellationRequested) break;
                if (returned && !handled.Add(icon.IdentityKey)) continue;
                var record = previous;
                if (record.RuleId != null)
                {
                    var owners = matches.GetValueOrDefault(icon.IdentityKey);
                    var owner = owners?.FirstOrDefault(r => r.Id == record.RuleId) ?? owners?.FirstOrDefault();
                    if (owner == null)
                    {
                        // A disabled/deleted/edited rule no longer owns this
                        // icon. Never discard the only snapshot on failure.
                        if (returned ? _hideService.Forget(record) : _hideService.Restore(record))
                            restored++;
                        else failed++;
                        continue;
                    }
                    if (owner.Id != record.RuleId || owner.Name != record.RuleName ||
                        owner.Revision != record.RuleRevision)
                    {
                        var updated = _hideService.AssignRule(record, owner);
                        if (updated == null) { failed++; continue; }
                        if (owner.Id != record.RuleId) retained++;
                        record = updated;
                        changed = true;
                    }
                    if (!returned) continue;
                    if (!IsRunning && !applyAll && owners?.Any(r => r.Id == savedRuleId) != true) continue;
                }

                // Manual hides are independent of the rule list, including
                // after a resume with no rules or with the guard paused.
                if (_hideService.Reapply(record, icon)) reapplied++;
                else failed++;
            }

            foreach (var icon in icons)
            {
                if (IsSafeMode || ct.IsCancellationRequested) break;
                if (handled.Contains(icon.IdentityKey) || _hideService.IsHidden(icon.IdentityKey) ||
                    !matches.TryGetValue(icon.IdentityKey, out var owners)) continue;
                var rule = owners.FirstOrDefault(r => r.Id == savedRuleId) ??
                    (useRules ? owners.FirstOrDefault() : null);
                if (rule == null) continue;
                if (_restored.TryGetValue(icon.IdentityKey, out var exception))
                {
                    if (rule.Id != savedRuleId && exception.SameProcess(icon.Pid, icon.ExecutablePath, icon.ProcessStartTime))
                        continue;
                    _restored.Remove(icon.IdentityKey);
                }
                handled.Add(icon.IdentityKey);
                var entries = icons.Count(i => i.Pid == icon.Pid) +
                    records.Count(r => r.Pid == icon.Pid && FindReturned(r, icons, records) == null);
                if (!_hideService.Hide(icon, HideMethod.NotifyIconDelete, rule, entries))
                {
                    failed++;
                    continue;
                }
                hidden++;
                _activity.Append(new ActivityEvent
                {
                    Id = Guid.NewGuid().ToString("N"), Timestamp = DateTime.UtcNow,
                    Type = ActivityType.RuleHit, Title = $"规则命中 · {icon.ProcessName}",
                    Detail = $"规则「{rule.Name}」已隐藏图标，进程保持运行。",
                    Metadata = new Dictionary<string, string>
                    {
                        ["PID"] = icon.Pid.ToString(), ["Rule"] = rule.Name,
                    },
                });
            }

            result = new GuardResult(hidden, reapplied, failed, restored, retained);
            changed |= hidden + reapplied + restored > 0;
        }
        if (background && (changed || notifyRefresh) && !ct.IsCancellationRequested)
            StateChanged?.Invoke(this, EventArgs.Empty);
        return result;
    }

    public static TrayIconEntry? FindReturned(RecoveryRecord record,
        IReadOnlyList<TrayIconEntry> icons, IReadOnlyList<RecoveryRecord> records)
    {
        var candidates = icons.Where(i => !i.IsShellIcon &&
            record.SameProcess(i.Pid, i.ExecutablePath, i.ProcessStartTime)).ToArray();
        var exact = candidates.FirstOrDefault(i => i.HWnd == record.HWnd);
        if (exact != null) return exact;

        // When the window itself changed, never guess between siblings or
        // migrate a hide based on an executable name alone.
        if (candidates.Length != 1 || record.ProcessEntryCount != 1 ||
            records.Count(r => r.Pid == record.Pid) != 1) return null;
        var next = candidates[0];
        if (next.ProcessStartTime == default || string.IsNullOrEmpty(record.ExecutablePath) ||
            !string.Equals(record.ExecutablePath, next.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            return null;
        if (record.CallbackMessage != next.CallbackMessage) return null;
        var sameClass = record.OwnerClass.Length > 0 && record.OwnerClass == next.WindowClass;
        return sameClass || record.UId == next.UId ? next : null;
    }

    public void Dispose() => Stop();
}
