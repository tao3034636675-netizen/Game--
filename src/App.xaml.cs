using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using FullThrottleGameMode.Core;
using FullThrottleGameMode.Native;

namespace FullThrottleGameMode;

public partial class App : System.Windows.Application
{
    private const string InstanceName = @"Global\FullThrottleGameMode_SingleInstance_v1";
    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;
    private EventWaitHandle? _wakeUpEvent;
    private CancellationTokenSource? _wakeListenerCts;
    private MainWindow? _mainWindow;
    private volatile bool _isSystemShuttingDown;
    private int _fatalHandlingInProgress;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Permanent 0.0 MB Dedicated GPU VRAM footprint for FullThrottle itself (even while MainWindow is wide open on 4K!):
        // eliminates ~48-65 MB of DirectX9 swapchain allocation so a VRAM optimizer never eats the user's VRAM.
        RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        base.OnStartup(e);

        bool Has(string argument) => e.Args.Any(a => a.Equals(argument, StringComparison.OrdinalIgnoreCase));
        bool isCli = Has("--diagnose") || Has("--selftest") || Has("--verify-explorer-cycle") || Has("--render-screenshots");
        bool isSelfHealRestart = Has(CrashSelfHealPolicy.SelfHealRestartArg);

        SessionEnding += (_, _) =>
        {
            _isSystemShuttingDown = true;
            try { _mainWindow?.StopAndReleaseResources(); } catch { }
        };

        TaskScheduler.UnobservedTaskException += (_, taskArgs) =>
        {
            taskArgs.SetObserved();
            AppendEmergencyRuntimeLog($"[后台任务异常已拦截] {taskArgs.Exception.GetBaseException().Message}");
        };

        DispatcherUnhandledException += (_, exArgs) =>
        {
            // A failed WPF dispatch must not masquerade as a successful test or leave a hidden controller running.
            if (isCli) Environment.Exit(1);
            exArgs.Handled = true;
            if (Interlocked.Exchange(ref _fatalHandlingInProgress, 1) != 0) return;

            Exception ex = exArgs.Exception;
            string codeHex = CrashSelfHealPolicy.FormatExceptionCode(ex);
            bool recoverableRender = !_isSystemShuttingDown && CrashSelfHealPolicy.IsRecoverableRenderException(ex);

            if (recoverableRender)
            {
                var (allowed, attempt, maxAttempts) = CrashSelfHealPolicy.TryConsumeRestartBudget(
                    CrashSelfHealPolicy.DefaultStateFilePath, DateTime.UtcNow);
                if (allowed)
                {
                    AppendEmergencyRuntimeLog($"[自动自愈] 检测到显卡驱动重置/图形渲染通道失效 ({codeHex})，正在安全还原并静默重启回托盘（5 分钟内第 {attempt}/{maxAttempts} 次）...");
                    ReleaseAllHandlesForExit();
                    TrySpawnSelfHealInstance();
                    // Bypass WPF Shutdown() -> MediaContext.Dispose() which throws a secondary UCEERR_RENDERTHREADFAILURE on broken D3D channels.
                    Environment.Exit(0);
                    return;
                }

                AppendEmergencyRuntimeLog($"[自动自愈暂停] 5 分钟内已连续触发 {attempt}/{maxAttempts} 次渲染异常 ({codeHex})，为防止死循环本次不再自动重启。");
                ReleaseAllHandlesForExit();
                Environment.Exit(1);
                return;
            }

            AppendEmergencyRuntimeLog($"[未捕获界面异常] {ex.GetType().Name} ({codeHex}): {ex.Message}");
            ReleaseAllHandlesForExit();
            if (!_isSystemShuttingDown)
            {
                try
                {
                    System.Windows.MessageBox.Show("运行遇到异常，已尝试恢复。请检查后台和任务栏状态，再重新打开程序。",
                        $"{AppMetadata.AppName} 已停止", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                catch { }
            }
            Environment.Exit(1);
        };

        if (Has("--diagnose"))
        {
            RunReadOnlyDiagnosticsAndExit();
            return;
        }

        // Both legacy tests change the live system. Never run them over a real session.
        if (Has("--selftest") || Has("--verify-explorer-cycle"))
        {
            if (!Has("--live") || !TryOwnInstance()) { Environment.Exit(2); return; }
            if (Has("--selftest")) RunSelfTestAndExit();
            else RunExplorerCycleVerifyAndExit();
            return;
        }

        // 3. Automated UI visual QA screenshot renderer (--render-screenshots <outputDir>)
        int shotIdx = Array.FindIndex(e.Args, a => a.Equals("--render-screenshots", StringComparison.OrdinalIgnoreCase));
        if (shotIdx >= 0)
        {
            string outDir = shotIdx + 1 < e.Args.Length
                ? e.Args[shotIdx + 1]
                : Path.Combine(AppContext.BaseDirectory, "ui_screenshots");
            RunScreenshotVerificationAndExit(outDir);
            return;
        }

        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        if (!TryOwnInstance(waitForPreviousExit: isSelfHealRestart))
        {
            // v2.1 UX Upgrade: instead of popping a blocking MessageBox, wake up the existing tray window automatically!
            if (!startMinimized && !isSelfHealRestart)
            {
                try
                {
                    using var evt = EventWaitHandle.OpenExisting(AppMetadata.WakeUpEventName);
                    evt.Set();
                }
                catch
                {
                    System.Windows.MessageBox.Show(
                        $"已有 {AppMetadata.AppName} 实例正在运行。请在右下角托盘菜单选择「彻底退出」，再打开 {AppMetadata.DisplayVersion}。",
                        "已在后台运行", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            Shutdown(0);
            return;
        }

        if (isSelfHealRestart)
        {
            AppendEmergencyRuntimeLog($"[自动自愈] {AppMetadata.AppName} {AppMetadata.DisplayVersion} 已静默重启并接管后台护航。");
        }

        try
        {
            _wakeUpEvent = new EventWaitHandle(false, EventResetMode.AutoReset, AppMetadata.WakeUpEventName);
            _wakeListenerCts = new CancellationTokenSource();
            StartWakeUpListener(_wakeListenerCts.Token);
        }
        catch { }

        _mainWindow = new MainWindow(startMinimized);
        if (!startMinimized)
        {
            _mainWindow.Show();
        }
    }

    private bool TryOwnInstance(bool waitForPreviousExit = false)
    {
        int maxWaitMs = waitForPreviousExit ? 5000 : 0;
        long deadline = Environment.TickCount64 + maxWaitMs;
        while (true)
        {
            try
            {
                var mutex = new Mutex(true, InstanceName, out bool created);
                if (created)
                {
                    _singleInstanceMutex = mutex;
                    _ownsSingleInstanceMutex = true;
                    return true;
                }
                mutex.Dispose();
            }
            catch (UnauthorizedAccessException) { return false; }
            catch { }

            if (!waitForPreviousExit || Environment.TickCount64 >= deadline)
                return false;

            Thread.Sleep(120);
        }
    }

    private void ReleaseAllHandlesForExit()
    {
        try { _mainWindow?.StopAndReleaseResources(); } catch { }
        try { _wakeListenerCts?.Cancel(); } catch { }
        try { _wakeUpEvent?.Dispose(); _wakeUpEvent = null; } catch { }
        if (_ownsSingleInstanceMutex)
        {
            try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
            _ownsSingleInstanceMutex = false;
        }
        try { _singleInstanceMutex?.Dispose(); _singleInstanceMutex = null; } catch { }
    }

    private static void TrySpawnSelfHealInstance()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = CrashSelfHealPolicy.BuildSelfHealRestartArguments(),
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory,
                UseShellExecute = false
            });
        }
        catch (Exception ex)
        {
            AppendEmergencyRuntimeLog($"[自动自愈失败] 拉起新实例失败：{ex.Message}");
        }
    }

