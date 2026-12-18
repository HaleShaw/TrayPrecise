# TrayPrecise

托盘精隐是一款 Windows 托盘图标管理工具。它能按进程实例隐藏通知区域及溢出区的图标，应用继续在后台运行。适用于同一个程序启动多个实例时，只隐藏其中某一个的场景。

## 下载和运行

1. 从 [GitHub Releases](https://github.com/HaleShaw/TrayPrecise/releases) 下载 Windows x64 版 `TrayPrecise.exe` 并放到固定文件夹。
2. 安装 [Microsoft .NET 10 桌面运行时](https://dotnet.microsoft.com/download/dotnet/10.0)（Windows x64），然后运行 `TrayPrecise.exe`。
3. 在「设置」中管理开机启动和自带托盘图标，也可查看全局快捷键。开机启动时，程序在后台运行。双击托盘图标、按默认快捷键 `Ctrl+Alt+M` 或使用 `-show` 参数都可以打开主窗口。

## 功能

- **图标管理**支持按实例隐藏或显示图标，也可在「恢复记录」中集中恢复。系统图标受到保护。
- **自动规则**支持按进程名、路径、命令行、窗口标题等条件匹配，并可选择「且」或「或」。编辑器会预览当前匹配结果。
- **守卫**定期扫描托盘，在系统唤醒或任务栏重建后补扫，处理仍有效的手动隐藏记录与自动规则。
- **系统诊断**显示托盘枚举状态和恢复记录路径。

### 规则和图标开关联动

规则开关控制自动隐藏，图标的「显示」开关控制当前实例的可见性。启用自动隐藏规则会检查现有图标，停用或删除规则会还原仅由它隐藏的图标。手动隐藏的图标或同时被其他规则隐藏的图标保持隐藏。「需手动确认」规则在「立即套用」确认后执行。

当一条自动隐藏规则只匹配一个图标，且没有其他启用规则同时控制它时，手动显示图标会停用对应规则。只有一条可启用的匹配规则且它只匹配当前图标时，手动隐藏也可启用该规则。规则涉及多个实例或多条规则同时命中时，手动显示只给当前实例添加本次运行有效的例外。

设置、规则和恢复记录默认保存在 `%LOCALAPPDATA%\TrayPrecise\`。升级时可沿用该目录。更换 EXE 存放路径时，请先从托盘菜单退出旧进程，再打开新 EXE。启用开机启动时，程序会用新路径更新开机项。

## 软件截图

以下界面使用示例数据。

### 图标管理

![图标管理页面](docs/screenshots/icon-management.png)

### 自动规则

![自动规则页面](docs/screenshots/automatic-rules.png)

## 从源码构建

在 Windows x64 上安装 .NET 10 SDK，并在仓库根目录运行以下命令。

```powershell
dotnet build TrayPrecise.sln -c Release
dotnet run --project src/TrayPrecise.UI
```

运行 `pwsh -NoProfile -File ./scripts/build-release.ps1` 可在仓库根目录的 `artifacts/` 生成 `TrayPrecise.exe`，用于手动发布。

桌面回归测试使用隔离配置。在已登录的 Windows 桌面会话运行以下命令。加上 `-live` 会额外启动专用测试进程，验证真实托盘中的隐藏与恢复。

```powershell
dotnet run --project tools/Regression -c Release
dotnet run --project tools/Regression -c Release -- -live
```

项目源码在 `src/`，回归验证和开发工具在 `tools/`。GUI 启动参数、独立诊断 CLI 和开发参数见[命令行说明](docs/command-line.md)，打包和发布步骤见[发布说明](docs/releasing.md)。

## 许可证

[GNU General Public License v3.0](LICENSE)
