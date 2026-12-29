# Tasks

## 1. 请求代际隔离与取消状态修复

- [x] 1.1 在 `src/WPF/RemoteBrowserWindow.xaml.cs` 引入 `_loadGeneration` 与公开纯判定方法 `IsCurrentDirectoryLoad(...)`，重构 `CancelActiveLoad(bool userCancelled = false)` 与 `CancelLoadButton_Click`，并在 `NavigateToPath` 的 `try` / `catch (OperationCanceledException)` / `catch (Exception)` / `finally` 全部分支统一接入过时请求隔离（保持 C# 7.3 语法）。
- [x] 1.2 新增 `tools/check_remote_browser_nav.ps1` 校验脚本，反射验证 `RemoteBrowserWindow.IsCurrentDirectoryLoad` 覆盖切源、切目录、代际过期、取消标志、空活动源与完全匹配等全部边界场景。

## 2. 构建与验证

- [x] 2.1 使用 MSBuild 编译 `Debug|x64` 与 `Release|x64` 验证 0 错误，并运行 `tools/` 下全部校验脚本（含新增 `tools/check_remote_browser_nav.ps1`）确认全部通过。
- [x] 2.2 手工复现原场景验证：点击不可达 SMB 后立即切换到 SFTP/WebDAV 浏览，等待 SMB 超时后确认当前文件列表、面包屑与状态栏不受干扰；点击「取消」按钮立即反馈「已取消加载。」且后续不弹 SMB 报错。
