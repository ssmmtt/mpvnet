# Design

## Context

动机与问题背景见 [proposal.md](proposal.md)。当前实现现状如下：

- `src/Remote/RemoteThumbnailService.cs` 使用 `v3|<sourceId>|<normPath>|<size>|<ticks>` 作为 SHA-256 缓存键原串，既强绑定连接 GUID 与完整路径，又保留 100 纳秒 `Ticks`。
- 各协议客户端提供的 `ModifiedTime` 精度与时区特性不同：
  - `SmbRemoteClient`（`FILETIME`）：UTC，100 纳秒精度（含亚秒小数）。
  - `WebDavRemoteClient`（HTTP `getlastmodified`）：UTC，整数秒精度。
  - `SftpRemoteClient`（SSH `LastWriteTimeUtc`）：UTC，整数秒精度。
  - `FtpRemoteClient`（`FluentFTP`）：`MLSD` 通常到秒，旧式 `LIST` 可能缺少秒数或不含时区。
- `RemoteThumbnailService.ProcessJobAsync` 当前对 SMB 媒体优先调用 `ShellThumbnail.TryExtract`，仅在其返回 `null` 时回退至无头 `libmpv`；WebDAV / FTP / SFTP 直接进入 `HeadlessMpvWorker` 抽取 `start=10%`（失败回退 `start=0`）或音频内嵌封面。
- `src/Native/ShellThumbnail.cs` 仅被 `RemoteThumbnailService.cs` 和 `tools/check_remote_browser_view_sort.ps1` 引用。
- 当前磁盘清理仅在写入新图时按 2000 文件 / 100 MB 执行 FIFO 淘汰（`TryLoadFromDiskCache` 不刷新访问时间），无 TTL 过期与 `*.tmp` 清理；`RemoteBrowserWindow.DeleteSelectedItemsAsync` 删除远程文件后仅更新内存列表视图项，未联动清理缓存；工具栏视图下拉菜单 `ViewMenu` 尚无手动清缓存入口。

## Goals / Non-Goals

**Goals:**
- 零配置实现 SMB、WebDAV、SFTP（及秒级 UTC FTP）之间基于内容元数据的内存与磁盘缩略图缓存复用。
- 文件名匹配统一小写以兼容 Windows / Linux 大小写差异，消除跨挂载前缀与不同 Host 地址的缓存割裂。
- 时间戳对齐至 UTC 整数秒，兼容 SMB 100 纳秒 `FILETIME` 与 WebDAV/SFTP 整数秒。
- 外部封面图（sidecar cover）参与缓存键计算，保证替换或删除封面后自动失效，且跨协议共享逻辑一致。
- 移除 SMB Windows Shell 缩略图分支及死代码 `ShellThumbnail.cs`，让全部协议通过无头 `libmpv` 产出完全一致的缩略图。
- 建立无文件数限制、500 MB 上限、365 天 TTL 的真 LRU 自动清理机制，并在应用内删除远程文件时实时失效对应缓存。
- 仅在工具栏视图下拉菜单（`ViewMenu`）提供「清除当前目录缩略图缓存」与「清除全部缩略图缓存...」两项手动入口。

**Non-Goals:**
- 不新增连接分组 UI 或修改 `remote-sources.xml` / `Settings` XML 结构。
- 不改变远程续播（`mpvnet-remote://` / `remote-playback-state.xml`）的标识规则。
- 不做旧 `v3|` 磁盘 `.jpg` 文件的批量迁移或启动时强制删除（交由后台 TTL / LRU 淘汰或用户手动清空）。
- 不改变并发策略（SMB 仍保持 `MpvConcurrencySmb = 2`、非 SMB 保持 `MpvConcurrencyRemote = 1`）。
- 不在空白区域右键菜单（`BlankAreaContextMenu`）中添加缩略图清理菜单项。
- 不引入目录路径到哈希键的额外外部索引文件/数据库。

## Decisions

### 1. 缓存键升级为 `v4|shared` 与 `v4|private` 双模式

**方案**：扩展 `RemoteThumbnailService.ComputeCacheKey` 签名（保留兼容 4 参数默认值的可选参数）：

```csharp
public static string ComputeCacheKey(
    string sourceId,
    string fullPath,
    long size,
    DateTime? modifiedTime,
    RemoteFileItem sidecarCover = null)
```

- `ExtractNormalizedFileName(string fullPath)`：先调用 `RemoteSource.NormalizeUnixPath(fullPath)`，取最后一个 `/` 后的文件名并执行 `Trim().ToLowerInvariant()`。
- `ToUtcUnixSeconds(DateTime? dt)`：为空时返回 `null`；否则转换为 `ToUniversalTime()` 并按 `(utc.Ticks - 621355968000000000L) / TimeSpan.TicksPerSecond` **向零截断为整数秒**（与 POSIX `tv_sec` 对齐，消除 SMB 100 纳秒小数差异）。
- **共享键条件**：
  - 媒体条目自身满足 `size > 0 && unixSec.HasValue && !string.IsNullOrEmpty(fileNameLower)`；
  - 若 `sidecarCover != null`，封面条目也须满足 `coverSize > 0 && coverSec.HasValue && !string.IsNullOrEmpty(coverNameLower)`。