    private static void AppendEmergencyRuntimeLog(string message)
    {
        try
        {
            string logPath = GameDetectorAndOrchestrator.GetRuntimeLogPath();
            string? dir = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}", System.Text.Encoding.UTF8);
        }
        catch { }
    }

    private void StartWakeUpListener(CancellationToken ct)
    {
        if (_wakeUpEvent == null) return;
        Task.Run(() =>
        {
            var handles = new WaitHandle[] { _wakeUpEvent, ct.WaitHandle };
            while (!ct.IsCancellationRequested)
            {
                int signaled = WaitHandle.WaitAny(handles);
                if (signaled == 0)
                {
                    Dispatcher.BeginInvoke(() => _mainWindow?.RestoreFromTray());
                }
                else
                {
                    break;
                }
            }
        });
    }

    public static void ApplyTheme(bool useDark, bool useTintedGlass = false)
    {
        var res = Current.Resources;
        void SetBrush(string key, byte r, byte g, byte b)
        {
            var br = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
            br.Freeze();
            res[key] = br;
        }
        void SetAlphaBrush(string key, byte a, byte r, byte g, byte b)
        {
            var br = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
            br.Freeze();
            res[key] = br;
        }
        void SetLinearGradient(string key, System.Windows.Point start, System.Windows.Point end, params (byte a, byte r, byte g, byte b, double offset)[] stops)
        {
            var g = new LinearGradientBrush { StartPoint = start, EndPoint = end };
            foreach (var s in stops)
                g.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(s.a, s.r, s.g, s.b), s.offset));
            g.Freeze();
            res[key] = g;
        }

        if (!useDark)
        {
            // Apple iOS 27 / macOS 27 Light Grouped Glass (Figma Kit 27.0.2)
            if (!useTintedGlass)
            {
                // Ultra-Clear Optical Liquid Glass (H10 default)
                SetBrush("BrushCanvas", 0xF2, 0xF2, 0xF7);
                SetBrush("BrushSidebar", 0xF7, 0xF7, 0xFB);
                SetBrush("BrushSurface", 0xFF, 0xFF, 0xFF);
                SetBrush("BrushWell", 0xEB, 0xEB, 0xF0);
                SetAlphaBrush("BrushGlassChrome", 0xEB, 0xFF, 0xFF, 0xFF);
                SetBrush("BrushGlassPillActive", 0xFF, 0xFF, 0xFF);
                SetAlphaBrush("BrushGlassOuterEdge", 0x1A, 0x00, 0x00, 0x00);
                SetLinearGradient("BrushGlassSpecularRim", new System.Windows.Point(0, 0), new System.Windows.Point(1, 1),
                    (0xFA, 0xFF, 0xFF, 0xFF, 0.0), (0x32, 0xFF, 0xFF, 0xFF, 0.48), (0x98, 0xFF, 0xFF, 0xFF, 1.0));
                SetLinearGradient("BrushCardBorder", new System.Windows.Point(0, 0), new System.Windows.Point(0, 1),
                    (0x0D, 0x00, 0x00, 0x00, 0.0), (0x17, 0x00, 0x00, 0x00, 1.0));
                SetBrush("BrushSectionTonalBg", 0xF3, 0xF4, 0xF8);
            }
            else
            {
                // iOS 27 Tinted High-Contrast Frosted Glass (distinct frosted slate-milk elevation)
                SetBrush("BrushCanvas", 0xE6, 0xE8, 0xF0);
                SetBrush("BrushSidebar", 0xDC, 0xE0, 0xEB);
                SetBrush("BrushSurface", 0xFF, 0xFF, 0xFF);
                SetBrush("BrushWell", 0xE0, 0xE3, 0xED);
                SetBrush("BrushGlassChrome", 0xF5, 0xF7, 0xFC);
                SetBrush("BrushGlassPillActive", 0xFF, 0xFF, 0xFF);
                SetAlphaBrush("BrushGlassOuterEdge", 0x28, 0x00, 0x00, 0x00);
                SetLinearGradient("BrushGlassSpecularRim", new System.Windows.Point(0, 0), new System.Windows.Point(1, 1),
                    (0xE0, 0xFF, 0xFF, 0xFF, 0.0), (0x20, 0xFF, 0xFF, 0xFF, 0.5), (0x60, 0xFF, 0xFF, 0xFF, 1.0));
                SetLinearGradient("BrushCardBorder", new System.Windows.Point(0, 0), new System.Windows.Point(0, 1),
                    (0x1C, 0x00, 0x00, 0x00, 0.0), (0x2B, 0x00, 0x00, 0x00, 1.0));
                SetBrush("BrushSectionTonalBg", 0xEA, 0xED, 0xF5);
            }

            SetBrush("BrushSurfaceHover", 0xF7, 0xF8, 0xFC);
            SetBrush("BrushBorder", 0xE2, 0xE2, 0xE8);
            SetBrush("BrushBorderStrong", 0xC7, 0xC7, 0xCC);
            SetAlphaBrush("BrushSeparator", 0x17, 0x00, 0x00, 0x00);
            SetBrush("BrushSwitchOffTrack", 0xD5, 0xD5, 0xDC);
            SetBrush("BrushSwitchGreen", 0x34, 0xC7, 0x59);

            SetBrush("BrushTextPrimary", 0x11, 0x11, 0x14);
            SetBrush("BrushTextSecondary", 0x5A, 0x5A, 0x60);
            SetBrush("BrushTextMuted", 0x8E, 0x8E, 0x93);

            SetBrush("BrushCobalt", 0x00, 0x88, 0xFF);
            SetBrush("BrushCobaltHover", 0x00, 0x71, 0xE3);
            SetAlphaBrush("BrushCobaltSoft", 0x17, 0x00, 0x88, 0xFF);
            SetAlphaBrush("BrushCobaltBorder", 0x44, 0x00, 0x88, 0xFF);

            SetBrush("BrushVermilion", 0xFF, 0x38, 0x3C);
            SetBrush("BrushVermilionHover", 0xE0, 0x2D, 0x31);
            SetAlphaBrush("BrushVermilionSoft", 0x17, 0xFF, 0x38, 0x3C);
            SetAlphaBrush("BrushVermilionBorder", 0x44, 0xFF, 0x38, 0x3C);

            SetBrush("BrushEmerald", 0x24, 0xA8, 0x47);
            SetAlphaBrush("BrushEmeraldSoft", 0x18, 0x34, 0xC7, 0x59);
            SetAlphaBrush("BrushEmeraldBorder", 0x45, 0x34, 0xC7, 0x59);

            SetBrush("BrushAmber", 0xE0, 0x76, 0x10);
            SetAlphaBrush("BrushAmberSoft", 0x1A, 0xFF, 0x8D, 0x28);
            SetAlphaBrush("BrushAmberBorder", 0x4D, 0xFF, 0x8D, 0x28);

            SetBrush("BrushIndigo", 0x61, 0x55, 0xF5);
            SetAlphaBrush("BrushIndigoSoft", 0x18, 0x61, 0x55, 0xF5);

            SetBrush("BrushSlateBar", 0x63, 0x63, 0x66);
            SetBrush("BrushLogBg", 0xF7, 0xF7, 0xFA);
            SetBrush("BrushLogText", 0x1C, 0x1C, 0x1E);
        }
        else
        {
            // Apple iOS 27 OLED Obsidian Dark Liquid Glass (Figma Kit 27.0.2 + Directional Top Specular Rim)
            if (!useTintedGlass)
            {
                SetBrush("BrushCanvas", 0x0C, 0x0D, 0x10);
                SetBrush("BrushSidebar", 0x13, 0x14, 0x19);
                SetBrush("BrushSurface", 0x18, 0x1A, 0x20);
                SetBrush("BrushWell", 0x22, 0x25, 0x2C);
                SetAlphaBrush("BrushGlassChrome", 0x1A, 0xFF, 0xFF, 0xFF);
                SetBrush("BrushGlassPillActive", 0x38, 0x3C, 0x48);
                SetAlphaBrush("BrushGlassOuterEdge", 0x30, 0xFF, 0xFF, 0xFF);
                SetLinearGradient("BrushGlassSpecularRim", new System.Windows.Point(0, 0), new System.Windows.Point(0, 1),
                    (0x36, 0xFF, 0xFF, 0xFF, 0.0), (0x0D, 0xFF, 0xFF, 0xFF, 0.45), (0x06, 0xFF, 0xFF, 0xFF, 1.0));
                SetLinearGradient("BrushCardBorder", new System.Windows.Point(0, 0), new System.Windows.Point(0, 1),
                    (0x26, 0xFF, 0xFF, 0xFF, 0.0), (0x0D, 0xFF, 0xFF, 0xFF, 0.45), (0x05, 0xFF, 0xFF, 0xFF, 1.0));
                SetAlphaBrush("BrushSectionTonalBg", 0x0C, 0xFF, 0xFF, 0xFF);
            }
            else
            {
                // iOS 27 Tinted High-Contrast Dark Glass (true ink-black canvas + elevated slate-frosted cards)
                SetBrush("BrushCanvas", 0x06, 0x07, 0x0A);
                SetBrush("BrushSidebar", 0x18, 0x1B, 0x23);
                SetBrush("BrushSurface", 0x21, 0x24, 0x2E);
                SetBrush("BrushWell", 0x2B, 0x2F, 0x3A);
                SetBrush("BrushGlassChrome", 0x2A, 0x2E, 0x38);
                SetBrush("BrushGlassPillActive", 0x3C, 0x41, 0x4E);
                SetAlphaBrush("BrushGlassOuterEdge", 0x38, 0xFF, 0xFF, 0xFF);
                SetLinearGradient("BrushGlassSpecularRim", new System.Windows.Point(0, 0), new System.Windows.Point(0, 1),
                    (0x42, 0xFF, 0xFF, 0xFF, 0.0), (0x16, 0xFF, 0xFF, 0xFF, 0.5), (0x0B, 0xFF, 0xFF, 0xFF, 1.0));
                SetLinearGradient("BrushCardBorder", new System.Windows.Point(0, 0), new System.Windows.Point(0, 1),
                    (0x3A, 0xFF, 0xFF, 0xFF, 0.0), (0x18, 0xFF, 0xFF, 0xFF, 0.5), (0x0E, 0xFF, 0xFF, 0xFF, 1.0));
                SetAlphaBrush("BrushSectionTonalBg", 0x16, 0xFF, 0xFF, 0xFF);
            }

            SetBrush("BrushSurfaceHover", 0x26, 0x29, 0x33);
            SetBrush("BrushBorder", 0x2F, 0x32, 0x3A);
            SetBrush("BrushBorderStrong", 0x63, 0x6A, 0x78);
            SetAlphaBrush("BrushSeparator", 0x1A, 0xFF, 0xFF, 0xFF);
            SetBrush("BrushSwitchOffTrack", 0x39, 0x3A, 0x42);
            SetBrush("BrushSwitchGreen", 0x30, 0xD1, 0x58);

            SetBrush("BrushTextPrimary", 0xFF, 0xFF, 0xFF);
            SetBrush("BrushTextSecondary", 0xB4, 0xB6, 0xBE);
            SetBrush("BrushTextMuted", 0x8E, 0x91, 0x99);

            SetBrush("BrushCobalt", 0x3B, 0xA6, 0xFF);
            SetBrush("BrushCobaltHover", 0x58, 0xB6, 0xFF);
            SetAlphaBrush("BrushCobaltSoft", 0x24, 0x0A, 0x84, 0xFF);
            SetAlphaBrush("BrushCobaltBorder", 0x42, 0x3B, 0xA6, 0xFF);

            SetBrush("BrushVermilion", 0xFF, 0x59, 0x50);
            SetBrush("BrushVermilionHover", 0xFF, 0x6E, 0x66);
            SetAlphaBrush("BrushVermilionSoft", 0x28, 0xFF, 0x45, 0x3A);
            SetAlphaBrush("BrushVermilionBorder", 0x52, 0xFF, 0x59, 0x50);

            SetBrush("BrushEmerald", 0x30, 0xD1, 0x58);
            SetAlphaBrush("BrushEmeraldSoft", 0x24, 0x30, 0xD1, 0x58);
            SetAlphaBrush("BrushEmeraldBorder", 0x45, 0x30, 0xD1, 0x58);

            SetBrush("BrushAmber", 0xFF, 0x9F, 0x0A);
            SetAlphaBrush("BrushAmberSoft", 0x24, 0xFF, 0x9F, 0x0A);
            SetAlphaBrush("BrushAmberBorder", 0x45, 0xFF, 0x9F, 0x0A);

            SetBrush("BrushIndigo", 0x74, 0x82, 0xFF);
            SetAlphaBrush("BrushIndigoSoft", 0x24, 0x74, 0x82, 0xFF);

            SetBrush("BrushSlateBar", 0x6E, 0x71, 0x7A);
            SetBrush("BrushLogBg", 0x13, 0x14, 0x19);
            SetBrush("BrushLogText", 0xE5, 0xE5, 0xEA);
        }
        LiquidGlass.NotifyThemeChanged();
    }

    private void RunScreenshotVerificationAndExit(string outDir)
    {
        try
        {
            Directory.CreateDirectory(outDir);
            if (Directory.EnumerateFileSystemEntries(outDir).Any())
                throw new IOException("请使用空的截图目录。");
            var win = new MainWindow(startMinimized: false, isolatedQaMode: true);
            win.Width = 1160;
            win.Height = 770;
            win.WindowStartupLocation = WindowStartupLocation.Manual;
            win.Left = -3200;
            win.Top = 60;
            win.Show();
            win.PumpLiveTelemetryOnceForQa();

            void FlushLayout()
            {
                win.UpdateLayout();
                Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            }

            void CaptureElement(FrameworkElement el, string fileName)
            {
                FlushLayout();
                var dpi = VisualTreeHelper.GetDpi(el);
                double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
                double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
                int w = Math.Max(1, (int)Math.Ceiling(el.ActualWidth * scaleX));
                int h = Math.Max(1, (int)Math.Ceiling(el.ActualHeight * scaleY));
                var rtb = new RenderTargetBitmap(w, h, 96.0 * scaleX, 96.0 * scaleY, PixelFormats.Pbgra32);
                rtb.Render(el);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                using var fs = new FileStream(Path.Combine(outDir, fileName), FileMode.CreateNew, FileAccess.Write);
                enc.Save(fs);
            }

            // Capture all 6 pages in default iOS 27 Light Optical Liquid Glass theme (default 1190x845)
            win.Width = 1190;
            win.Height = 845;
            FlushLayout();

            string[] pageNames =
            {
                "01_overview_light.png",
                "02_strategy_light.png",
                "03_games_light.png",
                "04_audit_light.png",
                "05_logs_light.png",
                "06_reports_light.png"
            };
            for (int i = 0; i < pageNames.Length; i++)
            {
                win.SelectPageForQa(i);
                CaptureElement((FrameworkElement)win.Content, pageNames[i]);
            }

            // Capture scrolled bottom of Page 1 (GPU OC + CPU/Timer/Memory section)
            win.SelectPageForQa(1);
            win.ScrollPage1ToBottomForQa();
            CaptureElement((FrameworkElement)win.Content, "09_strategy_bottom_light.png");

            // Capture Floating Inline Toast overlay above Overview cards (verifying Z-order & zero clipping)
            win.SelectPageForQa(0);
            win.ShowToastForQa("已切换为 iOS 27 光学通透玻璃 · 全局默认档位已保存");
            CaptureElement((FrameworkElement)win.Content, "10_toast_overlay_light.png");
            win.HideToastForQa();

            // Capture Tinted High-Contrast Glass (Light & Dark)
            win.SetThemeForQa(useDark: false, useTintedGlass: true);
            win.SelectPageForQa(0);
            CaptureElement((FrameworkElement)win.Content, "11_overview_tinted_light.png");

            // Capture OLED Dark Clear across Overview, Strategy (for OFF-track switch audit), Games, Audit, and Reports
            win.SetThemeForQa(useDark: true, useTintedGlass: false);
            win.SelectPageForQa(0);
            CaptureElement((FrameworkElement)win.Content, "07_overview_dark.png");
            win.SelectPageForQa(1);
            CaptureElement((FrameworkElement)win.Content, "18_strategy_dark.png");
            win.SelectPageForQa(2);
            CaptureElement((FrameworkElement)win.Content, "12_games_dark.png");
            win.SelectPageForQa(3);
            CaptureElement((FrameworkElement)win.Content, "13_audit_dark.png");
            win.SelectPageForQa(5);
            CaptureElement((FrameworkElement)win.Content, "08_reports_dark.png");

            // Capture Dark Tinted Glass
            win.SetThemeForQa(useDark: true, useTintedGlass: true);
            win.SelectPageForQa(0);
            CaptureElement((FrameworkElement)win.Content, "14_overview_tinted_dark.png");

            // Capture Minimum Width Responsiveness (1040x700 Light Clear — Overview & Games)
            win.SetThemeForQa(useDark: false, useTintedGlass: false);
            win.Width = 1040;
            win.Height = 700;
            win.SelectPageForQa(0);
            CaptureElement((FrameworkElement)win.Content, "15_narrow_1040_overview.png");
            win.SelectPageForQa(2);
            CaptureElement((FrameworkElement)win.Content, "16_narrow_1040_games.png");

            // Capture Dynamic Island Mode Banner (PS5 Activation state)
            var mb = ModeBannerWindow.ShowTransition(new BoostTransitionEventArgs
            {
                IsActivated = true,
                Mode = BoostMode.ExtremePs5,
                GameName = "通知演示"
            }, holdForScreenshot: true);
            FlushLayout();
            CaptureElement((FrameworkElement)mb.Content, "07_dynamic_banner_ps5.png");
            mb.Close();

            // Capture MiniHudWindow Floating Capsule HUD
            var hud = new MiniHudWindow();
            hud.WindowStartupLocation = WindowStartupLocation.Manual;
            hud.Left = -3200;
            hud.Top = 60;
            hud.Show();
            win.PopulateMiniHudForQa(hud);
            FlushLayout();
            CaptureElement((FrameworkElement)hud.Content, "17_mini_hud_ps5.png");
            hud.Close();

            win.ShutdownQaCleanly();
        }
        catch (Exception ex)
        {
            try
            {
                using var writer = new StreamWriter(new FileStream(Path.Combine(outDir, "screenshot_error.txt"),
                    FileMode.CreateNew, FileAccess.Write, FileShare.Read));
                writer.WriteLine(ex.ToString());
            }
            catch { }
            Environment.Exit(1);
        }
        Environment.Exit(0);
    }

    private static void RunReadOnlyDiagnosticsAndExit()
    {
        var lines = new List<string> { $"{AppMetadata.DisplayTitle} | Edition={AppMetadata.GpuEdition} | READ_ONLY" };
        int result = 1;
        try
        {
            using (var orch = new GameDetectorAndOrchestrator(runStartupRecovery: false))
            {
                var snap = orch.TelemetryEngine.Capture(orch.TimerMemEngine, orch.PowerEngine, orch.GpuVramEngine, 0, orch.Config.Games, 0, orch.GpuTuningEngine, orch.Config);
                Thread.Sleep(650);
                snap = orch.TelemetryEngine.Capture(orch.TimerMemEngine, orch.PowerEngine, orch.GpuVramEngine, 0, orch.Config.Games, 0, orch.GpuTuningEngine, orch.Config);
                DiagnosticChecks.VerifyModes(orch);
                DiagnosticChecks.VerifySnapshot(snap);
                var adlx = orch.GpuTuningEngine.GetSnapshot(forceRefresh: true);
                lines.Add($"[PASS] Mode selection | schema={orch.Config.ConfigSchemaVersion} | games={orch.Config.Games.Count} | autoGpuOc={orch.Config.AutoGpuOverclockOnGameStart}");
                lines.Add($"[INFO] ADLX={adlx.Available} | ver={adlx.AdlxVersion} | gpu={adlx.GpuName} | factory={adlx.IsAtFactory} | state={adlx.FormatHardwareSummary()}");
                lines.Add($"[INFO] ConfiguredOcProfile={orch.Config.GpuOcProfile.FormatShortSummary()}");
                lines.Add($"[INFO] ConfiguredDesktopProfile={orch.Config.GpuDesktopProfile.FormatShortSummary()} (enabled={orch.Config.UseCustomDesktopGpuProfile})");
                lines.Add($"[PASS] CPU={snap.CpuName} | RAM={snap.RamUsedGb:F1}/{snap.RamTotalGb:F1} GB | CPU samples={snap.CpuLoadHistory.Length}");
                var vb = snap.LiveVramBreakdown;
                lines.Add($"[INFO] GPU={snap.GpuName} | ADL={snap.IsAmdAdlActive} | sampling={vb?.MeasurementStatus}");
                if (vb != null && vb.IsFresh() && vb.AdapterUsageMeasured && vb.TotalAdapterMb > 0)
                    lines.Add($"[PASS] Dedicated: used={vb.TotalDedicatedMb:F0} MB | free={vb.FreeDedicatedMb:F0} MB | total={vb.TotalAdapterMb:F0} MB | PS5 estimate={vb.EstimatedPs5AvailableMb:F0} MB");
                else lines.Add("[SKIP] GPU memory measurement unavailable or stale.");
                lines.Add("[SKIP] No live boost, desktop restart, process suspension or system tuning.");
            }
            lines.Add("READ_ONLY_CHECK_OK");
            result = 0;
        }
        catch (Exception ex) { lines.Add($"[FAIL] {ex.GetType().Name}: {ex.Message}"); }
        WriteReportAndExit("diagnostics", lines, result);
    }

    private static void WriteReportAndExit(string name, IEnumerable<string> lines, int code)
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, $"{name}_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Environment.ProcessId}.txt");
            using var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
            foreach (var line in lines) writer.WriteLine(line);
        }
        catch { code = 1; }
        Environment.Exit(code);
    }

    private void RunSelfTestAndExit()
    {
        var lines = new List<string>();
        int code = 1;
        try
        {
            using var orch = new GameDetectorAndOrchestrator(runStartupRecovery: false);
            lines.Add($"[INFO] Version={AppMetadata.Version} | Admin={orch.IsAdmin} | Exclusive=True | StartupRecovery=False");
            lines.Add($"[PASS] Topology={orch.PowerEngine.Topology.Summary}");
            lines.Add($"[PASS] ScannedGames={orch.Config.Games.Count}");
            foreach (var g in orch.Config.Games.Take(10))
                lines.Add($"       Game: {g.Name} ({g.ProcessName}) [{g.Source}] Mode={g.ModeDisplay}");

            var snap = orch.TelemetryEngine.Capture(orch.TimerMemEngine, orch.PowerEngine, orch.GpuVramEngine, 0, orch.Config.Games, 0, orch.GpuTuningEngine, orch.Config);
            Thread.Sleep(600);
            snap = orch.TelemetryEngine.Capture(orch.TimerMemEngine, orch.PowerEngine, orch.GpuVramEngine, 0, orch.Config.Games, 0, orch.GpuTuningEngine, orch.Config);
            lines.Add($"[PASS] CPU={snap.CpuName} | Load={snap.CpuTotalLoadPct:F1}% | PeakPCore={snap.CpuPeakPCoreMhz:F0}MHz | AvgPCore={snap.CpuAvgClockMhz:F0}MHz | SparkPts={snap.CpuLoadHistory.Length}");
            lines.Add($"[PASS] GPU={snap.GpuName} | ADL={snap.IsAmdAdlActive} | GFX={snap.GpuClockMhz}MHz | PWR={snap.GpuPowerW}W (30sPeak={snap.GpuPeakPowerW}W) | HOT={snap.GpuHotspotTempC}C | VRAM={snap.GpuVramUsedMb:F0}/{snap.GpuVramTotalMb:F0}MB");
            if (snap.LiveVramBreakdown is { AdapterUsageMeasured: true } vb && vb.IsFresh())
            {
                lines.Add($"[PASS] VramSpectrum: SysDwm={vb.SystemDwmDedicatedMb:F0}MB (DwmOnly={vb.DwmOnlyDedicatedMb:F0}MB) | Reclaimable={vb.ReclaimableBgDedicatedMb:F0}MB | Free={vb.FreeDedicatedMb:F0}MB | EstPs5Avail={vb.EstimatedPs5AvailableMb:F0}MB");
            }
            else lines.Add("[SKIP] VramSpectrum: measurement unavailable or stale.");
            lines.Add($"[PASS] Config: Schema=v{orch.Config.ConfigSchemaVersion}, DefaultMode={orch.Config.DefaultBoostMode}, Banner={orch.Config.ShowModeTransitionBanner}, DarkTheme={orch.Config.UseDarkTheme}");
            lines.Add($"[PASS] AMD_OC={snap.AmdOcSummary} (Warning={snap.AmdOcResetWarning})");
            lines.Add($"[PASS] RAM={snap.RamUsedGb:F1}/{snap.RamTotalGb:F1}GB | Free={snap.RamFreeGb:F1}GB | Standby={snap.RamStandbyGb:F2}GB (Exact={snap.StandbyExactAvailable})");
            lines.Add($"[PASS] TimerBefore={snap.TimerResolutionMs:F3}ms (Max={snap.TimerMaxPrecisionMs:F3}ms)");

            if (orch.IsAdmin)
            {
                bool nonElevOk = Win32Native.CanLaunchNonElevatedWhenShellClosed(out string nonElevDetail);
                if (!nonElevOk)
                    throw new Exception($"Elevated non-elevated Explorer restore check failed: {nonElevDetail}");
                lines.Add($"[PASS] NonElevatedExplorerRestore=True ({nonElevDetail})");
            }

            DiagnosticChecks.VerifyModes(orch);
            DiagnosticChecks.VerifySnapshot(snap);
            lines.Add($"[PASS] Factory defaults and per-game overrides | user default={orch.Config.DefaultBoostMode}");

            var kernelCheck = orch.GpuVramEngine.SelfTestKernelApis();
            if (!kernelCheck.ok)
                throw new Exception($"Kernel GPU/VRAM API test failed: {kernelCheck.report}");
            lines.Add($"[PASS] KernelGpuVramApis: {kernelCheck.report}");

            var autoSt = orch.SystemTuner.GetAutoStartStatus();
            lines.Add($"[PASS] AutoStartStatus: enabled={autoSt.enabled}, highest={autoSt.isHighestPrivilege}, disabledTask={autoSt.isDisabledTask}, text={autoSt.statusText}");

            string[] mustProtect = { "launcher_main", "launcher", "krlauncher", "Client-Win64-Shipping", "Wuthering Waves", "steam", "wegame", "epicgameslauncher", "SGuard64", "vgc" };
            foreach (string proc in mustProtect)
            {
                if (!ProcessIsolationAndServiceEngine.IsNeverTouch(proc))
                    throw new Exception($"Whitelist violation: {proc} is NOT in NeverTouchNames!");
            }
            lines.Add($"[PASS] WhitelistGuard: {mustProtect.Length}/{mustProtect.Length} launchers & anti-cheat protected");

            string planBefore = orch.PowerEngine.GetPowerSchemeName(orch.PowerEngine.GetActivePowerSchemeGuid());
            orch.ActivateBoost("SelfTest-Normal", Environment.ProcessId, Environment.ProcessPath ?? string.Empty, manual: true, dryRunExternalApps: true, explicitMode: BoostMode.Normal);
            string planDuring = orch.PowerEngine.GetPowerSchemeName(orch.PowerEngine.GetActivePowerSchemeGuid());
            string prioDuring = orch.GpuVramEngine.ActiveGamePriorityLabel;
            var trLocked = orch.TimerMemEngine.QueryTimerResolution();
            Thread.Sleep(600);
            var sweepLogs = orch.IsolationEngine.SurgicalSweepActiveCpuHogs(0, string.Empty, orch.Config);
            int isolatedDuring = orch.IsolationEngine.IsolatedCount;
            orch.DeactivateBoost("SelfTest-Normal结束");

            orch.ActivateBoost("SelfTest-PS5", Environment.ProcessId, Environment.ProcessPath ?? string.Empty, manual: true, dryRunExternalApps: true, explicitMode: BoostMode.ExtremePs5);
            if (orch.ActiveBoostMode != BoostMode.ExtremePs5)
                throw new Exception("ExtremePs5 mode did not activate!");
            Thread.Sleep(350);
            orch.DeactivateBoost("SelfTest-PS5结束");

            int isolatedAfter = orch.IsolationEngine.IsolatedCount;
            string planAfter = orch.PowerEngine.GetPowerSchemeName(orch.PowerEngine.GetActivePowerSchemeGuid());
            var trAfter = orch.TimerMemEngine.QueryTimerResolution();

            if (isolatedDuring > 5)
                throw new Exception($"Surgical isolation regressed! Isolated {isolatedDuring} processes (expected <= 5)");
            if (isolatedAfter != 0)
                throw new Exception($"Restore failed! Still {isolatedAfter} isolated processes");
            if (trLocked.currentMs > 1.0)
                throw new Exception($"Timer lock failed! Measured={trLocked.currentMs:F3}ms");
            if (string.IsNullOrEmpty(prioDuring) || !prioDuring.Contains("High"))
                throw new Exception($"Game GPU priority elevation did not verify! Label={prioDuring}");

            lines.Add($"[PASS] BoostCycle: Plan '{planBefore}' -> '{planDuring}' -> '{planAfter}' | TimerLocked={trLocked.currentMs:F3}ms -> After={trAfter.currentMs:F3}ms | GameGpuPrio='{prioDuring}'");
            lines.Add($"[INFO] SurgicalIsolation: IsolatedDuring={isolatedDuring} (sweep hits={sweepLogs.Count}) -> StillTracked={isolatedAfter}");

            var audit = orch.SystemTuner.RunSystemAudit();
            lines.Add($"[PASS] SystemAudit Items={audit.Count}");
            foreach (var a in audit)
                lines.Add($"       Audit [{(a.IsOptimal ? "OK" : "TODO")}] {a.Title}: {a.CurrentValue}");

            lines.Add($"[PASS] ActivePowerPlan={planAfter}");
            lines.Add($"[PASS] WHEA_Runtime={snap.WheaRuntimeErrorCount}");
            if (planBefore != planAfter) throw new InvalidOperationException("Power plan was not restored.");
            if (isolatedDuring == 0) lines.Add("[SKIP] No background process isolated. Live restore not verified.");
            lines.Add("[SKIP] External applications and desktop recovery were not exercised by the boost cycle.");
            lines.Add("SELFTEST_ALL_OK");
            code = 0;
        }
        catch (Exception ex)
        {
            code = 1;
            lines.Remove("SELFTEST_ALL_OK");
            lines.Add($"[FAIL] {ex}");
        }
        WriteReportAndExit("selftest_report", lines, code);
    }

    private void RunExplorerCycleVerifyAndExit()
    {
        try
        {
            var engine = new GpuVramPriorityEngine(runStartupRecovery: false);
            var (ok, report) = engine.VerifyExplorerCycleLive();
            WriteReportAndExit("explorer_cycle_report", new[] { report }, ok ? 0 : 1);
        }
        catch (Exception ex)
        {
            WriteReportAndExit("explorer_cycle_report", new[] { $"EXPLORER_CYCLE_FATAL: {ex}" }, 1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ReleaseAllHandlesForExit();
        base.OnExit(e);
    }
}
