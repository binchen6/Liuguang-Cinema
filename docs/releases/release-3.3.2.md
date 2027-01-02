# 流光影院 Windows 3.3.2

> [!WARNING]
> **本版本已撤回为草稿，请改用 [Windows 3.3.3](release-3.3.3.md)**。3.3.2 在点播首页加载已导入仓库的海报卡片时，`VodCardViewModel.FetchCoverWithHedgeAsync` 单地址完成分支存在 `winner != any` 判定缺陷，会导致 UI 线程同步自旋未响应。已在 [Windows 3.3.3](release-3.3.3.md) 彻底修复并补齐自动化与实窗回归测试。

本版将电脑端与安卓端版本号继续对齐到 **3.3.2**（Windows `Version` / `InformationalVersion` 为 `3.3.2`，程序集与文件版本为 `3.3.2.0`；Android `versionName` 为 `3.3.2`、`versionCode` 为 `30302`）。本版围绕双端深度代码审计缺陷清零、UI 质感与高帧率渲染管线降耗、仓库/搜索/详情/起播链路提速、跨端深度联动加固，以及 Android 全链路修复、三端布局与分形态动效、超级岛下载/更新通知与桌面双小部件一键添加全面升级。

## 电脑端更新

- **10 项高危并发、原生内存与联动缺陷修复**：修复 `LinkSession` 信号量释放后竞态与 `dir-query`/`dir-window` 协议错误码透传；回收 `SeekThumbnailService` 脱管内核并补全 `LibVLC.Dispose()`；统一 `DatabaseService.Link` 规范线缆值决胜规则与 `LinkSyncPolicy` 路径段长度上限；拆分 `PlayerService` `_nativeGate` 避免 `DrainForSeekAsync` 死锁；保护 `EnhancedVideoRenderer` 退休帧仍在渲染时的引用安全；为 `SniffService` WebView2 补充 20 秒超时保护；`CloudBlockCache` 改为读时拷贝并加设 48 MiB 池上限。
- **UI 质感与高帧率渲染管线降耗（不降级视觉质量）**：对 `GlassOpticsEngine` 实施嵌套去重、`IsVisible=false` 静默、跨 `Unloaded/Loaded` 复用 COM 合成资源及几何/入射光去重；移除被不透明底色遮挡的 `MicaBackdrop` 采样，将 `LiquidBackdrop` 4 层静态渐变烘焙为共享 256×256 预乘位图，精细区分最小化/托盘/失焦休眠；移除常驻 `CenterPoint` 表达式并做幂等悬停与指示器定位；`DanmakuOverlay` 改由调度器驱动回收以消除逐条 `ScopedBatch` 与闭包分配；`PosterImage` 与 `ImageCacheService` 实现零闪烁复用、1.2s 回退竞速与可取消批量预取；四页合并 `SizeChanged` 并统一三页海报卡片徽标与圆角规范。
- **加载、搜索、详情、无缝切集与联动取流全面提速**：仓库配置变更改为语义签名比对，避免无实质变化时清空缓存；修正可变 `SourceSite` 场景下的 `LinkIdentity.Digest` 与 `VodClientRouter.CanSearch` 缓存键；`SharedRequests` 按读者计数取消废弃联想请求；搜索提前释放网络信号量并合批提交 UI；`LinkRangeMedia` 升级为对齐 12 块 LRU + 3 块流水线预读，seek/stop/close/disconnect 实现 0ms 瞬时取消并增加会话优先级与超时保护；同作品无缝切集解析期保留旧画面不断黑；并发 2.5s 可选探测、7s/12s 页面解析预算、起播即取消 40 站后台详情聚合，非交互联动详情支持有界缓存并严格排除实时交互卡片。

## 安卓端 3.3.2 更新要点

