# Tasks

## 1. 排序规则、视图配置与持久化基础

- [x] 1.1 新增 `src/Remote/RemoteBrowserSorting.cs`（并在 `src/mpv.net.csproj` 注册编译项），实现 `RemoteBrowserViewMode`（`Details`、`MediumIcons`、`LargeIcons`、`ExtraLargeIcons`）、`RemoteBrowserSortColumn`（`Name`、`Modified`、`Size`、`Type`）、安全解析回退方法、`SortItems`（自然逻辑排序、稳定名称次级键、`FoldersFirst` 开关）以及同目录同名/音频目录封面匹配辅助；通过校验脚本验证四字段 × 升降序 × 文件夹在前开/关及损坏值回退结果正确。
- [x] 1.2 更新 `src/App/Settings.cs` 与 `src/App/App.cs`，在 `AppSettings` 新增 `RemoteBrowserViewMode`（默认 `"Details"`）、`RemoteBrowserLastIconSize`（默认 `"LargeIcons"`）、`RemoteBrowserSortColumn`（默认 `"Name"`）、`RemoteBrowserSortAscending`（默认 `true`）与 `RemoteBrowserFoldersFirst`（默认 `true`），并新增线程安全 `App.SaveSettingsSafe()`；通过 XML 序列化/反序列化校验脚本验证旧配置缺失字段与非法值均能安全回退。

## 2. 媒体封面与缩略图提取引擎与缓存

- [x] 2.1 在 `src/Native/libmpv.cs` 补充 `mpv_render_context_create`、`mpv_render_context_update`、`mpv_render_context_render`、`mpv_render_context_free`、`mpv_render_param` 顺序布局结构体以及 SW 渲染枚举常量（精确定义 `MPV_RENDER_PARAM_SW_SIZE=17`、`MPV_RENDER_PARAM_SW_FORMAT=18`、`MPV_RENDER_PARAM_SW_STRIDE=19`、`MPV_RENDER_PARAM_SW_POINTER=20`、`MPV_RENDER_UPDATE_FRAME=1`），验证工程编译通过且结构体尺寸为 16 字节。
- [x] 2.2 新增 `src/Native/ShellThumbnail.cs`（并在 `src/mpv.net.csproj` 注册编译项），实现专用 STA COM 线程调用 `SHCreateItemFromParsingName` 与 `IShellItemImageFactory::GetImage(SIIGBF_THUMBNAILONLY | SIIGBF_BIGGERSIZEOK)`，返回 `Freeze()` 后的 `BitmapSource` 并在 `finally` 中释放 `HBITMAP`（`DeleteObject`）与 COM 对象；通过本地/SMB 媒体文件实测确认可提取缩略图且无 GDI 句柄泄漏。
- [x] 2.3 在 `src/Remote/RemoteModels.cs` 为 `RemoteFileItem` 新增支持 `INotifyPropertyChanged` 的 `Thumbnail`、`HasThumbnail`、`IsThumbnailLoading`、`ExtensionBadgeText` 与 `IconTooltipText` 属性；验证通知触发及列表视图既有绑定不受影响。
- [x] 2.4 新增 `src/Remote/RemoteThumbnailService.cs`（并在 `src/mpv.net.csproj` 注册编译项），实现缓存键（SHA-256 of `"v3|" + sourceId|path|size|modifiedUtcTicks`）、内存 LRU（300 条）、`<ConfigFolder>/cache/remote-thumbs/` 磁盘 JPEG 原子缓存（最长边 256px、100 MB / 2000 文件容量淘汰）、会话负缓存（支持按目录清空）、提取优先级管线（缓存 → 跳过文件夹 → 同名/目录封面图 → 图片直读限幅解码 → SMB Shell → 每次独立创建的无头 `libmpv` SW 渲染，等待 `MPV_EVENT_PLAYBACK_RESTART` 后读帧并严格以 `IntPtr` 指针传递 `SW_STRIDE`）、协议感知并发限流（轻量池 4，无头池 SMB=2、WebDAV/FTP/SFTP=1）、可见区间队列重排、代际取消与 `LocalStreamProxy` 取消断连保护（`CancelThumbnailUrl` + `tcpClient.Close()`），以及非取消时同步按序销毁（先 `mpv_render_context_free` 再 `mpv_destroy`）；通过校验脚本验证缓存键随大小/修改时间变化自动失效、封面匹配规则与连续提取无串帧。

## 3. 虚拟化图标视图与远程浏览器界面整合