- **原串格式**：
  - 共享键：`v4|shared|<fileNameLower>|<size>|<unixSec>`；若存在有效外部封面，追加 `|cover|<coverNameLower>|<coverSize>|<coverSec>`。
  - 私有回退键：`v4|private|<sourceId>|<normPath>|<size>|<unixSec ?? 0>`；若存在有效外部封面，追加 `|cover|<coverNormPath>|<coverSize>|<coverSec ?? 0>`。
- **调用点一致性**：`BeginSession`（`clearNegativeForDirectory` 分支）和 `UpdateViewport` 都必须在调用 `ComputeCacheKey` 前通过 `RemoteBrowserSortHelper.FindSidecarCover(item, coverLookup)` 计算 `sidecarCover`，确保内存缓存、磁盘缓存、在途去重及 `F5` 负缓存清理严格使用同一个键。

**理由与替代方案**：
- *对比「父目录/文件名 + 大小 + 秒」*：用户实际环境中不同协议挂载目录层数或目录名可能不同，只保留小写文件名匹配率更高；结合精确字节大小与 UTC 整数秒，不同媒体误碰撞的概率极低。
- *对比「手动主机分组配置」*：增加用户配置负担且未解决用户希望开箱即用跨协议复用的诉求。
- *为何纳入外部封面元数据*：同一视频若在同目录新增或替换 `folder.jpg` / `<stem>.jpg`，仅靠视频本身元数据无法使缓存失效。

### 2. 全协议统一无头 `libmpv` 抽帧并移除 `ShellThumbnail`

**方案**：
- 在 `RemoteThumbnailService.ProcessJobAsync` 的轻量队列阶段移除步骤 4（`job.Source.Protocol == RemoteProtocol.Smb` 调用 `ShellThumbnail.TryExtract`）。
- 轻量队列完成「1. 磁盘缓存 → 2. 外部封面直读 → 3. 图片直读」后，未命中的 SMB / WebDAV / FTP / SFTP 视频和音频统一通过 `EnqueueHeavyJob` 进入 `ExtractViaHeadlessMpvAsync`。
- SMB 继续走 `PrepareAndGetSmbUnc`（直连 UNC，不经过 `LocalStreamProxy`）并使用 `_mpvFastGate`（2 并发）；非 SMB 走 `LocalStreamProxy` 并使用 `_mpvSlowGate`（1 并发）。
- 删除 `src/Native/ShellThumbnail.cs` 并从 `src/mpv.net.csproj` 移除对应 `<Compile Include="Native\ShellThumbnail.cs" />`。

**理由与替代方案**：
- *为何不保留 SMB Windows Shell 作为可选开关*：用户已明确确认统一走无头 `libmpv`（`start=10%`），且移除 Shell 路径可彻底消除 MP4 片头同图与跨协议画面不一致问题，同时减少 STA 线程与 COM 互操作维护成本。

### 3. 磁盘缓存保留策略与真 LRU + TTL 清理

**方案**：
- 调整 `RemoteThumbnailService` 中的缓存保留常量（取消文件数硬上限）：
  - `MaxDiskCacheBytes = 500L * 1024 * 1024`（500 MB）
  - `MaxDiskCacheAgeDays = 365`（365 天）
  - `DiskTouchThrottleHours = 24`（命中磁盘缓存时，若 `(DateTime.UtcNow - LastWriteTimeUtc).TotalHours >= 24` 才执行 `File.SetLastWriteTimeUtc(path, DateTime.UtcNow)`，避免频繁写入文件系统元数据）
  - `StaleTempFileAgeHours = 1`（回收异常退出残留的超时 `*.tmp` 文件）
- `PruneDiskCache(string cacheDir, long maxBytes = MaxDiskCacheBytes, int maxAgeDays = MaxDiskCacheAgeDays)` 执行顺序：
  1. 扫描并删除 `LastWriteTimeUtc < DateTime.UtcNow.AddHours(-StaleTempFileAgeHours)` 的 `*.tmp` 临时文件；
  2. 扫描 `*.jpg`，先删除 `LastWriteTimeUtc < DateTime.UtcNow.AddDays(-maxAgeDays)` 的过期文件（同步覆盖外部已删文件、已删目录及旧 `v3|` 残留）；
  3. 对剩余 `*.jpg` 按 `LastWriteTimeUtc` 升序排列，若总字节数 `> maxBytes`，逐个淘汰最久未访问文件直至 `<= maxBytes`（不限制文件数量）。
- **触发时机**：除 `SaveToDiskCache` 后的 `SchedulePruneIfDue()`（5 分钟节流）外，在 `BeginSession` 首次执行时也调用 `SchedulePruneIfDue()` 在后台异步触发一次，确保用户长时间只命中缓存而不产生新图时也能正常执行 TTL 清理。

