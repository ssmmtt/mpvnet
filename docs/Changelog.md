
# v6.5.1.0

### 新增功能
- **视频缩略图坏帧跳过与同句柄多点关键帧优选**：无头 `libmpv` 抽帧后裁去外缘 15%（避开四角水印与电影黑边），在中心 70% 主体区域检测近纯黑、闪白过曝与纯色低反差坏帧；默认 `start=10%` 清晰时零额外开销，判定为坏帧时在同一已打开的句柄内依次按关键帧跳转 `25%`、`45%`、`65%` 择优取帧，保留 `v4|` 缓存键不变。
- **全协议整目录静默后台预取**：图标视图完成可视区加载后，对 SMB / WebDAV / FTP / SFTP 全部协议自动按「可视区 → 邻近半屏 → 下方由近及远 → 上方由近及远」顺序在后台静默预取整目录媒体缩略图（播放期间持续运行，滚动时可视区即时插队）；超 300 项大目录的离屏条目仅落盘与写入 LRU 而不强绑 UI。
- **远程媒体库鼠标侧键前进/后退导航**：支持在远程媒体库窗口内使用鼠标侧键（`XButton1` 后退 / `XButton2` 前进）以及 `BrowserBack` / `BrowserForward` / `Alt+←` / `Alt+→` 快速历史导航。

### 重要修复与体验优化
- **修复大目录缩略图预取期间内存持续增长**：关闭无头 `libmpv` 6 个内置 Lua 脚本、限制 `vd-lavc-threads=1` 与 `cache=no`（`demuxer-max-bytes=2MiB`）、改用 `mpv_terminate_destroy` 并实现有界 worker 复用池（文件间经 `stop` + `MPV_EVENT_END_FILE` 彻底复位避免串帧，空闲 10 秒自动回收，故障/超时句柄绝不回池）；修复 `DecodeImageBytes` / `TryLoadFromDiskCache` / `TransformedBitmap` 固定 LOH 大数组问题；补充 `LocalStreamProxy.UnregisterThumbnailUrl` 清理已完成缩略图代理条目，并将 SMB 离屏 Tier 2 后台预取并发收敛为 1。

# v6.5.0.0

### 新增功能
- **跨协议缩略图缓存复用**：将远程媒体库缩略图缓存键升级为 `v4|` 跨协议共享指纹（统一小写文件名 + 精确字节大小 + UTC 修改时间截断至整数秒），忽略连接 ID、主机地址与目录路径前缀差异，SMB / WebDAV / SFTP（及秒级 UTC FTP）访问同一文件可直接复用内存与磁盘缓存；同目录外部封面图元数据同步纳入指纹并在换图时自动失效；缺少有效大小或修改时间时自动回退为连接私有键。
- **全协议统一抽帧画面**：移除 SMB 优先调用 Windows Shell 缩略图的分支，SMB 与 WebDAV / FTP / SFTP 全部统一使用无头 `libmpv` 软渲染抽帧（视频 `start=10%` 失败回退 `start=0`，音频内嵌封面），彻底解决 SMB 剧集多集显示相同片头图与跨协议画面不一致的问题；SMB 继续采用直连 UNC 与 2 并发以保持高吞吐，生成后即供其他慢速协议秒级复用。
- **残留缩略图清理策略与工具栏手动入口**：取消磁盘缓存文件数上限，将默认容量上限提升至 **500 MB**，新增默认 **365 天 TTL** 过期自动回收与超时 `*.tmp` 清理；命中磁盘缓存时以 24 小时节流刷新访问时间实现真 LRU；在远程媒体库内删除远程文件（含外部封面图）时实时清除对应缓存并重刷受影响的兄弟媒体；在工具栏视图下拉菜单新增「清除当前目录缩略图缓存」与「清除全部缩略图缓存...」（确认框显示缓存数量与体积，默认按钮为「否」）。

### 重要修复与体验优化
- **目录加载状态释放与删除竞态修复**：修复目录加载完成后未及时释放并清空 `_loadCts` 导致工具栏「清除当前目录缩略图缓存」置灰及 `CancellationTokenSource` 残留的问题；删除远程文件前先取消当前缩略图会话，避免在途抽帧完成后写回孤儿缓存。

# v6.4.0.0

### 新增功能
- **远程媒体库多档图标视图与封面/缩略图**：新增类 Windows 资源管理器的虚拟化图标网格视图（`详细信息` / `中等图标` / `大图标` / `超大图标`），支持工具栏切换、空白处右键菜单与 `Ctrl + 滚轮` 缩放；覆盖 SMB / WebDAV / FTP / FTPS / SFTP 全协议的按需封面与视频缩略图加载（优先目录同名/专辑封面图，SMB 使用 Windows Shell 缩略图，非 SMB 使用无头 `libmpv` 软渲染抽帧），配备内存 LRU 与配置目录磁盘 JPEG 缓存（`<ConfigFolder>/cache/remote-thumbs/`），支持目录切换、滚动与窗口关闭即时取消。
- **统一多条件排序与状态持久化**：列表视图与图标视图共享统一排序模型，支持按名称（自然逻辑排序）、修改日期、大小、类型升序/降序及「文件夹在前」（默认开启）；工具栏、空白处右键菜单与列表表头排序指示（`▲` / `▼`）实时同步，视图档位、排序条件与「文件夹在前」偏好立即持久化并在重开窗口或重启播放器后自动恢复。
- **远程媒体库跨重启续播与进度持久化**：统一将 SMB / WebDAV / FTP / FTPS / SFTP 远程播放记录持久化为无凭据 `mpvnet-remote://` 逻辑标识，打通 `resume-last`、最近播放菜单、命令面板与空窗空格续播；新增应用层 `remote-playback-state.xml` 按源与路径记录播放进度、音轨、字幕轨及外挂字幕名，自然播完自动清除断点并抑制 `watch_later` 孤儿文件；实现先起播目标视频再后台异步补齐外挂字幕与同目录队列。
- **远程浏览窗口打开时的主窗口关闭确认**：当远程媒体库窗口处于打开状态时，通过标题栏 `×`、`Alt+F4`、无边框/全屏右上角点击、右键菜单退出、`q` 或 `Shift+Q` 关闭播放器主窗口将弹出二次确认弹窗（默认按钮为「否」），若存在正在进行的下载或删除任务会额外提示可能中断操作。

