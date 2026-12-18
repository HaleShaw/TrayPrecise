using System.Text.Json;
using TrayPrecise.Core.Abstractions;
using TrayPrecise.Core.Errors;
using TrayPrecise.Infrastructure.Configuration;
using TrayPrecise.Infrastructure.Enumeration;
using TrayPrecise.Infrastructure.Logging;
using TrayPrecise.Infrastructure.Native;

namespace TrayPrecise.App;

/// <summary>
/// Controller / composition root. No business logic here.
/// CLI modes:
///   -probe            scan and print identities, exit
///   -probe -json     structured JSON
///   -health           print readiness of native paths, exit
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        var commandLine = new CommandLineOptions(args);
        if (commandLine.HelpRequested)
        {
            Console.WriteLine("""
                TrayPrecise diagnostic CLI

                -health         Check whether Windows tray enumeration is ready.
                -probe [-json]   List tray icons and scan details as JSON.
                -help, -h, /?    Show command-line usage.
                -version, -v     Print the application version.

                The desktop app (TrayPrecise.exe) accepts -show, -background, and -safe-mode.
                """);
            return 0;
        }

        if (commandLine.VersionRequested)
        {
            Console.WriteLine(CommandLineOptions.VersionOf(typeof(Program).Assembly));
            return 0;
        }

        IStructuredLogger logger = new StructuredLogger("info");
        try
        {
            var options = AppOptions.Load();
            logger = new StructuredLogger(options.LogLevel);

            logger.Log("info", "startup", new Dictionary<string, object?>
            {
                ["config"] = options.ConfigPath,
                ["poll_ms"] = options.PollIntervalMs,
            });

            if (commandLine.Has("health")) return Health(logger);
            if (commandLine.Has("probe")) return Probe(logger);

            logger.Log("warn", "no_mode_specified",
                new Dictionary<string, object?> { ["hint"] = "use -help, -probe or -health" });
            return 0;
        }
        catch (TrayPreciseException ex)
        {
            EmitError(logger, ex.Code, ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            EmitError(logger, "UNHANDLED", ex.Message);
            return 2;
        }
    }

    private static int Probe(IStructuredLogger logger)
    {
        var win32 = new Win32Gateway();
        var repository = new ClassicTrayRepository(win32, logger);
        var snapshot = repository.Scan();

        var payload = new
        {
            engine = snapshot.Engine,
            captured_at = snapshot.CapturedAt,
            diagnostic = snapshot.Diagnostic,
            total = snapshot.Icons.Count,
            icons = snapshot.Icons.Select(i => new
            {
                hwnd = $"0x{i.HWnd.ToInt64():X}",
                uid = i.UId,
                pid = i.Pid,
                process = i.ProcessName,
                path = i.ExecutablePath,
                region = i.Region.ToString(),
                system_icon = i.IsSystemIcon,
            }),
        };
        Console.WriteLine(JsonSerializer.Serialize(payload,
            new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    /// <summary>
    /// Readiness endpoint. Checks the native paths this build can use.
    /// </summary>
    private static int Health(IStructuredLogger logger)
    {
        var win32 = new Win32Gateway();
        var tray = win32.FindWindow("Shell_TrayWnd");
        var overflow = win32.FindWindow("NotifyIconOverflowWindow");
        var result = new
        {
            status = tray != 0 ? "ready" : "degraded",
            checks = new
            {
                shell_tray_window = tray != 0,
                overflow_window = overflow != 0,
                classic_enumeration = tray != 0,
                native_helper_loaded = false,
            },
        };
        Console.WriteLine(JsonSerializer.Serialize(result,
            new JsonSerializerOptions { WriteIndented = true }));
        logger.Log("info", "health_checked", new Dictionary<string, object?>
        {
            ["status"] = result.status,
        });
        return tray != 0 ? 0 : 1;
    }

    private static void EmitError(IStructuredLogger logger, string code, string message)
    {
        logger.Log("error", "fatal", new Dictionary<string, object?>
        {
            ["code"] = code,
            ["message"] = message,
        });
        Console.Error.WriteLine(JsonSerializer.Serialize(new { error = code, message }));
    }
}