**理由与替代方案**：
- *为何不维护「目录 → 缓存哈希」索引库*：跨协议共享键已脱离目录路径，额外索引会引入并发锁竞争、文件损坏与跨协议对账复杂度，且仍无法感知未再打开的外部已删目录；真 LRU + 365 天 TTL + 500 MB 容量上限配合应用内实时删除与手动入口更简洁可靠。

### 4. 应用内删除远程文件的实时缓存失效

**方案**：
- 给 `LruMemoryCache` 补充 `Remove(string key)` 方法。
- 在 `RemoteThumbnailService` 新增 `InvalidateItems(RemoteSource source, IReadOnlyList<RemoteFileItem> targetItems, IReadOnlyList<RemoteFileItem> allDirectoryItemsBeforeDelete)`（及供当前目录手动清空复用的 `ClearDirectoryCache` 逻辑）：
  - 在 `RemoteBrowserWindow.DeleteSelectedItemsAsync` 调用 `RemoveDeletedFromView` **之前**，以删除前的 `_allCurrentItems` 构建 `coverLookup`；
  - 对每个已成功删除的非目录文件，移除其带 `sidecarCover` 与不带 `sidecarCover` 两种键对应的 `_memoryCache`、`_negativeCache`、`_sessionFailedKeys` 与磁盘 `<key>.jpg`；
  - 若已删除文件中包含图片（潜在外部封面图），扫描剩余 `_allCurrentItems` 中原本匹配到该被删封面的视频/音频项，清除它们绑定旧封面的缓存键、重置 `Thumbnail = null`，在 `RemoveDeletedFromView` / 图标视图刷新后自动重提自身缩略图；
  - 删除文件夹时不递归扫描远端，其子项残留由 365 天 TTL + 500 MB 真 LRU 自然回收。

### 5. 工具栏视图下拉菜单手动清缓存（仅 `ViewMenu`）

**方案**：
- 在 `src/WPF/RemoteBrowserWindow.xaml` 的工具栏 `ViewMenu` 末尾追加 `<Separator />` 及两项（明确**不改动** `BlankAreaContextMenu`）：
  - `ViewMenuClearDirThumbCache`（`Clear current folder thumbnail cache` / `清除当前目录缩略图缓存`）：无弹窗直接执行，清除当前 `_allCurrentItems` 对应的内存缓存、负缓存、`sessionFailedKeys` 与磁盘 `.jpg`，重置 `Thumbnail = null`，在状态栏提示清理计数并在图标视图下立即重启 `BeginSession` + `UpdateViewport` 重新加载；无活动源或目录加载/传输中禁用。
  - `ViewMenuClearAllThumbCache`（`Clear all thumbnail cache...` / `清除全部缩略图缓存...`）：通过 `RemoteThumbnailService.GetDiskCacheStats(DiskCacheDirectory)` 统计 `.jpg` 数量与总字节大小，弹出确认框（默认按钮 `MessageBoxResult.No`）展示当前数量与体积；确认后先取消当前缩略图会话、后台异步通过 `ClearAllCacheAsync`（内部后台调用 `ClearAllDiskCache`） 清空目录内全部 `*.jpg` 与 `*.tmp` 并清空 `_memoryCache` / `_negativeCache` / `_sessionFailedKeys`，重置当前条目 `Thumbnail = null`，状态栏提示结果并在图标视图下重启 `BeginSession` + `UpdateViewport`。
- 在 `src/Locale/zh/LC_MESSAGES/mpvnet.po` 中补充上述菜单项、确认弹窗及状态栏提示的简体中文词条。

## Risks / Trade-offs

- **[SMB 首次冷缓存变慢]** → 移除 Windows Shell 后，SMB 首次未命中缓存时需通过 `libmpv` 定位 `start=10%` 抽帧（约 0.5–2 秒/张，2 并发）。缓解：SMB 直连 UNC 且 2 并发仍显著快于公网 WebDAV/SFTP，生成后立即写入共享磁盘缓存，后续切换任意协议均为 0ms 瞬时命中。
- **[旧式 FTP `LIST` 时间戳不对齐]** → 部分 FTP 服务端仅返回分钟级或本地时区时间，可能无法命中 SMB/WebDAV/SFTP 的共享键。缓解：属于安全未命中降级（自动各自提取，绝不会显示错误缩略图）。
- **[理论哈希碰撞风险]** → 仅当两个完全不同的文件同时拥有相同小写文件名、精确到字节的相同大小以及相同的 UTC 修改秒时才可能复用同一图。缓解：真实媒体库中几乎不可能发生；且 `size <= 0` 或无 `ModifiedTime` 的异常条目一律回退 `v4|private` 私有键。
- **[旧 `v3|` 磁盘缓存残留与 365 天周期较长]** → 升级后旧 `v3|` `.jpg` 不再命中，在未满 500 MB 前最长保留 365 天。缓解：提供工具栏「清除全部缩略图缓存...」供用户随时一键释放全部旧缓存。
- **[删除共享文件时影响同主机其他连接复用]** → 应用内删除某协议文件时会移除对应共享键缓存。缓解：同一主机下该文件确实已被删除；若另一台不同主机恰好存在同名同大小同秒文件，下次浏览时自动安全重建。
