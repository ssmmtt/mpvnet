# Design

## Context

动机与范围见 [proposal.md](proposal.md)，行为契约见 [specs/remote-browser-view-and-sorting/spec.md](specs/remote-browser-view-and-sorting/spec.md)。当前代码基线关键事实如下：

- `src/mpv.net.csproj` 为非 SDK 风格 `.NET Framework 4.8` / `C# 7.3` / `x64` 项目，所有新增 `.cs` 文件必须显式添加到 `<Compile Include="..." />`。
- `src/WPF/RemoteBrowserWindow.xaml` 与 `src/WPF/RemoteBrowserWindow.xaml.cs` 目前仅包含一个绑定 `_visibleItems`（`ObservableCollection<RemoteFileItem>`）的 `ListView`（`FilesListView`），列头为 `Name`、`Type`、`Size`、`Modified`；排序状态 `_sortColumn = "Name"`、`_sortAscending = true` 仅驻留内存，无方向箭头，且硬编码文件夹始终在前。
- `src/App/Settings.cs` 的 `AppSettings`（XML 序列化至 `<ConfigFolder>/settings.xml`）当前仅在 `App.Core_Shutdown` 调用 `SettingsManager.Save(Settings)`，窗口内偏好变动若未在退出主程序前落盘可能丢失。
- `src/bin/libmpv-2.dll`（x64）已导出 `mpv_render_context_create`、`mpv_render_context_update`、`mpv_render_context_render`、`mpv_render_context_free`，包含 `render_sw`（`MPV_RENDER_API_TYPE_SW = "sw"`）与 `attached-pic` 支持；仓库未自带 `ffmpeg.exe`，且 `vo_image` 未编译进该 DLL。
- `LocalStreamProxy`（`src/Remote/LocalStreamProxy.cs`）已提供面向 WebDAV / FTP / SFTP 的 loopback HTTP/1.1 Byte-Range（`206 Partial Content`）流代理；四个 `IRemoteFileClient` 实现（SMB / WebDAV / FTP / SFTP）均已支持 `OpenReadAsync(path, offset, length, ct)`。
- `openspec/specs/remote-browser-navigation/spec.md` 已确立目录加载代际隔离与取消状态隔离规范，缩略图异步管线必须遵循同样的代际防串台原则。

## Goals / Non-Goals

**Goals:**
- 在不引入任何第三方 NuGet 依赖或 `ffmpeg.exe` 的前提下，为 SMB、WebDAV、FTP、SFTP 全协议提供按需可见区封面/缩略图提取与持久化缓存。
- 实现真正的虚拟化图标网格（像素滚动、容器回收、可见区间回调、键盘方向键滚动定位），与现有 `ListView` 共享数据源及完整操作交互。
- 将排序、视图模式、上次图标尺寸与「文件夹在前」抽离为纯净可测模块并通过 `App.SaveSettingsSafe()` 安全持久化。
- 严格保护主播放器与远程服务器：无头 `libmpv` 独立运行、按协议限流并发、切视图/切目录/关窗立即取消。

**Non-Goals:**
- 不递归扫描远端文件夹生成文件夹拼接封面。
- 不固定 `LocalStreamProxy` 端口或 Token，不复用或修改主播放器的 `Core.Handle`。
- 不在列表中预加载或解码缩略图（仅图标视图触发抓取）。

## Architecture Overview

```text
                       RemoteBrowserWindow (WPF)
      +--------------------------+--------------------------+
      |   FilesListView          |   FilesIconListBox       |
      |   (GridView + 排序箭头)   |   (VirtualizingWrapPanel)|
      +--------------------------+--------------------------+
                     |    共享 _visibleItems    |
                     v                          v
          RemoteBrowserSortHelper      VisibleRangeChanged(first, last)
          (Name/Modified/Size/Type     (仅图标视图调度可见区条目)
           Asc/Desc + FoldersFirst)             |
                     |                          v
                     v                 RemoteThumbnailService
          AppSettings + SaveSettingsSafe   (代际 CTS + 优先级队列)
          (<ConfigFolder>/settings.xml)         |
                                +---------------+---------------+
                                | 1. 内存 LRU (300 条冻结图)      |
                                | 2. 磁盘缓存 (remote-thumbs/)   |
                                | 3. 同名/目录封面图直读解码      |
                                | 4. 图片文件限幅直读解码         |
                                | 5. SMB: ShellThumbnail (STA)  |
                                | 6. 全协议: Headless libmpv SW  |
                                +-------------------------------+
                                  | SMB: UNC   | WebDAV/FTP/SFTP: LocalStreamProxy
```

