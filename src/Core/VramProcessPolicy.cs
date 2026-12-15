using System.Diagnostics;
using FullThrottleGameMode.Native;

namespace FullThrottleGameMode.Core;

/// <summary>
/// Canonical single source of truth for process safety boundaries and VRAM reclamation policies.
/// Strictly enforces red-line protection for OS kernel, IME, Clash/Mihomo proxy, GPU drivers/OC, and anti-cheat.
/// </summary>
internal static class VramProcessPolicy
{
    internal static readonly HashSet<string> SystemFloorVramNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm", "csrss", "winlogon", "fontdrvhost", "system", "smss", "wininit",
        "services", "lsass", "svchost", "sihost", "shellhost", "textinputhost", "ctfmon",
        "hipsdaemon", "atiesrxx", "atieclxx"
    };

    // Processes whose WDDM PerformanceCounter Dedicated Usage includes shared DXGI Desktop Duplication surfaces.
    internal static readonly HashSet<string> SharedSurfaceDuplicationNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "amdrsserv", "amdrssrcext", "amdow", "gamebarftserver"
    };

    // STRICTLY PROTECTED: Never demote, freeze, or kill OS core, IME (incl. WeType status bar), GPU drivers, proxy, anti-cheat, or self.
    internal static readonly HashSet<string> VramNeverTouchNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // OS & Shell & Audio & Security & IME
        "system", "idle", "registry", "smss", "csrss", "wininit", "services", "lsass", "svchost",
        "winlogon", "dwm", "fontdrvhost", "sihost", "ctfmon", "explorer", "taskhostw", "runtimebroker",
        "audiodg", "conhost", "openconsole", "dllhost", "wmiprvse", "spoolsv", "securityhealthservice", "msmpeng",
        "textinputhost", "wetype_server", "wetype_renderer", "wetype_update", "wetype_service",
        "chsimetool", "sogoucloud", "sgtool", "hipsdaemon", "hipstray",
        // GPU Drivers & Recording/Overlay Services (managed only through dedicated safe DVRSafeExit workflow)
        "radeonsoftware", "amdrsserv", "amdrssrcext", "amdow", "amddvr", "atiesrxx", "atieclxx",
        "nvcontainer", "nvdisplay.container", "nvidia share", "igfxem",
        // Network / Proxy (Red-line protection — AGENTS.md §6)
        "clash-verge", "clash-verge-service", "verge-mihomo", "mihomo", "xray", "sing-box", "hysteria", "v2rayn",
        // Anti-Cheat (0 ban risk)
        "sguard64", "sguardsvc64", "ace-tray", "ace-base", "tenprotect", "taslogin",
        "vgc", "vgtray", "easyanticheat", "easyanticheat_eos", "beservice", "bedaisy",
        "faceitservice", "punkbuster", "pnkbstra", "pnkbstrb", "nprotect", "gameguard", "randgrid",
        // Core Game Platform & Overlay (include RTSS + PresentMon + LHM so PS5 OSD never gets frozen/demoted)
        "steam", "steamservice", "gameoverlayui",
        "rtss", "rtsshooksloader64", "rtssencoder", "msiafterburner",
        "presentmon", "presentmondataprovider", "presentmon-2.3.1-x64-dlss4", "presentmon-2.3.1-x64", "presentmon-1.10.0-x64",
        "lhmdataprovider",
        // Voice Chat
        "discord", "kook", "yy", "teamspeak", "ts3client_win64",
        // Self
        "game--", "fullthrottlegamemode"
    };

    // STRICTLY NEVER FREEZE: global low-level mouse/keyboard hooks, console hosts (prevents stdout pipe deadlock), live IM, launchers.
    internal static readonly HashSet<string> NeverFreezeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "stagedeck", "stagedeckwatchdog", "translucenttb", "autohotkey", "autohotkey64", "autohotkeyu64",
        "powertoys", "powertoys.awake", "powertoys.colorpickerui", "powertoys.fancyzones",
        "wallpaper32", "wallpaper64", "wallpaperservice32",
        "windowsterminal", "openconsole", "cmd", "powershell", "pwsh",
        "weixin", "wechat", "qq", "tim", "dingtalk", "feishu", "telegram", "discord", "kook", "yy",
        "steam", "steamservice", "gameoverlayui", "epicgameslauncher", "wegame", "launcher_main", "launcher", "krlauncher",
        "rtss", "rtsshooksloader64", "rtssencoder", "msiafterburner",
        "presentmon", "presentmondataprovider", "presentmon-2.3.1-x64-dlss4", "presentmon-2.3.1-x64", "presentmon-1.10.0-x64",
        "lhmdataprovider"
    };

    // Transient Windows 11 background WebView2/XAML hosts that Windows automatically respawns on demand.
    internal static readonly HashSet<string> AlwaysPurgeableWin11Hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "searchhost", "widgetboard", "widgets", "widgetservice", "lockapp"
    };

    // Additional Windows 11 Shell XAML islands safe to recycle when Explorer shell is suspended or DWM is washed on desktop.
    internal static readonly HashSet<string> ExplorerShellIslandHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "startmenuexperiencehost", "shellexperiencehost"
    };

    // Windows 11 inbox UWP/WinUI utilities that often linger headless in background for days holding 50-150 MB VRAM.
    // STRICT INVARIANT: ONLY purgeable when CountUncloakedVisibleWindows(pid) == 0 (never closes any visible user window!).
    internal static readonly HashSet<string> ZeroWindowPurgeableWin11Apps = new(StringComparer.OrdinalIgnoreCase)
    {
        "snippingtool", "photos", "winstore.app", "phoneexperiencehost", "systemsettings",
        "gamebar", "gamebarftserver", "xboxgamebarwidgets", "crossdeviceresume", "clinfo"
    };

    // Safe background apps eligible for Zero-Kill Kernel Freeze (NtSuspendProcess).
    internal static readonly HashSet<string> FreezableBackgroundApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "ego", "chrome", "msedge", "msedgewebview2", "firefox", "brave", "opera", "vivaldi", "arc", "360chrome", "qqbrowser", "doubao",
        "antigravity", "claude", "chatgpt", "code", "cursor", "windsurf", "reasonix-desktop", "obsidian", "amdnr-launcher",
        "asus_framework", "armourycrate", "armourycratesessionhelper",
        "steamwebhelper", "epicwebhelper", "tgp_browser", "riotclientuxrender", "玩家动力",
        "cloudmusic", "qqmusic", "spotify", "kugou", "kuwomusic", "yesplaymusic", "quark", "onedrive", "wallpaperui"
    };

    internal static readonly HashSet<string> MinimizableGpuApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "ego", "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc", "360chrome", "qqbrowser", "doubao",
        "antigravity", "claude", "chatgpt", "code", "cursor", "windsurf", "reasonix-desktop", "obsidian", "windowsterminal",
        "weixin", "wechat", "qq", "tim", "dingtalk", "feishu", "telegram",
        "steam", "amdnr-launcher", "epicgameslauncher", "wegame", "玩家动力",
        "cloudmusic", "qqmusic", "spotify", "kugou", "kuwomusic", "yesplaymusic",
        "snippingtool", "photos", "systemsettings", "quark", "radeonsoftware"
    };

    internal static readonly HashSet<string> DemotableBackgroundGpuApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "ego", "chrome", "msedge", "msedgewebview2", "firefox", "brave", "opera", "vivaldi", "arc", "360chrome", "qqbrowser", "doubao",
        "antigravity", "claude", "chatgpt", "codex-computer-use-swift", "code", "cursor", "windsurf", "reasonix-desktop", "obsidian",
        "windowsterminal", "weixin", "wechat", "wechatappex", "qq", "tim", "dingtalk", "feishu", "telegram",
        "steamwebhelper", "amdnr-launcher", "epicwebhelper", "tgp_browser", "riotclientuxrender", "玩家动力",
        "cloudmusic", "qqmusic", "spotify", "kugou", "kuwomusic", "yesplaymusic",
        "snippingtool", "photos", "winstore.app", "phoneexperiencehost", "quark",
        "onedrive", "wallpaperui", "wallpaper32", "wallpaper64", "stagedeck", "translucenttb", "mumunxmain", "todesk"
    };

    // Stateless / cloud-synced entertainment & third-party launcher VRAM hogs closed cleanly in PS5 Mode and auto-restored on exit.
    internal static readonly HashSet<string> ExtremeClosableApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "spotify", "cloudmusic", "qqmusic", "kugou", "kuwomusic", "yesplaymusic", "amdnr-launcher"
    };

    // Chromium/Electron/CEF/WebView2 apps whose isolated `--type=gpu-process` child can be safely reset to flush 100-1200 MB VRAM.
    internal static readonly HashSet<string> ResettableGpuChildApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "steamwebhelper", "epicwebhelper", "tgp_browser", "riotclientuxrender", "玩家动力",
        "chrome", "msedge", "msedgewebview2", "ego", "brave", "opera", "vivaldi", "arc", "360chrome", "qqbrowser", "quark", "doubao",
        "antigravity", "claude", "chatgpt", "code", "cursor", "windsurf", "reasonix-desktop", "obsidian",
        "wechatappex", "spotify", "cloudmusic", "qqmusic", "kugou", "kuwomusic", "yesplaymusic"
    };

    internal static readonly HashSet<string> Ps5ReclaimableExtraNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "wallpaper32", "wallpaper64", "wallpaperui", "stagedeck", "translucenttb",
        "amdrssrcext", "amdrsserv", "amdow", "radeonsoftware",
        "weixin", "wechatappex", "explorer",
        "startmenuexperiencehost", "searchhost", "shellexperiencehost", "textinputhost",
        "widgetboard", "widgets", "widgetservice", "lockapp",
        "snippingtool", "photos", "winstore.app", "phoneexperiencehost", "gamebar", "gamebarftserver", "xboxgamebarwidgets", "clinfo"
    };

    internal static readonly HashSet<string> NeverMinimizeWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW",
        "NotifyIconOverflowWindow", "Windows.UI.Core.CoreWindow", "DV2ControlHost",
        "TopLevelWindowForOverflowXamlIsland", "tooltips_class32", "Xaml_WindowedPopupClass",
        "ApplicationManager_DesktopShellWindow", "EdgeUiInputTopWndClass", "StatusBarWnd"
    };

    internal static readonly HashSet<string> NeverMinimizeProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "gamepp", "rtss", "rtsshooksloader64", "msiafterburner",
        "presentmon", "presentmondataprovider", "presentmon-2.3.1-x64-dlss4", "presentmon-2.3.1-x64", "lhmdataprovider",
        "game--", "fullthrottlegamemode",
        "textinputhost", "ctfmon", "wetype_server", "wetype_renderer", "wetype_update", "wetype_service", "chsimetool"
    };

    // Subset of VramNeverTouchNames that PS5 Extreme Mode explicitly manages via dedicated safe workflows (Explorer exit, AMD DVRSafeExit)
    private static readonly HashSet<string> DedicatedWorkflowReclaimNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "radeonsoftware", "amdrsserv", "amdrssrcext", "amdow"
    };

    internal static bool IsPs5Reclaimable(string processName, int pid = 0)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        if (SystemFloorVramNames.Contains(processName)) return false;
        if (DedicatedWorkflowReclaimNames.Contains(processName)) return true;
        if (VramNeverTouchNames.Contains(processName)) return false;

        if (processName.Equals("msedgewebview2", StringComparison.OrdinalIgnoreCase) && pid > 4)
        {
            return !InspectWebView2ParentChain(pid, 0, null).shouldSkip;
        }

        // Any non-protected user/background GPU application (known browsers, AI, media, StageDeck, Wallpaper,
        // or third-party animated game launchers like SilverPalaceLauncherCN / HoYoPlay) is minimized + GPU-demoted
        // or frozen/closed in PS5 Extreme Mode, never part of Windows System floor!
        return true;
    }

    internal static bool IsUniversalGpuChildResetCandidate(int pid, string processName, int gamePid, string? gameDir, out string cooldownBaseKey)
    {
        cooldownBaseKey = processName;
        if (string.IsNullOrWhiteSpace(processName) || VramNeverTouchNames.Contains(processName))
            return false;

        if (processName.Equals("msedgewebview2", StringComparison.OrdinalIgnoreCase))
        {
            var wv = InspectWebView2ParentChain(pid, gamePid, gameDir);
            if (wv.shouldSkip) return false;
            cooldownBaseKey = $"msedgewebview2:{wv.hostKey}";
            return true;
        }

        // Also verify immediate parent is not a red-line protected process
        int ppid = Win32Native.GetParentProcessId(pid);
        if (ppid > 4)
        {
            if (gamePid > 0 && ppid == gamePid) return false;
            try
            {
                using var parent = Process.GetProcessById(ppid);
                if (VramNeverTouchNames.Contains(parent.ProcessName)) return false;
            }
            catch { }
        }

        return true;
    }

    internal static bool ShouldPurgeWindowsSystemApp(string processName, int uncloakedVisibleWindows, bool includeShellIslands)
    {
        if (string.IsNullOrWhiteSpace(processName) || VramNeverTouchNames.Contains(processName))
            return false;
        if (AlwaysPurgeableWin11Hosts.Contains(processName))
            return true;
        if (includeShellIslands && ExplorerShellIslandHosts.Contains(processName))
            return true;
        if (ZeroWindowPurgeableWin11Apps.Contains(processName))
            return uncloakedVisibleWindows == 0;
        return false;
    }

    internal static bool IsClaudeDesktopGui(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return false;
        if (exePath.Contains(@"\claude-code\", StringComparison.OrdinalIgnoreCase) ||
            exePath.Contains(@"\.local\bin\", StringComparison.OrdinalIgnoreCase) ||
            exePath.Contains(@"\node_modules\", StringComparison.OrdinalIgnoreCase) ||
            exePath.Contains(@"\npm\", StringComparison.OrdinalIgnoreCase))
            return false;
        return exePath.Contains(@"\WindowsApps\Claude", StringComparison.OrdinalIgnoreCase) ||
               exePath.Contains(@"\AnthropicClaude\", StringComparison.OrdinalIgnoreCase);
    }

    internal static (bool shouldSkip, string hostKey) InspectWebView2ParentChain(int pid, int gamePid, string? gameDir)
    {
        int cur = pid;
        var visited = new HashSet<int> { pid };
        string? hostName = null;

        for (int depth = 0; depth < 6; depth++)
        {
            int ppid = Win32Native.GetParentProcessId(cur);
            if (ppid <= 4 || !visited.Add(ppid)) break;

            if (gamePid > 0 && ppid == gamePid)
                return (true, "game");

            string? pName = null;
            try
            {
                using var proc = Process.GetProcessById(ppid);
                pName = proc.ProcessName;
            }
            catch { break; }

            if (string.IsNullOrEmpty(pName)) break;

            string? pImg = Win32Native.GetProcessImagePath(ppid);
            if (!string.IsNullOrEmpty(gameDir) && !string.IsNullOrEmpty(pImg) &&
                pImg.StartsWith(gameDir, StringComparison.OrdinalIgnoreCase))
                return (true, "gamedir");

            if (pName.Equals("msedgewebview2", StringComparison.OrdinalIgnoreCase))
            {
                cur = ppid;
                continue;
            }

            if (VramNeverTouchNames.Contains(pName))
                return (true, pName);

            hostName = pName;
            break;
        }

        return (false, string.IsNullOrEmpty(hostName) ? $"pid_{pid}" : hostName);
    }
}
