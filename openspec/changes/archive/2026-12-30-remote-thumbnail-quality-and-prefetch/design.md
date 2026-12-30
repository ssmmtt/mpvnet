# Design

## Context

动机与问题背景见 [proposal.md](proposal.md)。当前实现现状如下：

- `src/Remote/RemoteThumbnailService.cs` 中的 `HeadlessMpvWorker` 已配置 `hr-seek=no`（关键帧寻址）与 `hwdec=no` + `MPV_RENDER_API_TYPE_SW`（纯 CPU 软渲染），视频仅在 `start=10%` 处抽 1 帧（若失败/超时则重建句柄回退 `start=0`），未对渲染像素做任何黑屏/过曝/纯色质检。
- `UpdateViewport` 目前仅把 `[firstIndex - buffer .. lastIndex + buffer]` 入队，并直接通过 `_heavyPendingJobs.RemoveAll(j => !desiredKeys.Contains(j.CacheKey))` 丢弃滑出视口的重任务，导致首屏完成后停止加载。

## Goals / Non-Goals

**Goals:**
- 在不改变正常视频抽帧速度（10% 一次命中零额外开销）的前提下，自动避开带四角水印的近纯黑、闪白过曝与纯色低反差坏帧。
- 同一次打开的 `libmpv` 句柄内完成关键帧 `seek` 重试，避免重复建连与重读容器索引。
- 对全协议（SMB / WebDAV / FTP / SFTP）开启静默整目录后台预取，播放视频期间持续工作，且滚动时可视区具备绝对插队优先级。
- 对超过 `MemoryCacheCapacity`（300）的超大目录限制 UI 位图强引用数量，避免内存暴涨。

**Non-Goals:**
- 不修改 `v4|` 缓存键格式（保留已有缓存，由用户手动按需清理）。
- 不启用 GPU 硬解（`hwdec=no`）：单帧缩略图瓶颈在网络 I/O 而非解码，且 D3D11 建会话与显存回拷耗时更长并可能干扰主播放器渲染。
- 不增加状态栏预取进度文字或新翻译词条。
- 不提升既有并发上限（SMB 可视/缓冲维持 2、离屏 Tier 2 收敛至 1，WebDAV/FTP/SFTP 保持 1）。

## Decisions

### 1. 中心 70% 区域帧质量评估（`EvaluateFrameQuality`）

**方案**：新增公共只读结构 `FrameQuality`（`MeanLuma`、`StdLuma`、`DynamicRange`、`DarkRatio`、`BrightRatio`、`MeanChroma`、`Score`、`IsBadFrame`）与静态方法 `EvaluateFrameQuality(byte[] bgraPixels, int width, int height, int stride)`：

- **裁边 15%**：当 `width >= 20 && height >= 20` 时，仅统计 `[15%..85%] × [15%..85%]` 中心主体区域，天然屏蔽四角静态水印文字（如网站 URL/台标）及电影上下黑边/左右黑边。
- **单遍直方图统计**：按 `Y = (299 * R + 587 * G + 114 * B) / 1000` 计算亮度并填充 256 桶直方图，同步累加 `sumY`、`sumY2`、暗像素数（`Y < 20`）、亮像素数（`Y > 235`）与色彩跨度（`maxRGB - minRGB`）。由直方图得出 `p05` 与 `p95`，计算 `DynamicRange = p95 - p05`、`StdLuma`。
- **坏帧判定条件**：
  ```text
  DarkRatio >= 0.88
  || (MeanLuma < 18 && DynamicRange < 35)
  || BrightRatio >= 0.82
  || (MeanLuma > 232 && DynamicRange < 45)
  || (StdLuma < 14 && DynamicRange < 38)
  ```
- **综合得分**：
  ```text
  darkPenalty   = DarkRatio   > 0.70 ? (DarkRatio   - 0.70) * 160.0 : 0.0
  brightPenalty = BrightRatio > 0.70 ? (BrightRatio - 0.70) * 160.0 : 0.0
  Score = StdLuma + 0.5 * DynamicRange + 0.25 * MeanChroma - darkPenalty - brightPenalty
  ```