## Decisions

### Decision 1: 视图模式枚举与自研虚拟化网格面板（`src/WPF/VirtualizingWrapPanel.cs`）
- **设计**：
  - 定义枚举 `RemoteBrowserViewMode { Details, MediumIcons, LargeIcons, ExtraLargeIcons }`：
    - `MediumIcons`：卡片 `128×126`，预览框 `108×74`
    - `LargeIcons`：卡片 `176×166`，预览框 `156×108`
    - `ExtraLargeIcons`：卡片 `240×216`，预览框 `220×152`
  - 实现 `VirtualizingWrapPanel : VirtualizingPanel, IScrollInfo`，搭配 `ScrollViewer.CanContentScroll="True"` 实现基于像素的垂直滚动、`InternalChildren` 回收（`CleanUpItems`）、键盘导航所需的 `BringIndexIntoView(int index)`，以及向窗口报告可见索引区间的 `VisibleRangeChanged` 事件/回调。
  - **WPF 坑点规避**：在 `MeasureOverride` 中访问 `ItemContainerGenerator` 之前**必须先访问一次 `InternalChildren`**，确保 `ItemContainerGenerator.GetItemContainerGeneratorForPanel(this)` 不返回 `null`；同时安全处理 `OnItemsChanged` 的 `Reset` / `Remove` / `Add` / `Move` 动作。
  - `FilesIconListBox` 与 `FilesListView` 绑定同一个 `_visibleItems` 集合，窗口侧通过共享辅助方法（`GetActiveSelector`、`GetSelectedFileItems`、`GetPrimarySelectedItem`、`SyncSelectionOnViewSwitch`）统一处理选区同步、双击/回车播放、`Ctrl` 追加、右键菜单、下载/删除与快捷键，确保双视图交互完全一致且自动加载同目录播放列表的顺序严格遵循当前排序。
  - 缩略图展示容器使用深色微透圆角底框 + `Stretch="Uniform"`，避免横屏视频帧（16:9）、竖版电影海报（2:3）与方形专辑封面（1:1）被裁剪或拉伸变形；无缩略图时按条目类型展示适配 `Theme.Current` 的矢量 `Path` 占位图标（文件夹、视频、音频、图片、字幕、通用文件），并在角部叠加扩展名小徽章、正在播放状态高亮边框与 `▶` 徽章；完整元数据悬浮 Tooltip 显式锚定在卡片底边外侧（`ToolTipService.Placement="Bottom"`、`VerticalOffset="4"`、`InitialShowDelay="450"`，贴近屏幕底边时自动翻至顶边外侧），避免遮挡鼠标聚焦的文件卡片。
  - 底部状态栏新增选中项信息区（`SelectionInfoPanel`），采用 `DockPanel` 双段布局（竖线分隔符在左、类型/大小/修改时间停靠右侧永不截断、名称在中间自动省略 `...`），由可单测静态方法 `FormatSelectionInfo(...)` 格式化：单选文件显示 `名称 · 类型 · 大小 · 修改时间`，单选文件夹省略大小，多选显示 `已选中 N 项 · 共 <总大小>`，未选中或加载中自动隐藏。
  - 在空白区域（未命中条目容器）右键弹出独立菜单，提供「查看」（四档视图单选）、「排序方式」（名称/修改时间/大小/类型、升序/降序、文件夹在前）、「刷新」；监听 `PreviewMouseWheel` 在按住 `Ctrl` 时在四档视图间步进缩放并拦截默认滚动。
- **原因**：WPF 原生 `WrapPanel` 不支持虚拟化，在包含数百上千个媒体文件的 NAS 目录中会一次性生成全部视觉容器导致卡顿；自研 `VirtualizingWrapPanel` 轻量无外部依赖，同时天然提供精确的可见索引范围以驱动按需缩略图调度。
- **备选方案**：引入第三方虚拟化面板库（如 `VirtualizingWrapPanel` NuGet 包）——放弃，避免增加外部依赖与 `.NET Framework 4.8` 兼容维护成本。

