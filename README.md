# Game--（游戏减减）

[English](README.en.md) | 简体中文

一个专门给 Windows 11 电脑**实打实腾显存、给游戏让路**的轻量级开源工具。  
不塞广告、不装捆绑驱动、不碰游戏内存，自身界面占 **0.0 MB 独显显存**。

> [!IMPORTANT]
> **先说在前面（坦诚声明）**  
> 这套软件最初是作者在自己日常用的 Windows 11 主力游戏机上写出来自用的，用来解决 4K 开光追时后台软件偷吃 2～4 GB 显存、以及各类全能助手太臃肿的问题。  
> **目前最稳、最核心的能力就是「清理与归还后台显存 + 游戏优先级调度 + 退游戏自动还原」**；至于每台电脑不同的硬件型号、驱动版本、桌面美化工具和后台软件组合，开源版已经把默认参数归零并补齐了 N 卡 / A 卡基础适配，但仍可能存在需要针对不同环境继续打磨的地方。欢迎各位在 Issues 里报硬件兼容情况，或直接提 PR 一起完善。

> [!WARNING]
> **已知缺陷与使用代价（下载前请务必知晓）**
> 1. **进游戏与退游戏回桌面时会明显卡顿 / 黑闪几秒**：开启加速后，进游戏瞬间程序会集中清场后台 GPU 进程、刷新 DWM 桌面显存并暂退桌面外壳，退出游戏时又要按账本重新拉回任务栏、壁纸和被冻结的应用，因此**进出游戏的衔接阶段会卡顿几秒（已知体验问题，尚未做到无感丝滑）**。
> 2. **开启后基本只能专心玩游戏，游戏期间桌面几乎不可用**：尤其在 **PS5 极限模式**（以及开启后台浏览器/Electron GPU 冻结时），本工具的思路是把 PC 临时当纯游戏机用——任务栏、壁纸、音乐/聊天软件会被暂退，浏览器等 GPU 渲染子进程会被冻结，**切回桌面（Alt+Tab）后刷网页、看攻略、办公或聊微信基本处于瘫痪/卡死状态，必须退出游戏等它自动恢复后才能正常用桌面**。
> 3. **如果你习惯边玩边切屏查攻略或回消息**：请只用「普通模式」，并在「策略」页关闭「暂退桌面外壳」与「冻结后台浏览器 GPU」两项（显存腾出量会减少，但桌面保持可用）。

---

## 为什么做 Game--？

现在很多 3A 大作开 4K / 高画质 / 光线追踪后，12 GB 甚至 16 GB 显存都会吃紧。  
哪怕你刚开机没干什么，浏览器（Chrome / Edge / Electron 客户端）、动态壁纸、桌面玻璃美化、录屏缓冲区、音乐软件和 DWM 桌面合成器，随随便便就能在后台吃掉 **1.5 ～ 4 GB 独显显存**。

市面上的游戏助手往往自己就带一堆广告、常驻渲染进程和花哨浮窗，反而跟着抢显存。  
**Game--** 反着来——只做减法：

1. **实时看清谁在吃显存**：按独显 DXGI LUID 实时拆分「游戏 / 系统 DWM / 可回收后台 / 红线常驻 / 可用空余」五段显存构成，一眼看懂到底谁占了多少 MB。
2. **两档清显存策略，按需切换**：
   - **普通模式（零强杀 · 保桌面）**：不关你打开的窗口和网页标签；冻结或降级后台吃显存子进程、拉高游戏 GPU/CPU 调度优先级、锁定高精度系统时钟，适合日常网游或边玩边切窗口。
   - **PS5 极限模式（把电脑当主机用）**：进 3A 大作时，自动按顺序暂退壁纸、桌面外壳（`explorer.exe`）、录屏缓冲区、桌面玻璃工具、微信/音乐软件等显存大户，并在游戏创建显存前刷新 DWM 合成缓存，把绝大多数后台显存归还给游戏；**退游戏后按恢复账本自动以普通用户权限原样拉回**。
3. **先记账、后动手，断电崩了也能救**：所有改动在执行前落盘写入恢复账本（`%LocalAppData%\FullThrottleGameMode\recovery_ledger.json`），哪怕玩到一半停电或蓝屏，下次开机启动也会自动检查并还原任务栏与电源计划。
4. **自己绝不偷吃显存**：主界面强制走 WPF 纯软件渲染（`RenderMode.SoftwareOnly`），就算 4K 屏幕全开主窗口，独显显存占用始终是 **0.0 MB**。

