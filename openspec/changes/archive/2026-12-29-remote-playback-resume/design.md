# Design

## Context

动机与问题背景见 [proposal.md](proposal.md)。当前代码基线关键事实如下：

- `MainForm.cs`（L1132-L1134）在 `FileLoaded` 写 `RecentFiles` 时显式排除了 `LocalStreamProxy.IsSharedProxyUrl(path)`。
- `LocalStreamProxy.cs`（L79-L119）每次进程启动生成随机 loopback 端口、随机 Token 与自增内存 ID（`http://127.0.0.1:<port>/s/<token>/<id>/<escapedName>`）。
- `CorePlayer.cs`（L147-L148）全局设置 `save-position-on-quit = yes`、`watch-later-options = start,aid,sid`，且 `PreferSubtitleBySlang`（L977）仅查询 `SubtitleTrackUi.WatchLaterHasSid(ConfigFolder, path)`。
- `SmbRemoteClient.cs`（L129-L199）将虚拟路径映射为 UNC 路径，并通过非持久化 `WNetAddConnection2W(..., dwFlags: 0)` 建立会话认证。
- `CorePlayer.Playlist.cs` 的 `LoadFiles` 不认识自定义 URI，`LoadFolder` 会在单文件起播后自动扫描 SMB/本地目录追加队列。
- `src/mpv.net.csproj` 为非 SDK 风格 .NET Framework 项目，新增 `.cs` 文件必须显式添加 `<Compile Include="..." />`。
- `RemoteSourceStore`（`src/Remote/RemoteSecretProtector.cs`）已提供带锁 + `.tmp` + `File.Replace`/`File.Move` 的 XML 原子落盘模式，可直接复用。

## Goals / Non-Goals

**Goals:**
- 使用单一逻辑 URI 协议与单一应用层进度存储统一覆盖 SMB、WebDAV、FTP、SFTP。
- 打通 `resume-last`、右键「最近文件」、命令面板 `ShowRecent`、`PlayPause` 空窗空格续播四个入口。
- 目标文件零列目录阻塞起播；后台异步补齐外挂字幕与同目录队列并严格防竞态、防重复。
- 全程无凭据泄露、无新增第三方依赖、不产生 `watch_later` 孤儿文件。

**Non-Goals:**
- 不改变非远程媒体库打开的本地/普通 UNC 文件的进度与最近列表行为。
- 不固定 `LocalStreamProxy` 端口或 Token，不搬运/篡改 mpv `watch_later/<MD5>` 文件。

## Architecture Overview

```text
  RemoteBrowserWindow.PlayItem       ResumeLastPlayback / 最近文件菜单 / ShowRecent / PlayPause
                 |                                        |
                 +-------------------+--------------------+
                                     v
                        RemotePlaybackService
                 (PlayItem / PlayRemoteUri 统一编排)
                                     |
        +----------------------------+----------------------------+
        | [阶段 1: 立即起播]                                      | [阶段 2: 后台异步补齐]
        | 1. 按 sourceId 查 RemoteSourceStore                     | 1. 绑定 playGeneration + CTS
        | 2. SMB: client.PrepareDirectPlay -> UNC                 | 2. 后台 ListDirectoryAsync(parentDir)
        |    WebDAV/FTP/SFTP: LocalStreamProxy.Register           | 3. 校验代际与当前路径未变:
        | 3. 查 RemotePlaybackStateStore(sourceId, remotePath)    |    - 挂载匹配外挂字幕 (命中已存名则 select)
        | 4. 注册运行时映射 runtimePath -> RemoteRuntimeEntry     |    - 若 playlist-count==1 且开启自动目录,
        | 5. loadfile(..., options: force-media-title,            |      补齐同目录队列并调整播放位置
        |      save-position-on-quit=no, start/aid/sid)           |
        +---------------------------------------------------------+
                                     |
                                     v
           MainForm.FileLoaded -> TryBuildRecentEntry -> mpvnet-remote://<sourceId>/<encodedPath>|<title>
           播放中节流 / 暂停 / Seek / 切集 / 关闭前 Flush / EOF -> RemotePlaybackStateStore (XML 原子写)
```

