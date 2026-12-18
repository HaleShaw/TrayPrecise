using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using TrayPrecise.Core.Abstractions;
using TrayPrecise.Core.Models;
using TrayPrecise.Infrastructure.Configuration;
using TrayPrecise.UI;
using TrayPrecise.UI.Bridge;

internal sealed class ActivationFixture : App
{
    private const string ProfileVariable = "TRAYPRECISE_REGRESSION_PROFILE";
    private readonly string _profile = Environment.GetEnvironmentVariable(ProfileVariable)!;

    internal override string InstanceName => "TrayPrecise.Regression." + Path.GetFileName(_profile);

    internal override AppServices CreateServices(bool safeMode)
        => new(new AppOptions { RecoveryPath = Path.Combine(_profile, "recovery.json"), LogLevel = "error" },
            _profile, new EmptyTray(), safeMode);

    internal override MainWindow CreateWindow() => new()
    {
        ShowInTaskbar = false, ShowActivated = false,
        WindowStartupLocation = WindowStartupLocation.Manual, Left = -25000, Top = -25000,
    };

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (Shell is { } window) _ = RespondAsync(window);
    }

    private async Task RespondAsync(MainWindow window)
    {
        while (await Task.Run(Console.ReadLine) is { } command)
        {
            if (command == "hide") window.Hide();
            if (command == "minimize") window.WindowState = WindowState.Minimized;
            var guardButton = (Button)window.FindName("GuardBtn");
            Console.WriteLine($"{window.IsVisible}|{window.WindowState}|{Services.Guard.IsSafeMode}|{Services.Guard.IsRunning}|{guardButton.IsEnabled}");
        }
        Shutdown();
    }

    public static Process Launch(string profile, params string[] args)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
        };
        info.Environment[ProfileVariable] = profile;
        info.ArgumentList.Add("-activation-fixture");
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info)!;
    }

    private sealed class EmptyTray : ITrayIconRepository
    {
        public ScanSnapshot Scan() => new() { CapturedAt = DateTime.UtcNow, Engine = "test", Icons = [] };
    }
}
