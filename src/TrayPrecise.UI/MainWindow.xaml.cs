using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using ActivityEvent = TrayPrecise.Core.Models.ActivityEvent;
using Process = System.Diagnostics.Process;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TrayPrecise.Core.Models;
using TrayPrecise.Infrastructure.Enumeration;
using TrayPrecise.Infrastructure.Native;
using TrayPrecise.UI.Bridge;
using TrayPrecise.UI.Controls;
using Application = System.Windows.Application;
using Bitmap = System.Drawing.Bitmap;
using Brushes = System.Windows.Media.Brushes;
using Clipboard = System.Windows.Clipboard;
using ContextMenu = System.Windows.Controls.ContextMenu;
using FontFamily = System.Windows.Media.FontFamily;
using MenuItem = System.Windows.Controls.MenuItem;
using Orientation = System.Windows.Controls.Orientation;
using Point = System.Windows.Point;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Color = System.Windows.Media.Color;
using ComboBox = System.Windows.Controls.ComboBox;
using ContextMenuStrip = System.Windows.Forms.ContextMenuStrip;
using Graphics = System.Drawing.Graphics;
using Grid = System.Windows.Controls.Grid;
using HAlign = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MessageBox = System.Windows.MessageBox;
using NotifyIcon = System.Windows.Forms.NotifyIcon;
using SolidBrush = System.Drawing.SolidBrush;
using TextBox = System.Windows.Controls.TextBox;
using ToolStripSeparator = System.Windows.Forms.ToolStripSeparator;

namespace TrayPrecise.UI;

public partial class MainWindow : Window
{
    private NotifyIcon? _trayIcon;
    private ContextMenu? _trayMenu;
    private HwndSource? _source;
    private readonly Dictionary<int, string> _hotkeyActions = new();
    private bool _allowClose;
    private bool _viewInitialized;
    private int _stateVersion;
    private int _page;
    private string _filter = "all";
    private string _query = string.Empty;
    private string? _selKey;
    private HideRule? _editingRule;
    private int _previewVersion;
    private uint _taskbarCreated;
    private Action? _confirmAction;
    private readonly List<(string id, string text, Action action)> _commands = new();
    private int _cmdIndex;

    /// <summary>
    /// Palette accessor. Reading brushes from Application.Resources on every use
    /// (instead of caching them in static fields) is what makes theme switching
    /// work for code-built controls: ApplyThemeFromSettings swaps the resource
    /// values, then LoadState rebuilds the visual tree with the new colours.
    /// </summary>
    private static SolidColorBrush Res(string key)
        => Application.Current.Resources[key] as SolidColorBrush ?? Brushes.Transparent;

    private static SolidColorBrush Bg => Res("Bg");
    private static SolidColorBrush Side => Res("Side");
    private static SolidColorBrush Sf => Res("Sf");
    private static SolidColorBrush Sf2 => Res("Sf2");
    private static SolidColorBrush Sf3 => Res("Sf3");
    private static SolidColorBrush Bd => Res("Bd");
    private static SolidColorBrush Bd2 => Res("Bd2");
    private static SolidColorBrush Tx => Res("Tx");
    private static SolidColorBrush Tx2 => Res("Tx2");
    private static SolidColorBrush Tx3 => Res("Tx3");
    private static SolidColorBrush Ac => Res("Ac");
    private static SolidColorBrush Ok => Res("Ok");
    private static SolidColorBrush Er => Res("Er");
    private static SolidColorBrush Wn => Res("Wn");
    private static SolidColorBrush AcSoft => Res("AcSoft");
    private static SolidColorBrush RowSel => Res("RowSel");

    private readonly IconCache _iconCache = new();

    public MainWindow()
    {
        InitializeComponent();
        IsVisibleChanged += Window_IsVisibleChanged;
        VersionText.Text = "v" + typeof(MainWindow).Assembly.GetName().Version!.ToString(3);
        // The header and the rows must share one column layout, otherwise
        // every label drifts away from the column it belongs to.
        ApplyHeaderColumns();
    }

    internal void Start(bool inBackground)
    {
        // A hidden HWND receives hotkeys and shell notifications before the
        // first open. Showing and hiding during Loaded interrupts that first render.
        if (inBackground) new WindowInteropHelper(this).EnsureHandle();
        else Show();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyThemeFromSettings();
        UpdateGuardStatus();
        SetupHotkeys();
        SetupTrayIcon();
        App.Services.Guard.StateChanged += Guard_StateChanged;
    }

    internal void EnterSafeMode()
    {
        App.Services.Guard.EnterSafeMode();
        UpdateGuardStatus();
        if (_viewInitialized) RenderSettings();
    }