### 重要修复与体验优化
- **图标视图交互与状态栏详情**：将图标悬停气泡锚定在卡片下方并延迟 450ms 显示，避免遮挡当前悬停文件；底部状态栏新增选中项详情展示，单选时显示名称、类型、大小与修改时间，多选时显示已选数量与总大小。
- **远程加载防串台与缩略图并发稳定性**：为目录加载引入请求代际号并区分主动取消与自动取消，修复切换远程源或取消加载时旧 SMB 超时报错串台覆写当前界面的问题；修复无头 `libmpv` 跨文件复用导致缩略图重复与阻塞的问题，并在本地流代理中主动关闭已取消的缩略图请求连接，降低内存占用。

# v6.3.0.0

### 新增功能
- **远程媒体库（SMB / WebDAV / FTP / FTPS / SFTP）**：新增双栏独立窗口「远程媒体库」（`打开 > 远程媒体库...` / `Ctrl+O`，自动升级旧版 `input.conf`），支持多连接管理、面包屑导航、路径直输（`Ctrl+L`）、当前目录筛选（`Ctrl+F`）、仅显示媒体文件过滤、多列自然排序与正在播放高亮。
- **零落盘流式播放与智能联动**：SMB 支持 UNC 路径直连播放；WebDAV / FTP / FTPS / SFTP 通过内置本地回环 HTTP/1.1 Range 代理（128 位随机令牌认证）实现秒开与精准拖动，支持自动加载同目录媒体（完整保留中文标题与 URL 解码兜底）及自动挂载同目录匹配字幕，且自动排除临时代理 URL 不写入最近播放列表。
- **远程下载与删除**：支持单文件、多选及文件夹递归下载（原子 `.part` 落盘、进度条、实时速度与中途取消），支持跨全协议删除远程文件与递归删除目录（含二次确认、根目录/共享根防误删、符号链接安全解链及只读属性处理）。
- **便携 AES 凭据加密与 SFTP 密钥体验**：所有远程连接密码、私钥口令与 SSH 私钥正文均通过 `AES-256-CBC + HMAC-SHA256` 加密存储在配置目录（`remote-sources.xml` + `remote-secret.key`），方便整目录迁移；连接配置窗新增密码/口令明文切换小眼睛按钮，并支持直接粘贴或导入 SSH 私钥文本。

### 重要修复与体验优化
- **SMB3 / WebDAV 目录刷新实时性**：升级 SMB 目录枚举为 Win32 `CreateFileW` + `GetFileInformationByHandleEx(FileIdBothDirectoryRestartInfo)`，并新增并发存在性探测自动过滤 Samba SMB3 目录租约下已删除的幽灵条目；为 WebDAV `PROPFIND`/`HEAD` 请求禁用 HTTP 缓存。
- **右键菜单流畅度与交互修复**：在窗口启动空闲时静默预热 WPF 渲染管线（`wpfgfx` / 字体 / `Popup` 宿主）及配置与最近播放子菜单，同时缓存当前文件章节列表并将 `libmpv` 状态采集移至后台线程，将播放视频时的首次右键延迟从约 1.2 秒降至 ~50 毫秒；禁用菜单及子菜单淡出动画并在命令/二级窗口弹出前立即同步收起菜单；修复打开远程媒体库后右键菜单闪现半隐藏消失的问题。
- **启动与稳定性修复**：修复 `Core.Init` 初始化失败（如缺失 `libmpv-2.dll`）时残留不可关闭空白窗口的问题；为 `osc-idlescreen` 传入 `no_osd` 消除每次启动左上角弹出 `OSC logo visibility: no` 提示；将断点续播启动检测移至后台线程避免阻塞 UI。

### 工程与发布
- 项目依赖由 `packages.config` 迁移至 `PackageReference`（引入 `FluentFTP` 与 `SSH.NET`），并更新 GitHub Actions 发布流水线自动还原依赖及打包全部运行时 DLL。

# v6.2.0.0

### 重要修复
- **配置与快捷键编辑器**：修复 `StringSetting` 未初始化默认值导致保存时清空 `recent-count` / `hold-speed-right` 的问题；修复中文模式下配置编辑器首次打开空白、“专属选项”漏项、修改 `slang` 未实时同步及保存丢失手写配置；修复 `InputWindow` 因 LF 换行重复写入整份默认 `input.conf` 与删除空行空引用崩溃。
- **快捷键与全屏体验**：将默认 `ESC` 规范为退出全屏（`Exit Fullscreen`），并自动将旧版 `input.conf` 中的 `Esc quit` 迁移为退出全屏；修复无边框/最大化切换退出全屏异常；修复长按倍速拦截 `Ctrl/Alt/Shift+Right` 组合键及窗口失焦后永久卡死倍速的问题；解决默认 `Ctrl+7` / `Ctrl+8` 快捷键冲突（音轨/字幕列表改为 `Alt+7` / `Alt+8`）。
- **空闲 Logo 重叠根治**：禁用 mpv 原生重复的 `osc-idlescreen`，改用 mpv 实际渲染尺寸 `osd-dimensions` 与透明预乘通道精确居中绘制 Logo，彻底消除双图标重叠与 12 月圣诞帽偏移露边问题。
- **单实例 IPC 与多显示器**：将 `WM_COPYDATA` 升级为 `CharSet.Unicode`，解决 UTF-8 长中文路径截断与越界读取；修复无边框模式在 x64 副屏负坐标下的 `OverflowException` 崩溃、多显示器窗口移动偏移及空闲缩放除零崩溃。
- **原生互操作与并发稳定性**：修复 `libmpv` 初始化空句柄顺序、退出销毁竞态、属性回调持锁死锁与关闭卡死 10 秒问题；修复 `RecentFiles`、`TempFiles`、`Taskbar` COM 跨线程调用及 GDI+/HDC/Hook 资源泄漏。
- **字幕语言、倍速与播放功能**：修正 ISO 639-2/B→T 书目语言码反向映射及 Win10/11 下 3 字母语言码显示“未知语言”的缺陷；修复 `SpeedPersistence` 污染 `[profile]` 段与前缀误删；修复音轨/字幕切换越界、连按 `I` 键锁死小号 OSD 字体，并完善 `.lnk` 快捷方式及 SMB/UNC 与网络映射盘的同目录自动加载（`auto-load-folder`）和文件定位。
- **安全性改进**：新增内置 `show-in-explorer` 命令替代默认 `input.conf` 中存在命令注入风险的 PowerShell 调用，移除目录创建中的外部 PowerShell 执行。

