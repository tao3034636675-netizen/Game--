using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Win32;

namespace FullThrottleGameMode.Core;

public sealed class SystemTuningAndStartupEngine
{
    private const string TaskName = "Game--_AutoStart";
    private const string LegacyTaskName = "FullThrottleGameMode_AutoStart";

    public static bool IsRunningAsAdministrator()
    {
        using var id = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(id);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    public List<SystemAuditItem> RunSystemAudit()
    {
        var list = new List<SystemAuditItem>();

        // 1. GlobalTimerResolutionRequests (Win11 24H2/25H2 0.5ms critical key)
        int globalTimer = ReadDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\kernel", "GlobalTimerResolutionRequests", 0);
        list.Add(new SystemAuditItem
        {
            Key = "GlobalTimer",
            Title = "Win11 全局 0.5ms 高精度计时器",
            CurrentValue = globalTimer == 1 ? "已启用 (1)" : "未启用 (0)",
            TargetValue = "已启用 (1 · 重启生效)",
            IsOptimal = globalTimer == 1,
            RequiresReboot = true,
            RequiresAdmin = true,
            Description = "开启 GlobalTimerResolutionRequests=1 后，0.5ms 高精度时钟请求才能在 Win11 全局生效，显著收敛帧时间抖动。"
        });

        // 2. MMCSS Games Priority
        int gpuPrio = ReadDword(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "GPU Priority", 2);
        int cpuPrio = ReadDword(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "Priority", 2);
        string schedCat = ReadString(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "Scheduling Category", "Medium");
        int netThrottle = ReadDword(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex", 10);
        bool mmcssOk = gpuPrio == 8 && cpuPrio >= 6 && schedCat.Equals("High", StringComparison.OrdinalIgnoreCase) && netThrottle == unchecked((int)0xFFFFFFFF);
        list.Add(new SystemAuditItem
        {
            Key = "MMCSS",
            Title = "MMCSS 多媒体游戏调度器优先级",
            CurrentValue = $"GPU={gpuPrio}, CPU={cpuPrio}, {schedCat}",
            TargetValue = "GPU=8, CPU=6, High",
            IsOptimal = mmcssOk,
            RequiresReboot = false,
            RequiresAdmin = true,
            Description = "赋予游戏 3D 渲染线程最高 GPU/CPU 调度权重，并解除系统多媒体网络节流。"
        });

        // 3. HAGS
        int hags = ReadDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 1);
        list.Add(new SystemAuditItem
        {
            Key = "HAGS",
            Title = "硬件加速 GPU 计划 (HAGS)",
            CurrentValue = hags == 2 ? "已开启 (2)" : $"未开启 ({hags})",
            TargetValue = "已开启 (2 · 重启生效)",
            IsOptimal = hags == 2,
            RequiresReboot = true,
            RequiresAdmin = true,
            Description = "将显卡帧调度交给独立 GPU 硬件处理器，减少 CPU 提交延迟并支持现代帧生成与光追流水线。"
        });

        // 4. Windows Game Mode
        int gameMode = ReadDword(Registry.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1);
        list.Add(new SystemAuditItem
        {
            Key = "GameMode",
            Title = "Windows 11 系统游戏模式",
            CurrentValue = gameMode == 1 ? "已开启" : "未开启",
            TargetValue = "已开启 (1)",
            IsOptimal = gameMode == 1,
            RequiresReboot = false,
            RequiresAdmin = false,
            Description = "协同 Intel Thread Director 将前台游戏线程优先路由至高性能 P 核，抑制后台 Windows 更新干扰。"
        });

        // 5. Windowed Game Optimizations
        string globalDx = ReadString(Registry.CurrentUser, @"Software\Microsoft\DirectX\UserGpuPreferences", "DirectXUserGlobalSettings", "");
        bool flipModel = globalDx.Contains("SwapEffectUpgradeEnable=1", StringComparison.OrdinalIgnoreCase);
        list.Add(new SystemAuditItem
        {
            Key = "WindowedOpt",
            Title = "窗口化与无边框游戏低延迟优化",
            CurrentValue = flipModel ? "已开启 (Flip Model)" : "未开启",
            TargetValue = "SwapEffectUpgradeEnable=1",
            IsOptimal = flipModel,
            RequiresReboot = false,
            RequiresAdmin = false,
            Description = "强制无边框全屏游戏走 DXGI Flip Model 直通呈现，降低画面延迟并增强 VRR / FreeSync 兼容性。"
        });

        // 6. Game DVR Background Recording
        int dvr = ReadDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0);
        int gcfgDvr = ReadDword(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled", 0);
        bool dvrOff = dvr == 0 && gcfgDvr == 0;
        list.Add(new SystemAuditItem
        {
            Key = "GameDVR",
            Title = "关闭 Xbox 后台录屏 (Game DVR)",
            CurrentValue = dvrOff ? "已关闭" : "开启中 (占编码器与显存)",
            TargetValue = "已关闭 (0)",
            IsOptimal = dvrOff,
            RequiresReboot = false,
            RequiresAdmin = false,
            Description = "关闭系统隐藏的后台视频录制缓冲，避免占用显卡编码器与额外显存带宽。"
        });

        // 7. VBS / Memory Integrity (Read-only diagnostic; user decides in BIOS/Windows Security)
        int vbs = ReadDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\DeviceGuard", "EnableVirtualizationBasedSecurity", 1);
        list.Add(new SystemAuditItem
        {
            Key = "VBS",
            Title = "VBS 虚拟化安全性状态检测",
            CurrentValue = vbs == 0 ? "已关闭 (零虚拟化损耗)" : "开启中 (约 5%~10% CPU 损耗)",
            TargetValue = "按需关闭 (仅检测不强改)",
            IsOptimal = vbs == 0,
            RequiresReboot = true,
            RequiresAdmin = true,
            Description = "检测 Windows 内存完整性/虚拟化隔离层状态（为保障系统安全策略，本工具仅做只读体检，不强行篡改）。"
        });

        return list;
    }

    public (int appliedCount, bool needAdminForMore, bool needReboot, List<string> logs) ApplyOneClickSystemTuning()
    {
        var logs = new List<string>();
        int applied = 0;
        bool isAdmin = IsRunningAsAdministrator();
        bool needReboot = false;

        // --- HKCU (Only write & count when not already optimal!) ---
        try
        {
            int curGm = ReadDword(Registry.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled", 0);
            int curAllow = ReadDword(Registry.CurrentUser, @"Software\Microsoft\GameBar", "AllowAutoGameMode", 0);
            if (curGm != 1 || curAllow != 1)
            {
                using var gb = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\GameBar");
                gb?.SetValue("AutoGameModeEnabled", 1, RegistryValueKind.DWord);
                gb?.SetValue("AllowAutoGameMode", 1, RegistryValueKind.DWord);
                applied++;
                logs.Add("[已优化] 已启用 Windows 游戏模式 (AutoGameModeEnabled=1)");
            }
        }
        catch (Exception ex) { logs.Add($"[跳过] 游戏模式写入失败: {ex.Message}"); }

        try
        {
            int curAppCap = ReadDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", -1);
            int curGcfg = ReadDword(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled", -1);
            if (curAppCap != 0 || curGcfg != 0)
            {
                using var dvr = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\GameDVR");
                dvr?.SetValue("AppCaptureEnabled", 0, RegistryValueKind.DWord);
                using var gcfg = Registry.CurrentUser.CreateSubKey(@"System\GameConfigStore");
                gcfg?.SetValue("GameDVR_Enabled", 0, RegistryValueKind.DWord);
                applied++;
                logs.Add("[已优化] 已关闭 Xbox Game DVR 后台录屏");
            }
        }
        catch (Exception ex) { logs.Add($"[跳过] Game DVR 写入失败: {ex.Message}"); }

        try
        {
            using var dx = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences");
            string cur = dx?.GetValue("DirectXUserGlobalSettings") as string ?? "";
            if (!cur.Contains("SwapEffectUpgradeEnable=1", StringComparison.OrdinalIgnoreCase))
            {
                string updated = cur.Contains("SwapEffectUpgradeEnable=0", StringComparison.OrdinalIgnoreCase)
                    ? cur.Replace("SwapEffectUpgradeEnable=0", "SwapEffectUpgradeEnable=1", StringComparison.OrdinalIgnoreCase)
                    : (string.IsNullOrEmpty(cur) ? "SwapEffectUpgradeEnable=1;" : cur.TrimEnd(';') + ";SwapEffectUpgradeEnable=1;");
                dx?.SetValue("DirectXUserGlobalSettings", updated, RegistryValueKind.String);
                applied++;
                logs.Add("[已优化] 已开启窗口化游戏低延迟 Flip Model 优化");
            }
        }
        catch (Exception ex) { logs.Add($"[跳过] 窗口化游戏优化写入失败: {ex.Message}"); }

        // Check whether any HKLM items still need tuning
        int globalTimer = ReadDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\kernel", "GlobalTimerResolutionRequests", 0);
        int gpuPrio = ReadDword(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "GPU Priority", 2);
        int cpuPrio = ReadDword(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "Priority", 2);
        string schedCat = ReadString(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "Scheduling Category", "Medium");
        int netThrottle = ReadDword(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex", 10);
        int hags = ReadDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 1);

        bool needHklmWork = globalTimer != 1 || gpuPrio != 8 || cpuPrio < 6 ||
                            !schedCat.Equals("High", StringComparison.OrdinalIgnoreCase) ||
                            netThrottle != unchecked((int)0xFFFFFFFF) || hags != 2;

        if (!isAdmin)
        {
            if (needHklmWork)
                logs.Add("[提示] 内核级优化项（0.5ms 全局时钟、MMCSS 调度器、HAGS）需管理员权限，点顶部「以管理员重启」后再执行即可全部达标。");
            return (applied, needHklmWork, needReboot, logs);
        }

        // --- HKLM (Requires Administrator) ---
        try
        {
            if (globalTimer != 1)
            {
                using var k = Registry.LocalMachine.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\kernel");
                k?.SetValue("GlobalTimerResolutionRequests", 1, RegistryValueKind.DWord);
                applied++;
                needReboot = true;
                logs.Add("[已优化] 已开启 Win11 全局 0.5ms 计时器支持 (GlobalTimerResolutionRequests=1，重启生效)");
            }
        }
        catch (Exception ex) { logs.Add($"[异常] GlobalTimerResolutionRequests 失败: {ex.Message}"); }

        try
        {
            if (gpuPrio != 8 || cpuPrio < 6 || !schedCat.Equals("High", StringComparison.OrdinalIgnoreCase) || netThrottle != unchecked((int)0xFFFFFFFF))
            {
                using var sp = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile");
                sp?.SetValue("NetworkThrottlingIndex", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord);
                sp?.SetValue("SystemResponsiveness", 10, RegistryValueKind.DWord);

                using var games = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games");
                games?.SetValue("GPU Priority", 8, RegistryValueKind.DWord);
                games?.SetValue("Priority", 6, RegistryValueKind.DWord);
                games?.SetValue("Scheduling Category", "High", RegistryValueKind.String);
                games?.SetValue("SFIO Priority", "High", RegistryValueKind.String);
                games?.SetValue("Clock Rate", 10000, RegistryValueKind.DWord);
                applied++;
                logs.Add("[已优化] 已优化 MMCSS 游戏调度器 (GPU=8, CPU=6, High, 解除网络节流)");
            }
        }
        catch (Exception ex) { logs.Add($"[异常] MMCSS 失败: {ex.Message}"); }

        try
        {
            if (hags != 2)
            {
                using var gd = Registry.LocalMachine.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers");
                gd?.SetValue("HwSchMode", 2, RegistryValueKind.DWord);
                applied++;
                needReboot = true;
                logs.Add("[已优化] 已启用硬件加速 GPU 计划 (HwSchMode=2，重启生效)");
            }
        }
        catch (Exception ex) { logs.Add($"[异常] HAGS 失败: {ex.Message}"); }

        if (applied == 0)
            logs.Add("[底层体检] 所有可自动写入的 Win11 游戏底层优化项均已处于最佳状态，无需重复修改。");

        return (applied, false, needReboot, logs);
    }

    public (bool enabled, bool isHighestPrivilege, bool isDisabledTask, string statusText) GetAutoStartStatus()
    {
        string currentExe = Environment.ProcessPath ?? string.Empty;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{TaskName}\" /XML",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            string xml = p?.StandardOutput.ReadToEnd() ?? string.Empty;
            p?.WaitForExit(3000);
            if (p != null && p.ExitCode == 0 && !string.IsNullOrWhiteSpace(xml))
            {
                bool disabled = xml.Contains("<Enabled>false</Enabled>", StringComparison.OrdinalIgnoreCase);
                bool highest = xml.Contains("<RunLevel>HighestAvailable</RunLevel>", StringComparison.OrdinalIgnoreCase);
                if (disabled)
                    return (false, highest, true, "计划任务已被禁用（可一键修复启用）");

                if (!string.IsNullOrEmpty(currentExe) &&
                    !currentExe.Contains(@"\publish_", StringComparison.OrdinalIgnoreCase) &&
                    !xml.Contains(currentExe, StringComparison.OrdinalIgnoreCase))
                {
                    return (false, highest, true, "自启路径需更新至当前版本（点此一键同步）");
                }

                return (true, highest, false, highest ? "免 UAC 满权限自启已生效" : "计划任务开机自启已生效");
            }
        }
        catch { }

        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (run?.GetValue("Game--") != null || run?.GetValue("FullThrottleGameMode") != null)
                return (true, false, false, "普通权限注册表自启已生效");
        }
        catch { }

        return (false, false, false, "未开启开机自启");
    }

    public bool IsAutoStartEnabled() => GetAutoStartStatus().enabled;

    public (bool ok, string message) SetAutoStart(bool enable)
    {
        string exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
        if (string.IsNullOrEmpty(exePath)) return (false, "无法获取程序路径");

        bool isAdmin = IsRunningAsAdministrator();
        if (enable)
        {
            if (isAdmin)
            {
                string workDir = Path.GetDirectoryName(exePath) ?? "";
                string userId = WindowsIdentity.GetCurrent().Name;
                string escUser = System.Security.SecurityElement.Escape(userId) ?? userId;
                string escExe = System.Security.SecurityElement.Escape(exePath) ?? exePath;
                string escDir = System.Security.SecurityElement.Escape(workDir) ?? workDir;
                string xml =
                    "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                    "<Task version=\"1.3\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                    "  <RegistrationInfo>\r\n" +
                    "    <Description>Game-- 游戏减减 v3.0 — 开机静默以最高权限自启（免 UAC，自动清理后台显存与提升游戏显存优先级）</Description>\r\n" +
                    "  </RegistrationInfo>\r\n" +
                    "  <Triggers>\r\n" +
                    "    <LogonTrigger>\r\n" +
                    "      <Enabled>true</Enabled>\r\n" +
                    "      <Delay>PT5S</Delay>\r\n" +
                    $"      <UserId>{escUser}</UserId>\r\n" +
                    "    </LogonTrigger>\r\n" +
                    "  </Triggers>\r\n" +
                    "  <Principals>\r\n" +
                    "    <Principal id=\"Author\">\r\n" +
                    $"      <UserId>{escUser}</UserId>\r\n" +
                    "      <LogonType>InteractiveToken</LogonType>\r\n" +
                    "      <RunLevel>HighestAvailable</RunLevel>\r\n" +
                    "    </Principal>\r\n" +
                    "  </Principals>\r\n" +
                    "  <Settings>\r\n" +
                    "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
                    "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
                    "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
                    "    <AllowHardTerminate>false</AllowHardTerminate>\r\n" +
                    "    <StartWhenAvailable>true</StartWhenAvailable>\r\n" +
                    "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
                    "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
                    "    <Enabled>true</Enabled>\r\n" +
                    "    <Hidden>false</Hidden>\r\n" +
                    "    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
                    "    <WakeToRun>false</WakeToRun>\r\n" +
                    "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
                    "    <Priority>5</Priority>\r\n" +
                    "    <UseUnifiedSchedulingEngine>true</UseUnifiedSchedulingEngine>\r\n" +
                    "  </Settings>\r\n" +
                    "  <Actions Context=\"Author\">\r\n" +
                    "    <Exec>\r\n" +
                    $"      <Command>{escExe}</Command>\r\n" +
                    "      <Arguments>--minimized</Arguments>\r\n" +
                    $"      <WorkingDirectory>{escDir}</WorkingDirectory>\r\n" +
                    "    </Exec>\r\n" +
                    "  </Actions>\r\n" +
                    "</Task>\r\n";

                string tmpXml = Path.Combine(Path.GetTempPath(), $"ft_autostart_{Environment.ProcessId}.xml");
                try
                {
                    File.WriteAllText(tmpXml, xml, System.Text.Encoding.Unicode);
                    var psi = new ProcessStartInfo
                    {
                        FileName = "schtasks.exe",
                        Arguments = $"/Create /F /TN \"{TaskName}\" /XML \"{tmpXml}\"",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    using var p = Process.Start(psi);
                    p?.WaitForExit(5000);
                    if (p != null && p.ExitCode == 0)
                    {
                        try { Process.Start(new ProcessStartInfo { FileName = "schtasks.exe", Arguments = $"/Delete /F /TN \"{LegacyTaskName}\"", UseShellExecute = false, CreateNoWindow = true })?.WaitForExit(3000); } catch { }
                        try { using var r = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true); r?.DeleteValue("FullThrottleGameMode", false); r?.DeleteValue("Game--", false); } catch { }
                        return (true, "已注册加固版「最高权限免 UAC 开机自启计划任务」（开机延迟 5 秒静默进托盘，永不因 72 小时超时退出）");
                    }
                }
                finally
                {
                    try { if (File.Exists(tmpXml)) File.Delete(tmpXml); } catch { }
                }
            }

            using var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            run?.DeleteValue("FullThrottleGameMode", false);
            run?.SetValue("Game--", $"\"{exePath}\" --minimized", RegistryValueKind.String);
            return (true, "已设置普通权限开机自启（以管理员运行后可一键升级为免 UAC 满权限自启）");
        }
        else
        {
            foreach (string tn in new[] { TaskName, LegacyTaskName })
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = "schtasks.exe",
                        Arguments = $"/Delete /F /TN \"{tn}\"",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using var p = Process.Start(psi);
                    p?.WaitForExit(4000);
                }
                catch { }
            }

            try
            {
                using var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
                run?.DeleteValue("FullThrottleGameMode", false);
                run?.DeleteValue("Game--", false);
            }
            catch { }
            return (true, "已关闭开机自启");
        }
    }

    public static bool RelaunchAsAdministrator()
    {
        try
        {
            string? exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrEmpty(exe)) return false;
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = true,
                Verb = "runas"
            });
            return true;
        }
        catch { return false; }
    }

    private static int ReadDword(RegistryKey root, string subKey, string name, int fallback)
    {
        try
        {
            using var k = root.OpenSubKey(subKey);
            object? v = k?.GetValue(name);
            return v != null ? Convert.ToInt32(v) : fallback;
        }
        catch { return fallback; }
    }

    private static string ReadString(RegistryKey root, string subKey, string name, string fallback)
    {
        try
        {
            using var k = root.OpenSubKey(subKey);
            return k?.GetValue(name) as string ?? fallback;
        }
        catch { return fallback; }
    }
}
