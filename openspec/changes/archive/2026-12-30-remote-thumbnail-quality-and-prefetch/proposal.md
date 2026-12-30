# Proposal

## Why

当前远程媒体库视频缩略图固定在 `start=10%` 处抽取单一关键帧，部分视频在该时间点恰好处于黑场转场、闪白过曝或纯色过渡画面（且常带有四角静态水印文字），导致生成的封面几乎纯黑或纯白、缺乏可用画面信息。同时，图标视图目前仅请求 `[可视区 ± 半屏]` 窗口内的缩略图并丢弃滑出视口的排队任务，当目录包含大量文件时，用户必须手动一路向下滚动才能触发后续媒体的封面加载，浏览体验较差。

## What Changes

- **坏帧检测与同句柄多点关键帧 `seek` 优选**：对无头 `libmpv` 软渲染出的视频缩略图裁去四周 15%（避开四角台标/网站水印与电影上下黑边），在中心 70% 主体区域执行纯 CPU 亮度、动态范围、暗亮像素占比与纯色低反差检测。默认 `start=10%` 达标时零额外开销直接采用；判定为坏帧时在**同一已打开的 `libmpv` 句柄内**依次执行关键帧 `seek` 至 `25%`、`45%`、`65%`（每次等待新的 `MPV_EVENT_PLAYBACK_RESTART` 避免旧帧残留），命中清晰画面立即返回，若均不达标则择优返回综合质量分最高的一帧。缓存键保持 `v4|` 不变，已有缓存保留，由用户按需通过「清除当前目录缩略图缓存」手动重刷。
- **全协议整目录静默后台预取与大目录内存保护**：将缩略图调度队列升级为两级优先级（优先级 0/1 为当前可视区及邻近半屏，滚动时即时插队；优先级 2 为当前有序可见列表中的其余全部媒体，按先下方后上方、由近及远顺序自动接力预取）。对 SMB、WebDAV、FTP 与 SFTP 全部协议开启，主播放器播放期间继续执行，全程完全静默（不改动状态栏）；超过 300 项的超大目录中，远端离屏条目仅预热磁盘缓存与内存 LRU，不在 UI 对象上强绑定全部位图，滚动到达时快速从缓存呈现。
- **补充自动化校验**：更新 `tools/check_remote_browser_view_sort.ps1`，增加帧质量评估（纯黑、带四角水印黑屏、闪白过曝、纯灰低反差与正常画面）、同句柄多点 `seek` 跳过坏帧抽取正片帧，以及整目录两级优先级排序与滚动插队测试。

## Capabilities

### New Capabilities

（无）

### Modified Capabilities

- `remote-browser-view-and-sorting`: 扩展「全协议按需加载媒体封面与缩略图及本地缓存」需求，增加视频缩略图中心主体区域坏帧过滤与同会话多点关键帧优选，以及全协议静默整目录后台预取（含大目录内存保护）。

## Impact

- **受影响文件**：
  - `src/Native/libmpv.cs`（导入 `mpv_terminate_destroy`）
  - `src/Remote/LocalStreamProxy.cs`（新增 `UnregisterThumbnailUrl` 与 `CancelThumbnailStreams` 清理已完成/已取消缩略图条目，保留播放条目）
  - `src/Remote/RemoteThumbnailService.cs`（坏帧检测、同句柄多点关键帧 `seek`、全协议整目录静默预取及大目录内存稳定性加固：精简 `libmpv` 参数、`mpv_terminate_destroy`、有界 worker 复用池与空闲销毁、`DetachBitmapSource` 脱离 LOH、SMB Tier 2 离屏并发收敛为 1）
  - `tools/check_remote_browser_view_sort.ps1`
- **兼容性与边界**：无 UI 改动、无新增翻译词条、无配置结构变化；保持 `v4|` 缓存键不变、不强制失效已有缓存；不提高既有并发上限（SMB 可视/缓冲保持 2、离屏 Tier 2 收敛为 1，WebDAV/FTP/SFTP 保持 1），继续采用 `hr-seek=no` 关键帧寻址与 `hwdec=no` 纯 CPU 软渲染以隔离主播放器 GPU 管线。
