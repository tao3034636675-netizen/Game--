using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using FullThrottleGameMode.Native;

namespace FullThrottleGameMode.Core;

/// <summary>
/// Dedicated Windows 11 OS & Desktop Compositor (DWM) VRAM deep-reclamation helper:
/// - Purges headless Windows 11 UWP/XAML/WebView2 background VRAM bloat (SearchHost, WidgetBoard, LockApp, 0-window SnippingTool/Photos).
/// - Suppresses & restores Windows 11 global Acrylic/Mica transparency buffers (EnableTransparency) with durable journaling.
/// - Cleanly suspends & restores TranslucentTB taskbar blur hook (via ttb.exe AppExecutionAlias or shell:AppsFolder).
/// - Performs instant 0ms window minimization (temporarily suppressing SPI_SETANIMATION) so DWM releases 4K swapchains before freeze.
/// - Guards CrashReporter rescue strictly against stale pre-boost crash processes.
/// - Supports safe desktop-only DWM compositor refresh when no 3D game is active.
/// </summary>
internal static class WindowsDesktopVramCleaner
{
    private const string PersonalizeRegPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string DefaultTranslucentTbAppsFolder = @"shell:AppsFolder\28017CharlesMilette.TranslucentTB_v826wp6bftszj!TranslucentTB";

    private static readonly string[] KnownCrashReporterNames =
    {
        "CrashReporter", "REDEngineErrorReporter", "CrashReportClient", "UE4CrashReporter", "UnityCrashHandler64"
    };