## Decisions

### Decision 1: 自定义逻辑 URI 格式与路径编码（`src/Remote/RemoteUri.cs`）
- **设计**：格式为 `mpvnet-remote://<sourceId>/<encodedPath>`，写入 `RecentFiles` 时沿用 `App.GetTitleAndPath` 的既有约定拼为 `mpvnet-remote://<sourceId>/<encodedPath>|<displayTitle>`。
  - `<sourceId>`：沿用 `RemoteSource.Id`（32 位 hex GUID，URL 安全）。
  - `<encodedPath>`：对 `RemoteSource.NormalizeUnixPath(path)` 按 `/` 切分后逐段执行 `Uri.EscapeDataString`，保证保留 `/` 层级可读性且彻底转义 `|`、`#`、`?`、`%` 与空格。
  - `displayTitle`：展示文件名（如 `movie.mkv`），若未来需区分同名源可在解析层通过 `sourceId` 回查展示名，不污染 URI 主体。
- **原因**：同时满足「无凭据」「跨重启稳定」「与 `App.GetTitleAndPath` 的 `|` 分隔零冲突」「可被 `CorePlayer.IsUrlOrPipePath` 识别为 URL（包含 `://`）」。
- **备选方案**：在 `AppSettings` 中新增独立 `LastRemotePlayback` 对象。已放弃——无法自然打通右键「最近文件」、命令面板和空窗空格键，且需额外维护与本地 `RecentFiles` 的时间排序。

### Decision 2: 应用层进度存储（`src/Remote/RemotePlaybackStateStore.cs`）
- **设计**：
  - 存储文件：`Core.ConfigFolder + "remote-playback-state.xml"`。
  - 数据模型：`RemotePlaybackStateCollection` -> `List<RemotePlaybackState>`，字段：`SourceId`、`RemotePath`（规范化）、`PositionSeconds`（`double`）、`Aid`（`string`，可空）、`Sid`（`string`，可空；支持 `"no"`）、`ExternalSubtitleName`（`string`，可空，仅记录文件名）、`LastUpdatedUtcTicks`（`long`）。
  - 复合键：`sourceId + "|" + normalizedRemotePath`（忽略大小写匹配）。
  - 写盘策略：复用 `RemoteSourceStore` 的 `lock + .tmp + File.Replace/File.Move` 原子写盘模式；超过上限（默认 200 条）时按 `LastUpdatedUtcTicks` 淘汰最旧条目。
  - 清除策略：自然播完（`MPV_EVENT_END_FILE` 原因为 `MPV_END_FILE_REASON_EOF`）时，将 `PositionSeconds` 置为 `0`（或移除进度字段，保留可选轨道选择或按需清空；推荐移除 `PositionSeconds`，保留 `Aid`/`Sid`/`ExternalSubtitleName` 或仅在未达到有效位置时忽略 `start`，并在重新观看时从 `00:00` 开始）。具体约定：EOF 时 `PositionSeconds = 0` 并立即落盘，避免下次从片尾重播。
- **原因**：零黑盒 hack、不依赖 mpv 内部 MD5 文件命名、不受用户 `watch-later-directory` 或 `ignore-path-in-watch-later-config` 影响。
- **备选方案**：
  1. 固定代理端口 + 固定 Token：已放弃——存在端口冲突风险并削弱本地代理访问隔离性。
  2. 退出时搬运 `watch_later/<oldMD5>` 并在重启时映射到 `<newMD5>`：已放弃——耦合 mpv 内部文件命名与退出落盘时序，维护成本高。

