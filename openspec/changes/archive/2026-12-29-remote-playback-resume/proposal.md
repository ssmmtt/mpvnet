# Proposal

## Why

当前通过远程媒体库播放文件后重启 mpv.net，无法自动续播上次观看的内容与进度：WebDAV / FTP / SFTP 走 `LocalStreamProxy` 进程内随机端口与随机 Token URL，既被排除在 `RecentFiles` 之外，也导致 mpv 原生 `watch_later`（按 URL MD5 命名）跨重启失效并遗留孤儿文件，同时外挂字幕与同目录队列仅保存在内存；SMB 虽使用稳定 UNC 路径，但认证依赖非持久化的 `WNetAddConnection2W(..., dwFlags: 0)`，重启或会话过期后直接加载会鉴权失败。

需要在不固定代理端口/Token、也不依赖 mpv `watch_later` MD5 文件搬运的前提下，为全部远程协议建立统一的逻辑标识、应用层进度持久化与两阶段续播链路。

## What Changes

- **统一远程媒体逻辑标识（覆盖 SMB / WebDAV / FTP / SFTP）**：从远程媒体库播放（含自动切集）时，`RecentFiles` 统一记录无凭据的稳定逻辑标识 `mpvnet-remote://<sourceId>/<encodedPath>|<displayTitle>`，路径段进行 URL 编码以避免 `|` 分隔符冲突；不改变直接从资源管理器打开的普通本地文件与普通 UNC 路径既有行为。
- **打通全部最近播放入口**：统一支持启动自动续播（`resume-last`）、右键「最近文件」菜单、命令面板 `ShowRecent` 以及空窗按空格续播（`PlayPause`）解析并播放 `mpvnet-remote://` 条目（右键与命令面板按住 `Ctrl` 仍支持追加播放）。
- **应用层播放进度与轨道持久化（不依赖 mpv `watch_later` MD5）**：按逻辑键 `(sourceId, remotePath)` 将播放位置 `PositionSeconds`、音轨 `Aid`、字幕轨 `Sid` 与外挂字幕文件名 `ExternalSubtitleName` 原子持久化至 `<ConfigFolder>/remote-playback-state.xml`；在暂停、切集、播放中定期节流及关闭/退出（含 `q`、`Shift+Q`）时落盘，自然播完（`EOF`）清除断点；同时对托管的远程文件抑制 mpv 写入无效的 `watch_later` 随机 URL 文件，并防止已恢复的字幕选择被 `slang` 自动偏好覆盖。
- **两阶段加载（先起播、后异步补齐）**：播放 `mpvnet-remote://` 时先立即起播目标视频（SMB 先重建凭据认证，WebDAV/FTP/SFTP 注册单文件代理流），不等待远端列目录；随后在后台绑定播放代际 token 异步拉取父目录，补齐同目录播放列表与匹配的外挂远程字幕（并在命中已保存的外挂字幕名时以 `select` 激活），避免旧任务串台或与 `Core.LoadFolder()` 重复追加。
- **删除源与离线容错策略**：
  - 当 `resume-last` 命中最新一条远程记录但其对应的 `sourceId` 已被删除时，直接终止本次自动续播并保持空闲状态，**不顺延**尝试 `RecentFiles` 中更早的历史记录。
  - 用户在「最近文件」菜单或命令面板手动点击已删源记录，或远端离线/超时/鉴权失败时，仅显示非阻塞 OSD 提示，不弹出阻塞窗口或导致崩溃。

### Non-Goals（不在本次范围内）

- 不改变直接从 Windows 资源管理器或命令行打开的普通本地文件与普通 UNC 网络路径的既有记录和续播行为。
- 不做多设备云同步，不修改 `remote-sources.xml` 的加密方案。
- 不引入固定代理端口或固定 Token。

## Capabilities

### New Capabilities

- `remote-playback-resume`: 统一的远程媒体库逻辑标识、最近播放全入口分发、应用层按 `(sourceId, remotePath)` 的进度与轨道持久化、SMB 认证预热、先起播后异步补齐同目录队列与外挂字幕，以及删除源/离线容错行为。

### Modified Capabilities

（无——项目当前尚无既有 specs。）

## Impact

- **新增模块**：`src/Remote/RemoteUri.cs`、`src/Remote/RemotePlaybackStateStore.cs`（需同步在 `src/mpv.net.csproj` 登记编译项）。
- **核心远程链路**：`src/Remote/RemoteModels.cs`、`src/Remote/Clients/SmbRemoteClient.cs`、`src/Remote/RemotePlaybackService.cs`。
- **播放器与入口集成**：`src/WinForms/MainForm.cs`、`src/Features/ResumeLastPlayback.cs`、`src/Core/CorePlayer.Playlist.cs`、`src/Core/CorePlayer.cs`、`src/Commands/Commands.cs`。
- **本地化与配置产物**：`src/Locale/zh/LC_MESSAGES/mpvnet.po`（新增 OSD 提示翻译）；运行时在 `<ConfigFolder>` 新增 `remote-playback-state.xml`（无敏感凭据、无新增第三方依赖）。