### 工程与发布
- 新增 GitHub Actions 标签自动构建与发布流水线（`v*` tag 自动编译 `Release|x64`、运行校验、打包含 `libmpv-2.dll` 与 `MediaInfo.dll` 的便携 zip 与 `SHA256SUMS.txt` 并发布 Release）。
- 升级 `tools/` 校验脚本直接验证编译后的 `mpvnet.exe`，并清理全部编译警告。

# v6.1.0.0

- save-position-on-quit defaults to yes; watch-later also restores start position (resume-last continues from last progress)
- libmpv shinchiro 2026-11-01 (mpv v0.41.0-1374)

# v6.0.4.0 Stable (2023-08-17)

- libmpv-2.dll support
- MediaInfo v23.07
- libmpv shinchiro 2023-08-16

# v6.0.3.2 Beta (2022-10-14)

- Support multiple folders input (regression fix).
- Relative file input paths are converted to absolute paths.
- New history-filter option added to define paths to be excluded from the history log feature.
- New command to move the Window to the screen edge (Alt+Arrow) or center (Alt+BS).
- Smaller OSD media info font size and more duplicated and obvious info removed from titles.
- Improved mouse cursor auto hide behavior.
- Fix severe bug causing termination before scripts having a chance reacting to shutdown event.
- mediainfo v22.09.
- libmpv shinchiro 2022-10-14, fixes a severe bug causing hangs:
  https://github.com/mpv-player/mpv/pull/10569

input.conf changes:

New:

```
Alt+Left  script-message-to mpvnet move-window left   #menu: View > Move > Left
Alt+Right script-message-to mpvnet move-window right  #menu: View > Move > Right
Alt+Up    script-message-to mpvnet move-window top    #menu: View > Move > Top
Alt+Down  script-message-to mpvnet move-window bottom #menu: View > Move > Bottom
Alt+BS    script-message-to mpvnet move-window center #menu: View > Move > Center
```

# 6.0.3.1 (2022-07-30)

- Creating a playlist from a folder uses absolute normalized paths, non-media files are ignored.
- The show-info command shows directly an advanced view, which was enhanced with a General section and the filename.
- Media info titles are shortened if they contain duplicated or obvious information.
- Support of shortcuts (.lnk files) with media file target.
- Support --audio-file and --sub-file aliases.
- playlist-random (F9 key) command jumps to a random playlist entry.
- Fix OSC hide behavior on mouse move.
- New binding (e key) to show the current file in File Explorer.
- Shift key enables process-instance=multi.
- Command line syntax (preceding double hyphen) is supported in mpv.conf for options implemented by mpv.net.
- MediaInfo v22.06
- libmpv shinchiro 2022-07-30

input.conf changes:

New:

```
e    run powershell -command "explorer.exe '/select,' ( \"${path}\" -replace '/', '\\' )" #menu: Tools > Show current file in File Explorer
F9   script-message-to mpvnet playlist-random #menu: Navigate > Random File
```


# 6.0.3.0 (2022-07-03)

- Fix the rare occasion of duplicated playlist entries produced by the auto-load-folder feature.


# 6.0.2.0 (2022-07-02)

- Fix main window shown collapsed when the player was started with full screen.


# 6.0.1.0 (2022-06-30)