### Decision 2: 统一排序辅助与立即安全持久化（`src/Remote/RemoteBrowserSorting.cs` + `src/App/Settings.cs` + `src/App/App.cs`）
- **设计**：
  - 将排序枚举与逻辑抽离到纯托管、无 UI 依赖的 `RemoteBrowserSorting.cs`：
    - `RemoteBrowserSortColumn { Name, Modified, Size, Type }`
    - `RemoteBrowserSortHelper.SortItems(items, column, ascending, foldersFirst)`：复用 `StringLogicalComparer` 实现 Windows 自然逻辑排序；主排序字段相等时统一以名称自然升序作为稳定次级键；`foldersFirst == true` 时先按 `IsDirectory` 降序分组再排序，为 `false` 时混排。
    - 解析与回退辅助方法 `ParseViewMode`、`ParseIconSize`、`ParseSortColumn`，遇到未知/空/损坏字符串时回退默认值（`Details`、`LargeIcons`、`Name`）。
  - 在 `AppSettings` 新增 5 个带默认值的 XML 可序列化字段（保持旧版 `settings.xml` 向后兼容）：
    - `public string RemoteBrowserViewMode = "Details";`
    - `public string RemoteBrowserLastIconSize = "LargeIcons";`
    - `public string RemoteBrowserSortColumn = "Name";`
    - `public bool RemoteBrowserSortAscending = true;`
    - `public bool RemoteBrowserFoldersFirst = true;`
  - 每次用户切换视图、图标尺寸、排序字段、升降序或「文件夹在前」时，立即更新内存中的 `App.Settings` 并调用新增的线程安全方法 `App.SaveSettingsSafe()`（加锁 `RecentFilesLock` 调用 `SettingsManager.Save(Settings)`），同时在 `RemoteBrowserWindow.OnClosed` 再次保存。这样即使用户通过 `q`/`Shift+Q` 直接退出主程序而非先关闭浏览窗口，最新视图与排序设置也不会丢失。
  - UI 三处联动：列表列头在当前排序列旁显示 `▲` / `▼` 箭头；工具栏提供一键列表/图标切换按钮、视图模式下拉菜单与排序下拉菜单；空白处右键菜单包含「查看」与「排序方式」子菜单。
- **原因**：列表与图标共用一套持久化排序，满足用户「不管是列表还是图标都要保留上次的排序方式」的要求；独立辅助类便于通过 PowerShell 反射脚本直接做全矩阵单元测试。

