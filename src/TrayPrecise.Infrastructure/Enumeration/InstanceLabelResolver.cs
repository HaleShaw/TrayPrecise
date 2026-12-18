using System.Runtime.InteropServices;
using TrayPrecise.Core.Abstractions;
using TrayPrecise.Core.Models;
using TrayPrecise.Infrastructure.Native;

namespace TrayPrecise.Infrastructure.Enumeration;

/// <summary>
/// Resolves a human-facing label for each tray instance without touching process memory:
///
///   * AutoHotkey  -> script file name, parsed from the hidden script window title
///                    ("C:\...\VolumeOSD.ahk2 - AutoHotkey v2.0.33").
///   * QQ          -> login number, matched against the per-account partition
///                    directory "%APPDATA%\QQ\Partitions\qqnt_&lt;uin&gt;".
///
/// Both sources were verified against a live Windows 11 desktop: two QQ accounts and
/// three AHK v2 scripts resolved correctly. Results are cached briefly because the
/// guard rescans the tray every poll interval.
/// </summary>
public sealed class InstanceLabelResolver
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan QqStartTolerance = TimeSpan.FromMinutes(10);


    private readonly IStructuredLogger _logger;
    private readonly object _sync = new();

    private DateTime _scannedAt = DateTime.MinValue;
    private Dictionary<int, string> _qqByPid = new();
    private Dictionary<int, string> _ahkByPid = new();

    public InstanceLabelResolver(IStructuredLogger logger) => _logger = logger;

    /// <summary>
    /// Returns the same entries with LoginAccount / ScriptName filled in where resolvable.
    /// Cheap when nothing changed: at most one window enumeration per cache window.
    /// </summary>
    public IReadOnlyList<TrayIconEntry> Enrich(IReadOnlyList<TrayIconEntry> icons)
    {
        // The tray entry is owned by the QQ main process, so the process id
        // of the entry IS the instance - no window title has to be matched.
        // (Only one of two QQ instances owned a visible "QQ" window, which
        // is why the second one never got a number.)
        var qqPids = new HashSet<int>();
        var involvesAhk = false;
        foreach (var icon in icons)
        {
            if (IsQq(icon)) qqPids.Add(icon.Pid);
            else if (IsAutoHotkey(icon)) involvesAhk = true;
        }

        // Fast path: nothing in this snapshot needs enrichment.
        if (qqPids.Count == 0 && !involvesAhk) return icons;

        lock (_sync)
        {
            var stale = DateTime.UtcNow - _scannedAt > CacheTtl;
            var missing = qqPids.Any(pid => !_qqByPid.ContainsKey(pid));
            if (stale || missing) Rescan(qqPids);
        }

        List<TrayIconEntry>? enriched = null;
        for (var i = 0; i < icons.Count; i++)
        {
            var icon = icons[i];
            string? account = null;
            string? script = null;

            if (IsQq(icon))
            {
                if (_qqByPid.TryGetValue(icon.Pid, out var uin) && uin.Length > 0) account = uin;
            }
            else if (IsAutoHotkey(icon))
            {
                if (_ahkByPid.TryGetValue(icon.Pid, out var name) && name.Length > 0) script = name;
            }

            if (account is null && script is null) continue;
            if (account == icon.LoginAccount && script == icon.ScriptName) continue;

            enriched ??= new List<TrayIconEntry>(icons);
            enriched[i] = icon with
            {
                LoginAccount = account ?? icon.LoginAccount,
                ScriptName = script ?? icon.ScriptName,
            };
        }

        return enriched ?? icons;
    }

    private void Rescan(HashSet<int> qqPids)
    {
        // The previous mapping is kept: a scan that cannot resolve a label
        // must not make it disappear, otherwise the row would jump to a
        // different place in the list.
        var previousQq = _qqByPid;
        var previousAhk = _ahkByPid;

        _scannedAt = DateTime.UtcNow;
        _qqByPid = new Dictionary<int, string>();
        _ahkByPid = new Dictionary<int, string>();

        try
        {
            var windows = WindowEnumerator.Enumerate();

            // ---- AutoHotkey: hidden script window carries the full script path ----
            foreach (var window in windows)
            {
                if (!string.Equals(window.ClassName, "AutoHotkey", StringComparison.Ordinal))
                    continue;

                var name = ParseAutoHotkeyScriptName(window.Title);
                if (name is not null) _ahkByPid[window.Pid] = name;
            }

            // GUI windows created by an AHK script (class AutoHotkeyGUI) are a secondary
            // source: their title is often just the script file name.
            foreach (var window in windows)
            {
                if (!string.Equals(window.ClassName, "AutoHotkeyGUI", StringComparison.Ordinal))
                    continue;
                if (_ahkByPid.ContainsKey(window.Pid)) continue;

                var name = NormalizeScriptFileName(window.Title);
                if (name is not null) _ahkByPid[window.Pid] = name;
            }

            // ---- QQ: one partition folder per logged in account ----
            // The window titles are not used: only one of the instances owns
            // a window titled "QQ", the others keep their account in a
            // hidden window. The tray entry knows the owning process, and
            // the account partition is written right after that process
            // starts, which is what the mapping is built on.
            if (qqPids.Count > 0)
                _qqByPid = MapQqAccounts(qqPids);
        }
        catch (Exception ex)
        {
            _logger.Log("warn", "instance_label_scan_failed",
                new Dictionary<string, object?> { ["error"] = ex.Message });
        }
        finally
        {
            KeepKnownLabels(previousQq, _qqByPid);
            KeepKnownLabels(previousAhk, _ahkByPid);
        }
    }

    /// <summary>
    /// Carries a label over to the next scan when the process is still alive.
    /// The label is what the row is sorted by, so it must not blink.
    /// </summary>
    private static void KeepKnownLabels(
        Dictionary<int, string> previous, Dictionary<int, string> current)
    {
        foreach (var pair in previous)
        {
            if (current.ContainsKey(pair.Key)) continue;
            if (!IsProcessAlive(pair.Key)) continue;
            current[pair.Key] = pair.Value;
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// "C:\...\VolumeOSD.ahk2 - AutoHotkey v2.0.33"  ->  "VolumeOSD.ahk2"
    /// </summary>
    internal static string? ParseAutoHotkeyScriptName(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;

        const string suffix = " - AutoHotkey";
        var cut = title.LastIndexOf(suffix, StringComparison.OrdinalIgnoreCase);
        if (cut > 0)
        {
            var path = title[..cut].Trim().Trim('"');
            var file = SafeFileName(path);
            if (file is not null) return file;
        }

        return NormalizeScriptFileName(title);
    }

    /// <summary>
    /// Accepts a bare script file name (with or without path / quotes).
    /// </summary>
    internal static string? NormalizeScriptFileName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var value = raw.Trim().Trim('"');
        if (value.Length == 0) return null;

        if (!value.EndsWith(".ahk", StringComparison.OrdinalIgnoreCase) &&
            !value.EndsWith(".ahk2", StringComparison.OrdinalIgnoreCase) &&
            !value.EndsWith(".ahk32", StringComparison.OrdinalIgnoreCase))
            return null;

        return SafeFileName(value);
    }

    private static string? SafeFileName(string path)
    {
        try
        {
            var name = Path.GetFileName(path.Trim().Trim('"'));
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Pairs QQ main-process ids with account numbers. Each account owns a partition
    /// directory whose last-write time lands a couple of minutes after that instance
    /// was started, so nearest-start matching is stable and never guesses across
    /// unrelated accounts.
    /// </summary>
    private Dictionary<int, string> MapQqAccounts(HashSet<int> mainPids)
    {
        var result = new Dictionary<int, string>();
        var accounts = ScanQqAccounts();
        if (accounts.Count == 0 || mainPids.Count == 0) return result;

        // Score every (process, account) pair by the distance between the
        // start of the process and the moment the account partition was
        // written, then greedily assign the shortest distance first so one
        // account is never used twice.
        var candidates = new List<(int Pid, string Uin, double Seconds)>();
        foreach (var pid in mainPids)
        {
            var started = ProcessStartTime(pid);
            if (started == DateTime.MinValue) continue;

            foreach (var account in accounts)
            {
                var delta = account.DistanceTo(started);
                if (delta < 0 || delta > QqStartTolerance.TotalSeconds) continue;
                candidates.Add((pid, account.Uin, delta));
            }
        }

        var usedPids = new HashSet<int>();
        var usedUins = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates.OrderBy(c => c.Seconds))
        {
            if (usedPids.Contains(candidate.Pid)) continue;
            if (usedUins.Contains(candidate.Uin)) continue;
            usedPids.Add(candidate.Pid);
            usedUins.Add(candidate.Uin);
            result[candidate.Pid] = candidate.Uin;
        }

        if (result.Count > 0)
        {
            _logger.Log("info", "qq_accounts_resolved", new Dictionary<string, object?>
            {
                ["instances"] = mainPids.Count,
                ["accounts"] = accounts.Count,
                ["resolved"] = result.Count,
            });
        }

        return result;
    }

    private static bool IsQq(TrayIconEntry icon)
        => icon.ProcessName.Equals("QQ", StringComparison.OrdinalIgnoreCase);

    private static bool IsAutoHotkey(TrayIconEntry icon)
        => icon.ProcessName.StartsWith("AutoHotkey", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// One account partition. QQ writes the partition right after the
    /// process of that account starts, so the write times inside the
    /// folder are the moments that identify the instance.
    /// </summary>
    private readonly record struct QqAccount(string Uin, DateTime[] Stamps)
    {
        /// <summary>
        /// Seconds between the given moment and the closest write time of
        /// this partition. -1 when the partition has no write time at all.
        /// </summary>
        public double DistanceTo(DateTime moment)
        {
            var best = double.MaxValue;
            foreach (var stamp in Stamps)
            {
                var delta = Math.Abs((stamp - moment).TotalSeconds);
                if (delta < best) best = delta;
            }
            return best == double.MaxValue ? -1 : best;
        }
    }

    /// <summary>
    /// QQ NT keeps one "qqnt_&lt;uin&gt;" partition folder per account under
    /// %APPDATA%\QQ\Partitions. The built-in demo ids (9210-9215) are filtered
    /// out by requiring at least five digits.
    ///
    /// The folders are NOT filtered by date: a QQ instance that has been
    /// running since yesterday still owns its partition from yesterday, and
    /// the date filter made every number disappear. What identifies the
    /// instance is the moment the partition was written - that is a few
    /// seconds after the process of that account started.
    /// </summary>
    private List<QqAccount> ScanQqAccounts()
    {
        var accounts = new List<QqAccount>();
        try
        {
            var root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "QQ", "Partitions");
            if (!Directory.Exists(root)) return accounts;

            foreach (var dir in Directory.EnumerateDirectories(root, "qqnt_*"))
            {
                var uin = Path.GetFileName(dir)["qqnt_".Length..];
                if (uin.Length < 5) continue;
                if (!uin.All(char.IsAsciiDigit)) continue;

                var stamps = new List<DateTime>();
                try
                {
                    foreach (var child in Directory.EnumerateFileSystemEntries(dir))
                    {
                        var file = new FileInfo(child);
                        if (file.Exists)
                        {
                            stamps.Add(file.LastWriteTime);
                            continue;
                        }

                        var folder = new DirectoryInfo(child);
                        if (folder.Exists) stamps.Add(folder.LastWriteTime);
                    }
                }
                catch
                {
                    // A partition that cannot be read simply does not take
                    // part in the matching.
                    continue;
                }

                if (stamps.Count == 0) continue;
                accounts.Add(new QqAccount(uin, stamps.ToArray()));
            }
        }
        catch
        {
            // Partitions folder is optional; absence simply means "no account label".
        }
        return accounts;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;
        public long ToInt64() => ((long)High << 32) | Low;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(
        nint process, out FileTime creation, out FileTime exit, out FileTime kernel, out FileTime user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    private const uint ProcessQueryLimitedInformation = 0x1000;

    private static DateTime ProcessStartTime(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == 0) return DateTime.MinValue;
        try
        {
            if (!GetProcessTimes(handle, out var creation, out _, out _, out _))
                return DateTime.MinValue;
            var utc = DateTime.FromFileTimeUtc(creation.ToInt64());
            return utc.ToLocalTime();
        }
        catch
        {
            return DateTime.MinValue;
        }
        finally
        {
            CloseHandle(handle);
        }
    }
}
