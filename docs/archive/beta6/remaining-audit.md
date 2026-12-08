# 流光影院全仓审计：beta6 后续未完成清单（归档）

> 状态日期：2026-12-08
> 原始审计：`code_audit_report.md`（Antigravity 只读全仓审计）
> 当前状态：beta6 已按要求撤回，本文中的后续工作**尚未完成，也不属于当前 beta5**。清单仅作为后续重新立项的输入。

## 1. 撤回记录与当前状态

- 2026-12-08 已删除 beta6 的 GitHub Release、远端标签和对应发版资产；`v2.2.2-beta.6` 复查为 404。
- 远端 `main` 已通过非强推的撤回/归档提交 `5d61ba45`、`797d5a28` 恢复到 beta5 内容树 `eae6da60bffb7f35ac9b48549cf22d14123c45ec`；历史仍保留 beta6 提交，但当前代码不含其改动。
- beta5 标签 `v2.2.2-beta.5`（`c6f0284`）及发行版保留；本地 `main` 已对齐远端归档提交。
- 回退后 Release x64 构建验证通过：0 警告、0 错误。
- 撤回前的 42 个未提交 beta6 后续修改已连同受控源码改动一并丢弃；仅保留归档文档和用户原有未跟踪文件。
- 以下“发布时验证”仅记录 beta6 当时结果，不能用于证明当前 beta5 已包含这些修复：629 项发布回归、6 组核心 Java 回归、19 项 Relay 测试、安装/升级/文件锁、WinUI 空壳与页面导航冒烟、L3 深度安全审查。原 beta6 默认空壳、缺少仓库地址提示等改动也已随版本撤回。

## 2. 暂停前已继续完成但尚未验证的修改

以下修改已写入工作区，需先编译和回归，不能仅凭代码审查视为完成：

- HLS `#EXT-X-STREAM-INF` 与 URI 之间空行/注释兼容；UDF 描述符溢出与 `Seek(ulong)` 回绕修复。
- 防休眠降级调用迁移到同一专用 Win32 线程；UPnP 单 IP 订阅上限与慢订阅超时。
- LiveViewModel 加载代际、重复过滤与 disposed 防护；CloudDriveViewModel 空账号/空目录保护。
- `SourceHttpClient` 合法 EOF 钳位 206、响应预分配上限、POST UserInfo 拦截。
- 弹幕关键词空格/逗号保留、正则大小写去重、爱壹帆配置快照、文本及 Emoji 清洗。
- 重复 JSON 键和 `"list": null` 规范化；`player_aaaa` 使用真实 JSON 读取器；ES import 非回溯、XBPQ 正则超时隔离。
- 盘搜 CTS 退出等待、原生站点恢复优先级与有限黑名单、资源包后台异常观察。
- 云盘/脚本/搜索缓存容量淘汰、百度转存优先读取持久化结果。
- 部分原生提供者自定义域名、共享请求头副本、AngleSharp 文档释放、CryptoJS 二进制密钥/IV 表示。

## 3. 尚未解决的缺陷清单

### P0 / P1 仍需跟进

| 编号 | 模块 | 剩余问题与下一步 |
| --- | --- | --- |
| P0-1 | PlayerService | 异步 `Func<Task>` 原生锁已修复，但 ISO 打开和远端 `Parse` 仍在 `_nativeGate` 内执行；需把网络探测移出门锁并加入代际取消守卫。 |
| P1-A2 | PlayerService / EnhancedVideoRenderer | `_coreSync` 与 `_nativeGate` 仍未完全统一；回调挂载/卸载仍可能经 UI 线程直接进入 LibVLC。 |
| P1-A6 | MediaColorProbe | 尾置 `moov` 的 4K SDR/VUI 分辨率保留、MKV 按 EBML 结构遍历仍未完成。 |
| P1-B14 | JsSpiderClient local | 已做站点隔离、键值上限与原子写，尚未实现防抖批量落盘。 |
| P1-C23 / P2-21 | CloudMediaProxy | 预取重试 `Content-Length`、异常缓冲释放、并发刷新、Dispose 幂等及 DASH 子路径向上穿越仍需收尾。 |
| P1-D30 | UI async void | 当前扫描仍有约 89 个 `async void`，并非全部有边界异常处理；需逐文件补齐而非只依赖全局 Dialog 互斥。 |
| P1-D32 | MediaServerDialog | 地址/密码修改已使测连失效，但关闭对话框时仍未取消在途测连。 |
| P1-D35 | UI/Cloud | 多处 `SemaphoreSlim` / CTS 跨所有者释放仍需逐文件审查；CloudLoginCoordinator 仅改为不提前 Dispose，尚未完成统一所有者治理。 |
| P1-D37 | DiagnosticBundle / Diagnostics | 正斜杠、双反斜杠、URL 编码、8.3 短路径、用户名/计算机名及更多密钥形态的脱敏仍需补齐。 |
| P1-E38 | MediaServerService | 301/302/303 的方法转换语义尚未完整实现；带 Body 的跨源重定向已拒绝。 |
| P1-E40 / P2-40 | AppUpdateService | 镜像脏断点、估算体积续传、分段总长/并发状态/取消重试、UAC 取消后的安装尝试状态仍未闭环。 |
| P1-E44 | LocalMedia / Database | 既有 SQLite `folder` 的 `COLLATE NOCASE` 迁移尚未完成；仅新表声明已覆盖。 |
| P1-E45 | NasShareConnector | 空密码和 1219 已修复；同共享路径并发连接合并与阻塞 SMB 超时线程治理未完成。 |
| P1-E46 | ProcessAudioLoopbackCapture | `AUDCLNT_E_DEVICE_INVALIDATED` 后自动重建采集设备仍未实现。 |
| P1-E47 | SourceConfigService | `BackupUrl` 重导保留、多仓本地目录残留、AES Format A 换行兼容、仓库 ID 规范化仍需修复。 |
| P1-F51 | 发布 CI | 只完成 6 组核心 Java 回归；完整 15 组适配回归及外部资源 CI 门禁未跑通/未验证。 |

