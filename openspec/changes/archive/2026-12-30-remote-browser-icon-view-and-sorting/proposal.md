# Proposal

## Why

当前远程媒体库（`RemoteBrowserWindow`）仅提供纯文本详情列表视图，缺少类似 Windows 资源管理器的图标与缩略图浏览体验，无法直观预览远程视频画面、音频专辑封面与图片内容；同时排序仅支持点击列表列头且缺少方向箭头指示，无法在图标模式下切换排序条件、不支持切换“文件夹在前”，并且视图模式与排序状态均未持久化，每次重开窗口或重启应用都会重置为默认的名称升序。

## What Changes

- **类似 Windows 资源管理器的多档视图模式**：保留现有“详细信息（列表）”视图，新增“中图标 / 大图标 / 超大图标”三档虚拟化图标网格视图；工具栏提供一键列表/图标切换与视图下拉菜单，支持列表/图标空白处右键「查看」菜单与 `Ctrl + 鼠标滚轮` 在四档视图间平滑缩放，并记住上次使用的视图模式与图标尺寸。
- **全协议按需媒体封面与缩略图 + 本地磁盘缓存**：图标视图下仅针对可见区域限流加载封面与缩略图（切回列表视图、切换目录/源或关闭窗口时立即取消进行中的抓取任务，零额外带宽）：
  - 优先匹配当前目录已列举的同名封面/海报图（以及音频目录常见封面图如 `cover.*`、`folder.*`），避免无谓拉取大视频文件；
  - 图片文件直读并按目标尺寸限幅解码；
  - SMB 协议优先复用 Windows Shell 缩略图，失败或格式不支持时自动回退；
  - 全协议（SMB 直连 UNC，WebDAV / FTP / SFTP 复用 `LocalStreamProxy` Range 流）通过独立无头 `libmpv` 软件渲染（`MPV_RENDER_API_TYPE_SW`）提取视频抽帧与音频内嵌封面，不干扰主播放器播放；
  - 引入内存 LRU + `<ConfigFolder>/cache/remote-thumbs/` 本地磁盘缓存（基于源 ID、路径、大小与修改时间生成缓存键，自动失效与容量淘汰）以及会话级负缓存（手动刷新 `F5` 清空负缓存）；
  - 文件夹与无封面/非媒体/加载中条目展示适配深浅主题的矢量占位图标、扩展名角标、正在播放高亮标记与悬浮完整元数据提示（Tooltip）。
- **统一多条件排序、默认文件夹在前与跨视图/跨重启持久化**：
  - 列表与图标视图共用一套排序状态，支持按 **名称**（Windows 自然逻辑排序）、**修改时间**、**大小**、**类型** 及 **升序 / 降序** 排序；
  - 提供 **文件夹在前** 开关（默认开启），开启时文件夹始终置顶并各自按规则排序，关闭时文件夹与文件混排；
  - 列表列头显示 `▲` / `▼` 排序箭头，工具栏新增排序下拉按钮，空白处右键菜单提供「排序方式」子菜单，三处完全联动；
  - 将视图模式、上次图标尺寸、排序字段、排序方向与文件夹优先开关持久化到 `<ConfigFolder>/settings.xml`，无论是列表还是图标视图，切换视图、切换目录、关闭重开窗口或重启应用均保留上次设置；
  - 双视图操作交互（多选、双击/回车打开或播放、`Ctrl` 追加、右键菜单、下载、删除、正在播放高亮、同目录播放列表顺序）保持完全一致。
- **远程浏览窗口打开时的主窗口关闭确认**：当远程媒体库窗口打开时，用户通过关闭按钮（`×`）、`Alt+F4`、无边框/全屏右上角关闭区、右键「退出」、`q` 或 `Shift+Q` 关闭播放器主窗口前弹出二次确认（默认焦点在「否」）；若当前存在进行中的下载或删除任务则在提示中明确警告任务将被中断。用户取消时主窗口与远程浏览窗口均保持打开且状态不中断；远程浏览窗口未打开，或系统关机、任务管理器结束、初始化失败退出时不弹窗。

### Non-Goals（不在本次范围内）

- 不递归扫描远端每个子文件夹来生成文件夹拼接预览图（避免远程 N+1 列目录风暴）。
- 不引入 `ffmpeg.exe` 或新的第三方 NuGet 依赖。
- 不改动 Windows 本地资源管理器或主播放器的普通播放列表行为。
- 不修改现有 `remote-browser-navigation` 定义的目录加载代际隔离与取消行为。

## Capabilities

### New Capabilities

- `remote-browser-view-and-sorting`: 远程媒体库的多档虚拟化图标视图（中/大/超大图标与详细信息列表）、`Ctrl + 滚轮` 缩放、全协议按需媒体封面与缩略图提取及本地缓存、统一多条件排序与默认文件夹在前、视图模式与排序方式的跨视图/跨重启持久化，以及远程浏览窗口打开时关闭主窗口的二次确认保护。

### Modified Capabilities

（无——现有 `remote-browser-navigation` 与 `remote-playback-resume` 的规格要求保持不变。）

## Impact

- **新增模块**：
  - `src/WPF/VirtualizingWrapPanel.cs`（像素滚动虚拟化网格面板与可见区间回调）
  - `src/Remote/RemoteBrowserSorting.cs`（视图/排序枚举、参数校验、统一排序与同名封面匹配）
  - `src/Remote/RemoteThumbnailService.cs`（内存 LRU + 磁盘缓存 + 负缓存 + 全协议按需提取调度与无头 `libmpv` 工作池）
  - `src/Native/ShellThumbnail.cs`（SMB 专用 STA COM `IShellItemImageFactory` 缩略图提取）
  - `tools/check_remote_browser_view_sort.ps1`（排序、设置序列化/回退、封面匹配、缓存键失效与本地化自动化校验脚本）
- **修改模块**：
  - `src/Native/libmpv.cs`（补充 `mpv_render_context_*` 与 SW 渲染结构体/枚举 P/Invoke）
  - `src/Remote/RemoteModels.cs`（`RemoteFileItem` 增加缩略图、加载态、扩展名角标与 Tooltip 通知属性）
  - `src/App/Settings.cs`、`src/App/App.cs`（新增视图与排序持久化字段及线程安全 `SaveSettingsSafe()`）
  - `src/WPF/RemoteBrowserWindow.xaml`、`src/WPF/RemoteBrowserWindow.xaml.cs`（双视图界面、工具栏、空白处右键菜单、排序联动、选区同步、`Ctrl + 滚轮` 缩放、缩略图生命周期，以及 `IsOpen` / `HasActiveTransfer` 状态暴露）
  - `src/WinForms/MainForm.cs`、`src/Commands/Commands.cs`（远程浏览窗口打开时关闭主窗口确认与全退出入口拦截）
  - `src/mpv.net.csproj`（登记新增 `.cs` 编译项）
  - `src/Locale/zh/LC_MESSAGES/mpvnet.po`（新增视图、排序与提示文案的简体中文翻译）
- **运行时产物与依赖**：在 `<ConfigFolder>/cache/remote-thumbs/` 按需写入缩略图缓存文件；`<ConfigFolder>/settings.xml` 新增 5 个向后兼容的视图/排序字段；无新增第三方依赖。