- **网盘凭据持久化与仓库生命周期**：通用沉淀 `DirectoryNativeCredentials` 原子落盘与跨冷启动/切站注入链路，覆盖全系网盘与原生目录组件；建立 `RepoInitLifecycle` 幂等初始化状态机与 `CatalogMemo` 超时取消透传，消除搜索/切站复弹初始化提示；首页下拉重构为带防重入与取消复位的纯仓库级更新，彻底移除「整体同步」卡片。
- **播放器手势、弹幕、老机型音频兼容解码与生命周期**：重构互斥横屏拖动/亮度/音量手势并避让 Android 15/16 边缘返回带；弹幕升级 `Choreographer` VSync 驱动、时间分桶与零逐帧分配；修正音轨「设备不支持此轨道」误判并引入 `org.jellyfin.media3:media3-ffmpeg-decoder:1.9.0+1` 自动兼容软解与立体声 PCM 降混回退（不影响正常机型硬解直通）；加固后台/锁屏/PiP 弹幕重对齐与快速切源释放。
- **三端布局、分形态动效、超级岛通知与桌面小部件**：统一三端安全区与设计令牌，逐页重构首页/直播/详情/横屏播放器/选集及次级页，落实 TV `TvFocusMemory` 焦点记忆；手机/平板采用弹簧物理与可打断一镜到底转场，TV 端零延迟弹性聚焦；媒体下载与应用自更新统一走 `LIVE_ISLAND` 实况/超级岛常驻进度通知；升级桌面双小部件并通过 `WidgetPinCoordinator` 顺序队列 + 双重状态观测使「一键添加两个桌面小部件」在澎湃OS 与原生安卓生效。
- **核心提速与双端/双手机联动加固**：修复 24 路会话池 LRU key、去除在线冗余阻塞清单准备、拆分冷/热搜索超时与并发槽位、移除起播前 1.2s Surface 空等；修复进度同步误触全仓导入与目录代数自断连，支持 32 MiB 图床隐写前缀识别与多仓展开，全面加固 `PhoneSync` 续传游标、时钟偏移、单行越界隔离与一键「转为本机并启用」。

## 验证结果

- **Windows 3.3.2**：Release x64 构建 **0 errors / 0 code warnings**；全量回归 **2094 checks passed**；联网小部件专项 **89 checks passed**；Java 目录引擎 10 套回归（124 项）通过；DanDanPlay 中继同步与 19 项单测通过；`Test-PublishedAssets.ps1` 与 `Test-ReleaseArchive.ps1`（16 项）通过；实窗 `Test-PageNavigationSmoke.ps1`（主窗口空态、全导航页与设置分区）通过；9 仓清单实测 **9/9 PASS**（含 24 子仓多仓共 1,940 站点与 UZ 扩展）。
- **Android 3.3.2**：全量 JVM 单测 **150 suites / 1,054+ tests / 0 failures / 0 errors / 1 skipped**；`lintDebug` 与 `lintRelease` 均 **0 Errors**；跨端协议 `scripts/test-site-link-jvm.ps1`（912 项仓库适配检查 + 加密配对与重试）通过；`Test-ReleaseDocs.ps1` 与 `Test-ReleaseApk.ps1`（16 KiB ZIP/ELF64 对齐、3 ABI、IJK/Unihan 校验、`30301 -> 30302` 同证书覆盖升级）验证通过。
- **真机实测（Redmi K50，Android 16 / HyperOS，隔离 QA 包）**：`PlatformDeviceTest`（2/2）、`VaultDeviceTest`（19/19）、`LinkedDeviceTest`（`nativeDirectoryLibrary`、`sameKeyDoesNotExposeAnotherDirectorySession`、`parsesBluetoothOnlyAndDualRouteInvitationsOnAndroid`、`directorySessionBoundaries`）、`ReadingDeviceTest#firstUse`（Notice 5159ms + Agreement 5101ms）、`RepoPullRefreshDeviceTest`（`repoRequests=2 reentrantSkipped=true cancelReset=true`）全部通过；`DirectoryInventoryDeviceTest#inspect` 在 ARM64 真机解析 8/9 仓（含 24 子仓共 2,506 站点、54 个唯一 JAR 组，临时配置自动销毁）；`dumpsys notification` 证实 `live_island_v2` 通道优先级与用户可见任务标记，`dumpsys appwidget` 证实双桌面小部件 Provider 正常注册。

## 保留边界与未测范围

- 测试集第 8 仓在手机直连网络下仍受上游 `Connection reset` 影响（与 3.3.1 记录一致；电脑端实测 9/9 完整解析通过）。
- HyperOS 系统层面对第三方应用原生 Live Update 晋升及物理超级岛胶囊渲染的 OEM 策略仍受系统白名单限制；已实证 `live_island_v2` 通知通道配置、`EXTRA_REQUEST_PROMOTED_ONGOING` 与 `Notification.ProgressStyle` 正确下发。
- 实体双机面对面 `PhoneSync` 与实体电视硬件遥控/老 SoC 物理扬声器听感留待发布后在对应终端补充实测，逻辑协议、TLS 回环与降混管线均已由自动化单测与仪器测试覆盖。