### P2：播放、弹幕与媒体解析

| 编号 | 模块 | 剩余问题与下一步 |
| --- | --- | --- |
| P2-1 | EnhancedVideo.hlsl | `Source1` 色度采边、`subPhase` 编码/可视域混用、`upscaleRatio` 未除以 `ContentScale` 的算法问题仍需专项修正与像素回归。 |
| P2-3 | HttpRangeIsoStream | UDF 溢出和 Seek 已修，但读取过程的 HTTP 重定向处理仍需补齐并验证资源释放。 |
| P2-14 | VOD JSON | 通用 Cms/RepoPack/Spider 已规范化，但 Guazi、Hanju、Ygp 及其他原生提供者的畸形 JSON 仍需逐文件审查。 |
| P2-16 | 原生 URL | 协议相对 URL 与未保护 `new Uri(...)` 在 Wogg、Gimy、Hanju、Xb6v 等路径仍需统一同源校验。 |
| P2-17 | UniversalProtocol | AList 状态码校验及剩余原生协议边界仍需检查。 |
| P2-19 | 资源释放/缓存 | 其他 HTML 提供者、加密转换、Wogg/Ali 等缓存仅部分完成；需做全量资源审计。 |
| P2-23 | DnsResolverService | UDP 超时后的底层 Socket 取消与异常观察尚未完成。 |
| P2-24 | ImageCacheService | 写盘队列有界化、关闭 CTS、过期 `.tmp` 清理、MP4 `ftyp` 误判图片仍未完成。 |
| P2-25 | AliCloudProvider | 关键词含 `" match "` 的搜索 400、备份盘分页丢失尚未修复。 |
| P2-27 | CloudLoginService | 夸克重定向 Cookie、UC `CookieException`、JSONP `JsonException` 边界尚未补齐。 |
| P2-28 | LiveArchive | `{utc}` 时区偏移、`append` 路径模板、`default` 相对 Playlist 的解析尚未修复。 |
| P2-30 | GitHubMirrorService | URL 裁剪与默认端口校验尚未补齐。 |

### P2：UI / ViewModel / 生命周期

| 编号 | 模块 | 剩余问题与下一步 |
| --- | --- | --- |
| P2-32 | VodViewModel | `_sourceAggCts` 代际、取消遗漏、其他 `_suppressSelection` 的 `try/finally`、`OnConfigChanged` disposed 检查仍需完成。 |
| P2-33 | VodCardViewModel | 复用卡片陈旧元数据覆写及高低优先级加载竞争未处理。 |
| P2-36 | LibraryViewModel / SettingsViewModel | 媒体库打开取消/切服守卫、错误横幅复位、命令异常边界仍未完成。 |
| P2-37 | PlayerViewModel | 实时字幕事件解绑与代际守卫、切集取消误报“播放器响应较慢”仍需修复。 |

### P2：核心服务、数据库、模型与脚本

| 编号 | 模块 | 剩余问题与下一步 |
| --- | --- | --- |
| P2-39 | MediaServerService | 多 `propstat` 选择、双重 URL 解码、前缀边界、403 回退、NAS 根路径、UserInfo 与无上限响应读取仍需处理。 |
| P2-41 | DatabaseService | 旧库键大小写一致性、`VACUUM` 锁冲突、非 HTTP `UserInfo` 清理仍需处理。 |
| P2-43 | CleanupService | 临时目录按 `LastWriteTime` 误删解压中文件、扩展名大小写、字幕清理范围及 `update-error.log` 漏清仍需修复。 |
| P2-44 | SourceConfigService | 同 P1-E47 的仓库配置遗留项。 |
| P2-45 | AI / Models / LocalMedia | 字幕缓存哈希参数、`endMs` 钳位、VerifyApiKey 取消、NormalizeTimeline 微间隔、EpisodeTiming 溢出/共享范围、PlaybackParsing `$url`、PersistedModels 防护、WatchedEpisode 旧状态、UNC UI 阻塞及侧车截断仍需处理。 |
| P2-46~49 | Java / Android / DEX | 大量修改已写入并通过 Maven 与 6 组核心回归，但完整 15 组适配回归尚未执行，磁盘缓存与 DEX 边界不能据此宣布全部完成。 |
| P2-51 | 构建/发布 | 完整 Java 15 组 CI、交互 `/PORTABLE`、卸载大小/回退版本、严格类型与可复现构建仍需验证；当前只验证了完整安装、升级、文件锁与启动速度。 |

