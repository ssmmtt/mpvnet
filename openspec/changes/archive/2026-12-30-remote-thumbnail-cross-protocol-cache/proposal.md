# Proposal

## Why

当前远程媒体库缩略图缓存键为 `v3|<sourceId>|<normPath>|<size>|<ticks>`，强绑定连接 GUID、完整目录路径及 100 纳秒时间戳，导致用户通过 SMB、WebDAV、FTP/FTPS、SFTP 访问同一台主机（或不同路径前缀、不同 Host 地址）上的同一份文件时无法复用缩略图，不仅重复拉流抽帧，还成倍占用磁盘缓存空间。此外，SMB 目前优先走 Windows Shell（`ShellThumbnail`）取图，对 MP4 常返回内嵌封面或第 0 秒片头图，而 WebDAV/FTP/SFTP 使用无头 `libmpv` 抽取 `start=10%` 帧，造成跨协议同一文件缩略图画面不一致，且同剧集多集在 SMB 下容易全部显示同一张片头图。同时，当前磁盘缓存仅靠 2000 文件 / 100 MB 的写入时 FIFO 淘汰（读取命中不刷新访问时间），无 TTL 过期回收，应用内删除远程文件时不会同步清理对应缓存，且缺少手动清理入口，导致已删除文件及升级 `v4|` 后废弃的 `v3|` 缩略图长期残留。

## What Changes

- **升级缩略图缓存键为 `v4|` 跨协议共享指纹**：当条目具备有效文件名、精确字节大小（`size > 0`）与 UTC 修改时间时，按「统一小写文件名 + 精确字节大小 + UTC 修改时间截断至整数秒」生成跨协议共享缓存键（忽略连接 ID、主机地址与目录路径差异）；若命中同目录外部封面图（sidecar cover），一并纳入封面文件的「统一小写文件名 + 精确字节大小 + UTC 修改秒」，确保更换封面时自动失效；当条目或外部封面图缺少有效大小或修改时间时，自动回退为带 `sourceId` 与归一化完整路径的私有隔离键。
- **全协议统一无头 `libmpv` 媒体抽帧**：移除 SMB 优先走 Windows Shell（`ShellThumbnail.TryExtract`）的分支以及不再使用的 `src/Native/ShellThumbnail.cs`，SMB 与 WebDAV、FTP、SFTP 全部统一使用无头 `libmpv` 软渲染抽帧（视频优先 `start=10%` 并在失败或超时时回退 `start=0`，音频提取内嵌封面 `audio-display=embedded-first,start=0`）；SMB 继续通过直连 UNC 与更高并发（2 并发）执行，生成后落盘供慢速协议直接秒级复用。
- **残留缩略图清理与真 LRU / TTL 保留策略**：取消磁盘缓存文件数上限，将默认磁盘容量上限调整为 **500 MB**，新增默认 **365 天 TTL** 过期自动回收；命中磁盘缓存时以 24 小时节流刷新文件修改时间实现真 LRU；后台清理同时回收异常退出残留的超时 `*.tmp` 临时文件，并在首次进入浏览会话与写入新图（5 分钟节流）时异步触发。
- **应用内删除文件实时清理缓存**：在远程媒体库中删除远程文件成功后，立即移除对应条目的内存缓存、负缓存与磁盘 `.jpg`；若删除的是同目录外部封面图，同步失效受影响兄弟媒体的旧封面缓存并触发重刷。
- **工具栏视图下拉菜单新增两项手动清理入口（不放入空白处右键菜单）**：在远程媒体库工具栏视图下拉菜单（`ViewMenu`）分隔线下方新增「清除当前目录缩略图缓存」（直接执行并重刷当前图标视图）与「清除全部缩略图缓存...」（弹出确认对话框展示当前缓存文件数量与占用大小，确认后异步清空整个缓存目录并重刷当前视图），补充简体中文翻译。
- **更新自动化校验脚本**：更新 `tools/check_remote_browser_view_sort.ps1`，移除 `ShellThumbnail` 冒烟校验，新增跨协议缓存复用、大小写归一化、SMB 100 纳秒与 WebDAV/SFTP 整秒对齐、外部封面变更失效、缺失元数据私有键回退，以及 24 小时 LRU 刷新、365 天 TTL、500 MB 无文件数上限淘汰、超时 `.tmp` 清理、删除联动失效、统计/全清和中文词条检查。

## Capabilities

### New Capabilities

（无）

### Modified Capabilities

- `remote-browser-view-and-sorting`: 修改「全协议按需加载媒体封面与缩略图及本地缓存」需求，涵盖全协议统一无头 `libmpv` 抽帧、跨协议共享指纹缓存键、真 LRU + 365 天 TTL + 500 MB（无文件数上限）磁盘清理、应用内删除联动清理，以及工具栏视图下拉菜单的两项手动清缓存入口（不在空白处右键菜单展示）。

## Impact

- **受影响文件**：
  - `src/Remote/RemoteThumbnailService.cs`
  - `src/Native/ShellThumbnail.cs`（删除）
  - `src/mpv.net.csproj`（移除 `Native\ShellThumbnail.cs` 编译项）
  - `src/WPF/RemoteBrowserWindow.xaml`（仅更新工具栏 `ViewMenu`，不修改 `BlankAreaContextMenu`）
  - `src/WPF/RemoteBrowserWindow.xaml.cs`
  - `src/Locale/zh/LC_MESSAGES/mpvnet.po`
  - `tools/check_remote_browser_view_sort.ps1`
- **兼容性与迁移**：缓存键前缀由 `v3|` 升级为 `v4|`，旧 `v3|` 磁盘 `.jpg` 文件自然不再命中并由后台清理（365 天 TTL / 500 MB 真 LRU）或用户手动「清除全部缩略图缓存...」回收，无需额外迁移脚本；不修改 `Settings`、`remote-sources.xml` 或其他远程连接配置结构。
- **权衡说明**：SMB 首次未命中共享缓存时的提取耗时会从 Windows Shell 缓存读图转为无头 `libmpv` 定位 `start=10%` 抽帧，但一旦任意协议生成并落盘，其余所有协议再次浏览同一文件均可零网络开销直接秒开。
