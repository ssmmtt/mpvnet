# Design

## Context

问题动机见 [proposal.md](proposal.md)。当前 `src/WPF/RemoteBrowserWindow.xaml.cs` 的具体缺陷：

- `NavigateToPath`（L454）仅在 `try` 正常返回后检查 `ct.IsCancellationRequested || _activeSource == null || _activeSource.Id != targetSource.Id`；
- `catch (OperationCanceledException)`（L467-470）与 `catch (Exception ex)`（L471-478）完全未做过时请求校验，导致被取消但仍阻塞于 `WNetAddConnection2W` 的旧 SMB 请求超时报错后，清空了当前 SFTP/WebDAV 列表并覆写界面与状态栏；
- `finally`（L479-483）仅判断 `!ct.IsCancellationRequested`，缺乏代际号校验；
- `CancelActiveLoad()`（L663-673）未递增请求代际号，也没有区分自动取消（切源/切目录）与用户主动点击取消按钮。

## Goals / Non-Goals

**Goals:**
- 通过单一请求代际号 `_loadGeneration` 与纯判定函数 `IsCurrentDirectoryLoad(...)` 实现全分支（`try`、`catch`、`finally`）一致的过时请求隔离。
- 用户主动点击取消按钮时立即获得「已取消加载。」反馈，不等待底层 Win32 阻塞超时。

**Non-Goals:**
- 不改造 `SmbRemoteClient` 中的 `WNetAddConnection2W` 为独立子进程或可中断原生异步模型。

## Decisions

### Decision 1: 递增代际号 + 可测纯判定方法
在 `RemoteBrowserWindow` 新增 `long _loadGeneration` 字段与公开静态方法：

```csharp
public static bool IsCurrentDirectoryLoad(
    long requestGen,
    long currentGen,
    bool isCancelled,
    string targetSourceId,
    string activeSourceId,
    string targetPath,
    string activePath)
```

只有同时满足以下条件才返回 `true`：
1. `!isCancelled` 且 `requestGen == currentGen`；
2. `targetSourceId` 与 `activeSourceId` 均非空且忽略大小写相等；
3. `RemoteSource.NormalizeUnixPath(targetPath)` 与 `RemoteSource.NormalizeUnixPath(activePath)` 忽略大小写相等。

**原因**：同时覆盖切源、同源切目录（含 A -> B -> A 回切时通过 `requestGen` 区分）、删除源（`activeSourceId == null`）、手动取消与关闭窗口。

### Decision 2: `CancelActiveLoad(bool userCancelled = false)`
- 在 `CancelActiveLoad` 开头递增 `_loadGeneration++`，随后取消并释放 `_loadCts`，置为 `null`。
- 若 `_transferCts == null`，隐藏 `LoadingBar` 与 `CancelLoadButton`。
- 当 `userCancelled == true` 时，立即调用 `SetStatus(I18n._("Loading cancelled."), isError: false)`。
- `CancelLoadButton_Click` 改为调用 `CancelActiveLoad(userCancelled: true)`；其他调用方（`NavigateToPath`、删源、`OnClosed`）使用默认 `userCancelled: false`。

### Decision 3: `NavigateToPath` 全分支统一守卫
- 调用 `CancelActiveLoad(userCancelled: false)` 后分配 `long loadGen = ++_loadGeneration;` 并创建新的 `_loadCts`。
- 在 `try` 返回、`catch (OperationCanceledException)`、`catch (Exception)` 中统一判断：
  `if (!IsCurrentDirectoryLoad(loadGen, _loadGeneration, ct.IsCancellationRequested, targetSource.Id, _activeSource?.Id, normPath, _currentPath)) return;`
- 在 `finally` 中仅当 `loadGen == _loadGeneration && !ct.IsCancellationRequested` 时调用 `SetLoading(false, null)`。

## Risks / Trade-offs

- **[Risk] 阻塞的 `WNetAddConnection2W` 后台线程无法立即终止** -> 底层线程会在系统 SMB 超时后自然返回并经 `using (client)` 释放；由于 `_loadGeneration` 已递增且全分支均被守卫，对 UI 线程和当前浏览状态完全零影响。
