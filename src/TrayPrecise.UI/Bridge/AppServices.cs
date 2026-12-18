using System.IO;
using TrayPrecise.Core.Abstractions;
using TrayPrecise.Core.Models;
using TrayPrecise.Infrastructure.Configuration;
using TrayPrecise.Infrastructure.Enumeration;
using TrayPrecise.Infrastructure.Logging;
using TrayPrecise.Infrastructure.Native;

namespace TrayPrecise.UI.Bridge;

/// <summary>
/// Composition root for all services used by the UI. No business logic here.
/// </summary>
public sealed class AppServices : IDisposable
{
    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TrayPrecise");

    public AppOptions Options { get; }
    public IStructuredLogger Logger { get; }
    public Win32Gateway Win32 { get; }
    public ITrayIconRepository Repository { get; }
    public IRuleService RuleService { get; }
    public IHideService HideService { get; }
    public IRuleRepository RuleRepository { get; }
    public ISettingsRepository SettingsRepository { get; }
    public IActivityRepository ActivityRepository { get; }
    public DiagnosticService Diagnostics { get; }
    public HideService ConcreteHideService { get; }
    public GuardService Guard { get; }
    public InstanceLabelResolver InstanceResolver { get; }

    /// <summary>
    /// Opens the notification area's overflow panel ("^"). The icons that
    /// live there only have a position while the panel is open.
    /// </summary>
    public TrayOverflow Overflow { get; }

    public AppServices(bool safeMode = false) : this(AppOptions.Load(), DataDirectory, safeMode: safeMode)
    {
        if (!safeMode) StartupService.Apply(SettingsRepository.Get().StartWithWindows);
    }

    // Explicit profiles can run a regression test without reading the user's
    // rules or changing the startup entry.
    public AppServices(AppOptions options, string dataDirectory, ITrayIconRepository? repository = null,
        bool safeMode = false)
    {
        Directory.CreateDirectory(dataDirectory);
        Options = options;
        Logger = new StructuredLogger(Options.LogLevel);
        Win32 = new Win32Gateway();
        Repository = repository ?? new ClassicTrayRepository(Win32, Logger, 256);
        InstanceResolver = new InstanceLabelResolver(Logger);
        RuleService = new RuleService();
        ActivityRepository = new JsonActivityRepository(Path.Combine(dataDirectory, "activity.json"));
        RuleRepository = new JsonRuleRepository(Path.Combine(dataDirectory, "rules.json"));
        SettingsRepository = new JsonSettingsRepository(Path.Combine(dataDirectory, "settings.json"));
        Overflow = new TrayOverflow();
        ConcreteHideService = new HideService(Win32, Options, Logger, ActivityRepository, cleanUpOnStart: !safeMode);
        HideService = ConcreteHideService;
        Diagnostics = new DiagnosticService(Repository, Win32, Options, Logger);
        Guard = new GuardService(
            Repository, RuleService, HideService, RuleRepository,
            ActivityRepository, SettingsRepository, Logger, Win32, safeMode);

        ActivityRepository.Append(new ActivityEvent
        {
            Id = Guid.NewGuid().ToString("N"),
            Timestamp = DateTime.UtcNow,
            Type = ActivityType.Startup,
            Title = "TrayPrecise 已启动",
            Detail = safeMode ? "安全模式已启动，守卫已暂停。" : "已加载托盘管理设置。",
        });
    }

    public void StartGuard() => Guard.Start();

    public void Dispose()
    {
        Guard.Dispose();
        Logger.Log("info", "shutdown");
    }
}