    internal static (int killedHosts, int killedWebViews, List<string> cleanedNames) PurgeHeadlessWindowsVramBloat(
        int activeGamePid,
        string? gameDir,
        bool includeShellIslands)
    {
        var hostPidsPurged = new HashSet<int>();
        var cleanedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int killedHosts = 0;

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                int pid = p.Id;
                if (pid <= 4 || pid == activeGamePid || pid == Environment.ProcessId) continue;
                string name = p.ProcessName;
                if (VramProcessPolicy.VramNeverTouchNames.Contains(name)) continue;

                bool quickMatch = VramProcessPolicy.AlwaysPurgeableWin11Hosts.Contains(name) ||
                                  (includeShellIslands && VramProcessPolicy.ExplorerShellIslandHosts.Contains(name)) ||
                                  VramProcessPolicy.ZeroWindowPurgeableWin11Apps.Contains(name);
                if (!quickMatch) continue;

                if (!string.IsNullOrEmpty(gameDir))
                {
                    string? img = Win32Native.GetProcessImagePath(pid);
                    if (!string.IsNullOrEmpty(img) && img.StartsWith(gameDir, StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                int visibleWindows = VramProcessPolicy.ZeroWindowPurgeableWin11Apps.Contains(name)
                    ? Win32Native.CountUncloakedVisibleWindows(pid)
                    : 0;

                if (!VramProcessPolicy.ShouldPurgeWindowsSystemApp(name, visibleWindows, includeShellIslands))
                    continue;

                p.Kill();
                hostPidsPurged.Add(pid);
                cleanedNames.Add(name);
                killedHosts++;
            }
            catch { }
            finally { p.Dispose(); }
        }

        // Also reap orphaned WebView2 subtrees owned by purged SearchHost / WidgetBoard / Widgets hosts
        int killedWebViews = 0;
        if (hostPidsPurged.Count > 0)
        {
            foreach (var wv in Process.GetProcessesByName("msedgewebview2"))
            {
                try
                {
                    int cur = wv.Id;
                    bool ownedByPurgedHost = false;
                    for (int depth = 0; depth < 5; depth++)
                    {
                        int ppid = Win32Native.GetParentProcessId(cur);
                        if (ppid <= 4) break;
                        if (hostPidsPurged.Contains(ppid))
                        {
                            ownedByPurgedHost = true;
                            break;
                        }
                        cur = ppid;
                    }
                    if (ownedByPurgedHost)
                    {
                        wv.Kill();
                        killedWebViews++;
                    }
                }
                catch { }
                finally { wv.Dispose(); }
            }
        }

        try { Win32Native.DwmFlush(); } catch { }
        return (killedHosts, killedWebViews, cleanedNames.OrderBy(x => x).ToList());
    }

    internal static string? DisableWindowsTransparencyForExtreme(
        ref bool disabledByUs,
        ref int? origTransparency,
        Action persistJournal)
    {
        if (disabledByUs) return null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeRegPath, writable: true);
            if (key == null) return null;
            object? raw = key.GetValue("EnableTransparency");
            int cur = raw != null ? Convert.ToInt32(raw) : 0;
            if (cur == 0) return null;

            origTransparency = cur;
            disabledByUs = true;
            try
            {
                persistJournal();
            }
            catch
            {
                disabledByUs = false;
                origTransparency = null;
                return "[Windows显存] 透明特效恢复账本写入失败，已保持原系统透明设置。";
            }

            key.SetValue("EnableTransparency", 0, RegistryValueKind.DWord);
            Win32Native.BroadcastImmersiveThemeChange();
            return "[PS5压榨系统显存] 已临时关闭 Win11 全局 Mica/亚克力透明模糊缓冲（退游戏自动恢复透明特效）";
        }
        catch
        {
            return null;
        }
    }

    internal static string? RestoreWindowsTransparencyIfNeeded(
        ref bool disabledByUs,
        ref int? origTransparency)
    {
        if (!disabledByUs && !origTransparency.HasValue) return null;
        int target = origTransparency ?? 1;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeRegPath, writable: true);
            if (key == null) return "[Windows还原] 透明特效注册表暂不可写，保留记录供重试。";
            key.SetValue("EnableTransparency", target, RegistryValueKind.DWord);
            int verify = Convert.ToInt32(key.GetValue("EnableTransparency") ?? -1);
            if (verify != target) return "[Windows还原] 透明特效回读未确认，保留记录供重试。";

            disabledByUs = false;
            origTransparency = null;
            Win32Native.BroadcastImmersiveThemeChange();
            return "[Windows还原] 已恢复 Win11 原系统透明毛玻璃特效。";
        }
        catch
        {
            return "[Windows还原] 透明特效暂未恢复，保留记录供重试。";
        }
    }

    internal static string ResolveTranslucentTbLaunchTarget()
    {
        try
        {
            string winApps = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps");
            if (Directory.Exists(winApps))
            {
                string directTtb = Path.Combine(winApps, "ttb.exe");
                if (File.Exists(directTtb)) return directTtb;

                string directFull = Path.Combine(winApps, "TranslucentTB.exe");
                if (File.Exists(directFull)) return directFull;

                foreach (string sub in Directory.GetDirectories(winApps, "*TranslucentTB*"))
                {
                    string subTtb = Path.Combine(sub, "ttb.exe");
                    if (File.Exists(subTtb)) return subTtb;
                    string subFull = Path.Combine(sub, "TranslucentTB.exe");
                    if (File.Exists(subFull)) return subFull;
                }
            }
        }
        catch { }

        return DefaultTranslucentTbAppsFolder;
    }

    internal static string? StopTranslucentTbForExtreme(
        ref bool stoppedByUs,
        ref string? launchTarget,
        Action persistJournal)
    {
        if (stoppedByUs) return null;
        var procs = Process.GetProcessesByName("TranslucentTB");
        if (procs.Length == 0) return null;

        try
        {
            string resolved = ResolveTranslucentTbLaunchTarget();
            stoppedByUs = true;
            launchTarget = resolved;
            try
            {
                persistJournal();
            }
            catch
            {
                stoppedByUs = false;
                launchTarget = null;
                return "[任务栏显存] TranslucentTB 恢复记录写入失败，已跳过暂退。";
            }

            int stopped = 0;
            foreach (var p in procs)
            {
                try { p.Kill(); stopped++; } catch { }
            }
            if (stopped > 0)
            {
                Win32Native.DwmFlush();
                return "[PS5压榨系统显存] 已暂退 TranslucentTB 卸载任务栏透明钩子与合成缓冲（防 Explorer 僵尸卡死，退游戏自动恢复）";
            }
            return null;
        }
        finally
        {
            foreach (var p in procs) p.Dispose();
        }
    }

    internal static string? RestoreTranslucentTbIfNeeded(
        ref bool stoppedByUs,
        ref string? launchTarget)
    {
        if (!stoppedByUs) return null;
        if (Win32Native.AnyProcessByName("TranslucentTB"))
        {
            stoppedByUs = false;
            launchTarget = null;
            return "[桌面还原] 已确认 TranslucentTB 运行。";
        }

        // Wait until taskbar Shell_TrayWnd exists before hooking TranslucentTB
        if (Win32Native.FindWindow("Shell_TrayWnd", null) == IntPtr.Zero)
            return "[桌面还原] 等待任务栏就绪后再恢复 TranslucentTB。";

        string target = string.IsNullOrWhiteSpace(launchTarget) ? ResolveTranslucentTbLaunchTarget() : launchTarget!;
        bool launched;
        if (target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
        {
            string explorerExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            launched = Win32Native.LaunchProcessNonElevated(explorerExe, target, Environment.GetFolderPath(Environment.SpecialFolder.Windows), showCmd: 0);
        }
        else if (File.Exists(target))
        {
            launched = Win32Native.LaunchProcessNonElevated(target, "", Path.GetDirectoryName(target) ?? "", showCmd: 0);
        }
        else
        {
            string explorerExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            launched = Win32Native.LaunchProcessNonElevated(explorerExe, DefaultTranslucentTbAppsFolder, Environment.GetFolderPath(Environment.SpecialFolder.Windows), showCmd: 0);
        }

        if (launched)
        {
            for (int i = 0; i < 15; i++)
            {
                if (Win32Native.AnyProcessByName("TranslucentTB"))
                {
                    stoppedByUs = false;
                    launchTarget = null;
                    return "[桌面还原] 已确认 TranslucentTB 恢复透明任务栏。";
                }
                Thread.Sleep(100);
            }
        }
        return "[桌面还原] TranslucentTB 暂未恢复，记录已保留供稍后重试。";
    }

    /// <summary>
    /// Temporarily disables Windows window-minimize fly-down animation (iMinAnimate=0) solely during batch minimize
    /// so DWM immediately releases 4K DirectComposition swapchain surfaces before background processes are frozen.
    /// </summary>
    internal static T RunWithoutMinimizeAnimation<T>(Func<T> action)
    {
        var origAnim = new Win32Native.ANIMATIONINFO
        {
            cbSize = (uint)Marshal.SizeOf<Win32Native.ANIMATIONINFO>()
        };
        bool readOk = false;
        bool changed = false;
        try
        {
            readOk = Win32Native.SystemParametersInfo(Win32Native.SPI_GETANIMATION, origAnim.cbSize, ref origAnim, 0);
            if (readOk && origAnim.iMinAnimate != 0)
            {
                var off = new Win32Native.ANIMATIONINFO
                {
                    cbSize = origAnim.cbSize,
                    iMinAnimate = 0
                };
                changed = Win32Native.SystemParametersInfo(Win32Native.SPI_SETANIMATION, off.cbSize, ref off, 0);
            }
            return action();
        }
        finally
        {
            if (readOk && changed)
            {
                try { Win32Native.SystemParametersInfo(Win32Native.SPI_SETANIMATION, origAnim.cbSize, ref origAnim, 0); }
                catch { }
            }
            try { Win32Native.DwmFlush(); } catch { }
        }
    }

    internal static bool IsEligibleDesktopWindowToMinimize(
        IntPtr hwnd,
        string procName,
        bool minimizeAllDesktop)
    {
        if (VramProcessPolicy.NeverMinimizeProcessNames.Contains(procName))
            return false;
        if (!minimizeAllDesktop && !VramProcessPolicy.MinimizableGpuApps.Contains(procName))
            return false;
        if (Win32Native.IsWindowCloaked(hwnd))
            return false;

        var clsSb = new StringBuilder(128);
        if (Win32Native.GetClassName(hwnd, clsSb, clsSb.Capacity) > 0 &&
            VramProcessPolicy.NeverMinimizeWindowClasses.Contains(clsSb.ToString()))
            return false;

        long exStyle = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
        if ((exStyle & (Win32Native.WS_EX_TOOLWINDOW | Win32Native.WS_EX_NOACTIVATE)) != 0)
            return false;
        if (Win32Native.GetWindow(hwnd, Win32Native.GW_OWNER) != IntPtr.Zero)
            return false;
        if (!Win32Native.GetWindowRect(hwnd, out var rc) || rc.Width < 160 || rc.Height < 100)
            return false;

        // Borderless custom-chrome windows (Electron/CEF/WPF) often have empty GetWindowText;
        // accept if either title is non-empty, app is a known GPU app, or window carries normal resize/caption/minimize styles.
        var titleSb = new StringBuilder(64);
        bool hasTitle = Win32Native.GetWindowText(hwnd, titleSb, titleSb.Capacity) > 0;
        if (hasTitle || VramProcessPolicy.MinimizableGpuApps.Contains(procName))
            return true;

        long style = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_STYLE).ToInt64();
        return (style & (Win32Native.WS_CAPTION | Win32Native.WS_THICKFRAME | Win32Native.WS_MINIMIZEBOX)) != 0;
    }

    /// <summary>
    /// Pure, deterministic predicate tested by isolated unit checks:
    /// prevents stale pre-boost CrashReporter processes from falsely restoring Explorer 0.1s after entering PS5 Mode.
    /// </summary>
    internal static bool IsActionableCrashReporter(
        DateTime? reporterStartUtc,
        DateTime boostActivatedUtc,
        int visibleWindowCount,
        bool activeGameExitedOrHung,
        bool inActiveGameDirectory)
    {
        // Stale process spawned more than 3 seconds BEFORE this boost session started must NEVER trigger rescue.
        if (reporterStartUtc.HasValue && reporterStartUtc.Value < boostActivatedUtc.AddSeconds(-3))
            return false;

        // If start time could not be queried, require both a visible crash window AND the active game exited/hung.
        if (!reporterStartUtc.HasValue)
            return visibleWindowCount > 0 && activeGameExitedOrHung;

        return visibleWindowCount > 0 || (inActiveGameDirectory && activeGameExitedOrHung);
    }

    internal static bool DetectActionableGameCrashReporter(
        DateTime boostActivatedUtc,
        int activeGamePid,
        string? activeGameExePath,
        HashSet<int> alreadyHandledPids,
        out string reporterSummary)
    {
        reporterSummary = string.Empty;
        string? gameDir = !string.IsNullOrWhiteSpace(activeGameExePath) ? Path.GetDirectoryName(activeGameExePath) : null;
        bool gameExitedOrHung = false;
        if (activeGamePid > 0)
        {
            try
            {
                using var gp = Process.GetProcessById(activeGamePid);
                gameExitedOrHung = gp.HasExited ||
                    (gp.MainWindowHandle != IntPtr.Zero && !Win32Native.IsWindowResponsive(gp.MainWindowHandle, 700));
            }
            catch { gameExitedOrHung = true; }
        }

        foreach (string cpName in KnownCrashReporterNames)
        {
            foreach (var p in Process.GetProcessesByName(cpName))
            {
                try
                {
                    if (alreadyHandledPids.Contains(p.Id)) continue;
                    DateTime? startUtc = null;
                    try { startUtc = p.StartTime.ToUniversalTime(); } catch { }
                    int visWins = Win32Native.CountUncloakedVisibleWindows(p.Id);
                    string? img = Win32Native.GetProcessImagePath(p.Id);
                    bool inGameDir = !string.IsNullOrEmpty(gameDir) && !string.IsNullOrEmpty(img) &&
                                     img.StartsWith(gameDir, StringComparison.OrdinalIgnoreCase);

                    if (IsActionableCrashReporter(startUtc, boostActivatedUtc, visWins, gameExitedOrHung, inGameDir))
                    {
                        alreadyHandledPids.Add(p.Id);
                        reporterSummary = $"{cpName}.exe (PID {p.Id})";
                        return true;
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        return false;
    }

    /// <summary>
    /// Pure focus-thaw gate: prevents false-positive launch thaw when the user clicks "Play" in Steam/Launcher
    /// and the launcher still holds foreground focus for ~5-15s before the game creates and focuses its 3D window.
    /// Once the game window owns foreground at least once (or 20s fallback elapses), real Alt-Tab thaws immediately.
    /// </summary>
    internal static bool ShouldAllowFocusThaw(
        int activeGamePid,
        int foregroundPid,
        int selfPid,
        ref bool gameHasOwnedForegroundOnce,
        DateTime boostActivatedUtc,
        DateTime nowUtc)
    {
        if (foregroundPid <= 4 || foregroundPid == selfPid)
            return false;

        if (activeGamePid > 0 && foregroundPid == activeGamePid)
        {
            gameHasOwnedForegroundOnce = true;
            return false;
        }

        double elapsedSec = boostActivatedUtc == DateTime.MinValue
            ? 999.0
            : Math.Max(0.0, (nowUtc - boostActivatedUtc).TotalSeconds);

        if (activeGamePid > 0)
            return gameHasOwnedForegroundOnce || elapsedSec >= 20.0;

        return elapsedSec >= 3.0;
    }
}
