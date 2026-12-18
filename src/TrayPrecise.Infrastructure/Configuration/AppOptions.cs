using TrayPrecise.Core.Errors;

namespace TrayPrecise.Infrastructure.Configuration;

/// <summary>
/// All configuration comes from environment variables and is validated at startup.
/// No secrets in code; .env is gitignored, only .env.example is committed.
/// </summary>
public sealed class AppOptions
{
    public string ConfigPath { get; init; } = "appsettings.json";
    public string LogLevel { get; init; } = "info";
    public int PollIntervalMs { get; init; } = 2500;
    public string RecoveryPath { get; init; } = "";
    public string NativeHelperName { get; init; } = "trayhelper.dll";

    public static AppOptions Load()
    {
        var recovery = Environment.GetEnvironmentVariable("TRAYPRECISE_RECOVERY_PATH")
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TrayPrecise", "recovery.json");

        var opts = new AppOptions
        {
            ConfigPath = Environment.GetEnvironmentVariable("TRAYPRECISE_CONFIG")
                ?? "appsettings.json",
            LogLevel = Environment.GetEnvironmentVariable("TRAYPRECISE_LOG_LEVEL")
                ?? "info",
            PollIntervalMs = int.TryParse(
                Environment.GetEnvironmentVariable("TRAYPRECISE_POLL_INTERVAL_MS"),
                out var poll) ? poll : 2500,
            RecoveryPath = Environment.ExpandEnvironmentVariables(recovery),
            NativeHelperName = Environment.GetEnvironmentVariable("TRAYPRECISE_NATIVE_HELPER")
                ?? "trayhelper.dll",
        };
        opts.Validate();
        return opts;
    }

    public void Validate()
    {
        if (PollIntervalMs < 500)
            throw new ConfigurationException("POLL_INTERVAL_MS must be >= 500");
        if (string.IsNullOrWhiteSpace(RecoveryPath))
            throw new ConfigurationException("RECOVERY_PATH must not be empty");
        var allowed = new[] { "trace", "debug", "info", "warn", "error" };
        if (!allowed.Contains(LogLevel.ToLowerInvariant()))
            throw new ConfigurationException($"LOG_LEVEL must be one of: {string.Join(", ", allowed)}");
    }
}
