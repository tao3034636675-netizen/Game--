# 参与贡献 / Contributing to Game--

感谢你关注 **Game--（游戏减减）**！这个项目最初是作者在自己日常游戏主力机上一点点磨出来的，不同显卡、驱动版本和常驻后台软件的组合千差万别，非常欢迎提交 Issue 和 Pull Request。

## 提交 Issue 时建议附上
1. Windows 版本（如 Windows 11 24H2）与硬件信息（CPU / 显卡型号 / 显存容量）。
2. 问题现象（例如：哪款后台软件没被识别清显存、某款游戏没自动触发、退出游戏后哪个应用未恢复、或显卡遥测未读到数据）。
3. 可先运行只读体检并附上结果（不会修改任何系统状态）：
   ```powershell
   Game--.exe --diagnose
   ```
   本地日志与配置位于 `%LocalAppData%\FullThrottleGameMode\`（提交前请自行检查并剔除个人路径或游戏列表）。

## 本地开发与回归测试
- 需要 [.NET 6.0 SDK](https://dotnet.microsoft.com/download/dotnet/6.0)（Windows x64）。
- 运行内置 610 项单元测试 / 回归检查（纯隔离夹具，不改真实进程、不改电源计划）：
  ```powershell
  dotnet run --project tests/Regression.csproj -c Release
  ```
- 编译并打包单文件：
  ```powershell
  dotnet publish src/FullThrottleGameMode.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
  ```

## 核心设计底线（提 PR 前请了解）
1. **显存零自占**：`App.xaml.cs` 强制 `RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly`，不要改为硬件加速，确保软件自身永远占 `0.0 MB` 独显显存。
2. **先记账后动手**：任何会影响后台进程、服务、电源计划或桌面的操作，都必须先写入可持久化恢复账本（`RecoveryLedger`），保证游戏退出或异常断电重启后能安全还原。
3. **零外挂风险**：严禁向游戏进程做 DLL 注入、内存读写或 Hook，只使用 Windows 标准调度/优先级 API 与外部合法进程控制。
4. **反作弊与代理白名单**：涉及反作弊驱动、游戏启动器、输入法和系统核心进程的保护白名单只增不减。
