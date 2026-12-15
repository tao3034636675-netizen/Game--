using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace FullThrottleGameMode.Native;

internal static class Win32Native
{
    // --- Process Access Rights ---
    public const uint PROCESS_SET_QUOTA = 0x0100;
    public const uint PROCESS_SET_INFORMATION = 0x0200;
    public const uint PROCESS_QUERY_INFORMATION = 0x0400;
    public const uint PROCESS_SUSPEND_RESUME = 0x0800;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const uint PROCESS_TERMINATE = 0x0001;

    // --- Priority Classes ---
    public const uint IDLE_PRIORITY_CLASS = 0x00000040;
    public const uint BELOW_NORMAL_PRIORITY_CLASS = 0x00004000;
    public const uint NORMAL_PRIORITY_CLASS = 0x00000020;
    public const uint ABOVE_NORMAL_PRIORITY_CLASS = 0x00008000;
    public const uint HIGH_PRIORITY_CLASS = 0x00000080;

    // --- ProcessPowerThrottling (EcoQoS) & MemoryPriority ---
    public const int ProcessMemoryPriority = 0;
    public const int ProcessPowerThrottling = 4;
    public const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
    public const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

    public const uint MEMORY_PRIORITY_VERY_LOW = 1;
    public const uint MEMORY_PRIORITY_LOW = 2;
    public const uint MEMORY_PRIORITY_MEDIUM = 3;
    public const uint MEMORY_PRIORITY_BELOW_NORMAL = 4;
    public const uint MEMORY_PRIORITY_NORMAL = 5;

    // --- WDDM D3DKMT GPU Scheduling Priority Class ---
    public enum D3DKMT_SCHEDULINGPRIORITYCLASS : uint
    {
        IDLE = 0,
        BELOW_NORMAL = 1,
        NORMAL = 2,
        ABOVE_NORMAL = 3,
        HIGH = 4,
        REALTIME = 5
    }

    // --- Window Messages & ShowWindow Commands ---
    public const uint WM_NULL = 0x0000;
    public const uint WM_CLOSE = 0x0010;
    public const uint WM_SETTINGCHANGE = 0x001A;
    public const uint WM_SHELL_EXIT = 0x05B4; // Official taskbar shell graceful exit (WM_USER + 436, avoids AutoRestartShell)
    public static readonly IntPtr HWND_BROADCAST = new(0xFFFF);
    public const uint SMTO_BLOCK = 0x0001;
    public const uint SMTO_ABORTIFHUNG = 0x0002;
    public const uint SPI_GETANIMATION = 0x0048;
    public const uint SPI_SETANIMATION = 0x0049;
    public const uint SPIF_SENDCHANGE = 0x0002;
    public const uint WM_STAGEDECK_VRAM_SLEEP = 0x8064; // WM_APP + 100
    public const uint WM_STAGEDECK_VRAM_WAKE = 0x8065;  // WM_APP + 101
    public const uint WM_STAGEDECK_VRAM_QUERY = 0x8066; // WM_APP + 102
    public const int SW_SHOWNORMAL = 1;
    public const int SW_SHOWMAXIMIZED = 3;
    public const int SW_SHOWNOACTIVATE = 4;
    public const int SW_SHOWMINNOACTIVE = 7;
    public const int SW_RESTORE = 9;

    // --- NT ProcessInformationClass ---
    public const int ProcessBasicInformation = 0;
    public const int ProcessCommandLineInformation = 60;

    // --- NT SystemInformation / MemoryList ---
    public const int SystemMemoryListInformation = 80; // 0x50
    public const int MemoryEmptyWorkingSets = 2;
    public const int MemoryFlushModifiedList = 3;
    public const int MemoryPurgeStandbyList = 4;
    public const int MemoryPurgeLowPriorityStandbyList = 5;