### Decision 3: 多级缩略图与封面提取管线及本地缓存（`src/Remote/RemoteThumbnailService.cs`、`src/Native/ShellThumbnail.cs`、`src/Native/libmpv.cs`）
- **设计**：
  - 在 `RemoteFileItem` 增加支持 `INotifyPropertyChanged` 的展示属性：`Thumbnail`（`ImageSource`）、`HasThumbnail`（`bool`）、`IsThumbnailLoading`（`bool`）、`ExtensionBadgeText`（`string`）、`IconTooltipText`（`string`）。
  - **缓存键**：对 `"v3|" + sourceId + "|" + NormalizeUnixPath(fullPath) + "|" + size + "|" + (modifiedUtcTicks ?? 0)` 计算 SHA-256 十六进制字符串。当远端文件大小或修改时间变化时键自动变化，升级前缀 `"v3|"` 可一次性失效历史旧版本缓存而无需额外清理接口。
  - **三级缓存与失效**：
    - 内存 LRU 缓存（上限 300 条，存放 `Freeze()` 后的 `BitmapSource`，跨线程安全读取）；
    - 本地磁盘缓存 `<Core.ConfigFolder>/cache/remote-thumbs/<hash>.jpg`（最长边 256px，JPEG 质量约 82，`.tmp` + 原子替换写入；后台按总量 `100 MB` 或文件数 `2000` 执行最旧文件淘汰）；
    - 会话级负缓存（记录提取失败或无内嵌封面的缓存键，避免滚动往返重复抓取；用户按 `F5` 手动刷新当前目录时清空当前目录相关负缓存以允许重试）。
  - **提取优先级管线**：
    1. 内存 LRU → 磁盘缓存命中直接返回。
    2. 文件夹跳过远程抓取（直接显示矢量文件夹图标，避免 N+1 子目录请求）。
    3. **同名封面 / 目录专辑封面匹配**（基于当前目录 `_allCurrentItems` 预构建索引，零额外网络列目录）：
       - 优先匹配同目录同名图片 `<stem>.{jpg,jpeg,png,webp,bmp,tbn}` 及 `<stem>-{poster,thumb,cover,fanart}.{jpg,jpeg,png,webp,bmp}`；
       - 对音频文件若无同名封面，再回退匹配同目录 `cover.*`、`folder.*`、`front.*`（同样限制扩展名为图片格式）。
    4. **图片直读限幅解码**（适用于 `IsImage` 或命中的封面图）：单文件上限 `25 MB`，SMB 直读 `FileStream`，其他协议通过 `IRemoteFileClient.OpenReadAsync` 读入内存流；使用 WPF `BitmapImage`（`CacheOption = OnLoad`、`DecodePixelWidth = 256`）解码后 `Freeze()`。
    5. **SMB Windows Shell 快速通道**（`src/Native/ShellThumbnail.cs`）：通过 `SHCreateItemFromParsingName` + `IShellItemImageFactory::GetImage(SIIGBF_THUMBNAILONLY | SIIGBF_BIGGERSIZEOK)` 在专用 STA COM 线程提取 `HBITMAP`，转换 `Imaging.CreateBitmapSourceFromHBitmap` 后在 `finally` 中**强制调用 `DeleteObject(hBitmap)`** 并 `Freeze()`。失败或不支持的容器格式无缝回退到步骤 6。
    6. **无头 `libmpv` 软件渲染提取**（覆盖全协议视频抽帧与音频内嵌封面，不干扰主播放器）：
       - 在 `src/Native/libmpv.cs` 新增 P/Invoke 声明：`mpv_render_context_create`、`mpv_render_context_update`、`mpv_render_context_render`、`mpv_render_context_free`、`mpv_render_param`（顺序布局 16 字节结构体），并精确声明常量：
         - `MPV_RENDER_PARAM_INVALID = 0`
         - `MPV_RENDER_PARAM_API_TYPE = 1`（值 `"sw"`）
         - `MPV_RENDER_PARAM_SW_SIZE = 17`（`int[2]`）
         - `MPV_RENDER_PARAM_SW_FORMAT = 18`（`"bgr0"`）
         - `MPV_RENDER_PARAM_SW_STRIDE = 19`（**指向 `IntPtr`/`size_t` stride 变量的指针**，严禁直接传入 stride 整数值）
         - `MPV_RENDER_PARAM_SW_POINTER = 20`（目标像素缓冲区指针）
         - `MPV_RENDER_UPDATE_FRAME = 1`
       - 独立无头实例参数：`vo=libmpv`、`ao=null`、`config=no`、`load-scripts=no`、`osc=no`、`osd-level=0`、`ytdl=no`、`sub=no`、`sid=no`、`aid=no`、`hwdec=no`、`pause=yes`、`keep-open=yes`、`idle=yes`、`hr-seek=no`、`demuxer-max-bytes=16MiB`、`demuxer-max-back-bytes=1MiB`、`network-timeout=15`、`stream-lavf-o=reconnect=0`、`audio-display=embedded-first`。
       - 输入地址：SMB 直传 UNC（确保调用 `PrepareDirectPlay`）；WebDAV / FTP / SFTP 复用 `LocalStreamProxy.Instance.Register(..., isThumbnail: true)` 获取独立的本地 loopback Range 流 URL（不暴露凭据，不产生额外端口监听，且与主播放流 URL 隔离）。
       - 视频默认以 `start=10%` 起播抓取首帧（若早于 EOF 无有效帧或超时则重建全新实例并回退 `start=0` 重试一次）；音频以 `audio-display=embedded-first,start=0` 加载，检测无图像轨道即刻中止并记入负缓存。
       - 像素行步长按 64 字节对齐（`((w * 4 + 63) & ~63)`），使用 `BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, ...)` 生成位图并 `Freeze()`，同时按最长边 256px 缩放写入磁盘 JPEG 缓存。
       - **防串帧与防内存堆积**：因 `vo_libmpv` 软渲染上下文在 `stop` + `MPV_EVENT_END_FILE` 后仍保留上一帧缓冲并持续返回 `MPV_RENDER_UPDATE_FRAME`，每次提取均创建全新隔离的 `HeadlessMpvWorker`（`mpv_handle` + `_renderCtx`），且必须同时等到 `MPV_EVENT_FILE_LOADED` 与 `MPV_EVENT_PLAYBACK_RESTART` 后才调用 `mpv_render_context_update` / `render`。单任务首试超时 `12s`、总超时 `20s`；非取消场景下先调用 `LocalStreamProxy.Instance.CancelThumbnailUrl(targetUrl)` 切断多余预读流，再在 `gate.Release()` 前同步销毁 worker（先 `mpv_render_context_free` 再 `mpv_destroy`），严格限制驻留实例峰值；取消场景下先归还信号量并在后台销毁，`LocalStreamProxy` 在 `requestCt` 取消时主动 `tcpClient.Close()` 规避 `.NET Framework 4.8` `NetworkStream` 忽略 `CancellationToken` 的阻塞问题。
  - **协议感知并发与代际取消**：
    - 轻量池（封面图/图片直读/SMB Shell）：最大并发 `4`；
    - 无头 `libmpv` 池：SMB 最大并发 `2`，WebDAV / FTP / SFTP 最大并发 `1`（避免公网带宽争抢、触发服务器单用户连接数限制或干扰主播放器播放）；
    - `WebDavRemoteClient` 将 `ServicePointManager.DefaultConnectionLimit` 与请求 `ConnectionLimit` 提高至 `64`，分离 `dav-meta` / `dav-stream` 连接组并配备 `20s` 异步超时及 `req.Abort()` 先行释放；
    - 每次切换目录、切换源、手动刷新、切回 `Details` 视图或关闭窗口时递增代际号并取消旧 `CancellationTokenSource`，丢弃所有过期回写；
    - 滚动时根据 `VisibleRangeChanged` 动态重排待处理队列，优先抓取当前可见行，跳过已滚出可见区且尚未启动的请求。
