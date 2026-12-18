using Microsoft.Win32;

namespace TrayPrecise.Infrastructure.Configuration;

/// <summary>
/// Manages the per-user Run registry entry for startup on login.
/// </summary>
public static class StartupService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string EntryName = "TrayPrecise";

    public static bool Apply(bool enabled, string? executablePath = null)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key is null) return false;

            if (enabled)
            {
                var exe = executablePath
                    ?? Environment.ProcessPath
                    ?? throw new InvalidOperationException("cannot resolve executable path");
                key.SetValue(EntryName, $"\"{exe}\" -background");
            }
            else
            {
                key.DeleteValue(EntryName, throwOnMissingValue: false);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
                return key?.GetValue(EntryName) is not null;
            }
            catch { return false; }
        }
    }
}
