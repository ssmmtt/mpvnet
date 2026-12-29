# Tasks

## 1. 远程标识、进度存储与 SMB 鉴权基础

- [x] 1.1 新增 `src/Remote/RemoteUri.cs` 实现 `mpvnet-remote://<sourceId>/<encodedPath>` 的构造、解析、逐段 URL 编码/解码与 `RecentFiles` 展示条目格式化（兼容 `App.GetTitleAndPath` 的 `|` 分隔），并同步在 `src/mpv.net.csproj` 注册编译项；通过单元测试/校验脚本验证含 `|`、空格、中文、`%`、`#` 的路径往返一致且无凭据泄露。
- [x] 1.2 新增 `src/Remote/RemotePlaybackStateStore.cs` 实现 `<ConfigFolder>/remote-playback-state.xml` 的线程安全 XML 原子读写（复用 `RemoteSourceStore` 的 `.tmp` + `File.Replace`/`File.Move` 模式）、按 `(SourceId, NormalizedRemotePath)` 存取、EOF 清零断点与 LRU 上限淘汰（默认 200 条），并同步在 `src/mpv.net.csproj` 注册编译项；通过校验脚本验证保存/读取/EOF 清零/上限淘汰与损坏文件容错。
- [x] 1.3 在 `src/Remote/RemoteModels.cs` 的 `IRemoteFileClient` 增加 `PrepareDirectPlay(string path)` 方法，在 `SmbRemoteClient.cs` 调用 `EnsureAuthenticated(GetShareRootUnc(path), false)`，在 `WebDavRemoteClient.cs`、`FtpRemoteClient.cs`、`SftpRemoteClient.cs` 提供空实现；验证工程可通过编译且 SMB 播放前鉴权接口可正常调用。

## 2. 统一远程播放编排、两阶段加载与状态落盘

- [x] 2.1 在 `src/Remote/RemotePlaybackService.cs` 建立线程安全运行时路径映射表 `RuntimeEntries`（同时覆盖代理 URL 与远程库发起的 SMB UNC 路径），以及 `TryBuildRecentEntry`、`IsManagedRemotePath`、`HasSavedSubtitleChoice` 辅助方法；验证 `PlayItem` 与同目录兄弟项均正确登记映射且外部普通 UNC 路径不被误识别为托管路径。
- [x] 2.2 在 `src/Remote/RemotePlaybackService.cs` 实现统一的 `PlayRemoteUri(string remoteUri, bool append, bool isResume)` 并重构 `PlayItem` 共用两阶段加载链路：阶段 1 先按 `sourceId` 查源并立即执行 SMB `PrepareDirectPlay` 或代理 `Register`，注入 `force-media-title`、`save-position-on-quit=no` 及基于 `RemotePlaybackStateStore` 的 `start`/`aid`/`sid`（使用 `CultureInfo.InvariantCulture`，有 `ExternalSubtitleName` 时不传旧数字 `sid`）直接起播；源不存在或远端失败时仅输出非阻塞 OSD 提示。验证 `PlayRemoteUri` 不等待 `ListDirectoryAsync` 即发起 `loadfile`。
- [x] 2.3 在 `src/Remote/RemotePlaybackService.cs` 实现阶段 2 后台异步补齐：绑定递增播放代际 token 与 `CancellationTokenSource` 异步调用 `ListDirectoryAsync(parentDir, ct)`，返回后校验代际与当前路径未切换；按 `App.Settings.RemoteAutoLoadSubtitles` 挂载匹配外挂字幕（命中已保存 `ExternalSubtitleName` 时以 `select` 激活），按 `App.Settings.RemoteAutoLoadFolder` 在 `playlist-count == 1` 时补齐同目录队列、登记兄弟项映射并校正播放顺序。验证快速切集场景下过期结果不会污染新文件或播放列表。
- [x] 2.4 在 `src/Remote/RemotePlaybackService.cs` 实现播放状态采集与落盘（结合 `App.SavePositionOnQuit` 全局配置意图）：支持 10 秒播放节流、暂停变化、`Seek`、切集前提交、`EndFile` 仅在 `EOF` 时清零 `PositionSeconds`，以及幂等的 `FlushActivePlaybackState()` 供关闭/退出前同步落盘；验证不会因 `save-position-on-quit=no` per-file 抑制选项而误关应用层保存。