### P3：低危但尚未完成

- `MusicPlayerSurface` 活跃行回收时的 `1.022x` 缩放保持。
- `EnhancedVideoRenderer` 被动 P010 HDR/DV5 缩略图色彩矩阵。
- `WindowTray` 的 `SetLastError` 与 `NIF_SHOWTIP` 回退保留。
- `DialogKit` / `PlayerPage` 局部深色主题资源查找。
- `UpdateDialog` 取消下载时的 `args.Cancel = true`。
- `LibraryPoster` 命令式赋值覆盖 XAML Binding。
- `JavaWindowsPaths` 崩溃遗留目录的启动清理。
- `SiteSessionStore` 的 `IdnHost` 归一化、DB 瞬时故障负缓存、`max-age=0` 精确解析。
- `CastNetwork.DisposeAsync` 异常时保证 `_host.StopAsync` 执行。
- RepoPack 构建脚本的严格类型、`updatedAt` 可复现性及 `--sync-assets` 联动 `TV.csproj`。

## 4. 性能、内存与架构优化未完成项

### 启动与热路径

- `MainViewModel` / `PlayerViewModel` 的首帧 Lazy 初始化尚未真正解耦；`SettingsViewModel` 搜索创建判断未完成。
- `CardHoverTracker` / `MotionService` 仍在交互前预建 Composition 视觉树。
- `EnhancedVideoRenderer` 的 `Unsafe.WriteUnaligned`、弹幕 `SearchValues`、DanDanPlay 双字符打包、歌词视觉对象复用未完成。
- XBPQ 规则 TTL 缓存、RepoPack 内置 JS 文本缓存、`SharedRequests` 创建者单次 continuation、诊断包后台压缩、清理批处理、SourceConfig 明文快路径、LocalRepositoryStorage 累计字节统计尚未完成。

### 资源与缓存

- `_opaque` GCHandle、部分 SemaphoreSlim/CTS、ProcessAudioLoopbackCapture 环形缓冲、无头 LibVLC 池、MediaColorProbe ArrayPool 尚未处理。
- Java/Cast/OutgoingCast/Image 的启动残留清理尚未统一完成。
- `CloudBlockCache.SeedFromStream` 分配前存在性检查、重复 `AccessibilitySettings` 实例治理未完成。

### 架构与 DRY

- `PlayerPage`、`PlayerViewModel`、`CloudMediaProxy`、`EnhancedVideoRenderer`、`PlayerService`、`SettingsViewModel`、`VodViewModel`、`CastPage` 的 God Class 拆分未做。
- 原生站点注册表仍是多处真相；未收敛为单一元数据注册中心。
- JSON/Cookie/URL 脱敏/大小格式化/媒体扩展名/HTML 抓取/弹幕清洗等重复工具未统一。
- `AppUpdateService` 与 `GitHubMirrorService` 尚未统一安全下载内核。
- `TV.csproj` 七个硬编码 ZIP 嵌入资源未改通配符或联动校验。

### 编码规范

- 当前静态扫描仍有约 **181 处空/仅注释 catch**，需按文件治理并保留真实日志/回退语义。
- `PlaybackResolver`、`WebViewRuntime`、`PlayerService`、`ImageCacheService.ClearAsync`、`PlayUrlResolver` 等库层 `.ConfigureAwait(false)` 仍需补全。
- 4 处功能性 `FontIcon`/文本符号、手写 VisualTree 遍历、命令式 Slider/ComboBox 样式、局部 ContentDialog 背景与死代码清理未完成。

## 5. 继续执行时的建议顺序与门禁

1. **先处理当前 42 个未提交文件**：编译、补充针对 HLS/ISO/UPnP/缓存/弹幕墙/Cloud ViewModel 的回归，确认无副作用后再提交；不要直接覆盖 beta6 资产。
2. 完成 P0-1、P1-A2/A6、CloudMediaProxy、UI async void 与 AppUpdateService 这些高风险项。
3. 完成 P2/P3 的功能缺陷，再做性能与 God Class/DRY，避免用大规模重构掩盖未修复行为。
4. 全量门禁：Release x64 0 警告、完整发布回归、Java 15 组适配回归、Relay 19 项、RepoPack SHA、WinUI 空壳与页面冒烟、完整安装/升级/文件锁、启动速度、L3 深度审查。
5. 若重新立项，必须从当前 beta5 基线重新评审、构建安装器与便携包、核对资产摘要并明确新版本号；**不要恢复 beta6 整批提交，也不要用未验证文件覆盖当前 beta5。**
