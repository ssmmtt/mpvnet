# Proposal

## Why

在远程媒体库窗口（`RemoteBrowserWindow`）中，先点击不可达的 SMB 连接，再切换到其他协议（如 SFTP、WebDAV、FTP）正常浏览时，旧 SMB 后台线程中同步阻塞的 `WNetAddConnection2W` 超时后抛出 `Win32Exception`，而 `NavigateToPath` 的 `catch (Exception)` 与 `catch (OperationCanceledException)` 未校验请求是否已过时，导致旧 SMB 报错清空当前正常浏览的文件列表并覆写错误界面与状态栏；同一连接内快速切换目录或用户手动点击「取消」加载也存在相同串台问题。

## What Changes

- **引入请求代际隔离**：为 `RemoteBrowserWindow` 目录加载增加单调递增的请求代际号 `_loadGeneration` 与统一的有效性判定（校验代际号、取消标志、当前活动源 ID 与当前路径）。
- **全分支统一过时请求过滤**：在 `NavigateToPath` 的成功返回、`catch (OperationCanceledException)`、`catch (Exception)` 与 `finally` 全部分支统一忽略过时请求，确保旧请求不会修改当前文件列表、空状态提示、状态栏或提前关闭新请求的加载进度条。
- **改进取消加载交互**：统一 `CancelActiveLoad(bool userCancelled = false)`，任何取消操作（切源、切目录、删源、手动点取消、关闭窗口）均递增 `_loadGeneration` 使在途请求失效；用户主动点击「取消」按钮时立即隐藏进度条并显示「已取消加载。」，后续阻塞 SMB 调用超时抛出的异常不会覆写该状态。
- **补充自动化校验**：提取可反射测试的纯判定方法 `IsCurrentDirectoryLoad`，并新增 `tools/check_remote_browser_nav.ps1` 覆盖切源、切目录、代际过期、取消标志与正常匹配场景。

## Capabilities

### New Capabilities

- `remote-browser-navigation`: 远程媒体库浏览窗口目录导航加载的请求代际隔离、过时结果/异常丢弃与用户主动取消即时反馈行为。

### Modified Capabilities

（无——现有主规格 `remote-playback-resume` 不涉及浏览窗口目录加载逻辑。）

## Impact

- **修改文件**：`src/WPF/RemoteBrowserWindow.xaml.cs`
- **新增文件**：`tools/check_remote_browser_nav.ps1`
- **兼容性**：仅修复远程媒体库浏览窗口异步加载串台问题，不改变连接配置、播放链路或公开用户体验。