---

## 界面预览

采用贴近 Apple iOS 27 / macOS 27 风格的液态玻璃界面（支持浅色 / 深色、`通透` / `柔雾` 两档玻璃质感，以及纯 CPU 零显存物理弹簧交互）：

<table>
  <tr>
    <td width="50%">
      <img src="docs/screenshots/01_overview_light.png" alt="浅色通透总览" />
      <p align="center"><b>浅色 · 通透玻璃总览</b>（实时显存构成与硬件遥测）</p>
    </td>
    <td width="50%">
      <img src="docs/screenshots/07_overview_dark.png" alt="深色通透总览" />
      <p align="center"><b>深色 · 液态玻璃总览</b></p>
    </td>
  </tr>
  <tr>
    <td width="50%">
      <img src="docs/screenshots/11_overview_tinted_light.png" alt="浅色柔雾玻璃" />
      <p align="center"><b>浅色 · 柔雾高对比玻璃模式</b></p>
    </td>
    <td width="50%">
      <img src="docs/screenshots/02_strategy_light.png" alt="双档显存清场策略" />
      <p align="center"><b>PS5 极限模式 &amp; 普通模式清显存策略</b></p>
    </td>
  </tr>
  <tr>
    <td width="50%">
      <img src="docs/screenshots/06_reports_light.png" alt="游戏战报记录" />
      <p align="center"><b>局后游戏战报</b>（平均帧 / 1% Low / GPU 功耗 / CPU 温度功耗）</p>
    </td>
    <td width="50%">
      <p align="center"><img src="docs/screenshots/07_dynamic_banner_ps5.png" alt="灵动岛进退提示" /></p>
      <p align="center"><img src="docs/screenshots/17_mini_hud_ps5.png" alt="紧凑悬浮数据条" /></p>
      <p align="center"><b>灵动岛模式切换横幅 &amp; 迷你遥测胶囊</b></p>
    </td>
  </tr>
</table>

---

## 核心功能与分版本说明（A 卡 / N 卡独立发行）

为了避免不同显卡用户看到无关选项或加载无关驱动库，开源版在 **[Releases](../../releases)** 中按显卡阵营分成两个独立版本（底层共享同一套清显存引擎）：

| 版本 | 适用显卡 | 专属能力与差异 |
|---|---|---|
| **`Game--_AMD.exe`（A 卡专版）** | **AMD Radeon** | 核心双档清显存 + AMD ADL2 功耗/热点温度/频率遥测 + AMD ADLX 进退游戏超频/静音档切换（新装默认关闭、偏移归零）+ AMD ReLive 录屏缓冲与控制面板暂退 |
| **`Game--_NVIDIA.exe`（N 卡专版）** | **NVIDIA GeForce** | 核心双档清显存 + 直连驱动 `nvml.dll` 实时功耗/温度/频率遥测（无需额外插件）；已彻底剔除并隐藏 AMD ADLX/驱动面板模块，界面更干净（如需降压超频建议搭配 MSI Afterburner） |

| 通用核心模块（两版一致） | 说明 |
|---|---|
| **显存诊断 & 双档清显存引擎** | 核心主打功能；按独显 LUID 拆解 5 段显存，支持普通模式与 PS5 极限模式及恢复账本 |
| **进程优先级 / 混合核调度 / 时钟锁** | 游戏提权、MMCSS 优先级、0.5ms 高精度时钟、反作弊与常用代理/启动器严格白名单 |
| **局内 F8 数据条（RTSS 桥接）** | 内置脱敏 `game_minus.ovl` 模板，装有 RTSS 时自动写入，按 `F8` 一键呼出/隐藏 |
| **局后游戏战报** | 自动记录平均帧 / 1% Low / GPU 功耗 / CPU 温度功耗，随时在「战报」页复盘 |

---

## 快速开始

### 方式一：发给你的 AI 助手全自动安装（小白最省事 · 推荐）
如果你装了 **Claude Code / Cursor / Codex / Antigravity / OpenCode / Windsurf / Trae** 等能操作本机的 AI 助手，直接点右上角复制下面这段提示词发给它，它会自动识别你的显卡、补齐运行库、下载对应专版并做好体检：

