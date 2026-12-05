using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using StackPanel = System.Windows.Controls.StackPanel;
using Orientation = System.Windows.Controls.Orientation;
using Microsoft.Win32;
using TokenGauge.Apple;
using TokenGauge.Batteries;
using TokenGauge.Calendar;
using TokenGauge.Config;
using TokenGauge.Connectors;
using TokenGauge.Controls;
using TokenGauge.Providers;
using TokenGauge.SmartHome;
using TokenGauge.ViewModels;
using WinForms = System.Windows.Forms;

namespace TokenGauge;

public partial class MainWindow : Window
{
    const double EdgeInset = -10;         // negative = a small gap between the glass and the screen edge
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunValue = App.Name;
    const string OldRunValue = "TokenGauge"; // name before the rename
    // Polling uses each service's own interval (Tuya: 10 min, ~4,300 calls a month; the free plan allows 26,000).
    static readonly TimeSpan HomeHoverMaxAge = TimeSpan.FromMinutes(1);
    static readonly TimeSpan BatteryHoverMaxAge = TimeSpan.FromMinutes(2);
    static readonly TimeSpan AgendaPollInterval = TimeSpan.FromMinutes(10);
    static readonly TimeSpan AgendaHoverMaxAge = TimeSpan.FromMinutes(3);
    static readonly TimeSpan WeatherPollInterval = TimeSpan.FromMinutes(15);
    static readonly TimeSpan GitPollInterval = TimeSpan.FromMinutes(2);
    static readonly TimeSpan GitHoverMaxAge = TimeSpan.FromSeconds(30);
    const double CornerRadius = 8; // matches Windows 11's own rounding, which is what clips the live blur

