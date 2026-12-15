using FullThrottleGameMode.Core;

internal static class WindowsVramChecks
{
    public static void Run()
    {
        int passed = 0;
        void Check(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException("WindowsVramChecks failed: " + reason);
            passed++;
        }

        // 1. Strict Red-Line & IME & Console Host Protection Invariants
        foreach (string protectedName in new[]
        {
            "clash-verge", "clash-verge-service", "verge-mihomo", "mihomo", "xray", "sing-box",
            "wetype_server", "wetype_renderer", "wetype_update", "textinputhost",
            "dwm", "explorer", "csrss", "sguard64", "vgc", "steam", "game--", "fullthrottlegamemode"
        })
        {
            Check(VramProcessPolicy.VramNeverTouchNames.Contains(protectedName),
                $"Red-line process {protectedName} must be in VramNeverTouchNames");
            Check(!VramProcessPolicy.ShouldPurgeWindowsSystemApp(protectedName, 0, includeShellIslands: true),
                $"Red-line process {protectedName} must never be purged as a Windows system app");
        }

        foreach (string neverFreeze in new[] { "stagedeck", "translucenttb", "windowsterminal", "openconsole", "cmd", "powershell", "pwsh" })
        {
            Check(VramProcessPolicy.NeverFreezeNames.Contains(neverFreeze) &&
                  !VramProcessPolicy.FreezableBackgroundApps.Contains(neverFreeze),
                $"Hook/console host {neverFreeze} must never be kernel-frozen");
        }

        // 2. Zero-Visible-Window UWP Purge Invariants (Headless bloat purged, open user windows 100% protected!)
        Check(VramProcessPolicy.ShouldPurgeWindowsSystemApp("snippingtool", uncloakedVisibleWindows: 0, includeShellIslands: false),
            "Headless 0-window SnippingTool background host must be eligible for VRAM purge");
        Check(!VramProcessPolicy.ShouldPurgeWindowsSystemApp("snippingtool", uncloakedVisibleWindows: 1, includeShellIslands: true),
            "Open SnippingTool editor window must NEVER be purged");
        Check(VramProcessPolicy.ShouldPurgeWindowsSystemApp("photos", uncloakedVisibleWindows: 0, includeShellIslands: false),
            "Prelaunched 0-window Photos background host must be eligible for VRAM purge");
        Check(!VramProcessPolicy.ShouldPurgeWindowsSystemApp("photos", uncloakedVisibleWindows: 1, includeShellIslands: true),
            "Visible Photos window must NEVER be purged");
        Check(VramProcessPolicy.ShouldPurgeWindowsSystemApp("widgetboard", uncloakedVisibleWindows: 0, includeShellIslands: false) &&
              VramProcessPolicy.ShouldPurgeWindowsSystemApp("searchhost", uncloakedVisibleWindows: 0, includeShellIslands: false),
            "Transient Win11 SearchHost and WidgetBoard hosts must be purgeable");
        Check(!VramProcessPolicy.ShouldPurgeWindowsSystemApp("startmenuexperiencehost", uncloakedVisibleWindows: 0, includeShellIslands: false) &&
              VramProcessPolicy.ShouldPurgeWindowsSystemApp("startmenuexperiencehost", uncloakedVisibleWindows: 0, includeShellIslands: true),
            "StartMenuExperienceHost only recycles when shell islands are included");

        // 3. Smart CrashReporter Guard Invariants (Prevents stale pre-boost CrashReporter false-positive Explorer respawn)
        var boostStart = new DateTime(2026, 12, 12, 6, 42, 29, DateTimeKind.Utc);
        Check(!WindowsDesktopVramCleaner.IsActionableCrashReporter(
                reporterStartUtc: boostStart.AddMinutes(-25),
                boostActivatedUtc: boostStart,
                visibleWindowCount: 1,
                activeGameExitedOrHung: false,
                inActiveGameDirectory: true),
            "Stale CrashReporter started 25 minutes before boost must NOT trigger Explorer respawn");

        Check(!WindowsDesktopVramCleaner.IsActionableCrashReporter(
                reporterStartUtc: boostStart.AddSeconds(2),
                boostActivatedUtc: boostStart,
                visibleWindowCount: 0,
                activeGameExitedOrHung: false,
                inActiveGameDirectory: true),
            "Pre-spawned headless crash watchdog child while game is healthy must NOT trigger Explorer respawn");

        Check(WindowsDesktopVramCleaner.IsActionableCrashReporter(
                reporterStartUtc: boostStart.AddSeconds(10),
                boostActivatedUtc: boostStart,
                visibleWindowCount: 1,
                activeGameExitedOrHung: false,
                inActiveGameDirectory: true),
            "Fresh visible CrashReporter dialog popped up during gameplay MUST trigger taskbar rescue");

        Check(WindowsDesktopVramCleaner.IsActionableCrashReporter(
                reporterStartUtc: boostStart.AddSeconds(15),
                boostActivatedUtc: boostStart,
                visibleWindowCount: 0,
                activeGameExitedOrHung: true,
                inActiveGameDirectory: true),
            "Fresh game-dir CrashReporter after active game exited/hung MUST trigger taskbar rescue");

        // 4. Honest 3-Way Non-Game VRAM Separation:
        //    - Pure OS/DWM floor (dwm, csrss, ShellHost) -> SystemFloor
        //    - Red-line protected resident (clash-verge, wetype_update) -> Protected Resident (neither SystemFloor nor Reclaimable)
        //    - Third-party animated launchers/apps (SilverPalaceLauncherCN, HoYoPlay, ego) -> Reclaimable (NEVER lumped into System!)
        Check(VramProcessPolicy.SystemFloorVramNames.Contains("dwm") &&
              VramProcessPolicy.SystemFloorVramNames.Contains("shellhost") &&
              !VramProcessPolicy.IsPs5Reclaimable("dwm"),
            "DWM and ShellHost belong strictly to SystemFloor");
        Check(!VramProcessPolicy.SystemFloorVramNames.Contains("clash-verge") &&
              !VramProcessPolicy.IsPs5Reclaimable("clash-verge") &&
              !VramProcessPolicy.IsPs5Reclaimable("wetype_update"),
            "Clash proxy and WeType IME status bar belong to Protected Resident, neither SystemFloor nor Reclaimable");
        Check(!VramProcessPolicy.SystemFloorVramNames.Contains("SilverPalaceLauncherCN") &&
              VramProcessPolicy.IsPs5Reclaimable("SilverPalaceLauncherCN"),
            "Third-party game launchers like SilverPalaceLauncherCN must be classified as Reclaimable background, never Windows System");
        Check(VramProcessPolicy.FreezableBackgroundApps.Contains("asus_framework") &&
              VramProcessPolicy.FreezableBackgroundApps.Contains("armourycrate") &&
              VramProcessPolicy.IsPs5Reclaimable("asus_framework"),
            "ASUS Armoury Crate framework must be kernel-frozen before GPU-child reset so it cannot respawn --type=gpu-process mid-game");

        // 5. Launch Focus-Thaw Gate (Prevents Steam/Launcher from self-thawing 0.1s after clicking Play before game opens window!)
        bool gameFocused = false;
        Check(!WindowsDesktopVramCleaner.ShouldAllowFocusThaw(
                activeGamePid: 65148, foregroundPid: 71416, selfPid: 80044,
                ref gameFocused, boostActivatedUtc: boostStart, nowUtc: boostStart.AddSeconds(7)),
            "Steam window still holding focus 7s after Play click (before game opens window) must NOT self-thaw");
        Check(!WindowsDesktopVramCleaner.ShouldAllowFocusThaw(
                activeGamePid: 65148, foregroundPid: 65148, selfPid: 80044,
                ref gameFocused, boostActivatedUtc: boostStart, nowUtc: boostStart.AddSeconds(8)) && gameFocused,
            "Game PID entering foreground must latch gameHasOwnedForegroundOnce = true without thawing anything");
        Check(WindowsDesktopVramCleaner.ShouldAllowFocusThaw(
                activeGamePid: 65148, foregroundPid: 71416, selfPid: 80044,
                ref gameFocused, boostActivatedUtc: boostStart, nowUtc: boostStart.AddSeconds(9)),
            "Once game has owned foreground, real user Alt-Tab back to Steam/Browser must thaw immediately");

        Console.WriteLine($"WindowsVramChecks PASS ({passed} assertions)");
    }
}
