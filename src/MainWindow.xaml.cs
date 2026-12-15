using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Brush = System.Windows.Media.Brush;
using FullThrottleGameMode.Core;
using FullThrottleGameMode.Native;

namespace FullThrottleGameMode;

public sealed class RunningCandidateItem
{
    public string DisplayName { get; init; } = string.Empty;
    public string ProcessName { get; init; } = string.Empty;
    public string ExePath { get; init; } = string.Empty;
    public string DisplayTitle => DisplayName;
    public string SubInfo => $"{ProcessName}.exe  ·  {ExePath}";
}

public partial class MainWindow : Window
{
    private readonly GameDetectorAndOrchestrator _orch;
    private readonly Forms.NotifyIcon? _trayIcon;
    private readonly MiniHudWindow _miniHud;
    private readonly ObservableCollection<GameEntry> _gamesObs = new();
    private readonly ObservableCollection<GameSessionReport> _reportsObs = new();
    private readonly ICollectionView _gamesView;
    private GameSessionReport? _activeDisplayedReport;
    private bool _showingLiveReportPreview;
    private readonly DispatcherTimer _toastDismissTimer;
    private readonly bool _isolatedQaMode;

    private bool _reallyExiting;
    private bool _resourcesReleased;
    private string _lastRecoveryWarning = string.Empty;
    private bool _loadingUi = true;
    private bool _isWindowHibernating;
    private bool _autoHibernatedForPs5Game;
    private bool _wasBoostActiveLastCheck;
    private int _currentPageIndex;
    private bool _previewToggleNextRestore;
    private TelemetrySnapshot? _lastSnapshot;

    private System.Drawing.Icon? _idleIcon;
    private System.Drawing.Icon? _normalBoostIcon;
    private System.Drawing.Icon? _extremePs5Icon;
    private string _cachedAutoStartText = "检测中...";
    private string? _armedRemoveGameProc;
    private DateTime _armedRemoveGameUntil;
    private string? _armedDeleteReportId;
    private DateTime _armedDeleteReportUntil;

    // Apple iOS 27 Liquid Glass Physics Springs
    private LiquidSpring? _navPillSpring;
    private LiquidSpring? _navHoverYSpring;
    private LiquidSpring? _navHoverOpSpring;
    private bool _navScrubbing;

    private LiquidSpring? _toolbarHoverXSpring;
    private LiquidSpring? _toolbarHoverWSpring;
    private LiquidSpring? _toolbarHoverOpSpring;

    private LiquidSpring? _modeThumbXSpring;
    private LiquidSpring? _modeThumbLiftSpring;
    private bool _modeDragging;
    private bool _modeDragMoved;
    private double _modeDragStartX;
    private double _modeThumbStartX;
    private double _modeLastMoveX;
    private long _modeLastMoveTicks;
    private double _modeDragVelocity;

    public MainWindow(bool startMinimized, bool isolatedQaMode = false)
    {
        _isolatedQaMode = isolatedQaMode;
        _orch = new GameDetectorAndOrchestrator(runStartupRecovery: !isolatedQaMode);
        App.ApplyTheme(_orch.Config.UseDarkTheme, _orch.Config.UseTintedGlass);

        InitializeComponent();
        PreviewKeyDown += MainWindow_PreviewKeyDown;
        InitLiquidGlassPhysics();
        Loaded += (_, _) => WireInteractiveStrategyRows();

        _miniHud = new MiniHudWindow();
        _gamesView = CollectionViewSource.GetDefaultView(_gamesObs);
        _gamesView.Filter = FilterGameItem;
        ListGames.ItemsSource = _gamesView;
        ListSessionReports.ItemsSource = _reportsObs;

        _toastDismissTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(4000) };
        _toastDismissTimer.Tick += (_, _) =>
        {
            _toastDismissTimer.Stop();
            HideInlineToast();
        };

