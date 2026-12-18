# 命令行

TrayPrecise 的参数统一使用单横杠，参数名不区分大小写。主程序和诊断 CLI 仍兼容旧的双横杠写法，已有快捷方式可以继续使用。使用 `dotnet run` 时，保留命令中独立的 `--`，它负责把后续参数传给程序。

## 主程序

| 参数 | 行为 |
| --- | --- |
| 无参数 | 首次运行时显示主窗口。 |
| `-background` | 登录后在后台启动托盘管理，按设置启动守卫，不显示主窗口。可通过托盘菜单或「打开主窗口」快捷键进入界面。 |
| `-show` | 显示主窗口。若已有实例，则唤出或还原该实例的窗口。可用于桌面快捷方式。 |
| `-safe-mode` | 打开主窗口，并把当前实例切到安全模式。守卫、规则套用和隐藏记录的自动重放暂停。刷新只更新列表，仍可手动显示和隐藏图标。 |
| `-help`、`-h`、`/?` | 将常用参数写入标准输出，然后退出。 |
| `-version`、`-v` | 将版本号写入标准输出，然后退出。 |

开启「开机自启动」时，软件在当前用户的开机项中登记 `-background`。主程序只运行一个实例。已有实例时，无参数或后台启动请求会直接结束新进程。`-show` 与 `-safe-mode` 会把请求交给已运行的实例，需要该实例也支持这些参数。

`-safe-mode` 优先于 `-show` 和 `-background`，`-show` 优先于 `-background`。进入安全模式无须更改保存的守卫设置，退出程序并普通启动后会按原设置运行。安全模式同时暂停「退出时恢复所有图标」。手动显示和隐藏仅操作所选图标，规则编辑仍可保存。

```powershell
.\artifacts\TrayPrecise.exe -show
.\artifacts\TrayPrecise.exe -safe-mode
.\artifacts\TrayPrecise.exe -help | Out-Host
.\artifacts\TrayPrecise.exe -v | Out-Host
```

帮助和版本参数均不打开窗口，可将结果接到管道或重定向到文件。主程序仍是 Windows 图形程序，PowerShell 示例中的 `| Out-Host` 会等待它输出后再返回提示符。

## 独立诊断 CLI

源码中的 `TrayPrecise.App` 是独立控制台程序。它可以读取托盘状态，在终端输出诊断结果。

```powershell
dotnet run --project src/TrayPrecise.App -- -health
dotnet run --project src/TrayPrecise.App -- -version
```

| 参数 | 行为 |
| --- | --- |
| `-health` | 输出任务栏和托盘枚举的就绪状态。 |
| `-probe` | 输出托盘图标清单和枚举详情。 |
| `-probe -json` | 输出与 `-probe` 相同的 JSON。 |
| `-help`、`-h`、`/?` | 在终端输出参数说明。 |
| `-version`、`-v` | 在终端输出版本号，可用于脚本。 |

## 主程序开发参数

这些参数供调试和截图使用。`-self-test`、`-hide-and-keep` 和 `-roundtrip` 会操作测试环境中选定的托盘图标。验证规则和图标联动可使用隔离配置的 `tools/Regression`。

| 参数 | 行为 |
| --- | --- |
| `-page=<0-4>` | 指定初始页面，依次为图标管理、自动规则、恢复记录、系统诊断和设置。 |
| `-open-rule`、`-fill-demo-rule` | 打开规则编辑器，并可填入示例条件。 |
| `-open-combo` | 展开设置中的主题下拉框，可配合 `-page=4`。 |
| `-select-first`、`-open-row-menu` | 选中首行显示详情，或打开首个图标行的菜单。 |
| `-open-tray-menu`、`-open-overflow` | 打开软件托盘菜单或 Windows 的隐藏图标区。 |
| `-capture=<路径>`、`-capture-overflow=<路径>` | 分别截图主窗口和 Windows 隐藏图标区，随后退出。 |
| `-hover`、`-hover-header` | 为主窗口截图模拟悬停，配合 `-capture` 使用。 |
| `-self-test` | 运行界面自检，结果写入 `%LOCALAPPDATA%\TrayPrecise\selftest-ui.txt`。 |
| `-roundtrip=<进程名>` | 隐藏并恢复指定进程的图标，配合 `-capture` 输出各阶段截图。 |
| `-hide-and-keep=<进程名>` | 隐藏指定进程的匹配图标，并留下恢复记录。 |