- **理由**：相比整图方差，中心裁边 + P95–P05 动态范围不会因角落亮白水印误判黑屏为好帧，也不易误杀正常暗调夜景（夜景往往仍有局部高光与明显动态范围）。

### 2. 同句柄多点关键帧 `seek` 优选（`25%` → `45%` → `65%`）

**方案**：
- `RenderToBitmap` 直接在已渲染的 `pixels` 数组上调用 `EvaluateFrameQuality`（零额外内存拷贝）。
- 仅对视频条目（`!isAudio`）启用重试：
  1. 首帧 `start=10%`（限时 `HeadlessFirstAttemptSeconds = 12s`）。若 `!quality.IsBadFrame`，直接返回，零额外网络请求。
  2. 若判定为坏帧，记录 `bestBitmap = first.Bitmap` 与 `bestScore = first.Quality.Score`。
  3. 在**同一打开的 `_mpv` + `_renderCtx`** 内按 `{ 25, 45, 65 }` 顺序：
     - 若总剩余时间 `< 1.5s` 或已取消，立即终止并返回 `bestBitmap`。
     - 排空事件队列中残留事件（`while (mpv_wait_event(_mpv, 0))` 至 `MPV_EVENT_NONE`）。
     - 发送 `seek <pct> absolute-percent+keyframes`（遵守 `hr-seek=no` 仅跳关键帧）。
     - 在单次 `seek` 超时上限 `6s`（且不超过总超时 `HeadlessTimeoutSeconds = 25s`）内等待新的 `MPV_EVENT_PLAYBACK_RESTART`，随后检查 `mpv_render_context_update`（含 `PLAYBACK_RESTART` 后 150ms 宽限）并渲染打分。
     - 更新 `bestBitmap` / `bestScore`；若 `!quality.IsBadFrame`，立即提前返回该清晰帧。
     - 若遇到 `MPV_EVENT_END_FILE`、命令失败或 `seek` 超时，结束重试循环并返回 `bestBitmap`。
- 保留原逻辑：仅当 `start=10%` 完全未产出任何帧且允许重试时，才销毁重建句柄并回退 `start=0`（回退帧同样可走简短质检或直接返回）。

**理由与替代方案**：
- *为何不每次换时间点都重建 `libmpv` 句柄*：重建需重新 TCP/TLS 建连与解析 MP4 `moov` / MKV `Cues`，在公网 WebDAV/SFTP 上慢数倍；同句柄复用容器索引直接 Range `seek` 关键帧代价最小。

### 3. 两级优先级整目录静默后台预取与大目录内存保护

**方案**：
- 新增静态优先级计算方法：
  ```csharp
  public static void ComputePrefetchPriority(
      int index,
      int firstVisible,
      int lastVisible,
      int bufferStart,
      int bufferEnd,
      int totalCount,
      out int priorityTier,
      out int distanceOrder)
  ```
  - `Tier 0`（当前可视区 `firstVisible..lastVisible`）：`distanceOrder = index`。
  - `Tier 1`（邻近半屏 `bufferStart..bufferEnd` 且不在可视区）：`distanceOrder = index`。
  - `Tier 2`（其余全部离屏项）：
    - 位于下方（`index > lastVisible`）：`distanceOrder = index - lastVisible`（从紧邻可视区底部依次向下）；
    - 位于上方（`index < firstVisible`）：`distanceOrder = (totalCount - lastVisible) + (firstVisible - index)`（补齐完下方后由近及远向上）。
- `ThumbnailJob` 新增 `PriorityTier`、`DistanceOrder` 与 `BindUiOnComplete`（`priorityTier <= 1 || mediaCount <= MemoryCacheCapacity`）。
- 改造 `UpdateViewport`：
  - 扫描整个有序 `visibleItems` 列表计算 `mediaCount` 与每个未加载媒体的优先级。
  - **不再丢弃**离屏的 `_heavyPendingJobs`：仅剔除已不在当前 `visibleItems` 集合中的条目，对其余待办任务原地刷新 `PriorityTier` / `DistanceOrder` / `BindUiOnComplete`，并同时按 `(PriorityTier, DistanceOrder)` 重排 `_pendingJobs` 与 `_heavyPendingJobs`。
