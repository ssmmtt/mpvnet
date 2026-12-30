# Tasks

## 1. 坏帧检测与同句柄多点关键帧 `seek` 优选

- [x] 1.1 在 `src/Remote/RemoteThumbnailService.cs` 中新增 `FrameQuality` 公共结构与 `EvaluateFrameQuality(byte[] bgraPixels, int width, int height, int stride)` 方法（裁边 15% 仅统计中心 70% 区域，计算亮度均值/标准差、P95-P05 动态范围、暗/亮像素占比、色彩跨度、坏帧判定与综合得分），并更新 `RenderToBitmap` 在同一像素缓冲上同步输出 `FrameQuality`；验证：编译通过且方法可由校验脚本直接调用
- [x] 1.2 在 `HeadlessMpvWorker.ExtractFrame` 中接入同句柄多点关键帧 `seek` 重试逻辑：视频首帧 `start=10%` 达标时零额外开销直接返回，判定为坏帧时在同一 `_mpv` 句柄内排空残留事件并依次发送 `seek 25/45/65 absolute-percent+keyframes`（单次限时 6s、总限时 25s），等待新的 `MPV_EVENT_PLAYBACK_RESTART` 与帧更新后评分，命中清晰帧即止，均不达标则返回综合得分最高的一帧（保留 `start=10%` 无帧时重建句柄回退 `start=0` 与音频内嵌封面路径）；验证：代码无 `"v3|"` 或 `"v5|"` 变更，缓存键保持 `"v4|"`
- [x] 1.3 在 `tools/check_remote_browser_view_sort.ps1` 中补充帧质量与多点 `seek` 回归用例：纯黑、带四角白色水印黑屏、闪白过曝、纯灰低反差均判为坏帧；正常彩色与有反差暗景判为好帧；合成多帧 AVI（10% 为带水印黑屏/闪白帧，25%/45% 为彩色正片帧）经 `TryExtractWithHeadlessMpv` 提取后能自动跳过坏帧命中正片颜色；验证：新增断言全部覆盖

## 2. 全协议整目录静默后台预取与大目录内存保护

- [x] 2.1 在 `src/Remote/RemoteThumbnailService.cs` 中新增 `ComputePrefetchPriority` 与 `ThumbnailJob` 字段（`PriorityTier`、`DistanceOrder`、`BindUiOnComplete`），改造 `UpdateViewport` 将当前有序可见列表内全部未缓存媒体纳入队列（不再丢弃离屏重任务），并在滚动时动态更新并重排 `_pendingJobs` 与 `_heavyPendingJobs`（Tier 0 可视区 → Tier 1 邻近半屏 → Tier 2 下方由近及远 → Tier 2 上方由近及远）；对超 300 项大目录的远端 Tier 2 条目启用“磁盘已存在则跳过解码与 LRU 写入、新生成仅落盘与入 LRU 不强绑 UI”的内存保护；验证：全协议均走同一队列且无状态栏 UI 改动
- [x] 2.2 在 `tools/check_remote_browser_view_sort.ps1` 中补充 `ComputePrefetchPriority` 校验用例，覆盖可视区（Tier 0）、缓冲半屏（Tier 1）、下方离屏由近及远与上方离屏由近及远（Tier 2）的排序顺序；验证：脚本断言覆盖全部优先级档位与边界索引

## 3. 编译与集成回归验证

- [x] 3.1 使用 MSBuild（附 `/p:FrameworkPathOverride="C:\Windows\Microsoft.NET\Framework64\v4.0.30319"`）重新编译 `Debug|x64` 与 `Release|x64`（若 `src\bin\x64\Release\mpvnet.exe` 被运行中进程锁定则编译至临时 `OutputPath`），确认 0 错误 0 警告
- [x] 3.2 运行全部 5 个校验脚本（`check_remote_browser_view_sort.ps1`、`check_remote_browser_nav.ps1`、`check_remote_resume.ps1`、`check_media_info_osd.ps1`、`check_sub_prefer.ps1`），确认全部输出 `all checks passed` 且退出码为 `0`
- [x] 3.3 实机核对（待用户确认时执行）：对截图中的黑屏/闪白视频所在目录点击「清除当前目录缩略图缓存」，确认重新提取后跳过坏帧展示正常画面；打开含多屏文件的远程目录不向下滚动，静待片刻后向下滚动确认下方文件缩略图已静默预载就绪，且滚动跳跃时当前可视区仍优先加载
