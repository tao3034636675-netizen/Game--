# Game-- (游戏减减)

English | [简体中文](README.md)

A lightweight, ad-free Windows 11 game optimizer built around one core job: **actually freeing background GPU VRAM for your games** — while consuming **0.0 MB of dedicated GPU VRAM** itself.

> [!IMPORTANT]
> **Upfront Note**  
> This project started as a personal tool built and tested on the author's own Windows 11 gaming PC to reclaim 1.5–4 GB of VRAM eaten by desktop apps during 4K ray-traced gaming.  
> **The core VRAM liberation engine, priority scheduling, and ledger-backed auto-restore are solid and work across Windows 11 PCs.** Because PC hardware, GPU drivers, and background app setups vary widely, fresh installs ship with neutral safe defaults (`0` GPU offsets, auto-OC disabled) and cross-vendor telemetry, though edge cases on other configurations may still need tuning. Issues and PRs are very welcome!

> [!WARNING]
> **Known Issues & Trade-offs (Read Before Using)**
> 1. **Noticeable stutter / brief black flash when entering and exiting games**: Because Game-- aggressively suspends VRAM-heavy background apps, flushes DWM caches, and restarts the Windows shell (`explorer.exe`) upon exit, **transitioning into a game and returning to the desktop currently freezes/stutters for a few seconds** (a known rough edge we haven't made seamless yet).
> 2. **Desktop is virtually unusable while active — gaming-only mode**: Once active (especially in **PS5 Extreme Mode** or with browser/Electron GPU freezing enabled), your PC behaves like a dedicated console. The taskbar, wallpaper, chat/music apps, and browser GPU processes are suspended/frozen, meaning **Alt+Tabbing to browse, chat, or work will feel broken/unresponsive until you exit the game and auto-restore finishes**.
> 3. **Need desktop multitasking while gaming?** Stick to **Normal Mode** and disable *Suspend Explorer Shell* and *Freeze Background Browser GPUs* on the Strategy page (less VRAM reclaimed, but your desktop stays usable).

---

## Core Highlights

1. **Real-Time VRAM Breakdown & Liberation (Flagship Feature)**
   - Reads per-adapter DXGI LUID dedicated VRAM and splits usage into *Game / System DWM / Reclaimable Background / Protected / Free*.
   - **Normal Mode (Zero-Kill)**: Preserves every open window and browser tab; elevates game GPU/CPU scheduling priority, locks high-precision timer resolution, and throttles background hogs.
   - **PS5 Extreme Mode (Console-Style Reclaim)**: Gracefully suspends heavy VRAM consumers (wallpaper apps, desktop glass overlays, recording buffers, music/chat apps, optionally `explorer.exe`), flushes pre-swapchain DWM caches before the game allocates VRAM, and **automatically restores everything at normal user privilege on exit**.
2. **Crash-Safe Recovery Ledger**
   - Every system/process change is recorded to `%LocalAppData%\FullThrottleGameMode\recovery_ledger.json` before execution. Even after a crash or sudden power loss, the next launch automatically reconciles and restores your desktop and power plan.
3. **0.0 MB Self-VRAM Apple iOS 27 Liquid Glass UI**
   - Runs strictly on WPF `RenderMode.SoftwareOnly` so the dashboard never competes with your game for VRAM, complete with Light/Dark themes, Clear/Tinted glass modes, and an interruptible harmonic spring interaction engine (`0%` idle CPU).
4. **Cross-Vendor Telemetry, F8 OSD & Post-Game Reports**
   - Live GPU power/temperature/clocks on both **AMD (ADL2)** and **NVIDIA GeForce (built-in dynamic `nvml.dll` loader)**.
   - Ships with an embedded clean RTSS overlay template (`assets/game_minus.ovl`) for one-key `F8` in-game HUD toggling and automatic post-game performance reports (Avg FPS, 1% Low, GPU power min/avg/max, CPU temp & power).
   - Zero DLL injection into games; anti-cheat engines and launchers are strictly whitelisted.

---

## Screenshots

<table>
  <tr>
    <td width="50%"><img src="docs/screenshots/01_overview_light.png" alt="Overview Light" /></td>
    <td width="50%"><img src="docs/screenshots/07_overview_dark.png" alt="Overview Dark" /></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/screenshots/02_strategy_light.png" alt="Strategy Light" /></td>
    <td width="50%"><img src="docs/screenshots/06_reports_light.png" alt="Session Reports" /></td>
  </tr>
</table>

---

## Quick Start

### Option 1: One-Click Auto-Install via Your AI Agent (Easiest)
If you use a local AI coding assistant (**Claude Code / Cursor / Codex / Antigravity / OpenCode / Windsurf**, etc.), just copy and paste this prompt — your AI will detect your GPU, install the runtime if missing, download the right edition, verify it, and create shortcuts for you:

```text
Please automatically install and set up Game-- (https://github.com/tao3034636675-netizen/Game--) on my Windows PC without making me run manual steps:
1. Detect my discrete GPU vendor (ignore integrated GPU if a discrete AMD/NVIDIA GPU is present):
   - AMD Radeon -> download Game--_AMD.exe from the latest GitHub Release
   - NVIDIA GeForce -> download Game--_NVIDIA.exe from the latest GitHub Release
   Verify the downloaded binary is valid and place it cleanly under %LocalAppData%\GameMinus\.
2. Check if .NET 6.0 Desktop Runtime (x64) is installed; if missing, install Microsoft.DotNet.DesktopRuntime.6 via winget.
3. Run a read-only diagnostic check (--diagnose) to verify CPU, GPU, and dedicated VRAM detection, and summarize the result in plain language.
4. Create Desktop and Start Menu shortcuts, then ask if I want silent elevated auto-start on login (no UAC prompt) and whether RTSS (for the F8 in-game HUD) is installed.
5. Safety rules: leave GPU overclocking disabled by default, never delete my existing files, and only trigger a standard UAC prompt when admin elevation is required.
```

### Option 2: Manual Download (AMD & NVIDIA Editions)
1. Download the build matching your GPU from **[Releases](../../releases)**:
   - **AMD Radeon** → **`Game--_AMD.exe`** (VRAM liberation + AMD ADL2 telemetry + optional ADLX OC/quiet profile switching + Adrenalin DVR/panel reclamation)
   - **NVIDIA GeForce** → **`Game--_NVIDIA.exe`** (VRAM liberation + native `nvml.dll` live telemetry; cleanly strips out AMD-only ADLX/Adrenalin modules and UI)
2. Ensure [.NET 6.0 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/6.0) is installed.
3. Run as Administrator (needed for GPU priority, timer lock, and non-elevated Explorer recovery).

### Option 3: Build from Source
Requires Windows 10/11 and [.NET 6.0 SDK](https://dotnet.microsoft.com/download/dotnet/6.0):

```powershell
git clone https://github.com/tao3034636675-netizen/Game--.git
cd Game--

# Run 610 isolated unit & regression checks (no live system modifications)
dotnet run --project tests/Regression.csproj -c Release

# Build AMD Edition
dotnet publish src/FullThrottleGameMode.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:GpuEdition=AMD -o publish/amd

# Build NVIDIA Edition
dotnet publish src/FullThrottleGameMode.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:GpuEdition=NVIDIA -o publish/nvidia
```

Read-only diagnostic check (modifies nothing):
```powershell
.\Game--_AMD.exe --diagnose   # or .\Game--_NVIDIA.exe --diagnose
```

---

## License

Released under the [MIT License](LICENSE).
