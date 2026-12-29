# remote-playback-resume Specification

## Purpose

为 mpv.net 的远程媒体库（SMB、WebDAV、FTP、SFTP）提供跨重启一致的逻辑播放记录、统一最近播放入口、应用层播放进度与轨道恢复、先起播后异步补齐同目录队列与外挂字幕，以及删除源/离线容错行为。

## Requirements

### Requirement: 逻辑远程播放标识与最近播放记录
系统 SHALL 将通过远程媒体库发起播放的任意协议媒体（SMB、WebDAV、FTP、SFTP）以无凭据的稳定逻辑标识 `mpvnet-remote://<sourceId>/<encodedPath>|<displayTitle>` 写入最近播放列表，不得在记录中保存任何用户名、密码、密钥或临时本地代理地址；路径各段 MUST 经过 URL 编码以避免文件名包含 `|` 等分隔符时破坏解析。系统 MUST NOT 将直接从操作系统外部打开的普通本地文件或普通 UNC 网络路径改写为 `mpvnet-remote://`。

#### Scenario: 远程媒体库播放写入统一逻辑标识
- **WHEN** 用户在远程媒体库中播放 WebDAV、FTP、SFTP 或 SMB 媒体文件（含文件名包含 `|`、空格或非 ASCII 字符）
- **THEN** 最近播放列表记录 `mpvnet-remote://<sourceId>/<encodedPath>|<displayTitle>`，且不包含任何凭据与 `127.0.0.1` 随机代理 URL

#### Scenario: 远程播放列表自动切集更新记录
- **WHEN** 当前远程播放列表（无论代理协议还是 SMB）自动或手动切换到同目录的下一集
- **THEN** 最近播放列表顶部更新为新播放集对应的 `mpvnet-remote://<sourceId>/<encodedPath>|<displayTitle>` 条目

#### Scenario: 外部直接打开的普通 UNC 路径保持原行为
- **WHEN** 用户直接从 Windows 资源管理器或命令行打开普通 UNC 路径（未通过远程媒体库发起）
- **THEN** 最近播放列表保留原始 UNC 路径，不被改写为 `mpvnet-remote://`

### Requirement: 统一最近播放入口支持远程记录
系统 SHALL 在启动自动续播（`resume-last`）、右键「最近文件」菜单、命令面板最近列表以及空窗按空格续播四个入口统一支持 `mpvnet-remote://` 记录的解析与起播；右键菜单与命令面板在按住 `Ctrl` 时 SHALL 以追加方式加入当前播放列表。

#### Scenario: 启动自动续播恢复最新远程媒体
- **WHEN** 开启 `resume-last` 且无命令行文件参数启动应用，最新一条有效最近播放记录为 `mpvnet-remote://`
- **THEN** 应用按对应远程源自动起播该文件（SMB 协议须先重建会话认证，WebDAV/FTP/SFTP 须先注册本地代理流）

#### Scenario: 手动入口播放与追加远程记录
- **WHEN** 用户通过右键「最近文件」菜单、命令面板最近列表点击 `mpvnet-remote://` 条目，或在空播放列表时按空格键
- **THEN** 应用解析逻辑标识并启动对应远程媒体播放；若点击菜单或命令面板时按住 `Ctrl`，则将其追加到现有播放列表

#### Scenario: 远程源已删除时启动续播不顺延
- **WHEN** 开启 `resume-last` 空启动，最新一条最近播放记录是 `mpvnet-remote://` 且其 `sourceId` 在远程源配置中已不存在
- **THEN** 自动续播立即终止并保持空闲界面，MUST NOT 顺延尝试播放更早的历史记录

#### Scenario: 远程源已删除时手动点击仅非阻塞提示
- **WHEN** 用户在右键「最近文件」菜单或命令面板手动点击已删除远程源对应的 `mpvnet-remote://` 条目（或空窗按空格命中该条目）
- **THEN** 播放器仅显示非阻塞 OSD 提示说明远程源不存在，MUST NOT 弹出阻塞对话框或崩溃