        SourceInitialized += (_, _) =>
        {
            ApplyNativeWindowChrome();
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero && HwndSource.FromHwnd(hwnd)?.CompositionTarget is HwndTarget target)
                {
                    target.RenderMode = RenderMode.SoftwareOnly;
                }
            }
            catch { }
            if (startMinimized && !_isolatedQaMode)
            {
                EnterZeroVramHibernation();
            }
            else if (!_isolatedQaMode)
            {
                StartRadarBreathingAnimation();
            }
        };

        _orch.OnLog += msg => Dispatcher.BeginInvoke(() => AppendLog(msg));
        _orch.OnTelemetry += snap => Dispatcher.BeginInvoke(() => OnEngineTelemetry(snap));
        _orch.OnStateChanged += () => Dispatcher.BeginInvoke(UpdateBoostStateUi);
        _orch.OnBoostTransition += args => Dispatcher.BeginInvoke(() => OnBoostTransitionBanner(args));
        _orch.SessionReports.OnReportSaved += rep => Dispatcher.BeginInvoke(() => RefreshSessionReportsUi(rep.Id));

        _idleIcon = TrayIconGenerator.CreateStatusIcon(TrayVisualState.Idle);
        _normalBoostIcon = TrayIconGenerator.CreateStatusIcon(TrayVisualState.NormalBoost);
        _extremePs5Icon = TrayIconGenerator.CreateStatusIcon(TrayVisualState.ExtremePs5);
        try
        {
            Icon = Imaging.CreateBitmapSourceFromHIcon(
                _idleIcon.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
        }
        catch { }

        if (!_isolatedQaMode)
        {
            _trayIcon = new Forms.NotifyIcon
            {
                Icon = _idleIcon,
                Text = $"{AppMetadata.DisplayTitle}（待机护航中）",
                Visible = true
            };
            _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
            BuildTrayMenu();
        }

        ApplyGpuEditionUi();
        InitUiFromConfig();
        RefreshAuditGrid();
        RefreshAutoStartButton();
        UpdateAdminBadge();
        UpdateThemeUiText();
        UpdateBoostStateUi();
        UpdateEmptyGamesVisibility();

        if (!_isolatedQaMode)
        {
            _orch.Start();
            if (startMinimized)
            {
                _isWindowHibernating = true;
                Hide();
            }
        }
    }

    private Brush ResBrush(string key) => (Brush)FindResource(key);

    private void MainWindow_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            if (RunningPickerPanel.Visibility == Visibility.Visible)
            {
                RunningPickerPanel.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
            else if (!string.IsNullOrEmpty(TxtGameSearch.Text))
            {
                TxtGameSearch.Clear();
                e.Handled = true;
            }
            return;
        }

        if ((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == System.Windows.Input.ModifierKeys.Control)
        {
            int target = e.Key switch
            {
                System.Windows.Input.Key.D1 or System.Windows.Input.Key.NumPad1 => 0,
                System.Windows.Input.Key.D2 or System.Windows.Input.Key.NumPad2 => 1,
                System.Windows.Input.Key.D3 or System.Windows.Input.Key.NumPad3 => 2,
                System.Windows.Input.Key.D4 or System.Windows.Input.Key.NumPad4 => 3,
                System.Windows.Input.Key.D5 or System.Windows.Input.Key.NumPad5 => 4,
                System.Windows.Input.Key.D6 or System.Windows.Input.Key.NumPad6 => 5,
                _ => -1
            };
            if (target >= 0)
            {
                SwitchToPage(target, animate: true);
                e.Handled = true;
            }
        }
    }

    private void ApplyNativeWindowChrome()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        bool dark = _orch.Config.UseDarkTheme;
        bool tinted = _orch.Config.UseTintedGlass;
        // Pixel-for-pixel COLORREF (0x00BBGGRR) match with BrushCanvas across all 4 iOS 27 modes:
        // Light Clear #F2F2F7 -> 0x00F7F2F2 | Light Tinted #E6E8F0 -> 0x00F0E8E6
        // Dark Clear  #0C0D10 -> 0x00100D0C | Dark Tinted  #06070A -> 0x000A0706
        int captionColor = dark
            ? (tinted ? 0x000A0706 : 0x00100D0C)
            : (tinted ? 0x00F0E8E6 : 0x00F7F2F2);
        int textColor = dark ? 0x00FFFFFF : 0x00141111;
        int borderColor = dark ? 0x003A322F : 0x00E8E2E2;
        Win32Native.ApplyWin11WindowChrome(hwnd, dark, captionColor, textColor, borderColor);
    }

    private void StartRadarBreathingAnimation()
    {
        var anim = new DoubleAnimation(0.86, 1.38, TimeSpan.FromMilliseconds(1400))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        var opAnim = new DoubleAnimation(0.32, 0.08, TimeSpan.FromMilliseconds(1400))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        RadarPulseScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        RadarPulseScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
        RadarPulseRing.BeginAnimation(OpacityProperty, opAnim);
    }

    private void StopRadarBreathingAnimation()
    {
        RadarPulseScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        RadarPulseScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        RadarPulseRing.BeginAnimation(OpacityProperty, null);
    }

    /// <summary>
    /// Reduces WPF rendering while hidden. Actual dedicated VRAM depends on the driver.
    /// </summary>
    private void EnterZeroVramHibernation()
    {
        _isWindowHibernating = true;
        StopRadarBreathingAnimation();
        LiquidSpringEngine.SetSuspended(true);
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && HwndSource.FromHwnd(hwnd)?.CompositionTarget is HwndTarget target)
            {
                target.RenderMode = RenderMode.SoftwareOnly;
            }
        }
        catch { }
        GpuVramPriorityEngine.TrimOwnProcessWorkingSet();
    }

    public void RestoreFromTray()
    {
        _isWindowHibernating = false;
        LiquidSpringEngine.SetSuspended(false);
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && HwndSource.FromHwnd(hwnd)?.CompositionTarget is HwndTarget target)
            {
                // Keep SoftwareOnly permanently: 0 MB GPU swapchain footprint & immune to D3D device-lost / TDR UCEERR_RENDERTHREADFAILURE.
                target.RenderMode = RenderMode.SoftwareOnly;
            }
        }
        catch { }

        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        ApplyNativeWindowChrome();
        StartRadarBreathingAnimation();
        UpdateModeSegmentThumb(animate: false);
        if (_lastSnapshot != null)
        {
            RenderTelemetryToUi(_lastSnapshot, animateBars: false);
        }
        if (_currentPageIndex == 5)
        {
            RefreshSessionReportsUi();
        }
    }

    private void BuildTrayMenu()
    {
        if (_trayIcon == null) return;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add($"打开 {AppMetadata.AppName} {AppMetadata.DisplayVersion} 工作台", null, (_, _) => RestoreFromTray());
        menu.Items.Add("查看游玩性能报告", null, (_, _) => Dispatcher.Invoke(() => { RestoreFromTray(); SwitchToPage(5, animate: false); }));
        menu.Items.Add("开启 / 退出 普通游戏模式", null, (_, _) => Task.Run(() => _orch.ToggleManualBoost(BoostMode.Normal)));
        menu.Items.Add("开启 / 退出 PS5 极限主机模式", null, (_, _) => Task.Run(() => _orch.ToggleManualBoost(BoostMode.ExtremePs5)));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("设默认档位：普通游戏模式", null, (_, _) => Dispatcher.Invoke(() => { _orch.SetDefaultBoostMode(BoostMode.Normal); RefreshModeSelectorUi(animate: true); }));
        menu.Items.Add("设默认档位：PS5 极限主机模式", null, (_, _) => Dispatcher.Invoke(() => { _orch.SetDefaultBoostMode(BoostMode.ExtremePs5); RefreshModeSelectorUi(animate: true); }));
        menu.Items.Add("立即整理后台显存与备用内存", null, (_, _) => RunCleanupAsync());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("彻底退出并恢复系统状态", null, (_, _) => ExitApplication());
        _trayIcon.ContextMenuStrip = menu;
    }

    private void ApplyGpuEditionUi()
    {
        Title = AppMetadata.DisplayTitle;
        TxtSidebarVersionFooter.Text = string.IsNullOrEmpty(AppMetadata.EditionBadge)
            ? $"{AppMetadata.AppName} {AppMetadata.DisplayVersion} · 全程 0 显存渲染"
            : $"{AppMetadata.AppName} {AppMetadata.DisplayVersion} · {AppMetadata.EditionBadge}";

        if (!AppMetadata.SupportsAmdAdlx)
        {
            RowExtremeAmdDvr.Visibility = Visibility.Collapsed;
            SepExtremeAmdDvr.Visibility = Visibility.Collapsed;
            RowExtremeCloseRadeonPanel.Visibility = Visibility.Collapsed;
            SepExtremeCloseRadeonPanel.Visibility = Visibility.Collapsed;
            RowAmdAdlxTuning.Visibility = Visibility.Collapsed;
            SepAmdAdlxTuning.Visibility = Visibility.Collapsed;
            RowNvidiaEditionNote.Visibility = Visibility.Visible;
            SepNvidiaEditionNote.Visibility = Visibility.Visible;
        }
    }

    private void InitUiFromConfig()
    {
        _loadingUi = true;
        var c = _orch.Config;
        ChkAutoBoost.IsChecked = c.AutoBoostEnabled;
        ChkAutoUnknown.IsChecked = c.AutoDetectUnknownFullscreenGames;
        ChkAutoGpuOc.IsChecked = c.AutoGpuOverclockOnGameStart;
        ChkMiniHud.IsChecked = c.ShowMiniHudOverlay;
        ChkPs5RtssOsd.IsChecked = c.AutoShowRtssOsdInPs5Mode;
        ChkTransitionBanner.IsChecked = c.ShowModeTransitionBanner;

        ChkExtremeWindowsVram.IsChecked = c.ExtremePurgeWindowsVram;
        ChkExtremeAmdDvr.IsChecked = c.ExtremeDisableAmdDvr;
        ChkExtremeCloseRadeonPanel.IsChecked = c.ExtremeCloseRadeonPanel;
        ChkExtremeCloseWeixin.IsChecked = c.ExtremeCloseWeixin;
        ChkExtremeSuspendExplorer.IsChecked = c.ExtremeSuspendExplorerShell;
        ChkExtremeStageDeck.IsChecked = c.ExtremeSuspendStageDeck;
        ChkExtremeCloseApps.IsChecked = c.ExtremeCloseEntertainmentVramApps;
        ChkExtremeResetGpuChild.IsChecked = c.ExtremeResetAllGpuChildProcesses;
        ChkExtremeMinWin.IsChecked = c.ExtremeMinimizeAllBackgroundWindows;
        ChkExtremePauseSvc.IsChecked = c.ExtremePauseMaintenanceServices;

        ChkFreezeBg.IsChecked = c.FreezeBackgroundAppsOnGameStart;
        ChkAutoThawFocus.IsChecked = c.AutoThawOnWindowFocus;
        ChkGpuVramPriority.IsChecked = c.BoostGameGpuVramPriority;
        ChkReclaimVram.IsChecked = c.ReclaimBackgroundVramOnGameStart;
        ChkUnloadWpVram.IsChecked = c.UnloadWallpaperForVram;
        ChkSuspendStageDeck.IsChecked = c.SuspendStageDeckForVram;
        ChkMinBgGpu.IsChecked = c.MinimizeBackgroundGpuWindows;
        ChkResetSteamGpu.IsChecked = c.ResetBloatedSteamWebHelperGpu;

        ChkPowerPlan.IsChecked = c.SwitchPowerPlan;
        ChkIsolateE.IsChecked = c.IsolateBackgroundToECores;
        ChkEcoQoS.IsChecked = c.EnableBackgroundEcoQoS;
        ChkGameBoost.IsChecked = c.BoostGameProcessPrioritySafe;
        ChkPauseSvc.IsChecked = c.PauseMaintenanceServices;
        ChkTimer05.IsChecked = c.LockTimer05Ms;
        ChkGpuBind.IsChecked = c.BindGameToHighPerfGpu;
        ChkPauseWp.IsChecked = c.PauseWallpaperEngine;
        ChkCloseWpUi.IsChecked = c.CloseWallpaperBrowseUi;
        ChkAutoRam.IsChecked = c.AutoCleanStandbyRam;
        TxtStandbyMb.Text = c.StandbyThresholdMb.ToString();
        TxtFreeMb.Text = c.FreeRamThresholdMb.ToString();

        TxtTopologySub.Text = _orch.PowerEngine.Topology.Summary;
        TxtSidebarVersionFooter.Text = $"{AppMetadata.AppName} {AppMetadata.DisplayVersion} · 全程 0 显存渲染";

        _gamesObs.Clear();
        foreach (var g in _orch.GetGamesSnapshot()) _gamesObs.Add(g);

        RefreshModeSelectorUi(animate: false);
        RefreshGpuOcProfileUi();
        _loadingUi = false;
    }

    private void RefreshGpuOcProfileUi()
    {
        var gameProf = _orch.Config.GpuOcProfile;
        var deskProf = _orch.Config.GpuDesktopProfile;
        if (_orch.GpuTuningEngine.IsAvailable)
        {
            TxtGpuOcProfileSummary.Text = $"游戏超频档：{gameProf.FormatShortSummary()}";
            TxtGpuDesktopProfileSummary.Text = _orch.Config.UseCustomDesktopGpuProfile
                ? $"正常使用档：{deskProf.FormatShortSummary()}"
                : "正常使用档：出厂默认频率与默认功耗";
            BtnSyncGpuOc.IsEnabled = true;
            BtnSyncGpuDesktop.IsEnabled = true;
            BtnResetGpuFactory.IsEnabled = true;
        }
        else
        {
            TxtGpuOcProfileSummary.Text = "未检测到 AMD ADLX 硬件调优接口（仅支持 AMD Radeon 独立显卡）";
            TxtGpuDesktopProfileSummary.Text = string.Empty;
            BtnSyncGpuOc.IsEnabled = false;
            BtnSyncGpuDesktop.IsEnabled = false;
            BtnResetGpuFactory.IsEnabled = false;
        }
    }

    private void InitLiquidGlassPhysics()
    {
        // 1. Sidebar Active Liquid Glass Pill (Interruptible Spring + Velocity-Driven Y-Stretch!)
        _navPillSpring = new LiquidSpring(2.0, dampingRatio: 0.78, response: 0.27, (y, vel) =>
        {
            NavPillSlide.Y = y;
            double stretch = Math.Min(0.14, Math.Abs(vel) * 0.00020);
            NavPillScale.ScaleY = 1.0 + stretch;
            NavPillScale.ScaleX = 1.0 - stretch * 0.22;
        }, () =>
        {
            NavPillScale.ScaleX = 1.0;
            NavPillScale.ScaleY = 1.0;
        });

        // 2. Sidebar Gliding Frosted Hover Lens
        _navHoverYSpring = new LiquidSpring(2.0, dampingRatio: 1.0, response: 0.16, (y, _) => NavHoverSlide.Y = y);
        _navHoverOpSpring = new LiquidSpring(0.0, dampingRatio: 1.0, response: 0.16, (op, _) => NavHoverLens.Opacity = Math.Clamp(op, 0, 1));

        // 3. Top Toolbar Gliding Hover Droplet
        _toolbarHoverXSpring = new LiquidSpring(0.0, dampingRatio: 1.0, response: 0.16, (x, _) => ToolbarHoverX.X = x);
        _toolbarHoverWSpring = new LiquidSpring(86.0, dampingRatio: 1.0, response: 0.16, (w, _) => ToolbarHoverPill.Width = Math.Max(20, w));
        _toolbarHoverOpSpring = new LiquidSpring(0.0, dampingRatio: 1.0, response: 0.16, (op, _) => ToolbarHoverPill.Opacity = Math.Clamp(op, 0, 1));

        // 4. Overview 2-Way Mode Switcher Liquid Droplet (Lift + 1:1 Drag + Rubber-Band + Velocity Stretch!)
        _modeThumbXSpring = new LiquidSpring(0.0, dampingRatio: 0.78, response: 0.27, (x, vel) =>
        {
            ModeThumbTranslate.X = x;
            if (!_modeDragging)
            {
                double stretch = Math.Min(0.11, Math.Abs(vel) * 0.00016);
                ModeThumbScale.ScaleX = 1.0 + stretch;
                ModeThumbScale.ScaleY = 1.0 - stretch * 0.30;
            }
        }, () =>
        {
            if (!_modeDragging)
            {
                ModeThumbScale.ScaleX = 1.0;
                ModeThumbScale.ScaleY = 1.0;
            }
        });

        _modeThumbLiftSpring = new LiquidSpring(0.0, dampingRatio: 0.74, response: 0.20, (lift, _) =>
        {
            if (_modeDragging || lift > 0.005)
            {
                ModeThumbScale.ScaleX = 1.0 + lift * 0.032;
                ModeThumbScale.ScaleY = 1.0 + lift * 0.068;
            }
            else if (_modeThumbXSpring is not { IsActive: true })
            {
                ModeThumbScale.ScaleX = 1.0;
                ModeThumbScale.ScaleY = 1.0;
            }
        });
    }

    private bool _strategyRowsWired;
    private void WireInteractiveStrategyRows()
    {
        if (_strategyRowsWired) return;
        _strategyRowsWired = true;
        if (Page1.Content is not DependencyObject root) return;

        // Automatically elevate every Strategy setting Grid (containing a CheckBox) into a full-row Apple frosted clickable hit target!
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            int count = VisualTreeHelper.GetChildrenCount(cur);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(cur, i);
                if (child is Grid g && g.Children.Count == 2)
                {
                    var cb = g.Children.OfType<System.Windows.Controls.CheckBox>().FirstOrDefault();
                    if (cb != null)
                    {
                        var hoverPill = new Border
                        {
                            CornerRadius = new CornerRadius(11),
                            Margin = new Thickness(-8, -3, -8, -3),
                            Opacity = 0.0,
                            IsHitTestVisible = false
                        };
                        hoverPill.SetResourceReference(Border.BackgroundProperty, "BrushSectionTonalBg");
                        Grid.SetColumnSpan(hoverPill, 2);
                        System.Windows.Controls.Panel.SetZIndex(hoverPill, -1);
                        g.Children.Insert(0, hoverPill);

                        g.Background = System.Windows.Media.Brushes.Transparent;
                        g.Cursor = System.Windows.Input.Cursors.Hand;
                        g.MouseEnter += (_, _) => hoverPill.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(130)));
                        g.MouseLeave += (_, _) => hoverPill.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(160)));
                        g.MouseLeftButtonUp += (s, args) =>
                        {
                            DependencyObject? src = args.OriginalSource as DependencyObject;
                            while (src != null && !ReferenceEquals(src, g))
                            {
                                if (src is System.Windows.Controls.Primitives.ButtonBase || src is System.Windows.Controls.TextBox) return;
                                src = VisualTreeHelper.GetParent(src);
                            }
                            LiquidGlass.FlipToggleWithLiquidMotion(cb);
                            args.Handled = true;
                        };
                        continue;
                    }
                }
                queue.Enqueue(child);
            }
        }
    }

    // --- Sidebar Gliding Hover Lens + iOS 27 Vertical Drag Scrub ---
    private int NavIndexFromPoint(System.Windows.Point pt) => Math.Clamp((int)(pt.Y / 44.0), 0, 5);

    private void NavRail_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_isolatedQaMode) return;
        var pt = e.GetPosition(NavRailGrid);
        int idx = NavIndexFromPoint(pt);

        if (_navScrubbing && e.LeftButton == MouseButtonState.Pressed)
        {
            _navHoverOpSpring?.SetTarget(0.0);
            if (idx != _currentPageIndex)
                SwitchToPage(idx, animate: true);
            return;
        }

        if (idx == _currentPageIndex)
        {
            _navHoverOpSpring?.SetTarget(0.0);
        }
        else
        {
            double targetY = 2.0 + idx * 44.0;
            if (NavHoverLens.Opacity < 0.05) _navHoverYSpring?.Snap(targetY);
            else _navHoverYSpring?.SetTarget(targetY);
            _navHoverOpSpring?.SetTarget(0.82);
        }
    }

    private void NavRail_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _navHoverOpSpring?.SetTarget(0.0);
    }

    private void NavRail_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_isolatedQaMode) return;
        _navScrubbing = true;
        // Subtle tactile squeeze of active glass pill on touch-down
        NavPillScale.ScaleX = 0.98;
        NavPillScale.ScaleY = 0.95;
    }

    private void NavRail_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _navScrubbing = false;
        if (_navPillSpring is not { IsActive: true })
        {
            NavPillScale.ScaleX = 1.0;
            NavPillScale.ScaleY = 1.0;
        }
    }

    // --- Top Capsule Toolbar Sliding Hover Droplet ---
    private void ToolbarClusterBtn_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_isolatedQaMode || sender is not FrameworkElement btn) return;
        var pos = btn.TranslatePoint(new System.Windows.Point(0, 0), ToolbarLeftCluster);
        if (ToolbarHoverPill.Opacity < 0.05)
        {
            _toolbarHoverXSpring?.Snap(pos.X);
            _toolbarHoverWSpring?.Snap(btn.ActualWidth);
        }
        else
        {
            _toolbarHoverXSpring?.SetTarget(pos.X);
            _toolbarHoverWSpring?.SetTarget(btn.ActualWidth);
        }
        _toolbarHoverOpSpring?.SetTarget(0.95);
    }

    private void ToolbarLeftCluster_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _toolbarHoverOpSpring?.SetTarget(0.0);
    }

    // --- Overview 2-Way Mode Switcher: Press Lift + 1:1 Drag + Rubber-Band + Velocity Projection ---
    private void ModeSegment_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_isolatedQaMode) return;
        double halfW = ModeSegmentInnerGrid.ActualWidth / 2.0;
        if (halfW <= 2) return;

        var pt = e.GetPosition(ModeSegmentInnerGrid);
        _modeDragging = true;
        _modeDragMoved = false;
        _modeDragStartX = pt.X;
        _modeLastMoveX = pt.X;
        _modeLastMoveTicks = Stopwatch.GetTimestamp();
        _modeDragVelocity = 0;
        _modeThumbStartX = _modeThumbXSpring?.Value ?? (_orch.Config.DefaultBoostMode == BoostMode.ExtremePs5 ? halfW : 0.0);

        // Instant Liquid Glass droplet lift & optical magnification on press!
        _modeThumbLiftSpring?.SetTarget(1.0);
        ModeSegmentOuter.CaptureMouse();
        e.Handled = true;
    }

    private void ModeSegment_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_modeDragging) return;
        double halfW = ModeSegmentInnerGrid.ActualWidth / 2.0;
        if (halfW <= 2) return;

        var pt = e.GetPosition(ModeSegmentInnerGrid);
        double dx = pt.X - _modeDragStartX;
        if (Math.Abs(dx) > 5.0) _modeDragMoved = true;

        long now = Stopwatch.GetTimestamp();
        double dt = (now - _modeLastMoveTicks) / (double)Stopwatch.Frequency;
        if (dt > 0.002)
        {
            double instVel = (pt.X - _modeLastMoveX) / dt;
            _modeDragVelocity = _modeDragVelocity * 0.55 + instVel * 0.45;
            _modeLastMoveX = pt.X;
            _modeLastMoveTicks = now;
        }

        if (_modeDragMoved)
        {
            double raw = _modeThumbStartX + dx;
            double x;
            if (raw < 0)
                x = LiquidSpring.RubberBand(raw, 48.0, 0.45);
            else if (raw > halfW)
                x = halfW + LiquidSpring.RubberBand(raw - halfW, 48.0, 0.45);
            else
                x = raw;
            _modeThumbXSpring?.SetValueImmediateKeepVelocity(x, _modeDragVelocity);
        }
    }

    private void ModeSegment_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_modeDragging) return;
        _modeDragging = false;
        if (ModeSegmentOuter.IsMouseCaptured) ModeSegmentOuter.ReleaseMouseCapture();
        _modeThumbLiftSpring?.SetTarget(0.0);

        double halfW = ModeSegmentInnerGrid.ActualWidth / 2.0;
        if (halfW <= 2) return;

        BoostMode targetMode;
        if (_modeDragMoved)
        {
            double curX = _modeThumbXSpring?.Value ?? 0;
            double projected = curX + LiquidSpring.Project(_modeDragVelocity, 0.990);
            targetMode = projected >= halfW * 0.5 ? BoostMode.ExtremePs5 : BoostMode.Normal;
        }
        else
        {
            double clickX = e.GetPosition(ModeSegmentInnerGrid).X;
            targetMode = clickX >= halfW ? BoostMode.ExtremePs5 : BoostMode.Normal;
        }

        bool changed = _orch.Config.DefaultBoostMode != targetMode;
        if (changed)
            _orch.SetDefaultBoostMode(targetMode);

        double targetX = targetMode == BoostMode.ExtremePs5 ? halfW : 0.0;
        _modeThumbXSpring?.SetTarget(targetX, impulseVelocity: _modeDragMoved ? _modeDragVelocity * 0.45 : null);
        RefreshModeSelectorUi(animate: true);

        if (changed)
        {
            ShowInlineToast(targetMode == BoostMode.ExtremePs5
                ? "全局默认档位已设为：PS5 极限主机模式"
                : "全局默认档位已设为：普通游戏模式");
        }
        e.Handled = true;
    }

    private void ModeSegment_LostCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_modeDragging) return;
        _modeDragging = false;
        _modeThumbLiftSpring?.SetTarget(0.0);
        UpdateModeSegmentThumb(animate: true);
    }

    // --- Interactive VRAM Spectrum Segment & Legend Cross-Highlight ---
    private void VramBucket_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_isolatedQaMode || sender is not FrameworkElement fe || !int.TryParse(fe.Tag?.ToString(), out int idx)) return;
        SetVramHighlightBucket(idx);
    }

    private void VramBucket_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_isolatedQaMode) return;
        SetVramHighlightBucket(-1);
    }

    private void SetVramHighlightBucket(int activeIdx)
    {
        FrameworkElement[] segs = { SegVramGame, SegVramSys, SegVramOther, SegVramReclaim };
        FrameworkElement[] legs = { LegendItemGame, LegendItemSys, LegendItemOther, LegendItemReclaim };
        for (int i = 0; i < 4; i++)
        {
            double op = (activeIdx < 0 || activeIdx == i) ? 1.0 : 0.36;
            segs[i].BeginAnimation(OpacityProperty, new DoubleAnimation(op, TimeSpan.FromMilliseconds(140)));
            legs[i].BeginAnimation(OpacityProperty, new DoubleAnimation(op, TimeSpan.FromMilliseconds(140)));
        }
        LegendItemFree.BeginAnimation(OpacityProperty, new DoubleAnimation(activeIdx < 0 ? 1.0 : 0.42, TimeSpan.FromMilliseconds(140)));
    }

    // --- Seamless 220ms Optical Crossfade on Light/Dark & Clear/Tinted Switch ---
    private void RunThemeCrossfadeTransition(Action applyThemeChanges)
    {
        if (_isolatedQaMode || _isWindowHibernating || !IsVisible || RootLayoutGrid.ActualWidth < 20)
        {
            applyThemeChanges();
            return;
        }
        try
        {
            var dpi = VisualTreeHelper.GetDpi(RootLayoutGrid);
            int w = Math.Max(1, (int)Math.Ceiling(RootLayoutGrid.ActualWidth * dpi.DpiScaleX));
            int h = Math.Max(1, (int)Math.Ceiling(RootLayoutGrid.ActualHeight * dpi.DpiScaleY));
            var rtb = new RenderTargetBitmap(w, h, 96.0 * dpi.DpiScaleX, 96.0 * dpi.DpiScaleY, PixelFormats.Pbgra32);
            rtb.Render(RootLayoutGrid);
            rtb.Freeze();

            ThemeCrossfadeOverlay.BeginAnimation(OpacityProperty, null);
            ThemeCrossfadeOverlay.Source = rtb;
            ThemeCrossfadeOverlay.Opacity = 1.0;
            ThemeCrossfadeOverlay.Visibility = Visibility.Visible;

            applyThemeChanges();

            var fade = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fade.Completed += (_, _) =>
            {
                ThemeCrossfadeOverlay.Visibility = Visibility.Collapsed;
                ThemeCrossfadeOverlay.Source = null;
            };
            ThemeCrossfadeOverlay.BeginAnimation(OpacityProperty, fade);
        }
        catch
        {
            ThemeCrossfadeOverlay.Visibility = Visibility.Collapsed;
            ThemeCrossfadeOverlay.Source = null;
            applyThemeChanges();
        }
    }

    private void ModeSegmentGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateModeSegmentThumb(animate: false);
    }

    private void UpdateModeSegmentThumb(bool animate)
    {
        double halfW = ModeSegmentInnerGrid.ActualWidth / 2.0;
        if (halfW <= 1) return;
        double targetX = _orch.Config.DefaultBoostMode == BoostMode.ExtremePs5 ? halfW : 0.0;

        if (!animate || _isWindowHibernating || _isolatedQaMode)
        {
            _modeThumbXSpring?.Snap(targetX);
            ModeThumbScale.ScaleX = 1.0;
            ModeThumbScale.ScaleY = 1.0;
        }
        else
        {
            _modeThumbXSpring?.SetTarget(targetX);
        }
    }

    private void RefreshModeSelectorUi(bool animate)
    {
        bool isExtremeDefault = _orch.Config.DefaultBoostMode == BoostMode.ExtremePs5;
        UpdateModeSegmentThumb(animate);

        if (isExtremeDefault)
        {
            ModeSegmentThumb.BorderBrush = ResBrush("BrushGlassOuterEdge");
            SegNormalLabel.FontWeight = FontWeights.Medium;
            SegNormalLabel.Foreground = ResBrush("BrushTextSecondary");
            SegNormalIcon.Fill = ResBrush("BrushTextMuted");

            SegExtremeLabel.FontWeight = FontWeights.Bold;
            SegExtremeLabel.Foreground = ResBrush("BrushVermilion");
            SegExtremeIcon.Stroke = ResBrush("BrushVermilion");

            TxtModeProfileDesc.Text = "当前全局默认【PS5 极限主机模式】：启动列表内未单独设档的游戏均直接使用该档位策略，深度榨干 Windows 透明合成与无窗 UWP 显存、关录屏与面板（保留超频）、清零浏览器 GPU 子进程，退游戏按账本恢复。";
        }
        else
        {
            ModeSegmentThumb.BorderBrush = ResBrush("BrushGlassOuterEdge");
            SegNormalLabel.FontWeight = FontWeights.Bold;
            SegNormalLabel.Foreground = ResBrush("BrushCobalt");
            SegNormalIcon.Fill = ResBrush("BrushCobalt");

            SegExtremeLabel.FontWeight = FontWeights.Medium;
            SegExtremeLabel.Foreground = ResBrush("BrushTextSecondary");
            SegExtremeIcon.Stroke = ResBrush("BrushTextMuted");

            TxtModeProfileDesc.Text = "当前全局默认【普通游戏模式】：按选项保留桌面与分组、暂退壁纸并冻结闲置后台。单款游戏可在游戏库单独设档，实际显存收益以执行后的有效采样为准。";
        }
    }

    private void UpdateAdminBadge()
    {
        if (_orch.IsAdmin)
        {
            TxtElevateLabel.Text = "管理员满权限已激活";
            BtnElevate.IsEnabled = false;
            BtnElevate.Opacity = 1.0;
            TxtElevateLabel.Foreground = ResBrush("BrushEmerald");
            BtnElevate.BorderBrush = ResBrush("BrushEmeraldBorder");
            BtnElevate.Background = ResBrush("BrushEmeraldSoft");
            IconElevatePath.Stroke = ResBrush("BrushEmerald");
        }
        else
        {
            TxtElevateLabel.Text = "以管理员权限重启";
            BtnElevate.IsEnabled = true;
            TxtElevateLabel.Foreground = ResBrush("BrushAmber");
            IconElevatePath.Stroke = ResBrush("BrushAmber");
        }
    }

    private void UpdateThemeUiText()
    {
        bool dark = _orch.Config.UseDarkTheme;
        bool tinted = _orch.Config.UseTintedGlass;

        TxtThemeBtn.Text = dark ? "浅色" : "深色";
        IconThemePath.Data = (Geometry)FindResource(dark ? "IconSun" : "IconTheme");
        IconThemePath.Stroke = dark ? ResBrush("BrushAmber") : ResBrush("BrushTextSecondary");
        ThemeActivePill.Background = dark ? ResBrush("BrushGlassPillActive") : System.Windows.Media.Brushes.Transparent;
        ThemeActivePill.BorderBrush = dark ? ResBrush("BrushGlassOuterEdge") : System.Windows.Media.Brushes.Transparent;
        TxtThemeBtn.Foreground = dark ? ResBrush("BrushTextPrimary") : ResBrush("BrushTextSecondary");
        TxtThemeBtn.FontWeight = dark ? FontWeights.SemiBold : FontWeights.Medium;

        TxtGlassBtn.Text = tinted ? "柔雾" : "通透";
        IconGlassPath.Stroke = tinted ? ResBrush("BrushCobalt") : ResBrush("BrushTextSecondary");
        GlassClarityActivePill.Background = tinted ? ResBrush("BrushGlassPillActive") : System.Windows.Media.Brushes.Transparent;
        GlassClarityActivePill.BorderBrush = tinted ? ResBrush("BrushGlassOuterEdge") : System.Windows.Media.Brushes.Transparent;
        TxtGlassBtn.Foreground = tinted ? ResBrush("BrushTextPrimary") : ResBrush("BrushTextSecondary");
        TxtGlassBtn.FontWeight = tinted ? FontWeights.SemiBold : FontWeights.Medium;
    }

    private void SaveUiConfig()
    {
        if (!_isolatedQaMode && !_reallyExiting) _orch.Config.Save();
    }

    private void ShowRecoveryWarning()
    {
        string warning = _orch.RecoveryWarning;
        if (string.IsNullOrWhiteSpace(warning))
        {
            if (!string.IsNullOrEmpty(_lastRecoveryWarning))
            {
                _toastDismissTimer.Stop();
                HideInlineToast();
                TxtModeStatus.ToolTip = null;
            }
            _lastRecoveryWarning = string.Empty;
            return;
        }
        ShowInlineToast(warning);
        TxtModeStatus.Text = "仍有项目待恢复 · 请查看提示与日志";
        TxtModeStatus.ToolTip = warning;
        TxtModeStatus.Foreground = ResBrush("BrushAmber");
        if (!_isolatedQaMode && !IsVisible && _trayIcon != null && warning != _lastRecoveryWarning)
        {
            try { _trayIcon.ShowBalloonTip(10000, $"{AppMetadata.AppName} 仍有项目待恢复", warning, Forms.ToolTipIcon.Warning); } catch { }
        }
        _lastRecoveryWarning = warning;
    }

    private void ShowInlineToast(string message)
    {
        if (_reallyExiting) return;
        string warning = _orch.RecoveryWarning;
        bool hasWarning = !string.IsNullOrWhiteSpace(warning);
        TxtInlineToast.Text = hasWarning ? "仍有项目待恢复 · " + warning : message;
        TxtInlineToast.ToolTip = TxtInlineToast.Text;
        IconInlineToast.Data = (Geometry)FindResource(hasWarning ? "IconAlert" : "IconCheck");
        IconInlineToast.Stroke = new SolidColorBrush(hasWarning
            ? System.Windows.Media.Color.FromRgb(0xFF, 0x9F, 0x0A)
            : System.Windows.Media.Color.FromRgb(0x30, 0xD1, 0x58));
        _toastDismissTimer.Stop();
        if (_isolatedQaMode)
        {
            InlineToastCard.Opacity = 1;
            InlineToastSlide.Y = 0;
            InlineToastScale.ScaleX = 1.0;
            InlineToastScale.ScaleY = 1.0;
            return;
        }
        var springEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.28 };
        var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        InlineToastCard.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = fadeEase });
        InlineToastSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = springEase });
        InlineToastScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.86, 1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = springEase });
        InlineToastScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.86, 1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = springEase });
        if (!hasWarning) _toastDismissTimer.Start();
    }

    private void HideInlineToast()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        InlineToastCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        InlineToastSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 12, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        InlineToastScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.92, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        InlineToastScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.92, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
    }

    private void OnBoostTransitionBanner(BoostTransitionEventArgs args)
    {
        if (_isolatedQaMode || _reallyExiting) return;
        ShowRecoveryWarning();
        if (_orch.Config.ShowModeTransitionBanner)
        {
            ModeBannerWindow.ShowTransition(args, recoveryWarning: _orch.RecoveryWarning);
        }

        // In PS5 Extreme Mode for a real game (ActiveGamePid > 0), switch FullThrottle UI itself to 0 MB software hibernation;
        // when exiting PS5 mode, automatically restore the window if we hibernated it!
        if (args.IsActivated && args.Mode == BoostMode.ExtremePs5)
        {
            if (!IsVisible)
            {
                EnterZeroVramHibernation();
            }
            else if (_orch.ActiveGamePid > 0 && WindowState != WindowState.Minimized)
            {
                _autoHibernatedForPs5Game = true;
                EnterZeroVramHibernation();
                WindowState = WindowState.Minimized;
            }
        }
        else if (!args.IsActivated && _autoHibernatedForPs5Game)
        {
            _autoHibernatedForPs5Game = false;
            RestoreFromTray();
        }
    }

    private void UpdateBoostStateUi()
    {
        if (_reallyExiting) return;

        bool nowActive = _orch.IsBoostActive;
        bool justExitedBoost = _wasBoostActiveLastCheck && !nowActive;
        _wasBoostActiveLastCheck = nowActive;

        string peakNote = _orch.PeakSessionReclaimedMb >= 20
            ? $" · 采样最大下降 {_orch.PeakSessionReclaimedMb:F0} MB"
            : "";
        TxtSessionStats.Text = $"本次运行护航 {_orch.SessionBoostCount} 次{peakNote}";

        if (nowActive)
        {
            bool isPs5 = _orch.ActiveBoostMode == BoostMode.ExtremePs5;
            Brush modeBrush = isPs5 ? ResBrush("BrushVermilion") : ResBrush("BrushCobalt");
            Brush softBrush = isPs5 ? ResBrush("BrushVermilionSoft") : ResBrush("BrushCobaltSoft");
            Brush borderBrush = isPs5 ? ResBrush("BrushVermilionBorder") : ResBrush("BrushCobaltBorder");

            StatusDot.Fill = modeBrush;
            RadarPulseRing.Fill = modeBrush;
            TopActiveModeBadge.Background = softBrush;
            TopActiveModeBadge.BorderBrush = borderBrush;
            TxtModeStatus.Foreground = modeBrush;

            string modeTag = isPs5 ? "PS5 极限主机模式运行中" : "普通满血模式运行中";
            TxtModeStatus.Text = $"{modeTag} · {_orch.ActiveGameName}";
            TxtSidebarStateTitle.Text = isPs5 ? "PS5 极限主机态" : "普通满血护航中";
            UpdateSidebarElapsedText();

            if (isPs5)
            {
                TxtBtnManualExtreme.Text = "退出 PS5 极限并还原";
                TxtBtnManualNormal.Text = "切回普通模式";
            }
            else
            {
                TxtBtnManualNormal.Text = "退出满血并还原";
                TxtBtnManualExtreme.Text = "升级至 PS5 极限";
            }

            string trayTip = isPs5
                ? $"{AppMetadata.AppName} PS5 极限中: {_orch.ActiveGameName}"
                : $"{AppMetadata.AppName} 普通满血: {_orch.ActiveGameName}";
            TryUpdateTrayIcon(isPs5 ? _extremePs5Icon : _normalBoostIcon, trayTip, rebindTray: false);

            if (_orch.Config.ShowMiniHudOverlay && !_isolatedQaMode)
            {
                _miniHud.ShowAnimated();
            }
            else if (!_orch.Config.ShowMiniHudOverlay && _miniHud.IsVisible)
            {
                _miniHud.Hide();
            }
        }
        else
        {
            Brush idleBrush = _orch.Config.AutoBoostEnabled ? ResBrush("BrushCobalt") : ResBrush("BrushTextMuted");
            StatusDot.Fill = idleBrush;
            RadarPulseRing.Fill = idleBrush;
            TopActiveModeBadge.Background = _orch.Config.AutoBoostEnabled ? ResBrush("BrushCobaltSoft") : ResBrush("BrushWell");
            TopActiveModeBadge.BorderBrush = _orch.Config.AutoBoostEnabled ? ResBrush("BrushCobaltBorder") : ResBrush("BrushBorder");
            TxtModeStatus.Foreground = idleBrush;

            string defTag = _orch.Config.DefaultBoostMode == BoostMode.ExtremePs5
                ? "默认 PS5 极限"
                : "默认普通模式";
            TxtModeStatus.Text = _orch.Config.AutoBoostEnabled ? $"待机监控 · {defTag}" : "监控已暂停";

            TxtSidebarStateTitle.Text = _orch.Config.AutoBoostEnabled ? "待机护航已就绪" : "自动监控已暂停";
            TxtSidebarStateSub.Text = _orch.Config.AutoBoostEnabled ? "启动列表游戏自动拉满" : "可在策略页重新开启";

            TxtBtnManualNormal.Text = "开启普通模式";
            TxtBtnManualExtreme.Text = "开启 PS5 极限模式";

            // Only rebind tray icon right after exiting boost (in case Explorer taskbar restarted), NEVER on routine setting clicks!
            TryUpdateTrayIcon(_idleIcon, $"{AppMetadata.AppName} {AppMetadata.DisplayVersion} 双档守护（待机监控中）", rebindTray: justExitedBoost);

            if (_miniHud.IsVisible) _miniHud.Hide();
        }

        RefreshModeSelectorUi(animate: false);
        ShowRecoveryWarning();
    }

    private void UpdateSidebarElapsedText()
    {
        if (!_orch.IsBoostActive) return;
        string gameShort = string.IsNullOrWhiteSpace(_orch.ActiveGameName) ? "全局加速" : _orch.ActiveGameName;
        if (_orch.BoostActivatedAt.HasValue)
        {
            var span = DateTime.Now - _orch.BoostActivatedAt.Value;
            string dur = span.TotalHours >= 1
                ? $"{(int)span.TotalHours:D2}:{span.Minutes:D2}:{span.Seconds:D2}"
                : $"{span.Minutes:D2}:{span.Seconds:D2}";
            TxtSidebarStateSub.Text = $"{dur} · {gameShort}";
        }
        else
        {
            TxtSidebarStateSub.Text = gameShort;
        }
    }

    private void TryUpdateTrayIcon(System.Drawing.Icon? icon, string text, bool rebindTray)
    {
        if (_reallyExiting || _trayIcon == null) return;
        try
        {
            if (icon != null) _trayIcon.Icon = icon;
            _trayIcon.Text = text.Length > 63 ? text[..63] : text;
            if (rebindTray)
            {
                _trayIcon.Visible = false;
                _trayIcon.Visible = true;
            }
        }
        catch { }
    }

    private void OnEngineTelemetry(TelemetrySnapshot s)
    {
        if (_reallyExiting) return;
        _lastSnapshot = s;

        if (_orch.IsBoostActive && _orch.Config.ShowMiniHudOverlay && !_isolatedQaMode)
        {
            if (!_miniHud.IsVisible) _miniHud.ShowAnimated();
            _miniHud.UpdateHud(_orch.ActiveGameName, _orch.ActiveBoostMode, s);
        }

        // Skip visual updates while the main window is hidden.
        if (_isWindowHibernating || !IsVisible)
            return;

        if (_currentPageIndex == 5 && _showingLiveReportPreview && _orch.SessionReports.IsRecording)
        {
            var live = _orch.SessionReports.GetLiveSessionPreview();
            if (live != null) RenderReportDetail(live, isLivePreview: true);
        }

        RenderTelemetryToUi(s, animateBars: !_isolatedQaMode);
    }

    private void RenderTelemetryToUi(TelemetrySnapshot s, bool animateBars)
    {
        if (_orch.IsBoostActive)
            UpdateSidebarElapsedText();

        // 1. CPU & Sparkline
        TxtCpuLoad.Text = $"{s.CpuTotalLoadPct:F0}%";
        double displayGhz = (s.CpuPeakPCoreMhz > 0 ? s.CpuPeakPCoreMhz : s.CpuAvgClockMhz) / 1000.0;
        TxtCpuClock.Text = displayGhz > 0 ? $"{displayGhz:F2} GHz" : "-- GHz";
        TxtCpuName.Text = s.CpuPeakPCoreMhz > 0
            ? $"均值 {s.CpuAvgClockMhz / 1000.0:F2} GHz · {s.CpuName}"
            : s.CpuName;
        TxtTopHog.Text = s.TopBackgroundHog;
        TxtTopHog.Foreground = s.HasActiveBackgroundHog ? ResBrush("BrushAmber") : ResBrush("BrushEmerald");
        DrawSparkline(CpuSparkCanvas, CpuSparkLine, CpuSparkFill, s.CpuLoadHistory, minVal: 0, fixedMaxVal: 100);

        // 2. GPU & Sparkline
        var liveVram = s.LiveVramBreakdown;
        bool vramFresh = liveVram != null && liveVram.IsFresh() && liveVram.AdapterUsageMeasured && liveVram.TotalAdapterMb > 0;
        string vramBrief = vramFresh
            ? $"显存 {liveVram!.TotalDedicatedMb / 1024.0:F2}/{liveVram.TotalAdapterMb / 1024.0:F1} GB"
            : $"显存暂不可用（{liveVram?.MeasurementStatus ?? "等待采样"}）";

        if (s.IsAmdAdlActive)
        {
            TxtGpuPower.Text = $"{s.GpuPowerW} W";
            TxtGpuClock.Text = s.GpuPeakPowerW > s.GpuPowerW + 30
                ? $"  {s.GpuClockMhz} MHz (30s峰 {s.GpuPeakPowerW} W)"
                : $"  {s.GpuClockMhz} MHz";
            TxtGpuTemp.Text = s.GpuHotspotTempC > 0
                ? $"{s.GpuEdgeTempC}°C / 热点 {s.GpuHotspotTempC}°C"
                : $"{s.GpuEdgeTempC}°C";
            string voltPart = s.GpuVoltageMv > 0 ? $" · {s.GpuVoltageMv} mV" : string.Empty;
            TxtGpuActivity.Text = $"{vramBrief} · 负载 {s.GpuActivityPct}%{voltPart}";
            DrawSparkline(GpuSparkCanvas, GpuSparkLine, GpuSparkFill, s.GpuPowerHistory, minVal: 0, fixedMaxVal: 380);
        }
        else
        {
            TxtGpuPower.Text = $"{s.GpuWin3DUtilPct:F0}%";
            TxtGpuClock.Text = "  3D 负载";
            TxtGpuTemp.Text = s.GpuName;
            TxtGpuActivity.Text = $"{vramBrief} · 后台大户: {s.GpuVramTopHog}";
            DrawSparkline(GpuSparkCanvas, GpuSparkLine, GpuSparkFill, s.GpuPowerHistory, minVal: 0, fixedMaxVal: 100);
        }

        if (_orch.IsBoostActive && !string.IsNullOrEmpty(s.GameGpuPriorityLabel))
        {
            string freedPart = s.LastVramReclaimedMb >= 20 ? $" · 采样下降 {s.LastVramReclaimedMb:F0} MB" : "";
            string ocPart = _orch.GpuTuningEngine.IsOcAppliedByUs ? " · 显卡已自动超频" : "";
            TxtAmdOc.Text = $"游戏显存等级: {s.GameGpuPriorityLabel}{freedPart}{ocPart}";
            TxtAmdOc.Foreground = ResBrush("BrushEmerald");
        }
        else
        {
            TxtAmdOc.Text = s.AmdOcSummary;
            TxtAmdOc.Foreground = s.AmdOcResetWarning ? ResBrush("BrushAmber") : ResBrush("BrushCobalt");
        }

        // 3. 16 GB VRAM Spectrum & PS5 Headroom Estimator
        RenderVramSpectrum(s, animateBars);

        // 4. Physical Memory & Timer Precision
        TxtRamUsed.Text = $"{s.RamUsedGb:F1} / {s.RamTotalGb:F1} GB";
        TxtRamStandby.Text = s.StandbyExactAvailable
            ? $"空闲 {s.RamFreeGb:F1} GB · Standby 备用缓存 {s.RamStandbyGb:F1} GB"
            : $"可用物理内存 {s.RamFreeGb:F1} GB（管理员模式可读取精确 Standby）";

        double ramTrackW = RamBarTrack.ActualWidth;
        if (ramTrackW > 10 && s.RamTotalGb > 0)
        {
            double targetRamW = Math.Clamp((s.RamUsedGb / s.RamTotalGb) * ramTrackW, 4, ramTrackW);
            AnimateWidth(RamBarFill, targetRamW, animateBars);
        }

        TxtTimerRes.Text = $"{s.TimerResolutionMs:F3} ms";
        bool timerFast = s.TimerResolutionMs <= 1.05;
        TxtTimerRes.Foreground = timerFast ? ResBrush("BrushEmerald") : ResBrush("BrushTextSecondary");
        TimerBadge.Background = timerFast ? ResBrush("BrushEmeraldSoft") : ResBrush("BrushWell");

        TxtPurgeStat.Text = _orch.TimerMemEngine.TotalStandbyPurgeCount > 0
            ? $"已应急清理 {_orch.TimerMemEngine.TotalStandbyPurgeCount} 次 · 累计释放 {_orch.TimerMemEngine.TotalFreedStandbyGb:F2} GB"
            : (_orch.IsAdmin ? "ISLC 备用内存守卫已就绪（5 分钟防抖冷却）" : "管理员启动可开启内核级 Standby 清理");

        // 5. Health & Security Guard
        TxtIsolatedCount.Text = $"冻结 {s.FrozenAppCount} · 限流 {s.IsolatedCpuCount} · 降权 {s.DemotedGpuCount}";
        if (s.WheaRuntimeErrorCount == 0)
        {
            TxtWheaHealth.Text = "WHEA 0 报错";
            TxtWheaHealth.Foreground = ResBrush("BrushEmerald");
        }
        else
        {
            TxtWheaHealth.Text = $"WHEA {s.WheaRuntimeErrorCount} 条硬件预警";
            TxtWheaHealth.Foreground = ResBrush("BrushVermilion");
        }
        TxtPowerPlan.Text = $"当前电源方案：{s.ActivePowerPlanName}";
        TxtWuWaHint.Text = s.WuWaHealthHint;

        TxtVramDiagSummary.Text = $"{vramBrief} · 开机自启：{_cachedAutoStartText}";
    }

    private void VramSpectrumTrack_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_lastSnapshot != null && !_isWindowHibernating)
            RenderVramSpectrum(_lastSnapshot, animateBars: false);
    }

    private void RenderVramSpectrum(TelemetrySnapshot s, bool animateBars)
    {
        var vb = s.LiveVramBreakdown;
        bool usable = vb != null && vb.IsFresh() && vb.AdapterUsageMeasured &&
            double.IsFinite(vb.TotalAdapterMb) && vb.TotalAdapterMb > 0;
        TxtTotalVramCap.Text = vb != null && vb.TotalAdapterMb > 0
            ? $"/ {vb.TotalAdapterMb / 1024.0:F1} GB 总显存" : "/ 总容量待确认";
        if (!usable)
        {
            string status = vb?.MeasurementStatus ?? "正在等待适配器采样";
            string age = vb?.IsCached == true ? "缓存数据，未作为实时值使用" : "采样不可用或已过期";
            TxtEstPs5AvailGb.Text = "-- GB";
            TxtVramSpectrumSummary.Text = $"{age} · {status}";
            TxtVramSpectrumSummary.ToolTip = TxtVramSpectrumSummary.Text;
            TxtLegendGame.Text = "游戏独占 -- MB";
            TxtLegendSys.Text = "系统与DWM -- MB";
            TxtLegendOther.Text = "保护常驻 -- MB";
            TxtLegendReclaim.Text = "可整理后台 -- MB";
            TxtLegendFree.Text = "当前空闲 -- MB";
            AnimateWidth(SegVramGame, 0, false);
            AnimateWidth(SegVramSys, 0, false);
            AnimateWidth(SegVramOther, 0, false);
            AnimateWidth(SegVramReclaim, 0, false);
            TxtDwmStatusTitle.Text = "DWM 合成器 · 等待有效采样";
            TxtDwmStatusTitle.Foreground = ResBrush("BrushTextMuted");
            TxtDwmStatusSub.Text = status;
            DwmHealthCard.Background = ResBrush("BrushWell");
            ListTopVramPills.ItemsSource = new[] { "显存采样恢复后显示进程占用" };
            return;
        }

        double totalMb = vb!.TotalAdapterMb;
        double estMb = vb.EstimatedPs5AvailableMb;
        TxtEstPs5AvailGb.Text = $"约 {estMb / 1024.0:F2} GB";
        TxtEstPs5AvailGb.ToolTip = _orch.IsBoostActive && _orch.ActiveBoostMode == BoostMode.ExtremePs5
            ? "当前已处于 PS5 极限主机模式：显示实时空闲显存 + 游戏已分配显存，不再重复叠加预测值。"
            : "当前空闲 + 游戏已占用 + 已识别可整理后台的 85%（按实测回收率校准，DWM 底噪不虚报节省）。";
        TxtVramSpectrumSummary.Text = $"已用 {vb.TotalDedicatedMb / 1024.0:F2} / {totalMb / 1024.0:F1} GB · 当前空闲 {vb.FreeDedicatedMb / 1024.0:F2} GB";
        TxtVramSpectrumSummary.ToolTip = vb.MeasurementStatus;
        TxtLegendGame.Text = $"游戏独占 {vb.GameDedicatedMb:F0} MB";
        TxtLegendSys.Text = $"系统与DWM {vb.SystemDwmDedicatedMb:F0} MB";
        TxtLegendOther.Text = $"保护常驻 {vb.OtherBgDedicatedMb:F0} MB";
        TxtLegendReclaim.Text = $"可整理后台 {vb.ReclaimableBgDedicatedMb:F0} MB";
        TxtLegendFree.Text = $"当前空闲 {vb.FreeDedicatedMb:F0} MB";
        double trackW = VramSpectrumTrack.ActualWidth;
        if (trackW > 20)
        {
            double game = Math.Max(0, vb.GameDedicatedMb / totalMb * trackW);
            double system = Math.Max(0, vb.SystemDwmDedicatedMb / totalMb * trackW);
            double other = Math.Max(0, vb.OtherBgDedicatedMb / totalMb * trackW);
            double reclaim = Math.Max(0, vb.ReclaimableBgDedicatedMb / totalMb * trackW);
            double sum = game + system + other + reclaim;
            double scale = sum > trackW ? trackW / sum : 1;
            double gw = game * scale, sw = system * scale, ow = other * scale, rw = reclaim * scale;
            SegVramGame.Margin = gw > 2 ? new Thickness(0, 0, 2, 0) : new Thickness(0);
            SegVramSys.Margin = sw > 2 ? new Thickness(0, 0, 2, 0) : new Thickness(0);
            SegVramOther.Margin = ow > 2 ? new Thickness(0, 0, 2, 0) : new Thickness(0);
            SegVramReclaim.Margin = rw > 2 ? new Thickness(0, 0, 2, 0) : new Thickness(0);
            AnimateWidth(SegVramGame, Math.Max(0, gw - (gw > 2 ? 2 : 0)), animateBars);
            AnimateWidth(SegVramSys, Math.Max(0, sw - (sw > 2 ? 2 : 0)), animateBars);
            AnimateWidth(SegVramOther, Math.Max(0, ow - (ow > 2 ? 2 : 0)), animateBars);
            AnimateWidth(SegVramReclaim, Math.Max(0, rw - (rw > 2 ? 2 : 0)), animateBars);
        }
        bool dwmHigh = vb.DwmOnlyDedicatedMb >= 1400;
        TxtDwmStatusTitle.Text = $"DWM 合成占用 {vb.DwmOnlyDedicatedMb:F0} MB{(dwmHigh ? " · 可清洗" : "")}";
        TxtDwmStatusTitle.Foreground = dwmHigh ? ResBrush("BrushAmber") : ResBrush("BrushTextPrimary");
        TxtDwmStatusSub.Text = _orch.IsBoostActive && _orch.ActiveGamePid > 0
            ? "游戏进行中 · 无损表面修剪"
            : (_orch.IsAdmin ? "无游戏 ≥800MB 可重置" : "清理系统浮层 · 深度重置");
        TxtDwmStatusSub.ToolTip = "桌面空闲且管理员权限下，当 DWM ≥ 800 MB 时点「清洗 DWM」可安全刷新桌面合成器释放多小时累积的合成显存泄漏；游戏进行中自动切换为无损表面修剪。";
        DwmHealthCard.Background = ResBrush("BrushWell");
        var pills = vb.TopConsumers.Take(6).Select(c =>
            $"{c.ProcessName} {c.DedicatedMb:F0} MB{(c.IsReclaimableInPs5 ? " · 可整理" : "")}").ToList();
        if (pills.Count == 0) pills.Add("当前采样未列出进程分项");
        ListTopVramPills.ItemsSource = pills;
        ListTopVramPills.ToolTip = "进程级原始计数可能重叠。上方分段按适配器总量校正，因此数值可能不同。";
    }

    private static void AnimateWidth(FrameworkElement el, double targetWidth, bool animate)
    {
        if (double.IsNaN(targetWidth) || double.IsInfinity(targetWidth)) return;
        if (!animate)
        {
            el.BeginAnimation(WidthProperty, null);
            el.Width = targetWidth;
            return;
        }

        double cur = double.IsNaN(el.Width) ? el.ActualWidth : el.Width;
        if (Math.Abs(cur - targetWidth) < 0.8) return;

        var anim = new DoubleAnimation(cur, targetWidth, TimeSpan.FromMilliseconds(280))
        {
            EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut }
        };
        el.BeginAnimation(WidthProperty, anim);
    }

    private static void DrawSparkline(Canvas canvas, System.Windows.Shapes.Polyline line, System.Windows.Shapes.Polygon fill, double[] data, double minVal, double fixedMaxVal)
    {
        double w = canvas.ActualWidth;
        double h = canvas.ActualHeight;
        if (w < 16 || h < 10 || data == null || data.Length == 0) return;

        double maxVal = Math.Max(fixedMaxVal, data.Max() * 1.05);
        double range = Math.Max(1.0, maxVal - minVal);

        var linePts = new PointCollection(data.Length + 1);
        var fillPts = new PointCollection(data.Length + 3);

        int count = data.Length;
        fillPts.Add(new System.Windows.Point(0, h));

        if (count == 1)
        {
            double y = h - Math.Clamp((data[0] - minVal) / range, 0, 1) * (h - 4) - 2;
            linePts.Add(new System.Windows.Point(0, y));
            linePts.Add(new System.Windows.Point(w, y));
            fillPts.Add(new System.Windows.Point(0, y));
            fillPts.Add(new System.Windows.Point(w, y));
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                double x = (double)i / (count - 1) * w;
                double norm = Math.Clamp((data[i] - minVal) / range, 0, 1);
                double y = h - norm * (h - 5) - 2.5;
                var pt = new System.Windows.Point(x, y);
                linePts.Add(pt);
                fillPts.Add(pt);
            }
        }

        fillPts.Add(new System.Windows.Point(w, h));
        line.Points = linePts;
        fill.Points = fillPts;
    }

    // --- Sidebar Page Switching with 180ms Glide + Gliding Selection Pill ---
    private void NavButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && int.TryParse(fe.Tag?.ToString(), out int idx))
        {
            SwitchToPage(idx, animate: true);
        }
    }

    private void SwitchToPage(int index, bool animate)
    {
        if (index < 0 || index > 5) return;
        if (index == _currentPageIndex && animate) return;
        int prevIndex = _currentPageIndex;
        _currentPageIndex = index;

        Page0.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        Page1.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        Page2.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        Page3.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        Page4.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;
        Page5.Visibility = index == 5 ? Visibility.Visible : Visibility.Collapsed;

        NavBtn0.IsChecked = index == 0;
        NavBtn1.IsChecked = index == 1;
        NavBtn2.IsChecked = index == 2;
        NavBtn3.IsChecked = index == 3;
        NavBtn4.IsChecked = index == 4;
        NavBtn5.IsChecked = index == 5;

        (string title, string sub) = index switch
        {
            1 => ("双模式策略精调", "逐项开关 PS5 主机极限清显存策略、普通零杀冻结与混合核调度，所有改动实时自动保存"),
            2 => ("游戏库与档位", "软件默认只监控列表内勾选的游戏；点右侧三段胶囊即可一键指定某款游戏独占 PS5 极限模式"),
            3 => ("Win11 底层体检", "检测并写入 0.5ms 全局时钟开关、MMCSS 最高 GPU 优先级、HAGS 与免 UAC 满权限静默自启"),
            4 => ("实时日志与安全", "完整记录每一次显存清场、进程冻结与退游戏还原明细，并实时落盘至 runtime.log"),
            5 => ("游玩性能报告", "每次退出游戏后静默归档帧率（平均帧/1% Low）、显卡功耗与 CPU 温功耗，随时翻看或导出"),
            _ => ("总览与显存用量", "实时查看混合核频率、显卡功耗与显存用量；收起托盘后降低界面占用")
        };
        TxtPageHeader.Text = title;
        TxtPageSubheader.Text = sub;

        if (index == 3)
        {
            RefreshAuditGrid();
            RefreshAutoStartButton();
        }
        else if (index == 5)
        {
            RefreshSessionReportsUi();
        }

        // Gliding full-row iOS 27 Liquid Glass pill driven by interruptible harmonic spring + velocity stretch
        double targetPillY = 2.0 + index * 44.0;
        _navHoverOpSpring?.SetTarget(0.0);
        if (!animate || _isolatedQaMode)
        {
            _navPillSpring?.Snap(targetPillY);
            NavPillScale.ScaleX = 1.0;
            NavPillScale.ScaleY = 1.0;
            PageHostGrid.BeginAnimation(OpacityProperty, null);
            PageHostGrid.Opacity = 1.0;
            PageSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
            PageSlideTransform.Y = 0;
            PageScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            PageScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            PageScaleTransform.ScaleX = 1.0;
            PageScaleTransform.ScaleY = 1.0;
        }
        else
        {
            _navPillSpring?.SetTarget(targetPillY);

            // Direction-aware spatial depth transition: moving down slides subtly up from +16px; moving up slides down from -16px!
            double startY = index > prevIndex ? 16.0 : -16.0;
            var pageEase = new QuarticEase { EasingMode = EasingMode.EaseOut };
            PageHostGrid.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.18, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = pageEase });
            PageSlideTransform.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(startY, 0.0, TimeSpan.FromMilliseconds(250)) { EasingFunction = pageEase });
            PageScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.986, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = pageEase });
            PageScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.986, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = pageEase });
        }

        if (index == 0 && _lastSnapshot != null)
        {
            Dispatcher.BeginInvoke(() => RenderTelemetryToUi(_lastSnapshot, animateBars: false), DispatcherPriority.Loaded);
        }
    }

    private void AppendLog(string line)
    {
        if (TxtLog.Text.Length > 28000)
            TxtLog.Text = TxtLog.Text[^14000..];
        TxtLog.AppendText(line + Environment.NewLine);
        if (_currentPageIndex == 4 && !_isWindowHibernating)
            TxtLog.ScrollToEnd();
    }

    private void OnOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingUi || _isolatedQaMode) return;
        var c = _orch.Config;
        c.AutoBoostEnabled = ChkAutoBoost.IsChecked == true;
        c.AutoDetectUnknownFullscreenGames = ChkAutoUnknown.IsChecked == true;
        c.AutoGpuOverclockOnGameStart = ChkAutoGpuOc.IsChecked == true;
        c.ShowMiniHudOverlay = ChkMiniHud.IsChecked == true;
        c.AutoShowRtssOsdInPs5Mode = ChkPs5RtssOsd.IsChecked == true;
        c.ShowModeTransitionBanner = ChkTransitionBanner.IsChecked == true;

        c.ExtremePurgeWindowsVram = ChkExtremeWindowsVram.IsChecked == true;
        c.ExtremeDisableAmdDvr = ChkExtremeAmdDvr.IsChecked == true;
        c.ExtremeCloseRadeonPanel = ChkExtremeCloseRadeonPanel.IsChecked == true;
        c.ExtremeCloseWeixin = ChkExtremeCloseWeixin.IsChecked == true;
        c.ExtremeSuspendExplorerShell = ChkExtremeSuspendExplorer.IsChecked == true;
        c.ExtremeSuspendStageDeck = ChkExtremeStageDeck.IsChecked == true;
        c.ExtremeCloseEntertainmentVramApps = ChkExtremeCloseApps.IsChecked == true;
        c.ExtremeResetAllGpuChildProcesses = ChkExtremeResetGpuChild.IsChecked == true;
        c.ExtremeMinimizeAllBackgroundWindows = ChkExtremeMinWin.IsChecked == true;
        c.ExtremePauseMaintenanceServices = ChkExtremePauseSvc.IsChecked == true;

        c.FreezeBackgroundAppsOnGameStart = ChkFreezeBg.IsChecked == true;
        c.AutoThawOnWindowFocus = ChkAutoThawFocus.IsChecked == true;
        c.BoostGameGpuVramPriority = ChkGpuVramPriority.IsChecked == true;
        c.ReclaimBackgroundVramOnGameStart = ChkReclaimVram.IsChecked == true;
        c.UnloadWallpaperForVram = ChkUnloadWpVram.IsChecked == true;
        c.SuspendStageDeckForVram = ChkSuspendStageDeck.IsChecked == true;
        c.MinimizeBackgroundGpuWindows = ChkMinBgGpu.IsChecked == true;
        c.ResetBloatedSteamWebHelperGpu = ChkResetSteamGpu.IsChecked == true;

        c.SwitchPowerPlan = ChkPowerPlan.IsChecked == true;
        c.IsolateBackgroundToECores = ChkIsolateE.IsChecked == true;
        c.EnableBackgroundEcoQoS = ChkEcoQoS.IsChecked == true;
        c.BoostGameProcessPrioritySafe = ChkGameBoost.IsChecked == true;
        c.PauseMaintenanceServices = ChkPauseSvc.IsChecked == true;
        c.LockTimer05Ms = ChkTimer05.IsChecked == true;
        c.BindGameToHighPerfGpu = ChkGpuBind.IsChecked == true;
        c.PauseWallpaperEngine = ChkPauseWp.IsChecked == true;
        c.CloseWallpaperBrowseUi = ChkCloseWpUi.IsChecked == true;
        c.AutoCleanStandbyRam = ChkAutoRam.IsChecked == true;
        SaveUiConfig();
        RefreshGpuOcProfileUi();
        UpdateBoostStateUi();
    }

    private void BtnSyncGpuOc_Click(object sender, RoutedEventArgs e)
    {
        if (_isolatedQaMode || _reallyExiting) return;
        BtnSyncGpuOc.IsEnabled = false;
        Task.Run(() =>
        {
            (bool ok, string message) res = (false, "读取显卡参数失败");
            try { res = _orch.SyncGpuOcProfileFromHardware(); }
            catch (Exception ex) { res = (false, $"读取显卡参数异常：{ex.Message}"); }
            finally
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (_reallyExiting) return;
                    RefreshGpuOcProfileUi();
                    ShowInlineToast(res.message);
                });
            }
        });
    }

    private void BtnSyncGpuDesktop_Click(object sender, RoutedEventArgs e)
    {
        if (_isolatedQaMode || _reallyExiting) return;
        BtnSyncGpuDesktop.IsEnabled = false;
        Task.Run(() =>
        {
            (bool ok, string message) res = (false, "读取显卡参数失败");
            try { res = _orch.SyncDesktopGpuProfileFromHardware(); }
            catch (Exception ex) { res = (false, $"读取显卡参数异常：{ex.Message}"); }
            finally
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (_reallyExiting) return;
                    RefreshGpuOcProfileUi();
                    ShowInlineToast(res.message);
                });
            }
        });
    }

    private void BtnResetGpuFactory_Click(object sender, RoutedEventArgs e)
    {
        if (_isolatedQaMode || _reallyExiting) return;
        BtnResetGpuFactory.IsEnabled = false;
        Task.Run(() =>
        {
            (bool ok, string message) res = (false, "切换正常档失败");
            try { res = _orch.ManualApplyDesktopGpuProfile(); }
            catch (Exception ex) { res = (false, $"切换正常档异常：{ex.Message}"); }
            finally
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (_reallyExiting) return;
                    RefreshGpuOcProfileUi();
                    ShowInlineToast(res.ok ? "显卡已立即切回正常使用静音档" : res.message);
                });
            }
        });
    }

    private void OnThresholdChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingUi || _isolatedQaMode) return;
        if (int.TryParse(TxtStandbyMb.Text, out int sb) && sb >= 512) _orch.Config.StandbyThresholdMb = sb;
        if (int.TryParse(TxtFreeMb.Text, out int fr) && fr >= 256) _orch.Config.FreeRamThresholdMb = fr;
        SaveUiConfig();
        ShowInlineToast("备用内存应急清理阈值已保存");
    }

    private void BtnSelectNormalMode_Click(object sender, RoutedEventArgs e)
    {
        _orch.SetDefaultBoostMode(BoostMode.Normal);
        RefreshModeSelectorUi(animate: true);
        ShowInlineToast("全局默认档位已设为：普通游戏模式");
    }

    private void BtnSelectExtremeMode_Click(object sender, RoutedEventArgs e)
    {
        _orch.SetDefaultBoostMode(BoostMode.ExtremePs5);
        RefreshModeSelectorUi(animate: true);
        ShowInlineToast("全局默认档位已设为：PS5 极限主机模式");
    }

    private void BtnManualBoost_Click(object sender, RoutedEventArgs e)
    {
        if (_isolatedQaMode || _reallyExiting) return;
        BtnManualBoost.IsEnabled = false;
        BtnManualExtreme.IsEnabled = false;
        Task.Run(() =>
        {
            try { _orch.ToggleManualBoost(BoostMode.Normal); }
            finally
            {
                Dispatcher.BeginInvoke(() =>
                {
                    BtnManualBoost.IsEnabled = true;
                    BtnManualExtreme.IsEnabled = true;
                    UpdateBoostStateUi();
                });
            }
        });
    }

    private void BtnManualExtreme_Click(object sender, RoutedEventArgs e)
    {
        if (_isolatedQaMode || _reallyExiting) return;
        BtnManualBoost.IsEnabled = false;
        BtnManualExtreme.IsEnabled = false;
        Task.Run(() =>
        {
            try { _orch.ToggleManualBoost(BoostMode.ExtremePs5); }
            finally
            {
                Dispatcher.BeginInvoke(() =>
                {
                    BtnManualBoost.IsEnabled = true;
                    BtnManualExtreme.IsEnabled = true;
                    UpdateBoostStateUi();
                });
            }
        });
    }

    private void BtnPreviewBanner_Click(object sender, RoutedEventArgs e)
    {
        if (_isolatedQaMode || _reallyExiting) return;
        ModeBannerWindow.ShowTransition(new BoostTransitionEventArgs
        {
            IsActivated = !_previewToggleNextRestore,
            Mode = BoostMode.ExtremePs5,
            GameName = "动画演示",
            Reason = "仅演示通知，未执行游戏优化或系统还原"
        }, isPreview: true);
        ShowInlineToast("正在演示通知动画，未执行优化或恢复；再点一次切换进退场");
        _previewToggleNextRestore = !_previewToggleNextRestore;
    }

    private void BtnPurgeRam_Click(object sender, RoutedEventArgs e) => RunCleanupAsync();

    private void RunCleanupAsync()
    {
        if (_isolatedQaMode || _reallyExiting) return;
        BtnPurgeRam.IsEnabled = false;
        Task.Run(() =>
        {
            string lastLine = "已完成后台显存与备用内存清理";
            try
            {
                foreach (string line in _orch.RunQuickCleanup())
                {
                    _orch.Log(line);
                    lastLine = line;
                }
            }
            catch (Exception ex) { lastLine = $"本次清理未完成：{ex.Message}"; _orch.Log(lastLine); }
            finally
            {
                Dispatcher.BeginInvoke(() =>
                {
                    BtnPurgeRam.IsEnabled = true;
                    ShowInlineToast(lastLine);
                });
            }
        });
    }

    private void BtnWashDwm_Click(object sender, RoutedEventArgs e)
    {
        if (_isolatedQaMode || _reallyExiting) return;
        BtnWashDwm.IsEnabled = false;
        Task.Run(() =>
        {
            string message;
            try
            {
                var result = _orch.GpuVramEngine.ManualWashDwmVram(_orch.IsAdmin, _orch.ActiveGamePid);
                message = result.message;
                _orch.Log($"[清洗DWM] {message}");
            }
            catch (Exception ex) { message = $"本次清洗未完成：{ex.Message}"; }
            finally
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (!_reallyExiting)
                    {
                        ApplyNativeWindowChrome();
                        BtnWashDwm.IsEnabled = true;
                    }
                });
            }
            Dispatcher.BeginInvoke(() =>
            {
                if (!_reallyExiting) ShowInlineToast(message);
                // The regular monitor owns TelemetryEngine.Capture and the next UI update.
            });
        });
    }

    private void RefreshAllDynamicBrushesAfterThemeChange()
    {
        ApplyNativeWindowChrome();
        UpdateThemeUiText();
        UpdateAdminBadge();
        UpdateBoostStateUi();
        if (_lastSnapshot != null)
            RenderTelemetryToUi(_lastSnapshot, animateBars: false);
        if (_activeDisplayedReport != null)
            RenderReportDetail(_activeDisplayedReport, _showingLiveReportPreview);
    }

    private void BtnToggleTheme_Click(object sender, RoutedEventArgs e)
    {
        RunThemeCrossfadeTransition(() =>
        {
            _orch.Config.UseDarkTheme = !_orch.Config.UseDarkTheme;
            SaveUiConfig();
            App.ApplyTheme(_orch.Config.UseDarkTheme, _orch.Config.UseTintedGlass);
            RefreshAllDynamicBrushesAfterThemeChange();
        });
        ShowInlineToast(_orch.Config.UseDarkTheme ? "已切换至 iOS 27 深色液态玻璃外观" : "已切换至 iOS 27 浅色液态玻璃外观");
    }

    private void BtnToggleGlassClarity_Click(object sender, RoutedEventArgs e)
    {
        RunThemeCrossfadeTransition(() =>
        {
            _orch.Config.UseTintedGlass = !_orch.Config.UseTintedGlass;
            SaveUiConfig();
            App.ApplyTheme(_orch.Config.UseDarkTheme, _orch.Config.UseTintedGlass);
            RefreshAllDynamicBrushesAfterThemeChange();
        });
        ShowInlineToast(_orch.Config.UseTintedGlass ? "已切换为 iOS 27 柔雾高对比玻璃" : "已切换为 iOS 27 光学通透玻璃");
    }

    private void HideOrMinimizeSafely()
    {
        EnterZeroVramHibernation();
        // If Explorer taskbar shell is currently unloaded, system tray does not exist — minimize to Alt-Tab instead of hiding!
        if (Win32Native.FindWindow("Shell_TrayWnd", null) == IntPtr.Zero)
        {
            WindowState = WindowState.Minimized;
        }
        else
        {
            Hide();
        }
    }

    private void BtnHideToTray_Click(object sender, RoutedEventArgs e)
    {
        HideOrMinimizeSafely();
    }

    private void BtnElevate_Click(object sender, RoutedEventArgs e)
    {
        if (_isolatedQaMode || _reallyExiting) return;
        if (SystemTuningAndStartupEngine.RelaunchAsAdministrator())
        {
            ExitApplication();
        }
    }

    // --- Game Library (Page 2) Instant Save & Quick-Add ---
    private bool FilterGameItem(object obj)
    {
        if (obj is not GameEntry g) return false;
        string q = TxtGameSearch?.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(q)) return true;
        return g.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               g.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               g.ExecutablePath.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               g.Source.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private void TxtGameSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool empty = string.IsNullOrEmpty(TxtGameSearch.Text);
        TxtSearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        BtnClearSearch.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        _gamesView.Refresh();
        UpdateEmptyGamesVisibility();
    }

    private void BtnClearSearch_Click(object sender, RoutedEventArgs e)
    {
        TxtGameSearch.Clear();
        TxtGameSearch.Focus();
    }

    private void UpdateEmptyGamesVisibility()
    {
        bool anyVisible = !_gamesView.IsEmpty;
        EmptyGamesState.Visibility = anyVisible ? Visibility.Collapsed : Visibility.Visible;
        if (!anyVisible)
        {
            TxtEmptyGamesTitle.Text = _gamesObs.Count == 0
                ? "游戏监控列表当前为空"
                : $"未找到包含“{TxtGameSearch.Text}”的游戏";
        }
    }

    private void GameRowToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isolatedQaMode || _reallyExiting) return;
        if (sender is System.Windows.Controls.CheckBox { Tag: GameEntry game } box)
            _orch.EditGameLibrary(_ => game.Enabled = box.IsChecked == true);
        ShowInlineToast("游戏监控开关已保存");
    }

    private void GameModeFollow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: GameEntry g })
        {
            _orch.EditGameLibrary(_ => g.ModeOverride = GameModeOverride.FollowGlobal);
            _orch.Log($"已将《{g.Name}》运行档位设为：跟随全局默认");
            ShowInlineToast($"《{g.Name}》已设为跟随全局默认档位");
        }
    }

    private void GameModeNormal_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: GameEntry g })
        {
            _orch.EditGameLibrary(_ => g.ModeOverride = GameModeOverride.Normal);
            _orch.Log($"已将《{g.Name}》运行档位单独设为：普通游戏模式");
            ShowInlineToast($"《{g.Name}》已设为：普通游戏模式（保桌面与软件）");
        }
    }

    private void GameModeExtreme_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: GameEntry g })
        {
            _orch.EditGameLibrary(_ => g.ModeOverride = GameModeOverride.ExtremePs5);
            _orch.Log($"已将《{g.Name}》运行档位单独设为：PS5 极限主机模式");
            ShowInlineToast($"《{g.Name}》已设为：PS5 极限主机模式（按策略整理后台）");
        }
    }

    private void BtnOpenGameFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_isolatedQaMode || _reallyExiting) return;
        if (sender is FrameworkElement { Tag: GameEntry g } && !string.IsNullOrWhiteSpace(g.ExecutablePath))
        {
            string? dir = Path.GetDirectoryName(g.ExecutablePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                try { Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true }); }
                catch { }
            }
            else
            {
                ShowInlineToast("该游戏路径当前不存在或盘符未挂载");
            }
        }
    }

    private void BtnRemoveGameRow_Click(object sender, RoutedEventArgs e)
    {
        if (_isolatedQaMode || _reallyExiting) return;
        if (sender is FrameworkElement { Tag: GameEntry sel })
        {
            var now = DateTime.UtcNow;
            if (!string.Equals(_armedRemoveGameProc, sel.ProcessName, StringComparison.OrdinalIgnoreCase) || now > _armedRemoveGameUntil)
            {
                _armedRemoveGameProc = sel.ProcessName;
                _armedRemoveGameUntil = now.AddSeconds(3.5);
                ShowInlineToast($"再点一次删除图标即可移除《{sel.Name}》");
                return;
            }
            _armedRemoveGameProc = null;
            _orch.EditGameLibrary(games => games.Remove(sel));
            _gamesObs.Remove(sel);
            _orch.Log($"已从监控列表移除：{sel.Name}");
            UpdateEmptyGamesVisibility();
            ShowInlineToast($"已移除《{sel.Name}》");
        }
    }

    private void BtnQuickAddRunning_Click(object sender, RoutedEventArgs e)
    {
        if (RunningPickerPanel.Visibility == Visibility.Visible)
        {
            RunningPickerPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var list = _orch.GetRunningCandidatePrograms()
            .Select(x => new RunningCandidateItem
            {
                DisplayName = x.displayName,
                ProcessName = x.processName,
                ExePath = x.exePath
            })
            .ToList();

        if (list.Count == 0)
        {
            ShowInlineToast("当前未发现尚未收录的可添加全屏/桌面游戏进程，可直接点「手动选择游戏 (.exe)」");
            return;
        }

        ListRunningCandidates.ItemsSource = list;
        RunningPickerPanel.Visibility = Visibility.Visible;
    }

    private void BtnCloseRunningPicker_Click(object sender, RoutedEventArgs e)
    {
        RunningPickerPanel.Visibility = Visibility.Collapsed;
    }

    private void AddCandidateWithMode(RunningCandidateItem item, GameModeOverride mode)
    {
        if (_orch.GetGamesSnapshot().Any(g => g.ProcessName.Equals(item.ProcessName, StringComparison.OrdinalIgnoreCase)))
        {
            ShowInlineToast($"{item.ProcessName} 已在列表中");
            return;
        }

        var entry = new GameEntry
        {
            Name = item.DisplayName,
            ProcessName = item.ProcessName,
            ExecutablePath = item.ExePath,
            Source = "运行中抓取",
            Enabled = true,
            ModeOverride = mode,
            IsCurrentlyRunning = true
        };
        _orch.EditGameLibrary(games => games.Insert(0, entry));
        _gamesObs.Insert(0, entry);
        RunningPickerPanel.Visibility = Visibility.Collapsed;
        UpdateEmptyGamesVisibility();
        _orch.Log($"已从运行中进程添加游戏监控：{entry.Name} ({entry.ProcessName}.exe) · 档位={entry.ModeDisplay}");
        ShowInlineToast($"已添加《{entry.Name}》（{entry.ModeDisplay}）");
    }

    private void BtnAddCandidateNormal_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RunningCandidateItem item })
            AddCandidateWithMode(item, GameModeOverride.Normal);
    }

    private void BtnAddCandidatePs5_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RunningCandidateItem item })
            AddCandidateWithMode(item, GameModeOverride.ExtremePs5);
    }

    private void BtnRescanGames_Click(object sender, RoutedEventArgs e)
    {
        int added = _orch.ScanLocalInstalledGames();
        _gamesObs.Clear();
        foreach (var g in _orch.GetGamesSnapshot()) _gamesObs.Add(g);
        UpdateEmptyGamesVisibility();
        string msg = $"本地游戏库扫描完成：新增 {added} 款，当前共 {_gamesObs.Count} 款游戏";
        _orch.Log(msg);
        ShowInlineToast(msg);
    }

    private void BtnAddGame_Click(object sender, RoutedEventArgs e)
    {
        if (_isolatedQaMode || _reallyExiting) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择游戏主程序 (.exe)",
            Filter = "可执行程序 (*.exe)|*.exe"
        };
        if (dlg.ShowDialog() == true)
        {
            string exe = dlg.FileName;
            string proc = Path.GetFileNameWithoutExtension(exe);
            if (_orch.GetGamesSnapshot().Any(g => g.ProcessName.Equals(proc, StringComparison.OrdinalIgnoreCase)))
            {
                ShowInlineToast($"{proc}.exe 已在监控列表中");
                return;
            }
            var entry = new GameEntry
            {
                Name = proc,
                ProcessName = proc,
                ExecutablePath = exe,
                Source = "手动",
                Enabled = true,
                ModeOverride = GameModeOverride.FollowGlobal
            };
            _orch.EditGameLibrary(games => games.Insert(0, entry));
            _gamesObs.Insert(0, entry);
            UpdateEmptyGamesVisibility();
            _orch.Log($"已手动添加游戏监控：{proc}");
            ShowInlineToast($"已添加《{proc}》，可在右侧一键指定普通或 PS5 极限档位");
        }
    }

    // --- Audit & AutoStart (Page 3) ---
    private void RefreshAuditGrid()
    {
        ListAudit.ItemsSource = _orch.SystemTuner.RunSystemAudit();
    }

    private void RefreshAutoStartButton()
    {
        var st = _orch.SystemTuner.GetAutoStartStatus();
        _cachedAutoStartText = st.statusText;
        if (st.enabled)
            BtnToggleAutoStart.Content = st.isHighestPrivilege ? "免 UAC 满权限自启已开启（点击关闭）" : "开机自启已开启（点击关闭）";
        else if (st.isDisabledTask)
            BtnToggleAutoStart.Content = "自启任务需修复 · 点此一键同步";
        else
            BtnToggleAutoStart.Content = "开启免 UAC 开机自启";
    }

    private void BtnToggleAutoStart_Click(object sender, RoutedEventArgs e)
    {
        if (_isolatedQaMode || _reallyExiting) return;
        bool cur = _orch.SystemTuner.IsAutoStartEnabled();
        var res = _orch.SystemTuner.SetAutoStart(!cur);
        _orch.Log(res.message);
        RefreshAutoStartButton();
        ShowInlineToast(res.message);
    }

    private void BtnApplySystemTuning_Click(object sender, RoutedEventArgs e)
    {
        if (_isolatedQaMode || _reallyExiting) return;
        var res = _orch.SystemTuner.ApplyOneClickSystemTuning();
        foreach (string line in res.logs) _orch.Log(line);
        RefreshAuditGrid();

        string toast;
        if (res.needAdminForMore)
            toast = $"已应用 {res.appliedCount} 项用户级优化；内核项请点左下角「以管理员权限重启」后再点一次";
        else if (res.appliedCount == 0)
            toast = "所有可自动优化的 Win11 游戏底层项均已达标，无需重复修改";
        else if (res.needReboot)
            toast = $"已成功写入 {res.appliedCount} 项底层优化（部分内核项重启电脑后生效）";
        else
            toast = $"已成功写入 {res.appliedCount} 项 Win11 底层优化";

        ShowInlineToast(toast);
    }

    // --- Logs (Page 4) ---
    private void BtnClearLog_Click(object sender, RoutedEventArgs e) => TxtLog.Clear();

    private void BtnCopyLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(TxtLog.Text ?? string.Empty);
            ShowInlineToast("日志已复制到剪贴板");
        }
        catch { }
    }

    private void BtnOpenLogDir_Click(object sender, RoutedEventArgs e)
    {
        if (_isolatedQaMode || _reallyExiting) return;
        string? dir = Path.GetDirectoryName(GameDetectorAndOrchestrator.GetRuntimeLogPath());
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
            try { Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true }); }
            catch { }
        }
    }

    // --- Page 5: Post-Game Session Performance Reports ---
    private void RefreshSessionReportsUi(string? selectReportId = null)
    {
        string? keepId = selectReportId ?? _activeDisplayedReport?.Id;
        var list = _orch.SessionReports.GetReportsSnapshot();

        _reportsObs.Clear();
        foreach (var item in list) _reportsObs.Add(item);

        TxtReportCount.Text = $"{_reportsObs.Count} 局";
        EmptyReportsHint.Visibility = _reportsObs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ListSessionReports.Visibility = _reportsObs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        bool recording = _orch.SessionReports.IsRecording;
        LiveRecordingBanner.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        if (recording)
        {
            string gn = string.IsNullOrWhiteSpace(_orch.ActiveGameName) ? "当前游戏" : _orch.ActiveGameName;
            TxtLiveRecordingTitle.Text = $"正在后台记录：{gn}";
        }

        if (_showingLiveReportPreview && recording)
        {
            var live = _orch.SessionReports.GetLiveSessionPreview();
            if (live != null)
            {
                RenderReportDetail(live, isLivePreview: true);
                return;
            }
        }
        _showingLiveReportPreview = false;

        GameSessionReport? toSelect = null;
        if (!string.IsNullOrWhiteSpace(keepId))
            toSelect = _reportsObs.FirstOrDefault(r => r.Id == keepId);
        toSelect ??= _reportsObs.FirstOrDefault();

        if (toSelect != null)
        {
            ListSessionReports.SelectedItem = toSelect;
            RenderReportDetail(toSelect, isLivePreview: false);
        }
        else
        {
            _activeDisplayedReport = null;
            PanelReportDetail.Visibility = Visibility.Collapsed;
            PanelReportEmptyRight.Visibility = Visibility.Visible;
        }
    }

    private void RenderReportDetail(GameSessionReport rep, bool isLivePreview)
    {
        _activeDisplayedReport = rep;
        PanelReportEmptyRight.Visibility = Visibility.Collapsed;
        PanelReportDetail.Visibility = Visibility.Visible;

        TxtRepGameName.Text = isLivePreview ? $"{rep.GameName}（实时记录中）" : rep.GameName;
        TxtRepModeLabel.Text = rep.ModeLabel;
        BadgeRepMode.Background = rep.IsPs5Mode ? ResBrush("BrushVermilionSoft") : ResBrush("BrushCobaltSoft");
        BadgeRepMode.BorderBrush = rep.IsPs5Mode ? ResBrush("BrushVermilionBorder") : ResBrush("BrushCobaltBorder");
        TxtRepModeLabel.Foreground = rep.IsPs5Mode ? ResBrush("BrushVermilion") : ResBrush("BrushCobalt");
        TxtRepTimeRange.Text = isLivePreview
            ? $"开始于 {rep.StartedAt:HH:mm:ss} · 已记录 {rep.DurationDisplay}（退出游戏后自动归档）"
            : rep.TimeRangeDisplay;

        BtnDeleteReport.Visibility = isLivePreview ? Visibility.Collapsed : Visibility.Visible;

        // 1. FPS
        TxtRepFpsSourceBadge.Text = rep.FpsSource;
        if (rep.HasFpsData)
        {
            TxtRepFpsAvg.Text = $"{rep.AvgFps:F1} FPS";
            TxtRepFps1Low.Text = rep.OnePercentLowFps > 0 ? $"{rep.OnePercentLowFps:F1} FPS" : "-- FPS";
            string low01 = rep.PointOnePercentLowFps > 0 ? $"0.1% Low：{rep.PointOnePercentLowFps:F1} FPS · " : string.Empty;
            TxtRepFpsMeta.Text = $"{low01}有效采样 {rep.ValidFrameCount:N0} 帧（已过滤读条/切屏停顿，兼容 FSR 帧生成）";
        }
        else
        {
            TxtRepFpsAvg.Text = "-- FPS";
            TxtRepFps1Low.Text = "-- FPS";
            TxtRepFpsMeta.Text = "本次未采到有效 3D 帧率（游玩不足 15 秒或未挂载 RTSS/PresentMon 时为空）";
        }

        // 2. GPU Power
        if (rep.HasGpuPowerData)
        {
            TxtRepGpuAvgW.Text = $"{rep.GpuPowerAvgW:F1} W";
            TxtRepGpuMaxW.Text = $"{rep.GpuPowerMaxW:F0} W";
            TxtRepGpuMinW.Text = $"{rep.GpuPowerMinW:F0} W";
            string therm = rep.GpuTempMaxC > 0 && rep.GpuHotspotMaxC > 0
                ? $"核心 {rep.GpuTempMaxC}°C · 热点 {rep.GpuHotspotMaxC}°C · "
                : (rep.GpuTempMaxC > 0 ? $"最高核心 {rep.GpuTempMaxC}°C · " : string.Empty);
            string vram = rep.PeakVramAvailGb > 0.1
                ? $"显存 {rep.PeakVramGameGb:F1}/{rep.PeakVramAvailGb:F1} GB · "
                : string.Empty;
            TxtRepGpuMeta.Text = $"{therm}{vram}采样 {rep.GpuPowerSamples} 次（剔除前 5s 待机）";
        }
        else
        {
            TxtRepGpuAvgW.Text = "-- W";
            TxtRepGpuMaxW.Text = "-- W";
            TxtRepGpuMinW.Text = "-- W";
            TxtRepGpuMeta.Text = "本次未采到有效显卡功耗样本";
        }

        // 3. CPU Power & Temp
        if (rep.HasCpuPowerData)
        {
            TxtRepCpuPwrAvg.Text = $"{rep.CpuPowerAvgW:F1} W";
            TxtRepCpuPwrRange.Text = $"最高 {rep.CpuPowerMaxW:F1} W · 最低 {rep.CpuPowerMinW:F1} W";
        }
        else
        {
            TxtRepCpuPwrAvg.Text = "-- W";
            TxtRepCpuPwrRange.Text = "未采到 CPU 封装功耗";
        }

        if (rep.HasCpuTempData)
        {
            TxtRepCpuTempRange.Text = $"{rep.CpuTempMaxC:F1} / {rep.CpuTempMinC:F1}°C";
            string clk = rep.CpuPeakClockMhz > 0 ? $" · P 核峰值 {rep.CpuPeakClockMhz:F0} MHz" : string.Empty;
            TxtRepCpuTempMeta.Text = $"平均 {rep.CpuTempAvgC:F1}°C{clk}";
        }
        else
        {
            TxtRepCpuTempRange.Text = "-- / --°C";
            string clk = rep.CpuPeakClockMhz > 0 ? $"峰值 P 核 {rep.CpuPeakClockMhz:F0} MHz · 平均负载 {rep.CpuAvgLoadPct:F0}%" : "未采到 CPU 封装温度";
            TxtRepCpuTempMeta.Text = clk;
        }
    }

    private void ListSessionReports_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ListSessionReports.SelectedItem is GameSessionReport rep)
        {
            _showingLiveReportPreview = false;
            RenderReportDetail(rep, isLivePreview: false);
            if (!_isolatedQaMode && IsVisible)
            {
                var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
                ReportDetailContent.BeginAnimation(OpacityProperty, new DoubleAnimation(0.28, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
                ReportDetailSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8.0, 0.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
            }
        }
    }

    private void BtnRefreshReports_Click(object sender, RoutedEventArgs e)
    {
        RefreshSessionReportsUi();
        ShowInlineToast("已刷新游玩战报列表");
    }

    private void BtnPreviewLiveReport_Click(object sender, RoutedEventArgs e)
    {
        var live = _orch.SessionReports.GetLiveSessionPreview();
        if (live != null)
        {
            _showingLiveReportPreview = true;
            ListSessionReports.SelectedItem = null;
            RenderReportDetail(live, isLivePreview: true);
        }
    }

    private void BtnOpenReportsDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = Path.GetDirectoryName(_orch.SessionReports.StoragePath) ?? _orch.SessionReports.ExportDirectory;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch { }
    }

    private void BtnCopyReport_Click(object sender, RoutedEventArgs e)
    {
        if (_activeDisplayedReport == null) return;
        try
        {
            System.Windows.Clipboard.SetText(_activeDisplayedReport.FormatPlainTextReport());
            ShowInlineToast("已复制文字版性能报告到剪贴板");
        }
        catch { }
    }

    private void BtnExportReport_Click(object sender, RoutedEventArgs e)
    {
        if (_activeDisplayedReport == null) return;
        try
        {
            string path = _orch.SessionReports.ExportReportToTextFile(_activeDisplayedReport);
            ShowInlineToast($"已导出报告：{Path.GetFileName(path)}");
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowInlineToast($"导出失败：{ex.Message}");
        }
    }

    private void BtnDeleteReport_Click(object sender, RoutedEventArgs e)
    {
        if (_isolatedQaMode || _reallyExiting) return;
        if (_activeDisplayedReport == null || _showingLiveReportPreview) return;
        var now = DateTime.UtcNow;
        if (!string.Equals(_armedDeleteReportId, _activeDisplayedReport.Id, StringComparison.Ordinal) || now > _armedDeleteReportUntil)
        {
            _armedDeleteReportId = _activeDisplayedReport.Id;
            _armedDeleteReportUntil = now.AddSeconds(3.5);
            ShowInlineToast($"再点一次删除图标即可移除《{_activeDisplayedReport.GameName}》战报");
            return;
        }
        _armedDeleteReportId = null;
        if (_orch.SessionReports.DeleteReport(_activeDisplayedReport.Id))
        {
            RefreshSessionReportsUi();
            ShowInlineToast("已移除该条游玩记录");
        }
    }

    private void BtnGoToGameLibrary_Click(object sender, RoutedEventArgs e)
    {
        SwitchToPage(2, animate: true);
    }

    // --- Automated QA Visual Verification Helpers (--render-screenshots) ---
    internal void PumpLiveTelemetryOnceForQa()
    {
        AppendLog($"[{DateTime.Now:HH:mm:ss}] {AppMetadata.AppName} v{AppMetadata.Version} 界面检查 | 未开启加速或改动系统设置");
        AppendLog($"[{DateTime.Now:HH:mm:ss}] 显存采样已开启 | 收起托盘后降低界面资源占用");
        for (int i = 0; i < 6; i++)
        {
            if (i > 0) Thread.Sleep(200);
            var snap = _orch.TelemetryEngine.Capture(_orch.TimerMemEngine, _orch.PowerEngine, _orch.GpuVramEngine, 0, _orch.GetGamesSnapshot().ToList(), 0, _orch.GpuTuningEngine, _orch.Config);
            _lastSnapshot = snap;
        }
        UpdateLayout();
        UpdateModeSegmentThumb(animate: false);
        if (_lastSnapshot != null)
            RenderTelemetryToUi(_lastSnapshot, animateBars: false);
    }

    internal void SelectPageForQa(int idx)
    {
        SwitchToPage(idx, animate: false);
        UpdateLayout();
        if (idx == 0 && _lastSnapshot != null)
        {
            UpdateModeSegmentThumb(animate: false);
            RenderTelemetryToUi(_lastSnapshot, animateBars: false);
        }
    }

    internal void ScrollPage1ToBottomForQa()
    {
        Page1.ScrollToBottom();
        UpdateLayout();
    }

    internal void ShowToastForQa(string message)
    {
        ShowInlineToast(message);
        UpdateLayout();
    }

    internal void HideToastForQa()
    {
        InlineToastCard.Opacity = 0;
        UpdateLayout();
    }

    internal void PopulateMiniHudForQa(MiniHudWindow hud)
    {
        if (_lastSnapshot != null)
            hud.UpdateHud("赛博朋克 2077", BoostMode.ExtremePs5, _lastSnapshot);
    }

    internal void SetThemeForQa(bool useDark, bool useTintedGlass = false)
    {
        _orch.Config.UseDarkTheme = useDark;
        _orch.Config.UseTintedGlass = useTintedGlass;
        App.ApplyTheme(useDark, useTintedGlass);
        RefreshAllDynamicBrushesAfterThemeChange();
        UpdateLayout();
    }

    internal void ShutdownQaCleanly()
    {
        StopAndReleaseResources();
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_reallyExiting)
        {
            e.Cancel = true;
            HideOrMinimizeSafely();
            return;
        }
        base.OnClosing(e);
    }

    internal void StopAndReleaseResources()
    {
        if (_resourcesReleased) return;
        _resourcesReleased = true;
        _reallyExiting = true;
        _toastDismissTimer.Stop();
        try { StopRadarBreathingAnimation(); } catch { }
        try { _miniHud.Close(); } catch { }
        try { _orch.Dispose(); } catch { }
        if (_trayIcon != null)
        {
            try { _trayIcon.Visible = false; _trayIcon.Dispose(); } catch { }
        }
        try { _idleIcon?.Dispose(); } catch { }
        try { _normalBoostIcon?.Dispose(); } catch { }
        try { _extremePs5Icon?.Dispose(); } catch { }
    }

    private void ExitApplication()
    {
        SaveUiConfig();
        StopAndReleaseResources();
        System.Windows.Application.Current.Shutdown();
    }
}