- **原因**：仓库内置 `libmpv-2.dll` 已包含软件渲染与内嵌封面解码能力，无需额外打包数十 MB 的 `ffmpeg.exe`；优先同名封面与 SMB Shell 缩略图能在绝大多数常见场景实现毫秒级响应并显著减少远程视频字节消耗。
- **备选方案**：
  1. 内嵌 `ffmpeg.exe` 子进程抽帧——放弃，显著增加分发体积且引入额外进程管理与安全扫描成本。
  2. 仅支持 SMB 缩略图——放弃，不符合用户选定的全协议覆盖方案。

### Decision 4: 远程浏览窗口打开时的主窗口关闭拦截与防重入设计（`RemoteBrowserWindow.xaml.cs` + `MainForm.cs` + `Commands.cs`）
- **设计**：
  - 在 `RemoteBrowserWindow` 暴露线程安全只读属性：
    - `public static bool IsOpen`：当 `_instance != null && _instance.IsLoaded` 时为 `true`（在窗口已关闭或未实例化时返回 `false`）。
    - `public static bool HasActiveTransfer`：反映 `_transferCts != null` 的当前远程下载/删除状态。
  - 抽取纯判定方法（如 `ShouldConfirmCloseOnRemoteBrowserOpen(bool remoteBrowserOpen, CloseReason closeReason, bool initFailed, bool isQuitNeeded, bool alreadyConfirmed)`）供自动化脚本验证，并在 `MainForm` 实现统一的 `ConfirmCloseIfRemoteBrowserOpen()` 方法：
    - 通过实例标记 `_closeConfirmedByPrompt` 防止从 `Commands.QuitWatchLater()` 或拦截入口确认后再次进入 `OnFormClosing` 时触发二次弹窗。
    - 对话框使用 `MessageBox.Show(this, message, title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2)`（默认选中「否」）；若 `HasActiveTransfer == true` 则切换为包含任务中断警告的提示文案。
  - 在 `MainForm.OnFormClosing` **最开始**检查 `e.CloseReason == CloseReason.UserClosing && !_initFailed && Core.IsQuitNeeded && RemoteBrowserWindow.IsOpen && !_closeConfirmedByPrompt`：
    - 若用户选择「否」，立即设置 `e.Cancel = true` 并返回，确保不触达 `_closing = true`、`RemoteBrowserWindow.CloseIfOpen()`、`FlushActivePlaybackState()` 或 `Core.CommandV("quit")`。
    - 若用户选择「是」，标记 `_closeConfirmedByPrompt = true` 后继续正常关闭与落盘流程。
  - **统一拦截绕过 `OnFormClosing` 直发 libmpv `quit` 的入口**：
    1. `MainForm.OnMouseDown` 无边框/全屏右上角点击关闭区：由 `Core.CommandV("quit")` 改为调用 `Close()`；
    2. `MainForm.BuildMenu` 右键菜单项：当命令为纯 `quit` 时改为在 UI 线程调用 `Close()`；
    3. `Commands.QuitWatchLater()`（`Shift+Q`）：在调用 `FlushActivePlaybackState(forceSave: true)` 与发送 `quit` 之前，先切到 UI 线程调用 `MainForm.ConfirmCloseIfRemoteBrowserOpen()`；取消则直接返回，确认则置位防重入标记后继续刷盘并退出；
    4. `MainForm.WndProc` 按键拦截：当 `RemoteBrowserWindow.IsOpen` 为 `true` 时，匹配当前生效 `input.conf` 中绑定到 `quit` 的按键（如默认 `q`），在消息转发至 mpv 子窗口前截留并转交 `Close()`，避免 libmpv 先触发不可取消的 `MPV_EVENT_SHUTDOWN`，同时无需用户修改旧版 `input.conf`。