#### Scenario: 远端离线或鉴权失败仅非阻塞提示
- **WHEN** 续播或手动打开 `mpvnet-remote://` 时远端不可达、请求超时或认证失败
- **THEN** 播放器仅显示非阻塞 OSD 提示错误信息并保持可响应状态，MUST NOT 弹出阻塞对话框或崩溃

### Requirement: 应用层播放进度与轨道持久化（不依赖 mpv watch_later MD5）
系统 SHALL 按逻辑键 `(sourceId, remotePath)` 在应用层持久化托管远程媒体的播放状态（至少包含 `PositionSeconds`、`Aid`、`Sid` 与 `ExternalSubtitleName`）至配置目录下的 `remote-playback-state.xml`；系统 MUST NOT 依赖 mpv 原生 `watch_later/<MD5>` 机制来保存或恢复托管远程媒体的进度，且 MUST 抑制 mpv 为托管远程媒体写入无效的 `watch_later` 孤儿文件。状态持久化 MUST 尊重全局 `save-position-on-quit` 配置（默认开启）。

#### Scenario: 多时机保存播放状态
- **WHEN** 托管远程媒体在播放中暂停、手动或自动切集、达到定期节流间隔，或用户通过关闭窗口、`q`、`Shift+Q` 退出应用
- **THEN** 系统将当前 `(sourceId, remotePath)` 对应的播放位置、音轨 ID、字幕轨 ID（以及外挂字幕文件名，如有）原子写入 `remote-playback-state.xml`

#### Scenario: 跨重启恢复进度与轨道且不被 slang 覆盖
- **WHEN** 用户通过 `resume-last`、最近文件入口或远程媒体库重新播放已有保存状态的远程文件
- **THEN** 播放器从已保存的 `PositionSeconds`、`Aid` 与 `Sid` 恢复，且若存在已保存的字幕选择，MUST NOT 被 `slang` 自动字幕偏好逻辑覆盖

#### Scenario: 恢复外挂字幕与显式关闭字幕
- **WHEN** 已保存状态记录了外挂远程字幕文件名，或记录了显式关闭字幕（`sid=no`）
- **THEN** 后台异步加载到同名外挂字幕后系统 SHALL 以选中模式激活该字幕；若保存为 `sid=no`，系统 MUST NOT 自动重新启用任何字幕

#### Scenario: 自然播完清除断点
- **WHEN** 托管远程媒体自然播完（`END_FILE` 原因为 `EOF`）
- **THEN** 系统清除该文件保存的断点位置，下次重新播放该文件时从头开始

#### Scenario: 代理播放不产生随机 URL 的 watch_later 孤儿文件
- **WHEN** 播放托管的远程媒体并退出应用
- **THEN** 配置目录 `watch_later/` 下不会新增对应该随机本地代理 URL 的进度文件

### Requirement: 先起播、后异步补齐同目录队列与外挂字幕
系统在起播 `mpvnet-remote://` 时 SHALL 立即加载目标视频，不得等待远端父目录列举完成。目标视频发起加载后，系统 SHALL 在后台异步列举父目录，并在确认播放代际仍匹配且当前播放目标未切换后，按现有配置补齐匹配的外挂远程字幕与同目录播放列表。

#### Scenario: 起播阶段不阻塞于目录列举
- **WHEN** 播放 `mpvnet-remote://` 远程媒体且父目录包含大量文件或响应较慢
- **THEN** 系统先完成目标视频的认证/代理注册并立即发起播放，不阻塞等待列目录返回

#### Scenario: 后台补齐外挂字幕与同目录队列且不重复
- **WHEN** 后台父目录列举成功返回，且播放代际仍匹配当前文件
- **THEN** 若启用自动加载外挂字幕，系统挂载匹配当前视频的外挂远程字幕（命中已保存外挂字幕名时以选中方式加载）；若启用自动加载同目录且当前播放列表仅含 1 项，系统按顺序补齐同目录媒体并校正当前项位置，且 SMB 路径 MUST NOT 与既有目录自动加载逻辑产生重复条目

#### Scenario: 快速切集时丢弃过期后台结果
- **WHEN** 后台列目录尚未返回时用户已切换到另一个文件
- **THEN** 先前后台任务的返回结果被代际校验丢弃，MUST NOT 向新文件挂载旧外挂字幕或污染新播放列表