### Decision 3: SMB 播放前凭据预热接口（`RemoteModels.cs` / `SmbRemoteClient.cs`）
- **设计**：在 `IRemoteFileClient` 增加 `void PrepareDirectPlay(string path)`：
  - `WebDavRemoteClient` / `FtpRemoteClient` / `SftpRemoteClient`：空实现。
  - `SmbRemoteClient`：调用 `EnsureAuthenticated(GetShareRootUnc(path), false)`。
- **原因**：使 `RemotePlaybackService` 在 `PlayRemoteUri` 阶段无需强转或判断协议类型即可统一触发 SMB 认证预热；直接播放失败时异常被捕获并转为非阻塞 OSD 错误提示。
- **备选方案**：将 `WNetAddConnection2W` 改为持久化连接（`CONNECT_UPDATE_PROFILE`）。已放弃——会在用户 Windows 凭据与映射环境中产生全局副作用，且与 `remote-sources.xml` 加密托管模型冲突。

### Decision 4: 运行时路径映射与 `save-position-on-quit` 解耦（`RemotePlaybackService.cs`）
- **设计**：
  - 维护线程安全映射表 `RuntimeEntries`（`ConcurrentDictionary<string, RemoteRuntimeEntry>`，key 为标准化后的代理 URL 或托管 SMB UNC 路径），记录 `SourceId`、`RemotePath`、`DisplayName`、`SourceSnapshot`、`HasSavedSubtitleChoice`。
  - **两处路径登记**：
    - 从 `RemoteBrowserWindow` 播放目标及同目录兄弟项（无论代理协议还是 SMB）时，均登记到 `RuntimeEntries`。
    - 从 `PlayRemoteUri` 播放及后台异步补齐同目录兄弟项时，均登记到 `RuntimeEntries`。
  - **全局配置 vs per-file 抑制**：
    - 新增 `App.SavePositionOnQuit`（默认 `true`），在 `App.ProcessProperty`（以及 `CorePlayer.Init` 后读取 `mpv.conf` 覆盖结果）维护用户意图，避免在每条远程文件上注入 per-file `save-position-on-quit=no` 后再读 mpv 属性导致误判为禁用。
    - 远程文件调用 `loadfile` 时，per-file options 固定追加 `save-position-on-quit=no`（使用 `CultureInfo.InvariantCulture` 拼接 `start=<sec>`、`aid=<id>`、`sid=<id>` 及 `force-media-title=%<byteLen>%<title>`），仅抑制 mpv 写垃圾 `watch_later`，不影响应用层按 `App.SavePositionOnQuit` 保存进度。
    - 对于从已加载字幕中恢复外挂字幕的场景：若已保存 `ExternalSubtitleName` 非空，则在初始 `loadfile` 时不传失效的旧 `sid` 数字 ID，待后台异步加载外挂字幕时匹配同名项并以 `sub-add <url> select <title>` 激活；若无外挂字幕名但有保存的 `Sid`（如内嵌轨 ID 或 `"no"`），则在初始 `loadfile` 直接传入 `sid=<val>`。
    - 在 `CorePlayer.PreferSubtitleBySlang`（L977）增加 `RemotePlaybackService.HasSavedSubtitleChoice(path)` 短路判断，防止已恢复的字幕（包括 `"no"` 和待异步加载的外挂字幕）被 `slang` 自动偏好覆盖。
    - 保留 `PendingExternalSubtitleRestore` 保护标志，防止慢速列目录期间 1 秒采样定时器将尚未完成异步挂载的外挂字幕名覆写为空。
    - 将默认 `Shift+Q`（`input.conf.txt`）路由到 `Commands.QuitWatchLater()`：托管远程路径调用 `FlushActivePlaybackState(forceSave: true)` 后执行 `quit`，既保证 `save-position-on-quit = no` 下 `Shift+Q` 仍保存远程断点，又防止向 `watch_later/` 写入随机代理 URL 孤儿文件。
  - **状态落盘时机**：
    - 采集当前播放项快照（`time-pos`、`aid`、`sid`、当前选中字幕若为 external 则记其文件名 `title`）。注意只有当 `time-pos` 为有效非负有限数时更新 `PositionSeconds`（若小于小阈值如 1s 可按 0 或实际值保存，并在 `start` 注入时仅当 `PositionSeconds > 1.0` 时附加）。
    - 触发点：
      1. 播放中节流定时器（例如每 10 秒）仅在当前为托管远程路径时保存（可配合脏标志减少无效写盘）。
      2. 监听 `pause` 属性变化（暂停时立即保存）、`Seek` 事件、以及切集前（`StartFile` / `FileLoaded` 切换时先提交上一个活动项的状态）。
      3. `EndFile` 事件：若为 `MPV_END_FILE_REASON_EOF`，将对应项 `PositionSeconds` 清零落盘；若为 `STOP`/`QUIT`/`REDIRECT` 等非 EOF 原因，保留先前采集的有效进度。
      4. `MainForm.OnFormClosing`：在发送 `Core.CommandV("quit")` **之前**调用 `RemotePlaybackService.FlushActivePlaybackState()`，确保在 libmpv 销毁属性前读到准确的 `time-pos`/`aid`/`sid`。
      5. `Core.Shutdown` 兜底调用 `FlushActivePlaybackState()`（幂等，若已关闭或 `path` 为空则跳过）。

