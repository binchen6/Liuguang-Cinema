# 流光影院 Windows 3.2.2

本版包含未公开发布的 3.2.1 全部改进，聚焦稳定性修复、播放与站点兼容增强、渲染/动效/日志性能与功耗优化，以及安装包与运行时体积瘦身；同时与 Android 3.2.4 对齐偏好同步并支持标准增量升级与完整安装包升级。

## 稳定性、泄漏与并发修复

- 修复增强视频渲染器（`EnhancedVideoRenderer`）退出时未重置帧状态导致的非托管内存泄漏，在 `Dispose` 时停止 `_resizeTimer`，并在重绘同帧时跳过 4K 纹理平面重复上传；`Marshal.StructureToPtr` 替换为零分配 `Unsafe.Write`。
- 修复 `SpiderRuntime` 中 `Dispose()` 与 `Restart()` 的锁顺序 AB-BA 死锁，以及 `PlayerService` 访问 `_customCallbackRuntimes` 的线程安全保护。
- 修复 `PlayerViewModel` 中 `RecoverPlaybackAsync` 重选状态污染与实时字幕在取消/切源/释放后未退订停止的泄漏问题；修复 `ProcessAudioLoopbackCapture` 等待句柄未响应取消令牌的问题。
- 修复 `MainWindow` 标题栏 `XamlRoot.Changed` 订阅泄漏；修复 `LibraryViewModel` 与 `SearchPage` 异步搜索取消令牌复用竞态；修复 `App.xaml.cs` 启动恢复回调包装。
- 修复 `Diagnostics` 日志在 UI 线程同步写盘与正则脱敏卡顿，改为多读安全有界后台队列并在 `Flush`/`ResetWriter`/`Shutdown` 时同步落盘。

## 播放、网盘、直播与站点兼容

- 百度网盘（`BaiduCloudProvider`）新增 `errno == 31326` 或空 `dlink` 时的官方 `api/streaming` M3U8 回退并透传 `file.DrivePath`；`CloudMediaProxy` / `CloudBlockCache` 避免对 401/403/404/410/412/429/5xx 错误盲目重放并跳过百度 CDN `If-Range`；夸克/UC 转码支持 `status == "1"`，百度并发上限收敛至 2。
- `LiveService` 支持 `#EXTVLCOPT` 与内联 `url|User-Agent=...&Referer=...&Origin=...` 请求头并忽略频道后冗余 `#EXT-X-ENDLIST`；`LiveArchive` 支持 `${(b)...}` / `${(e)...}` 回看模板；`EpgService` 增加归一化频道名索引兜底。
- `PlayUrlResolver` 补全常见视频后缀直链判定与 60s 解析器失败冷却排序；`MagnetPlayback` 支持 `thunder://` 与 `&amp;` 解包并复用静态 Tracker 客户端。
- 站点引擎增强：`SourceConfigService` 支持 `#` 行注释与不可见空白清理；`JsSpiderClient` / `SourceHttpClient` 重构二进制安全 CryptoJS（`Base64`/`Hex`/`Latin1`/`NoPadding`/`Hmac*`）并补全 HTTP 谓词与响应头透传；`PySpiderClient` 补全 `fetch`/`post` 常用参数；`ExternalJarLoader` 兼容空 `;md5;` / `;sha256;` 并基于 EOCD 精确解包图片伪装 JAR。
- 跨端偏好 CRDT 合并（`LinkSync` / `DatabaseService.Link`）增加等时间戳字典序确定性决胜，与 Android 3.2.4 完全一致。

## 界面、性能与安装包瘦身

- 恢复 `PlayerPage` / `LibraryPage` / `SettingsPage` 真实加载态绑定；`LineIcon` 移除运行时 `XamlReader.Load` 解析；`LibraryPoster` 合并低优先级封面请求并避免永久覆盖绑定标题；`PlayerViewModel.Live` 抑制重复 `CanReturnToLive` 通知；`DanmakuOverlay` 改为 50ms 调度并在动画批完成时回收；`GlassOpticsEngine` 增加指针移动死区节流；`ImageCacheService` 改为 `MemoryStream.AsRandomAccessStream()` 零额外拷贝解码；`NoticeConsent` 内存缓存减少重复 I/O。
- 运行时与安装包瘦身：重构 `Typeface.java` 与纯 Java PNG 编码 `Bitmap.java` 以移除 `java.desktop` 依赖；Maven Shade 排除非 x64 SQLite 原生库与 BouncyCastle `pqc/**`（**`catvod-engine.jar` 由 `17.30 MB` 降至 `14.04 MB`，缩减 3.26 MB**）；精简 `jlink` 模块与语言包（`--include-locales=en,zh`），清理 `jvm.lib`、`pythonw.exe`、`_remote_debugging.pyd`，便携版 ZIP 启用 `Optimal` 压缩。