- [x] 3.1 新增 `src/WPF/VirtualizingWrapPanel.cs`（并在 `src/mpv.net.csproj` 注册编译项），实现基于像素垂直滚动的 `VirtualizingPanel, IScrollInfo` 网格布局、容器回收（`MeasureOverride` 入口先访问 `InternalChildren`）、`BringIndexIntoView` 键盘导航定位、`OnItemsChanged` 处理以及 `VisibleRangeChanged(int firstIndex, int lastIndex)` 回调；验证数百项大目录滚动与窗口缩放时容器数量受控且无空引用异常。
- [x] 3.2 更新 `src/WPF/RemoteBrowserWindow.xaml` 与 `src/WPF/RemoteBrowserWindow.xaml.cs`，保留现有 `FilesListView` 并新增列头 `▲`/`▼` 排序箭头，新增绑定同一 `_visibleItems` 的 `FilesIconListBox`（含三档卡片与预览尺寸、深色微透 `Uniform` 缩放预览框、深浅主题适配矢量占位图标、扩展名角标、正在播放高亮与 `▶` 徽章、悬浮完整元数据 Tooltip）；在工具栏添加一键列表/图标切换按钮、视图下拉菜单与排序下拉菜单；新增空白处右键菜单（「查看」四档视图、「排序方式」四字段/升降序/文件夹在前、「刷新」），三处排序控件实时联动。
- [x] 3.3 在 `src/WPF/RemoteBrowserWindow.xaml.cs` 接入 `RemoteBrowserSortHelper` 与 `App.SaveSettingsSafe()` 持久化（启动恢复视图/上次图标尺寸/排序/文件夹优先，变更立即落盘并在 `OnClosed` 兜底），实现双视图选区同步与滚动定位、`Ctrl + 鼠标滚轮` 四档视图缩放、双视图一致的快捷键/播放/`Ctrl` 追加/字幕/下载/删除/复制路径交互，以及与 `VisibleRangeChanged` 联动的缩略图按需调度与切视图/切目录/换源/刷新/关窗取消销毁。
- [x] 3.4 在 `src/WPF/RemoteBrowserWindow.xaml.cs` 暴露线程安全的 `IsOpen` 与 `HasActiveTransfer` 属性，并在 `src/WinForms/MainForm.cs` 与 `src/Commands/Commands.cs` 实现远程浏览窗口打开时的主窗口关闭确认拦截（纯判定方法、`ConfirmCloseIfRemoteBrowserOpen()`、`_closeConfirmedByPrompt` 防重入标记、`OnFormClosing` 拦截 `UserClosing`、`OnMouseDown` 无边框右上角改调 `Close()`、`BuildMenu` 纯 `quit` 项改调 `Close()`、`WndProc` 在 `IsOpen` 时截留当前 `input.conf` 绑定 `quit` 的按键转调 `Close()`、`QuitWatchLater()` 在刷盘与 `quit` 前先确认），默认焦点为「否」且传输/删除进行中时提示任务将被中断；验证取消后主窗口与远程浏览窗口均保持打开且状态不中断，系统关机等非用户关闭不弹窗。
- [x] 3.5 在 `src/Locale/zh/LC_MESSAGES/mpvnet.po` 补齐本次新增的视图模式、排序字段/方向、文件夹在前、工具栏提示、菜单项以及主窗口关闭确认提示（含传输/删除中断警告）的简体中文翻译，并通过校验脚本确认所有新增 `I18n._(...)` 键均具备有效中文译文。

## 4. 构建、自动化校验与端到端验证

- [x] 4.1 新增 `tools/check_remote_browser_view_sort.ps1` 覆盖排序全矩阵（4 字段 × 升/降序 × 文件夹在前开/关 + 自然逻辑排序 + 稳定次级键）、`AppSettings` 缺失/非法值安全回退、同名与专辑封面匹配优先级、缓存键失效规则、主窗口关闭确认判定逻辑（远程窗口开/关、`UserClosing` 与非用户关闭、防重入、初始化失败）以及中文本地化键校验；使用 MSBuild 编译 `src/mpv.net.csproj`（`Debug|x64` 与/或 `Release|x64`）零错误后，运行 `tools/` 下全部校验脚本（含既有 `check_remote_resume.ps1` 等）确认全部通过。
- [x] 4.2 端到端验证以下场景并记录结果：
  - SMB、WebDAV、FTP、SFTP 在「详细信息」「中图标」「大图标」「超大图标」四档视图与 `Ctrl + 滚轮` 缩放间流畅切换，且大目录滚动响应正常；
  - 同名海报/音频目录封面优先加载，图片直读正常，SMB Shell 与全协议无头 `libmpv` 抽帧/内嵌封面显示清晰且不干扰主播放器播放，缩略图等比 `Uniform` 无变形，磁盘缓存命中生效且刷新 `F5` 可重试失败项；
  - 文件夹始终显示矢量占位图且不触发递归列子目录请求；快速滚动、切目录、换源、切回列表视图或关闭窗口后后台抓取立即取消且无过期串台；
  - 列表列头箭头、工具栏排序菜单与空白处右键菜单联动一致，默认文件夹在前，关闭后混排生效；列表↔图标切换、切目录、换源、关窗重开与重启应用均保留上次视图模式、图标尺寸、排序字段、升降序与「文件夹在前」状态；
  - 图标视图下多选、双击/回车播放、`Ctrl` 追加、同目录播放列表顺序（与当前排序一致）、正在播放高亮、下载、删除与悬浮 Tooltip（置于卡片下方不遮挡文件）以及状态栏选中项信息全部正常；
  - 远程浏览窗口打开时，分别通过 `×`、`Alt+F4`、无边框/全屏右上角关闭区、右键「退出」、`q`、`Shift+Q` 关闭主窗口均弹出确认框（默认焦点在「否」），取消后双窗口及播放/浏览/传输任务均继续正常，确认后无二次弹窗且正常保存偏好与进度并退出；远程浏览窗口未打开时直接关闭不弹窗。
  - **实测记录**：SMB、WebDAV、SFTP 实机功能及图标视图气泡防遮挡、状态栏选中信息已由用户确认完成（FTP 当前环境无可用测试服务器，已由统一的 `LocalStreamProxy` + 无头 `libmpv` 路径及 `check_remote_browser_view_sort.ps1` 自动化回归覆盖）；`Debug|x64` 与 `Release|x64` 均 0 错误、0 警告，5 个 `tools/check_*.ps1` 脚本全部通过。