### Decision 5: 两阶段异步补齐与防竞态/防重（`RemotePlaybackService.cs` + `CorePlayer.Playlist.cs`）
- **设计**：
  - 每次非 `append` 的 `PlayRemoteUri` 递增 `long _playbackGeneration` 并取消上一个 `CancellationTokenSource`。
  - **阶段 1（同步/快速起播）**：查源 ->（SMB `PrepareDirectPlay` / 代理 `Register`）-> 查 `RemotePlaybackStateStore` -> 登记 `RuntimeEntries` -> `loadfile(..., "replace", "-1", options)`。整个阶段**不调用 `ListDirectoryAsync`**。
  - **阶段 2（后台异步补齐）**：以 `Task.Run` 执行 `client.ListDirectoryAsync(parentDir, ct)`，并通过 `FileLoaded` 异步屏障等待目标视频完成加载后再挂载外挂字幕与补齐队列（避免快速局域网列目录早于 `MPV_EVENT_FILE_LOADED` 返回导致字幕与队列丢失）。返回后核对：
    1. `!ct.IsCancellationRequested` 且 `gen == Volatile.Read(ref _playbackGeneration)`。
    2. 当前播放项仍匹配目标 `runtimePath`（防止用户在后台请求期间手动切到别的本地/远程文件）。
    3. 按 `App.Settings.RemoteAutoLoadSubtitles` 匹配外挂字幕：
       - 若已命中 `savedState.ExternalSubtitleName`（忽略大小写），以 `sub-add <subUrl/directPath> select <sub.Name>` 加载并选中；否则以 `auto` 加载（代理协议先注册 `LocalStreamProxy`，并同步更新 `PendingSubtitles` 供队列内再播使用）。
    4. 按 `App.Settings.RemoteAutoLoadFolder` 补齐同目录队列：仅当 `Core.GetPropertyInt("playlist-count") == 1` 且当前第 0 项仍为目标 `runtimePath` 时执行；按顺序追加同目录兄弟媒体（同时登记每个兄弟项到 `RuntimeEntries` 并注册其匹配字幕），最后用 `playlist-move 0 <index>` 把当前正在播放的项移动到它在目录排序中的真实位置。
  - **防重复**：在 `CorePlayer.LoadFolder()` 中若 `RemotePlaybackService.IsManagedRemotePath(path)` 为 `true`，直接返回，避免 SMB 场景下 `Core.LoadFolder()` 与阶段 2 并发重复追加队列。

