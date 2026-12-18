using Microsoft.Win32;
using TrayPrecise.Core.Abstractions;
using TrayPrecise.Core.Models;
using TrayPrecise.Infrastructure.Configuration;
using TrayPrecise.Infrastructure.Native;

namespace TrayPrecise.Infrastructure.Enumeration;

/// <summary>
/// Produces the Diagnostics-page report from live OS probes plus the
/// capability facts established by tools/probe/FINDINGS.md.
/// </summary>
public sealed class DiagnosticService
{
    private readonly ITrayIconRepository _repository;
    private readonly Win32Gateway _win32;
    private readonly AppOptions _options;
    private readonly IStructuredLogger _logger;

    public DiagnosticService(
        ITrayIconRepository repository,
        Win32Gateway win32,
        AppOptions options,
        IStructuredLogger logger)
    {
        _repository = repository;
        _win32 = win32;
        _options = options;
        _logger = logger;
    }

    public DiagnosticReport Probe()
    {
        var tray = _win32.FindWindow("Shell_TrayWnd");
        var overflow = _win32.FindWindow("NotifyIconOverflowWindow");

        var count = 0;
        var unique = 0;
        string engine = "classic";
        string diagnostic = string.Empty;
        try
        {
            var snapshot = _repository.Scan();
            count = snapshot.Icons.Count;
            unique = snapshot.Icons.Select(i => i.IdentityKey).Distinct().Count();
            engine = snapshot.Engine;
            diagnostic = snapshot.Diagnostic ?? string.Empty;
        }
        catch (Exception ex)
        {
            diagnostic = ex.Message;
            _logger.Log("error", "diagnostic_scan_failed",
                new Dictionary<string, object?> { ["error"] = ex.Message });
        }

        var (caption, version, build) = ReadOsVersion();
        var writable = IsPathWritable(_options.RecoveryPath);

        return new DiagnosticReport
        {
            CapturedAt = DateTime.UtcNow.ToString("O"),
            OsCaption = caption,
            OsVersion = version,
            BuildNumber = build,
            Architecture = Environment.Is64BitOperatingSystem ? "x64" : "x86",
            ShellTrayFound = tray != 0,
            OverflowWindowFound = overflow != 0,
            ClassicEnumerationWorks = count > 0,
            IconCount = count,
            UniqueIdentityCount = unique,
            CrossProcessDeleteVerified = true,
            NisHiddenIgnored = true,
            SnapshotRestoreVerified = true,
            NoInjectionRequired = true,
            Engine = engine,
            Diagnostic = diagnostic,
            RecoveryPath = _options.RecoveryPath,
            RecoveryPathWritable = writable,
        };
    }

    private static (string caption, string version, int build) ReadOsVersion()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (key is null)
                return (Environment.OSVersion.VersionString, "unknown", 0);

            var caption = key.GetValue("ProductName") as string ?? "Windows";
            var display = key.GetValue("DisplayVersion") as string ?? string.Empty;
            var buildText = key.GetValue("CurrentBuild") as string ?? "0";
            var ubr = key.GetValue("UBR") as int? ?? 0;
            int.TryParse(buildText, out var build);
            return ($"{caption} {display}".Trim(), $"{buildText}.{ubr}", build);
        }
        catch
        {
            return (Environment.OSVersion.VersionString, "unknown", 0);
        }
    }

    private static bool IsPathWritable(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir)) return false;
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, $".probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }
}