    readonly AppOptions _opts;
    readonly MainViewModel _vm = new();
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };
    readonly DispatcherTimer _refreshTimer = new();
    readonly DispatcherTimer _tickTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    readonly DispatcherTimer _collapseTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    readonly DispatcherTimer _reloadTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    readonly DispatcherTimer _agentTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    // which app is in front: opening Claude / Codex clears the "terminou" notices of its sessions
    readonly DispatcherTimer _frontTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    uint _frontPid;
    string? _frontName;

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    string? ForegroundProcessName()
    {
        var h = GetForegroundWindow();
        if (h == IntPtr.Zero) return null;
        GetWindowThreadProcessId(h, out var pid);
        if (pid == 0) return null;
        if (pid == _frontPid) return _frontName;
        _frontPid = pid;
        try { using var p = System.Diagnostics.Process.GetProcessById((int)pid); _frontName = p.ProcessName; }
        catch (Exception) { _frontName = null; }
        return _frontName;
    }

    AppConfig _cfg;
    bool _cfgWritable = true;
    DateTime _ignoreConfigUntil;
    FileSystemWatcher? _watcher;
    WinForms.NotifyIcon? _tray;
    Notify.Notifier? _notifier;
    Notify.INotificationSink? _sink;
    readonly DispatcherTimer _notifyTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    WinForms.ContextMenuStrip? _menu;
    WinForms.ToolStripMenuItem? _miPin, _miTop, _miStartup, _miAcConnect, _miAppleConnect, _miAppleDisconnect;
    ConnectWindow? _connectWindow;
    ConnectAppleWindow? _appleWindow;
    ConnectCalendarWindow? _calendarWindow;
    WinForms.ToolStripMenuItem? _miLock, _miAutoHide;
    readonly TranslateTransform _sheenShift = new(-1.4, 0);
    bool _liquid;
    double _anchorTop = double.NaN;
    double _anchorX = double.NaN;   // docked at the top: where the widget's center sits
    bool _refreshing;
    DateTime _lastRefresh = DateTime.MinValue;

    public MainWindow(AppOptions opts)
    {
        InitializeComponent();
        _opts = opts;

        var loaded = AppConfig.TryLoad(out var err);
        if (loaded == null)
        {
            // Never overwrite a file the user broke by hand; run on defaults until they fix it.
            _cfg = AppConfig.CreateDefault();
            _cfgWritable = false;
            if (err != null) App.LogError(new Exception("config.json inválido: " + err));
            // An empty read is usually temporary (just after sign-in): keep trying quietly for a minute.
            if (err != null && err.StartsWith(AppConfig.EmptyError, StringComparison.Ordinal)) StartConfigRetry();
        }
        else _cfg = loaded;
        if (opts.AutoHide) { _cfg.AutoHide = true; _cfgWritable = false; } // test run: never saved

        DataContext = _vm;
        SetupSections();
        SetupGlass();
        ApplySettings();
        if (_opts.Expanded) _vm.IsExpanded = true;
        BuildProviders();
        LoadHome();
        LoadBatteries();
        LoadAgenda();
        if (_opts.Demo) _vm.Dev.SetDemo();

        _refreshTimer.Tick += async (_, _) => await RefreshAllAsync();
        _tickTimer.Tick += (_, _) =>
        {
            _vm.Tick();
            _vm.Batteries.Tick();
            _vm.Agenda.Recompute();
            _ = _vm.Agenda.RefreshAsync(_http, AgendaPollInterval);
            _ = _vm.Weather.RefreshAsync(_http, WeatherPollInterval);
            _ = _vm.Home.RefreshAsync();
            _ = _vm.Batteries.RefreshAsync();
            _ = _vm.Dev.RefreshWorktreesAsync(GitPollInterval);
        };
        _agentTimer.Tick += async (_, _) => await _vm.Dev.ScanAgentsAsync();
        _frontTimer.Tick += (_, _) => _vm.Dev.NoteForeground(ForegroundProcessName());
        _collapseTimer.Tick += (_, _) =>
        {
            _collapseTimer.Stop();
            if (!_vm.Compact || Card.IsMouseOver) return;
            // parked in the gap against the screen edge: still "on" the widget, look again shortly
            if (PointerNear()) { _collapseTimer.Start(); return; }
            // "esconder na borda": fold the open panel straight into the edge, it's quicker than closing first
            if (AutoHideAllowed && _vm.IsExpanded && !_morphing) { TryHide(fromOpen: true); if (_hidden) return; }
            _vm.IsExpanded = false;
        };
        _reloadTimer.Tick += (_, _) => { _reloadTimer.Stop(); ReloadConfig(); };

        SourceInitialized += (_, _) => { HideFromAltTab(); ApplyGlass(); };
        Loaded += OnLoaded;
        SizeChanged += (_, _) => { Reanchor(); UpdateGlassRegion(); };
        Card.MouseEnter += Card_MouseEnter;
        Card.MouseLeave += Card_MouseLeave;
        Card.MouseLeftButtonDown += Card_MouseLeftButtonDown;
        Card.MouseRightButtonUp += (_, e) => { ShowMenu(); e.Handled = true; };
        BatteryReceiver.Shared.Changed += OnBatteryReceived;
        Closed += (_, _) => { _tray?.Dispose(); _watcher?.Dispose(); BatteryReceiver.Shared.Dispose(); };
    }

    // ── lifecycle ────────────────────────────────────────────────────────────

    async void OnLoaded(object sender, RoutedEventArgs e)
    {
        var wa = GetWorkArea();
        _anchorTop = _cfg.Top ?? wa.Top + wa.Height * 0.28;
        _anchorX = _cfg.CenterX ?? double.NaN;
        Reanchor();

        if (_opts.SnapshotPath != null)
        {
            await RefreshAllAsync();
            FadeCard(1);
            await Task.Delay(1400); // let the ring animations finish
            if (_opts.ConnectApple)
            {
                var w = new ConnectAppleWindow(null, new System.Collections.Generic.List<string>(), (_, _, _) => { });
                w.ShowDemo();
                w.Show();
                await Task.Delay(800);
                SaveSnapshot((FrameworkElement)w.Content, _opts.SnapshotPath);
            }
            else if (_opts.SettingsPage != null)
            {
                var w = new SettingsWindow(this, _opts.SettingsPage.Length > 0 ? _opts.SettingsPage : null);
                w.Show();
                await Task.Delay(900);
                SaveSnapshot((FrameworkElement)w.Content, _opts.SnapshotPath);
            }
            else if (_opts.AddAi)
            {
                var w = new AddAiWindow(null, SecretStore.Default, _http, _ => { });
                w.ShowDemo();
                w.Show();
                await Task.Delay(900);
                SaveSnapshot((FrameworkElement)w.Content, _opts.SnapshotPath);
            }
            else if (_opts.Connect)
            {
                var w = new ConnectWindow(ConnectorRegistry.Get("tuya")!, null, SecretStore.Default, _http, _ => { });
                w.ShowDemo();
                w.Show();
                await Task.Delay(800);
                SaveSnapshot((FrameworkElement)w.Content, _opts.SnapshotPath);
            }
            else SaveSnapshot((FrameworkElement)Content, _opts.SnapshotPath);
            Application.Current.Shutdown();
            return;
        }

        SetupTray();
        SetupWatcher();
        if (!_opts.Demo) SetupNotifier();
        if (_opts.SettingsPage != null) OpenSettings(_opts.SettingsPage.Length > 0 ? _opts.SettingsPage : null);
        else if (_cfg.FirstRun && !_opts.Demo) OpenSettings("inicio");
        MigrateStartup();
        _tickTimer.Start();
        _refreshTimer.Start();
        _agentTimer.Start();
        _frontTimer.Start();
        _ = _vm.Dev.ScanAgentsAsync();
        _ = _vm.Dev.RefreshWorktreesAsync(TimeSpan.Zero);
        _ = _vm.Home.RefreshAsync(TimeSpan.Zero);
        _ = _vm.Batteries.RefreshAsync(TimeSpan.Zero);
        _ = _vm.Agenda.RefreshAsync(_http, TimeSpan.Zero);
        _ = _vm.Weather.RefreshAsync(_http, TimeSpan.Zero);
        SetupAutoHide();
        await RefreshAllAsync();
    }

    void ApplySettings()
    {
        Topmost = _cfg.AlwaysOnTop;
        _vm.Compact = _cfg.Compact;
        _vm.IsExpanded = !_cfg.Compact;
        SetDock(_cfg.Dock);
        _vm.HoverLocked = _cfg.HoverLock;
        _vm.Layout = (_cfg.Layout ?? "orbit").ToLowerInvariant();
        _vm.Dense = string.Equals(_cfg.Style?.Density, "compact", StringComparison.OrdinalIgnoreCase);
        Palette.Monochrome = string.Equals(_cfg.Style?.Color, "mono", StringComparison.OrdinalIgnoreCase);
        if (_opts.Layout != null) _vm.Layout = _opts.Layout;
        if (_opts.Mono) Palette.Monochrome = true;
        if (_opts.Dense) _vm.Dense = true;
        if (!_opts.Demo) _vm.Weather.Configure(_cfg.Weather);
        if (!_opts.Demo) _vm.Dev.Configure(_cfg.Dev);
        ApplySectionOrder();
        if (IsLoaded || new WindowInteropHelper(this).Handle != IntPtr.Zero) ApplyGlass();
        _refreshTimer.Interval = TimeSpan.FromSeconds(Math.Max(60, _cfg.RefreshSeconds));
    }

    void BuildProviders()
    {
        _vm.Providers.Clear();
        var providers = _opts.Demo ? ProviderFactory.Demo() : UsageProviders();
        foreach (var p in providers)
        {
            var vm = new ProviderViewModel(p);
            if (!_opts.Demo) vm.ApplyCached(UsageCache.Get(p.Name)); // last numbers right away, even after a restart
            _vm.Providers.Add(vm);
        }
        SecLimits.Visibility = _vm.Providers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    async Task RefreshAllAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        _vm.IsBusy = true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var jobs = _vm.Providers.ToList().Select(async p =>
            {
                var now = DateTimeOffset.Now;
                // Respect a pause the service asked for, and never ask one service too often.
                if (p.CooldownUntil is { } until && until > now) { p.ApplyCooldown(until); return; }
                if (p.HasData && p.FetchedAt is { } last && now - last < p.Provider.MinInterval) return;
                try
                {
                    // Providers do file IO; keep it off the UI thread.
                    var snap = await Task.Run(() => p.Provider.FetchAsync(_http, cts.Token));
                    p.Apply(snap);
                    p.FetchedAt = now;
                    p.CooldownUntil = null;
                    if (!_opts.Demo)
                    {
                        UsageCache.StoreSuccess(p.Name, snap, now);
                        UsageHistory.Default.Record(p.Name, snap, now);
                    }
                }
                catch (RateLimitedException ex)
                {
                    var wait = _opts.Demo ? now.AddMinutes(10) : UsageCache.StoreRateLimited(p.Name, ex.RetryAfter, now);
                    p.ApplyCooldown(wait);
                }
                catch (ProviderException ex) { p.ApplyError(ex.Message); }
                catch (HttpRequestException ex) { p.ApplyError(ex.StatusCode is { } c ? $"Erro HTTP {(int)c}" : "Sem conexão"); }
                catch (OperationCanceledException) { p.ApplyError("Tempo esgotado"); }
                catch (Exception ex) { p.ApplyError("Erro: " + ex.Message); App.LogError(ex); }
            });
            await Task.WhenAll(jobs);
            _lastRefresh = DateTime.Now;
            _vm.LastRefresh = DateTimeOffset.Now;
            _vm.Tick();
            UpdateTrayText();
        }
        finally
        {
            _refreshing = false;
            _vm.IsBusy = false;
        }
    }

    // ── hover / drag / docking ──────────────────────────────────────────────

    void Card_MouseEnter(object sender, MouseEventArgs e)
    {
        _collapseTimer.Stop();
        _hideTimer.Stop();
        // hidden at the edge: slide back in first, then behave as a normal hover
        if (_hidden) { RequestReveal(() => { if (Card.IsMouseOver) OnHover(); }); return; }
        OnHover();
    }

    void OnHover()
    {
        GlowRim(true);
        _ = _vm.Dev.RefreshWorktreesAsync(GitHoverMaxAge);
        _ = _vm.Dev.ScanAgentsAsync();
        _ = _vm.Home.RefreshAsync(HomeHoverMaxAge);
        _ = _vm.Batteries.RefreshAsync(BatteryHoverMaxAge);
        _ = _vm.Agenda.RefreshAsync(_http, AgendaHoverMaxAge);
        if (_vm.Compact && !_vm.IsExpanded)
        {
            if (_cfg.HoverLock) { Breathe(true); return; } // locked: only a gentle lift, no opening
            Expand();
        }
    }

    void Expand()
    {
        _vm.IsExpanded = true;
        if ((DateTime.Now - _lastRefresh).TotalSeconds > 90) _ = RefreshAllAsync();
    }

    void Card_MouseLeave(object sender, MouseEventArgs e)
    {
        GlowRim(false);
        Breathe(false);
        _collapseTimer.Interval = TimeSpan.FromMilliseconds(AutoHideAllowed ? 250 : 450);
        _collapseTimer.Start();
        ScheduleHide();
    }

    void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { TogglePin(); return; }

        double startLeft = Left, startTop = Top;
        try { DragMove(); }
        catch (InvalidOperationException) { return; }

        if (Math.Abs(Left - startLeft) < 2 && Math.Abs(Top - startTop) < 2)
        {
            // A click, not a drag: while locked, this is how the details open.
            if (_cfg.HoverLock && _vm.Compact && !_vm.IsExpanded) { Breathe(false); Expand(); }
            return;
        }

        // the nearest edge wins: left, right or top
        var wa = GetWorkArea();
        double toLeft = Left - wa.Left, toRight = wa.Right - (Left + ActualWidth), toTop = Top - wa.Top;
        string dock = toTop < Math.Min(toLeft, toRight) ? "top" : toRight < toLeft ? "right" : "left";
        if (dock == "top") _anchorX = Left + ActualWidth / 2;
        else _anchorTop = Top;
        SetDock(dock);
        Dispatcher.BeginInvoke(() => Reanchor(animate: true), DispatcherPriority.Loaded);

        _cfg.Dock = dock;
        if (dock == "top") _cfg.CenterX = Math.Round(_anchorX);
        else _cfg.Top = Math.Round(_anchorTop);
        SaveConfig();
    }

    void Reanchor(bool animate = false)
    {
        if (ActualWidth <= 0 || _morphing || _sliding || _hidden) return; // while morphing or folded at the edge, that code places the window
        var o = DockedOrigin(ActualWidth, ActualHeight);
        Slide(LeftProperty, Left, o.X, animate);
        Slide(TopProperty, Top, o.Y, animate);
    }

    void Slide(DependencyProperty prop, double from, double to, bool animate)
    {
        BeginAnimation(prop, null);
        SetValue(prop, to);
        if (animate && Math.Abs(from - to) > 1)
            BeginAnimation(prop, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            });
    }

    /// <summary>Where a window of <paramref name="w"/>×<paramref name="h"/> sits for the current dock:
    /// against the left or right edge at the saved height, or against the top edge centered on the saved spot.</summary>
    Point DockedOrigin(double w, double h)
    {
        var wa = GetWorkArea();
        if (_vm.DockTop)
        {
            if (double.IsNaN(_anchorX)) _anchorX = wa.Left + wa.Width / 2;
            double x = Math.Clamp(_anchorX - w / 2, wa.Left + 8, Math.Max(wa.Left + 8, wa.Right - w - 8));
            return new Point(x, wa.Top - EdgeInset);
        }
        if (double.IsNaN(_anchorTop)) _anchorTop = wa.Top + wa.Height * 0.28;
        double left = _vm.DockRight ? wa.Right - w + EdgeInset : wa.Left - EdgeInset;
        double top = Math.Max(wa.Top - EdgeInset, Math.Min(_anchorTop, wa.Bottom - h + EdgeInset));
        return new Point(left, top);
    }

    /// <summary>"right", "left" or "top". At the top the closed rings line up in a row.</summary>
    void SetDock(string? dock)
    {
        var d = (dock ?? "right").ToLowerInvariant();
        _vm.DockTop = d == "top";
        _vm.DockRight = d != "left";
        ApplyFlow();
        ApplyGrip();
    }

    System.Windows.Controls.ItemsPanelTemplate? _columnPanel;
    static readonly System.Windows.Controls.ItemsPanelTemplate RowPanel = MakeRowPanel();
    static System.Windows.Controls.ItemsPanelTemplate MakeRowPanel()
    {
        var f = new FrameworkElementFactory(typeof(StackPanel));
        f.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        return new System.Windows.Controls.ItemsPanelTemplate(f);
    }

    /// <summary>Docked at the top and closed: everything in one row. Otherwise the usual column.</summary>
    void ApplyFlow()
    {
        bool row = _vm.DockTop && !_vm.IsExpanded;
        var o = row ? Orientation.Horizontal : Orientation.Vertical;
        if (Body.Orientation == o) return;
        _columnPanel ??= LimitsList.ItemsPanel;
        Body.Orientation = o;
        foreach (var s in AllSections) if (s is StackPanel sp) sp.Orientation = o;
        foreach (var list in new[] { LimitsList, BatteriesList, HomeList }) list.ItemsPanel = row ? RowPanel : _columnPanel;
        CollapsedWeather.Margin = row ? new Thickness(2, 0, 10, 0) : new Thickness(0, 0, 0, 8);
    }

    /// <summary>The grip on the hidden tab lies along the edge: upright at the sides, flat at the top.</summary>
    void ApplyGrip()
    {
        if (_vm.DockTop)
        {
            Grip.Width = 20; Grip.Height = 4;
            Grip.HorizontalAlignment = HorizontalAlignment.Center; Grip.VerticalAlignment = VerticalAlignment.Top;
            Grip.Margin = new Thickness(0, 6, 0, 0);
        }
        else
        {
            Grip.Width = 4; Grip.Height = 20;
            Grip.HorizontalAlignment = HorizontalAlignment.Left; Grip.VerticalAlignment = VerticalAlignment.Center;
            Grip.Margin = new Thickness(6, 0, 0, 0);
        }
    }

    Rect GetWorkArea()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var hwnd = new WindowInteropHelper(this).Handle;
        var screen = hwnd != IntPtr.Zero ? WinForms.Screen.FromHandle(hwnd) : WinForms.Screen.PrimaryScreen!;
        var wa = screen.WorkingArea;
        return new Rect(wa.Left / dpi.DpiScaleX, wa.Top / dpi.DpiScaleY, wa.Width / dpi.DpiScaleX, wa.Height / dpi.DpiScaleY);
    }

    void FadeCard(double to) =>
        Card.BeginAnimation(OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(180)));

    // ── dev ─────────────────────────────────────────────────────────────────

    void AgentDismiss_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is AgentItemViewModel item) _vm.Dev.Dismiss(item);
    }

    void AgentsClearAll_Click(object sender, RoutedEventArgs e) => _vm.Dev.DismissAllWaiting();

    /// <summary>Click on an agent: bring its window forward; if there is none, offer the alternatives.</summary>
    void Agent_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindParent<System.Windows.Controls.Button>(d) != null) return; // the trash button
        if ((sender as FrameworkElement)?.Tag is not AgentItemViewModel a) return;
        e.Handled = true;
        if (_opts.Demo || !Dev.AgentFocus.Go(a.Source, a.Tool, a.Folder)) ShowAgentMenu(a, notFound: !_opts.Demo);
    }

    void Agent_Menu(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not AgentItemViewModel a) return;
        e.Handled = true;
        ShowAgentMenu(a, notFound: false);
    }

    void ShowAgentMenu(AgentItemViewModel a, bool notFound)
    {
        var m = new WinForms.ContextMenuStrip
        {
            Renderer = new DarkMenuRenderer(),
            Font = new System.Drawing.Font("Segoe UI", 9.5f),
            Padding = new WinForms.Padding(2, 4, 2, 4),
        };
        void Add(string text, Action onClick, bool enabled = true)
        {
            var mi = new WinForms.ToolStripMenuItem(Loc.T(text)) { Padding = new WinForms.Padding(4, 3, 4, 3), Enabled = enabled };
            mi.Click += (_, _) => onClick();
            m.Items.Add(mi);
        }
        if (notFound)
        {
            m.Items.Add(new WinForms.ToolStripLabel(Loc.T("Não achei a janela dessa sessão aberta.")) { ForeColor = System.Drawing.Color.FromArgb(170, 170, 180) });
            m.Items.Add(new WinForms.ToolStripSeparator());
        }
        else Add("Ir para a sessão", () => { if (!Dev.AgentFocus.Go(a.Source, a.Tool, a.Folder)) ShowAgentMenu(a, true); });
        bool hasFolder = a.Folder != null && Directory.Exists(a.Folder);
        Add("Abrir pasta", () => Shell(a.Folder!), hasFolder);
        Add("Abrir no VS Code", () => Dev.AgentFocus.RunCode(a.Folder!), hasFolder);
        var resume = Dev.AgentFocus.ResumeCommand(a.Tool, a.Key, a.Folder);
        Add("Copiar comando para retomar", () =>
        {
            try { Clipboard.SetText(resume!); } catch (Exception ex) { App.LogError(ex); }
        }, resume != null);
        if (a.NeedsYou)
        {
            m.Items.Add(new WinForms.ToolStripSeparator());
            Add("Tirar o aviso", () => _vm.Dev.Dismiss(a));
        }
        m.Closed += (_, _) => Dispatcher.BeginInvoke(() => m.Dispose());
        m.Show(WinForms.Cursor.Position);
    }

    static T? FindParent<T>(DependencyObject d) where T : DependencyObject
    {
        for (var p = d; p != null; p = VisualTreeHelper.GetParent(p))
            if (p is T t) return t;
        return null;
    }
    void Quiet_Click(object sender, RoutedEventArgs e) => _vm.Dev.ToggleQuiet();

    /// <summary>Click on a worktree's PR number: opens the PR in the browser (the rest of the line opens the folder).</summary>
    void Pr_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.Tag is string url && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http")
        {
            if (_opts.Demo) return;
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception ex) { App.LogError(ex); }
        }
    }

    void Worktree_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string path && Directory.Exists(path)) Shell(path);
        e.Handled = true;
    }

    void TogglePin()
    {
        _cfg.Compact = !_cfg.Compact;
        _vm.Compact = _cfg.Compact;
        _vm.IsExpanded = !_cfg.Compact || Card.IsMouseOver;
        SaveConfig();
    }

    // ── header buttons ──────────────────────────────────────────────────────

    async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAllAsync();
    void Pin_Click(object sender, RoutedEventArgs e) => TogglePin();
    void Lock_Click(object sender, RoutedEventArgs e) => ToggleLock();

    void ToggleLock()
    {
        _cfg.HoverLock = !_cfg.HoverLock;
        _vm.HoverLocked = _cfg.HoverLock;
        SaveConfig();
    }

    // ── glass animation ─────────────────────────────────────────────────────

    void SetupGlass()
    {
        Sheen.Background = new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.30),
            new(Color.FromArgb(0x2C, 0xFF, 0xFF, 0xFF), 0.46),
            new(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF), 0.54),
            new(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.70),
        }, new Point(0, 0), new Point(1, 0.55)) { RelativeTransform = _sheenShift };

        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsExpanded)) OnExpandedChanged();
        };
        _vm.Dev.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DevViewModel.IsWaiting)) SyncWaitPulse();
        };
        WaitFx.Loaded += (_, _) => Dispatcher.BeginInvoke(SyncWaitPulse, DispatcherPriority.Loaded);
    }

    /// <summary>The ripples only run while something waits for you; paused, they cost no frames.</summary>
    void SyncWaitPulse()
    {
        try
        {
            if (_vm.Dev.IsWaiting) WaitPulse.Storyboard.Resume(WaitFx);
            else WaitPulse.Storyboard.Pause(WaitFx);
        }
        catch (InvalidOperationException) { /* not started yet; the Loaded trigger starts it */ }
    }

    /// <summary>"liquid": Windows blurs what's behind the window and we paint only a light tint over it.
    /// "solid": the old opaque card (also the fallback if Windows refuses the blur).</summary>
    void ApplyGlass()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (HwndSource.FromHwnd(hwnd) is { CompositionTarget: { } target }) target.BackgroundColor = Colors.Transparent;
        GlassBackdrop.PrepareTransparentClient(hwnd);
        bool wantLiquid = !string.Equals(_cfg.Glass, "solid", StringComparison.OrdinalIgnoreCase) && _opts.SnapshotPath == null;
        _liquid = wantLiquid && GlassBackdrop.SetBlur(hwnd, true);
        if (!_liquid) GlassBackdrop.SetBlur(hwnd, false);

        Card.Background = _liquid
            // dark, see-through tint: the colours behind come through, text stays readable
            ? new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromArgb(0x7C, 0x22, 0x22, 0x2C), 0),
                new(Color.FromArgb(0x8C, 0x14, 0x14, 0x1A), 0.55),
                new(Color.FromArgb(0x9A, 0x0C, 0x0C, 0x10), 1),
            }, new Point(0, 0), new Point(0.9, 1))
            : new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromArgb(0xF0, 0x2A, 0x2A, 0x35), 0),
                new(Color.FromArgb(0xF2, 0x17, 0x17, 0x1E), 0.55),
                new(Color.FromArgb(0xF4, 0x0F, 0x0F, 0x14), 1),
            }, new Point(0, 0), new Point(0.9, 1));
        UpdateGlassRegion();
    }

    /// <summary>Keeps the window (and the blur) cut to the card's rounded shape.</summary>
    void UpdateGlassRegion()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || Card.ActualWidth <= 0) return;
        if (_liquid)
        {
            GlassBackdrop.UseSystemRounding(hwnd);
            return;
        }
        // A normal window: the region gives it its rounded shape in both modes (and clips the blur in "liquid").
        var dpi = VisualTreeHelper.GetDpi(this);
        var origin = Card.TranslatePoint(new Point(0, 0), this);
        GlassBackdrop.SetRoundedRegion(hwnd,
            (int)Math.Round(origin.X * dpi.DpiScaleX), (int)Math.Round(origin.Y * dpi.DpiScaleY),
            (int)Math.Round(Card.ActualWidth * dpi.DpiScaleX), (int)Math.Round(Card.ActualHeight * dpi.DpiScaleY),
            (int)Math.Round(CornerRadius * dpi.DpiScaleX));
        if (_liquid) GlassBackdrop.SetBlur(hwnd, true); // re-apply so DWM picks up the new shape
    }

    static void Animate(IAnimatable target, DependencyProperty prop, double from, double to, double ms,
        IEasingFunction ease, double delayMs = 0) =>
        target.BeginAnimation(prop, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = ease,
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
        });

    /// <summary>
    /// Liquid-glass transitions without scaling anything (scaling the card blurred the text):
    /// the lens "materializes" by turning the light bending up, a light sweep crosses the glass,
    /// and the content slides in one section after another.
    /// </summary>
    void PlayGlass(bool opening)
    {
        var lens = new DoubleAnimationUsingKeyFrames();
        lens.KeyFrames.Add(new LinearDoubleKeyFrame(opening ? 0.2 : 0.5, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        lens.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(opening ? 420 : 300)),
            new CubicEase { EasingMode = EasingMode.EaseOut }));
        Lens.BeginAnimation(OpacityProperty, lens);
        Dome.BeginAnimation(OpacityProperty, lens);

        if (!opening)
        {
            // the rings settle into place while the glass retracts around them
            foreach (UIElement child in Body.Children)
            {
                if (child.Visibility != Visibility.Visible) continue;
                child.RenderTransform = null;
                Animate(child, OpacityProperty, 0.45, 1, 260, new QuadraticEase { EasingMode = EasingMode.EaseOut });
            }
            return;
        }

        _sheenShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-1.3, 1.3, TimeSpan.FromMilliseconds(900))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
            BeginTime = TimeSpan.FromMilliseconds(40),
        });
        var flash = new DoubleAnimationUsingKeyFrames();
        flash.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        flash.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220))));
        flash.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(980))));
        Sheen.BeginAnimation(OpacityProperty, flash);

        // each block drifts in from the docked edge, one after another, as the glass reaches it
        double dx = _vm.DockTop ? 0 : _vm.DockRight ? 22 : -22, dy = _vm.DockTop ? -14 : 6;
        int i = 0;
        foreach (UIElement child in Body.Children)
        {
            if (child.Visibility != Visibility.Visible) continue;
            var shift = new TranslateTransform(dx, dy);
            child.RenderTransform = shift;
            child.Opacity = 0;
            double delay = 20 + i * 45;
            var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
            Animate(shift, TranslateTransform.XProperty, dx, 0, 520, ease, delay);
            Animate(shift, TranslateTransform.YProperty, dy, 0, 520, ease, delay);
            Animate(child, OpacityProperty, 0, 1, 360, new CubicEase { EasingMode = EasingMode.EaseOut }, delay);
            i++;
        }
    }

    /// <summary>Liquid Glass hover: the glass catches a bit more light. 180 ms, fast start and soft landing
    /// (the recipe's cubic-bezier(0.16, 1, 0.3, 1) is close to a quintic ease-out).</summary>
    void GlowRim(bool on)
    {
        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        var d = TimeSpan.FromMilliseconds(on ? 180 : 320);
        Rim.BeginAnimation(OpacityProperty, new DoubleAnimation(on ? 1 : 0, d) { EasingFunction = ease });
        HoverTint.BeginAnimation(OpacityProperty, new DoubleAnimation(on ? 1 : 0, d) { EasingFunction = ease });
    }

    /// <summary>While locked, hovering only makes the glass catch more light (no opening).</summary>
    void Breathe(bool up)
    {
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        Lens.BeginAnimation(OpacityProperty, up
            ? new DoubleAnimation(1, 1, TimeSpan.FromMilliseconds(1))
            : null);
        Rim.BeginAnimation(OpacityProperty, new DoubleAnimation(up ? 1 : 0, TimeSpan.FromMilliseconds(up ? 260 : 420)) { EasingFunction = ease });
    }

    /// <summary>The "limits" items, in order, from their connections.</summary>
    System.Collections.Generic.IEnumerable<IUsageProvider> UsageProviders()
    {
        foreach (var (_, conn) in _cfg.ItemsIn("limits"))
        {
            IUsageProvider? p = null;
            try { p = (ConnectorRegistry.Get(conn.Connector) as IUsageConnector)?.Create(conn, SecretStore.Default); }
            catch (Exception ex) { App.LogError(ex); }
            if (p != null) yield return p;
        }
    }

    void Menu_Click(object sender, RoutedEventArgs e) => ShowMenu();

    // ── connections ─────────────────────────────────────────────────────────

    /// <summary>Opens the connection form for a connector: a new connection, or editing <paramref name="connectionId"/>.</summary>
    internal void OpenConnect(string connectorId, string? connectionId = null)
    {
        if (_opts.Demo || ConnectorRegistry.Get(connectorId) is not { } connector) return;
        if (connector.Id == "custom") { OpenAddAi(connectionId); return; }
        if (connector.CustomConnectUi) { OpenAppleWindow(); return; }
        _connectWindow?.Close();
        var existing = _cfg.Connection(connectionId);
        var picked = existing == null ? null
            : _cfg.Items.Where(i => i.Connection == existing.Id && i.Device != null).Select(i => i.Device!).ToList();
        _connectWindow = new ConnectWindow(connector, existing, SecretStore.Default, _http, saved => SaveConnection(connector, existing, saved), picked);
        _connectWindow.Closed += (_, _) => _connectWindow = null;
        _connectWindow.Show();
        _connectWindow.Activate();
    }

    AddAiWindow? _addAiWindow;

    /// <summary>"Adicionar IA": a catalog preset or any JSON API; editing when <paramref name="connectionId"/> is given.</summary>
    internal void OpenAddAi(string? connectionId = null)
    {
        _addAiWindow?.Close();
        var existing = _cfg.Connection(connectionId);
        _addAiWindow = new AddAiWindow(existing, SecretStore.Default, _http, saved =>
        {
            var conn = existing ?? new ConnectionConfig { Id = _cfg.NewConnectionId(saved.Settings.TryGetValue("preset", out var p) ? p : "custom"), Connector = "custom" };
            try
            {
                foreach (var (k, v) in saved.Secrets)
                    if (v != null) SecretStore.Default.Set(conn.Id, k, v);
            }
            catch (Exception ex) { App.LogError(ex); return; }
            conn.Name = saved.Name;
            conn.Settings.Clear();
            foreach (var (k, v) in saved.Settings) conn.Settings[k] = v;
            conn.Enabled = true;
            if (existing == null)
            {
                _cfg.Connections.Add(conn);
                _cfg.Items.Add(new ItemConfig { Connection = conn.Id, Section = "limits" });
            }
            UsageCache.Forget(ConnectorRegistry.Title(conn)); // a new recipe: don't show the old numbers
            ConnectionsUpdated();
        });
        _addAiWindow.Closed += (_, _) => _addAiWindow = null;
        _addAiWindow.Show();
        _addAiWindow.Activate();
    }

    void SaveConnection(IConnector connector, ConnectionConfig? existing, SavedConnection saved)
    {
        var conn = existing ?? new ConnectionConfig { Id = _cfg.NewConnectionId(connector.Id), Connector = connector.Id };
        try
        {
            foreach (var f in connector.Fields.Where(f => f.IsSecret))
                if (saved.Draft.Value(f.Key) is { } secret) SecretStore.Default.Set(conn.Id, f.Key, secret);
        }
        catch (Exception ex) { App.LogError(ex); return; }

        conn.Name = saved.Draft.Value("name") ?? (existing == null ? null : conn.Name);
        conn.Settings.Clear();
        foreach (var f in connector.Fields.Where(f => !f.IsSecret && f.Key != "name"))
            if (saved.Draft.Value(f.Key) is { } v) conn.Settings[f.Key] = v;
        if (existing == null) _cfg.Connections.Add(conn);

        if (connector is IUsageConnector && !_cfg.Items.Any(i => i.Connection == conn.Id))
            _cfg.Items.Add(new ItemConfig { Connection = conn.Id, Section = "limits" });
        if (saved.Devices.Count > 0)
        {
            // The picked devices replace this connection's old ones, in the same place, keeping a name or color set by hand.
            // A device may say where it goes (Home Assistant: a light to Casa, a phone battery to Baterias).
            string SectionOf(System.Collections.Generic.Dictionary<string, string> data) =>
                data.TryGetValue("section", out var s) ? s : connector.Kinds.HasFlag(ConnectorKind.Home) ? "home" : "batteries";
            var old = _cfg.Items.Where(i => i.Connection == conn.Id && i.Section is "home" or "batteries").ToList();
            foreach (var section in saved.Devices.Select(d => SectionOf(d.Data)).Distinct().Concat(old.Select(i => i.Section)).Distinct().ToList())
            {
                var oldHere = old.Where(i => i.Section == section).ToList();
                int at = oldHere.Count > 0 ? _cfg.Items.IndexOf(oldHere[0]) : _cfg.Items.Count;
                _cfg.Items.RemoveAll(oldHere.Contains);
                at = Math.Min(at, _cfg.Items.Count);
                foreach (var (device, data) in saved.Devices.Where(d => SectionOf(d.Data) == section))
                {
                    var before = oldHere.FirstOrDefault(i => i.Device == device.Id);
                    var keep = new System.Collections.Generic.Dictionary<string, string>(data);
                    keep.Remove("section");
                    _cfg.Items.Insert(at++, new ItemConfig
                    {
                        Connection = conn.Id, Device = device.Id, Section = section,
                        Name = before?.Name ?? device.Name, Accent = before?.Accent, Data = keep.Count > 0 ? keep : null,
                    });
                }
            }
        }
        conn.Enabled = true;
        ConnectionsUpdated();
    }

    /// <summary>Turns a connection on or off without forgetting it.</summary>
    internal void SetConnectionEnabled(string id, bool on)
    {
        if (_cfg.Connection(id) is not { } conn) return;
        conn.Enabled = on;
        ConnectionsUpdated();
    }

    /// <summary>Forgets a connection: its secrets, its items and the connection itself.</summary>
    internal void RemoveConnection(string id)
    {
        try { SecretStore.Default.RemoveAll(id); }
        catch (Exception ex) { App.LogError(ex); return; }
        _cfg.RemoveConnection(id);
        ConnectionsUpdated();
    }

    /// <summary>Moves an AI limit up or down among the "limits" items.</summary>
    internal void MoveLimit(string connectionId, int delta)
    {
        var limits = _cfg.Items.Where(i => i.Section == "limits").ToList();
        int from = limits.FindIndex(i => i.Connection == connectionId), to = from + delta;
        if (from < 0 || to < 0 || to >= limits.Count) return;
        int a = _cfg.Items.IndexOf(limits[from]), b = _cfg.Items.IndexOf(limits[to]);
        (_cfg.Items[a], _cfg.Items[b]) = (_cfg.Items[b], _cfg.Items[a]);
        ConnectionsUpdated();
    }

    /// <summary>After any connection change: save, rebuild what shows, tell the settings screen.</summary>
    /// <summary>The color style changed: rebuild the items so every orbit picks the new colors.</summary>
    internal void RestyleItems()
    {
        BuildProviders();
        LoadHome();
        LoadBatteries();
        _ = RefreshAllAsync();
    }

    void ConnectionsUpdated()
    {
        SaveConfig();
        BuildProviders();
        LoadHome();
        LoadBatteries();
        _ = RefreshAllAsync();
        _ = _vm.Home.RefreshAsync(TimeSpan.Zero);
        _ = _vm.Batteries.RefreshAsync(TimeSpan.Zero);
        ConnectionsChanged?.Invoke();
    }

    // ── air conditioner ─────────────────────────────────────────────────────

    readonly System.Collections.Generic.Dictionary<string, (string Fingerprint, IHomeSource Source)> _homeSources = new();

    /// <summary>Every device picked in every smart home connection, in the order of the items.</summary>
    void LoadHome()
    {
        if (_opts.Demo)
        {
            _vm.Home.Load(new (string, IHomeSource?, HomeTarget, System.Windows.Media.Brush)[]
            {
                ("demo-ac", null, new HomeTarget("ac", "Ar do quarto", HomeDeviceType.Air, HomeCapability.OnOff | HomeCapability.Temperature,
                    new System.Collections.Generic.Dictionary<string, string>()), Palette.Air),
                ("demo-light", null, new HomeTarget("light", "Luz da sala", HomeDeviceType.Light, HomeCapability.OnOff | HomeCapability.Brightness,
                    new System.Collections.Generic.Dictionary<string, string>()), Palette.Light),
            });
            return;
        }

        var list = new System.Collections.Generic.List<(string, IHomeSource?, HomeTarget, System.Windows.Media.Brush)>();
        var used = new System.Collections.Generic.HashSet<string>();
        foreach (var (item, conn) in _cfg.ItemsIn("home"))
        {
            if (ConnectorRegistry.Get(conn.Connector) is not IHomeConnector connector || item.Device == null) continue;
            try
            {
                // One source per connection, kept while its settings don't change (it holds the Tuya token).
                var fingerprint = string.Join("|", conn.Settings.OrderBy(kv => kv.Key).Select(kv => kv.Key + "=" + kv.Value));
                if (!_homeSources.TryGetValue(conn.Id, out var cached) || cached.Fingerprint != fingerprint)
                    _homeSources[conn.Id] = cached = (fingerprint, connector.CreateHome(conn, SecretStore.Default, _http));
                used.Add(conn.Id);
                var target = HomeItems.Target(item);
                list.Add((conn.Id + "|" + item.Device, cached.Source, target,
                    item.Accent != null ? Palette.Hex(item.Accent) : Palette.ForHome(target.Type)));
            }
            catch (Exception ex)
            {
                // E.g. secrets.json was copied from another PC or user: it can't be decrypted, so ask to connect again.
                App.LogError(ex);
            }
        }
        foreach (var gone in _homeSources.Keys.Where(k => !used.Contains(k)).ToList()) _homeSources.Remove(gone);
        _vm.Home.Load(list);
    }

    /// <summary>Opens the connections page, where any smart home service can be added.</summary>
    internal void OpenHomeConnections() => OpenSettings("conexoes");

    static HomeDeviceViewModel? DeviceOf(object sender) => (sender as FrameworkElement)?.DataContext as HomeDeviceViewModel;
    async void HomeToggle_Click(object sender, RoutedEventArgs e) { if (DeviceOf(sender) is { } d) await d.ToggleAsync(); }
    async void HomeOn_Click(object sender, RoutedEventArgs e) { if (DeviceOf(sender) is { } d) await d.SetPowerAsync(true); }
    async void HomeOff_Click(object sender, RoutedEventArgs e) { if (DeviceOf(sender) is { } d) await d.SetPowerAsync(false); }
    async void HomeUp_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceOf(sender) is not { } d) return;
        await (d.HasTarget ? d.StepTargetAsync(+1) : d.StepBrightnessAsync(+10));
    }
    async void HomeDown_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceOf(sender) is not { } d) return;
        await (d.HasTarget ? d.StepTargetAsync(-1) : d.StepBrightnessAsync(-10));
    }
    void HomeConnect_Click(object sender, RoutedEventArgs e) => OpenHomeConnections();

    // ── Apple devices ───────────────────────────────────────────────────────

    readonly System.Collections.Generic.Dictionary<string, (string Fingerprint, IBatterySource Source)> _batterySources = new();

    TokenGauge.Config.ConnectionConfig? ICloudConnection => _cfg.Connections.FirstOrDefault(c => c.Connector == "icloud");

    System.Collections.Generic.List<string> BatteryDeviceIds(string connectionId) =>
        _cfg.Items.Where(i => i.Connection == connectionId && i.Section == "batteries" && i.Device != null).Select(i => i.Device!).ToList();

    /// <summary>Every battery source (iCloud, Bluetooth, Home Assistant, phones that send their own), in the order of the items.</summary>
    void LoadBatteries(System.Collections.Generic.IReadOnlyList<BatteryReading>? icloudNow = null)
    {
        if (_opts.Demo)
        {
            var now = DateTimeOffset.Now;
            _vm.Batteries.Load(new[]
            {
                new BatteryFeed("demo-icloud", null, null, new[]
                {
                    new BatteryReading("phone", "iPhone de Exemplo", DeviceClass.Phone, 78, Model: "iPhone 15 Pro", ReadAt: now),
                    new BatteryReading("watch", "Apple Watch", DeviceClass.Watch, 31, Charging: true, Model: "Series 9", ReadAt: now),
                }),
                new BatteryFeed("demo-bt", null, null, new[]
                {
                    new BatteryReading("bt", "H510-PRO", DeviceClass.Headphones, 54, ReadAt: now),
                }),
                new BatteryFeed("demo-android", null, null, new[]
                {
                    new BatteryReading("phone", "Galaxy S23", DeviceClass.Phone, 22, ReadAt: now.AddMinutes(-47)),
                }),
            });
            return;
        }

        // Connections in the order of their first battery item; Bluetooth (shows all) after those.
        var order = _cfg.Items.Where(i => i.Section == "batteries").Select(i => i.Connection).Distinct().ToList();
        var conns = _cfg.Connections.Where(c => c.Enabled && ConnectorRegistry.Get(c.Connector) is IBatteryConnector)
            .OrderBy(c => order.IndexOf(c.Id) is int i && i >= 0 ? i : int.MaxValue).ToList();

        var feeds = new System.Collections.Generic.List<BatteryFeed>();
        var used = new System.Collections.Generic.HashSet<string>();
        var tokens = new System.Collections.Generic.List<string>();
        foreach (var conn in conns)
        {
            var connector = (IBatteryConnector)ConnectorRegistry.Get(conn.Connector)!;
            var items = _cfg.Items.Where(i => i.Connection == conn.Id && i.Section == "batteries" && i.Device != null).ToList();
            if (items.Count == 0 && !connector.ShowsAllWhenNonePicked) continue;
            try
            {
                if (conn.Connector == "receiver" && SecretStore.Default.Get(conn.Id, "token") is { } token) tokens.Add(token);
                // One source per connection, kept while its settings don't change (it holds the iCloud session).
                var fingerprint = conn.Name + "|" + string.Join("|", conn.Settings.OrderBy(kv => kv.Key).Select(kv => kv.Key + "=" + kv.Value));
                if (!_batterySources.TryGetValue(conn.Id, out var cached) || cached.Fingerprint != fingerprint)
                {
                    (cached.Source as IDisposable)?.Dispose();
                    _batterySources[conn.Id] = cached = (fingerprint, connector.CreateBatteries(conn, SecretStore.Default, _http));
                }
                used.Add(conn.Id);
                var accents = items.Where(i => i.Accent != null).ToDictionary(i => i.Device!, i => i.Accent!);
                feeds.Add(new BatteryFeed(conn.Id, cached.Source, items.Count == 0 ? null : items.Select(i => i.Device!).ToList(),
                    conn.Connector == "icloud" ? icloudNow : null, accents));
            }
            catch (Exception ex)
            {
                // E.g. secrets.json was copied from another PC or user: the session can't be decrypted, so ask to connect again.
                App.LogError(ex);
            }
        }
        foreach (var gone in _batterySources.Keys.Where(k => !used.Contains(k)).ToList())
        {
            (_batterySources[gone].Source as IDisposable)?.Dispose();
            _batterySources.Remove(gone);
        }
        _vm.Batteries.Load(feeds);
        BatteryReceiver.Shared.Configure(tokens, BatteryReceiver.DefaultPort);
        if (BatteryReceiver.Shared.Error is { } err) App.LogError(new Exception("Receptor de bateria: " + err));
    }

    /// <summary>A phone sent its battery: show it now.</summary>
    void OnBatteryReceived() => Dispatcher.BeginInvoke(() => _ = _vm.Batteries.RefreshAsync(TimeSpan.Zero));

    internal void OpenAppleWindow()
    {
        if (_opts.Demo) return;
        if (_appleWindow == null)
        {
            ICloudState? saved = null;
            var conn = ICloudConnection;
            if (conn != null)
            {
                try { saved = SecretStore.Default.Get(conn.Id, "state") is { } json ? JsonSerializer.Deserialize<ICloudState>(json) : null; }
                catch (Exception) { /* saved on another PC or user: start fresh */ }
            }
            var previous = conn != null ? BatteryDeviceIds(conn.Id) : new System.Collections.Generic.List<string>();
            _appleWindow = new ConnectAppleWindow(saved, previous, (client, ids, devices) =>
            {
                var c = ICloudConnection;
                if (c == null)
                {
                    c = new TokenGauge.Config.ConnectionConfig { Id = _cfg.NewConnectionId("icloud"), Connector = "icloud", Name = "iCloud" };
                    _cfg.Connections.Add(c);
                }
                c.Enabled = true;
                try { SecretStore.Default.Set(c.Id, "state", JsonSerializer.Serialize(client.State)); }
                catch (Exception ex) { App.LogError(ex); }
                client.Dispose();
                // Keep where the Apple devices were in the list.
                var old = _cfg.Items.Where(i => i.Connection == c.Id).ToList();
                int at = old.Count > 0 ? _cfg.Items.IndexOf(old[0]) : _cfg.Items.Count;
                _cfg.Items.RemoveAll(old.Contains);
                at = Math.Min(at, _cfg.Items.Count);
                foreach (var id in ids) _cfg.Items.Insert(at++, new ItemConfig { Connection = c.Id, Device = id, Section = "batteries" });
                SaveConfig();
                // A new session: build a new source from it, and show what the window already read.
                if (_batterySources.Remove(c.Id, out var stale)) (stale.Source as IDisposable)?.Dispose();
                var now = DateTimeOffset.Now;
                LoadBatteries(devices.Select(d => new BatteryReading(d.Id, d.Name, DeviceClasses.FromApple(d.DeviceClass),
                    d.Battery is double b ? b * 100 : null, d.IsCharging, d.IsCharged, d.Online, now, d.Model)).ToList());
                ConnectionsChanged?.Invoke();
            });
            _appleWindow.Closed += (_, _) => _appleWindow = null;
            _appleWindow.Show();
        }
        _appleWindow.Activate();
    }

    internal void DisconnectApple()
    {
        if (ICloudConnection is { } c) RemoveConnection(c.Id);
    }

    void AppleConnect_Click(object sender, RoutedEventArgs e) => OpenAppleWindow();

    // ── agenda ──────────────────────────────────────────────────────────────

    void LoadAgenda()
    {
        if (_opts.Demo)
        {
            var today = DateTime.Today;
            DateTimeOffset At(int h, int m, int day = 0) => new(today.AddDays(day).AddHours(h).AddMinutes(m));
            var now = DateTimeOffset.Now;
            var start = now.AddMinutes(25);
            _vm.Agenda.SetDemo(new[]
            {
                new CalendarEvent { Title = "Daily do time", Start = start, End = start.AddMinutes(30), CalendarName = "Empresa A", Accent = "#4F8CFF" },
                new CalendarEvent { Title = "Reunião com cliente", Start = start.AddMinutes(15), End = start.AddMinutes(75), CalendarName = "Empresa B", Accent = "#C084FC" },
                new CalendarEvent { Title = "Revisão de sprint", Start = At(10, 0, 1), End = At(11, 0, 1), CalendarName = "Empresa A", Accent = "#4F8CFF" },
            });
            _vm.Weather.Configure(new WeatherConfig());
            _vm.Weather.SetDemo(31.4);
            return;
        }
        _vm.Agenda.Configure(CalendarSettings.Load());
    }

    internal void OpenCalendarWindow()
    {
        if (_opts.Demo) return;
        if (_calendarWindow == null)
        {
            _calendarWindow = new ConnectCalendarWindow(_http, settings =>
            {
                CalendarsChanged(settings);
            });
            _calendarWindow.Closed += (_, _) => _calendarWindow = null;
            _calendarWindow.Show();
        }
        _calendarWindow.Activate();
    }


    // ── tray & menu ─────────────────────────────────────────────────────────

    void SetupTray()
    {
        _menu = new WinForms.ContextMenuStrip
        {
            Renderer = new DarkMenuRenderer(),
            Font = new System.Drawing.Font("Segoe UI", 9.5f),
            Padding = new WinForms.Padding(2, 4, 2, 4),
        };

        WinForms.ToolStripMenuItem Item(string text, Action onClick)
        {
            var mi = new WinForms.ToolStripMenuItem(Loc.T(text)) { Padding = new WinForms.Padding(4, 3, 4, 3) };
            mi.Click += (_, _) => onClick();
            _menu.Items.Add(mi);
            return mi;
        }

        Item("Configurações…", () => OpenSettings());
        Item("Atualizar agora", () => _ = RefreshAllAsync());
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _miPin = Item("Manter detalhes abertos", TogglePin);
        _miLock = Item("Não abrir ao passar o mouse", ToggleLock);
        _miAutoHide = Item("Esconder na borda da tela", () => UpdateConfig(c => c.AutoHide = !c.AutoHide));
        _miTop = Item("Sempre no topo", () =>
        {
            _cfg.AlwaysOnTop = !_cfg.AlwaysOnTop;
            Topmost = _cfg.AlwaysOnTop;
            SaveConfig();
        });
        _miStartup = Item("Iniciar com o Windows", () => SetStartup(!IsStartupEnabled()));
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _miAcConnect = Item("Conectar casa inteligente…", OpenHomeConnections);
        _miAppleConnect = Item("Conectar iPhone e Apple Watch…", OpenAppleWindow);
        Item("Agendas do Outlook…", OpenCalendarWindow);
        _miAppleDisconnect = Item("Desconectar conta Apple", DisconnectApple);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        Item("Editar config.json…", OpenConfig);
        Item("Abrir pasta de configuração", () => Shell(AppConfig.Dir));
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        Item("Sair", ExitApp);

        _menu.Opening += (_, _) =>
        {
            _miPin!.Checked = !_cfg.Compact;
            _miLock!.Checked = _cfg.HoverLock;
            _miAutoHide!.Checked = _cfg.AutoHide;
            _miTop!.Checked = _cfg.AlwaysOnTop;
            _miStartup!.Checked = IsStartupEnabled();
            _miAcConnect!.Text = Loc.T(_vm.Home.IsConnected ? "Aparelhos da casa…" : "Conectar casa inteligente…");
            _miAppleConnect!.Text = Loc.T(_vm.Batteries.IsConnected ? "Trocar aparelhos Apple…" : "Conectar iPhone e Apple Watch…");
            _miAppleDisconnect!.Visible = _vm.Batteries.IsConnected && !_opts.Demo;
        };

        _tray = new WinForms.NotifyIcon
        {
            Icon = TrayIcon.Create(),
            Text = App.Name,
            Visible = true,
            ContextMenuStrip = _menu,
        };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button != WinForms.MouseButtons.Left) return;
            if (IsVisible) Hide();
            else { Show(); Reanchor(); }
        };
    }

    void ShowMenu() => _menu?.Show(WinForms.Cursor.Position);

    // ── Windows notices ─────────────────────────────────────────────────────

    void SetupNotifier()
    {
        var toast = new Notify.ToastSink(a => Dispatcher.BeginInvoke(() => OnNoticeActivated(a)));
        Notify.INotificationSink sink = toast.TryInit() ? toast : new Notify.BalloonSink(() => _tray);
        if (sink is Notify.BalloonSink && _tray != null)
            _tray.BalloonTipClicked += (_, _) => OnNoticeActivated("open");
        _sink = sink;
        _notifier = new Notify.Notifier(Path.Combine(AppConfig.Dir, "notify-state.json"), sink);
        _notifyTimer.Tick += (_, _) => CheckNotices();
        _notifyTimer.Start();
    }

    /// <summary>Looks at the widget's state and lets the notifier decide. With notices off it still records the state,
    /// so turning them on later doesn't fire for everything at once.</summary>
    void CheckNotices()
    {
        if (_notifier == null) return;
        try
        {
            var n = _cfg.Notifications;
            var now = DateTimeOffset.Now;
            _notifier.Process(Notify.NoticeRules.Collect(_vm, n, now), !n.Enabled || Notify.NoticeRules.Silenced(_vm, n, now));
        }
        catch (Exception ex) { App.LogError(ex); }
    }

    /// <summary>Configurações > Avisos > Testar.</summary>
    /// <returns>What happened, to show on the settings page.</returns>
    internal string TestNotice()
    {
        if (_sink == null) return Loc.T("Os avisos ainda não estão prontos. Tente de novo em alguns segundos.");
        _sink.Show(new Notify.Notice(Loc.T("Avisos do Orbit funcionando"), Loc.T("É assim que eles aparecem. Clique para abrir o widget."),
            Notify.NotifyLevel.Info, "open"));
        if (_sink is Notify.BalloonSink) return Loc.T("Enviado como balão do ícone perto do relógio.");
        return Notify.ToastSink.BannersHeldBack() is { } why
            ? Loc.F("Enviado, mas não aparece na tela: {0}. Ele está na central de notificações (o sino perto do relógio).", why)
            : Loc.T("Enviado. Ele aparece no canto da tela.");
    }

    /// <summary>A click on a notice (or its "Abrir" button).</summary>
    void OnNoticeActivated(string arg)
    {
        var parts = arg.Split('|', 2);
        string kind = parts[0], value = parts.Length > 1 ? parts[1] : "";
        switch (kind)
        {
            case "agent":
                var a = _vm.Dev.Agents.FirstOrDefault(x => x.Key == value);
                if (a == null) { RevealDetails(); return; }
                if (!Dev.AgentFocus.Go(a.Source, a.Tool, a.Folder)) { RevealDetails(); ShowAgentMenu(a, notFound: true); }
                return;
            case "settings":
                OpenSettings(value.Length > 0 ? value : null);
                return;
            case "url" when Uri.TryCreate(value, UriKind.Absolute, out var u) && u.Scheme is "https" or "http":
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); }
                catch (Exception ex) { App.LogError(ex); }
                return;
            default:
                RevealDetails();
                return;
        }
    }

    /// <summary>Shows the widget open, coming out of the edge first when it is hidden there.</summary>
    void RevealDetails()
    {
        if (!IsVisible) { Show(); Reanchor(); }
        if (_hidden) RequestReveal(Expand);
        else Expand();
    }

    void UpdateTrayText()
    {
        if (_tray == null) return;
        var text = string.Join(" · ", _vm.Providers.Select(p => $"{p.Name} {p.RemainingText}"));
        _tray.Text = text.Length > 127 ? text[..127] : (text.Length == 0 ? App.Name : text);
    }

    internal void ExitApp()
    {
        if (_tray != null) _tray.Visible = false;
        Application.Current.Shutdown();
    }

    // ── config ──────────────────────────────────────────────────────────────

    void SaveConfig()
    {
        if (!_cfgWritable || _opts.Demo) return;
        _ignoreConfigUntil = DateTime.Now.AddSeconds(2);
        try { _cfg.Save(); } catch (Exception ex) { App.LogError(ex); }
    }

    void SetupWatcher()
    {
        Directory.CreateDirectory(AppConfig.Dir);
        _watcher = new FileSystemWatcher(AppConfig.Dir, "config.json")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            EnableRaisingEvents = true,
        };
        FileSystemEventHandler onChange = (_, _) => Dispatcher.BeginInvoke(() => { _reloadTimer.Stop(); _reloadTimer.Start(); });
        _watcher.Changed += onChange;
        _watcher.Created += onChange;
        _watcher.Renamed += (_, _) => Dispatcher.BeginInvoke(() => { _reloadTimer.Stop(); _reloadTimer.Start(); });
    }

    DispatcherTimer? _configRetry;

    void StartConfigRetry()
    {
        // After Windows starts, the Orbit folder has read as empty for 10+ minutes: keep trying for up to 30.
        var started = DateTime.Now;
        _configRetry = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _configRetry.Tick += (_, _) =>
        {
            if (_cfgWritable) { _configRetry!.Stop(); return; }
            bool last = DateTime.Now - started > TimeSpan.FromMinutes(30);
            ReloadConfig(quiet: !last);
            if (last) _configRetry!.Stop();
        };
        _configRetry.Start();
    }

    void ReloadConfig(bool quiet = false)
    {
        if (DateTime.Now < _ignoreConfigUntil) return;
        var cfg = AppConfig.TryLoad(out var err);
        if (cfg == null)
        {
            if (!quiet) _tray?.ShowBalloonTip(4000, App.Name, "config.json inválido: " + err, WinForms.ToolTipIcon.Warning);
            return;
        }
        if (!_cfgWritable) App.LogError(new Exception("config.json recuperado depois de ler vazio na abertura"));
        _cfg = cfg;
        _cfgWritable = true;
        ApplySettings();
        _vm.IsExpanded = !_cfg.Compact || Card.IsMouseOver;
        _anchorTop = _cfg.Top ?? _anchorTop;
        _anchorX = _cfg.CenterX ?? _anchorX;
        BuildProviders();
        Reanchor();
        SyncAutoHide();
        _ = RefreshAllAsync();
    }

    internal void OpenConfig()
    {
        if (!File.Exists(AppConfig.FilePath)) SaveConfig();
        try { Process.Start(new ProcessStartInfo("notepad.exe", $"\"{AppConfig.FilePath}\"") { UseShellExecute = true }); }
        catch (Exception ex) { App.LogError(ex); }
    }

    static void Shell(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { App.LogError(ex); }
    }

    /// <summary>"Start with Windows" set under the old name: move it to the new name and this exe.</summary>
    static void MigrateStartup()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (k?.GetValue(OldRunValue) is not string) return;
            k.DeleteValue(OldRunValue, throwOnMissingValue: false);
            SetStartup(true);
        }
        catch (Exception ex) { App.LogError(ex); }
    }

    internal static bool IsStartupEnabled()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(RunValue) is string;
    }

    internal static void SetStartup(bool on)
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue(RunValue, $"\"{Environment.ProcessPath}\"");
        else k.DeleteValue(RunValue, throwOnMissingValue: false);
    }

    // ── settings window ─────────────────────────────────────────────────────

    SettingsWindow? _settingsWindow;

    /// <summary>Raised after a connection (ar, Apple, agenda) is added or removed, so the settings screen can redraw.</summary>
    internal event Action? ConnectionsChanged;

    internal AppConfig Config => _cfg;
    internal bool ConfigWritable => _cfgWritable;
    internal MainViewModel Vm => _vm;
    internal HttpClient Http => _http;

    internal void OpenSettings(string? page = null)
    {
        if (_settingsWindow == null)
        {
            _settingsWindow = new SettingsWindow(this, page);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
        }
        else if (page != null) _settingsWindow.Select(page);
        if (_settingsWindow.WindowState == WindowState.Minimized) _settingsWindow.WindowState = WindowState.Normal;
        _settingsWindow.Activate();
    }

    /// <summary>Changes a setting from the settings screen: saves config.json and updates the widget right away.</summary>
    internal void UpdateConfig(Action<AppConfig> change, bool rebuildProviders = false)
    {
        change(_cfg);
        SaveConfig();
        ApplySettings();
        if (rebuildProviders)
        {
            BuildProviders();
            _ = RefreshAllAsync();
        }
        Dispatcher.BeginInvoke(() => { Reanchor(); SyncAutoHide(); }, DispatcherPriority.Loaded);
        _ = _vm.Weather.RefreshAsync(_http, TimeSpan.Zero);
        _ = _vm.Dev.RefreshWorktreesAsync(TimeSpan.Zero);
        _ = _vm.Dev.ScanAgentsAsync();
    }

    internal void CalendarsChanged(CalendarSettings settings)
    {
        _vm.Agenda.Configure(settings);
        _ = _vm.Agenda.RefreshAsync(_http, TimeSpan.Zero);
        ConnectionsChanged?.Invoke();
    }

    void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings();

    // ── misc ────────────────────────────────────────────────────────────────

    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hWnd, int nIndex, int value);

    void HideFromAltTab()
    {
        const int GWL_EXSTYLE = -20, WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000;
        var h = new WindowInteropHelper(this).Handle;
        SetWindowLong(h, GWL_EXSTYLE, (GetWindowLong(h, GWL_EXSTYLE) | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW);
    }

    void SaveSnapshot(FrameworkElement content, string path)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var rect = new Rect(0, 0, content.ActualWidth, content.ActualHeight);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0x3A, 0x4A, 0x6B), Color.FromRgb(0x6B, 0x4E, 0x71), 35), null, rect);
            dc.DrawRectangle(new VisualBrush(content), null, rect);
        }
        var rtb = new RenderTargetBitmap((int)Math.Ceiling(rect.Width * dpi.DpiScaleX), (int)Math.Ceiling(rect.Height * dpi.DpiScaleY),
            96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }
}