### Decision 6: 最近播放全入口与删除源不顺延语义
- `MainForm.FileLoaded`（L1132）：改为调用 `RemotePlaybackService.TryBuildRecentEntry(path, out string recentEntry)`；若为托管远程路径则将 `mpvnet-remote://...|<title>` 传给 `App.AddRecentFile`，否则保持原有本地/普通 UNC 逻辑。
- `CorePlayer.LoadFiles`：在遍历输入项时，若 `RemoteUri.IsRemoteUri(file)` 为真，直接转发 `RemotePlaybackService.PlayRemoteUri(file, append: append || i > 0, isResume: false)`。由此自动覆盖：
  - 右键「最近文件」菜单（已调用 `Core.LoadFiles`）
  - 命令面板 `ShowRecent`（已调用 `Core.LoadFiles`）
- `ResumeLastPlayback.FindFirstValidRecent`：
  - 遍历 `App.GetRecentFilesSnapshot()`；
  - 若首条记录是 `mpvnet-remote://`：检查 `RemoteSourceStore` 中是否存在对应 `sourceId`；**若不存在，立即返回 `null`（不顺延下一条）**；若存在，返回该逻辑 URI 并由 `RemotePlaybackService.PlayRemoteUri(target, append: false, isResume: true)` 起播（不再依赖 `File.Exists`）。
  - 注意：`ResumeLastPlayback` 原先先 `loadfile` 再 `show-text "Resuming last playback"`，改为仅在 `PlayRemoteUri` 成功发起起播时提示 OSD。
- `Commands.PlayPause`（空窗按空格续播）：
  - 与 `ResumeLastPlayback` 复用逻辑：遇到 `mpvnet-remote://` 时调用 `RemotePlaybackService.PlayRemoteUri(path, append: false, isResume: false)`；若源已删除则给出非阻塞 OSD 提示并停止，不静默顺延。

## Risks / Trade-offs

- **[Risk] `MainForm.OnFormClosing` 与 `EndFile` 时序竞争（关闭窗口瞬间 `time-pos` 已失效或被误清零）** -> 在 `OnFormClosing` 向 libmpv 发送 `quit` 命令前同步执行 `FlushActivePlaybackState()`，且仅当 `EndFile` 原因确为 `MPV_END_FILE_REASON_EOF` 时才清零 `PositionSeconds`；`STOP`/`QUIT` 不覆盖有效进度。
- **[Risk] 用户在 `mpvnet` 退出时未触发 `MainForm.OnFormClosing`（如进程被 `q` 命令直接驱动退出或崩溃）** -> `Core.Shutdown` 兜底调用幂等的 `FlushActivePlaybackState()`，叠加播放中 10 秒节流与暂停/Seek 即时落盘，将进度丢失窗口压到最低。
- **[Risk] SMB 重启后 `PrepareDirectPlay` 可能短时阻塞（网络不可达时 Win32 超时）** -> `ResumeLastPlayback` 与 `PlayRemoteUri` 均在后台任务线程（`App.RunTask`）执行，不阻塞 WinForms UI 主线程；失败后仅 OSD 提示。
- **[Risk] 同目录文件数量较大导致阶段 2 异步补齐时，用户已切换字幕或已手动修改播放列表** -> 补齐队列前严格校验 `playlist-count == 1` 且 `playlist/0/filename` 等于目标 `runtimePath`；挂载字幕前核对 `playGeneration` 与当前 `path`。
- **[Risk] `mpv.conf` 显式配置了 `save-position-on-quit = no` 时，不应违背用户意图强行保存远程断点** -> 在 `App.SavePositionOnQuit` 解析 `mpv.conf` 中的 `save-position-on-quit` 值（默认 `true`），若用户显式关闭则跳过远程进度自动保存；同时通过 `Commands.QuitWatchLater()`（`Shift+Q`）调用 `FlushActivePlaybackState(forceSave: true)` 保留手动保存退出语义。