    // --- Token Privileges & De-Elevation ---
    public const uint EVENT_MODIFY_STATE = 0x0002;
    public const uint SYNCHRONIZE = 0x00100000;
    public const int GWL_STYLE = -16;
    public const int GWL_EXSTYLE = -20;
    public const long WS_CAPTION = 0x00C00000L;
    public const long WS_THICKFRAME = 0x00040000L;
    public const long WS_MINIMIZEBOX = 0x00020000L;
    public const long WS_EX_TRANSPARENT = 0x00000020L;
    public const long WS_EX_TOOLWINDOW = 0x00000080L;
    public const long WS_EX_NOACTIVATE = 0x08000000L;
    public const uint GW_OWNER = 4;

    // --- DWM Window Attributes (Windows 11 Fluent Chrome & Cloaking) ---
    public const int DWMWA_CLOAKED = 14;
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const int DWMWA_BORDER_COLOR = 34;
    public const int DWMWA_CAPTION_COLOR = 35;
    public const int DWMWA_TEXT_COLOR = 36;
    public const int DWMWCP_ROUND = 2;

    public const uint TOKEN_DUPLICATE = 0x0002;
    public const uint TOKEN_QUERY = 0x0008;
    public const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    public const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
    public const uint TOKEN_ADJUST_DEFAULT = 0x0080;
    public const uint TOKEN_ADJUST_SESSIONID = 0x0100;
    public const int TokenLinkedToken = 19;
    public const int TokenElevation = 20;
    public const uint SE_PRIVILEGE_ENABLED = 0x00000002;
    public const uint LOGON_WITH_PROFILE = 0x00000001;
    public const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    public const uint CREATE_NO_WINDOW = 0x08000000;
    public const string SE_PROFILE_SINGLE_PROCESS_NAME = "SeProfileSingleProcessPrivilege";
    public const string SE_INCREASE_QUOTA_NAME = "SeIncreaseQuotaPrivilege";
    public const string SE_INC_BASE_PRIORITY_NAME = "SeIncreaseBasePriorityPrivilege";
    public const string SE_DEBUG_NAME = "SeDebugPrivilege";

    // --- Monitor ---
    public const uint MONITOR_DEFAULTTONEAREST = 2;

