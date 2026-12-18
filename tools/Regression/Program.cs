using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using TrayPrecise.Core.Abstractions;
using TrayPrecise.Core.Models;
using TrayPrecise.Infrastructure.Configuration;
using TrayPrecise.Infrastructure.Enumeration;
using TrayPrecise.Infrastructure.Logging;
using TrayPrecise.Infrastructure.Native;
using TrayPrecise.UI;
using TrayPrecise.UI.Bridge;
using NotifyIcon = System.Windows.Forms.NotifyIcon;

internal sealed class Regression : App
{
    private int _checks;
    private MainWindow _window = null!;
    private string _dir = "";
    private readonly TestTray _tray = new();

    [STAThread]
    private static int Main(string[] args)
    {
        var options = new CommandLineOptions(args);
        if (options.Has("fixture")) return RunFixture();
        App app = options.Has("activation-fixture") ? new ActivationFixture() : new Regression();
        // WPF cannot attach the compiled App.xaml to a derived application
        // in another assembly. Load just its shared styles and colours.
        var styles = XElement.Load(Path.Combine(AppContext.BaseDirectory, "ApplicationResources.xaml"));
        var resources = styles.Elements().Single();
        resources.Name = styles.Name.Namespace + "ResourceDictionary";
        resources.SetAttributeValue(XNamespace.Xmlns + "x", styles.GetNamespaceOfPrefix("x"));
        app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(resources.ToString());
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        return app.Run();
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        // Deliberately skip App.OnStartup. No Run entry, user settings or
        // recovery files are touched, and the repository filters by our PID.
        try
        {
            _dir = Path.Combine(Environment.CurrentDirectory, "obj", "regression", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            Services = new AppServices(new AppOptions
            {
                RecoveryPath = Path.Combine(_dir, "recovery.json"), LogLevel = "error",
            }, _dir, _tray);
            Services.SettingsRepository.Save(new AppSettings
            {
                GuardEnabled = true, PollIntervalMs = 60000, HideSelfTrayIcon = true,
                StartWithWindows = false, Theme = AppTheme.Light, MinimizeToTray = false,
                Hotkeys = new() { OpenWindow = "Ctrl+Alt+Shift+F", RestoreAll = "", ApplyRules = "" },
            });
            _window = new MainWindow
            {
                ShowInTaskbar = false, ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -25000, Top = -25000,
            };
            CheckCommandLine();
            await CheckBackgroundStartup();
            CaptureReadmeScreenshot("icon-management.png");
            await CheckActivation();
            CheckRules();
            await CheckEditor();
            await CheckRuleCards();
            if (new CommandLineOptions(e.Args).Has("live")) await CheckTray();
            Console.WriteLine($"PASS {_checks} checks. Test output: {_dir}");
            Shutdown(0);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            Shutdown(1);
        }
    }

    private void CheckCommandLine()
    {
        foreach (var arg in new[] { "-help", "-h", "/?" })
        {
            var options = new CommandLineOptions([arg]);
            Check(options.HelpRequested && !options.VersionRequested, arg + " selects help");
        }
        foreach (var arg in new[] { "-version", "-v" })
        {
            var options = new CommandLineOptions([arg]);
            Check(options.VersionRequested && !options.HelpRequested, arg + " selects version");
        }
        var legacy = new CommandLineOptions(["--background", "--help", "--version"]);
        Check(legacy.Has("background") && legacy.HelpRequested && legacy.VersionRequested,
            "legacy double-hyphen options are accepted");
    }

    private async Task CheckActivation()
    {
        var profile = Path.Combine(_dir, "activation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);
        var settingsFile = Path.Combine(profile, "settings.json");
        new JsonSettingsRepository(settingsFile).Save(new AppSettings
        {
            StartWithWindows = false, GuardEnabled = true, HideSelfTrayIcon = true, RestoreOnExit = true,
            Hotkeys = new() { OpenWindow = "", RestoreAll = "", ApplyRules = "" },
        });
        var settingsBefore = File.ReadAllText(settingsFile);

        async Task<string> State(Process app, string command = "state")
        {
            await app.StandardInput.WriteLineAsync(command);
            return await app.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)) ?? "";
        }

        async Task Send(params string[] args)
        {
            using var sender = ActivationFixture.Launch(profile, args);
            try
            {
                await sender.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
                Check(sender.ExitCode == 0, string.Join(" ", args) + " request accepted");
            }
            finally
            {
                if (!sender.HasExited) sender.Kill();
            }
        }

        async Task Close(Process app)
        {
            app.StandardInput.Close();
            try { await app.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8)); }
            finally { if (!app.HasExited) app.Kill(); }
        }

        using (var app = ActivationFixture.Launch(profile, "-background"))
        {
            try
            {
                Check(await State(app) == "False|Normal|False|True|True", "single-hyphen background starts hidden with guard");
                await Send("-show");
                Check(await State(app) == "True|Normal|False|True|True", "show opens the existing window");
                Check(await State(app, "minimize") == "True|Minimized|False|True|True", "existing window is minimized");
                await Send("-SHOW");
                Check(await State(app) == "True|Normal|False|True|True", "single-hyphen show restores the minimized window");
                await Send("-background");
                Check(await State(app) == "True|Normal|False|True|True", "duplicate background launch preserves the window");
                await State(app, "hide");
                await Send("-safe-mode", "-background");
                Check(await State(app) == "True|Normal|True|False|False", "safe mode opens the existing instance and pauses its guard");
                Check(File.ReadAllText(settingsFile) == settingsBefore, "safe mode leaves guard settings on disk unchanged");
                await Send("-show");
                Check(await State(app) == "True|Normal|True|False|False", "show keeps the current session in safe mode");
            }
            finally { await Close(app); }
        }

        using (var safe = ActivationFixture.Launch(profile, "-safe-mode"))
        {
            try { Check(await State(safe) == "True|Normal|True|False|False", "cold safe-mode startup opens with the guard disabled"); }
            finally { await Close(safe); }
        }

        using (var normal = ActivationFixture.Launch(profile, "-show"))
        {
            try { Check(await State(normal) == "True|Normal|False|True|True", "cold show starts normally and uses saved guard settings"); }
            finally { await Close(normal); }
        }
    }

    private void Check(bool ok, string label)
    {
        if (!ok) throw new Exception("FAIL " + label);
        Console.WriteLine("PASS " + label);
        _checks++;
    }

    private async Task Until(Func<bool> condition, string label, int timeout = 5500)
    {
        var deadline = Environment.TickCount64 + timeout;
        while (!condition() && Environment.TickCount64 < deadline) await Task.Delay(60);
        Check(condition(), label);
    }

    private async Task CheckBackgroundStartup()
    {
        var visibleBeforeOpen = false;
        DependencyPropertyChangedEventHandler trackVisibility = (_, args) => visibleBeforeOpen |= (bool)args.NewValue;
        _window.IsVisibleChanged += trackVisibility;
        _tray.ShowSamples = false;
        _window.Start(inBackground: true);
        await Task.Delay(120);
        var hwnd = new WindowInteropHelper(_window).Handle;
        Check(hwnd != 0 && !visibleBeforeOpen && !_window.IsVisible, "background startup never shows the window");
        Check(_tray.SampleScans == 0, "background startup defers the window's first scan");
        _window.IsVisibleChanged -= trackVisibility;

        var painted = false;
        _window.ContentRendered += (_, _) => painted = true;
        using var gate = new ManualResetEventSlim();
        _tray.ScanGate = gate;
        try
        {
            SendMessageW(hwnd, 0x0312, 1001, 0); // WM_HOTKEY, show main window
            await Until(() => _window.IsVisible && painted && _tray.SampleScans > 0,
                "hotkey opens and paints while Explorer scan is blocked");
        }
        finally
        {
            gate.Set();
            _tray.ScanGate = null;
        }

        var table = Control<StackPanel>("IconTable");
        await Until(() => table.Children.Count == 1, "unavailable tray shows the empty list");
        _tray.ShowSamples = true;
        await Until(() => table.Children.Count > 1, "tray list fills after Explorer is ready without manual refresh");

        _window.Hide();
        _tray.ShowSamples = false;
        SendMessageW(hwnd, 0x0312, 1001, 0);
        await Until(() => table.Children.Count == 1, "reopening the window refreshes its tray list");
        _tray.ShowSamples = true;
        SendMessageW(hwnd, RegisterWindowMessageW("TaskbarCreated"), 0, 0);
        await Until(() => table.Children.Count > 1, "taskbar restart refreshes the open window with the guard paused");
    }

    private sealed class TestTray : ITrayIconRepository
    {
        private readonly ClassicTrayRepository _real = new(new Win32Gateway(), new StructuredLogger("error"));
        public int? LivePid;
        public int? SecondPid;
        public volatile bool ShowSamples = true;
        public volatile ManualResetEventSlim? ScanGate;
        public int SampleScans;
        public ScanSnapshot Scan()
        {
            if (LivePid is not int pid)
            {
                Interlocked.Increment(ref SampleScans);
                ScanGate?.Wait(TimeSpan.FromSeconds(4));
                return new ScanSnapshot { CapturedAt = DateTime.UtcNow, Engine = "test", Icons = ShowSamples ? Samples : [] };
            }
            var snapshot = _real.Scan();
            return snapshot with { Icons = snapshot.Icons.Where(i => i.Pid == pid || i.Pid == SecondPid).ToArray() };
        }
    }

    private static readonly TrayIconEntry[] Samples =
    [
        new() { HWnd = 11, UId = 1, Pid = 311, ExecutablePath = @"C:\Demo\AutoHotkey.exe",
            ProcessName = "AutoHotkey", CommandLine = "AutoHotkey.exe volume.ahk", Tooltip = "音量调节" },
        new() { HWnd = 12, UId = 1, Pid = 312, ExecutablePath = @"C:\Demo\AutoHotkey.exe",
            ProcessName = "AutoHotkey", CommandLine = "AutoHotkey.exe notes.ahk", Tooltip = "快捷笔记" },
        new() { HWnd = 13, UId = 1, Pid = 313, ExecutablePath = @"C:\Demo\Shell.exe",
            ProcessName = "AutoHotkey", CommandLine = "volume.ahk", IsShellIcon = true },
    ];

    private static readonly HideRule Demo = new()
    {
        Id = "test", Name = "隐藏音量调节脚本", Note = "retain me",
        Conditions = [
            new() { Field = RuleField.ProcessName, Operator = RuleOperator.Equals, Value = "AutoHotkey" },
            new() { Field = RuleField.CommandLine, Operator = RuleOperator.Contains, Value = "volume.ahk" }
        ],
    };

    private void CheckRules()
    {
        var rules = Services.RuleService;
        Check(rules.Match(Samples, Demo).Single() == Samples[0], "all + shell protection");
        Check(rules.Match(Samples, Demo with { MatchMode = RuleMatchMode.Any }).Count == 2, "any + shell protection");
        Check(rules.Match(Samples, Demo with { IsEnabled = false }).Count == 0, "disabled rule");
        Check(rules.Match(Samples, Demo with { Conditions = [] }).Count == 0, "empty rule");
        HideRule Single(RuleField field, RuleOperator op, string value) => Demo with
            { Conditions = [new() { Field = field, Operator = op, Value = value }] };
        Check(rules.Match(Samples, Single(RuleField.ProcessName, RuleOperator.Equals, "autohotkey.EXE")).Count == 2, "exe name");
        Check(rules.Match(Samples, Single(RuleField.ExePath, RuleOperator.Equals,
            "\"" + Samples[0].ExecutablePath + "\"")).Count == 2, "quoted path");
        Check(rules.Match(Samples, Single(RuleField.ProcessName, RuleOperator.Contains,
            "AutoHot.exe")).Count == 0, "exe extension limits substring");
        Check(rules.Match(Samples, Single(RuleField.CommandLine, RuleOperator.Regex, "[")).Count == 0, "invalid regex");
        Check(rules.Match([Samples[0] with { CommandLine = "" }],
            Single(RuleField.CommandLine, RuleOperator.NotContains, "xyz")).Count == 0, "unavailable field fails closed");
        Check(rules.Match([Samples[0] with { WindowTitle = "test title" }],
            Single(RuleField.WindowTitle, RuleOperator.Equals, "TEST TITLE")).Count == 1, "window title");
        Check(rules.Match(Samples, Single(RuleField.WindowTitle, RuleOperator.Equals, "快捷笔记")).Count == 1, "legacy tip");
        var sample = Samples[0] with { ProcessStartTime = DateTime.UtcNow.AddMinutes(-1), WindowClass = "Demo" };
        var original = new RecoveryRecord
        {
            HWnd = sample.HWnd, UId = sample.UId, Pid = sample.Pid, HiddenAt = DateTime.UtcNow,
            IdentityKey = sample.IdentityKey, ExecutablePath = sample.ExecutablePath,
            ProcessName = sample.ProcessName, ProcessEntryCount = 1, WindowClass = sample.WindowClass,
        };
        bool Returns(params TrayIconEntry[] entries) => GuardService.FindReturned(original, entries, [original]) != null;
        Check(Returns(sample), "legacy snapshot");
        Check(Returns(sample with { UId = 500 }), "new uid");
        Check(Returns(sample with { HWnd = 101, UId = 500 }), "new window, same process");
        var legacy = original with { WindowClass = "", InstanceFingerprint = sample.InstanceFingerprint };
        Check(GuardService.FindReturned(legacy, [sample with { HWnd = 103, UId = 103 }], [legacy]) != null,
            "old snapshot with new window and uid");
        Check(!Returns(sample with { ProcessStartTime = original.HiddenAt.AddSeconds(1) }), "reused PID");
        Check(!Returns(sample with { Pid = 123 }), "different PID");
        Check(!Returns(sample with { ExecutablePath = "other.exe" }), "different executable");
        Check(!Returns(sample with { HWnd = 101 }, sample with { HWnd = 102 }), "ambiguous replacement");
        Check(!Returns(sample with { IsShellIcon = true }), "no replay on shell");
    }

    private T Control<T>(string name) => (T)_window.FindName(name);
    private object? Call(string name, params object?[] args) =>
        typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_window, args);

    private async Task CheckEditor()
    {
        var repo = Services.RuleRepository;
        var paused = Demo with { IsEnabled = false };
        repo.Add(paused);
        Call("OpenRule", paused);
        var preview = Control<TextBlock>("RulePreview");
        await Until(() => preview.Text.Contains("命中 1 个"), "all preview on paused rule");
        Check(Control<RadioButton>("MatchAll").IsChecked == true, "all selected");
        Capture("light");
        Control<RadioButton>("MatchAny").IsChecked = true;
        await Until(() => preview.Text.Contains("命中 2 个"), "any preview");
        Call("SaveRule_Click", null, new RoutedEventArgs());
        await Until(() => !Control<Border>("RuleOverlay").IsVisible, "paused rule saved");
        var persisted = new JsonRuleRepository(Path.Combine(_dir, "rules.json")).Get(Demo.Id)!;
        Check(persisted.MatchMode == RuleMatchMode.Any && !persisted.IsEnabled &&
              persisted.Note == Demo.Note && persisted.CreatedAt == Demo.CreatedAt, "round trip + paused state and metadata");
        Services.SettingsRepository.Save(Services.SettingsRepository.Get() with { Theme = AppTheme.Dark });
        Call("ApplyThemeFromSettings");
        Call("OpenRule", persisted);
        Check(Control<RadioButton>("MatchAny").IsChecked == true, "any restored");
        await Until(() => preview.Text.Contains("命中 2 个"), "reopened preview");
        Capture("dark");
        Call("AddCond_Click", null, new RoutedEventArgs());
        Call("SaveRule_Click", null, new RoutedEventArgs());
        Check(Control<Border>("RuleOverlay").IsVisible && repo.Get(Demo.Id)!.Conditions.Count == 2, "blank row never broadens a rule");
        var rows = Control<StackPanel>("CondBox");
        ((Grid)rows.Children[2]).Children.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(rows.Children.Count == 2, "remove condition");
        Control<RadioButton>("MatchAll").IsChecked = true;
        Call("SaveRule_Click", null, new RoutedEventArgs());
        await Until(() => !Control<Border>("RuleOverlay").IsVisible, "second save completed");
        Check(repo.Get(Demo.Id)!.MatchMode == RuleMatchMode.All, "switch back to all");
        repo.Remove(Demo.Id);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private void Page(int index)
    {
        Call("SetPage", index);
        _window.UpdateLayout();
    }

    private CheckBox RuleSwitch(string id) => Descendants<CheckBox>(Control<ItemsControl>("RuleList"))
        .Single(b => (string)b.Tag == id);

    private Button RuleButton(string id, string tooltip) =>
        Descendants<Button>(Control<ItemsControl>("RuleList"))
            .Single(b => (string)b.Tag == id && (string)b.ToolTip == tooltip);

    private static void Click(CheckBox control) =>
        typeof(CheckBox).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(control, null);

    private async Task CheckRuleCards()
    {
        var repo = Services.RuleRepository;
        var pathRule = new HideRule
        {
            Id = "path", Name = "同步工具", IsEnabled = false,
            Conditions = [new() { Field = RuleField.ExePath, Operator = RuleOperator.Equals, Value = @"D:\Tools\Sync\Sync.exe" }]
        };
        var either = new HideRule
        {
            Id = "notes", Name = "笔记与日历", MatchMode = RuleMatchMode.Any, Action = HideAction.HideAfterConfirm,
            Conditions = [
                new() { Field = RuleField.ProcessName, Operator = RuleOperator.Equals, Value = "Notes" },
                new() { Field = RuleField.ProcessName, Operator = RuleOperator.Equals, Value = "Calendar" }
            ]
        };
        repo.Add(Demo);
        repo.Add(pathRule);
        repo.Add(either);
        foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
        {
            Services.SettingsRepository.Save(Services.SettingsRepository.Get() with { Theme = theme });
            Call("ApplyThemeFromSettings");
            Page(1);
            await Task.Delay(100);
            _window.UpdateLayout();
            var list = Control<ItemsControl>("RuleList");
            var edit = RuleButton(Demo.Id, "编辑规则");
            var delete = RuleButton(Demo.Id, "删除规则");
            var toggle = RuleSwitch(Demo.Id);
            var bounds = new FrameworkElement[] { edit, delete, toggle }
                .Select(c => c.TransformToAncestor(list).TransformBounds(new Rect(c.RenderSize))).ToArray();
            Check(bounds[0].Right <= bounds[1].Left && bounds[1].Right < bounds[2].Left &&
                bounds.All(b => b.Height >= 31 && Math.Abs(b.Top - bounds[0].Top) < 1 && b.Right <= list.ActualWidth),
                theme + " aligned grouped controls");
            Check(Descendants<System.Windows.Shapes.Path>(list).Count() == 6 &&
                Descendants<Button>(list).All(b => System.Windows.Automation.AutomationProperties.GetName(b).Length > 0),
                theme + " vector actions with accessible names");
            Check(list.ActualHeight / list.Items.Count is > 55 and < 96 &&
                !Descendants<TextBlock>(list).Any(t => t.Text is "已启用" or "已暂停" or "已停用"),
                theme + " compact cards without status line");
            Check(toggle.IsChecked == true && RuleSwitch(pathRule.Id).IsChecked == false, theme + " states from saved rules");
            CapturePage("rules-" + theme.ToString().ToLowerInvariant());
            if (theme == AppTheme.Light)
                CaptureReadmeScreenshot("automatic-rules.png");
        }
        RuleButton(pathRule.Id, "编辑规则").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(Control<Border>("RuleOverlay").IsVisible && Control<TextBox>("RuleName").Text == pathRule.Name,
            "edit icon opens the correct rule");
        Call("CloseOverlay_Click", null, new RoutedEventArgs());
        RuleButton(pathRule.Id, "删除规则").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(Control<Border>("ConfirmOverlay").IsVisible, "delete icon asks for confirmation");
        Call("CloseOverlay_Click", null, new RoutedEventArgs());
        Check(repo.Get(pathRule.Id) != null, "cancel keeps the rule");
        var initial = _window.Width;
        _window.Width = _window.MinWidth;
        repo.Update(pathRule with
        {
            Name = new string('长', 120), Conditions = [ pathRule.Conditions[0] with { Value = new string('x', 500) } ],
        });
        Call("LoadState");
        await Task.Delay(120);
        _window.UpdateLayout();
        var narrow = Control<ItemsControl>("RuleList");
        var right = RuleSwitch(pathRule.Id).TranslatePoint(new Point(48, 0), narrow).X;
        CapturePage("rules-narrow");
        Check(right <= narrow.ActualWidth && narrow.ActualWidth < _window.MinWidth - 180 &&
            Descendants<TextBlock>(narrow).Any(t =>
                t.Inlines.OfType<System.Windows.Documents.Run>().Any(r => r.Text.Contains(new string('x', 100))) &&
                t.TextTrimming == TextTrimming.CharacterEllipsis && t.ActualWidth < right - 140),
            "minimum width and long values leave actions reachable");
        _window.Width = initial;
        foreach (var rule in repo.GetAll()) repo.Remove(rule.Id);
        Call("LoadState");
        Page(0);
    }

    private void CaptureReadmeScreenshot(string fileName)
    {
        var pathLabel = Control<TextBlock>("SbPath");
        var toasts = Control<StackPanel>("Toasts");
        var originalPath = pathLabel.Text;
        var originalVisibility = toasts.Visibility;
        var (width, height) = (_window.Width, _window.Height);
        try
        {
            // Keep the local checkout path and transient test notifications out of public screenshots.
            pathLabel.Text = @"快照存储 %LOCALAPPDATA%\TrayPrecise\recovery.json";
            toasts.Visibility = Visibility.Collapsed;
            _window.Width = 1120;
            _window.Height = 640;
            SelfCapture.Capture(_window, Path.Combine(_dir, fileName));
        }
        finally
        {
            pathLabel.Text = originalPath;
            toasts.Visibility = originalVisibility;
            _window.Width = width;
            _window.Height = height;
            _window.UpdateLayout();
        }
    }

    private void CapturePage(string name)
    {
        var page = Control<Grid>("Page1");
        var height = Math.Min(page.ActualHeight, Control<ItemsControl>("RuleList").ActualHeight + 145);
        var size = new Size(page.ActualWidth + 48, height);
        var bmp = new RenderTargetBitmap((int)Math.Ceiling(size.Width * 1.5), (int)Math.Ceiling(size.Height * 1.5),
            144, 144, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle((Brush)Resources["Bg"], null, new Rect(size));
            var pageBrush = new VisualBrush(page) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(new Point(page.Margin.Left, page.Margin.Top), page.RenderSize) };
            context.DrawRectangle(pageBrush, null, new Rect(new Point(24, 20), page.RenderSize));
        }
        bmp.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var stream = File.Create(Path.Combine(_dir, name + ".png"));
        encoder.Save(stream);
    }

    private void Capture(string name)
    {
        _window.UpdateLayout();
        var dialog = Control<Border>("RuleDialog");
        var frame = Control<Border>("ConditionFrame");
        var rows = Control<StackPanel>("CondBox");
        Check(frame.Background != null && rows.Background == null && frame.CornerRadius == new CornerRadius(10)
            && rows.ActualWidth < frame.ActualWidth, name + " four inset corners");
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(dialog.ActualWidth), (int)Math.Ceiling(dialog.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
            context.DrawRectangle(new VisualBrush(dialog), null, new Rect(dialog.RenderSize));
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(_dir, name + ".png"));
        encoder.Save(stream);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageW(nint hwnd, uint message, nint wParam, nint lParam);

    // A separate process owns the test icon. Closing stdin (including an
    // unexpected test exit) terminates the fixture and disposes its icon.
    private static int RunFixture()
    {
        NotifyIcon Create() => new() { Icon = System.Drawing.SystemIcons.Information,
            Text = "TrayPrecise regression", Visible = true };
        var icon = Create();
        using var timer = new System.Windows.Forms.Timer { Interval = 30 };
        var command = Task.Run(Console.ReadLine);
        timer.Tick += (_, _) =>
        {
            if (!command.IsCompleted) return;
            switch (command.Result)
            {
                case "recreate": icon.Visible = false; icon.Visible = true; break;
                case "dispose": icon.Dispose(); break;
                case "new": icon = Create(); break;
                default: System.Windows.Forms.Application.ExitThread(); return;
            }
            Console.WriteLine("ready");
            command = Task.Run(Console.ReadLine);
        };
        timer.Start();
        try { System.Windows.Forms.Application.Run(); }
        finally { icon.Dispose(); }
        return 0;
    }

    private async Task CheckSwitches(HideRule rule)
    {
        var list = Control<ItemsControl>("RuleList");
        CheckBox IconSwitch() => Descendants<CheckBox>(Control<StackPanel>("IconTable")).Single();
        async Task Verify(bool enabled, string title)
        {
            await Until(() => list.IsEnabled, title + " completed", 9000);
            Page(1);
            Check(RuleSwitch(rule.Id).IsChecked == enabled &&
                new JsonRuleRepository(Path.Combine(_dir, "rules.json")).Get(rule.Id)?.IsEnabled == enabled,
                title + " rule switch persisted");
            Page(0);
            Check(IconSwitch().IsChecked == !enabled &&
                _tray.Scan().Icons.Count == (enabled ? 0 : 1) &&
                Services.HideService.ActiveRecords.Count == (enabled ? 1 : 0) &&
                Control<TextBlock>("MHidden").Text == (enabled ? "1" : "0") &&
                Control<TextBlock>("MRules").Text == (enabled ? "1" : "0"), title + " matches actual tray and counts");
        }

        Call("LoadState");
        Page(1);
        Click(RuleSwitch(rule.Id));
        await Verify(false, "rule OFF -> show");
        Page(1);
        Click(RuleSwitch(rule.Id));
        await Verify(true, "rule ON -> hide");
        Click(IconSwitch());
        await Verify(false, "show -> rule OFF");
        Check(Services.Guard.Refresh() == default && _tray.Scan().Icons.Count == 1, "explicit show survives refresh");
        Click(IconSwitch());
        await Verify(true, "hide -> rule ON");
        Page(1);
        RuleButton(rule.Id, "删除规则").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(Control<Border>("ConfirmOverlay").IsVisible && _tray.Scan().Icons.Count == 0, "pending delete leaves target hidden");
        Call("ConfirmOk_Click", null, new RoutedEventArgs());
        await Until(() => list.IsEnabled, "delete completed");
        Check(list.Items.Count == 0 && Services.RuleRepository.Get(rule.Id) == null &&
            _tray.Scan().Icons.Count == 1 && !Services.HideService.ActiveRecords.Any(), "confirmed delete restores icon");
        Page(0);
        Check(IconSwitch().IsChecked == true, "delete updates icon switch");
        Check(Services.Guard.SaveRule(rule).Hidden == 1, "rule recreated");
    }

    private static Process StartFixture() =>
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "-fixture -live")
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true,
        })!;

    private async Task CheckRuleChanges(HideRule shared)
    {
        var guard = Services.Guard;
        var hide = Services.HideService;
        var rules = Services.RuleRepository;
        IReadOnlyList<TrayIconEntry> Icons() => _tray.Scan().Icons;
        var first = Icons().Single();
        var single = shared with
        {
            Id = "single", Name = "单实例",
            Conditions = [ new() { Field = RuleField.UiPid, Operator = RuleOperator.Equals, Value = first.Pid.ToString() } ],
        };
        Check(!guard.IsRunning, "paused guard during explicit actions");
        Check(guard.SaveRule(shared).Hidden == 1 && Icons().Count == 0, "explicit enable still applies once while paused");
        var saved = hide.ActiveRecords.Single();
        var overlap = guard.SaveRule(single);
        Check(overlap.Hidden == 0 && overlap.Retained == 1 && hide.ActiveRecords.Single() == saved,
            "overlap does not register a duplicate snapshot");
        var result = guard.SaveRule(shared with { IsEnabled = false });
        var next = hide.ActiveRecords.Single();
        Check(result.Retained == 1 && result.Restored == 0 && next.RuleId == single.Id &&
            next.HiddenAt == saved.HiddenAt && Icons().Count == 0, "ownership transferred without restoring");
        guard.SaveRule(single with { Name = "重命名" });
        Check(hide.ActiveRecords.Single().RuleName == "重命名" && Icons().Count == 0, "name synchronized");
        guard.SaveRule(shared);
        Check(guard.SaveRule(shared with { IsEnabled = false }).Retained == 1 && Icons().Count == 0,
            "disabling a secondary rule reports the existing owner");
        guard.SaveRule(shared);
        var show = guard.SetIconVisible(first, true);
        Check(show.Success && show.InstanceOnly && rules.Get(single.Id)!.IsEnabled && rules.Get(shared.Id)!.IsEnabled &&
            Icons().Count == 1, "overlapping rules keep independent switches");
        guard.Start();
        Check(guard.Refresh().Hidden == 0 && Icons().Count == 1, "overlap exception survives background scan");
        guard.Stop();
        Check(guard.SetIconVisible(first, false).Success && Icons().Count == 0, "hide clears overlap exception");
        var source = hide.ActiveRecords.Single().RuleId!;
        var other = source == single.Id ? shared.Id : single.Id;
        Check(guard.DeleteRule(source).Retained == 1 && hide.ActiveRecords.Single().RuleId == other &&
            Icons().Count == 0, "delete hands off to another active rule");
        Check(guard.DeleteRule(other).Restored == 1 && Icons().Count == 1, "delete last owner while paused");
        Check(guard.SetIconVisible(first, false).Success && hide.ActiveRecords.Single().RuleId == null,
            "without rules the visibility switch is manual");
        Check(guard.SaveRule(shared).Manual == 1, "enable explains an independent manual hide");
        Check(guard.SaveRule(shared with { IsEnabled = false }).Manual == 1, "disable reports manual hide");
        Check(Icons().Count == 0 && hide.ActiveRecords.Single().RuleId == null,
            "disable never removes a pre-existing manual hide");
        guard.DeleteRule(shared.Id);
        Check(guard.SetIconVisible(first, true).Success && Icons().Count == 1, "manual hide remains reversible");
        var ask = shared with { Action = HideAction.HideAfterConfirm };
        guard.SaveRule(shared);
        Check(guard.SaveRule(ask).Restored == 1 && Icons().Count == 1,
            "changing to confirmation releases prior automatic hide");
        Check(guard.ApplyRulesNow().Hidden == 0 && Icons().Count == 1, "no automatic confirmation");
        Check(guard.ApplyRulesNow(true).Hidden == 1 && guard.Refresh() == default && Icons().Count == 0,
            "approved hide remains until disabled");
        Check(guard.SaveRule(ask with { IsEnabled = false }).Restored == 1 && Icons().Count == 1,
            "disable confirmed rule restores icon");
        guard.DeleteRule(shared.Id);
        using var fixture = StartFixture();
        _tray.SecondPid = fixture.Id;
        try
        {
            await Until(() => Icons().Count == 2, "two isolated live tray instances");
            var second = Icons().Single(i => i.Pid == fixture.Id);
            Check(guard.SaveRule(shared).Hidden == 2 && Icons().Count == 0, "one rule hides both instances");
            var change = guard.SetIconVisible(first, true);
            Check(change.Success && change.InstanceOnly && rules.Get(shared.Id)!.IsEnabled &&
                Icons().Single().Pid == first.Pid && hide.ActiveRecords.Single().Pid == second.Pid,
                "show only one instance of the same executable");
            guard.Start();
            Check(guard.Refresh() == default && Icons().Single().Pid == first.Pid, "sibling exception survives refresh");
            var unrelated = single with { Conditions = [single.Conditions[0] with { Value = "0" }] };
            guard.SaveRule(unrelated);
            Check(Icons().Single().Pid == first.Pid, "unrelated save preserves manual exception");
            guard.DeleteRule(unrelated.Id);
            Check(guard.ApplyRulesNow().Hidden == 1 && Icons().Count == 0, "apply clears only the temporary override");
            guard.Stop();
            var retarget = shared with { Conditions = single.Conditions };
            result = guard.SaveRule(retarget);
            Check(result.Restored == 1 && hide.ActiveRecords.Single().Pid == first.Pid && Icons().Single().Pid == second.Pid,
                "editing a rule releases only unmatched instances");
            retarget = shared with { Conditions = [single.Conditions[0] with { Value = second.Pid.ToString() }] };
            result = guard.SaveRule(retarget);
            Check(result.Restored == 1 && result.Hidden == 1 && Icons().Single().Pid == first.Pid &&
                hide.ActiveRecords.Single().Pid == second.Pid, "retarget releases old and hides new in one change");
            var persisted = new JsonRuleRepository(Path.Combine(_dir, "rules.json")).Get(shared.Id)!;
            var reloaded = new HideService(Services.Win32, Services.Options, Services.Logger, Services.ActivityRepository);
            Check(persisted.Revision > 0 && reloaded.ActiveRecords.Single().RuleRevision == persisted.Revision,
                "rule revision and owner persisted for restart");
            Check(guard.DeleteRule(shared.Id).Restored == 1 && Icons().Count == 2, "delete after retarget restores last target");
        }
        finally
        {
            guard.Stop();
            fixture.StandardInput.Close();
            await fixture.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            _tray.SecondPid = null;
        }
    }

    private async Task CheckTray()
    {
        using var fixture = StartFixture();
        _tray.LivePid = fixture.Id;
        try { await ExerciseTray(fixture); }
        finally
        {
            Services.Guard.Stop();
            fixture.StandardInput.Close();
            await fixture.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        Check(fixture.HasExited && Services.Win32.ProcessStartedUtc(fixture.Id) == default, "terminated PID with retained process handle");
        Check(Services.HideService.CleanupStale() == 1 && !Services.HideService.ActiveRecords.Any(), "exited fixture retired");
    }

    private async Task ExerciseTray(Process fixture)
    {
        var guard = Services.Guard;
        var hide = Services.HideService;
        var rules = Services.RuleRepository;
        var hwnd = new WindowInteropHelper(_window).Handle;
        IReadOnlyList<TrayIconEntry> Icons() => _tray.Scan().Icons;
        void Recreate(string command = "recreate")
        {
            fixture.StandardInput.WriteLine(command);
            if (fixture.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult() != "ready")
                throw new InvalidOperationException("Fixture exited");
        }
        await Until(() => Icons().Count == 1, "isolated live icon");
        var entry = Icons().Single();
        Check(entry.Pid != Environment.ProcessId && entry.Pid == fixture.Id, "only the cross-process fixture is targeted");
        var ownRule = new HideRule
        {
            Id = "own", Name = "回归测试",
            Conditions = [
                new() { Field = RuleField.ProcessName, Operator = RuleOperator.Equals, Value = entry.ProcessName },
                new() { Field = RuleField.CommandLine, Operator = RuleOperator.Contains, Value = "-live" }
            ],
        };
        Check(Services.RuleService.Match([entry], ownRule).Count == 1, "live command line match");
        Check(guard.HideManually(entry, 1) && Icons().Count == 0, "manual hide with no rule");
        var before = hide.ActiveRecords.Single();
        Check(!File.ReadAllText(Services.Options.RecoveryPath).Contains("-live"), "no CLI in recovery");
        Console.WriteLine("Expect one hide_failed event for the deliberately missing test uid.");
        Check(!hide.Reapply(before, entry with { UId = 123456 }) && hide.ActiveRecords.Single() == before, "failed replay keeps snapshot");
        Recreate();
        await Until(() => Icons().Count == 1, "owner re-registered");
        Call("Refresh_Click", null, new RoutedEventArgs());
        await Until(() => Icons().Count == 0 && Control<TextBlock>("MHidden").Text == "1", "refresh replays manual hide");
        Check(hide.ActiveRecords.Single().HiddenAt == before.HiddenAt, "replay retains original timestamp");
        var beforeStart = guard.ScanCount;
        guard.Start();
        await Until(() => guard.ScanCount > beforeStart, "guard starts");
        var count = guard.ScanCount;
        SendMessageW(hwnd, 0x218, 18, 0);
        await Until(() => guard.ScanCount > count, "resume wakes 60s guard");
        await Task.Delay(250);
        Recreate();
        await Until(() => Icons().Count == 0, "delayed registration after simulated resume", 3200);
        Recreate();
        SendMessageW(hwnd, RegisterWindowMessageW("TaskbarCreated"), 0, 0);
        await Until(() => Icons().Count == 0, "taskbar reset replays manual hide", 2300);
        Recreate();
        Check(guard.RestoreManually(hide.ActiveRecords.Single()), "explicit restore");
        Check(guard.Refresh() == default && Icons().Count == 1 && !hide.ActiveRecords.Any(), "refresh respects restore");
        Call("OpenRule", ownRule);
        Call("SaveRule_Click", null, new RoutedEventArgs());
        await Until(() => !Control<Border>("RuleOverlay").IsVisible && Icons().Count == 0 &&
            hide.ActiveRecords.SingleOrDefault()?.RuleId == ownRule.Id, "save applies rule immediately");
        Recreate();
        Check(guard.Refresh().Reapplied == 1 && Icons().Count == 0, "rule re-applied even with snapshot");
        Recreate();
        guard.RestoreAll();
        Check(guard.Refresh() == default && Icons().Count == 1, "restore all is respected");
        Check(guard.ApplyRulesNow().Hidden == 1 && Icons().Count == 0, "explicit apply overrides restore");
        rules.Update(ownRule with { IsEnabled = false });
        guard.Refresh();
        Check(Icons().Count == 1 && !hide.ActiveRecords.Any(), "disabling restores a still-hidden icon");
        Check(guard.SaveRule(ownRule).Hidden == 1 && Icons().Count == 0, "re-enable hides the restored icon");
        await CheckSwitches(ownRule);
        Recreate();
        rules.Update(ownRule with { IsEnabled = false });
        guard.Refresh();
        Check(Icons().Count == 1 && !hide.ActiveRecords.Any(), "disabled rule does not replay");
        rules.Update(ownRule with { Action = HideAction.HideAfterConfirm });
        Check(guard.Refresh() == default && Icons().Count == 1, "confirmation required");
        Check(guard.ApplyRulesNow(true).Hidden == 1 && Icons().Count == 0, "confirmed apply");
        Recreate();
        guard.RestoreAll();
        guard.Stop();
        rules.Remove(ownRule.Id);
        Check(Icons().Count == 1 && hide.ActiveRecords.Count == 0, "all restored after confirmed rule");
        await CheckRuleChanges(ownRule);
        Check(guard.SaveRule(ownRule).Hidden == 1, "rule hide before simulated restore failure");
        var unavailable = hide.ActiveRecords.Single();
        Recreate("dispose");
        await Until(() => !Services.Win32.IsWindow(unavailable.HWnd), "temporary owner gap");
        var disable = guard.SaveRule(ownRule with { IsEnabled = false });
        Check(disable.Failed == 1 && disable.Restored == 0 && hide.ActiveRecords.Single() == unavailable,
            "failed restore keeps original snapshot and reports failure");
        var previous = new HideService(Services.Win32, Services.Options, Services.Logger, Services.ActivityRepository);
        Check(previous.ActiveRecords.Single() == unavailable, "pending restore survives restart");
        Recreate("new");
        Check(guard.Refresh().Restored == 1 && !hide.ActiveRecords.Any() && Icons().Count == 1,
            "retry accepts a new owner without hiding the icon again");
        guard.DeleteRule(ownRule.Id);
        Check(guard.HideManually(Icons().Single(), 1), "manual hide before window replacement");
        var old = hide.ActiveRecords.Single();
        Recreate("dispose");
        await Until(() => !Services.Win32.IsWindow(old.HWnd), "original owner destroyed");
        var reloaded = new HideService(Services.Win32, Services.Options, Services.Logger, Services.ActivityRepository);
        Check(reloaded.ActiveRecords.Single() == old, "restart during registration gap preserves snapshot");
        Check(guard.Refresh() == default && hide.ActiveRecords.Single() == old, "empty scan preserves snapshot");
        Recreate("new");
        var replacement = Icons().Single();
        Check(replacement.HWnd != old.HWnd, "new owner window");
        Check(guard.Refresh().Reapplied == 1 && Icons().Count == 0 &&
            hide.ActiveRecords.Single().HWnd == replacement.HWnd, "migrated to new window with no rule");
        Check(await Task.Run(() => guard.RestoreManually(hide.ActiveRecords.Single())), "restore on replacement window");
        await Until(() => Icons().Count == 1, "restored fixture visible");
        rules.Add(ownRule);
        Check(guard.Refresh() == default && Icons().Count == 1, "paused guard skips automatic rules");
        guard.Start();
        await Task.Delay(150);
        Check(Icons().Count == 1, "manual exception survives guard start");
        Recreate("dispose");
        guard.Refresh();
        Recreate("new");
        Check(guard.Refresh() == default && Icons().Count == 1, "manual restore survives replacement window");
        Check(guard.Refresh(ownRule.Id).Hidden == 1 && Icons().Count == 0, "enable rule applies to manually restored icon");
        guard.Stop();

        Check(guard.RestoreManually(hide.ActiveRecords.Single()) && guard.HideManually(Icons().Single(), 1),
            "manual snapshot exists before entering safe mode");
        var manualRecord = hide.ActiveRecords.Single();
        _window.EnterSafeMode();
        Recreate();
        await Until(() => Icons().Count == 1, "manually hidden icon returns during safe mode");
        var beforeSafeRefresh = guard.ScanCount;
        guard.Start();
        SendMessageW(hwnd, RegisterWindowMessageW("TaskbarCreated"), 0, 0);
        Check(!guard.IsRunning && guard.Refresh() == default && guard.ApplyRulesNow(true) == default &&
            guard.SaveRule(ownRule) == default && guard.ScanCount == beforeSafeRefresh &&
            Icons().Count == 1 && hide.ActiveRecords.Single() == manualRecord,
            "safe mode suppresses rule application and replay even on refresh");
        Check(guard.SetIconVisible(guard.FromRecord(manualRecord), true).Success && Icons().Count == 1,
            "explicit recovery still works in safe mode");
        Check(guard.SetIconVisible(Icons().Single(), false).Success && Icons().Count == 0 &&
            hide.ActiveRecords.Single().RuleId is null && rules.Get(ownRule.Id)!.IsEnabled,
            "an explicit hide in safe mode does not change rule ownership or settings");
    }
}