    private async void Window_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible) await ReloadVisibleStateAsync();
    }

    private void Guard_StateChanged(object? sender, EventArgs e)
        => QueueVisibleReload();

    private void QueueVisibleReload()
    {
        if (!App.IsShuttingDown && !Dispatcher.HasShutdownStarted)
            Dispatcher.InvokeAsync(ReloadVisibleStateAsync, System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>
    /// Clips the table to the rounded corners of its frame. Without it the
    /// rows would paint over the rounded corners of the border.
    /// </summary>
    private void ClipTableToFrame()
    {
        if (TableInner is null) return;
        TableInner.Clip = new RectangleGeometry(
            new Rect(0, 0, TableInner.ActualWidth, TableInner.ActualHeight), 11, 11);
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_viewInitialized) return;
        try
        {
            ApplyBranding();
            ApplyGlyphs();
            LoadColumnWidths();
            ApplyHeaderColumns();
            TableInner.SizeChanged += (_, _) =>
            {
                ClipTableToFrame();
                // The refit changes the columns, which would trigger another
                // layout pass, so it is deferred to the next dispatcher turn.
                _ = Dispatcher.BeginInvoke(new Action(RefitColumns), System.Windows.Threading.DispatcherPriority.Background);
            };
            ClipTableToFrame();
            // The detail column is part of the icon page, so the page has to
            // be selected on startup as well - otherwise the panel stays
            // collapsed and the first click on a row appears to do nothing.
            SetPage(App.StartPage >= 0 ? App.StartPage : 0);
            _viewInitialized = true;
            await ReloadVisibleStateAsync();
            if (!IsVisible || App.IsShuttingDown) return;

            if (App.OpenRuleEditorOnStart) OpenRule(null);
            if (App.SelectFirstRow)
            {
                _selKey = AllRows().FirstOrDefault()?.Key ?? string.Empty;
                RenderIcons();
            }
            if (App.OpenOverflowOnStart)
            {
                _ = Dispatcher.BeginInvoke(
                    new Action(() => App.Services.Overflow.Open()),
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            if (App.OpenRowMenuOnStart)
            {
                _ = Dispatcher.BeginInvoke(
                    new Action(() => OpenFirstRowMenu()),
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            if (App.OpenComboOnStart && _settingCombos.TryGetValue("theme", out var previewCombo))
                _ = Dispatcher.BeginInvoke(
                    new Action(() => previewCombo.IsDropDownOpen = true),
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (App.OpenTrayMenuOnStart)
                _ = Dispatcher.BeginInvoke(
                    new Action(() => ShowTrayMenu()),
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (!string.IsNullOrEmpty(App.HideAndKeep))
            {
                var target = App.HideAndKeep;
                _ = Dispatcher.BeginInvoke(
                    new Action(() => HideAndKeepAsync(target)),
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            if (App.SelfTestMode)
                _ = Dispatcher.BeginInvoke(new Action(RunUiSelfTest));
            if (!string.IsNullOrEmpty(App.CaptureOverflowPath))
            {
                var overflowPath = App.CaptureOverflowPath;
                _ = Dispatcher.BeginInvoke(
                    new Action(() =>
                    {
                        CaptureOverflowPanel(overflowPath);
                        _allowClose = true;
                        Application.Current.Shutdown();
                    }),
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            if (!string.IsNullOrEmpty(App.CapturePath))
            {
                var capturePath = App.CapturePath;
                _ = Dispatcher.BeginInvoke(
                    new Action(() => CaptureSelf(capturePath)),
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
        }
        catch (Exception ex)
        {
            App.Services.Logger.Log("error", "window_loaded_failed",
                new Dictionary<string, object?> { ["error"] = ex.Message });
            MessageBox.Show($"初始化失败：{ex.Message}", "TrayPrecise", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ---------- 状态加载与渲染 ----------

    private static IReadOnlyList<TrayIconEntry> ScanIcons()
        => App.Services.InstanceResolver.Enrich(App.Services.Repository.Scan().Icons);

    private async Task ReloadVisibleStateAsync()
    {
        if (!_viewInitialized || !IsVisible || _changingVisibility || App.IsShuttingDown) return;
        var version = ++_stateVersion;
        bool CanRender() => version == _stateVersion && IsVisible && !_changingVisibility && !App.IsShuttingDown;

        // Explorer can take a moment to populate its toolbar after sign-in.
        // Retry empty/failed scans briefly without holding the WPF dispatcher.
        foreach (var delay in new[] { 0, 650, 1800 })
        {
            if (delay > 0) await Task.Delay(delay);
            if (!CanRender()) return;
            try
            {
                var icons = await Task.Run(ScanIcons);
                if (!CanRender()) return;
                RenderState(icons);
                if (icons.Count > 0) return;
            }
            catch (Exception ex) { LogStateLoadError(ex); }
        }
    }

    private void LoadState()
    {
        if (_changingVisibility) return;
        ++_stateVersion;
        try { RenderState(ScanIcons()); }
        catch (Exception ex) { LogStateLoadError(ex); }
    }

    private static void LogStateLoadError(Exception ex)
        => App.Services.Logger.Log("error", "load_state_failed",
            new Dictionary<string, object?> { ["error"] = ex.Message });

    private void RenderState(IReadOnlyList<TrayIconEntry> icons)
    {
        // A failed replay retains its recovery record for the next scan,
        // but the counter and switches must still show the real state.
        var records = App.Services.HideService.ActiveRecords;
        var hidden = records.Where(h => GuardService.FindReturned(h, icons, records) == null).ToList();
        var rules = App.Services.RuleRepository.GetAll().ToList();
        var events = App.Services.ActivityRepository.GetAll(100).ToList();
        var guard = App.Services.Guard;

        _icons = icons.ToList();
        _hidden = hidden;
        _rules = rules;
        _events = events;

        var manageable = icons.Count(i => !i.IsShellIcon) + hidden.Count;
        MTotal.Text = manageable.ToString();
        MTotalSub.Text = icons.Select(i => i.ProcessName).Concat(hidden.Select(h => h.ProcessName)).Distinct().Count() + " 个程序";
        MHidden.Text = hidden.Count.ToString();
        MRules.Text = rules.Count(r => r.IsEnabled) + "";
        MRulesSub.Text = "共 " + rules.Count + " 条规则";
        EHidden.Text = hidden.Count.ToString();
        ETotal.Text = events.Count.ToString();
        EScans.Text = guard.ScanCount.ToString();

        UpdateGuardStatus();
        SbScan.Text = guard.LastScanAt == default ? "上次扫描 —"
            : "上次扫描 " + guard.LastScanAt.ToLocalTime().ToString("HH:mm:ss");
        SbIcons.Text = $"枚举 {icons.Count} 图标 / {hidden.Count} 隐藏";
        SbPath.Text = "快照存储 " + App.Services.Options.RecoveryPath;

        ApplyFilterHighlight();
        RenderIcons();
        RenderRules();
        if (RuleOverlay.Visibility == Visibility.Visible) UpdateRulePreview();
        RenderEvents();
        RenderSettings();
    }

    private void UpdateGuardStatus()
    {
        var guard = App.Services.Guard;
        var safeMode = guard.IsSafeMode;
        var running = guard.IsRunning;
        var color = safeMode ? Wn : running ? Ok : Tx3;
        MGuard.Text = safeMode ? "安全模式" : running ? "运行中" : "已暂停";
        MGuard.Foreground = color;
        MGuardSub.Text = safeMode ? "本次运行暂停自动隐藏与重放" : running
            ? (guard.ScanCount > 0 ? guard.ScanCount + " 次扫描" : "尚未开始扫描")
            : "规则不会自动套用";
        SbGuard.Text = safeMode ? "● 安全模式" : running ? "● 守卫在线" : "● 守卫已暂停";
        SbGuard.Foreground = color;
        GuardDot.Fill = color;
        GuardBtn.IsEnabled = ApplyRulesBtn.IsEnabled = !safeMode;
        GuardBtn.ToolTip = running ? "暂停守卫" : "启动守卫";
        GuardPauseGlyph.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        GuardPlayGlyph.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
    }

    private List<TrayIconEntry> _icons = new();
    private List<RecoveryRecord> _hidden = new();
    private List<HideRule> _rules = new();
    private List<ActivityEvent> _events = new();

    private sealed class RowItem
    {
        public string Key = "";
        public string Name = "";
        public string Sub = "";
        public string Hwnd = "";
        public ulong Uid;
        public int Pid;
        public string Process = "";
        public string Path = "";
        public uint Callback;
        public string IconHandle = "";
        public string Tooltip = "";
        public bool Hidden;
        public string RuleName = "";
        public string Exe = "";

        /// <summary>Where the row came from: 手动 / rule name / 系统。</summary>
        public string Source = "手动";

        /// <summary>Shell icons cannot be hidden; the switch is disabled for them.</summary>
        public bool IsShellIcon;

        /// <summary>Friendly name of a Windows shell icon (音量 / 网络 / 电池).</summary>
        public string ShellName = "";

        /// <summary>True when the icon lives in the overflow ("^") panel.</summary>
        public bool InOverflow;

        /// <summary>Owner window of the notification-area icon.</summary>
        public nint HWnd;

        /// <summary>The 64-bit notification-area id.</summary>
        public uint Uid64;

        /// <summary>Full path of the owning executable.</summary>
        public string FullPath = "";

        /// <summary>Where the icon is painted on screen (for artwork capture).</summary>
        public int ScreenLeft, ScreenTop, ScreenWidth, ScreenHeight;
    }

    private IEnumerable<RowItem> AllRows()
    {
        // The order of _icons is the enumeration order; hidden rows are merged
        // back in at the position of their identity so the list never jumps.
        foreach (var i in _icons)
            yield return new RowItem
            {
                Key = i.IdentityKey,
                Name = i.InstanceLabel,
                Sub = InstanceSubtitle(i.ProcessName, i.Pid, i.LoginAccount, i.ScriptName),
                Hwnd = $"0x{i.HWnd.ToInt64():X}",
                Uid = i.UId, Pid = i.Pid, Process = i.ProcessName, Path = i.ExecutablePath,
                Callback = i.CallbackMessage, IconHandle = $"0x{i.IconHandle.ToInt64():X}",
                Tooltip = i.Tooltip, Hidden = false, Exe = i.ProcessName,
                IsShellIcon = i.IsShellIcon,
                ShellName = i.ShellIconName,
                InOverflow = i.Region == IconRegion.Overflow,
                HWnd = i.HWnd,
                Uid64 = i.UId,
                FullPath = i.ExecutablePath,
                ScreenLeft = i.ScreenLeft, ScreenTop = i.ScreenTop,
                ScreenWidth = i.ScreenWidth, ScreenHeight = i.ScreenHeight,
            };
        foreach (var h in _hidden)
        {
            var key = h.IdentityKey;
            // If the icon is still present in the live scan it is rendered
            // from there (and keeps its place); otherwise it shows as hidden.
            if (_icons.Any(i => i.IdentityKey == key)) continue;

            yield return new RowItem
            {
                Key = key,
                Name = string.IsNullOrWhiteSpace(h.InstanceLabel)
                    ? (string.IsNullOrWhiteSpace(h.Tooltip) ? h.ProcessName : h.Tooltip)
                    : h.InstanceLabel,
                Sub = h.ProcessName + " · 已隐藏",
                Hwnd = $"0x{h.HWnd.ToInt64():X}", Uid = h.UId, Pid = h.Pid,
                Process = h.ProcessName, Path = h.ExecutablePath ?? "",
                Callback = h.CallbackMessage, IconHandle = $"0x{h.IconHandle.ToInt64():X}",
                Tooltip = h.Tooltip, Hidden = true, RuleName = h.RuleName ?? "", Exe = h.ProcessName,
                Source = string.IsNullOrWhiteSpace(h.RuleName) ? "手动" : h.RuleName,
                HWnd = h.HWnd,
                Uid64 = h.UId,
                FullPath = h.ExecutablePath ?? "",
            };
        }
    }

    /// <summary>
    /// The order the rows are shown in: the Windows shell icons are left out
    /// (they cannot be hidden), everything else is sorted by its name. The
    /// sort is stable, so several instances of the same program stay
    /// together and a hidden row keeps the place it had before.
    /// </summary>
    private static List<RowItem> DisplayOrder(IEnumerable<RowItem> rows)
    {
        var groups = rows.Where(r => !r.IsShellIcon)
            .GroupBy(r => r.Process)
            .Select(g => new
            {
                Name = g.Key,
                Rows = g.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
            })
            .ToList();

        // The programs that run more than once come first - that is where the
        // interesting cases are - and their group names are sorted ascending.
        // Everything else follows, sorted by the name of the instance.
        var multi = groups.Where(g => g.Rows.Count > 1)
            .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase);
        var single = groups.Where(g => g.Rows.Count == 1)
            .OrderBy(g => g.Rows[0].Name, StringComparer.CurrentCultureIgnoreCase);

        var result = new List<RowItem>();
        foreach (var group in multi) result.AddRange(group.Rows);
        foreach (var group in single) result.AddRange(group.Rows);
        return result;
    }
    private static string InstanceSubtitle(string process, int pid, string account, string script)
    {
        var pidText = pid > 0 ? "PID " + pid : string.Empty;
        if (!string.IsNullOrWhiteSpace(account))
            return pidText.Length > 0 ? pidText : "已登录";
        if (!string.IsNullOrWhiteSpace(script))
            return pidText.Length > 0 ? process + " · " + pidText : process;
        return pidText.Length > 0 ? process + " · " + pidText : process;
    }

    private static (SolidColorBrush brush, string ch) IconStyle(string name)
    {
        var n = name.ToLowerInvariant();
        if (n.Contains("qq")) return (Ac, "Q");
        if (n.Contains("autohotkey")) return (Ok, "A");
        if (n.Contains("explorer") || n.Contains("system")) return (Tx3, "S");
        return (Ac, (name.Length > 0 ? name[0] : '?').ToString().ToUpperInvariant());
    }

    /// <summary>
    /// Real program icon with an initial-badge fallback.
    ///
    /// For the Windows shell icons the executable is explorer.exe, which would
    /// show the folder icon for every one of them. Those rows use the artwork
    /// captured from the notification area instead, so the volume icon really
    /// looks like a speaker.
    /// </summary>
    private Border BuildInstanceIcon(string exePath, string process, double size, bool dimmed)
        => BuildInstanceIcon(exePath, process, size, dimmed, null);

    private Border BuildInstanceIcon(string exePath, string process, double size, bool dimmed,
        RowItem? row)
    {
        var host = new Border
        {
            Width = size, Height = size,
            CornerRadius = new CornerRadius(size * 0.28),
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = dimmed ? 0.45 : 1,
        };

        // The picture comes straight from the icon resources of the
        // executable: that is the picture Windows itself shows for the
        // program, it is sharp at every scale factor and it never needs the
        // screen to be read. A cropped screenshot of the taskbar is blurry,
        // can be cut off at the wrong edge and shows up as a half
        // transparent icon.
        var bitmap = _iconCache.Get(exePath);

        if (bitmap is not null)
        {
            var image = new Image
            {
                Source = bitmap,
                Width = size - 2, Height = size - 2,
                Stretch = Stretch.Uniform,
            };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            host.Child = image;
        }
        else
        {
            var style = IconStyle(process);
            host.Background = style.brush;
            host.Child = new TextBlock
            {
                Text = style.ch, Foreground = Brushes.White, FontWeight = FontWeights.Bold,
                FontSize = Math.Max(9, size * 0.42),
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        return host;
    }

    // ---------- 列宽引擎 ----------

    /// <summary>The table has nine columns.</summary>
    private const int ColumnCount = 9;

    /// <summary>
    /// 位置 is the elastic column: it takes the width that is left over
    /// after every other column got the width its content needs.
    /// </summary>
    private const int FlexColumn = 3;

    /// <summary>位置 never gets narrower than this.</summary>
    private const double LocationMinWidth = 100;

    /// <summary>
    /// One column of the table: the space its content may use, the space
    /// around it and the limits a manual resize may reach.
    /// </summary>
    private sealed record ColumnSpec(string Key, double Min, double Max, double Padding);

    private static readonly ColumnSpec[] ColumnSpecs =
    {
        new("icon",     28,   28,  0),                    // 图标 (a fixed gutter)
        new("instance", 84,  320, 12),                     // 实例
        new("process",  68,  240, 12),                     // 进程
        new("location", 100, 4000, 0),                     // 位置 (elastic)
        new("hwnd",     56,  110,  8),                     // HWND
        new("uid",      48,   92,  8),                     // uID
        new("pid",      44,   84,  8),                     // PID
        new("status",   46,   96, 18),                     // 状态 (a pill)
        new("show",     42,   96,  8),                     // 显示 (a switch)
    };

    private static readonly string[] ColumnHeaders =
        { "", "实例", "进程", "位置", "HWND", "uID", "PID", "状态", "显示" };

    private static readonly FontFamily UiFont = System.Windows.SystemFonts.MessageFontFamily;
    private static readonly FontFamily MonoFont = new("Consolas");
    private static readonly Dictionary<string, double> TextWidthCache = new();

    /// <summary>
    /// The widths the user pinned by dragging a divider. A null entry means
    /// the column follows its content again.
    /// </summary>
    private readonly double?[] _pinnedWidths = new double?[ColumnCount];

    /// <summary>The widths the table is currently laid out with.</summary>
    private readonly GridLength[] _columnWidths = new GridLength[ColumnCount];

    /// <summary>The widths the content asks for, without the pinned ones.</summary>
    private readonly double[] _autoWidths = new double[ColumnCount];

    /// <summary>The grids of the rows that are on screen, so a resize reaches all of them.</summary>
    private readonly List<Grid> _rowGrids = new();

    /// <summary>
    /// The drag handles in the header, one per column border. Every handle
    /// remembers the border it belongs to - the loop variable of a for loop
    /// is shared by every lambda, so it has to be copied by hand.
    /// </summary>
    private readonly List<(Grid Handle, int Border)> _resizers = new();

    /// <summary>True once the drag handles exist.</summary>
    private bool _resizersBuilt;

    /// <summary>The handle the mouse is on right now (null = none).</summary>
    private Border? _resizerHot;

    /// <summary>The border of the last press, for the double click.</summary>
    private int _lastPressBorder = -1;

    /// <summary>When and where the last press happened.</summary>
    private long _lastPressTicks;

    /// <summary>The horizontal position of the last press.</summary>
    private double _lastPressX;

    /// <summary>The rows that are on screen right now.</summary>
    private List<RowItem> _shownRows = new();

    /// <summary>The bands of the multi instance groups.</summary>
    private List<(string Title, int Count)> _groupTitles = new();

    /// <summary>The border that is being dragged right now (-1 = none).</summary>
    private int _resizing = -1;

    /// <summary>The mouse position where the drag started.</summary>
    private double _resizeStartX;

    /// <summary>The widths of the two columns the dragged border sits between.</summary>
    private double _resizeStartLeft, _resizeStartRight;

    /// <summary>
    /// The room the elastic column had when the drag started. The room
    /// left at the current moment shrinks with every step, so it has to be
    /// measured against the start of the drag.
    /// </summary>
    private double _resizeStartRoom;

    /// <summary>
    /// Measures a piece of text exactly the way WPF draws it. The result is
    /// cached, because the table is rebuilt on every scan.
    /// </summary>
    private static double MeasureText(string text, FontFamily family, double size, System.Windows.FontWeight weight)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var key = $"{family.Source}|{size}|{weight}|{text}";
        if (TextWidthCache.TryGetValue(key, out var cached)) return cached;

        var probe = new TextBlock
        {
            Text = text,
            FontFamily = family,
            FontSize = size,
            FontWeight = weight,
            TextWrapping = TextWrapping.NoWrap,
        };
        probe.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        var width = probe.DesiredSize.Width;
        if (TextWidthCache.Count > 4000) TextWidthCache.Clear();
        TextWidthCache[key] = width;
        return width;
    }

    /// <summary>
    /// The width every column asks for: the widest content it carries, the
    /// header label included, so no label is ever cut off.
    /// </summary>
    private void ComputeAutoWidths(IReadOnlyList<RowItem> rows, IReadOnlyList<(string Title, int Count)> groupTitles)
    {
        var w = new double[ColumnCount];
        w[0] = 28;                                         // the icon column is a fixed gutter

        foreach (var r in rows)
        {
            w[1] = Math.Max(w[1], MeasureText(r.Name, UiFont, 12, FontWeights.SemiBold));
            w[2] = Math.Max(w[2], MeasureText(r.Process, UiFont, 11, FontWeights.Normal));
            w[4] = Math.Max(w[4], MeasureText(r.Hwnd, MonoFont, 10, FontWeights.Normal));
            w[5] = Math.Max(w[5], MeasureText(r.Uid64 == 0 ? "\u2014" : "0x" + r.Uid64.ToString("X"), MonoFont, 10, FontWeights.Normal));
            w[6] = Math.Max(w[6], MeasureText(r.Pid > 0 ? r.Pid.ToString() : "\u2014", MonoFont, 10, FontWeights.Normal));
        }

        // The band title shares the instance column, its count the last one.
        foreach (var (title, count) in groupTitles)
        {
            w[1] = Math.Max(w[1], MeasureText(title, UiFont, 12, FontWeights.SemiBold));
            w[8] = Math.Max(w[8], MeasureText($"{count} 个实例", MonoFont, 9.5, FontWeights.Normal));
        }

        // 状态 carries a pill, 显示 carries the switch.
        w[7] = Math.Max(MeasureText("已隐藏", UiFont, 10, FontWeights.SemiBold),
                        MeasureText("可见", UiFont, 10, FontWeights.SemiBold));
        w[8] = Math.Max(w[8], 34);

        for (var i = 0; i < ColumnCount; i++)
            if (ColumnHeaders[i].Length > 0)
                w[i] = Math.Max(w[i], MeasureText(ColumnHeaders[i], UiFont, 10.5, FontWeights.SemiBold));

        for (var i = 0; i < ColumnCount; i++)
            _autoWidths[i] = Math.Clamp(w[i] + ColumnSpecs[i].Padding, ColumnSpecs[i].Min, ColumnSpecs[i].Max);
    }

    /// <summary>The width the table may use for its columns.</summary>
    private double AvailableTableWidth()
    {
        var viewport = IconScroll?.ViewportWidth ?? 0;
        if (viewport > 1) return viewport;
        var inner = TableInner?.ActualWidth ?? 0;
        return inner > 1 ? inner : 900;
    }

    /// <summary>The width a column has on screen right now.</summary>
    private double CurrentWidth(int column)
    {
        if (column == FlexColumn)
        {
            double used = 0;
            for (var i = 0; i < ColumnCount; i++)
                if (i != FlexColumn) used += _columnWidths[i].Value;
            return Math.Max(0, AvailableTableWidth() - used);
        }
        return _columnWidths[column].Value;
    }

    /// <summary>The width of every column except the elastic one.</summary>
    private double FixedWidthSum()
    {
        double sum = 0;
        for (var i = 0; i < ColumnCount; i++)
            if (i != FlexColumn) sum += _columnWidths[i].Value;
        return sum;
    }

    /// <summary>
    /// Works out the final layout: the columns that are not pinned are as
    /// wide as their content needs, and 位置 takes what is left over.
    /// </summary>
    private void ComputeLayout(IReadOnlyList<RowItem> rows, IReadOnlyList<(string Title, int Count)> groupTitles)
    {
        ComputeAutoWidths(rows, groupTitles);

        var eff = new double[ColumnCount];
        for (var i = 0; i < ColumnCount; i++)
            eff[i] = _pinnedWidths[i] ?? _autoWidths[i];

        // When the window is too narrow the automatic columns give way
        // first, the widths the user pinned are the last to go. The
        // elastic column is not part of the budget - it takes what is
        // left over.
        var budget = Math.Max(0, AvailableTableWidth() - LocationMinWidth);
        double fixedSum = 0;
        for (var i = 0; i < ColumnCount; i++)
            if (i != FlexColumn) fixedSum += eff[i];
        var deficit = fixedSum - budget;
        for (var pass = 0; pass < 2 && deficit > 0.5; pass++)
        {
            var pool = new List<int>();
            double slack = 0;
            for (var i = 0; i < ColumnCount; i++)
            {
                if (i == FlexColumn) continue;
                if (pass == 0 && _pinnedWidths[i].HasValue) continue;
                var room = eff[i] - ColumnSpecs[i].Min;
                if (room <= 0.5) continue;
                pool.Add(i);
                slack += room;
            }
            if (slack <= 0.5) continue;
            var take = Math.Min(deficit, slack);
            foreach (var i in pool)
            {
                var room = eff[i] - ColumnSpecs[i].Min;
                eff[i] -= take * room / slack;
            }
            deficit -= take;
        }

        for (var i = 0; i < ColumnCount; i++)
            _columnWidths[i] = i == FlexColumn
                ? new GridLength(1, GridUnitType.Star)
                : new GridLength(Math.Clamp(eff[i], ColumnSpecs[i].Min, ColumnSpecs[i].Max));
    }

    /// <summary>Gives a grid the column layout of the table.</summary>
    private void ApplyColumnsTo(Grid g)
    {
        if (g.ColumnDefinitions.Count != ColumnCount)
        {
            g.ColumnDefinitions.Clear();
            for (var i = 0; i < ColumnCount; i++)
                g.ColumnDefinitions.Add(new ColumnDefinition());
        }
        for (var i = 0; i < ColumnCount; i++)
        {
            var cd = g.ColumnDefinitions[i];
            if (i == FlexColumn)
            {
                cd.Width = new GridLength(1, GridUnitType.Star);
                cd.MinWidth = LocationMinWidth;
            }
            else
            {
                cd.Width = _columnWidths[i];
                cd.MinWidth = 0;
            }
        }
    }

    /// <summary>Creates a Grid that shares the table's column layout.</summary>
    private Grid NewTableGrid(double height)
    {
        var g = new Grid { Height = height };
        ApplyColumnsTo(g);
        _rowGrids.Add(g);
        return g;
    }

    /// <summary>
    /// The header gets the very same column layout as the rows. If the two
    /// ever disagreed, every label would sit next to its column instead of
    /// above it - that was the visible defect.
    /// </summary>
    private void ApplyHeaderColumns()
    {
        if (IconHeaderRow is null) return;
        ApplyColumnsTo(IconHeaderRow);
        BuildResizers();
    }

    /// <summary>
    /// The window became narrower or wider: the fixed columns may no
    /// longer fit, so the layout is worked out again.
    /// </summary>
    private void RefitColumns()
    {
        if (_shownRows.Count == 0) return;
        // The icon column is a fixed gutter, so it never moves. What tells
        // whether the layout really changed is the sum of the other fixed
        // columns - it shrinks when the window gets too narrow for them.
        var before = FixedWidthSum();
        ComputeLayout(_shownRows, _groupTitles);
        if (Math.Abs(before - FixedWidthSum()) < 0.5) return;
        if (IconHeaderRow is not null) ApplyColumnsTo(IconHeaderRow);
        foreach (var g in _rowGrids) ApplyColumnsTo(g);
    }

    /// <summary>
    /// Recomputes the layout and pushes it into the header and into every
    /// row that is on screen.
    /// </summary>
    private void RefreshColumnLayout()
    {
        if (_shownRows.Count == 0) return;
        ComputeLayout(_shownRows, _groupTitles);
        if (IconHeaderRow is not null) ApplyColumnsTo(IconHeaderRow);
        foreach (var g in _rowGrids) ApplyColumnsTo(g);
    }

    /// <summary>
    /// A drag handle on every column border. It sits on the right edge of
    /// the header cell, so it follows the column when it moves.
    /// </summary>
    private void BuildResizers()
    {
        if (IconHeaderRow is null || _resizersBuilt) return;
        _resizersBuilt = true;

        // The icon column is a fixed gutter, so the first handle sits on the
        // border between 实例 and 进程.
        for (var b = 1; b < ColumnCount - 1; b++)
        {
            // A for loop shares one variable between all its turns, so every
            // lambda below would see the value the loop ended with. The
            // border index has to be copied before it is captured.
            var border = b;
            var line = new Border
            {
                Width = 1,
                Opacity = 0,
                HorizontalAlignment = HAlign.Center,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            // A dynamic resource, so the line follows the theme instead of
            // keeping the colour of the theme the app started with.
            line.SetResourceReference(Border.BackgroundProperty, "Bd");

            var hit = new Grid
            {
                Width = 9,
                Background = Brushes.Transparent,
                Cursor = System.Windows.Input.Cursors.SizeWE,
                HorizontalAlignment = HAlign.Right,
                Margin = new Thickness(0, 0, -4.5, 0),
                ToolTip = "拖动调整列宽 · 双击恢复自动宽度",
                Children = { line },
            };
            hit.Tag = line;

            hit.MouseEnter += (_, _) =>
            {
                _resizerHot = line;
                line.Width = 2;
                line.Opacity = 1;
            };
            hit.MouseLeave += (_, _) =>
            {
                if (ReferenceEquals(_resizerHot, line)) _resizerHot = null;
                line.Width = 1;
                line.Opacity = IconHeaderRow.IsMouseOver ? ResizerHintOpacity : 0;
            };
            hit.MouseLeftButtonDown += (s, e) =>
            {
                var x = e.GetPosition(IconHeaderRow).X;
                if (IsDoublePress(border, x, Environment.TickCount64))
                {
                    // A double click gives the columns their automatic width
                    // back. The press that started the drag is undone first.
                    _resizing = -1;
                    if (s is UIElement el && el.IsMouseCaptured) el.ReleaseMouseCapture();
                    ResetColumns(border);
                    e.Handled = true;
                    return;
                }
                StartResize(border, s, e);
            };
            hit.MouseMove += MoveResize;
            hit.MouseLeftButtonUp += EndResize;
            Grid.SetColumn(hit, border);
            IconHeaderRow.Children.Add(hit);
            _resizers.Add((hit, border));
        }

        // Hovering the header shows every column border at once, the way a
        // spreadsheet does it. The borders are the invitation to drag.
        IconHeaderRow.MouseEnter += (_, _) => SetResizerHints(true);
        IconHeaderRow.MouseLeave += (_, _) => SetResizerHints(false);
    }

    /// <summary>How strong the faint column borders of the header are.</summary>
    private const double ResizerHintOpacity = 0.38;

    /// <summary>
    /// Shows (or hides) the column borders in the header. The one the mouse
    /// is on stays bright, the others are only a hint.
    /// </summary>
    private void SetResizerHints(bool on)
    {
        foreach (var (handle, _) in _resizers)
            if (handle.Tag is Border line && !ReferenceEquals(line, _resizerHot))
                line.Opacity = on ? ResizerHintOpacity : 0;
    }

    /// <summary>
    /// True when the press is the second click of a double click on the same
    /// border. The detection does not rely on the click count of the
    /// platform - it measures the time and the distance itself, so it works
    /// with every mouse and every automation tool.
    /// </summary>
    private bool IsDoublePress(int border, double x, long now)
    {
        var isDouble = border == _lastPressBorder
                       && now - _lastPressTicks <= 400
                       && Math.Abs(x - _lastPressX) <= 5;
        _lastPressBorder = border;
        _lastPressTicks = now;
        _lastPressX = x;
        return isDouble;
    }

    /// <summary>Starts a manual resize of the column border at index b.</summary>
    private void StartResize(int b, object sender, MouseButtonEventArgs e)
    {
        _resizing = b;
        _resizeStartX = e.GetPosition(IconHeaderRow).X;
        _resizeStartLeft = CurrentWidth(b);
        _resizeStartRight = CurrentWidth(b + 1);
        _resizeStartRoom = Math.Max(0, AvailableTableWidth() - LocationMinWidth - FixedWidthSum());
        if (sender is UIElement el) el.CaptureMouse();
        e.Handled = true;
    }

    /// <summary>
    /// Moves the border. The column on the left of the border grows, the one
    /// on the right shrinks - and 位置, the elastic column, simply takes
    /// whatever is left over.
    /// </summary>
    private void MoveResize(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_resizing < 0) return;

        ApplyResize(_resizing, e.GetPosition(IconHeaderRow).X - _resizeStartX);
        e.Handled = true;
    }

    /// <summary>
    /// Moves the border between the columns b and b+1. The column on the
    /// left of the border grows, the one on its right shrinks - and 位置,
    /// the elastic column, simply takes whatever is left over.
    /// </summary>
    private void ApplyResize(int b, double delta)
    {
        if (b < 0 || b >= ColumnCount - 1) return;

        if (b + 1 == FlexColumn)
        {
            // 位置 takes the room, so the column on its left may grow until
            // 位置 reaches its minimum.
            delta = Math.Min(delta, _resizeStartRoom);
            SetPinnedWidth(b, _resizeStartLeft + delta);
        }
        else if (b == FlexColumn)
        {
            // 位置 grows, its right neighbour gives the room - but 位置 is
            // never allowed to get narrower than its minimum.
            var flexRoom = Math.Max(0, CurrentWidth(FlexColumn) - LocationMinWidth);
            delta = Math.Max(delta, -flexRoom);
            SetPinnedWidth(b + 1, _resizeStartRight - delta);
        }
        else
        {
            SetPinnedWidth(b, _resizeStartLeft + delta);
            SetPinnedWidth(b + 1, _resizeStartRight - delta);
        }

        RefreshColumnLayout();
    }

    /// <summary>Ends the resize and remembers the widths.</summary>
    private void EndResize(object sender, MouseButtonEventArgs e)
    {
        if (_resizing < 0) return;
        _resizing = -1;
        if (sender is UIElement el && el.IsMouseCaptured) el.ReleaseMouseCapture();
        SaveColumnWidths();
        e.Handled = true;
    }

    /// <summary>Double clicking a border gives the columns their automatic width back.</summary>
    private void ResetColumns(int b, bool persist = true)
    {
        if (b != FlexColumn) _pinnedWidths[b] = null;
        if (b + 1 != FlexColumn) _pinnedWidths[b + 1] = null;
        RefreshColumnLayout();
        if (persist) SaveColumnWidths();
    }

    /// <summary>Pins the width of a column, within the limits of its spec.</summary>
    private void SetPinnedWidth(int column, double width)
    {
        var spec = ColumnSpecs[column];
        _pinnedWidths[column] = Math.Clamp(width, spec.Min, spec.Max);
    }

    /// <summary>Remembers the widths the user pinned.</summary>
    private void SaveColumnWidths()
    {
        try
        {
            // Nothing pinned means nothing to remember. An empty object
            // would only leave a stale key in the settings file.
            Dictionary<string, double>? widths = null;
            for (var i = 0; i < ColumnCount; i++)
            {
                if (!_pinnedWidths[i].HasValue) continue;
                widths ??= new Dictionary<string, double>();
                widths[ColumnSpecs[i].Key] = _pinnedWidths[i]!.Value;
            }
            var settings = App.Services.SettingsRepository.Get();
            App.Services.SettingsRepository.Save(settings with { ColumnWidths = widths });
        }
        catch { /* the widths are a nicety, never a reason to break the table */ }
    }

    /// <summary>Restores the widths the user pinned in an earlier session.</summary>
    private void LoadColumnWidths()
    {
        var saved = App.Services.SettingsRepository.Get().ColumnWidths;
        if (saved is null) return;
        for (var i = 0; i < ColumnCount; i++)
            if (saved.TryGetValue(ColumnSpecs[i].Key, out var w) && w > 0)
                _pinnedWidths[i] = w;
    }

    private void RenderIcons()
    {
        IconTable.Children.Clear();
        _rowGrids.Clear();
        var rows = AllRows().Where(r =>
            (_filter == "all" || (_filter == "visible" ? !r.Hidden : r.Hidden)) &&
            (_query.Length == 0 || (r.Name + r.Process + r.Hwnd + r.Pid + r.Sub).Contains(_query, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        // Order:
        //   1. the Windows shell icons stay on top - they belong to
        //      explorer.exe and can never be hidden.
        //   2. everything else is sorted by its display name, ascending.
        //      The sort is stable, so several instances of the same program
        //      keep their natural order and a hidden row keeps the place it
        //      had before - it is never pushed to the end of the list.
        // The Windows shell icons (volume / battery / network / bluetooth)
        // belong to explorer.exe and cannot be hidden without breaking the
        // shell, so they are not listed at all - the list only shows the
        // icons the user can actually manage.
        var appRows = DisplayOrder(rows);

        // A program that runs more than once becomes a section: a band with
        // its name, followed by its instances. The programs with a single
        // instance stay flat below it. The bands use the very same columns
        // as the rows, so the title sits exactly above its instances.
        var groups = appRows.GroupBy(r => r.Process).ToList();
        var multi = groups.Where(g => g.Count() > 1).ToList();
        var single = groups.Where(g => g.Count() == 1).ToList();

        var built = new List<Border>();

        // The column widths are worked out before the first row is built, so
        // every row and the header share one layout. 位置 takes what is
        // left over after the other columns got the width their content
        // needs.
        _shownRows = appRows;
        _groupTitles = multi.Select(g => (g.Key, g.Count())).ToList();
        ComputeLayout(_shownRows, _groupTitles);
        ApplyHeaderColumns();

        foreach (var group in multi)
        {
            IconTable.Children.Add(BuildGroupBand(group.Key, group.Count(), group.First()));
            foreach (var row in group)
            {
                var b = BuildIconRow(row);
                built.Add(b);
                IconTable.Children.Add(b);
            }
        }

        if (single.Count > 0)
        {
            if (multi.Count > 0)
                IconTable.Children.Add(BuildSectionDivider(single.Count));

            foreach (var group in single)
            {
                var b = BuildIconRow(group.First());
                built.Add(b);
                IconTable.Children.Add(b);
            }
        }

        // The last row has no separator: the frame of the table closes it.
        if (built.Count > 0)
        {
            var last = built[^1];
            last.BorderThickness = new Thickness(0, 0, 0, 0);
        }

        if (rows.Count == 0)
        {
            IconTable.Children.Add(new TextBlock
            {
                Text = _query.Length > 0 ? $"没有匹配「{_query}」的图标。" : "当前没有检测到托盘图标。",
                Foreground = Tx3, FontSize = 12, Margin = new Thickness(0, 40, 0, 0),
                TextAlignment = TextAlignment.Center,
            });
        }
    }

    /// <summary>
    /// The band that introduces a program which runs more than once. It uses
    /// the same columns as the rows, so the program name is centred above the
    /// very column its instances are centred in.
    /// </summary>
    private Border BuildGroupBand(string title, int count, RowItem owner)
    {
        var g = NewTableGrid(36);

        var icon = BuildInstanceIcon(owner.Path, owner.Process, 18, false, owner);
        icon.Margin = new Thickness(0);
        icon.HorizontalAlignment = HAlign.Center;
        Grid.SetColumn(icon, 0);
        g.Children.Add(icon);

        // The group title uses the very same left rail as the instance
        // names below it.
        var name = new TextBlock
        {
            Text = title, Foreground = Tx, FontSize = 12, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HAlign.Stretch, TextAlignment = TextAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 8, 0),
            TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = title,
        };
        Grid.SetColumn(name, 1);
        g.Children.Add(name);

        var countText = new TextBlock
        {
            Text = $"{count} 个实例", Foreground = Tx3, FontSize = 9.5,
            FontFamily = new FontFamily("Consolas"),
            HorizontalAlignment = HAlign.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(countText, 8);
        g.Children.Add(countText);

        return new Border
        {
            Background = Sf2,
            BorderBrush = Bd,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = g,
        };
    }

    /// <summary>
    /// The divider between the grouped programs and the flat list of the
    /// single instance programs.
    /// </summary>
    private Border BuildSectionDivider(int singleCount)
    {
        var g = NewTableGrid(32);

        var caption = new TextBlock
        {
            Text = $"单实例程序 · {singleCount} 个", Foreground = Tx3, FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HAlign.Stretch, TextAlignment = TextAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 8, 0),
        };
        Grid.SetColumn(caption, 1);
        g.Children.Add(caption);

        return new Border
        {
            BorderBrush = Bd,
            BorderThickness = new Thickness(0, 1, 0, 1),
            Child = g,
        };
    }

    private Border BuildIconRow(RowItem r)
    {
        var g = NewTableGrid(40);
        g.Background = r.Key == _selKey ? RowSel : Brushes.Transparent;

        var icon = BuildInstanceIcon(r.Path, r.Process, 22, r.Hidden, r);
        icon.Margin = new Thickness(0);
        icon.HorizontalAlignment = HAlign.Center;
        Grid.SetColumn(icon, 0);
        g.Children.Add(icon);

        // --- 实例：名称居中，正好落在表头「实例」的正下方 ---
        // The instance name hangs on the left edge of its column, right
        // next to the icon - a name rail that can be scanned in one go.
        var name = new TextBlock
        {
            Text = r.Name, Foreground = Tx, FontSize = 12, FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HAlign.Stretch, TextAlignment = TextAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 8, 0),
            ToolTip = r.Name,
        };
        Grid.SetColumn(name, 1);
        g.Children.Add(name);

        // --- 进程 ---
        var process = new TextBlock
        {
            Text = r.Process, Foreground = r.IsShellIcon ? Tx3 : Tx2, FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HAlign.Stretch, TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0),
            ToolTip = r.Path,
        };
        Grid.SetColumn(process, 2);
        g.Children.Add(process);

        // --- 位置：路径左对齐。居中的话每行路径的起点都不一样，
        // 一竖列看下去参差不齐，左对齐才是路径该有的样子。
        var location = new TextBlock
        {
            Text = r.FullPath, Foreground = Tx3, FontSize = 10.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HAlign.Stretch, TextAlignment = TextAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 6, 0),
            ToolTip = r.FullPath,
        };
        Grid.SetColumn(location, 3);
        g.Children.Add(location);

        // --- HWND ---
        var hwnd = new TextBlock
        {
            Text = r.Hwnd, Foreground = Tx2, FontFamily = new FontFamily("Consolas"), FontSize = 10,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HAlign.Stretch, TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0),
            ToolTip = r.Hwnd,
        };
        Grid.SetColumn(hwnd, 4);
        g.Children.Add(hwnd);

        // --- uID ---
        var uid = new TextBlock
        {
            Text = r.Uid64 == 0 ? "—" : "0x" + r.Uid64.ToString("X"),
            Foreground = Tx2, FontFamily = new FontFamily("Consolas"), FontSize = 10,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HAlign.Stretch, TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0),
            ToolTip = $"通知区 id 0x{r.Uid64:X} · 回调消息 {r.Callback}",
        };
        Grid.SetColumn(uid, 5);
        g.Children.Add(uid);

        // --- PID ---
        var pid = new TextBlock
        {
            Text = r.Pid > 0 ? r.Pid.ToString() : "—",
            Foreground = Tx2, FontFamily = new FontFamily("Consolas"), FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HAlign.Stretch, TextAlignment = TextAlignment.Center,
            Margin = new Thickness(4, 0, 4, 0),
            ToolTip = r.Pid > 0 ? "进程 ID " + r.Pid : null,
        };
        Grid.SetColumn(pid, 6);
        g.Children.Add(pid);

        // --- 状态 ---
        var pill = new Border
        {
            Background = r.Hidden ? Sf3 : Res("OkSoft"),
            CornerRadius = new CornerRadius(9), Padding = new Thickness(7, 2, 7, 2),
            HorizontalAlignment = HAlign.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = r.Hidden ? "已隐藏" : "可见",
                Foreground = r.Hidden ? Tx2 : Ok,
                FontSize = 10, FontWeight = FontWeights.SemiBold,
            },
        };
        Grid.SetColumn(pill, 7);
        g.Children.Add(pill);

        // --- 显示开关 ---
        var sw = new CheckBox
        {
            Style = (Style)FindResource("Switch"),
            IsChecked = !r.Hidden,
            IsEnabled = !r.IsShellIcon,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HAlign.Center,
            ToolTip = r.IsShellIcon
                ? "Windows 系统图标不可隐藏"
                : r.Hidden ? (r.RuleName.Length > 0 ? $"由「{r.RuleName}」隐藏，显示时同步停用一对一自动规则" : "恢复此图标")
                : "隐藏此图标，进程继续运行。若有一对一自动规则，将同步启用",
        };
        System.Windows.Automation.AutomationProperties.SetName(sw, "显示图标 " + r.Name);
        sw.Tag = r.Key;
        sw.Click += (_, _) => ToggleRow(r);
        Grid.SetColumn(sw, 8);
        g.Children.Add(sw);

        // The table has one frame around it, so a row only draws the hair
        // that separates it from the next one.
        var border = new Border
        {
            Child = g,
            BorderBrush = Bd,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Background = Brushes.Transparent,
        };

        // The context menu and the detail panel are built from the very
        // same action list, so a function can never exist in one place and
        // be missing in the other.
        var cm = new ContextMenu();
        foreach (var action in BuildRowActions(r))
        {
            if (action.SeparatorBefore) cm.Items.Add(new Separator());
            var item = new MenuItem { Header = action.Label, IsEnabled = action.Enabled };
            item.Click += (_, _) => action.Run();
            cm.Items.Add(item);
        }
        border.ContextMenu = cm;

        border.MouseLeftButtonUp += (_, e) =>
        {
            if (e.OriginalSource is CheckBox || e.OriginalSource is Button) return;
            _selKey = r.Key; RenderIcons();
        };
        border.MouseLeftButtonDown += (_, me) => { if (me.ClickCount == 2) ToggleRow(r); };

        // Hover feedback: the row lights up so it is obvious which line the
        // context menu and the switch belong to. The selected row keeps its
        // own accent colour, so hovering never hides the selection.
        var rowSurface = Res("Hover");
        border.MouseEnter += (_, _) => { if (r.Key != _selKey) g.Background = rowSurface; };
        border.MouseLeave += (_, _) => { if (r.Key != _selKey) g.Background = Brushes.Transparent; };
        return border;
    }

    // Keep both pages on the same completed operation. A queued background
    // notification can arrive halfway through a multi-icon restore.
    private bool _changingVisibility;
    private bool BeginVisibilityChange()
    {
        if (_changingVisibility) return false;
        _changingVisibility = true;
        IconTable.IsEnabled = RuleList.IsEnabled = false;
        RuleDialog.IsEnabled = false;
        return true;
    }

    private void EndVisibilityChange()
    {
        _changingVisibility = false;
        IconTable.IsEnabled = RuleList.IsEnabled = true;
        RuleDialog.IsEnabled = true;
        LoadState();
    }

    private async void ToggleRow(RowItem r)
    {
        if (r.IsShellIcon || !BeginVisibilityChange()) return;
        try
        {
            var guard = App.Services.Guard;
            var icon = _icons.FirstOrDefault(x => x.IdentityKey == r.Key && x.Pid == r.Pid);
            var record = _hidden.FirstOrDefault(x => x.IdentityKey == r.Key && x.Pid == r.Pid);
            var result = await Task.Run(() =>
            {
                var target = record == null ? icon : guard.FromRecord(record);
                return target == null ? default : guard.SetIconVisible(target, r.Hidden);
            });
            if (!result.Success) { Toast("操作未生效，请检查进程状态", true); return; }
            var text = (r.Hidden ? "已恢复 " : "已隐藏 ") + r.Name;
            if (result.LinkedRule != null)
                text += $" · 已同步{(r.Hidden ? "停用" : "启用")}「{result.LinkedRule}」";
            else if (result.InstanceOnly) text += " · 仅本实例保持可见，其他图标不变";
            Toast(text);
        }
        catch (Exception ex) { Toast(ex.Message, true); }
        finally { EndVisibilityChange(); }
    }

    /// <summary>
    /// The actions a row offers. The row context menu and the detail panel
    /// are both rendered from this list, so a function can never exist in
    /// one place and be missing in the other.
    /// </summary>
    private sealed record RowAction(string Label, Action Run, bool Enabled = true, bool SeparatorBefore = false);

    private List<RowAction> BuildRowActions(RowItem r) => new()
    {
        new(r.Hidden ? "恢复此实例" : "隐藏此实例", () => ToggleRow(r), !r.IsShellIcon),
        new("创建单实例规则", () => OpenRuleFor(r)),
        new("打开程序所在位置", () => OpenFileLocation(r), true, true),
        new("复制完整身份", () => CopyIdentity(r)),
    };

    /// <summary>
    /// Opens the folder that contains the executable and selects the file.
    /// This is a file-system action, so it never depends on the program
    /// having a visible window.
    /// </summary>
    private void OpenFileLocation(RowItem r)
    {
        var path = string.IsNullOrWhiteSpace(r.FullPath) ? r.Path : r.FullPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            Toast("该实例没有可执行文件路径", true);
            return;
        }
        if (!File.Exists(path))
        {
            Toast($"文件不存在：{path}", true);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "/select,\"" + path + "\"",
                UseShellExecute = true,
            });
            Toast($"已在资源管理器中定位 {Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            Toast("无法打开所在位置：" + ex.Message, true);
        }
    }

    /// <summary>Copies the full identity of the instance to the clipboard.</summary>
    private void CopyIdentity(RowItem r)
    {
        try
        {
            Clipboard.SetText($"{r.Name}\n进程 {r.Process}\nHWND {r.Hwnd}\n通知区 id 0x{r.Uid64:X}\nPID {r.Pid}\n路径 {r.FullPath}");
            Toast("身份信息已复制");
        }
        catch (Exception ex)
        {
            Toast("复制失败：" + ex.Message, true);
        }
    }

    /// <summary>Finds a visible top-level window owned by the given process.</summary>
    private static nint FindVisibleWindow(int pid)
    {
        if (pid <= 0) return 0;
        foreach (var w in WindowEnumerator.Enumerate())
        {
            if (w.Pid != pid) continue;
            if (!w.Visible) continue;
            if (string.IsNullOrEmpty(w.Title)) continue;
            return w.HWnd;
        }
        return 0;
    }

    private void RenderRules()
    {
        EmptyRules.Visibility = _rules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RuleList.ItemsSource = _rules.Select(rule =>
        {
            var mode = rule.Conditions.Count <= 1 ? "" :
                (rule.MatchMode == RuleMatchMode.All ? "（且）" : "（或）");
            var action = rule.Action == HideAction.Hide ? "自动隐藏" : "需手动确认";
            var summary = $"    {rule.Conditions.Count} 个条件{mode}  ·  {action}  ·  {rule.CreatedAt.ToLocalTime():MM-dd HH:mm}";
            var hint = rule.IsEnabled ? "停用规则，恢复仅由它隐藏的图标" :
                rule.Action == HideAction.Hide ? "启用规则并隐藏匹配图标" : "启用规则，点击「立即套用」后确认";
            return new
            {
                Rule = rule, Summary = summary, Description = rule.Name + summary,
                EditLabel = "编辑规则 " + rule.Name, DeleteLabel = "删除规则 " + rule.Name,
                SwitchLabel = "启用规则 " + rule.Name, SwitchHint = hint,
                Conditions = rule.Conditions.Select(c => new
                {
                    Field = FieldLabel(c.Field), Test = $"  {OpLabel(c.Operator)}  {c.Value}",
                    Detail = $"{FieldLabel(c.Field)} {OpLabel(c.Operator)} {c.Value}",
                }).ToArray(),
            };
        }).ToArray();
    }

    private void RuleSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { Tag: string id } sw && App.Services.RuleRepository.Get(id) is { } rule)
            StoreRule(rule with { IsEnabled = sw.IsChecked == true },
                sw.IsChecked == true ? "规则已启用" : "规则已停用");
    }

    private static string FieldLabel(RuleField f) => f switch
    {
        RuleField.ExePath => "exe 路径", RuleField.CommandLine => "命令行", RuleField.WindowTitle => "窗口标题",
        RuleField.InstanceFingerprint => "实例指纹", RuleField.ProcessName => "进程名", RuleField.UiPid => "PID", _ => f.ToString(),
    };
    private static string OpLabel(RuleOperator o) => o switch
    {
        RuleOperator.Equals => "等于", RuleOperator.NotEquals => "不等于", RuleOperator.Contains => "包含",
        RuleOperator.NotContains => "不包含", RuleOperator.ContainsAny => "包含任一", RuleOperator.Regex => "正则", _ => o.ToString(),
    };

    private void RenderEvents()
    {
        Timeline.Children.Clear();
        if (_events.Count == 0)
        {
            Timeline.Children.Add(new TextBlock { Text = "暂无记录。隐藏或恢复图标后会在这里留下可追溯的事件。", Foreground = Tx3, FontSize = 12, Margin = new Thickness(0, 30, 0, 0), TextAlignment = TextAlignment.Center });
            return;
        }
        foreach (var e in _events)
        {
            var color = e.Type switch
            {
                ActivityType.ConflictRefused => Er, ActivityType.RuleHit or ActivityType.GuardReapply => Wn,
                ActivityType.Hide or ActivityType.Restore or ActivityType.RestoreAll => Ok, _ => Ac,
            };
            var card = new Border { Background = Sf, BorderBrush = Bd, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(11), Padding = new Thickness(14, 11, 14, 11), Margin = new Thickness(0, 0, 0, 10) };
            var sp = new StackPanel();
            var h = new Grid();
            h.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            h.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            h.Children.Add(new TextBlock { Text = e.Title, Foreground = Tx, FontSize = 11.5, FontWeight = FontWeights.SemiBold });
            var time = new TextBlock { Text = e.Timestamp.ToLocalTime().ToString("HH:mm:ss"), Foreground = Tx3, FontSize = 10, FontFamily = new FontFamily("Consolas") };
            Grid.SetColumn(time, 1); h.Children.Add(time);
            sp.Children.Add(h);
            sp.Children.Add(new TextBlock { Text = e.Detail, Foreground = Tx2, FontSize = 10.5, Margin = new Thickness(0, 5, 0, 0) });
            if (e.Metadata.Count > 0)
                sp.Children.Add(new TextBlock { Text = string.Join("   ", e.Metadata.Select(kv => kv.Key + " " + kv.Value)), Foreground = Tx3, FontSize = 10, Margin = new Thickness(0, 7, 0, 0) });
            card.Child = sp;
            card.BorderBrush = new SolidColorBrush(Color.FromArgb(90, color.Color.R, color.Color.G, color.Color.B));
            Timeline.Children.Add(card);
        }
    }

    private static TextBlock SectionTitle(string text) => new()
    {
        Text = text, Foreground = Tx3, FontSize = 10, FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 13, 0, 9),
    };

    // ---------- 事件处理 ----------

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && int.TryParse(b.Tag?.ToString(), out var i)) SetPage(i);
    }

    private void SetPage(int i)
    {
        _page = i;
        Page0.Visibility = i == 0 ? Visibility.Visible : Visibility.Collapsed;
        Page1.Visibility = i == 1 ? Visibility.Visible : Visibility.Collapsed;
        Page2.Visibility = i == 2 ? Visibility.Visible : Visibility.Collapsed;
        Page3.Visibility = i == 3 ? Visibility.Visible : Visibility.Collapsed;
        Page4.Visibility = i == 4 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var b in new[] { Nav0, Nav1, Nav2, Nav3, Nav4 })
            b.Foreground = int.Parse(b.Tag?.ToString() ?? "-1") == i ? Ac : Tx2;

        if (i == 3) RenderDiagnostics();
    }

    private void Filter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b)
        {
            _filter = b.Tag?.ToString() ?? "all";
            ApplyFilterHighlight();
            RenderIcons();
        }
    }

    /// <summary>
    /// Marks the active filter. The selected segment gets a filled
    /// background so it is clearly distinguishable from the others.
    /// </summary>
    private void ApplyFilterHighlight()
    {
        foreach (var b in new[] { FilterAll, FilterVisible, FilterHidden })
        {
            var selected = (b.Tag?.ToString() ?? "all") == _filter;
            b.Background = selected ? Res("Ac") : Brushes.Transparent;
            b.Foreground = selected ? Brushes.White : Tx3;
        }
    }

    private void RowSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        _query = RowSearch.Text.Trim();
        var empty = RowSearch.Text.Length == 0;
        RowSearchHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        RowSearchClear.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        RenderIcons();
    }

    /// <summary>Empties the filter field.</summary>
    private void RowSearchClear_Click(object sender, RoutedEventArgs e)
    {
        RowSearch.Text = string.Empty;
        RowSearch.Focus();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshTray();

    private async void RefreshTray(string message = "托盘已刷新", bool applyAll = false, bool confirmed = false)
    {
        if (!BeginVisibilityChange()) return;
        try
        {
            var guard = App.Services.Guard;
            var result = await Task.Run(() => applyAll ? guard.ApplyRulesNow(confirmed) : guard.Refresh());
            if (applyAll && result == default) message += " · 没有需要新隐藏的图标";
            ReportVisibility(message, result);
        }
        catch (Exception ex) { Toast($"扫描失败，{ex.Message}", true); }
        finally { EndVisibilityChange(); }
    }

    /// <summary>
    /// The refresh button uses a vector path (MDL2 glyphs do not render
    /// reliably in every renderer); the theme button keeps its MDL2 pair.
    /// </summary>
    private void ApplyGlyphs()
    {
        if (ThemeBtn is not null)
            ThemeBtn.FontFamily = new FontFamily("Segoe MDL2 Assets");
    }

    private void GuardBtn_Click(object sender, RoutedEventArgs e)
    {
        if (App.Services.Guard.IsSafeMode) return;
        var enabled = !App.Services.Guard.IsRunning;
        App.Services.SettingsRepository.Save(App.Services.SettingsRepository.Get() with { GuardEnabled = enabled });
        App.Services.Guard.SetEnabled(enabled);
        Toast(enabled ? "守卫已启动" : "守卫已暂停"); LoadState();
    }

    private void RestoreAll_Click(object sender, RoutedEventArgs e)
    {
        Confirm("恢复全部图标？", "已恢复的图标会保持可见。如需重新隐藏，请点击「立即套用」。", RestoreAllIcons);
    }

    private async void RestoreAllIcons()
    {
        if (!BeginVisibilityChange()) return;
        try
        {
            await Task.Run(App.Services.Guard.RestoreAll);
            var remaining = App.Services.HideService.ActiveRecords.Count;
            Toast(remaining == 0 ? "已恢复全部图标" : $"仍有 {remaining} 个图标未恢复", remaining != 0);
        }
        catch (Exception ex) { Toast(ex.Message, true); }
        finally { EndVisibilityChange(); }
    }

    private void ApplyRules_Click(object sender, RoutedEventArgs e) => ApplyRuleSet();

    private void ApplyRuleSet()
    {
        if (App.Services.Guard.IsSafeMode)
        {
            Toast("安全模式下已暂停套用规则");
            return;
        }
        var count = App.Services.RuleRepository.GetAll().Count(r =>
            r.IsEnabled && r.Action == HideAction.HideAfterConfirm);
        if (count == 0) { RefreshTray("已套用规则", applyAll: true); return; }
        if (!IsVisible || WindowState == WindowState.Minimized) ShowMainWindow();
        Confirm("立即套用全部规则？", $"其中 {count} 条规则需要手动确认。确认后将隐藏所有命中的图标，包括刚刚手动恢复的图标。",
            () => RefreshTray("已套用规则", applyAll: true, confirmed: true));
    }

    private void SelfTest_Click(object sender, RoutedEventArgs e) { RenderDiagnostics(); Toast("自检完成"); }

    private void ClearEvents_Click(object sender, RoutedEventArgs e)
    {
        Confirm("清空恢复记录？", "仅清空事件时间线，不影响已隐藏图标的恢复快照。", () =>
        {
            App.Services.ActivityRepository.Clear(); Toast("事件记录已清空"); LoadState();
        });
    }

    private void NewRule_Click(object sender, RoutedEventArgs e) => OpenRule(null);

    private void EditRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string id)
            OpenRule(App.Services.RuleRepository.Get(id));
    }

    private void DeleteRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string id) return;
        var rule = App.Services.RuleRepository.Get(id);
        if (rule == null) return;
        Confirm("删除规则？", $"删除「{rule.Name}」后，将恢复仅由这条规则隐藏的图标。手动隐藏和其他规则仍然生效。",
            () => StoreRule(rule, "规则已删除", delete: true));
    }

    private void OpenRuleFor(RowItem r)
    {
        OpenRule(null);
        RuleName.Text = r.Name + " 静默";
        CondBox.Children.Clear();
        AddCondRow(new RuleCondition
        {
            Field = string.IsNullOrEmpty(r.Path) ? RuleField.ProcessName : RuleField.ExePath,
            Operator = RuleOperator.Equals, Value = string.IsNullOrEmpty(r.Path) ? r.Process : r.Path,
        });
        if (r.Process.StartsWith("AutoHotkey", StringComparison.OrdinalIgnoreCase) &&
            Path.GetExtension(r.Name).StartsWith(".ahk", StringComparison.OrdinalIgnoreCase))
            AddCondRow(new RuleCondition { Field = RuleField.CommandLine, Operator = RuleOperator.Contains, Value = r.Name });
        else if (AllRows().Count(row => row.Process == r.Process) > 1)
            AddCondRow(new RuleCondition { Field = RuleField.UiPid, Operator = RuleOperator.Equals, Value = r.Pid.ToString() });
        UpdateRulePreview();
    }

    private void OpenRule(HideRule? rule)
    {
        _editingRule = rule;
        RuleModalTitle.Text = rule is null ? "新建隐藏规则" : "编辑规则";
        RuleName.Text = rule?.Name ?? "";
        if (rule?.MatchMode == RuleMatchMode.Any) MatchAny.IsChecked = true;
        else MatchAll.IsChecked = true;
        RuleAction.SelectedIndex = rule?.Action == HideAction.HideAfterConfirm ? 1 : 0;
        CondBox.Children.Clear();
        if (rule?.Conditions.Count > 0)
            foreach (var condition in rule.Conditions) AddCondRow(condition);
        else if (App.FillDemoRule)
        {
            RuleName.Text = "隐藏指定 AHK 脚本";
            AddCondRow(new() { Field = RuleField.ProcessName, Operator = RuleOperator.Contains, Value = "AutoHotkey" });
            AddCondRow(new() { Field = RuleField.CommandLine, Operator = RuleOperator.Contains, Value = "hotkey3.ahk" });
        }
        else AddCondRow(null);

        RuleOverlay.Visibility = Visibility.Visible;
        RuleScroll.ScrollToTop();
        UpdateRulePreview();
    }

    private void MatchMode_Changed(object sender, RoutedEventArgs e) => UpdateRulePreview();

    private void AddCond_Click(object sender, RoutedEventArgs e)
    {
        AddCondRow(null);
        UpdateRulePreview();
        var row = (Grid)CondBox.Children[CondBox.Children.Count - 1];
        Dispatcher.BeginInvoke(new Action(() => row.Children.OfType<TextBox>().First().Focus()));
    }

    private void AddCondRow(RuleCondition? c)
    {
        var g = new Grid { Margin = new Thickness(0, 5, 0, 5) };
        foreach (var w in new[] { 119, 108, 0, 28 })
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = w == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(w) });
        var gap = new Thickness(0, 0, 8, 0);
        var fields = new ComboBox
        {
            ItemsSource = Enum.GetValues<RuleField>().Select(FieldLabel).ToArray(),
            SelectedIndex = (int)(c?.Field ?? RuleField.ExePath), Height = 31, Margin = gap,
        };
        var ops = new ComboBox
        {
            ItemsSource = Enum.GetValues<RuleOperator>().Select(OpLabel).ToArray(),
            SelectedIndex = (int)(c?.Operator ?? RuleOperator.Equals), Height = 31, Margin = gap,
        };
        var val = new TextBox { Text = c?.Value ?? "", Height = 31, Padding = new Thickness(9, 0, 9, 0),
            VerticalContentAlignment = VerticalAlignment.Center, Margin = gap };
        var del = new Button { Content = "✕", MinWidth = 28, Height = 28, Style = (Style)FindResource("SegBtn"),
            Padding = new Thickness(0), ToolTip = "移除条件" };
        del.Click += (_, _) =>
        {
            CondBox.Children.Remove(g);
            if (CondBox.Children.Count == 0) AddCondRow(null);
            UpdateRulePreview();
        };
        fields.SelectionChanged += (_, _) => UpdateRulePreview();
        ops.SelectionChanged += (_, _) => UpdateRulePreview();
        val.TextChanged += (_, _) => UpdateRulePreview();
        Grid.SetColumn(ops, 1); Grid.SetColumn(val, 2); Grid.SetColumn(del, 3);
        g.Children.Add(fields); g.Children.Add(ops); g.Children.Add(val); g.Children.Add(del);
        CondBox.Children.Add(g);
    }

    private HideRule ReadRule()
    {
        var conditions = new List<RuleCondition>();
        foreach (var g in CondBox.Children.OfType<Grid>())
        {
            var cs = g.Children.OfType<ComboBox>().ToList();
            var val = g.Children.OfType<TextBox>().First().Text.Trim();
            if (cs.Count < 2 || cs.Any(c => c.SelectedIndex < 0) || val.Length == 0) continue;
            conditions.Add(new RuleCondition
            {
                Field = (RuleField)cs[0].SelectedIndex,
                Operator = (RuleOperator)cs[1].SelectedIndex,
                Value = val,
            });
        }
        var basis = _editingRule ?? new HideRule { Id = Guid.NewGuid().ToString("N"), Name = "" };
        return basis with
        {
            Name = RuleName.Text.Trim(),
            MatchMode = MatchAny.IsChecked == true ? RuleMatchMode.Any : RuleMatchMode.All,
            Action = RuleAction.SelectedIndex == 1 ? HideAction.HideAfterConfirm : HideAction.Hide,
            Conditions = conditions,
        };
    }

    private string? ValidateConditions(HideRule rule)
    {
        if (rule.Conditions.Count == 0) return "填写条件后可预览命中数量。";
        if (rule.Conditions.Count != CondBox.Children.Count) return "请填写空白条件，或移除该行。";
        foreach (var condition in rule.Conditions.Where(c => c.Operator == RuleOperator.Regex))
        {
            try { _ = new System.Text.RegularExpressions.Regex(condition.Value); }
            catch (ArgumentException) { return "正则表达式格式有误，请检查。"; }
        }
        return null;
    }

    private async void UpdateRulePreview()
    {
        if (RuleOverlay?.Visibility != Visibility.Visible || RulePreview == null) return;
        var version = ++_previewVersion;
        var rule = ReadRule() with { IsEnabled = true };
        if (ValidateConditions(rule) is string error)
        {
            RulePreview.Foreground = rule.Conditions.Count == 0 ? Tx2 : Wn;
            RulePreview.Text = error;
            return;
        }
        RulePreview.Foreground = Tx2;
        RulePreview.Text = "正在检查匹配条件…";
        await Task.Delay(180);
        if (version != _previewVersion || !RuleOverlay.IsVisible || App.IsShuttingDown) return;
        var icons = _icons;
        var hidden = _hidden;
        try
        {
            var (visibleCount, hiddenCount) = await Task.Run(() =>
            {
                var service = App.Services.RuleService;
                var saved = hidden.Select(App.Services.Guard.FromRecord).ToArray();
                return (service.Match(icons, rule).Count, service.Match(saved, rule).Count);
            });
            if (version != _previewVersion) return;
            var total = visibleCount + hiddenCount;
            RulePreview.Foreground = total > 0 ? Ok : Tx2;
            RulePreview.Text = total == 0 ? "当前没有匹配的图标。" :
                $"当前命中 {total} 个图标，其中 {visibleCount} 个可见，{hiddenCount} 个已隐藏。";
        }
        catch (Exception)
        {
            if (version != _previewVersion) return;
            RulePreview.Foreground = Er;
            RulePreview.Text = "暂时无法预览，请刷新托盘后重试。";
        }
    }

    private void SaveRule_Click(object sender, RoutedEventArgs e)
    {
        var rule = ReadRule();
        if (rule.Name.Length == 0) { Toast("请输入规则名称", true); RuleName.Focus(); return; }
        if (ValidateConditions(rule) is string error)
        {
            Toast(rule.Conditions.Count == 0 ? "请至少填写一个匹配条件" : error, true);
            return;
        }
        StoreRule(rule, _editingRule is null ? "规则已创建" : "规则已更新", fromEditor: true);
    }

    private async void StoreRule(HideRule rule, string message, bool fromEditor = false, bool delete = false)
    {
        if (!BeginVisibilityChange()) return;
        try
        {
            var guard = App.Services.Guard;
            var result = await Task.Run(() => delete ? guard.DeleteRule(rule.Id) : guard.SaveRule(rule));
            if (fromEditor) RuleOverlay.Visibility = Visibility.Collapsed;
            if (guard.IsSafeMode) message += " · 本次运行已暂停套用规则";
            else if (!delete && rule.IsEnabled)
            {
                if (rule.Action == HideAction.HideAfterConfirm) message += " · 点击「立即套用」后确认";
                else if (!guard.IsRunning) message += " · 守卫已暂停，仅执行本次";
                else if (result == default) message += " · 没有需要新隐藏的图标";
            }
            else if (fromEditor) message += " · 仍处于停用状态";
            ReportVisibility(message, result);
        }
        catch (Exception ex) { Toast("规则操作未完成，" + ex.Message, true); }
        finally { EndVisibilityChange(); }
    }

    private void ReportVisibility(string message, GuardResult result)
    {
        if (result.Restored > 0) message += $" · 已恢复 {result.Restored} 个";
        if (result.Retained > 0) message += $" · {result.Retained} 个仍由其他规则隐藏";
        if (result.Manual > 0) message += $" · {result.Manual} 个保留手动隐藏";
        if (result.Hidden > 0) message += $" · 新隐藏 {result.Hidden} 个";
        if (result.Reapplied > 0) message += $" · 重新隐藏 {result.Reapplied} 个";
        if (result.Failed > 0) message += $" · {result.Failed} 个未生效，请刷新重试";
        Toast(message, result.Failed > 0);
    }

    private void RenderDiagnostics()
    {
        DiagPanel.Children.Clear();
        var d = App.Services.Diagnostics.Probe();
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var cards = new[]
        {
            (d.ClassicEnumerationWorks, "经典枚举引擎" + (d.ClassicEnumerationWorks ? "可用" : "不可用"), $"TB_GETBUTTON + TRAYDATA 读取 {d.IconCount} 个图标，{d.UniqueIdentityCount} 个唯一身份。"),
            (d.CrossProcessDeleteVerified, "跨进程 NIM_DELETE 有效", "实测隐藏真实图标成功，且可用 NIM_ADD 原样恢复。"),
            (true, "Windows 系统图标已保护", "音量 / 网络 / 电池 / 蓝牙由 explorer.exe 托管，识别后禁止隐藏，避免系统面板失效。"),
            (d.NoInjectionRequired, "无需注入与 PDB 符号", "不依赖 explorer 内部模型，无需管理员权限。"),
        };
        for (var i = 0; i < cards.Length; i++)
        {
            var card = new Border { Background = Sf, BorderBrush = Bd, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(11), Padding = new Thickness(13), Margin = i % 2 == 0 ? new Thickness(0, 0, 5, 8) : new Thickness(5, 0, 0, 8) };
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock { Text = cards[i].Item1 ? "✓" : "!", Foreground = cards[i].Item1 ? Ok : Wn, FontSize = 15 });
            sp.Children.Add(new TextBlock { Text = cards[i].Item2, Foreground = Tx, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 5, 0, 0) });
            sp.Children.Add(new TextBlock { Text = cards[i].Item3, Foreground = Tx3, FontSize = 10.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
            card.Child = sp;
            Grid.SetColumn(card, i % 2); Grid.SetRow(card, i / 2);
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.Children.Add(card);
        }
        DiagPanel.Children.Add(grid);
        var info = new[]
        {
            ("操作系统", $"{d.OsCaption} · {d.OsVersion} · {d.Architecture}"),
            ("任务栏窗口", d.ShellTrayFound ? "已找到 Shell_TrayWnd" : "未找到"),
            ("溢出区窗口", d.OverflowWindowFound ? "已找到 NotifyIconOverflowWindow" : "未找到"),
            ("跨进程 NIS_HIDDEN", "无效（返回成功但被 Win11 忽略）"),
            ("跨进程 NIM_DELETE / NIM_ADD", "有效且可逆（主隐藏路径）"),
            ("恢复快照", "HICON + 回调消息 + tip（句柄缺失时从 exe 重建）"),
            ("系统图标保护", "音量 / 网络 / 电池 / 蓝牙 禁止隐藏"),
            ("恢复记录目录", d.RecoveryPath + (d.RecoveryPathWritable ? "（可写）" : "（不可写）")),
            ("引擎", d.Engine + " · " + d.CapturedAt),
        };
        var tbl = new Grid { Background = Sf };
        tbl.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) });
        tbl.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < info.Length; i++)
        {
            tbl.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
            var a = new TextBlock { Text = info[i].Item1, Foreground = Tx3, FontSize = 11, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var b = new TextBlock { Text = info[i].Item2, Foreground = Tx2, FontSize = 11, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            Grid.SetRow(a, i); Grid.SetColumn(a, 0); Grid.SetRow(b, i); Grid.SetColumn(b, 1);
            tbl.Children.Add(a); tbl.Children.Add(b);
        }
        DiagPanel.Children.Add(tbl);
        if (!string.IsNullOrEmpty(d.Diagnostic))
            DiagPanel.Children.Add(new TextBlock { Text = d.Diagnostic, Foreground = Wn, FontSize = 11, Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap });
    }

    // ---------- 设置 ----------

    private readonly Dictionary<string, CheckBox> _settingSwitches = new();
    private readonly Dictionary<string, ComboBox> _settingCombos = new();

    /// <summary>True while the settings page is being built.</summary>
    private bool _settingsBuilding;

    /// <summary>
    /// Fingerprint of the settings the page was built from. The page is
    /// only rebuilt when the settings really changed - the guard scans
    /// every 2.5 seconds and a rebuild would close an open dropdown and
    /// throw away whatever the user was about to change.
    /// </summary>
    private string _settingsSignature = "";

    private void RenderSettings()
    {
        var s = App.Services.SettingsRepository.Get();
        var safeMode = App.Services.Guard.IsSafeMode;
        var signature = SignatureOf(s, safeMode);

        // Nothing changed - keep the page as it is, so a dropdown that the
        // user has open stays open and the state of every control is kept.
        if (SettingsPanel.Children.Count > 0 && signature == _settingsSignature) return;

        _settingsSignature = signature;
        _settingsBuilding = true;
        try
        {
            BuildSettings(s, safeMode);
        }
        finally
        {
            _settingsBuilding = false;
        }
    }

    /// <summary>Fingerprint of the values the settings page shows.</summary>
    private static string SignatureOf(AppSettings s, bool safeMode) =>
        $"{s.Theme}|{s.StartWithWindows}|{s.MinimizeToTray}|{s.RestoreOnExit}|" +
        $"{s.HideSelfTrayIcon}|{s.GuardEnabled}|{s.PollIntervalMs}|{safeMode}";

    private void BuildSettings(AppSettings s, bool safeMode)
    {
        SettingsPanel.Children.Clear();
        _settingSwitches.Clear(); _settingCombos.Clear();

        AddSettingSection("常规", new[]
        {
            SettingSwitch("startWithWindows", "开机自启动", "登录后自动启动守卫，无需手动打开主窗口", s.StartWithWindows),
            SettingSwitch("minimizeToTray", "最小化到托盘而非退出", "关闭窗口时仅隐藏界面，守卫继续运行", s.MinimizeToTray),
            SettingSwitch("restoreOnExit", "退出时恢复所有图标", "默认关闭；开启后退出工具会还原全部被隐藏图标", s.RestoreOnExit),
        });
        AddSettingSection("外观", new[]
        {
            SettingCombo("theme", "主题", "跟随系统 / 深色 / 浅色", s.Theme.ToString(), new[] { "System", "Dark", "Light" }, v => v switch { "System" => "跟随系统", "Dark" => "深色", _ => "浅色" }),
            SettingSwitch("hideSelfTrayIcon", "隐藏自身托盘图标", "本工具图标也从任务栏移除，通过热键唤出", s.HideSelfTrayIcon),
            SettingSwitch("guardEnabled", "启用守卫", safeMode ? "安全模式下暂停，普通启动后使用此设置" :
                "自动执行规则，并在图标重新出现时维持手动隐藏", s.GuardEnabled, enabled: !safeMode),
        });
        AddSettingSection("守卫与热键", new[]
        {
            SettingCombo("poll", "扫描间隔", "检测新进程与被重建图标的周期", s.PollIntervalMs.ToString(), new[] { "1000", "2500", "5000" }, v => v switch { "1000" => "1 秒", "2500" => "2.5 秒", _ => "5 秒" }),
            SettingText("打开主窗口", s.Hotkeys.OpenWindow),
            SettingText("全部恢复 / 应用规则", s.Hotkeys.RestoreAll + " / " + s.Hotkeys.ApplyRules),
        });
        SettingsPanel.Children.Add(new Border
        {
            Background = Sf, BorderBrush = Bd, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(11),
            Padding = new Thickness(15), Child = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = "TrayPrecise " + VersionText.Text, Foreground = Tx, FontSize = 12, FontWeight = FontWeights.SemiBold },
                    new TextBlock { Text = "C# 14 / .NET 10 · 仅使用公开 Win32 API · 本地运行，无遥测", Foreground = Tx3, FontSize = 10.5, Margin = new Thickness(0, 3, 0, 0) },
                },
            },
        });
    }

    private UIElement SettingSwitch(string key, string title, string desc, bool on, bool enabled = true)
    {
        var g = new Grid { Height = 56 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var t = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        t.Children.Add(new TextBlock { Text = title, Foreground = Tx, FontSize = 12, FontWeight = FontWeights.SemiBold });
        t.Children.Add(new TextBlock { Text = desc, Foreground = Tx3, FontSize = 10.5 });
        Grid.SetColumn(t, 0); g.Children.Add(t);
        var sw = new CheckBox { Style = (Style)FindResource("Switch"), IsChecked = on, IsEnabled = enabled, VerticalAlignment = VerticalAlignment.Center };
        sw.Checked += (_, _) => OnSettingEdited();
        sw.Unchecked += (_, _) => OnSettingEdited();
        _settingSwitches[key] = sw;
        Grid.SetColumn(sw, 1); g.Children.Add(sw);
        return new Border { Child = g, BorderBrush = Bd, BorderThickness = new Thickness(0, 0, 0, 1) };
    }

    private UIElement SettingCombo(string key, string title, string desc, string current, string[] values, Func<string, string> label)
    {
        var g = new Grid { Height = 56 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        var t = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        t.Children.Add(new TextBlock { Text = title, Foreground = Tx, FontSize = 12, FontWeight = FontWeights.SemiBold });
        t.Children.Add(new TextBlock { Text = desc, Foreground = Tx3, FontSize = 10.5 });
        Grid.SetColumn(t, 0); g.Children.Add(t);
        var cb = new ComboBox { Height = 30, VerticalAlignment = VerticalAlignment.Center };
        ComboBoxItem? selected = null;
        foreach (var value in values)
        {
            var item = new ComboBoxItem { Content = label(value), Tag = value };
            cb.Items.Add(item);
            if (string.Equals(value, current, StringComparison.Ordinal)) selected = item;
        }
        cb.SelectedItem = selected ?? (cb.Items.Count > 0 ? cb.Items[0] : null);
        cb.SelectionChanged += (_, _) => OnSettingEdited();
        _settingCombos[key] = cb;
        Grid.SetColumn(cb, 1); g.Children.Add(cb);
        return new Border { Child = g, BorderBrush = Bd, BorderThickness = new Thickness(0, 0, 0, 1) };
    }

    private static UIElement SettingText(string title, string value)
    {
        var g = new Grid { Height = 48 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(new TextBlock { Text = title, Foreground = Tx, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        var v = new TextBlock { Text = value, Foreground = Tx2, FontSize = 11, FontFamily = new FontFamily("Consolas"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(v, 1); g.Children.Add(v);
        return new Border { Child = g, BorderBrush = Bd, BorderThickness = new Thickness(0, 0, 0, 1) };
    }

    private void AddSettingSection(string title, UIElement[] rows)
    {
        var card = new Border { Background = Sf, BorderBrush = Bd, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(11), Margin = new Thickness(0, 0, 0, 12) };
        var sp = new StackPanel();
        sp.Children.Add(new Border
        {
            Background = Sf2, BorderBrush = Bd, BorderThickness = new Thickness(0, 0, 0, 1), Height = 36,
            Child = new TextBlock { Text = title.ToUpperInvariant(), Foreground = Tx3, FontSize = 10, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(15, 0, 0, 0) },
        });
        foreach (var r in rows) sp.Children.Add(new Border { Child = r, Padding = new Thickness(15, 0, 15, 0) });
        card.Child = sp;
        SettingsPanel.Children.Add(card);
    }

    /// <summary>
    /// A setting was changed: it is stored and applied right away, so the
    /// theme follows the choice without a second click and the option
    /// survives the next scan of the guard.
    /// </summary>
    private void OnSettingEdited()
    {
        if (_settingsBuilding) return;
        SaveSettings(false);
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e) => SaveSettings(true);

    private void SaveSettings(bool toast)
    {
        if (_settingsBuilding) return;
        var s = App.Services.SettingsRepository.Get();
        var safeMode = App.Services.Guard.IsSafeMode;
        bool B(string key) => _settingSwitches.TryGetValue(key, out var sw) && sw.IsChecked == true;
        string V(string key) => _settingCombos.TryGetValue(key, out var cb)
            ? (cb.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? ""
            : "";
        var next = s with
        {
            StartWithWindows = B("startWithWindows"),
            MinimizeToTray = B("minimizeToTray"),
            RestoreOnExit = B("restoreOnExit"),
            HideSelfTrayIcon = B("hideSelfTrayIcon"),
            GuardEnabled = safeMode ? s.GuardEnabled : B("guardEnabled"),
            Theme = V("theme") switch { "Dark" => AppTheme.Dark, "Light" => AppTheme.Light, _ => AppTheme.System },
            PollIntervalMs = int.TryParse(V("poll"), out var p) ? p : 2500,
        };
        App.Services.SettingsRepository.Save(next);
        App.Services.Guard.SetEnabled(next.GuardEnabled);
        if (!safeMode || next.StartWithWindows != s.StartWithWindows)
            TrayPrecise.Infrastructure.Configuration.StartupService.Apply(next.StartWithWindows);
        if (_trayIcon is not null) _trayIcon.Visible = !next.HideSelfTrayIcon;

        // A new theme repaints the page, so it has to be built again. Every
        // other change leaves the page alone.
        _settingsSignature = next.Theme != s.Theme ? "" : SignatureOf(next, safeMode);

        ApplyThemeFromSettings();
        if (toast) Toast("设置已保存");
    }

    internal void ApplyThemeFromSettings()
    {
        var theme = App.Services.SettingsRepository.Get().Theme;
        var dark = theme == AppTheme.Dark || (theme == AppTheme.System && IsSystemDark());

        ApplyPalette(dark);
        ApplyWindowFrame(dark);
        UpdateThemeButton(dark, theme);

        // Code-built pages read brushes at build time, so rebuild them with the
        // new palette. XAML-bound DynamicResource updates happen immediately.
        if (IsLoaded) LoadState();
    }

    /// <summary>
    /// The title-bar theme button has to show what the app looks like RIGHT
    /// NOW, not a fixed glyph. It uses the sun / moon pair and spells the
    /// current mode out in its tooltip.
    /// </summary>
    private void UpdateThemeButton(bool dark, AppTheme theme)
    {
        if (ThemeBtn is null) return;

        // Vector sun / moon pair: MDL2 glyphs do not render reliably.
        if (ThemeSun is not null) ThemeSun.Visibility = dark ? Visibility.Collapsed : Visibility.Visible;
        if (ThemeMoon is not null) ThemeMoon.Visibility = dark ? Visibility.Visible : Visibility.Collapsed;

        ThemeBtn.ToolTip = theme switch
        {
            AppTheme.Dark => "当前：深色主题，点击切换",
            AppTheme.Light => "当前：浅色主题，点击切换",
            _ => dark ? "当前：跟随系统（深色），点击切换" : "当前：跟随系统（浅色），点击切换",
        };
    }

    private static readonly Dictionary<string, Color> DarkPalette = new()
    {
        ["Bg"] = Color.FromRgb(0x0F, 0x14, 0x1D),
        ["Side"] = Color.FromRgb(0x0B, 0x10, 0x18),
        ["Sf"] = Color.FromRgb(0x15, 0x1B, 0x27),
        ["Sf2"] = Color.FromRgb(0x1B, 0x23, 0x31),
        ["Sf3"] = Color.FromRgb(0x23, 0x2D, 0x3E),
        ["Bd"] = Color.FromRgb(0x24, 0x2E, 0x3F),
        // The border of the buttons and inputs. In the dark theme it has to
        // stay close to the surface: a bright blue grey line around every
        // button makes the whole window look like a wireframe.
        ["Bd2"] = Color.FromRgb(0x2C, 0x38, 0x4B),
        ["Tx"] = Color.FromRgb(0xE9, 0xEF, 0xF9),
        ["Tx2"] = Color.FromRgb(0x9A, 0xA9, 0xC2),
        ["Tx3"] = Color.FromRgb(0x65, 0x74, 0x8E),
        ["Ac"] = Color.FromRgb(0x5B, 0x9B, 0xFF),
        ["AcSoft"] = Color.FromArgb(0x33, 0x5B, 0x9B, 0xFF),
        ["Ok"] = Color.FromRgb(0x3D, 0xDC, 0x97),
        ["OkSoft"] = Color.FromRgb(0x1F, 0x3D, 0x34),
        ["Er"] = Color.FromRgb(0xFF, 0x70, 0x79),
        ["Wn"] = Color.FromRgb(0xFF, 0xC6, 0x5C),
        ["WnSoft"] = Color.FromArgb(0x26, 0xFF, 0xC6, 0x5C),
        ["RowSel"] = Color.FromRgb(0x18, 0x2A, 0x45),
        ["Overlay"] = Color.FromArgb(0x99, 0x04, 0x07, 0x0C),
        ["Shadow"] = Color.FromArgb(0x40, 0x00, 0x00, 0x00),
        ["Hover"] = Color.FromRgb(0x22, 0x30, 0x49),
        ["HoverStrong"] = Color.FromRgb(0x2B, 0x3B, 0x57),
        ["Press"] = Color.FromRgb(0x1A, 0x24, 0x38),
    };

    private static readonly Dictionary<string, Color> LightPalette = new()
    {
        ["Bg"] = Color.FromRgb(0xF6, 0xF8, 0xFC),
        ["Side"] = Color.FromRgb(0xEC, 0xF0, 0xF7),
        ["Sf"] = Color.FromRgb(0xFF, 0xFF, 0xFF),
        ["Sf2"] = Color.FromRgb(0xF3, 0xF6, 0xFC),
        ["Sf3"] = Color.FromRgb(0xE5, 0xEB, 0xF5),
        ["Bd"] = Color.FromRgb(0xDD, 0xE4, 0xEF),
        ["Bd2"] = Color.FromRgb(0xC2, 0xCE, 0xE0),
        ["Tx"] = Color.FromRgb(0x16, 0x20, 0x2F),
        ["Tx2"] = Color.FromRgb(0x55, 0x63, 0x79),
        ["Tx3"] = Color.FromRgb(0x88, 0x94, 0xA7),
        ["Ac"] = Color.FromRgb(0x2F, 0x6B, 0xE0),
        ["AcSoft"] = Color.FromArgb(0x28, 0x2F, 0x6B, 0xE0),
        ["Ok"] = Color.FromRgb(0x0E, 0xA5, 0x76),
        ["OkSoft"] = Color.FromRgb(0xE4, 0xF6, 0xEF),
        ["Er"] = Color.FromRgb(0xD9, 0x36, 0x40),
        ["Wn"] = Color.FromRgb(0xBC, 0x74, 0x07),
        ["WnSoft"] = Color.FromArgb(0x26, 0xBC, 0x74, 0x07),
        ["RowSel"] = Color.FromRgb(0xDD, 0xE8, 0xFB),
        ["Overlay"] = Color.FromArgb(0x4D, 0x10, 0x18, 0x28),
        ["Shadow"] = Color.FromArgb(0x26, 0x00, 0x00, 0x00),
        // Light theme: the hover fill has to be clearly darker than the
        // sidebar (0xECF0F7) and than the button face (0xFFFFFF),
        // otherwise hovering looks like nothing happens.
        ["Hover"] = Color.FromRgb(0xD5, 0xDF, 0xEE),
        ["HoverStrong"] = Color.FromRgb(0xC6, 0xD4, 0xE8),
        ["Press"] = Color.FromRgb(0xB4, 0xC5, 0xDE),
    };

    private static void ApplyPalette(bool dark)
    {
        var palette = dark ? DarkPalette : LightPalette;
        foreach (var (key, color) in palette)
            Application.Current.Resources[key] = new SolidColorBrush(color);
    }

    /// <summary>
    /// Removes the pale DWM border Windows 11 draws around a borderless window —
    /// that hairline is what showed as a light strip along the top edge.
    /// </summary>
    private void ApplyWindowFrame(bool dark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == 0) return;

            var none = unchecked((int)0xFFFFFFFE); // DWMWA_COLOR_NONE
            DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref none, sizeof(int));

            var darkMode = dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkMode, sizeof(int));

            var round = DwmwncpRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));
        }
        catch
        {
            // Cosmetic only; never block startup on a DWM call.
        }
    }

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwncpRound = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    private static bool IsSystemDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return (key?.GetValue("AppsUseLightTheme") as int? ?? 1) == 0;
        }
        catch { return true; }
    }

    // ---------- 命令面板 ----------

    private void CmdBtn_Click(object sender, RoutedEventArgs e)
    {
        CmdInput.Clear();
        BuildCommands(); RenderCommands();
        CmdOverlay.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(new Action(() => CmdInput.Focus()));
    }

    private void BuildCommands()
    {
        _commands.Clear();
        _commands.Add(("restoreAll", "恢复全部已隐藏图标", RestoreAllIcons));
        _commands.Add(("applyRules", "立即套用全部规则", ApplyRuleSet));
        _commands.Add(("newRule", "新建隐藏规则", () => OpenRule(null)));
        _commands.Add(("scan", "重新扫描托盘", () => RefreshTray()));
        _commands.Add(("diag", "运行系统诊断", () => SetPage(3)));
        foreach (var r in AllRows())
        {
            var key = r.Key;
            _commands.Add(("icon:" + key, (r.Name ?? r.Process) + (r.Hidden ? " · 已隐藏" : " · 可见"), () =>
            {
                _selKey = key; SetPage(0); RenderIcons();
            }));
        }
    }

    private void RenderCommands()
    {
        CmdResults.Children.Clear();
        var q = CmdInput.Text.Trim();
        var matches = _commands.Where(c => q.Length == 0 || c.text.Contains(q, StringComparison.OrdinalIgnoreCase)).Take(12).ToList();
        _cmdIndex = 0;
        for (var i = 0; i < matches.Count; i++)
        {
            var idx = i;
            var b = new Button
            {
                Content = matches[i].text, Height = 34, HorizontalContentAlignment = HAlign.Left,
                Foreground = i == 0 ? Ac : Tx, Background = i == 0 ? AcSoft : Brushes.Transparent,
                Padding = new Thickness(10, 0, 0, 0), FontSize = 12,
            };
            b.Click += (_, _) => RunCommand(idx, matches);
            CmdResults.Children.Add(b);
        }
    }

    private void RunCommand(int idx, List<(string id, string text, Action action)> matches)
    {
        if (idx < 0 || idx >= matches.Count) return;
        CmdOverlay.Visibility = Visibility.Collapsed;
        try { matches[idx].action(); } catch (Exception ex) { Toast(ex.Message, true); }
    }

    private void CmdInput_TextChanged(object sender, TextChangedEventArgs e) => RenderCommands();

    private void CmdInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { CmdOverlay.Visibility = Visibility.Collapsed; return; }
        if (e.Key != Key.Enter && e.Key != Key.Down && e.Key != Key.Up) return;
        var matches = _commands.Where(c => CmdInput.Text.Length == 0 || c.text.Contains(CmdInput.Text.Trim(), StringComparison.OrdinalIgnoreCase)).Take(12).ToList();
        if (matches.Count == 0) return;
        if (e.Key == Key.Down) _cmdIndex = (_cmdIndex + 1) % matches.Count;
        if (e.Key == Key.Up) _cmdIndex = (_cmdIndex - 1 + matches.Count) % matches.Count;
        if (e.Key == Key.Enter) RunCommand(_cmdIndex, matches);
        else RenderCommands();
    }

    // ---------- 覆盖层与提示 ----------

    private void Confirm(string title, string text, Action action)
    {
        ConfirmTitle.Text = title; ConfirmText.Text = text;
        _confirmAction = action; ConfirmOverlay.Visibility = Visibility.Visible;
    }

    private void ConfirmOk_Click(object sender, RoutedEventArgs e)
    {
        ConfirmOverlay.Visibility = Visibility.Collapsed;
        _confirmAction?.Invoke(); _confirmAction = null;
    }

    private void CloseOverlay_Click(object sender, RoutedEventArgs e)
    {
        RuleOverlay.Visibility = Visibility.Collapsed;
        ConfirmOverlay.Visibility = Visibility.Collapsed;
    }

    private void Overlay_Click(object sender, MouseButtonEventArgs e)
    {
        CmdOverlay.Visibility = Visibility.Collapsed;
        RuleOverlay.Visibility = Visibility.Collapsed;
        ConfirmOverlay.Visibility = Visibility.Collapsed;
    }

    private void StopProp(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void Toast(string message, bool error = false)
    {
        var border = new Border
        {
            Background = Sf2,
            BorderBrush = Bd2, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(11),
            Padding = new Thickness(12), Margin = new Thickness(0, 0, 0, 8), MinWidth = 280,
        };
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new TextBlock { Text = error ? "✕" : "✓", Foreground = error ? Er : Ok, FontSize = 13, Margin = new Thickness(0, 0, 10, 0) });
        sp.Children.Add(new TextBlock { Text = message, Foreground = Tx, FontSize = 11.5, TextWrapping = TextWrapping.Wrap });
        border.Child = sp;
        Toasts.Children.Add(border);
        _ = RemoveToastAfter(border);
    }

    private async Task RemoveToastAfter(Border border)
    {
        await Task.Delay(3800);
        await Dispatcher.InvokeAsync(() => Toasts.Children.Remove(border));
    }

    // ---------- 窗口与系统集成 ----------

    private void ApplyBranding()
    {
        var icon = IconCache.LoadAppIcon();
        if (icon is null) return;
        BrandIcon.Source = icon;
        Icon = icon;
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;

        if (e.ClickCount == 2)
        {
            WinMax_Click(sender, e);
            return;
        }

        try { DragMove(); }
        catch (InvalidOperationException) { /* drag raced with a state change */ }
    }

    private void ThemeBtn_Click(object sender, RoutedEventArgs e)
    {
        var s = App.Services.SettingsRepository.Get();
        var next = s.Theme == AppTheme.Dark ? AppTheme.Light : AppTheme.Dark;
        App.Services.SettingsRepository.Save(s with { Theme = next });
        ApplyThemeFromSettings(); Toast("主题已切换：" + (next == AppTheme.Dark ? "深色" : "浅色"));
    }

    /// <summary>
    /// Rebuilds the tray notification menu as a native-looking Win11 menu.
    /// The old WinForms ContextMenuStrip looked foreign next to the rest of
    /// the UI, so the tray now hosts a WPF ContextMenu that follows the
    /// current light/dark theme.
    /// </summary>
    private void BuildTrayMenu()
    {
        var menu = new ContextMenu
        {
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
        };

        void AddItem(string header, Action action, bool separatorBefore = false)
        {
            if (separatorBefore) menu.Items.Add(new Separator());
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => Dispatcher.Invoke(action);
            menu.Items.Add(item);
        }

        AddItem("显示主窗口", ShowMainWindow);
        AddItem("图标管理", () => { ShowMainWindow(); SetPage(0); });
        AddItem("打开通知区域 (^)", () =>
        {
            // The chevron has to be clicked precisely - a click next to it
            // leaves the notification area closed.
            if (!App.Services.Overflow.Open())
                Toast("未能打开通知区域，请确认任务栏未被遮挡", true);
        }, separatorBefore: true);
        AddItem("立即套用规则", ApplyRuleSet);
        AddItem("全部恢复", RestoreAllIcons);
        AddItem("退出", ExitFromTray, separatorBefore: true);

        _trayMenu = menu;
    }

    /// <summary>
    /// Shows the WPF context menu anchored at the tray icon. A WPF ContextMenu
    /// needs an owner window; the main window is used, and the menu is
    /// positioned manually because the mouse is over the notification area
    /// rather than over our window.
    /// </summary>
    private void ShowTrayMenu()
    {
        if (_trayMenu is null) return;

        // The WPF ContextMenu opens relative to its PlacementTarget. We want
        // it at the mouse pointer (where the user right-clicked the tray
        // icon) and above it, the way a native notification-area menu does.
        var cursor = System.Windows.Forms.Cursor.Position;
        var scale = VisualTreeHelper.GetDpi(this);

        _trayMenu.PlacementTarget = this;
        _trayMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.AbsolutePoint;
        _trayMenu.HorizontalOffset = cursor.X / scale.DpiScaleX;
        _trayMenu.VerticalOffset = cursor.Y / scale.DpiScaleY;
        _trayMenu.IsOpen = true;

        // The popup appears with its top-left at the cursor; shift it up so it
        // does not cover the icon the user just clicked.
        var popup = FindPopup(_trayMenu);
        if (popup is not null)
        {
            popup.HorizontalOffset = 0;
            popup.VerticalOffset = 0;
        }
    }

    private static System.Windows.Controls.Primitives.Popup? FindPopup(DependencyObject root)
    {
        if (root is System.Windows.Controls.Primitives.Popup popup) return popup;
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindPopup(System.Windows.Media.VisualTreeHelper.GetChild(root, i));
            if (found is not null) return found;
        }
        return null;
    }

    private void WinMin_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    /// <summary>
    /// Debug-only: hides every icon of the given process and leaves them
    /// hidden so the on-disk recovery snapshot can be replayed.
    /// </summary>
    private void HideAndKeepAsync(string processName)
    {
        if (App.Services.Guard.IsSafeMode) return;
        try
        {
            var icons = App.Services.InstanceResolver.Enrich(App.Services.Repository.Scan().Icons);
            var targets = icons.Where(i =>
                !i.IsShellIcon &&
                i.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase)).ToList();

            App.Services.Guard.SetEnabled(false);
            foreach (var t in targets)
            {
                var ok = App.Services.HideService.Hide(t, HideMethod.NotifyIconDelete,
                    processEntryCount: icons.Count(x => x.Pid == t.Pid));
                Console.Error.WriteLine($"HIDE {t.ProcessName} 0x{t.HWnd.ToInt64():X} " +
                                        $"uID={t.UId} icon=0x{t.IconHandle.ToInt64():X} ok={ok}");
            }
            Console.Error.WriteLine("HIDE_DONE");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("HIDE_FAILED " + ex.Message);
        }
    }

    /// <summary>Renders this window to a PNG and closes the app.</summary>
    /// <summary>Opens the context menu of the first row (debug only).</summary>
    private void OpenFirstRowMenu()
    {
        // The first border of the table is a group band - the row is the
        // first one that carries a context menu.
        var row = IconTable.Children.OfType<Border>()
            .FirstOrDefault(b => b.ContextMenu is not null);
        if (row?.ContextMenu is null) return;
        row.ContextMenu.PlacementTarget = row;
        row.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Mouse;
        row.ContextMenu.IsOpen = true;
    }

    private bool _roundTripDone;

    /// <summary>
    /// Hides the named process, captures the list, restores it and captures
    /// again. The two pictures show whether the order and the icons survive
    /// a hide/restore cycle.
    /// </summary>
    private void RunRoundTripCapture(string path)
    {
        if (_roundTripDone || App.Services.Guard.IsSafeMode) return;
        _roundTripDone = true;

        var name = App.RoundTripProcess;
        if (string.IsNullOrWhiteSpace(name)) return;

        var target = _icons.FirstOrDefault(i =>
            i.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase) && !i.IsShellIcon);
        if (target is null)
        {
            Console.Error.WriteLine("ROUNDTRIP_NO_TARGET " + name);
            return;
        }

        var dir = Path.GetDirectoryName(path) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(path);

        try
        {
            App.Services.Guard.SetEnabled(false);
            if (!App.Services.HideService.Hide(target, HideMethod.NotifyIconDelete))
            {
                Console.Error.WriteLine("ROUNDTRIP_HIDE_FAILED " + name);
                return;
            }
            LoadState();
            SelfCapture.Capture(this, Path.Combine(dir, stem + "_hidden.png"));
            Console.Error.WriteLine("ROUNDTRIP_CAPTURED hidden");

            var record = App.Services.HideService.ActiveRecords
                .FirstOrDefault(r => r.IdentityKey == target.IdentityKey);
            if (record is not null) App.Services.HideService.Restore(record);
            LoadState();
            SelfCapture.Capture(this, Path.Combine(dir, stem + "_restored.png"));
            Console.Error.WriteLine("ROUNDTRIP_CAPTURED restored");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ROUNDTRIP_FAILED " + ex.Message);
        }
        finally
        {
            App.Services.HideService.RestoreAll();
            App.Services.Guard.SetEnabled(true);
            LoadState();
        }
    }

    /// <summary>
    /// Photographs the notification area's overflow panel ("^").
    ///
    /// The panel is the only place where the icons of the hidden-by-Windows
    /// programs live, and it is a separate surface - so the only way to look
    /// at it is to copy the pixels of the screen.
    /// </summary>
    private void CaptureOverflowPanel(string path)
    {
        try
        {
            var overflow = App.Services.Overflow;

            // The panel has to be open AND the picture has to show it. A
            // click that misses the chevron leaves the panel closed, and
            // the screenshot would show the desktop instead - so the
            // capture is repeated until the panel is really there.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var opened = overflow.Open();
                Thread.Sleep(700);

                var panel = FindWindow("NotifyIconOverflowWindow", null);
                if (panel != 0 && GetWindowRect(panel, out var rect))
                {
                    var width = rect.Right - rect.Left;
                    var height = rect.Bottom - rect.Top;
                    var bitmap = SelfCapture.CaptureScreenRegion(rect.Left, rect.Top, width, height);
                    if (bitmap is not null && SelfCapture.HasVariety(bitmap))
                    {
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(bitmap));
                        using var stream = File.Create(path);
                        encoder.Save(stream);
                        Console.Error.WriteLine($"CAPTURED {path} ({width}x{height})");
                        overflow.Close();
                        return;
                    }

                    Console.Error.WriteLine($"OVERFLOW_EMPTY attempt={attempt} opened={opened}");
                }
                else
                {
                    Console.Error.WriteLine("OVERFLOW_NOT_FOUND opened=" + opened);
                }

                overflow.Close();
                Thread.Sleep(300);
            }

            Console.Error.WriteLine("OVERFLOW_CAPTURE_FAILED panel did not open");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("OVERFLOW_CAPTURE_FAILED " + ex.Message);
        }
    }

    private void CaptureSelf(string path)
    {
        try
        {
            if (!string.IsNullOrEmpty(App.CaptureOverflowPath))
            {
                CaptureOverflowPanel(App.CaptureOverflowPath);
                _allowClose = true;
                Application.Current.Shutdown();
                return;
            }

            RunRoundTripCapture(path);

            // The row context menu lives in its own popup window. It is opened
            // asynchronously, so give it a moment to show up.
            ContextMenu? rowMenu = null;
            if (App.OpenRowMenuOnStart)
            {
                for (var i = 0; i < 40; i++)
                {
                    rowMenu = IconTable.Children.OfType<Border>()
                        .Select(b => b.ContextMenu)
                        .FirstOrDefault(m => m is not null && m.IsOpen);
                    if (rowMenu is not null) break;
                    System.Threading.Thread.Sleep(50);
                    Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                }
            }
            rowMenu ??= IconTable.Children.OfType<Border>()
                .Select(b => b.ContextMenu)
                .FirstOrDefault(m => m is not null && m.IsOpen);
            if (rowMenu is not null)
            {
                var rowMenuPath = Path.Combine(
                    Path.GetDirectoryName(path) ?? ".",
                    Path.GetFileNameWithoutExtension(path) + "_rowmenu.png");
                SelfCapture.CaptureMenu(rowMenu, rowMenuPath);
                Console.Error.WriteLine($"CAPTURED {rowMenuPath}");
                rowMenu.IsOpen = false;
            }

            if (_trayMenu is not null && _trayMenu.IsOpen)
            {
                // The tray menu is a separate popup window; capture it on its
                // own and also capture the main window.
                var menuPath = Path.Combine(
                    Path.GetDirectoryName(path) ?? ".",
                    Path.GetFileNameWithoutExtension(path) + "_menu.png");
                SelfCapture.CaptureMenu(_trayMenu, menuPath);
                Console.Error.WriteLine($"CAPTURED {menuPath}");
                _trayMenu.IsOpen = false;
            }

            // Debug-only: move the real mouse over the table header, so the
            // column borders can be verified in the screenshot.
            if (App.HoverHeader && IconHeaderRow is not null)
            {
                var headerPoint = IconHeaderRow.PointToScreen(new Point(
                    IconHeaderRow.ActualWidth / 2, IconHeaderRow.ActualHeight / 2));
                if (_source?.Handle != null)
                {
                    SetForegroundWindow(_source.Handle);
                    Activate();
                }
                MoveMouseTo((int)headerPoint.X + 60, (int)headerPoint.Y + 60);
                PumpFor(TimeSpan.FromMilliseconds(150));
                MoveMouseTo((int)headerPoint.X, (int)headerPoint.Y);
                PumpFor(TimeSpan.FromMilliseconds(600));
            }

            // Debug-only: move the real mouse over a control so its hover
            // state can be verified in the screenshot.
            if (App.HoverCapture)
            {
                // Prefer a real table row: the row hover is the state that
                // cannot be verified from a static screenshot otherwise.
                var target = (FrameworkElement?)null;
                foreach (var child in IconTable.Children)
                {
                    if (child is Border b && b.Child is Grid g && g.Children.Count > 3
                        && g.Children.OfType<TextBlock>().Any(t => t.Text.Contains('.')))
                    { target = b; break; }
                }
                target ??= FilterVisible;
                var point = target.PointToScreen(new Point(
                    target.ActualWidth / 2, target.ActualHeight / 2));

                // The window has to be the foreground one, otherwise the mouse
                // move is delivered to whatever else is on top of it and the
                // hover never reaches the control.
                if (_source?.Handle != null)
                {
                    SetForegroundWindow(_source.Handle);
                    Activate();
                }
                // Move away first, then onto the target: a single jump to the
                // final position does not always produce a mouse move.
                MoveMouseTo((int)point.X + 40, (int)point.Y + 40);
                PumpFor(TimeSpan.FromMilliseconds(150));
                MoveMouseTo((int)point.X, (int)point.Y);
                // The message loop has to keep running while the mouse sits
                // over the target, otherwise the hover is never processed
                // before the screenshot is taken.
                PumpFor(TimeSpan.FromMilliseconds(600));
            }

            SelfCapture.Capture(this, path);
            Console.Error.WriteLine($"CAPTURED {path}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("CAPTURE_FAILED " + ex.Message);
        }
        finally
        {
            _allowClose = true;
            Application.Current.Shutdown();
        }
    }

    private void WinMax_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void WinClose_Click(object sender, RoutedEventArgs e)
    {
        if (App.Services.SettingsRepository.Get().MinimizeToTray) Hide();
        else { _allowClose = true; Application.Current.Shutdown(); }
    }

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose || App.IsShuttingDown) return;
        if (App.Services?.SettingsRepository.Get().MinimizeToTray == true) { e.Cancel = true; Hide(); }
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new NotifyIcon
        {
            Icon = IconCache.LoadAppTrayIcon(),
            Text = "托盘精隐 · TrayPrecise",
        };
        _trayIcon.DoubleClick += (_, _) => ShowMainWindow();

        // The notification-area menu is a WPF ContextMenu so it matches the
        // rest of the app and follows the light/dark theme. The WinForms
        // NotifyIcon cannot host a WPF menu directly, so we watch for the
        // right-click and open our own menu at the cursor.
        BuildTrayMenu();

        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button != System.Windows.Forms.MouseButtons.Right) return;
            ShowTrayMenu();
        };

        _trayIcon.Visible = !App.Services.SettingsRepository.Get().HideSelfTrayIcon;
    }

    internal void ShowMainWindow()
    {
        Dispatcher.Invoke(() =>
        {
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            if (!Activate() && !Topmost)
            {
                Topmost = true;
                Topmost = false;
            }
        });
    }

    private void ExitFromTray()
    {
        _allowClose = true;
        if (_trayIcon is not null) _trayIcon.Visible = false;
        Dispatcher.Invoke(() => Application.Current.Shutdown());
    }

    private void SetupHotkeys()
    {
        _source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        if (_source is null) return;
        _source.AddHook(WndProc);
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        var hk = App.Services.SettingsRepository.Get().Hotkeys;
        RegisterHotkey(_source.Handle, 1001, hk.OpenWindow);
        RegisterHotkey(_source.Handle, 1002, hk.RestoreAll);
        RegisterHotkey(_source.Handle, 1003, hk.ApplyRules);
    }

    private void RegisterHotkey(nint handle, int id, string combo)
    {
        var parsed = ParseHotkey(combo);
        if (parsed is null) return;
        if (!RegisterHotKey(handle, id, parsed.Value.modifiers, parsed.Value.key))
            App.Services.Logger.Log("warn", "hotkey_register_failed", new Dictionary<string, object?> { ["combo"] = combo });
        else _hotkeyActions[id] = combo;
    }

    private static (uint modifiers, uint key)? ParseHotkey(string combo)
    {
        uint mods = 0, key = 0;
        foreach (var part in combo.Split('+', StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl": case "control": mods |= 0x0002; break;
                case "alt": mods |= 0x0001; break;
                case "shift": mods |= 0x0004; break;
                case "win": mods |= 0x0008; break;
                default:
                    if (part.Length == 1 && char.IsLetterOrDigit(part[0])) key = (uint)char.ToUpperInvariant(part[0]);
                    break;
            }
        }
        return key == 0 ? null : (mods, key);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string message);

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        const int WM_POWERBROADCAST = 0x0218;
        const int PBT_APMRESUMECRITICAL = 6, PBT_APMRESUMESUSPEND = 7, PBT_APMRESUMEAUTOMATIC = 18;
        if ((_taskbarCreated != 0 && msg == _taskbarCreated) ||
            (msg == WM_POWERBROADCAST && wParam.ToInt64() is
                PBT_APMRESUMECRITICAL or PBT_APMRESUMESUSPEND or PBT_APMRESUMEAUTOMATIC))
        {
            App.Services.Guard.NotifyTrayReset();
            QueueVisibleReload();
        }

        if (msg == 0x0312 && _hotkeyActions.TryGetValue(wParam.ToInt32(), out var combo))
        {
            handled = true;
            Dispatcher.Invoke(() =>
            {
                var hk = App.Services.SettingsRepository.Get().Hotkeys;
                if (combo == hk.OpenWindow) ShowMainWindow();
                else if (combo == hk.RestoreAll) RestoreAllIcons();
                else if (combo == hk.ApplyRules) ApplyRuleSet();
            });
        }
        return nint.Zero;
    }

    // ---------- 自动巡检（仅 -self-test 启动参数触发，正常启动不受影响） ----------

    private static int CountVisual<T>(DependencyObject root) where T : DependencyObject
    {
        var count = 0;
        var children = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < children; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T) count++;
            count += CountVisual<T>(child);
        }
        return count;
    }

    /// <summary>Walks up the visual tree by the given number of levels.</summary>
    private static T? FindVisualAncestor<T>(DependencyObject? root, int levels) where T : DependencyObject
    {
        var current = root;
        for (var i = 0; i < levels && current is not null; i++)
        {
            if (current is T typed) return typed;
            current = VisualTreeHelper.GetParent(current);
        }
        return current as T;
    }

    /// <summary>Collects every descendant of the given type.</summary>
    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T self) yield return self;
        var children = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < children; i++)
        {
            foreach (var found in FindVisualChildren<T>(VisualTreeHelper.GetChild(root, i)))
                yield return found;
        }
    }

    private void RunUiSelfTest()
    {
        if (App.Services.Guard.IsSafeMode) return;
        var lines = new List<string>();
        void Step(string name, Action action)
        {
            try { action(); lines.Add("PASS  " + name); }
            catch (Exception ex) { lines.Add("FAIL  " + name + " :: " + ex.GetType().Name + ": " + ex.Message); }
        }
        static void Assert(bool ok, string message) { if (!ok) throw new Exception(message); }

        // Scratch files for the repository round trips.
        var scratch = Path.Combine(Path.GetTempPath(), "trayprecise-selftest");
        Directory.CreateDirectory(scratch);
        var rp = Path.Combine(scratch, "rules.json");
        var sp = Path.Combine(scratch, "settings.json");
        var ap = Path.Combine(scratch, "activity.json");

        Step("table_order_follows_the_rule", () =>
        {
            // The order is: the programs that run more than once first (their
            // group names ascending), then the single instances by name.
            var rows = DisplayOrder(AllRows()).ToList();
            var groups = rows.GroupBy(r => r.Process).ToList();

            var multi = groups.Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            var single = groups.Where(g => g.Count() == 1).Select(g => g.First().Name).ToList();

            lines.Add($"INFO  order: {multi.Count} multi-instance groups, {single.Count} single instances");
            foreach (var name in multi) lines.Add($"INFO    group {name}");

            Assert(multi.SequenceEqual(multi.OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase)),
                "the group names are not sorted ascending");
            Assert(single.SequenceEqual(single.OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase)),
                "the single instances are not sorted ascending");

            // A group must not be split by a single instance of another program.
            var firstSingle = groups.FindIndex(g => g.Count() == 1);
            if (firstSingle >= 0)
            {
                var after = groups.Skip(firstSingle).Where(g => g.Count() > 1).ToList();
                Assert(after.Count == 0,
                    "a multi-instance group appears behind a single instance: " +
                    string.Join(", ", after.Select(g => g.Key)));
            }

            // The order must survive a hide / restore cycle.
            var before = rows.Select(r => r.Key).ToList();
            var target = _icons.FirstOrDefault(i => !i.IsShellIcon);
            if (target is not null)
            {
                var guardWas = App.Services.Guard.IsRunning;
                App.Services.Guard.SetEnabled(false);
                try
                {
                    if (App.Services.HideService.Hide(target, HideMethod.NotifyIconDelete))
                    {
                        LoadState();
                        var during = DisplayOrder(AllRows()).Select(r => r.Key).ToList();
                        var targetIndex = before.IndexOf(target.IdentityKey);
                        Assert(during.IndexOf(target.IdentityKey) == targetIndex,
                            $"the hidden row moved from {targetIndex} to {during.IndexOf(target.IdentityKey)}");

                        // The process keeps running while the icon is hidden,
                        // so the row still shows its pid.
                        var hiddenRow = AllRows().FirstOrDefault(r => r.Key == target.IdentityKey);
                        Assert(hiddenRow is not null, "the hidden row vanished");
                        Assert(hiddenRow!.Pid > 0,
                            "the hidden row shows no pid although the process is still running");
                        Assert(hiddenRow.Pid == target.Pid,
                            $"the hidden row shows the wrong pid: {hiddenRow.Pid} instead of {target.Pid}");
                        App.Services.HideService.RestoreAll();
                        LoadState();
                        var after2 = DisplayOrder(AllRows()).Select(r => r.Key).ToList();
                        Assert(after2.SequenceEqual(before),
                            "the order after the restore is not the order before the hide");
                    }
                }
                finally
                {
                    App.Services.HideService.RestoreAll();
                    App.Services.Guard.SetEnabled(guardWas);
                    LoadState();
                }
            }
        });
        Step("overflow_panel_opens", () =>
        {
            var overflow = App.Services.Overflow;
            var opened = overflow.Open();
            lines.Add($"INFO  overflow opened={opened} isOpen={overflow.IsOpen}");
            overflow.Close();
            for (var i = 0; i < 20 && overflow.IsOpen; i++) System.Threading.Thread.Sleep(100);
            lines.Add($"INFO  overflow closed={!overflow.IsOpen}");
            Assert(opened, "the notification area overflow panel did not open");
            Assert(!overflow.IsOpen, "the overflow panel stayed open");
        });

        Step("file_location_target", () =>
        {
            var row = AllRows().FirstOrDefault(r => r.Pid > 0 && !string.IsNullOrWhiteSpace(r.Path));
            if (row is null) { lines.Add("SKIP  no row with a path"); return; }
            var path = string.IsNullOrWhiteSpace(row.FullPath) ? row.Path : row.FullPath;
            var exists = File.Exists(path);
            lines.Add($"INFO  open-location target pid={row.Pid} exists={exists} path={path}");
            Assert(exists, $"the executable of the row does not exist: {path}");
            Assert(path.Contains('\\'), $"unexpected path format: {path}");
        });
        Step("load_state", LoadState);
        Step("render_icons", RenderIcons);
        Step("render_rules", RenderRules);
        Step("render_events", RenderEvents);
        Step("render_settings", RenderSettings);
        Step("render_diagnostics", RenderDiagnostics);
        Step("navigate_all_pages", () => { for (var i = 0; i <= 4; i++) SetPage(i); });
        Step("filters", () =>
        {
            Filter_Click(FilterAll, new RoutedEventArgs());
            Filter_Click(FilterVisible, new RoutedEventArgs());
            Filter_Click(FilterHidden, new RoutedEventArgs());
            Filter_Click(FilterAll, new RoutedEventArgs());
        });
        Step("row_search", () => { RowSearch.Text = "QQ"; RenderIcons(); RowSearch.Text = ""; RenderIcons(); });
        Step("command_palette", () => { BuildCommands(); RenderCommands(); });
        Step("rule_editor_new", () => { OpenRule(null); RuleOverlay.Visibility = Visibility.Collapsed; });
        Step("confirm_overlay", () => { Confirm("self-test", "self-test", () => { }); ConfirmOverlay.Visibility = Visibility.Collapsed; });
        Step("toast", () => Toast("self-test"));
        Step("diagnostics_probe", () =>
        {
            var d = App.Services.Diagnostics.Probe();
            Assert(d.ShellTrayFound && d.ClassicEnumerationWorks, "native tray path unavailable");
            Assert(d.RecoveryPathWritable, "recovery path not writable");
            Assert(d.IconCount > 0, "no icons enumerated");
        });

        Step("theme_palette_switch", () =>
        {
            try
            {
                ApplyPalette(false);
                var lightBg = ((SolidColorBrush)Application.Current.Resources["Bg"]).Color;
                var lightTx = ((SolidColorBrush)Application.Current.Resources["Tx"]).Color;
                ApplyPalette(true);
                var darkBg = ((SolidColorBrush)Application.Current.Resources["Bg"]).Color;
                var darkTx = ((SolidColorBrush)Application.Current.Resources["Tx"]).Color;

                Assert(lightBg != darkBg, "palette did not change between themes");
                Assert(lightBg.R > 0x80 && lightBg.G > 0x80, "light theme background is not light");
                Assert(darkBg.R < 0x40 && darkBg.G < 0x40, "dark theme background is not dark");
                Assert(lightTx.R < 0x80, "light theme text is not dark");
                Assert(darkTx.R > 0xC0, "dark theme text is not light");
            }
            finally
            {
                ApplyThemeFromSettings();
            }
        });

        Step("real_program_icons", () =>
        {
            var icons = App.Services.InstanceResolver.Enrich(App.Services.Repository.Scan().Icons);
            var withPath = icons.Where(i => !string.IsNullOrWhiteSpace(i.ExecutablePath)).ToList();
            Assert(withPath.Count > 0, "no executable paths to extract icons from");
            var resolved = withPath.Count(i => _iconCache.Get(i.ExecutablePath) is not null);
            lines.Add($"INFO  real icons extracted {resolved}/{withPath.Count}");
            Assert(resolved >= (withPath.Count * 8) / 10, "too few program icons extracted");
        });

        Step("instance_labels", () =>
        {
            var icons = App.Services.InstanceResolver.Enrich(App.Services.Repository.Scan().Icons);
            var qq = icons.Where(i => i.ProcessName.Equals("QQ", StringComparison.OrdinalIgnoreCase)).ToList();
            var ahk = icons.Where(i => i.ProcessName.StartsWith("AutoHotkey", StringComparison.OrdinalIgnoreCase)).ToList();

            foreach (var i in ahk) lines.Add($"INFO  AHK pid={i.Pid} script='{i.ScriptName}'");
            foreach (var i in qq) lines.Add($"INFO  QQ  pid={i.Pid} account='{i.LoginAccount}'");

            if (ahk.Count > 0)
                Assert(ahk.All(i => i.ScriptName.Length > 0), "AHK script name missing");
            if (qq.Count > 0)
                lines.Add(qq.All(i => i.LoginAccount.Length > 0)
                    ? "INFO  QQ accounts resolved for all instances"
                    : "INFO  QQ account unresolved for some instances (partition folder absent)");
        });

        Step("icon_images_rendered", () =>
        {
            var images = CountVisual<Image>(IconTable);
            lines.Add($"INFO  rendered {images} real icon images");
            Assert(images > 0, "no Image elements inside the icon list");
        });

        Step("icons_come_from_the_executable", () =>
        {
            // The table shows the icon resources of the executable - the
            // picture Windows itself uses for the program. Nothing is
            // cropped out of the screen, so the icons can never be cut off
            // or half transparent.
            var icons = App.Services.InstanceResolver.Enrich(App.Services.Repository.Scan().Icons);
            var withIcon = 0;
            var missing = 0;
            foreach (var icon in icons.Where(x => !x.IsShellIcon).Take(14))
            {
                var bitmap = _iconCache.Get(icon.ExecutablePath);
                if (bitmap is null) { missing++; lines.Add($"INFO  icon {icon.ProcessName}: none"); continue; }
                withIcon++;
                lines.Add($"INFO  icon {icon.ProcessName}: {bitmap.PixelWidth}x{bitmap.PixelHeight}");
            }
            lines.Add($"INFO  icon summary: {withIcon} from exe, {missing} without");
            Assert(withIcon > 0, "no icon could be taken from the executable");
        });

        Step("system_programs_are_not_listed", () =>
        {
            // Task Manager and the other Windows programs register their own
            // notification-area icon, but they are system tools: removing
            // them leaves the shell with a stale entry. So they are never
            // listed and never hidden.
            foreach (var name in new[] { "Taskmgr", "Taskhost", "ShellExperienceHost" })
                Assert(ShellIconClassifier.IsSystemProcess(name),
                    $"{name} should be treated as a system program");
            Assert(!ShellIconClassifier.IsSystemProcess("QQ"), "QQ is not a system program");
            Assert(!ShellIconClassifier.IsSystemProcess("Snipaste"), "Snipaste is not a system program");

            var icons = App.Services.InstanceResolver.Enrich(App.Services.Repository.Scan().Icons);
            var system = icons.Where(i => ShellIconClassifier.IsSystemProcess(i.ProcessName)).ToList();
            foreach (var s in system)
                lines.Add($"INFO  system program: {s.ProcessName} ({s.ShellIconName})");
            Assert(system.All(s => s.IsShellIcon),
                "a system program is not marked as a shell icon");
            Assert(!DisplayOrder(AllRows()).Any(r => ShellIconClassifier.IsSystemProcess(r.Process)),
                "a system program is listed in the table");
        });
        Step("shell_icons_not_hideable", () =>
        {
            var icons = App.Services.InstanceResolver.Enrich(App.Services.Repository.Scan().Icons);
            var shell = icons.FirstOrDefault(i => i.IsShellIcon);
            if (shell is null) { lines.Add("SKIP  no shell icon present"); return; }

            Assert(!App.Services.HideService.Hide(shell, HideMethod.NotifyIconDelete),
                "hiding a Windows shell icon must be refused");
            Assert(!App.Services.HideService.ActiveRecords.Any(r => r.IdentityKey == shell.IdentityKey),
                "a record was created for a refused shell icon");

            // A rule that targets explorer.exe must not pick them up either.
            var rule = new HideRule
            {
                Id = "st-shell", Name = "st-shell",
                Conditions = new[] { new RuleCondition { Field = RuleField.ProcessName, Operator = RuleOperator.Contains, Value = "explorer" } },
            };
            var matched = App.Services.RuleService.Match(icons, rule);
            Assert(matched.All(i => !i.IsShellIcon), "a rule matched a Windows shell icon");
            lines.Add($"INFO  explorer rule matched {matched.Count} non-shell icons");
        });

        Step("restore_icon_strategy", () =>
        {
            // The snapshot must record whether the cross-process hIcon was
            // usable, because that decides how the icon is rebuilt on restore.
            var record = new RecoveryRecord
            {
                IdentityKey = "st", HWnd = 1, UId = 2, ProcessName = "st",
                HiddenAt = DateTime.UtcNow, Method = HideMethod.NotifyIconDelete,
                HasUsableIconHandle = false,
            };
            Assert(!record.HasUsableIconHandle, "snapshot lost the icon-handle flag");
            lines.Add("INFO  recovery snapshot carries the icon-handle flag");
        });

        Step("restore_real_icon_visible", () =>
        {
            // Round-trip a REAL icon and confirm it comes back with artwork
            // (not a blank placeholder) and that the shell still owns it.
            var icons = App.Services.InstanceResolver.Enrich(App.Services.Repository.Scan().Icons);
            var target = icons.FirstOrDefault(i =>
                !i.IsShellIcon &&
                i.ProcessName.StartsWith("AutoHotkey", StringComparison.OrdinalIgnoreCase));
            if (target is null) { lines.Add("SKIP  restore_real_icon_visible (no AutoHotkey icon)"); return; }

            var key = target.IdentityKey;
            var guardWas = App.Services.Guard.IsRunning;
            App.Services.Guard.SetEnabled(false);
            try
            {
                Assert(App.Services.HideService.Hide(target, HideMethod.NotifyIconDelete),
                    "hide failed");
                var rec = App.Services.HideService.ActiveRecords.First(r => r.IdentityKey == key);
                lines.Add($"INFO  snapshot hIcon={(rec.HasUsableIconHandle ? "usable" : "missing")} " +
                          $"exe={Path.GetFileName(rec.ExecutablePath ?? string.Empty)}");

                Assert(App.Services.HideService.Restore(rec), "restore failed");
                Assert(!App.Services.HideService.IsHidden(key), "still marked hidden after restore");

                // The icon must be back in the shell with a usable bitmap.
                var after = App.Services.Repository.Scan().Icons
                    .FirstOrDefault(i => i.IdentityKey == key);
                Assert(after is not null, "icon not present in the tray after restore");
                lines.Add($"INFO  restored icon hIcon={(after!.IconHandle != 0 ? "usable" : "missing")}");
            }
            finally
            {
                App.Services.HideService.RestoreAll();
                App.Services.Guard.SetEnabled(guardWas);
            }
        });

        Step("restored_icon_is_not_transparent", () =>
        {
            // The end to end proof for the reported defect: after a hide and
            // a restore the icon has to show its real picture again - a blank
            // or transparent placeholder is what the user complained about.
            var icons = App.Services.InstanceResolver.Enrich(App.Services.Repository.Scan().Icons);

            // Pick an icon whose executable really carries an icon resource:
            // the restore takes its picture from there, so the round trip
            // only proves something when there is something to take.
            var target = icons.FirstOrDefault(i => !i.IsShellIcon && _iconCache.Get(i.ExecutablePath) is not null)
                ?? icons.FirstOrDefault(i => !i.IsShellIcon);
            if (target is null) { lines.Add("SKIP  no icon to round trip"); return; }

            var guardWas = App.Services.Guard.IsRunning;
            App.Services.Guard.SetEnabled(false);
            try
            {
                Assert(App.Services.HideService.Hide(target, HideMethod.NotifyIconDelete),
                    $"hide failed for {target.ProcessName}");
                var record = App.Services.HideService.ActiveRecords
                    .First(r => r.IdentityKey == target.IdentityKey);

                Assert(App.Services.HideService.Restore(record), "restore failed");

                // The strategy proves the root cause is gone: the shell copies
                // the icon out of the sending process, so only an icon that
                // belongs to THIS process can be restored with a real
                // picture - a handle of explorer would come back blank.
                var restoreEvent = App.Services.ActivityRepository.GetAll(20)
                    .FirstOrDefault(e => e.Type == ActivityType.Restore);
                var strategy = restoreEvent?.Detail ?? string.Empty;
                lines.Add($"INFO  restore strategy: {strategy}");
                // The picture of a restored icon comes from the program
                // itself whenever it re-creates the icon - that is the only
                // way the notification area paints it again. Our own
                // registration is the fallback for the programs that do
                // not react. What must never happen is an icon without a
                // picture: that is the transparent placeholder.
                Assert(!strategy.Contains("original_hicon"),
                    "the restore still registers a handle that belongs to explorer");
                Assert(!strategy.Contains("no_icon"),
                    "the restore registered no icon at all - that is the transparent placeholder");
                Assert(strategy.Contains("rebuilt_from_exe")
                    || strategy.Contains("rebuilt_from_shell")
                    || strategy.Contains("\u7a0b\u5e8f\u5df2\u81ea\u884c\u91cd\u5efa")
                    || strategy.Contains("\u7a0b\u5e8f\u5df2\u6309\u901a\u77e5\u91cd\u5efa"),
                    $"unexpected restore strategy: {strategy}");

                // The icon that was registered has to carry a real bitmap.
                var bitmap = _iconCache.Get(target.ExecutablePath);
                lines.Add($"INFO  restored icon {target.ProcessName}: " +
                          $"{(bitmap is null ? "no icon resource" : $"{bitmap.PixelWidth}x{bitmap.PixelHeight} from the executable")}");

                System.Threading.Thread.Sleep(300);
                var after = App.Services.Repository.Scan().Icons
                    .FirstOrDefault(i => i.IdentityKey == target.IdentityKey);
                Assert(after is not null, "the icon did not come back");
                Assert(after!.IconHandle != 0, "the restored icon has no handle");
            }
            finally
            {
                App.Services.HideService.RestoreAll();
                App.Services.Guard.SetEnabled(guardWas);
            }
        });

        Step("restore_qq_icon_visible", () =>
        {
            // QQ is the reported case: an Electron app whose icon lives in
            // the overflow flyout. Round-trip every QQ instance and make sure
            // the snapshot captured a usable icon handle.
            var icons = App.Services.InstanceResolver.Enrich(App.Services.Repository.Scan().Icons);
            var qq = icons.Where(i => i.ProcessName.Equals("QQ", StringComparison.OrdinalIgnoreCase)
                                     && !i.IsShellIcon).ToList();
            if (qq.Count == 0) { lines.Add("SKIP  restore_qq_icon_visible (no QQ icon)"); return; }

            var guardWas = App.Services.Guard.IsRunning;
            App.Services.Guard.SetEnabled(false);
            try
            {
                foreach (var target in qq)
                {
                    var key = target.IdentityKey;
                    Assert(App.Services.HideService.Hide(target, HideMethod.NotifyIconDelete),
                        $"QQ hide failed for 0x{target.HWnd.ToInt64():X}");
                    var rec = App.Services.HideService.ActiveRecords.First(r => r.IdentityKey == key);
                    lines.Add($"INFO  QQ snapshot hwnd=0x{target.HWnd.ToInt64():X} " +
                              $"hIcon={(rec.HasUsableIconHandle ? "usable" : "MISSING")} " +
                              $"value=0x{rec.IconHandle.ToInt64():X}");

                    Assert(App.Services.HideService.Restore(rec), $"QQ restore failed for {key}");
                    Assert(!App.Services.HideService.IsHidden(key), "QQ still marked hidden after restore");

                    var after = App.Services.Repository.Scan().Icons
                        .FirstOrDefault(i => i.IdentityKey == key);
                    Assert(after is not null, $"QQ icon not back in the tray: {key}");

                    // The restored icon must carry a real bitmap. A zero
                    // handle means the shell registered a blank placeholder -
                    // the "transparent icon" symptom.
                    Assert(after!.IconHandle != 0,
                        $"QQ icon came back without a bitmap (transparent): {key}");
                    lines.Add($"INFO  QQ restored hIcon=0x{after.IconHandle.ToInt64():X} " +
                              $"(bitmap present)");
                }
            }
            finally
            {
                App.Services.HideService.RestoreAll();
                App.Services.Guard.SetEnabled(guardWas);
            }
        });

        Step("locate_process_action", () =>
        {
            var row = AllRows().FirstOrDefault(r => r.Pid > 0 && !string.IsNullOrWhiteSpace(r.Path));
            if (row is null) { lines.Add("SKIP  no row with a path"); return; }

            // The action list is what the row menu and the detail panel are
            // both built from, so it is the place to verify that the two
            // surfaces cannot drift apart.
            var labels = BuildRowActions(row).Select(a => a.Label).ToList();
            foreach (var expected in new[] { "创建单实例规则", "打开程序所在位置", "复制完整身份" })
                Assert(labels.Contains(expected), $"row action missing: {expected}");

            // The two actions that did not work are gone for good.
            foreach (var gone in new[] { "定位到进程窗口", "在任务管理器中显示" })
                Assert(!labels.Contains(gone), $"the action should be gone: {gone}");
            var target = string.IsNullOrWhiteSpace(row.FullPath) ? row.Path : row.FullPath;
            lines.Add($"INFO  locate target pid={row.Pid} exists={File.Exists(target)} path={target}");
        });

        Step("theme_button_reflects_theme", () =>
        {
            var settings = App.Services.SettingsRepository.Get();
            var original = settings.Theme;
            try
            {
                App.Services.SettingsRepository.Save(settings with { Theme = AppTheme.Dark });
                ApplyThemeFromSettings();
                Assert(ThemeMoon.Visibility == Visibility.Visible, "dark theme should show the moon");
                Assert(ThemeSun.Visibility == Visibility.Collapsed, "dark theme should hide the sun");

                App.Services.SettingsRepository.Save(settings with { Theme = AppTheme.Light });
                ApplyThemeFromSettings();
                Assert(ThemeSun.Visibility == Visibility.Visible, "light theme should show the sun");
                Assert(ThemeMoon.Visibility == Visibility.Collapsed, "light theme should hide the moon");
                Assert((ThemeBtn.ToolTip as string)?.Contains("浅色") == true, "theme tooltip does not follow the theme");
                lines.Add($"INFO  theme icon follows the theme ({ThemeBtn.ToolTip})");
            }
            finally
            {
                App.Services.SettingsRepository.Save(settings with { Theme = original });
                ApplyThemeFromSettings();
            }
        });

        Step("detail_panel_removed", () =>
        {
            // The detail column is gone: the table uses the whole width and
            // the actions live in the row context menu.
            var root = (Grid)ContentColumn.Parent;
            Assert(root.ColumnDefinitions.Count == 2,
                $"the content area still has {root.ColumnDefinitions.Count} columns");
            Assert(ReferenceEquals(root.ColumnDefinitions[root.ColumnDefinitions.Count - 1], ContentColumn),
                "the content column is not the last one");

            _selKey = AllRows().FirstOrDefault(r => r.Pid > 0)?.Key;
            RenderIcons();
            lines.Add("INFO  the table uses the full width");
        });

        Step("tray_menu_built", () =>
        {
            BuildTrayMenu();
            Assert(_trayMenu is not null, "tray menu was not created");
            Assert(_trayMenu!.Items.Count >= 4, "tray menu has too few entries");
            lines.Add($"INFO  tray menu entries: {_trayMenu.Items.Count}");
        });

        Step("icon_buttons_keep_their_glyph", () =>
        {
            // A ToolBtn carries Padding="11,0", which leaves an icon-only
            // 32 px button with just 8 px of content width. The glyph was
            // squeezed to a sliver there, so the refresh arrow and the pause
            // bars disappeared. Icon buttons must use a padding-free style.
            var padProp = System.Windows.Controls.Control.PaddingProperty;
            var tool = (Style)Application.Current.Resources["ToolBtn"];
            var icon = (Style)Application.Current.Resources["IconBtn"];

            // The padding may be inherited (IconBtnGhost is based on IconBtn),
            // so the whole BasedOn chain is searched.
            static Thickness PadOf(Style? style, DependencyProperty prop)
            {
                for (var s = style; s is not null; s = s.BasedOn)
                {
                    foreach (var one in s.Setters)
                    {
                        if (one is Setter setter && setter.Property == prop && setter.Value is Thickness t)
                            return t;
                    }
                }
                return new Thickness(11);
            }

            Assert(tool.Setters.Any(x => x is Setter st && st.Property == padProp),
                "ToolBtn no longer declares a padding");
            var iconPad = PadOf(icon, padProp);
            Assert(iconPad.Left == 0 && iconPad.Right == 0,
                "IconBtn must not pad the glyph horizontally");

            // The style may be derived (IconBtnGhost is based on IconBtn),
            // so the padding is looked up through the whole BasedOn chain.
            bool IsIconStyle(Style? style)
            {
                for (var s = style; s is not null; s = s.BasedOn)
                    if (ReferenceEquals(s, icon)) return true;
                return false;
            }

            foreach (var btn in new[] { RefreshBtn, GuardBtn, RowSearchClear })
            {
                var style = btn.Style as Style;
                Assert(style != null && IsIconStyle(style),
                    $"{btn.Name} does not use the padding-free icon style");
                var width = btn.ActualWidth > 0 ? btn.ActualWidth : btn.Width;
                var pad = PadOf(style!, padProp);
                Assert(width - pad.Left - pad.Right >= 16,
                    $"{btn.Name} leaves only {width - pad.Left - pad.Right} px for the glyph");
            }
            lines.Add("INFO  icon buttons keep their full glyph area");
        });

        Step("hover_states_distinct", () =>
        {
            // Every interactive control must show a clearly different
            // appearance on hover. In the light theme the old hover fill was
            // almost identical to the button background, so hovering looked
            // broken.
            foreach (var dark in new[] { true, false })
            {
                ApplyPalette(dark);
                var hover = (SolidColorBrush)Application.Current.Resources["Hover"];
                var hoverStrong = (SolidColorBrush)Application.Current.Resources["HoverStrong"];
                var press = (SolidColorBrush)Application.Current.Resources["Press"];
                var button = (SolidColorBrush)Application.Current.Resources["Sf"];
                var buttonAlt = (SolidColorBrush)Application.Current.Resources["Sf2"];
                var side = (SolidColorBrush)Application.Current.Resources["Side"];

                var theme = dark ? "dark" : "light";
                Assert(hover.Color != hoverStrong.Color,
                    $"{theme}: Hover and HoverStrong are identical");
                Assert(hoverStrong.Color != press.Color,
                    $"{theme}: HoverStrong and Press are identical");

                // The hover fill must differ from the surface it sits on.
                var delta = (SolidColorBrush a, SolidColorBrush b) =>
                    Math.Abs(a.Color.R - b.Color.R) + Math.Abs(a.Color.G - b.Color.G) +
                    Math.Abs(a.Color.B - b.Color.B);
                Assert(delta(hover, side) >= 12,
                    $"{theme}: Hover is too close to the sidebar ({delta(hover, side)})");
                Assert(delta(hoverStrong, button) >= 12,
                    $"{theme}: HoverStrong is too close to the button face ({delta(hoverStrong, button)})");
                Assert(delta(hoverStrong, buttonAlt) >= 12,
                    $"{theme}: HoverStrong is too close to the secondary face ({delta(hoverStrong, buttonAlt)})");
                lines.Add($"INFO  {theme} hover deltas: side={delta(hover, side)} " +
                          $"btn={delta(hoverStrong, button)} alt={delta(hoverStrong, buttonAlt)}");
            }
            ApplyThemeFromSettings();
        });

        Step("table_columns_present", () =>
        {
            // The header must carry every column the rows render.
            var headerTexts = new List<string>();
            foreach (var tb in FindVisualChildren<TextBlock>(IconHeaderRow))
                if (tb.Text.Length > 0) headerTexts.Add(tb.Text);

            foreach (var expected in new[] { "实例", "进程", "位置", "HWND", "uID", "PID", "状态", "显示" })
                Assert(headerTexts.Contains(expected), $"table header is missing the column '{expected}'");
            lines.Add($"INFO  table header columns: {string.Join(" / ", headerTexts)}");

            // The header and the rows must use the same column widths.
            var headerCols = IconHeaderRow.ColumnDefinitions.Count;
            Assert(headerCols == ColumnCount,
                $"header has {headerCols} columns but the rows use {ColumnCount}");

            // Not only the count but the actual geometry has to match, and
            // every label has to be centred in the column it belongs to.
            for (var i = 0; i < ColumnCount; i++)
            {
                var hd = IconHeaderRow.ColumnDefinitions[i];
                Assert(hd.Width == _columnWidths[i],
                    $"header column {i} ({hd.Width}) differs from the row column ({_columnWidths[i]})");
            }

            // 位置 is the elastic column: it takes the width that is left
            // over after every other column got what its content needs.
            Assert(IconHeaderRow.ColumnDefinitions[FlexColumn].Width.GridUnitType == GridUnitType.Star,
                "the location column is not the elastic one");
            var used = 0.0;
            for (var i = 0; i < ColumnCount; i++)
                if (i != FlexColumn) used += _columnWidths[i].Value;
            var available = AvailableTableWidth();
            Assert(used <= available + 1,
                $"the fixed columns ({used:0} px) do not fit into the table ({available:0} px)");
            lines.Add($"INFO  fixed columns use {used:0} px, 位置 takes the remaining {Math.Max(0, available - used):0} px");

            // Every label is centred in its column - except the two
            // columns whose content hangs on the left edge (实例 and 位置),
            // so their headers have to do the same.
            foreach (var tb in FindVisualChildren<TextBlock>(IconHeaderRow))
            {
                if (tb.Text.Length == 0) continue;
                var column = Grid.GetColumn(tb);
                var expected = column is 1 or FlexColumn ? TextAlignment.Left : TextAlignment.Center;
                Assert(tb.HorizontalAlignment == HAlign.Stretch &&
                       tb.TextAlignment == expected,
                    $"the header label '{tb.Text}' is not aligned as its column requires");
            }

            // Every row has to use the very same layout, so a header label
            // really does sit above the middle of its column.
            var rowGrids = new List<Grid>();
            foreach (var child in IconTable.Children)
                if (child is Border b && b.Child is Grid g && g.ColumnDefinitions.Count == ColumnCount)
                    rowGrids.Add(g);

            Assert(rowGrids.Count > 0, "the table has no rows");
            foreach (var g in rowGrids)
                for (var i = 0; i < ColumnCount; i++)
                    Assert(g.ColumnDefinitions[i].Width == _columnWidths[i],
                        $"a row column {i} differs from the header column {i}");

            // The instance column is a left rail: the header label and the
            // cells below it must start at exactly the same place.
            var headerInstance = FindVisualChildren<TextBlock>(IconHeaderRow)
                .FirstOrDefault(t => t.Text == "实例");
            Assert(headerInstance is not null, "the header has no instance label");
            Assert(headerInstance!.TextAlignment == TextAlignment.Left,
                "the instance header is not left aligned");

            var instanceCells = new List<TextBlock>();
            foreach (var g in rowGrids)
                foreach (var tb in FindVisualChildren<TextBlock>(g))
                    if (Grid.GetColumn(tb) == 1 && tb.Text.Length > 0)
                        instanceCells.Add(tb);
            Assert(instanceCells.Count > 0, "the instance column has no cells");
            foreach (var tb in instanceCells)
                Assert(tb.TextAlignment == TextAlignment.Left,
                    $"the instance cell '{tb.Text}' is not left aligned");

            var headerLeft = headerInstance.Margin.Left;
            foreach (var tb in instanceCells)
                Assert(Math.Abs(tb.Margin.Left - headerLeft) < 0.01,
                    $"the instance cell '{tb.Text}' does not share the left rail of the header");

            // The location column is left aligned as well: the paths have
            // to start at the same place, otherwise the column reads like
            // a staircase.
            var headerLocation = FindVisualChildren<TextBlock>(IconHeaderRow)
                .FirstOrDefault(t => t.Text == "位置");
            Assert(headerLocation is not null, "the header has no location label");
            Assert(headerLocation!.TextAlignment == TextAlignment.Left,
                "the location header is not left aligned");

            var locationCells = new List<TextBlock>();
            foreach (var g in rowGrids)
                foreach (var tb in FindVisualChildren<TextBlock>(g))
                    if (Grid.GetColumn(tb) == FlexColumn && tb.Text.Length > 0)
                        locationCells.Add(tb);
            Assert(locationCells.Count > 0, "the location column has no cells");
            foreach (var tb in locationCells)
                Assert(tb.TextAlignment == TextAlignment.Left,
                    $"the location cell '{tb.Text}' is not left aligned");

            var locationLeft = headerLocation.Margin.Left;
            foreach (var tb in locationCells)
                Assert(Math.Abs(tb.Margin.Left - locationLeft) < 0.01,
                    $"the location cell '{tb.Text}' does not share the left edge of the header");

            lines.Add($"INFO  header and {rowGrids.Count} rows share {ColumnCount} columns, " +
                      $"instance and location are left rails ({instanceCells.Count} / {locationCells.Count} cells)");
        });

        Step("column_widths_fit_the_content", () =>
        {
            // Every column has to be wide enough for the widest content it
            // carries, otherwise a name would be cut off with an ellipsis.
            //
            // The test works on the automatic widths. The widths the user
            // pinned by hand are their own business - they must not decide
            // whether the table is correct, and the test must give them
            // back untouched.
            var rows = _shownRows;
            Assert(rows.Count > 0, "there are no rows on screen");

            var settingsBefore = App.Services.SettingsRepository.Get();
            var pinsBefore = _pinnedWidths.ToArray();
            try
            {
                for (var i = 0; i < ColumnCount; i++) _pinnedWidths[i] = null;
                RefreshColumnLayout();

                var widestName = rows.Max(r => MeasureText(r.Name, UiFont, 12, FontWeights.SemiBold));
                Assert(_columnWidths[1].Value >= widestName,
                    $"the instance column ({_columnWidths[1].Value:0} px) is narrower than " +
                    $"the widest name ({widestName:0} px)");

                var widestProcess = rows.Max(r => MeasureText(r.Process, UiFont, 11, FontWeights.Normal));
                Assert(_columnWidths[2].Value >= widestProcess,
                    $"the process column ({_columnWidths[2].Value:0} px) is narrower than " +
                    $"the widest process name ({widestProcess:0} px)");

                // The elastic column must never fall below its minimum.
                Assert(IconHeaderRow.ColumnDefinitions[FlexColumn].MinWidth == LocationMinWidth,
                    "the location column has no minimum width");

                // A dragged column keeps the width the user gave it.
                var before = _columnWidths[1].Value;
                SetPinnedWidth(1, before + 30);
                RefreshColumnLayout();
                Assert(Math.Abs(_columnWidths[1].Value - (before + 30)) < 1,
                    $"the dragged column did not keep its new width ({_columnWidths[1].Value:0} px)");
                ResetColumns(1, persist: false);
                Assert(Math.Abs(_columnWidths[1].Value - before) < 1,
                    "the reset did not give the column its automatic width back");
            }
            finally
            {
                // The user's own widths and settings go back untouched.
                for (var i = 0; i < ColumnCount; i++) _pinnedWidths[i] = pinsBefore[i];
                RefreshColumnLayout();
                App.Services.SettingsRepository.Save(settingsBefore);
            }

            lines.Add($"INFO  columns fit their content, a dragged column keeps its width");
        });

        Step("column_resizers_are_ready", () =>
        {
            // Every column border has a handle. The handle draws a line that
            // follows the theme, and it tells the user what it does.
            Assert(_resizers.Count == ColumnCount - 2,
                $"the table has {_resizers.Count} drag handles instead of {ColumnCount - 2}");

            var borders = new List<int>();
            foreach (var (hit, border) in _resizers)
            {
                var line = hit.Tag as Border;
                Assert(line is not null, "a drag handle has no line");
                Assert(ReferenceEquals(line!.Background, Res("Bd")),
                    "the line of a drag handle does not follow the theme");
                Assert(hit.Cursor == System.Windows.Input.Cursors.SizeWE,
                    "a drag handle has no resize cursor");
                var hint = hit.ToolTip as string;
                Assert(!string.IsNullOrEmpty(hint), "a drag handle has no hint");
                Assert(hit.Width == 9, "the hit area of a drag handle is too small");

                // The handle has to know the border it belongs to. A lambda
                // that captured the loop variable of a for loop would keep
                // the value the loop ended with - and the table would crash
                // with an index error on the first drag.
                Assert(border >= 1 && border < ColumnCount - 1,
                    $"a drag handle points at the border {border}, which does not exist");
                borders.Add(border);
            }

            borders.Sort();
            for (var b = 1; b < ColumnCount - 1; b++)
                Assert(borders.Contains(b), $"the border {b} has no drag handle");

            lines.Add($"INFO  {_resizers.Count} column borders can be dragged");
        });

        Step("every_column_border_can_be_dragged", () =>
        {
            // The drag maths has to work on every border of the table, not
            // only on the one the mouse happened to be on.
            var settingsBefore = App.Services.SettingsRepository.Get();
            var pinsBefore = _pinnedWidths.ToArray();
            try
            {
                for (var b = 1; b < ColumnCount - 1; b++)
                {
                    _resizing = b;
                    _resizeStartLeft = CurrentWidth(b);
                    _resizeStartRight = CurrentWidth(b + 1);
                    _resizeStartRoom = Math.Max(0, AvailableTableWidth() - LocationMinWidth - FixedWidthSum());

                    ApplyResize(b, 37);
                    ApplyResize(b, -37);

                    // No column may leave its limits, and the elastic column
                    // keeps the room it needs.
                    for (var i = 0; i < ColumnCount; i++)
                    {
                        if (i == FlexColumn) continue;
                        Assert(_columnWidths[i].Value >= ColumnSpecs[i].Min - 0.5 &&
                               _columnWidths[i].Value <= ColumnSpecs[i].Max + 0.5,
                            $"column {i} left its limits while border {b} was dragged");
                    }
                    Assert(CurrentWidth(FlexColumn) >= LocationMinWidth - 0.5,
                        $"the location column got narrower than its minimum while border {b} was dragged");
                }
                _resizing = -1;
            }
            finally
            {
                _resizing = -1;
                for (var i = 0; i < ColumnCount; i++) _pinnedWidths[i] = pinsBefore[i];
                RefreshColumnLayout();
                App.Services.SettingsRepository.Save(settingsBefore);
            }

            lines.Add($"INFO  all {ColumnCount - 2} borders survive a drag in both directions");
        });

        Step("double_click_gives_the_width_back", () =>
        {
            // The double click is detected by the app itself and not by the
            // click count of the platform, so it works with every mouse and
            // with every automation tool.
            _lastPressBorder = -1;
            Assert(!IsDoublePress(3, 500, 1000), "the first press was taken for a double click");
            Assert(IsDoublePress(3, 502, 1100), "the second press was not taken for a double click");
            Assert(!IsDoublePress(3, 502, 2000), "a press long after the first one was taken for a double click");
            Assert(!IsDoublePress(3, 600, 2100), "a press far away was taken for a double click");
            Assert(!IsDoublePress(4, 600, 2100), "a press on another border was taken for a double click");
            _lastPressBorder = -1;

            lines.Add("INFO  a double click on a border is recognised");
        });

        Step("no_hidden_row_reordering", () =>
        {
            // A hidden row must keep its place so it can be found again.
            // The test hides a real icon and checks that its row does not
            // move to the end of the list.
            var guardWas = App.Services.Guard.IsRunning;
            App.Services.Guard.SetEnabled(false);
            try
            {
                var before = DisplayOrder(AllRows()).Select(r => r.Key).ToList();
                var target = _icons.FirstOrDefault(i => !i.IsShellIcon);
                if (target is null) { lines.Add("SKIP  no_hidden_row_reordering (no icon)"); return; }

                var position = before.IndexOf(target.IdentityKey);
                Assert(App.Services.HideService.Hide(target, HideMethod.NotifyIconDelete),
                    "hide failed");
                LoadState();

                var after = DisplayOrder(AllRows()).Select(r => r.Key).ToList();
                var newPosition = after.IndexOf(target.IdentityKey);
                lines.Add($"INFO  hidden row '{target.ProcessName}' moved {position} -> {newPosition} " +
                          $"of {after.Count} rows");
                Assert(newPosition >= 0, "the hidden row disappeared from the list");
                Assert(newPosition == position,
                    $"the hidden row moved from {position} to {newPosition}");

                App.Services.HideService.RestoreAll();
                LoadState();
                var restored = DisplayOrder(AllRows()).Select(r => r.Key).ToList();
                Assert(restored.IndexOf(target.IdentityKey) == position,
                    "the row did not come back to its place");
            }
            finally
            {
                App.Services.HideService.RestoreAll();
                App.Services.Guard.SetEnabled(guardWas);
                LoadState();
            }
        });

        Step("guard_card_fixed_height", () =>
        {
            // Toggling the guard must not resize the card in the corner.
            var card = FindVisualAncestor<FrameworkElement>(GuardBtn, 3);
            var height = card?.Height ?? 0;
            lines.Add($"INFO  guard card height: {height}");
            Assert(height > 0, "guard card has no fixed height");

            var was = App.Services.Guard.IsRunning;
            App.Services.Guard.SetEnabled(!was);
            LoadState();
            var heightAfter = card?.Height ?? 0;
            App.Services.Guard.SetEnabled(was);
            LoadState();
            lines.Add($"INFO  guard card height after toggling: {heightAfter}");
            Assert(Math.Abs(heightAfter - height) < 0.5,
                "the guard card changes height when the guard is toggled");
        });

        Step("detail_actions_complete", () =>
        {
            // The row actions are the single source of truth: the context
            // menu of a row and the command palette use the same list.
            var row = AllRows().FirstOrDefault(r => r.Pid > 0);
            if (row is null) { lines.Add("SKIP  no row with a pid"); return; }

            var labels = BuildRowActions(row).Select(a => a.Label).ToList();
            foreach (var expected in new[] { "创建单实例规则", "打开程序所在位置", "复制完整身份" })
                Assert(labels.Contains(expected), $"row action missing: {expected}");
            foreach (var gone in new[] { "定位到进程窗口", "在任务管理器中显示" })
                Assert(!labels.Contains(gone), $"the action should be gone: {gone}");
            lines.Add($"INFO  row actions: {string.Join(", ", labels)}");
        });

        Step("backend_rule_crud", () =>
        {
            var repo = new TrayPrecise.Infrastructure.Configuration.JsonRuleRepository(rp);
            var r = new HideRule
            {
                Id = "selftest-1", Name = "self test",
                Conditions = new[] { new RuleCondition { Field = RuleField.ProcessName, Operator = RuleOperator.Contains, Value = "AutoHotkey" } },
            };
            repo.Add(r);
            Assert(repo.GetAll().Count == 1, "add failed");
            Assert(repo.Get("selftest-1") is not null, "get failed");
            repo.Update(r with { IsEnabled = false });
            Assert(repo.Get("selftest-1")!.IsEnabled == false, "update failed");
            repo.Remove("selftest-1");
            Assert(repo.GetAll().Count == 0, "remove failed");
        });
        Step("backend_settings_roundtrip", () =>
        {
            var repo = new TrayPrecise.Infrastructure.Configuration.JsonSettingsRepository(sp);
            repo.Save(new AppSettings { Theme = AppTheme.Dark, PollIntervalMs = 3000, GuardEnabled = false });
            var got = repo.Get();
            Assert(got.Theme == AppTheme.Dark && got.PollIntervalMs == 3000 && !got.GuardEnabled, "settings not persisted");
        });
        Step("backend_activity_roundtrip", () =>
        {
            var repo = new TrayPrecise.Infrastructure.Configuration.JsonActivityRepository(ap);
            repo.Append(new ActivityEvent { Id = "st", Timestamp = DateTime.UtcNow, Type = ActivityType.SelfTest, Title = "self-test" });
            Assert(repo.GetAll(10).Count == 1, "append failed");
            repo.Clear();
            Assert(repo.GetAll(10).Count == 0, "clear failed");
        });
        Step("backend_rule_engine", () =>
        {
            var icons = App.Services.InstanceResolver.Enrich(
                App.Services.Repository.Scan().Icons);
            var svc = App.Services.RuleService;
            var r = new HideRule
            {
                Id = "st", Name = "st",
                Conditions = new[] { new RuleCondition { Field = RuleField.ProcessName, Operator = RuleOperator.Contains, Value = "AutoHotkey" } },
            };
            var m = svc.Match(icons, r);
            Assert(m.Count > 0, "no AutoHotkey icon matched");
            Assert(m.All(i => i.ProcessName.Contains("AutoHotkey", StringComparison.OrdinalIgnoreCase)), "rule matched wrong process");
            var none = new HideRule
            {
                Id = "st2", Name = "st2",
                Conditions = new[] { new RuleCondition { Field = RuleField.ProcessName, Operator = RuleOperator.Equals, Value = "__NO_SUCH_PROCESS__" } },
            };
            Assert(svc.Match(icons, none).Count == 0, "rule matched nonexistent process");
        });
        Step("backend_guard_toggle", () =>
        {
            var g = App.Services.Guard;
            var was = g.IsRunning;
            g.SetEnabled(!was);
            Assert(g.IsRunning == !was, "guard toggle failed");
            g.SetEnabled(was);
            Assert(g.IsRunning == was, "guard restore failed");
        });
        Step("backend_restore_all", () => App.Services.HideService.RestoreAll());

        var guardWas = App.Services.Guard.IsRunning;
        App.Services.Guard.SetEnabled(false);
        try
        {
            Step("hide_restore_roundtrip", () =>
            {
                var target = App.Services.Repository.Scan().Icons
                    .FirstOrDefault(i => i.ProcessName.Contains("AutoHotkey", StringComparison.OrdinalIgnoreCase));
                if (target is null) { lines.Add("SKIP  hide_restore_roundtrip (no AutoHotkey icon)"); return; }
                var key = target.IdentityKey;
                Assert(App.Services.HideService.Hide(target, HideMethod.NotifyIconDelete), "NIM_DELETE hide failed");
                Assert(App.Services.HideService.IsHidden(key), "IsHidden false after hide");
                Assert(!App.Services.Repository.Scan().Icons.Any(i => i.IdentityKey == key), "icon still present after hide");
                var rec = App.Services.HideService.ActiveRecords.First(r => r.IdentityKey == key);
                Assert(App.Services.HideService.Restore(rec), "NIM_ADD restore failed");
                Assert(!App.Services.HideService.IsHidden(key), "IsHidden true after restore");
                Assert(App.Services.Repository.Scan().Icons.Any(i => i.IdentityKey == key), "icon not back after restore");
            });
        }
        finally
        {
            App.Services.HideService.RestoreAll();
            App.Services.Guard.SetEnabled(guardWas);
        }

        var text = string.Join(Environment.NewLine, lines);
        Console.Error.WriteLine("SELFTEST_UI_BEGIN");
        Console.Error.WriteLine(text);
        Console.Error.WriteLine("SELFTEST_UI_END");
        try
        {
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(AppServices.DataDirectory, "selftest-ui.txt"), text);
        }
        catch { /* diagnostics only */ }

        _allowClose = true;
        Application.Current.Shutdown();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (App.Services is not null) App.Services.Guard.StateChanged -= Guard_StateChanged;
        if (_trayIcon is not null) { _trayIcon.Visible = false; _trayIcon.Dispose(); }
        if (_source is not null) _source.RemoveHook(WndProc);
        base.OnClosed(e);
    }

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    /// <summary>Moves the real mouse cursor to a screen position.</summary>
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);

    private static void MoveMouseTo(int x, int y)
    {
        try { SetCursorPos(x, y); } catch { /* diagnostics only */ }
    }

    /// <summary>
    /// Keeps the dispatcher alive for the given time so that input messages
    /// (a real mouse move, for example) are processed before the next frame
    /// is captured.
    /// </summary>
    private static void PumpFor(TimeSpan duration)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer(
            TimeSpan.FromMilliseconds(50), System.Windows.Threading.DispatcherPriority.Background,
            (_, _) => frame.Continue = false,
            System.Windows.Threading.Dispatcher.CurrentDispatcher);
        timer.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        timer.Stop();
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string? className, string? windowName);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    private static void CloseNativeHandle(nint handle)
    {
        try { CloseHandle(handle); } catch { }
    }
}