- **原因**：`mpv.net` 中 `q`、`Shift+Q`、右键「退出」和无边框右上角点击均绕过 WinForms `OnFormClosing` 直接向 libmpv 发送 `quit`；一旦 libmpv 触发 `MPV_EVENT_SHUTDOWN` 就无法取消退出。必须在命令进入 libmpv 之前统一收口到确认与 `Close()` 流程。
- **备选方案**：仅在 `MainForm.OnFormClosing` 加确认——放弃，无法拦截 `q`、`Shift+Q`、右键「退出」与无边框关闭区，且会让用户误以为确认功能失效。

## Risks / Trade-offs

- **[Risk] FTP / SFTP / WebDAV 服务器限制并发连接数，缩略图抓取导致主播放卡顿或报连接拒绝** → 无头 `libmpv` 提取对 WebDAV / FTP / SFTP 限制为单并发 `1`（SMB 为 `2`），并优先命中本地缓存与同名封面图；切回列表视图立即取消队列并断开代理 Socket。
- **[Risk] `MPV_RENDER_PARAM_SW_STRIDE` 误传整数而非指针导致访问违例崩溃** → 在 `libmpv.cs` 封装清晰的 `IntPtr` 指针传参辅助结构并通过 `GCHandle` / `Marshal` 生命周期保护确保 GC 安全；通过真实样本视频验证抽帧输出无崩溃、无花屏。
- **[Risk] Windows Shell `IShellItemImageFactory` 线程模型与 GDI 句柄泄漏** → 严格在独立 STA 线程初始化 COM 并通过 `try/finally` 调用 `DeleteObject(hBitmap)` 与 `Marshal.ReleaseComObject`。
- **[Risk] WPF `VirtualizingPanel` 未先读取 `InternalChildren` 导致 `ItemContainerGenerator` 返回 `null`** → 在 `MeasureOverride` 入口固定先访问 `var children = InternalChildren;` 并补充空值保护。
- **[Risk] 慢速网络视频在 10% 处 seek 触发大范围 HTTP/SFTP 拉取导致超时** → 设置 `hr-seek=no`、`demuxer-max-bytes=16MiB`、`network-timeout=15`、首试 `12s` / 总超时 `20s`（失败后重建独立实例回退 `start=0` 重试一次）；仅确认无画面轨道时写入持久负缓存，瞬时失败记入会话失败集（`F5` 或重开目录可重试）。
- **[Risk] `RemoteBrowserWindow` 未关闭时主程序直接通过 `q` / `Shift+Q` 退出导致排序或视图模式未保存** → 所有视图/排序变更立即调用 `App.SaveSettingsSafe()` 落盘至 `settings.xml`。
- **[Risk] 高 DPI 缩放下缩略图模糊** → 磁盘缓存统一按最长边 `256px` 存储，可清晰覆盖中/大/超大三档图标预览框（最大 `220×152` DIP，支持常见 125%–150% DPI）。
- **[Risk] `q`/`Shift+Q`/右键「退出」先触发 `MPV_EVENT_SHUTDOWN` 绕过关闭确认，或确认后进入 `OnFormClosing` 弹出两次对话框** → 在消息到达 libmpv 前于 `WndProc` / `BuildMenu` / `OnMouseDown` / `QuitWatchLater` 统一收口至 `Close()` 或 `ConfirmCloseIfRemoteBrowserOpen()`，并通过 `_closeConfirmedByPrompt` 标记避免二次弹窗；对非 `UserClosing`（关机、任务管理器、初始化失败）直接放行不阻塞。
