# Tasks

## 1. 跨协议缩略图缓存键改造

- [x] 1.1 在 `src/Remote/RemoteThumbnailService.cs` 中新增 `ExtractNormalizedFileName` 与 `ToUtcUnixSeconds` 辅助方法（基于 `RemoteSource.NormalizeUnixPath` 提取小写文件名、将 UTC `Ticks` 向零截断至整数秒），并将 `ComputeCacheKey` 升级为 `v4|shared`（`小写文件名|精确字节大小|UTC秒` + 可选外部封面元数据）与 `v4|private`（缺失有效大小或时间时回退 `sourceId|normPath`），同时更新 `BeginSession` 与 `UpdateViewport` 调用点以在计算缓存键前先解析 `sidecarCover`；验证：源码中不再包含 `"v3|"` 前缀，且 `BeginSession` 与 `UpdateViewport` 均传入 `sidecarCover`
- [x] 1.2 更新 `tools/check_remote_browser_view_sort.ps1` 中的缓存键校验用例，覆盖跨协议/跨 `sourceId`/跨目录前缀共享命中、文件名大小写归一化、SMB 100 纳秒时间戳与 WebDAV/SFTP 整数秒对齐、文件大小或修改秒变化失效、外部封面变化失效，以及 `size <= 0` 或 `ModifiedTime == null` 时安全回退为私有键；验证：脚本断言逻辑覆盖全部新增场景

## 2. 全协议统一无头 `libmpv` 抽帧与清理 Windows Shell 路径

- [x] 2.1 在 `src/Remote/RemoteThumbnailService.cs` 的 `ProcessJobAsync` 中移除 SMB 优先调用 `ShellThumbnail.TryExtract` 的分支，使 SMB、WebDAV、FTP 与 SFTP 全部未命中缓存及外部封面的音视频统一进入 `EnqueueHeavyJob` / `ExtractViaHeadlessMpvAsync`（SMB 继续走直连 UNC 与 2 并发）；验证：全仓检索 `ShellThumbnail` 无代码引用残留
- [x] 2.2 删除 `src/Native/ShellThumbnail.cs`，从 `src/mpv.net.csproj` 移除 `<Compile Include="Native\ShellThumbnail.cs" />`，并同步移除 `tools/check_remote_browser_view_sort.ps1` 中的 `ShellThumbnail.TryExtract` 冒烟校验；验证：`src/Native/ShellThumbnail.cs` 不存在且 `src/mpv.net.csproj` 无对应项

## 3. 残留缩略图清理策略与工具栏手动清理入口

- [x] 3.1 升级 `src/Remote/RemoteThumbnailService.cs` 的磁盘缓存保留与清理能力：为 `LruMemoryCache` 新增 `Remove(string key)`；在 `TryLoadFromDiskCache` 中以 24 小时节流刷新命中文件的 `LastWriteTimeUtc` 实现真 LRU；将默认限制改为 `MaxDiskCacheBytes = 500 MB`、`MaxDiskCacheAgeDays = 365`、取消文件数上限并回收超时 `*.tmp`（> 1 小时）；在 `BeginSession` 首次执行时异步触发 `SchedulePruneIfDue()`；新增 `InvalidateItems`、`GetDiskCacheStats`、`ClearAllDiskCache` 与 `ClearAllCacheAsync`；验证：编译通过且方法签名覆盖单删、外部封面联动、统计与全清
- [x] 3.2 接入 `src/WPF/RemoteBrowserWindow.xaml`、`src/WPF/RemoteBrowserWindow.xaml.cs` 与 `src/Locale/zh/LC_MESSAGES/mpvnet.po`：在 `DeleteSelectedItemsAsync` 调用 `RemoveDeletedFromView` 前调用 `InvalidateItems` 并重置受删除封面影响兄弟媒体的 `Thumbnail`；仅在工具栏视图下拉菜单 `ViewMenu`（不改动 `BlankAreaContextMenu`）新增「清除当前目录缩略图缓存」与「清除全部缩略图缓存...」（含显示数量/大小的确认框与状态栏反馈）；补齐全部简体中文词条；验证：`RemoteBrowserWindow.xaml` 中仅 `ViewMenu` 包含新菜单项，`BlankAreaContextMenu` 无新增项，且 `mpvnet.po` 含全部新词条
- [x] 3.3 在 `tools/check_remote_browser_view_sort.ps1` 中补充清理策略校验用例：24 小时节流刷新 `LastWriteTimeUtc`、365 天 TTL 过期删除、无文件数上限且超容量上限按真 LRU 淘汰、超时 `.tmp` 清理、`InvalidateItems` 单删及外部封面联动失效、`GetDiskCacheStats` 与清空缓存，以及 `mpvnet.po` 新词条检查；验证：脚本断言覆盖全部新增清理场景

## 4. 编译与集成回归验证

- [x] 4.1 使用 MSBuild（附 `/p:FrameworkPathOverride="C:\Windows\Microsoft.NET\Framework64\v4.0.30319"`）重新编译 `Debug|x64` 与 `Release|x64`（若 `src\bin\x64\Release\mpvnet.exe` 被运行中进程锁定则编译至临时 `OutputPath`），确认 0 错误 0 警告
- [x] 4.2 运行全部 5 个校验脚本（`check_remote_browser_view_sort.ps1`、`check_remote_browser_nav.ps1`、`check_remote_resume.ps1`、`check_media_info_osd.ps1`、`check_sub_prefer.ps1`），确认全部输出 `all checks passed` 且退出码为 `0`
- [x] 4.3 实机核对（待用户确认时执行）：清空缓存后先在 SMB 打开目录生成 `start=10%` 缩略图，再切换到同一主机的 WebDAV / SFTP 目录确认画面完全一致且秒级命中缓存；验证工具栏视图下拉菜单中的「清除当前目录缩略图缓存」与「清除全部缩略图缓存...」交互正常且空白处右键菜单未新增这两项；在远程媒体库内删除测试文件后确认对应 `.jpg` 缓存已同步清除