    // --- Power Scheme GUIDs ---
    public static readonly Guid GUID_HIGH_PERFORMANCE = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    public static readonly Guid GUID_SUB_PROCESSOR = new("54533251-82be-4824-96c1-47b60b740d00");
    public static readonly Guid GUID_PROCTHROTTLEMIN = new("893dee8e-2bef-41e0-89c6-b55d0929964c");
    public static readonly Guid GUID_PROCTHROTTLEMIN1 = new("893dee8e-2bef-41e0-89c6-b55d0929964d");
    public static readonly Guid GUID_PROCTHROTTLEMAX = new("bc5038f7-23e0-4960-96da-33abaf5935ec");
    public static readonly Guid GUID_PROCTHROTTLEMAX1 = new("bc5038f7-23e0-4960-96da-33abaf5935ed");
    public static readonly Guid GUID_CPMINCORES = new("0cc5b647-c1df-4637-891a-dec35c318583");
    public static readonly Guid GUID_CPMINCORES1 = new("0cc5b647-c1df-4637-891a-dec35c318584");
    public static readonly Guid GUID_PERFBOOSTMODE = new("be337238-0d82-4146-a960-4f3749d470c7");
    public static readonly Guid GUID_PERFEPP = new("36687f9e-e3a5-4dbf-b1dc-15eb381c50ef");
    public static readonly Guid GUID_PERFEPP1 = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6864");
    public static readonly Guid GUID_SCHEDPOLICY = new("93b8b6dc-0698-4d1c-9ee4-0644e900c85d");
    public static readonly Guid GUID_SHORTSCHEDPOLICY = new("bae08b81-2d5e-4688-ad6a-13243356654b");
    public static readonly Guid GUID_SUB_PCIEXPRESS = new("501a4d13-42af-4429-9fd1-a8218c268e20");
    public static readonly Guid GUID_PCIEXPRESS_ASPM = new("ee12f906-d277-404b-b6da-e5fa1a576df5");
    public static readonly Guid GUID_SUB_USB = new("2a737441-1930-4402-8d77-b2bebba308a3");
    public static readonly Guid GUID_USB_SELECTIVE_SUSPEND = new("48e6b7a6-50f5-4782-a5d4-53bb8f07e226");

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORY_PRIORITY_INFORMATION
    {
        public uint MemoryPriority;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr ExitStatus;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SYSTEM_MEMORY_LIST_INFORMATION
    {
        public UIntPtr ZeroPageCount;
        public UIntPtr FreePageCount;
        public UIntPtr ModifiedPageCount;
        public UIntPtr ModifiedNoWritePageCount;
        public UIntPtr BadPageCount;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public UIntPtr[] PageCountByPriority;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public UIntPtr[] RepurposedPagesByPriority;
        public UIntPtr ModifiedPageCountPageFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct LUID_AND_ATTRIBUTES
    {
        public LUID Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID_AND_ATTRIBUTES Privileges;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WINDOWPLACEMENT
    {
        public int length;
        public int flags;
        public int showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    // --- ntdll.dll ---
    [DllImport("ntdll.dll")]
    public static extern int NtQueryTimerResolution(out uint minimumResolution, out uint maximumResolution, out uint currentResolution);

    [DllImport("ntdll.dll")]
    public static extern int NtSetTimerResolution(uint desiredResolution, bool setResolution, out uint currentResolution);

    [DllImport("ntdll.dll")]
    public static extern int NtQuerySystemInformation(int systemInformationClass, IntPtr systemInformation, int systemInformationLength, out int returnLength);

    [DllImport("ntdll.dll")]
    public static extern int NtSetSystemInformation(int systemInformationClass, IntPtr systemInformation, int systemInformationLength);

    [DllImport("ntdll.dll")]
    public static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass, IntPtr processInformation, int processInformationLength, out int returnLength);

    [DllImport("ntdll.dll")]
    public static extern int NtSuspendProcess(IntPtr processHandle);

    [DllImport("ntdll.dll")]
    public static extern int NtResumeProcess(IntPtr processHandle);

    // --- gdi32.dll (WDDM Kernel GPU Scheduling Priority) ---
    [DllImport("gdi32.dll")]
    public static extern int D3DKMTSetProcessSchedulingPriorityClass(IntPtr hProcess, D3DKMT_SCHEDULINGPRIORITYCLASS priority);

    [DllImport("gdi32.dll")]
    public static extern int D3DKMTGetProcessSchedulingPriorityClass(IntPtr hProcess, out D3DKMT_SCHEDULINGPRIORITYCLASS priority);

    // --- psapi.dll ---
    [DllImport("psapi.dll", SetLastError = true)]
    public static extern bool EmptyWorkingSet(IntPtr hProcess);

    // --- kernel32.dll ---
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetSystemCpuSetInformation(IntPtr information, uint bufferLength, out uint returnedLength, IntPtr process, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint GetPriorityClass(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetProcessAffinityMask(IntPtr hProcess, UIntPtr dwProcessAffinityMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetProcessAffinityMask(IntPtr hProcess, out UIntPtr lpProcessAffinityMask, out UIntPtr lpSystemAffinityMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetProcessInformation(IntPtr hProcess, int processInformationClass, ref PROCESS_POWER_THROTTLING_STATE processInformation, uint processInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetProcessInformation(IntPtr hProcess, int processInformationClass, ref MEMORY_PRIORITY_INFORMATION processInformation, uint processInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetProcessInformation(IntPtr hProcess, int processInformationClass, out MEMORY_PRIORITY_INFORMATION processInformation, uint processInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessTimes(IntPtr hProcess, out long lpCreationTime, out long lpExitTime, out long lpKernelTime, out long lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessInformation(IntPtr hProcess, int processInformationClass, ref PROCESS_POWER_THROTTLING_STATE processInformation, uint processInformationSize);

    public static long GetProcessStartTicksUtc(IntPtr hProcess) =>
        GetProcessTimes(hProcess, out long creation, out _, out _, out _) && creation > 0
            ? DateTime.FromFileTimeUtc(creation).Ticks
            : 0;

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr LocalFree(IntPtr hMem);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    // --- advapi32.dll ---
    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, out int tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, out IntPtr tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool DuplicateTokenEx(
        IntPtr hExistingToken, uint dwDesiredAccess, IntPtr lpTokenAttributes,
        int impersonationLevel, int tokenType, out IntPtr phNewToken);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool CreateProcessWithTokenW(
        IntPtr hToken, uint dwLogonFlags, string? lpApplicationName, string lpCommandLine,
        uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("userenv.dll", SetLastError = true)]
    public static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, bool bInherit);

    [DllImport("userenv.dll", SetLastError = true)]
    public static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool LookupPrivilegeValue(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges, ref TOKEN_PRIVILEGES newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

    // --- Windows Service Control Manager (Zero-NuGet Native SCM) ---
    public const uint SC_MANAGER_CONNECT = 0x0001;
    public const uint SERVICE_QUERY_STATUS = 0x0004;
    public const uint SERVICE_START = 0x0010;
    public const uint SERVICE_STOP = 0x0020;
    public const uint SERVICE_CONTROL_STOP = 0x00000001;
    public const uint SERVICE_STOPPED = 0x00000001;
    public const uint SERVICE_START_PENDING = 0x00000002;
    public const uint SERVICE_STOP_PENDING = 0x00000003;
    public const uint SERVICE_RUNNING = 0x00000004;
    public const int ERROR_SERVICE_ALREADY_RUNNING = 1056;

    [StructLayout(LayoutKind.Sequential)]
    public struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr OpenService(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool QueryServiceStatus(IntPtr hService, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool ControlService(IntPtr hService, uint dwControl, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool StartService(IntPtr hService, int dwNumServiceArgs, string[]? lpServiceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool CloseServiceHandle(IntPtr hSCObject);

    // --- powrprof.dll ---
    [DllImport("powrprof.dll")]
    public static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    public static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("powrprof.dll")]
    public static extern uint PowerDuplicateScheme(IntPtr rootPowerKey, ref Guid sourceSchemeGuid, out IntPtr destinationSchemeGuid);

    [DllImport("powrprof.dll")]
    public static extern uint PowerWriteACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupOfPowerSettingsGuid, ref Guid powerSettingGuid, uint acValueIndex);

    [DllImport("powrprof.dll", CharSet = CharSet.Unicode)]
    public static extern uint PowerWriteFriendlyName(IntPtr rootPowerKey, ref Guid schemeGuid, IntPtr subGroupOfPowerSettingsGuid, IntPtr powerSettingGuid, byte[] buffer, uint bufferSize);

    [DllImport("powrprof.dll", CharSet = CharSet.Unicode)]
    public static extern uint PowerReadFriendlyName(IntPtr rootPowerKey, ref Guid schemeGuid, IntPtr subGroupOfPowerSettingsGuid, IntPtr powerSettingGuid, IntPtr buffer, ref uint bufferSize);

    // --- user32.dll ---
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll")]
    public static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    public static bool IsWindowResponsive(IntPtr hWnd, uint timeoutMs = 1000)
    {
        if (hWnd == IntPtr.Zero || !IsWindow(hWnd)) return false;
        return SendMessageTimeout(hWnd, WM_NULL, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG | SMTO_BLOCK, timeoutMs, out _) != IntPtr.Zero;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [StructLayout(LayoutKind.Sequential)]
    public struct ANIMATIONINFO
    {
        public uint cbSize;
        public int iMinAnimate;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SystemParametersInfo(uint uiAction, uint uiParam, ref ANIMATIONINFO pvParam, uint fWinIni);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool SendNotifyMessage(IntPtr hWnd, uint msg, IntPtr wParam, string? lParam);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    public static extern int DwmFlush();

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    public static bool IsWindowCloaked(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return true;
        try
        {
            return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0;
        }
        catch { return false; }
    }

    public static int CountUncloakedVisibleWindows(int targetPid)
    {
        if (targetPid <= 4) return 0;
        int count = 0;
        try
        {
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd)) return true;
                GetWindowThreadProcessId(hwnd, out int pid);
                if (pid != targetPid) return true;
                if (IsWindowCloaked(hwnd)) return true;
                long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
                if ((ex & WS_EX_TOOLWINDOW) != 0) return true;
                if (GetWindowRect(hwnd, out var rc) && (rc.Width < 32 || rc.Height < 24)) return true;
                count++;
                return true;
            }, IntPtr.Zero);
        }
        catch { }
        return count;
    }

    public static void BroadcastImmersiveThemeChange()
    {
        try
        {
            SendNotifyMessage(HWND_BROADCAST, WM_SETTINGCHANGE, IntPtr.Zero, "ImmersiveColorSet");
            DwmFlush();
        }
        catch { }
    }

    public static void ApplyWin11WindowChrome(IntPtr hwnd, bool darkMode, int captionColorRef, int textColorRef, int borderColorRef)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int dark = darkMode ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            int round = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref captionColorRef, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref textColorRef, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColorRef, sizeof(int));
        }
        catch { }
    }

    public static void MakeWindowClickThroughOverlay(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE));
        }
        catch { }
    }

    /// <summary>
    /// Disposes every Process handle immediately so polling checks leak 0 kernel handles over multi-day uptime.
    /// </summary>
    public static int CountProcessesByName(string processName)
    {
        Process[]? procs = null;
        try
        {
            procs = Process.GetProcessesByName(processName);
            return procs.Length;
        }
        catch
        {
            return 0;
        }
        finally
        {
            if (procs != null)
            {
                foreach (var p in procs)
                {
                    try { p.Dispose(); } catch { }
                }
            }
        }
    }

    public static bool AnyProcessByName(string processName) => CountProcessesByName(processName) > 0;

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr OpenEvent(uint dwDesiredAccess, bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetEvent(IntPtr hEvent);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ResetEvent(IntPtr hEvent);

    public static string? GetProcessCommandLine(int pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            int bufSize = 4096;
            IntPtr buf = Marshal.AllocHGlobal(bufSize);
            try
            {
                int status = NtQueryInformationProcess(h, ProcessCommandLineInformation, buf, bufSize, out int needed);
                if (status != 0 && needed > bufSize && needed <= 65536)
                {
                    Marshal.FreeHGlobal(buf);
                    bufSize = needed;
                    buf = Marshal.AllocHGlobal(bufSize);
                    status = NtQueryInformationProcess(h, ProcessCommandLineInformation, buf, bufSize, out _);
                }
                if (status != 0) return null;
                var ustr = Marshal.PtrToStructure<UNICODE_STRING>(buf);
                if (ustr.Buffer == IntPtr.Zero || ustr.Length == 0) return null;
                return Marshal.PtrToStringUni(ustr.Buffer, ustr.Length / 2);
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        catch { return null; }
        finally
        {
            CloseHandle(h);
        }
    }

    public static int GetParentProcessId(int pid)
    {
        if (pid <= 4) return 0;
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return 0;
        try
        {
            int size = Marshal.SizeOf<PROCESS_BASIC_INFORMATION>();
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                int status = NtQueryInformationProcess(h, ProcessBasicInformation, buf, size, out _);
                if (status != 0) return 0;
                var pbi = Marshal.PtrToStructure<PROCESS_BASIC_INFORMATION>(buf);
                long ppid = pbi.InheritedFromUniqueProcessId.ToInt64();
                return (ppid > 0 && ppid <= int.MaxValue) ? (int)ppid : 0;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        catch { return 0; }
        finally
        {
            CloseHandle(h);
        }
    }

    // --- Helper: Enable Token Privilege ---
    public static bool TryEnablePrivilege(string privilegeName)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out IntPtr token))
            return false;

        try
        {
            if (!LookupPrivilegeValue(null, privilegeName, out LUID luid))
                return false;

            var tp = new TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Privileges = new LUID_AND_ATTRIBUTES
                {
                    Luid = luid,
                    Attributes = SE_PRIVILEGE_ENABLED
                }
            };

            AdjustTokenPrivileges(token, false, ref tp, (uint)Marshal.SizeOf<TOKEN_PRIVILEGES>(), IntPtr.Zero, IntPtr.Zero);
            return Marshal.GetLastWin32Error() == 0;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    /// <summary>
    /// Verifies whether current elevated process can resolve its Medium-Integrity split token via TokenLinkedToken,
    /// guaranteeing explorer.exe & restored apps can ALWAYS launch non-elevated even while explorer.exe is closed.
    /// </summary>
    /// <summary>
    /// Verifies elevated process can launch explorer.exe & restored apps strictly at Medium Integrity (non-elevated)
    /// via Windows Task Scheduler InteractiveToken + LeastPrivilege (guaranteed even when explorer.exe is completely closed!).
    /// Note: TokenLinkedToken without SeTcbPrivilege only returns a SecurityIdentification token that DuplicateTokenEx cannot
    /// turn into a TokenPrimary, so Task Scheduler (SYSTEM) + non-elevated session Primary token fallback is the true native path.
    /// </summary>
    public static bool CanLaunchNonElevatedWhenShellClosed(out string detail)
    {
        detail = "";
        string testTask = "FullThrottle_SelfTest_LeastPriv";
        string tmpXml = Path.Combine(Path.GetTempPath(), $"ft_selftest_lp_{Environment.ProcessId}.xml");
        try
        {
            string xml = BuildNonElevatedTaskXml(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                "",
                Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            File.WriteAllText(tmpXml, xml, Encoding.Unicode);

            int createRc = RunSchtasks($"/Create /F /TN \"{testTask}\" /XML \"{tmpXml}\"", 5000);
            int deleteRc = RunSchtasks($"/Delete /F /TN \"{testTask}\"", 4000);
            if (createRc == 0)
            {
                detail = $"TaskScheduler(LeastPrivilege+InteractiveToken) Create=0 Delete={deleteRc}";
                return true;
            }
            detail = $"TaskScheduler Create failed (rc={createRc})";
            return false;
        }
        catch (Exception ex)
        {
            detail = $"Exception: {ex.Message}";
            return false;
        }
        finally
        {
            try { if (File.Exists(tmpXml)) File.Delete(tmpXml); } catch { }
        }
    }

    private static int RunSchtasks(string arguments, int timeoutMs)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p == null) return -1;
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch { }
                return -2;
            }
            return p.ExitCode;
        }
        catch { return -3; }
    }

    private static string BuildNonElevatedTaskXml(string exePath, string arguments, string? workingDir)
    {
        string userId = WindowsIdentity.GetCurrent().User?.Value
            ?? $"{Environment.UserDomainName}\\{Environment.UserName}";
        string escUser = SecurityElement.Escape(userId) ?? userId;
        string escExe = SecurityElement.Escape(exePath) ?? exePath;
        string escDir = SecurityElement.Escape(string.IsNullOrWhiteSpace(workingDir) ? (Path.GetDirectoryName(exePath) ?? "") : workingDir) ?? "";
        string argsNode = string.IsNullOrWhiteSpace(arguments)
            ? ""
            : $"      <Arguments>{SecurityElement.Escape(arguments)}</Arguments>\r\n";

        return
            "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
            "<Task version=\"1.3\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
            "  <RegistrationInfo>\r\n" +
            "    <Description>FullThrottle 一键以原普通用户权限（Medium Integrity）拉起桌面或软件的临时任务</Description>\r\n" +
            "  </RegistrationInfo>\r\n" +
            "  <Triggers />\r\n" +
            "  <Principals>\r\n" +
            "    <Principal id=\"Author\">\r\n" +
            $"      <UserId>{escUser}</UserId>\r\n" +
            "      <LogonType>InteractiveToken</LogonType>\r\n" +
            "      <RunLevel>LeastPrivilege</RunLevel>\r\n" +
            "    </Principal>\r\n" +
            "  </Principals>\r\n" +
            "  <Settings>\r\n" +
            "    <MultipleInstancesPolicy>Parallel</MultipleInstancesPolicy>\r\n" +
            "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
            "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
            "    <AllowHardTerminate>false</AllowHardTerminate>\r\n" +
            "    <StartWhenAvailable>false</StartWhenAvailable>\r\n" +
            "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
            "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
            "    <Enabled>true</Enabled>\r\n" +
            "    <Hidden>true</Hidden>\r\n" +
            "    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
            "    <WakeToRun>false</WakeToRun>\r\n" +
            "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
            "    <Priority>5</Priority>\r\n" +
            "    <UseUnifiedSchedulingEngine>true</UseUnifiedSchedulingEngine>\r\n" +
            "  </Settings>\r\n" +
            "  <Actions Context=\"Author\">\r\n" +
            "    <Exec>\r\n" +
            $"      <Command>{escExe}</Command>\r\n" +
            argsNode +
            $"      <WorkingDirectory>{escDir}</WorkingDirectory>\r\n" +
            "    </Exec>\r\n" +
            "  </Actions>\r\n" +
            "</Task>\r\n";
    }

    /// <summary>
    /// Launches a process natively on WinSta0\Default as the logged-on user at strict Medium Integrity (LeastPrivilege)
    /// via Windows Task Scheduler (SYSTEM service). Works 100% reliably even when explorer.exe is completely closed!
    /// </summary>
    public static bool LaunchProcessNonElevatedViaTaskScheduler(string exePath, string arguments = "", string? workingDir = null, string taskName = "FullThrottle_RestoreShell")
    {
        string tmpXml = Path.Combine(Path.GetTempPath(), $"ft_run_lp_{Environment.ProcessId}_{Environment.TickCount64}.xml");
        try
        {
            string xml = BuildNonElevatedTaskXml(exePath, arguments, workingDir);
            File.WriteAllText(tmpXml, xml, Encoding.Unicode);

            if (RunSchtasks($"/Create /F /TN \"{taskName}\" /XML \"{tmpXml}\"", 5000) != 0)
                return false;

            if (RunSchtasks($"/Run /TN \"{taskName}\"", 5000) != 0)
                return false;

            // Clean up the one-shot task definition shortly after launch (deleting the definition never terminates the launched process)
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    System.Threading.Thread.Sleep(2500);
                    RunSchtasks($"/Delete /F /TN \"{taskName}\"", 4000);
                }
                catch { }
            });
            return true;
        }
        catch { return false; }
        finally
        {
            try { if (File.Exists(tmpXml)) File.Delete(tmpXml); } catch { }
        }
    }

