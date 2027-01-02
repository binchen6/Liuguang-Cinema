# 流光影院 Windows 3.3.3

本版为紧急修复与全链路加固版（Windows `Version` / `InformationalVersion` 为 `3.3.3`，程序集与文件版本为 `3.3.3.0`；配套 [Android 3.3.3](https://github.com/binchen6/Liuguang-Cinema-Android/releases/latest)），彻底修复已撤回的 3.3.2 版本在加载含海报片单时启动未响应的缺陷，同步收敛 14 项深度审查新增缺陷，并大幅缩短 CI 构建验证耗时。

## 紧急修复（解决 3.3.2 启动未响应）

- **修复 `VodCardViewModel.FetchCoverWithHedgeAsync` 单图/尾图分支 UI 线程同步自旋死循环**：3.3.2 引入封面竞速回退时，在 `started == urls.Count`（常见单封面 URL 卡片）路径错误使用了 `Task winner = await any` 并与外层 `any`（`Task<Task<BitmapImage?>>`）做引用比较，导致 `winner != any` 恒为真且从未移除已完成任务，卡片封面就绪后 UI 线程 100% CPU 死循环卡死。
- 重构为纯函数 `VodCardViewModel.HedgeFirstNonNullAsync`：单地址直通零开销、多地址显式分支与延迟取消清理，确保每次迭代严格移除已完成任务并有限终止；补充 4 项单测与含真实海报卡片的实窗回归验证（确认 `Responding=True`、渲染正常、退出码 0）。

## 包含的 3.3.2 全部核心更新

- **10 项高危并发、原生内存与联动缺陷修复**：`LinkSession` 信号量释放竞态与 `dir-query`/`dir-window` 错误码透传、`SeekThumbnailService` 脱管内核回收与 `LibVLC.Dispose()`、`DatabaseService.Link` 规范线缆值决胜、`PlayerService` `_nativeGate` 拆分、`EnhancedVideoRenderer` 退休帧引用保护、`SniffService` WebView2 20s 超时、`CloudBlockCache` 读时拷贝与 48 MiB 池上限、`LinkSyncPolicy` 路径段边界统一。
- **UI 质感与高帧率渲染管线降耗**：`GlassOpticsEngine` 嵌套去重与跨 `Unloaded/Loaded` 复用、`LiquidBackdrop` 4 层静态柔光预烘焙单张 256×256 共享位图并移除被遮挡的 `MicaBackdrop`、`MotionService` 去常驻 `CenterPoint` 表达式与幂等悬停、`DanmakuOverlay` 调度器回收消除逐条 `ScopedBatch`、`PosterImage`/`ImageCacheService` 零闪烁复用与可取消预取、三页海报卡片徽标/圆角/间距统一。
- **加载、搜索、详情、无缝切集与联动取流全面提速**：仓库语义签名去重、`LinkIdentity`/`VodClientRouter` 缓存键加固、`SharedRequests` 读者计数取消、搜索早放信号量与批量合并提交、`LinkRangeMedia` 对齐 12 块 LRU + 3 块流水线预读及 0ms 取消、同作品无缝切集不断黑、并行 2.5s 可选探测、起播取消后台 40 站聚合、非交互联动详情短缓存。

## 深度审查 14 项缺陷集中修复与 CI 提速

- **播放与跨端传输加固**：修复 `PlayerService` 排空期释放 `_nativeGate` 导致旧集 seek/resume 落到新集、`LinkSession`/`LinkRangeMedia` 分段超时过短且排队混计与低优先级预取占满槽位（恢复 24s/40s 按需预算、拿槽后计时并预留前台槽位）、`PlaybackResolver` 代理探测取消漏 `ReleaseMedia` 导致 4h 会话残留、`PlayerViewModel` 无缝切集 `committed` 早于 `StopPlayerAsync` 导致异常状态撕裂，以及 `SourceRecoveryService` 每站候选截断恢复至 8 个有界滑动并发。
- **渲染、缓存与搜索准确性修复**：修复 `LiquidBackdrop` 静态柔光烘焙写入 BGRA 时 R/B 通道互换导致的色相反转、`SearchViewModel` 按 `SourceSite` 引用匹配导致配置刷新后选站结果全空（改为按 `site.Key` 索引与完整语义摘要）、`ImageCacheService` 批次替换 `_warming` 递减竞态、`GlassOpticsEngine` 失焦休眠恢复后入射光卡在透明、`DanmakuOverlay` 动画终点基值写入杜绝 50ms 回收窗口回跳闪帧、`SharedRequests` 不可取消重载防重复下载、`LinkSession` `_stop` 延迟清理及 `PointerFeedback` 滚动悬停刷新。
- **构建与 CI 效率升级**：启用 NuGet 锁定缓存与构建前提资源缓存、`build-installer.ps1` 合并单次 `dotnet publish` 并以 C# 异步任务重叠全量安装包/便携 ZIP/基线解压、`TV.iss`/`TV-Update.iss` 启用 `LZMANumBlockThreads=4`、`Test-FullInstallerUpgrade`/`Test-IncrementalUpgrade` 改用原生 `ZipFile` 与 `.NET SHA256`，并将全新安装、全量升级与增量升级拆分为 3 路并行 CI 作业。

## 验证结果

- **Windows 3.3.3**：Release x64 构建 **0 errors / 0 code warnings**；全量回归 **2108 checks passed**（含 `HedgeFirstNonNullAsync`、`LiquidBackdrop` BGRA、`SharedRequests`、`SearchViewModel` 全部新增断言）；Java 目录引擎与 DanDanPlay 中继回归通过；`check-docs.ps1`、`Test-PublishedAssets.ps1`、`Test-ReleaseArchive.ps1`（16 项）通过；实窗 `Test-PageNavigationSmoke.ps1` 与含真实海报片单的实窗非卡死验证通过。
- **覆盖升级说明**：Windows 3.3.1 用户可经增量包直接升级至 3.3.3；已安装 3.3.2 的用户请直接下载并运行 `TV-Setup-3.3.3-x64.exe`（或解压便携包）覆盖升级，保留全部仓库、进度、收藏与设置。