- New tutorial: [Extending mpv and mpv.net via Lua scripting](https://github.com/mpvnet-player/mpv.net/wiki/Extending-mpv-and-mpv.net-via-Lua-scripting)
- New options `autofit-image` and `autofit-audio`, like autofit, but used for image and audio files.
- New [auto-mode](https://github.com/stax76/mpv-scripts) script to use mpv and mpv.net as image viewer and audio player.
- New [smart-volume](https://github.com/stax76/mpv-scripts) script. Records the volume per file in order to restore it
  in future sessions. What is recorded and restored is the volume offset relative to the session average volume.
- New support of the mpv option `snap-window`.
- New feature to show chapters in the command palette, see binding and menu definition below.
- New option minimum-aspect-ratio-audio, same as minimum-aspect-ratio but used for audio files.
- Fix long commands causing key bindings not visible in the command palette.
- Fix script compatibility with mordenx and mpv-osc-tethys.
- Fix borderless window not resizable with mouse.
- Fix start-size=session not working.
- Fix chapters that are script created after the media file is loaded.
- Width of command palette slightly increased.
- The default key bindings for 0 and 9 change the volume, like mpv.
- When a menu item is defined multiple times with different key bindings,
  only one menu item is created, it shows all bindings.
- libmpv zhongfly 2022-06-19

input.conf changes:

New:

```
Ctrl+c  script-message-to mpvnet show-chapters        #menu: View > Show Chapters
```

# 6.0.0.0 Beta (2022-06-05)

- The options `cache` and `demuxer-max-bytes`have been added
  to the conf editor.
- Command messages are dispatched with `script-message-to mpvnet`.
- New feature to change profile using the command palette.
- New feature to show media info on screen, the command palette shows
  an osd option and the show-info command shows more detailed info
  after a second key press. Media info display in the track menu
  was also improved. Thanks to dyphire helping with code.
- New `media-info` option allowing to use mpv `track-list`
  instead of the media info library.
- New show-santa-logo (green and grumpy) option.
- New quick bookmark feature, see manual.
- Progress command shows time and date.
- When input.conf is created on the very first start and a
  script-opts folder does not exist, a script-opts folder
  is created with osc and console defaults:
  `console-scale=1.5`  
  `osc-idlescreen=no`  (hides the original mpv logo)
  `osc-hidetimeout=2000`  
  `osc-scalewindowed=1.5`  
- Support mpv idle property, see manual for remarks.
- Fix external audio and subtitle files not shown in all use cases.
- Fix various mpv options not working in case of existing same line comments.
- Fix crash choosing Matroska edition in the menu.
- Fix auto-play and auto-load-folder not working with user scripts.
- Fix slow startup using `osd-scale-by-window=no`.
- Fix URL shown instead of media title on file change OSD,
  in recent menu and in recent command palette.
- Fix chapter time display in menu.
- Fix incorrect startup window size using gpu-api=vulkan.
- Fix logo not hiding sometimes using gpu-api=vulkan.
- libmpv shinchiro 2022-06-05

input.conf changes:

Old:

```
F9      show-text ${track-list} 5000                #menu: View > Show Tracks
```

New:

```
F9      script-message-to mpvnet show-media-info osd  #menu: View > Show Tracks
Ctrl+p  script-message-to mpvnet select-profile       #menu: View > Show Profile Selection
Alt+q   script-message-to mpvnet quick-bookmark
```

All occurrences of `script-message mpv.net` were changed to `script-message-to mpvnet`.


# 5.9.0.0 Beta (2022-05-08)

- Fix startup without media file not working with gpu-api=vulkan.
- Fix keyboard layout change not working.
- Fix multi monitor setup with different DPI values not working.
- Fix config editor handling `keep-open` and `keep-open-pause` incorrectly.
- New mpv.net specific option `keep-open-exit` added. If set to yes and
  keep-open is set to no, mpv.net exits after the last file ends.
- New `playlist-add` command added to change the playlist position,
  jumps to the other end when the beginning or end is reached.
  Ctrl+F11 goes 10 positions backward.
  Ctrl+F12 goes 10 positions forward.
- libmpv zhongfly 2022-05-07


5.8.0.0 Beta (2022-04-02)

- Fix crash on Windows 7 systems without PowerShell.
- Fix showing incorrect timestamps in About dialog of Store version.
- Fix Store page showing non-existent ARM and x86 support.
- Fix opening zip files.
- The list of available input commands is like before shown
  by the text editor, so it's like everything else searchable.
- Media Info isn't shown directly, instead the command palette
  shows several choices. The command palette can be bypassed
  using the arguments: msgbox, editor, full, raw.  
  https://github.com/mpvnet-player/mpv.net/blob/master/docs/Manual.md#show-media-info-flags
- mpv.net specific commands, the command palette, auto-play property
  and various other things are documented in the manual.
- The action used for the right mouse button can be configured.  
  https://github.com/mpvnet-player/mpv.net/blob/master/docs/Manual.md#show-menu
- Workaround not reproducible logo drawing crash.
- Info command shows the length.
- New mpv.net specific option `show-logo` that allows to disable
  the drawing of the blue mpv.net logo on top of the native OSC logo.
- MediaInfo 22.03


5.7.0.0 Stable (2022-03-09)

- Improved title and chapter menu for Blu-Rays.
- Fix of conf folder virtualization issue of MS Store version.

5.6.2.0 Beta (2022-03-05)

- Fix script-opts files being ignored, removed options are:
  script-opts = osc-scalewindowed=1.5,osc-hidetimeout=2000,console-scale=1.5
- Update MediaInfo to version 21.9.0.0 and
  write version and date in About dialog.
- Provide setup options in command palette to ensure backward
  compatibility with previous input.conf definitions.

5.6.1.0 Beta (2022-03-05)

- Various conf editor improvements. (hooke007)
- Custom conf folder location feature removed.
- Inno Setup replaced with Microsoft Store setup.
- Fix script-opts files being ignored.
- Showing the recent list in the command palette,
  the top item gets auto selected.
  https://github.com/mpvnet-player/mpv.net/issues/328#issuecomment-1057296054
- If the play list is empty, the most recent file
  gets loaded when pressing space.
  https://github.com/mpvnet-player/mpv.net/issues/328#issuecomment-1057296054
- Ctrl+v (previously u) opens files (or URLs) from the clipboard,
  previously it had to be a file path (format string) and now
  it can also be the clipboard format of type file.
- The usability of the menu structure was improved.
- Audio and subtitle tracks and various other features
  are now available in the command palette.
- Single character input in the command palette searches exclusively
  key bindings, much like the search field of the input editor.
- Various default key bindings improved.
- New protocol registrations, so far supported are: ytdl, rtsp, srt, srtp
- libmpv zhongfly 2022-02-27


5.5.0.4 Beta (2021-11-05)

- Window size flicker issue fix when changing files.
- Support input-builtin-bindings to make mp.add_key_binding behave same as in mpv.
- window-scale property support.
- libmpv shinchiro 2021-10-31


5.5.0.3 Beta (2021-09-23)

- New mpv.net option auto-play which sets pause=no on file load and
  selecting from the playlist. Disabled by default.
- New option start-size=session to freeze the window size per session.
- Changed keepaspect-window behavior.


5.5.0.2 Beta (2021-09-15)

- Fix of keepaspect-window=no.


5.4.9.8 Beta (2021-09-05)

- All PowerShell dependencies except the scipt host were
  removed in order to improve Windows 7 compatibility.
- Fix message box not working when ontop is enabled.
- Use Vista folder browser.
- Improved context menu performance.
- libmpv shinchiro 2021-09-05


5.4.9.7 Beta (2021-08-28)

- Fix exception closing command palette on Windows 7.


5.4.9.6 Beta (2021-08-26)

- Message box fix.


5.4.9.5 Beta (2021-08-25)

- Message boxes are themed.


5.4.9.4 Beta (2021-08-24)

- Fix of command palette crash on Windows 7.


5.4.9.3 Beta (2021-08-22)

- Leaving fullscreen using keepaspect-window=no restores the correct size.
- Major UI rework!
- libmpv shinchiro 2021-08-15


5.4.9.2 Beta (2021-08-08)

- Manual translated to simplified Chinese. (hooke007)
- watch-later-options support added to conf editor. (hooke007)
- Showing the playlist selects the currently played file/stream in the playlist.
- Properties are shown in the command palette instead of the text editor
  making it very easy to find a property and show/print its value.
- Support for --keep-open=no.
- Profile selection in the context menu.
- Use defaults in case settings.xml fails loading (not reproducible).
- conf editor support for keepaspect-window.
- Drawing flicker in the command palette (playlist) was fixed.
- Saving window size and position was fixed.
- Some scroll bars where replaced with Windows 10 styled scroll bars,
  complex code used from HandyControl project.
- Some UI elements use rounded corners.
- The recent list can also be shown in the command palette:
  Alt+r script-message mpv.net show-recent #menu: View > Show Recent
- The recent context menu removes the folder info in case of very long paths.
- libmpv shinchiro 2021-08-01


5.4.9.1 Beta (2021-06-23)
=========================

- Fix exception using named pipes.
- The mpv window property keepaspect-window was implemented.
- Everything search removed to keep the core player lightweight,
  it might come back as user script or extension.
- The command palette is integrated into the main window.
- Playlist is shown with the command palette and not using the OSD.
- New media info command: `Ctrl+m script-message mpv.net show-media-info #menu: View > Show Media Info`
- Context menu font render quality fix.
- Context menu and `cycle-audio` command supports external audio and subtitle tracks.
- Fix window size not being saved.
- libmpv shinchiro 2021-06-20


5.4.9.0 (2021-05-29)
====================

- `window-scale 1` does not work correctly in mpv,
  so I've removed support for it and added my own implementation:
  `script-message mpv.net window-scale`.
- The CS-Script library was replaced with my own C# scripting implementation.
- If a player window border is near to a screen border and the window size
  changes, the player windows sticks to that near screen border location.
  Furthermore the `remember-window-position` option remembers a near screen
  border position instead of remembering the window center position.
- Multi monitor fix using different DPI values.
- `start-size` option has new options, see config editor and manual.
- Improved `script-message mpv.net cycle-audio` OSD info.
- The logic for finding the config directory has changed, see manual.
- The dotnet script and extension host was a little redesigned, this breaks
  backward compatibility unfortunately, but I can help fixing existing
  open source code however. Example scripts and extensions were updated.
- Fix console not working due to incorrect mpv.conf value generated
  (script-opts=console-scale=0).
- Settings are stored in the file settings.xml now instead of the Registry.
- Video rotation support added.
- After using the config editor it's no longer necessary to restart mpv.net.
- Improved input editor theming. 


5.4.8.8 Beta (2021-05-09)
=========================

- Improved window scaling.
- Title property implementation.
- Command palette shows commands without assigned menu item.
- The code from the included JavaScript file was ported into the core
  player because JavaScript is currently broken in the builds of shinshiro.
- New option `--command=<input command>`, can be used in combination
  with `process-instance=single` to control mpv.net via command line,
  for instance to create global hotkeys with AutoHotkey.
- New global hotkey feature added using the file global-input.conf.
- The global-media-keys option was removed because global-input.conf
  can be used instead.
- MediaInfo 21.3
- libmpv shinchiro 2021-04-04


5.4.8.7 Beta (2021-03-09)
=========================

- History feature can be configured to ingore defined strings:
  script-opt = history-discard=value1;value2
- Web stream audio and subtitle track selection.
- On Windows 10 1903 and later the default code page was changed to UTF-8.
- Support of --version command.
- File associations and auto-load-folder can be customized with
  video-file-extensions, audio-file-extensions and image-file-extensions.
- Fix menu not showing key '&'.


5.4.8.6 Beta (2020-12-24)
=========================

- Santa hat shown in december. (#216)
- Filename not being always shown in title bar. (#214)
- Improved OSD message when cycling audio.
- DVD audio and subtitle track selection.
- Input keylist can be shown on the command-line with --input-keylist
- Profiles can be shown on the command-line with --profile=help
- Decoders can be shown on the command-line with --ad=help and --vd=help
- Decoders can be shown in the menu under: View > Show Decoders
- Demuxers can be shown in the menu under: View > Show Demuxers
- Audio devices can be shown in the menu under: View > Show Audio Devices
- Audio devices can be shown on the command-line with --audio-device=help
- Protocols can be shown in the menu under: View > Show Protocols
- Allow mpv.net to start from different startup locations
  without showing the setup dialog. (#218)
- libmpv updated to shinshiro 2020-12-20


5.4.8.5 Beta
============

- Load AviSynth DLL from environment variable AviSynthDLL
  in order to support AviSynth portable mode.
- New option global-media-keys (next, previous, play/pause, stop).
- Redesigned PowerShell based setup and setup dialog, it was done
  because of a bug and upcoming chocolately and winget integration.
- Redesigned auto update using different file name, using zip instead
  of 7zip format now, 7zip distribution will shortly get dropped.
- Whenever there is a new startup location, the setup dialog is shown.
- libmpv updated to shinshiro 2020-12-06
- youtube-dl is no longer included, users have to install it
  on their own (put it in the startup or a PATH folder).


5.4.8.4 Beta
============

- Blu-rays with dozens of titles showed all titles in the menu
  which was difficult to choose and extremely slow.
- Blu-ray folder paths are auto detected when received
  from drag & drop and command-line.
- Cycle audio was not working for Blu-ray.
- Message asking if image is BD or DVD in case image is < 10 GB.


5.4.8.3 Beta
============

- Support Wheel_Left and Wheel_Right. (arnesacnussem)
- Default screen was changed from primary to OS default to start
  from the same screen where the File Explorer window is located.
- When mpv.net was started maximized and next was invoked then the
  window state was changed to normal instead of staying maximized.


5.4.8.2 Beta
============

- CLI --shuffle issue fix.
- ISO image files can be opened like any other files, files smaller
  than 10 GB are handled as DVD and larger as BluRay.
- Menu support for BluRay title, audio and subtitle selection.
- Property input-key-list can be shown with: View > Show Keys
- youtube-dl 2020.06.16.1
- libmpv 2020-06-21 shinchiro


5.4.8.1 Beta
============

- fix stdin support


5.4.8.0
=======

- fix learn window of input editor (much work)
- fix black one pixel bar on right side
- fix beep sound when closed from taskbar


5.4.7.4 Beta (not yet released)
============

- the media key issue should now be fixed!
- libmpv and youtube-dl update


5.4.7.3 Beta
============

- new setting media-keys added, can be found in the config editor in the input tab.


5.4.7.2 Beta
============

- another attempt to fix a app command issue. WM_APPCOMMAND (mpv calls this media keys)
  based input is no longer directly passed to mpv but rather handled in mpv.net directly
  translating the native commands to mpv keys and sent via keypress input command to mpv
- another attempt to fix a crash caused by powershell 5.1 not being installed


5.4.7.1 Beta
============

- log error fix, mpv.net does now ignore all log messages because libmpv already
  prints the log messages to the the terminal
- the release script now also outputs x86 beta versions so x86 users can test betas


5.4.7.0
=======

- log error fix
- workaround to support AviSynth portable (ffmpeg blocks loading AviSynth from path env var)
- attempt to fix not reproducible volume input issue
- attempt to fix exception caused by powershell being not available on Win 7


5.4.6.0
=======

- youtube-dl update
- auto update routine fix


5.4.5.1 Beta
============

- extensions no longer need to end with *Extension.dll but rather
  the file name and the directory name must be identical
- text encoding exception fix
- the PowerShell script host is more feature complete, easier to use
  and more efficient, there were however many PowerShell and C# breaking
  changes requrired to make the core more robust and efficient
- Python 2 script host removed, Python 3 support is planned for summer


5.4.5.0
=======

stable release, no changes since the last beta


5.4.4.6 Beta
============

- using start-size=video the window size was not remembered
  after fullscreen mode was left.
- using start-size=video the window can now use the entire
  working area using autofit-larger=100


5.4.4.5 Beta
============

- overhaul of the [webpage](README.md) and the [manual](Manual.md).
- change that possibly could fix a multimedia keyboard volume issue.


5.4.4.4 Beta
============

- with `border=no` the OSC top bar window buttons min, max and close are fully supported.
- anamorphic videos are shown without black bars, the window is resized according to the ascpect ratio.
- PowerShell 5.1 was made optional.
- full implementation for `window-minimized` and `window-maximized`,
  scripts that depend on this like pause-when-minimize.lua are now fully supported.
- fix cycling from maximized to fullscreen and back.


5.4.4.3 Beta
============

- update MediaInfo 20.03
- update libmpv 2020-04-12, it supports vpy playback, read manual or ask in forum
- mpv property `window-maximized` support added, cycling it from input.conf
  is not recommended, use native Windows shortcuts Win+Up, Win+Down
- the mpv.net `start-size` option supports `always` to always remember the window height
- if the window was maximized before fullscreen was entered, it's now set to
  maximized after fullscreen was left
- with `border=no` the OSC did not auto hide after the mouse curser left the window
- the script that modified the seek OSD was removed, it still can be found in the mpv wiki
- certain videos were showed with black bars


### 5.4.4.2

- update: libmpv shinchiro 0.32.0-258-g281f5c63c1
- update: youtube-dl

- new: d3d11va-zero-copy setting added to conf editor
- new: hdr-compute-peak  setting added to conf editor
- new: flag cli switches support now `--no-flag` in addition to `--flag=no`
       https://mpv.io/manual/master/#usage
- new: cli switches can also start with single `-` instead of double `--`
       https://mpv.io/manual/master/#legacy-option-syntax
- new: PowerShell script host was completely rewritten, events can be assigned
       by using `Register-ObjectEvent`, the scripting wiki page was updated
       https://github.com/mpvnet-player/mpv.net/wiki/Scripting#powershell
- new: Context Menu > View > Show Profiles
       https://github.com/mpvnet-player/mpv.net/blob/master/mpv.net/Resources/input.conf.txt#L147
- new: Context Menu > View > Show Properties
       https://github.com/mpvnet-player/mpv.net/blob/master/mpv.net/Resources/input.conf.txt#L148
- new: Context Menu > View > Show Commands
       https://github.com/mpvnet-player/mpv.net/blob/master/mpv.net/Resources/input.conf.txt#L149
- new: config editor tab is now remembered
- new: osd-duration setting added to config editor and default mpv.conf
- new: external console replaced with internal console, in case mpv.conf is missing it's
       generated with correct Hight DPI font size scale settings.
       `script-opts=console-scale=<dpiscale>`
       https://github.com/mpvnet-player/mpv.net/blob/master/mpv.net/Resources/input.conf.txt#L150
       https://mpv.io/manual/master/#console
- new: blue color in dark theme is now less intense
       https://github.com/mpvnet-player/mpv.net/blob/master/Manual.md#color-theme
- new: menu item 'View > Show Progress' (p key) to show progress bar
       https://github.com/mpvnet-player/mpv.net/blob/master/mpv.net/Resources/input.conf.txt#L146
- new: `script-message mpv.net playlist-first`, unlike mpv does not
       restart if the first file is already active
       https://github.com/mpvnet-player/mpv.net/blob/master/mpv.net/Resources/input.conf.txt#L44
- new: if mpv.net is started from the terminal and an error happens then the error
       is printed to the terminal instead of shown with a message box
- fix: update routine did only work when mpv.net was located in 'Program Files'
- fix: fatal errors were ignored and only seen in the terminal, now a message box is shown
- fix: when start-size=video was used then enlarging or shrinking the window size was broken

### 5.4.4.0

- new: forecolors in the dark theme are slightly darker now
- new: readme/website and manual were improved
- new: source code includes now the release script to build the archives and setup files
- new: the history feature now uses the full path
- new: install via Scoop and Chocolatey added to readme/website (Restia666Ashdoll)
- new: update check, it must be enabled first in the conf editor under General
- new: update feature, requires PowerShell 5 and curl,
       an up to date Windows 10 system has both included.
       Main menu (input.conf) must be reset or updated manually ([defaults](https://github.com/mpvnet-player/mpv.net/blob/master/mpv.net/Resources/input.conf.txt))

- update: libmpv shinchiro 2019-11-10 

- fix: often the OSC was shown when fullscreen was entered
       or on app startup, this is now suppressed
- fix: the file association routine uses no longer 'Play with mpv.net' for the
       default open verb caption because it doesn't support multi selection,
       it shows now only Open, the manual explains how to get multi selection
       in File Explorer, read about it [here](https://github.com/mpvnet-player/mpv.net/blob/master/Manual.md#open-with)
- fix: x86 builds had an older version included because
       of a misconfiguration in the solution file

### 5.4.3.0

- new: the color themes can now be customized ([manual](https://github.com/mpvnet-player/mpv.net/blob/master/Manual.md#color-theme))
- new: three new sections were added to the [manual](https://github.com/mpvnet-player/mpv.net/blob/master/Manual.md):
       1. [Color Theme](https://github.com/mpvnet-player/mpv.net/blob/master/Manual.md#color-theme)
       2. [Hidden and secret features](https://github.com/mpvnet-player/mpv.net/blob/master/Manual.md#hidden-and-secret-features)
       3. [External Tools](https://github.com/mpvnet-player/mpv.net/blob/master/Manual.md#external-tools)

- fix: window restore from maximized and from minimized was broken
- fix: it's possible to multi select files in File Explorer and press
       enter to open the files, this did however only work when the
	   auto load folder feature was disabled or the shift key was
	   pressed (blocks auto load folder). Now it should also work
	   without shift key and with auto load folder being enabled

- update: libmpv shinchiro 2019-10-27
- update: youtube-dl 2019-10-31

### 5.4.2.1 Beta

- pressing shift key suppresses auto-load-folder
- switch --queue added, this will not clear the playlist but append
  and it will suppress auto-load-folder. To get a 'Add to mpv.net playlist'
  context menu item in explorer with multi selection support use my
  [Open with++](https://github.com/stax76/OpenWithPlusPlus#add-to-mpvnet-playlist) shell extension, as far as I know multi selection
  can not be done using the Registry but only via shell extension
- window-size mpv property support added ([default bindings](https://github.com/mpvnet-player/mpv.net/blob/master/mpv.net/Resources/input.conf.txt#L137))
- the config editor keeps profiles and comments in mpv.conf intact!
- the options in the config editor are better organized

### 5.4.2

- new: the [scripting wiki page](https://github.com/mpvnet-player/mpv.net/wiki/Scripting#powershell) was improved
- new: Toggle Shuffle has been added to the menu defaults
- new: for URLs the media title is shown in the title bar and in the info command
       instead of displaying the URL, mpv.conf defaults were changed to use
       [protocol.https] osd-playing-msg = '${media-title}'

- fix: on the very first start volume was set to 0 and mute was set to yes
- fix: there was a sound when closed from taskbar
- fix: the log feature was not working
- fix: clipboard monitoring removed because it was causing to many issues
- fix: restore resulted in collapsed window when maximized = yes was used

- update: libmpv shinchiro 2019-10-06
- update: youtube-dl 2019-10-01

### 5.4.1.1

- a issue with the taskbar-progress feature was fixed
- improved PowerShell scrip host

### 5.4.1

- fix ArgumentOutOfRangeException

### 5.4

- added taskbar-progress implementation
- added new setting to start with maximized window
- long file paths work now even if not enabled by the OS
- fixed history being written even when history file wasn't created prior
- libmpv updated to shinchiro 2019-08-31

### 5.3

- added new feature: Open > Open DVD/Blu-ray Drive/Folder...
- the default of remember-volume has been set to yes
- scale, cscale, dscale defaults have been set to spline36,
  profile=gpu-hq is not used in the defaults because it starts very slow
- new menu items have been added to navigate to the first and
  last playlist position, key bindings: Home, End
- new config setting recent-count added, amount of menu items
  shown under 'Open > Recent'
- in the config dialog the description for keep-open was corrected
  because unlike mpv, mpv.net will never terminate automatically
- there was a rare occasion where the mpv.net logo wasn't shown
- fix excessive memory usage using `osd-scale-by-window = no`
- mpv setting osd-scale-by-window added to config dialog

### 5.2.1

- fixed race condition causing various features to fail

### 5.2

- bug fix for single-instance not working with unicode filenames
- bug fix for logo not shown on start
- osd-visibility.js script was removed because the OSC uses too much memory
- youtube-dl was updated
- libmpv was updated to shinchiro 2019-08-04
- in case mpv.net was started from a terminal it sets now the mpv property input-terminal to yes,
  this means mpv.net will now receive and handle input keys from the terminal
- certain command-line properties didn't work (input-terminal, terminal, input-file,
  config, config-dir, input-conf, load-scripts, script, scripts, player-operation-mode)
- the about dialog shows now the mpv version and build date
- the dialog that asks for a config folder has now a cancel option

### 5.1

- many [wiki pages](https://github.com/mpvnet-player/mpv.net/wiki) were improved
- the logo/icon had a very small cosmetic change
- the help in the context menu was improved,
  for quick access consider the command palette (F1 key)
- config options specific to mpv.net are now available from the command-line
- the input editor no longer has known limitations, 'alt gr' and ctrl+alt are working now
- the help in the input editor was simplified and the filter logic was improved
- fixed issue in file associations causing mpv.net not to appear in OS default apps
- 'Tools > Manage File Associations' was replaced by 'Tools > OS Setup',
  it has now a feature to add and remove mpv.net to and from the Path
  environment variable and the OS default apps settings can be opened (Win 10 only)
- startup folder and config folder being identical was causing a critical issue
  as mpv.net was loading extensions twice and scripts four times, now identical
  folders are no longer permitted
- error messages are shown when unknown scripts and extensions are found in the startup folder
  because user scripts and extensions are supposed to be located in the config folder instead
- changing from maximized to fullscreen did not work
- the search field in the config editor was not always remembered
- new setting remember-volume added, saves volume and mute on exit
  and restores it on start.
- it's now enforced that mpv properties on the command-line and in
  the mpv.conf config file are lowercase, if not a error is shown
- gpu-api vulkan was not working if media files were opened via
  command-line (that included Explorer)
- new setting minimum-aspect-ratio added, minimum aspect ratio for the window,
  this was previously hard coded to 1.3
- new setting auto-load-folder added, for single files automatically load
  the entire directory into the playlist, previously this was forced,
  now it can be disabled
- new setting themed-menu added, follow theme color in context menu,
  default: no. UI related settings have now a separate UI tab in the config editor

### 5.0

- [changed icon design](https://github.com/mpvnet-player/mpv.net/blob/master/img/mpvnet.png)
- libmpv was updated to shinchiro 2019-07-14
- new or improved config editor settings: screenshot-directory,
  screenshot-format, screenshot-tag-colorspace, screenshot-high-bit-depth,
  screenshot-jpeg-source-chroma, screenshot-template, screenshot-jpeg-quality,
  screenshot-png-compression, screenshot-png-filter
- mpv.conf preview feature added to config editor, it previews the mpv.conf content
- in the entire project the term addon was replaced with the term extension,
  unfortunately this will break user extensions. The reason for this drastic
  change is that there exist too many different terms, addons, addins,
  extensions, modules, packages etc.. mpv.net follows Google Chrome as the worlds
  most popular extendable app, Chrome uses the term Extension.
- a thread synchronization bug was fixed, the shutdown thread was aborted
  if it was running more than 3 seconds, this caused the rating extension
  to fail if it was waiting for a drive to wake up
- a new JavaScript was included to show the playlist with a smaller font size,
  the script is located at startup/scripts
- terminal support added using mpvnet.com !
- script engine performance and error handling was improved
- the [scripting wiki page](https://github.com/mpvnet-player/mpv.net/wiki/Scripting) was improved
- the C# scripting host extension was converted from VB to C# because it's not
  only used for hosting but I also use it now to code and debug script code
- there was a copy paste bug in the file association feature resulting in keys
  from mpv being overwritten instead of using mpv.net keys. Thanks to floppyD!
- there was a exception fixed that happened opening rar files
- instead of using the OS theme color there are now default colors
  for dark-color and light-color

### 4.7.7

- on Win 7 the theme color was hardcoded to DarkSlateGrey because
  WPF was returning a bad color on Win 7, this was fixed by reading
  the theme color from the Registry on Win 7. If the theme color
  is identical to the background color it's corrected
- dark-color setting was added to overwrite the OS theme color used in dark mode,
  find the setting on the General tab
- light-color setting was added to overwrite the OS theme color used in non dark mode,
  find the setting on the General tab
- various changes regarding input handling, multi media keys and
  mouse forward/backward were successfully tested
- it's now possible to use a custom folder as config folder,
  A TaskDialog shows five options: 1. appdata mpv.net, 2. appdata mpv (shared with mpv),
  3. portable_config, 4. startup, 5. custom
- slightly increased startup performance, start-threshold setting added.
  Threshold in milliseconds to wait for libmpv returning the video resolution
  before the window is shown, otherwise default dimensions are used as defined
  by autofit and start-size. Default: 1500
- autofit-smaller setting added. Minimum window height in percent. Default: 40%
- autofit-larger setting added. Maximum window height in percent. Default: 75%

### 4.7.3

- fix cursor showing load activity on startup
- added file size and type to info command using audio files
- added image format support to the info command, to file
  association management, to folder loading, to Everything
- readme/github have a updated features and architecture section

### 4.7.1

- few layout problems were fixed, autosize for instance did not work

### 4.7

- remember-height was replaced with start-size, when start-size is set
  to video the main video starts directly with the native video size,
  before it was starting with the autofit size first and was only
  afterwards resized to the native video size
- on exit the window location can be saved with remember-position
- in the learn window of the input editor underscores were stripped
  because they have a special meaning in WPF labels 
- fix for keys/input not working for MBTN_LEFT_DBL, MBTN_BACK, MBTN_FORWARD
- in the learn window of the input editor support was added for
  mouse left, mouse left double, mouse mid, mouse forward, mouse back
- libmpv was updated to shinchiro 2019-07-07
- when border is none it wasn't possible to minimize the window from
  the task bar because this is the WinForms default behavier. This
  was fixed by calling Spy++ to the rescue and adding WS_MINIMIZEBOX
  in CreateParams

### 4.6

- fix for middle mouse button not working
- fix of logo overlay using a huge amount of memory (thx for the [ghacks article](https://www.ghacks.net/2019/07/05/a-look-at-mpv-net-a-mpv-frontend-with-everything-integration/))
- fix config dialog showing a message about app restart without reason
- when multiple files are selected in File Explorer and enter is
  pressed, the files are opened as selected, the order is random though
  because Explorer starts multiple mpv.net processes concurrently
- libmpv was updated to shinchiro 2019-06-30
- the [mpv.conf defaults](https://github.com/mpvnet-player/mpv.net/blob/master/mpv.net/Resources/mpv.conf.txt) were changed to show a larger OSC
- in case a file is opened that has a aspect ratio smaller then 1.2 then
  the window size will use a aspect ratio of 1.8
- new JavaScript script osc-visibility.js included in the distribution
  under startup\scripts. It sets the OSC to be always on for audio files
  and auto for non audio files

### 4.5

- opening a URL manually no longer uses a input box but uses the clipboard directly
- the manifest was missing the company attribute which caused
  mpv.net not appearing in the 'Open with' menu of the File Explorer,
  thanks to 44vince44 for pointing this out!!!
- new Python and C# script examples were added to the wiki and the scripting and
  extension documentation was improved
- invalid command-line arguments were ignored, now an error message is shown
- a description on how to start mpv.net from Google Chrome was added to the
  manual, it's useful to play videos from sites like YouTube, find the
  description [here](https://github.com/mpvnet-player/mpv.net/blob/master/Manual.md#chrome-extension)
- new config setting remember-height added to remember the window height,
  otherwise the video's native resolution is used
- support for protocols other then http added

### 4.4

- clipboard-monitoring was replaced by url-whitelist:
  Keyword whitelist to monitor the clipboard for URLs to play.
  Default: tube vimeo ard zdf 
- some settings like colors didn't work because enclosing quotes were missing
- when single process queue is used the folder is no longer loaded
- the playlist is never cleared whenever the control key is down but
  files and URLs are appended instead
- powershell script hosting bugs were fixed and a new powershell example script
  was added to the [scripting wiki page](https://github.com/mpvnet-player/mpv.net/wiki/Scripting#powershell)
- the menu entry for the command palette was renamed to 'Show All Commands' and
  the default key binding was changed to F1 which is also the default in VS Code
- the default key binding of the Everything media search was changed to F3
- support for the mpv property 'border' was added to the config editor
  to show/hide the window decoration (titlebar, border). A toggle menu item and
  key binding (b) was added as well ([Default Binding](https://github.com/mpvnet-player/mpv.net/blob/master/mpv.net/Resources/input.conf.txt#L135))

### 4.3.1

- there was a old bug setting the screen property

### 4.3

- there was new bug in file association feature

### 4.2

- the help and layout in the config editor was improved
- clipboard monitoring for URLs can be disabled in the settings
- the context menu has a new feature: Open > Add files to playlist,
  it appends files to the playlist [(Default binding)](https://github.com/mpvnet-player/mpv.net/blob/master/mpv.net/Resources/input.conf.txt#L33)
- a setting was added to force using a single mpv.net process instance

### 4.1

- drag & drop support for subtitles was added
- libmpv was updated
- command-line support for stdin and URLs was added
- there was a crash happening when the player is
  minimized in the taskbar

### 4.0

- on the start screen the mpv.NET icon is shown instead of the mpv icon,
  feedback and contributions regarding the icon are welcome! The paint.net
  pdn and png source is located [here](https://github.com/mpvnet-player/mpv.net/tree/master/img)
- everytime only one file is opened the complete folder is loaded in the playlist
- the info command (i key) shows the audio format
- new options osd-font-size, sub-font, sub-font-size
- new color options with dedicated GUI support: sub-color, sub-border-color, sub-back-color
- the config editor no longer shows the command-line switches
- the github start page was greatly improved 
- the setup.ps1 PowerShell script was greatly improved in regard of error handling and readability
- a [manual to mpv.net](Manual.md) was created

### 3.7

- new icon design, probably better then before but still too simple
- the radio buttons in the config editor have now a Windows 10 like design,
  they are larger and use the Windows theme color

### 3.6.1

- there was a bug causing an exception if both the input editor and config editor
  is opened, as soon as one is opened, the other can't be opened

### 3.6

- playing files from rar archives caused an exception
- there was a bug that caused underscores beeing removed from input like MBTN_LEFT_DBL
- the search clear button in the input editor had a render issue in dark mode
- new search feature added to search and play media files, requires
  [Everything](https://www.voidtools.com) to be installed. [Default Binding](https://github.com/mpvnet-player/mpv.net/blob/master/mpv.net/Resources/input.conf.txt#L29)

### 3.5

- when the main windows gets activated and the clipboard content starts with http
  mpv.net will ask to play the URL, previously this was restricted to YouTube URLs
- Python script errors show line and column whenever it is supported by IronPython
- if conf files exist in the startup directory mpv.net will use the startup
  directory as config directory instead of creating default conf files in appdata
- renamed commands are handled now by migration code instead of being broken

### 3.4

- new feature added to manage file associations from within the app. It can be found in the menu at: Tools > Manage... [Default Binding](https://github.com/mpvnet-player/mpv.net/blob/master/mpv.net/Resources/input.conf.txt#L149)
- new zip download option added
- new x86 download option added