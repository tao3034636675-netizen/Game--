# Game--（游戏减减）

[English](README.en.md) | 简体中文

一个专门给 Windows 11 电脑**实打实腾显存、给游戏让路**的轻量级开源工具。  
不塞广告、不装捆绑驱动、不碰游戏内存，自身界面占 **0.0 MB 独显显存**。

> [!IMPORTANT]
> **先说在前面（坦诚声明）**  
> 这套软件最初是作者在自己日常用的 Windows 11 主力游戏机上写出来自用的，用来解决 4K 开光追时后台软件偷吃 2～4 GB 显存、以及各类全能助手太臃肿的问题。  
> **目前最稳、最核心的能力就是「清理与归还后台显存 + 游戏优先级调度 + 退游戏自动还原」**；至于每台电脑不同的硬件型号、驱动版本、桌面美化工具和后台软件组合，开源版已经把默认参数归零并补齐了 N 卡 / A 卡基础适配，但仍可能存在需要针对不同环境继续打磨的地方。欢迎各位在 Issues 里报硬件兼容情况，或直接提 PR 一起完善。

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

## 核心功能与硬件支持矩阵

| 模块 | 支持范围 | 说明 |
|---|---|---|
| **显存诊断 & 双档清显存引擎** | **全平台通用（AMD / NVIDIA / Intel）** | 核心主打功能；自动冻结后台浏览器/Electron GPU 进程、清 DWM 缓存、PS5 极限清场与账本恢复 |
| **进程优先级 / 混合核调度 / 时钟锁** | **全平台通用** | 游戏提权、MMCSS 优先级、0.5ms 系统高精度时钟、反作弊与启动器严格白名单 |
| **实时显卡功耗 / 温度 / 频率遥测** | **AMD（ADL2）+ NVIDIA（NVML）** | N 卡直接动态调用驱动自带的 `nvml.dll`，无需额外部件；A 卡走原生 ADL2 |
| **局内 F8 极简数据条（RTSS 桥接）** | **装了 RTSS 即可用** | 程序内置已脱敏的 `game_minus.ovl` 模板，自动写入 RTSS 目录，按 `F8` 一键呼出/隐藏帧率、显存占比、显卡功耗与内存频率 |
| **局后游戏战报（FPS / 1% Low / 功耗）** | **通用（搭配 RTSS / PresentMon / LHM 更全）** | 每次游戏结束后自动存档，打开「战报」页即可复盘帧率、功耗与温度极值 |
| **进退游戏自动切显卡超频/静音档** | **目前仅 AMD Radeon（ADLX）** | **新安装默认关闭且参数全为 `0`**，不会乱动你的显卡频率；A 卡用户可先手动同步当前驱动参数后再按需开启 |

---

## 快速开始

### 方式一：直接下载成品（推荐）
1. 前往本仓库右侧的 **[Releases](../../releases)** 页面，下载最新的 `Game--.exe`（单文件约 0.7 MB）。
2. 系统需要已安装 **[.NET 6.0 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/6.0)**（若未安装，双击时 Windows 会自动给出官方下载跳转）。
3. 右键以管理员身份运行（或在设置中开启计划任务静默自启），即可在托盘常驻并自动识别 Steam / WeGame / 自定义添加的游戏。

### 方式二：自己从源码编译
需要 Windows 10/11 + [.NET 6.0 SDK](https://dotnet.microsoft.com/download/dotnet/6.0)：

```powershell
git clone https://github.com/tao3034636675-netizen/Game--.git
cd Game--

# 运行 610 项隔离单元测试与回归校验（不会改动你的真实系统）
dotnet run --project tests/Regression.csproj -c Release

# 发布单文件可执行程序
dotnet publish src/FullThrottleGameMode.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

### 只读体检模式
想先看看软件在自己机器上能读到哪些硬件信息，又不想触发任何系统调整，可以直接运行：

```powershell
.\Game--.exe --diagnose
```

会在同目录生成一份纯只读诊断文本，包含显卡显存实测、CPU 拓扑和配置状态。

---

## 安全边界与使用须知

- **零注入、不封号**：全程不向游戏进程注入任何 DLL、不读写游戏内存、不挂钩显卡渲染 API；反作弊进程（如 Vanguard / EAC / BattlEye / ACE 等）与主流启动器均在硬编码保护白名单内。
- **不误杀常用红线软件**：网络代理工具、输入法、语音软件、Steam 等均默认列入白名单不强杀。
- **关于 PS5 极限模式暂退任务栏**：开启「暂退桌面外壳（`explorer.exe`）」时，桌面壁纸和任务栏会在游戏期间临时隐藏，退出游戏后程序会通过非提权路径自动把桌面拉回。如果不习惯隐藏桌面，直接在「策略」页关闭这一项开关即可，依然保留浏览器/后台 GPU 进程清场效果。
- **配置与战报保存位置**：`%LocalAppData%\FullThrottleGameMode\`（单机本地保存，不联网上传任何数据）。

---

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。欢迎自用、魔改、提 Issue 与 PR。
