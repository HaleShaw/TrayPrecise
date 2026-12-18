using System.Runtime.InteropServices;
using TrayPrecise.Core.Models;
using TrayPrecise.Infrastructure.Native;

namespace TrayPrecise.Infrastructure.Enumeration;

/// <summary>Only look up extra data for icons participating in a rule.</summary>
internal sealed class RuleProcessInfo
{
    private readonly object _sync = new();
    private readonly Dictionary<int, (DateTime Start, string Value, long Expires)> _cache = new();

    public IReadOnlyList<TrayIconEntry> Resolve(IReadOnlyList<TrayIconEntry> icons,
        bool commandLine, bool windowTitle)
    {
        if (icons.Count == 0 || (!commandLine && !windowTitle)) return icons;
        var result = icons.ToArray();
        if (windowTitle)
        {
            var pids = icons.Where(i => i.WindowTitle.Length == 0).Select(i => i.Pid).ToHashSet();
            pids.Remove(Environment.ProcessId);
            if (pids.Count > 0)
            {
                var windows = WindowEnumerator.Enumerate(pids);
                for (var n = 0; n < result.Length; n++)
                {
                    var icon = result[n];
                    if (icon.WindowTitle.Length != 0) continue;
                    var title = windows.Where(w => w.Pid == icon.Pid && w.Title.Length > 0 &&
                            (w.HWnd == icon.HWnd || w.Visible))
                        .OrderByDescending(w => w.HWnd == icon.HWnd)
                        .Select(w => w.Title).FirstOrDefault();
                    if (title != null) result[n] = icon with { WindowTitle = title };
                }
            }
        }
        if (!commandLine) return result;

        // WMI is only queried for a missing (PID, start time) pair, never
        // once per condition or on every background scan.
        lock (_sync)
        {
            long now = Environment.TickCount64;
            foreach (var pid in _cache.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToArray())
                _cache.Remove(pid);
            var missing = result.Where(i => i.Pid > 0 && i.ProcessStartTime != default &&
                    i.CommandLine.Length == 0 &&
                    (!_cache.TryGetValue(i.Pid, out var value) || value.Start != i.ProcessStartTime))
                .DistinctBy(i => i.Pid).ToArray();
            if (missing.Length > 0)
            {
                var lines = Query(missing.Select(i => i.Pid));
                foreach (var i in missing)
                {
                    var line = lines.GetValueOrDefault(i.Pid) ?? "";
                    _cache[i.Pid] = (i.ProcessStartTime, line, now + (line.Length > 0 ? 300_000 : 10_000));
                }
            }
            for (var n = 0; n < result.Length; n++)
            {
                var icon = result[n];
                if (icon.CommandLine.Length == 0 && _cache.TryGetValue(icon.Pid, out var value)
                    && value.Start == icon.ProcessStartTime)
                    result[n] = icon with { CommandLine = value.Value };
            }
        }
        return result;
    }

    private static Dictionary<int, string> Query(IEnumerable<int> pids)
    {
        var lines = new Dictionary<int, string>();
        object? locator = null, services = null, rows = null;
        try
        {
            var type = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (type is null) return lines;
            locator = Activator.CreateInstance(type)!;
            services = ((dynamic)locator).ConnectServer(".", @"root\cimv2");
            var filter = string.Join(" OR ", pids.Select(pid => $"ProcessId={pid}"));
            // The COM enumerator used by .NET needs a rewindable collection.
            const int returnImmediately = 16;
            rows = ((dynamic)services).ExecQuery(
                $"SELECT ProcessId, CommandLine FROM Win32_Process WHERE {filter}", "WQL", returnImmediately);
            foreach (object row in (dynamic)rows)
            {
                try
                {
                    if (ReadField(row, "CommandLine") is string value)
                        lines[Convert.ToInt32(ReadField(row, "ProcessId"))] = value;
                }
                catch (COMException) { /* The process may already have exited. */ }
                finally { Release(row); }
            }
        }
        catch (COMException) { /* Unavailable or denied. A missing field never matches. */ }
        catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
        finally
        {
            Release(rows);
            Release(services);
            Release(locator);
        }
        return lines;
    }

    private static object? ReadField(object row, string field)
    {
        object? properties = null, item = null;
        try
        {
            properties = ((dynamic)row).Properties_;
            item = ((dynamic)properties).Item(field);
            return ((dynamic)item).Value;
        }
        finally { Release(item); Release(properties); }
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }
}