    private static bool IsProcessTokenElevated(IntPtr hToken)
    {
        if (GetTokenInformation(hToken, TokenElevation, out int elev, sizeof(int), out _))
            return elev != 0;
        return true; // Fail safe: assume elevated if query fails
    }

    private static bool LaunchWithDuplicatedToken(IntPtr sourceToken, string exePath, string arguments, string? workingDir, short showCmd)
    {
        uint access = TOKEN_QUERY | TOKEN_ASSIGN_PRIMARY | TOKEN_DUPLICATE | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID;
        if (!DuplicateTokenEx(sourceToken, access, IntPtr.Zero, 2 /*SecurityImpersonation*/, 1 /*TokenPrimary*/, out IntPtr hPrimaryToken))
            return false;
        IntPtr envBlock = IntPtr.Zero;
        try
        {
            uint creationFlags = 0;
            if (CreateEnvironmentBlock(out envBlock, hPrimaryToken, false) && envBlock != IntPtr.Zero)
            {
                creationFlags |= CREATE_UNICODE_ENVIRONMENT;
            }
            var si = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = @"winsta0\default",
                dwFlags = 0x00000001, // STARTF_USESHOWWINDOW
                wShowWindow = showCmd // 0=SW_HIDE, 1=SW_SHOWNORMAL, 7=SW_SHOWMINNOACTIVE
            };
            string cmdLine = string.IsNullOrWhiteSpace(arguments)
                ? $"\"{exePath}\""
                : $"\"{exePath}\" {arguments}";
            string dir = string.IsNullOrWhiteSpace(workingDir) ? (Path.GetDirectoryName(exePath) ?? "") : workingDir;
            if (CreateProcessWithTokenW(hPrimaryToken, LOGON_WITH_PROFILE, null, cmdLine, creationFlags, envBlock, dir, ref si, out var pi))
            {
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
                return true;
            }
            return false;
        }
        finally
        {
            if (envBlock != IntPtr.Zero) DestroyEnvironmentBlock(envBlock);
            CloseHandle(hPrimaryToken);
        }
    }

    /// <summary>
    /// Launches a process at strict Medium Integrity (non-elevated) user privilege:
    /// 1) Fast path: duplicate active desktop shell (explorer.exe) Primary token + user env block.
    /// 2) When explorer.exe is closed: Windows Task Scheduler InteractiveToken + LeastPrivilege (native SYSTEM-spawned Medium token on WinSta0\Default).
    /// 3) Emergency fallback: duplicate Primary Medium token from an active same-session user host (sihost / ctfmon).
    /// </summary>
    public static bool IsCurrentProcessElevated()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out IntPtr tok))
            return false;
        try { return IsProcessTokenElevated(tok); }
        finally { CloseHandle(tok); }
    }

    public static bool LaunchProcessNonElevated(string exePath, string arguments, string? workingDir = null, short showCmd = 0)
    {
        try
        {
            // Fast & reliable path 0: if THIS process is already running non-elevated (Medium Integrity),
            // CreateProcessWithTokenW lacks SeImpersonatePrivilege — direct Process.Start is already non-elevated!
            if (!IsCurrentProcessElevated())
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = arguments,
                    WorkingDirectory = string.IsNullOrWhiteSpace(workingDir) ? (Path.GetDirectoryName(exePath) ?? "") : workingDir,
                    UseShellExecute = false,
                    CreateNoWindow = showCmd == 0,
                    WindowStyle = showCmd == 7 ? ProcessWindowStyle.Minimized :
                                  showCmd == 0 ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal
                };
                using var started = Process.Start(psi);
                return started != null;
            }

            // Path 1: Fast path via active desktop shell (explorer.exe) Primary Medium token
            IntPtr shellWnd = GetShellWindow();
            if (shellWnd != IntPtr.Zero)
            {
                GetWindowThreadProcessId(shellWnd, out int shellPid);
                if (shellPid > 4)
                {
                    IntPtr hShellProc = OpenProcess(PROCESS_QUERY_INFORMATION, false, shellPid);
                    if (hShellProc != IntPtr.Zero)
                    {
                        try
                        {
                            if (OpenProcessToken(hShellProc, TOKEN_DUPLICATE | TOKEN_QUERY, out IntPtr hShellToken))
                            {
                                try
                                {
                                    if (!IsProcessTokenElevated(hShellToken) &&
                                        LaunchWithDuplicatedToken(hShellToken, exePath, arguments, workingDir, showCmd))
                                        return true;
                                }
                                finally { CloseHandle(hShellToken); }
                            }
                        }
                        finally { CloseHandle(hShellProc); }
                    }
                }
            }

            // Path 2: Native Task Scheduler LeastPrivilege + InteractiveToken (100% reliable even with 0 explorer.exe processes!)
            if (LaunchProcessNonElevatedViaTaskScheduler(exePath, arguments, workingDir))
                return true;

            // Path 3: Emergency Primary Medium-Integrity token from always-running interactive session hosts (sihost / ctfmon)
            int mySession = Process.GetCurrentProcess().SessionId;
            foreach (string hostName in new[] { "sihost", "ctfmon" })
            {
                foreach (var hp in Process.GetProcessesByName(hostName))
                {
                    try
                    {
                        if (hp.SessionId != mySession) continue;
                        IntPtr hProc = OpenProcess(PROCESS_QUERY_INFORMATION, false, hp.Id);
                        if (hProc == IntPtr.Zero) continue;
                        try
                        {
                            if (OpenProcessToken(hProc, TOKEN_DUPLICATE | TOKEN_QUERY, out IntPtr hTok))
                            {
                                try
                                {
                                    if (!IsProcessTokenElevated(hTok) &&
                                        LaunchWithDuplicatedToken(hTok, exePath, arguments, workingDir, showCmd))
                                        return true;
                                }
                                finally { CloseHandle(hTok); }
                            }
                        }
                        finally { CloseHandle(hProc); }
                    }
                    catch { }
                    finally { hp.Dispose(); }
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    public static string? GetProcessImagePath(int pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int cap = sb.Capacity;
            if (QueryFullProcessImageName(h, 0, sb, ref cap))
                return sb.ToString();
            return null;
        }
        finally
        {
            CloseHandle(h);
        }
    }
}