- 改造 `ProcessJobAsync`：
  - 当 `!job.BindUiOnComplete`（大目录 > 300 项的远端 Tier 2 条目）时：若磁盘缓存文件已存在（`File.Exists(GetDiskCachePath(...))`），直接跳过解码与 LRU 写入（防止无意义的磁盘读取与把首屏常用图挤出内存 LRU）；若尚未落盘则正常生成并落盘（写入内存 LRU 仅保留最近 300 张，不调用 `ApplyThumbnailToItem` 绑定到 UI 对象）。用户滚到该项时由 Tier 0 触发立即命中缓存呈现。

### 4. 大目录长时预取内存稳定性加固

**方案**（针对 600+ 视频目录长时预取实测发现的原生与托管内存增长问题）：
- **精简 `HeadlessMpvWorker` 与 `mpv_terminate_destroy`**：关闭 6 个内置 Lua 脚本（`load-stats-overlay/console/select/auto-profiles/commands/positioning=no`），限制单线程软解与最小缓冲（`vd-lavc-threads=1`、`cache=no`、`demuxer-max-bytes=2MiB`、`demuxer-max-back-bytes=256KiB`、`demuxer-readahead-secs=0.5`），复用渲染像素缓冲 `_renderBuffer`，并在初始化失败及销毁路径改用 `mpv_terminate_destroy`。
- **有界 worker 复用池与故障隔离**：池上限为 `MpvConcurrencySmb`（2），单文件结束后通过 `stop` + 等待 `MPV_EVENT_END_FILE` + 清空 `mpv_render_context_update` 标志位彻底复位再归还；空闲 10 秒自动销毁，`CancelSession` / `Dispose` 立即销毁；凡取消、超时、命令失败或 `MPV_EVENT_SHUTDOWN` 标记 `IsFaulted = true` 的句柄绝不回池。
- **脱离 WPF `MemoryStream` / `TransformedBitmap` 的 LOH 固定**：新增 `DetachBitmapSource` 与 `DecodeImageStream`，将 `DecodeImageBytes`、`ResizeBitmapIfNeeded`、`TryLoadFromDiskCache` 与 `LoadAndDecodeImageAsync` 统一转为独立像素缓冲的冻结 `BitmapSource`，SMB 直读改走 `FileStream`，非 SMB 流式读取不再调用 `ms.ToArray()`。
- **`LocalStreamProxy` 缩略图条目回收**：新增 `UnregisterThumbnailUrl(string url)` 并在 `CancelThumbnailStreams()` 中清除所有 `IsThumbnail` 条目（不影响播放条目）；`ExtractViaHeadlessMpvAsync` 的 `finally` 在复位/归还 worker 前注销对应 URL。
- **SMB 离屏 Tier 2 并发收敛**：`PumpHeavyQueueLoop` 在出队前 peek 队首优先级，仅 Tier 0/1 使用并发 `2`，离屏后台 Tier 2 降为并发 `1` 以控制常驻解码器内存。

## Risks / Trade-offs

- **[命中坏帧的视频多 1~3 次关键帧 `seek`]** → 仅影响 10% 确为黑屏/闪白/纯色的视频，单次 `seek` 限时 6s、总限时 25s；90% 以上正常视频保持零额外开销。
- **[公网 WebDAV/SFTP 播放时后台预取占 1 条流]** → 用户已明确确认全协议开启且播放时继续；维持 `MpvConcurrencyRemote = 1` 限制带宽占用，且切目录/切源/切回列表/关窗时立即取消。
- **[已有黑/白屏 `v4|` 缓存不会自动重抽]** → 用户已明确选择保留旧缓存、不升键名，问题目录可通过工具栏「清除当前目录缩略图缓存」按需重刷。
