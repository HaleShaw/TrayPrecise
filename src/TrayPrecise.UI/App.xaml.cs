using System.Windows;
using System.Windows.Threading;
using TrayPrecise.Infrastructure.Configuration;
using TrayPrecise.UI.Bridge;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace TrayPrecise.UI;

public partial class App : Application
{
    private Mutex? _mutex;
    private bool _ownsInstance;
    private InstanceActivation? _activation;
    public static AppServices Services { get; protected set; } = null!;
    public static MainWindow? Shell { get; private set; }
    public static bool IsShuttingDown { get; private set; }
    public static bool SelfTestMode { get; private set; }

    /// <summary>Debug-only: open a specific page / overlay on launch (screenshot verification).</summary>
    public static int StartPage { get; private set; } = -1;
    public static bool OpenRuleEditorOnStart { get; private set; }
    public static bool OpenComboOnStart { get; private set; }

    /// <summary>Debug-only: render the window's own visual tree to a PNG.</summary>
    public static string? CapturePath { get; private set; }

    /// <summary>Debug-only: open the tray notification menu on launch.</summary>
    public static bool OpenTrayMenuOnStart { get; private set; }

    /// <summary>
    /// Debug-only: hide the named process's icons and LEAVE them hidden, so
    /// the recovery snapshot on disk can be replayed by the probe scripts.
    /// </summary>
    public static string? HideAndKeep { get; private set; }

    /// <summary>Debug-only: simulate hover states for the screenshot.</summary>
    public static bool HoverCapture { get; private set; }

    /// <summary>
    /// Debug-only: put the mouse over the table header, so the column
    /// borders - the invitation to drag a column wider - can be seen.
    /// </summary>
    public static bool HoverHeader { get; private set; }

    /// <summary>Debug-only: select the first row so the detail panel shows.</summary>
    public static bool SelectFirstRow { get; private set; }

    /// <summary>Debug-only: open the context menu of the first row.</summary>
    public static bool OpenRowMenuOnStart { get; private set; }

    /// <summary>
    /// Debug-only: hide the named process, capture the list, restore it and
    /// capture again - the proof that the order survives a hide/restore cycle.
    /// </summary>
    public static string? RoundTripProcess { get; private set; }

    /// <summary>Debug-only: open the notification area overflow panel on start.</summary>
    public static bool OpenOverflowOnStart { get; private set; }


    /// <summary>Debug-only: fill the rule editor with sample text.</summary>
    public static bool FillDemoRule { get; private set; }

    /// <summary>Debug-only: photograph the notification area overflow panel.</summary>
    public static string? CaptureOverflowPath { get; private set; }

    internal virtual string InstanceName => "TrayPrecise.SingleInstance.v1";
    internal virtual AppServices CreateServices(bool safeMode) => new(safeMode);
    internal virtual MainWindow CreateWindow() => new();

    protected override async void OnStartup(StartupEventArgs e)
    {
        var options = new CommandLineOptions(e.Args);
        var safeMode = options.Has("safe-mode");
        var request = safeMode ? ActivationRequest.SafeMode :
            options.Has("show") ? ActivationRequest.Show : ActivationRequest.None;
        var startInBackground = request == ActivationRequest.None && options.Has("background");

        _mutex = new Mutex(false, InstanceName);
        if (!TryOwnInstance())
        {
            if (request == ActivationRequest.None || await InstanceActivation.SendAsync(InstanceName, request))
            {
                Shutdown();
                return;
            }

            if (!TryOwnInstance())
            {
                MessageBox.Show("无法唤出正在运行的 TrayPrecise。请从托盘菜单退出旧实例后再试。",
                    "TrayPrecise", MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown(1);
                return;
            }
        }

        Dispatcher.UnhandledException += OnDispatcherException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainException;

        ReadDeveloperOptions(options, safeMode);
        Services = CreateServices(safeMode);
        // Start the guard before the window loads so the first render already
        // reports the real state instead of a stale "paused" label.
        Services.StartGuard();
        Shell = CreateWindow();
        Shell.Start(startInBackground);
        _activation = new InstanceActivation(InstanceName,
            (activate, cancellation) => Dispatcher.InvokeAsync(() =>
            {
                if (activate == ActivationRequest.SafeMode) Shell.EnterSafeMode();
                Shell.ShowMainWindow();
            }, DispatcherPriority.Normal, cancellation).Task,
            ex => Services.Logger.Log("warn", "activation_failed", new Dictionary<string, object?> { ["error"] = ex.Message }));
    }

    private bool TryOwnInstance()
    {
        try { return _ownsInstance = _mutex!.WaitOne(0); }
        catch (AbandonedMutexException) { return _ownsInstance = true; }
    }

    private static void ReadDeveloperOptions(CommandLineOptions options, bool safeMode)
    {
        SelfTestMode = !safeMode && options.Has("self-test");
        OpenRuleEditorOnStart = options.Has("open-rule");
        OpenComboOnStart = options.Has("open-combo");
        CapturePath = options.Value("capture");
        OpenTrayMenuOnStart = options.Has("open-tray-menu");
        HoverCapture = options.Has("hover");
        HoverHeader = options.Has("hover-header");
        SelectFirstRow = options.Has("select-first");
        OpenRowMenuOnStart = options.Has("open-row-menu");
        RoundTripProcess = safeMode ? null : options.Value("roundtrip");
        OpenOverflowOnStart = options.Has("open-overflow");
        FillDemoRule = options.Has("fill-demo-rule");
        CaptureOverflowPath = options.Value("capture-overflow");
        HideAndKeep = safeMode ? null : options.Value("hide-and-keep");
        if (int.TryParse(options.Value("page"), out var page) && page is >= 0 and <= 4)
            StartPage = page;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        IsShuttingDown = true;
        _activation?.Dispose();
        try
        {
            if (Services is not null)
            {
                Services.Guard.Stop();
                if (!Services.Guard.IsSafeMode && Services.SettingsRepository.Get().RestoreOnExit)
                    Services.Guard.RestoreAll();
                Services.Dispose();
            }
        }
        catch { /* best-effort rollback */ }

        try
        {
            if (_ownsInstance) _mutex?.ReleaseMutex();
            _mutex?.Dispose();
        }
        catch { /* ignore */ }
    }

    private static void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // The whole exception, stack trace included: a crash in the UI
        // thread has to be traceable after the fact.
        Services?.Logger.Log("error", "dispatcher_exception",
            new Dictionary<string, object?>
            {
                ["error"] = e.Exception.Message,
                ["stack"] = e.Exception.ToString(),
            });
        e.Handled = true;
        MessageBox.Show(
            $"发生未处理的界面错误：{e.Exception.Message}\n\n程序将继续运行，已隐藏图标的恢复快照仍然有效。",
            "TrayPrecise", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private static void OnDomainException(object sender, UnhandledExceptionEventArgs e)
    {
        Services?.Logger.Log("error", "domain_exception",
            new Dictionary<string, object?>
            {
                ["error"] = (e.ExceptionObject as Exception)?.Message ?? "unknown",
                ["terminating"] = e.IsTerminating,
            });
    }

    public static void ApplyThemeFromSettings()
    {
        if (Shell is null || Services is null) return;
        Shell.ApplyThemeFromSettings();
    }
}