```text
请帮我在当前 Windows 电脑上全自动安装并配置开源工具 Game--（游戏减减），仓库地址：
https://github.com/tao3034636675-netizen/Game--

请直接按以下步骤帮我全部办妥，不要让我手动输命令：
1. 自动识别本机独立显卡型号（若同时有核显和独显，以独显为准）：
   - AMD Radeon 显卡 -> 从 GitHub Releases 最新版下载 Game--_AMD.exe
   - NVIDIA GeForce 显卡 -> 从 GitHub Releases 最新版下载 Game--_NVIDIA.exe
   （下载后校验文件大小正常、不是报错网页，安装到固定目录 %LocalAppData%\GameMinus\ 下）
2. 检查本机是否已安装 .NET 6.0 Desktop Runtime (x64)；如果缺失，直接用 winget（Microsoft.DotNet.DesktopRuntime.6）帮我自动装好。
3. 运行一次纯只读体检（--diagnose），确认能正确读到我的 CPU、独显型号和显存占用，并把体检结果用大白话报给我。
4. 在桌面和开始菜单帮我建好 Game-- 快捷方式，并询问我是否顺便开启「开机最高权限静默自启（免每次弹窗）」以及帮我检查是否装了 RTSS（用于游戏内按 F8 呼出数据条）。
5. 注意安全边界：不要修改我的显卡超频参数（保持默认关闭），不要删除我电脑原有文件；仅在需要管理员 UAC 确认时再弹窗让我点一次「是」。
```

### 方式二：自己按显卡直接下载成品
1. 前往本仓库右侧的 **[Releases](../../releases)** 页面，按你的显卡下载对应单文件（均约 0.7 MB）：
   - **A 卡用户** → 下载 **`Game--_AMD.exe`**
   - **N 卡用户** → 下载 **`Game--_NVIDIA.exe`**
2. 系统需要已安装 **[.NET 6.0 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/6.0)**（若未安装，双击时 Windows 会自动给出官方下载跳转）。
3. 右键以管理员身份运行（或在设置中开启计划任务静默自启），即可在托盘常驻并自动识别 Steam / WeGame / 自定义添加的游戏。

### 方式三：自己从源码编译
需要 Windows 10/11 + [.NET 6.0 SDK](https://dotnet.microsoft.com/download/dotnet/6.0)：

```powershell
git clone https://github.com/tao3034636675-netizen/Game--.git
cd Game--

# 运行 610 项隔离单元测试与回归校验（不会改动你的真实系统）
dotnet run --project tests/Regression.csproj -c Release

# 编译 AMD 专版（输出 publish/amd/Game--_AMD.exe）
dotnet publish src/FullThrottleGameMode.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:GpuEdition=AMD -o publish/amd

# 编译 NVIDIA 专版（输出 publish/nvidia/Game--_NVIDIA.exe）
dotnet publish src/FullThrottleGameMode.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:GpuEdition=NVIDIA -o publish/nvidia
```

### 只读体检模式
想先看看软件在自己机器上能读到哪些硬件信息，又不想触发任何系统调整，可以直接运行：

```powershell
.\Game--_AMD.exe --diagnose     # 或 .\Game--_NVIDIA.exe --diagnose
```

会在同目录生成一份纯只读诊断文本，包含显卡显存实测、CPU 拓扑和配置状态。

---

## 安全边界与使用须知

- **零注入、不封号**：全程不向游戏进程注入任何 DLL、不读写游戏内存、不挂钩显卡渲染 API；反作弊进程（如 Vanguard / EAC / BattlEye / ACE 等）与主流启动器均在硬编码保护白名单内。
- **不误杀常用红线软件**：网络代理工具、输入法、语音软件、Steam 等均默认列入白名单不强杀。
- **关于进退卡顿与桌面不可用**：开启显存清场后，进游戏和退出游戏返回桌面的瞬间会出现几秒卡顿/闪烁，且游戏运行期间（尤其 PS5 极限模式）任务栏与浏览器 GPU 渲染均处于暂退/冻结状态，**基本只能专心打游戏，切桌面无法正常操作**；退出游戏后会自动按账本恢复。如需要边玩边切屏使用桌面，请在「策略」页关闭「暂退桌面外壳（`explorer.exe`）」及后台浏览器 GPU 冻结开关。
- **配置与战报保存位置**：`%LocalAppData%\FullThrottleGameMode\`（单机本地保存，不联网上传任何数据）。

---

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。欢迎自用、魔改、提 Issue 与 PR。