## 3. 播放器入口、配置与本地化集成

- [x] 3.1 在 `src/App/App.cs` 与 `src/Core/CorePlayer.cs` 维护全局用户配置 `App.SavePositionOnQuit`（默认 `true`，尊重 `mpv.conf` 显式配置为 `no`），并在 `CorePlayer.PreferSubtitleBySlang` 增加 `RemotePlaybackService.HasSavedSubtitleChoice(path)` 短路判断，防止已恢复的字幕（含 `sid=no` 与待异步加载外挂字幕）被 `slang` 自动偏好覆盖。
- [x] 3.2 更新 `src/WinForms/MainForm.cs`：`FileLoaded` 改用 `RemotePlaybackService.TryBuildRecentEntry` 将托管远程路径写入 `mpvnet-remote://...|<title>`；`OnFormClosing` 在发送 `Core.CommandV("quit")` 前同步调用 `RemotePlaybackService.FlushActivePlaybackState()`；确保 `Core.Shutdown` 兜底调用幂等落盘。
- [x] 3.3 更新 `src/Core/CorePlayer.Playlist.cs`：`LoadFiles` 识别 `RemoteUri.IsRemoteUri` 并转发至 `RemotePlaybackService.PlayRemoteUri`（覆盖右键「最近文件」与命令面板 `ShowRecent`，保留按住 `Ctrl` 追加语义）；`LoadFolder` 在 `RemotePlaybackService.IsManagedRemotePath(path)` 为 `true` 时直接跳过，避免 SMB 重复追加队列。
- [x] 3.4 更新 `src/Features/ResumeLastPlayback.cs` 与 `src/Commands/Commands.cs`：`ResumeLastPlayback.FindFirstValidRecent` 遇到 `mpvnet-remote://` 且 `sourceId` 已删除时立即返回 `null`（不顺延下一条），有效时通过 `PlayRemoteUri` 起播并仅在成功时提示 OSD；`Commands.PlayPause` 空窗按空格续播统一支持 `mpvnet-remote://`（源已删除时仅 OSD 提示且不静默顺延）。通过校验脚本验证删源不顺延规则。
- [x] 3.5 在 `src/Locale/zh/LC_MESSAGES/mpvnet.po` 补齐本次新增 OSD 提示文本（如远程源不存在、远程续播失败/超时等）的简体中文翻译，确保与 `I18n._(...)` 调用一致。

## 4. 构建与端到端验证

- [x] 4.1 使用 MSBuild 编译 `src/mpv.net.csproj`（Release 或 Debug）验证无编译错误与新增警告，并执行 `tools/` 下全部自动化校验脚本（含本次新增校验脚本 `tools/check_remote_resume.ps1`）确认全部通过。
- [x] 4.2 端到端验证以下场景并记录结果：
  - WebDAV/FTP/SFTP 与 SMB 播放后重启软件，`resume-last` 自动续播目标文件、进度、音轨与字幕（含外挂字幕与 `sid=no`），且 `watch_later/` 下无随机代理 URL 孤儿文件；
  - 后台异步补齐同目录队列与外挂字幕正常且 SMB 无重复队列条目；
  - 右键「最近文件」、命令面板 `ShowRecent`（含 `Ctrl` 追加）、空窗按空格 `PlayPause` 均能播放远程记录，且直接打开的普通 UNC 路径未被改写；
  - 删除最近播放对应的远程源后重启软件，`resume-last` 保持空闲不顺延旧记录；手动点击已删源记录或断开网络时仅出现非阻塞 OSD 提示；
  - 自然播完（`EOF`）后重新打开同一远程文件从头播放。
