# 发布 TrayPrecise

1. 在 [Directory.Build.props](../Directory.Build.props) 确认三段版本号，在 [app.manifest](../src/TrayPrecise.UI/app.manifest) 同步四段 Windows 版本号。
2. 在 Windows 桌面运行 [README](../README.md) 中的回归命令，并验证普通启动、后台启动和托盘唤出。
3. 从仓库根目录构建 Windows x64 单文件版。

   ```powershell
   pwsh -NoProfile -File ./scripts/build-release.ps1
   ```

4. 审核 Git 变更后提交源码。用相同版本号建立 `v<版本号>` 标签，在 GitHub Releases 中用该标签创建发行版并附上版本说明。
5. 将 `artifacts/TrayPrecise.exe` 添加到 GitHub Release 的文件列表。运行 EXE 需要 Windows x64 的 .NET 10 桌面运行时。

仓库根目录的 `artifacts/` 只存放最终 EXE。Git 会忽略这个目录和编译缓存。Windows CI 在推送到主分支或提交拉取请求时生成同一个 EXE，供维护者审核。GitHub Release 由维护者手动创建。

需要更新 README 截图时，从桌面回归的本次输出目录取出 `icon-management.png` 和 `automatic-rules.png`，审核后替换 `docs/screenshots/` 中的同名文件。截图使用示例数据。
