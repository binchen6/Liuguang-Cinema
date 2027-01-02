# 验证与发布

## 本地检查

在[开发指南](development.md)的常规 Release 输出上运行。`docs/` 顶层只保留六份公开主文档。两份本地任务和测试输入仅在 Git 确认已忽略且未跟踪时排除；强制暂存或新增其他主文档仍会使检查失败。文档检查比对 `Directory.Build.props`、两个首页的更新链接及当前发行记录标题。捆绑组件需在带对应运行时的安装目录核对。

```powershell
git diff --check
pwsh -File scripts/check-docs.ps1
pwsh -File scripts/Test-ReleaseArchive.ps1
pwsh -File scripts/Test-PublishedAssets.ps1 -AppDirectory $app
pwsh -File scripts/run-release-regressions.ps1 -AppDirectory $app
pwsh -File scripts/run-release-regressions.ps1 -AppDirectory $app -WidgetsOnly -VerifyWidgetNetwork
pwsh -File scripts/Test-PageNavigationSmoke.ps1 -AppDirectory $app
```

用 `scripts/run-site-probe.ps1 -AppDirectory $app -OutputDirectory <独立目录> -ManifestOnly -ImportUrl <公开订阅>` 只核对清单。它输出子仓、备用地址、点播、直播与 UZ 扩展数量，不加载站点组件或查询影片。再用独立用例验证目录、取流和解码。

常规回归可按变更范围先跑 `-PreferencesOnly`、`-RepositoryAdaptationOnly`、`-DesktopOnly` 或 `-WidgetsOnly`。测试组件联网时确认公开站点有有效条目，不能将环境断网计作成功。安装后再做 `-VerifyBundledRuntimes`。站点变更同时检查 Java 目录桥、网络边界和[实际媒体样本](repository-site-adaptation.md)。

`-RepositoryAdaptationOnly` 同时覆盖[UZ 视频入口与直播导入](项目经验/专题/站点适配/UZ视频联动.md)、[联动分类筛选](项目经验/专题/多端设计/联动分类筛选.md)、[网盘选集、多空间分页、转存确认与换号](项目经验/专题/站点适配/Windows网盘选集与授权.md)和 [WebDAV 回环读取](项目经验/专题/多端设计/WindowsWebDAV分块预读.md)。分别记录数据回归、真实窗口、实机连接、实际解码与安装验收。修改目录或联动协议后，先完成同一份源码的构建，再启动回归，避免主程序与回归程序集引用不同版本。

[本地媒体和自建影视库](项目经验/专题/站点适配/Windows本地媒体与自建影视库.md)变更还要跑完整回归，验证同名键、旧收藏保留、同目录切集、媒体库换账号、迟到续期、代理重建和 NAS 目录边界。再用 `PairedCast` 与 `CastReception` 分别核对发送和接收。

### 播放与主窗口

在常规构建用 `scripts/run-playback-stress.ps1` 检查冷起、连续播放、暂停、倍速、定位、弹幕与限速。另在独立目录用 `-p:WinUIPlaybackQA=true` 构建窗口测试版。用 `scripts/New-WinUIFixture.ps1 -AppDirectory $app -Destination $fixture` 新建无账号样本，禁止指向现有目录。首次播放前为该测试输出单独建立插件索引并记录状态。

改动 WebDAV 读取、分块预算或媒体代理后，可在同一常规构建上用 `pwsh -NoProfile -File scripts/Test-WebDavPlayback.ps1 -AppDirectory $app -Rounds 3` 比较关闭预读、稳定与激进三档。按[限速样片验收](项目经验/专题/多端设计/WindowsWebDAV分块预读.md#限速样片与-libvlc-解码)记录目录认证、画面与音频、连续播放、两次定位和会话回收。

两个窗口脚本都需要 `-AppDirectory`、`-FixtureDirectory` 和 `-OutputDirectory`。使用隔离目录，一次开一个测试窗口。下表的场景名传给 `scripts/run-winui-lifecycle.ps1 -Scenario`，需要媒体时传 `-Media <测试 MP4>`，分别用 `-Mode software` 与 `-Mode hardware`。

| 场景 | 重点检查 |
| --- | --- |
| `DesktopRoundTrip`、`RepositorySync` | 默认循环切页。在临时仓库副本替换站名、目录与检索选项，核对增删、首页与搜索范围 |
| `DesktopLayout` | 窗宽、字号、主题、光心、模拟 B 站登录、[账号复核、撤权后释放旧流、验证后不补发旧写入和扫码窗口隔离](项目经验/专题/站点适配/Windows人工验证.md)、迟到请求与退出。检查[历史三页预取、回顶、默认只读、写回范围和撤权](项目经验/专题/多端设计/Windows哔哩哔哩与信息流.md)。核对默认放映室、单项改绑、筛选、撤销、8 种样式 × 3 档大小与移除组件。设 `TV_QA_BOARD_EDIT=1` 可在「我的频道」手动测右键、拖动和取消，最长 85 秒。仅在该测试目录写入 `resume.qa` 可提前继续 |
| `PlayerLayout`、`PresenterTiming` | 主窗口、全屏、小窗和暂停返回。1.5 倍速展开「解码、渲染与画质」，暂停切解码，再播放并切回。查地址、进度、音轨、字幕、倍速及设置回写。测音量 0、9、10、35、99、100%，指针离开、键盘焦点与预览撤回。后者在同一时序下关闭 XAML 抓帧做对照 |
| `SeparatePlayback` | 单独播放、主窗口切页、偏好同步、全屏、小窗、关闭重开和内嵌播放。每次都要有新画面与音频。失败时保留阶段、异常类型、代码行号和退出状态，避免保留包含路径的堆栈 |
| `LineRecovery`、`OutputLoss` | 410 后同集换线与断点，无播放设备时的视频、暂停恢复和悬停预览 |
| `CoverReuse`、`CoverLoading` | 冷启动、两处共用、损坏项恢复、请求头隔离与跨域跳转。后者联网检查实际控件，分开记录缓存与服务状态 |
| `SportsSchedule`、`RenderedCatalog`、`SeedVerification` | 分别查瓜子体育公开赛程与详情入口、小虎斑配置下看剧 AI 和懂片帝分栏与周表、验证窗口的本地页面。最后一项还要检查隐私窗口、Cookie 作用域和专用浏览器进程正常退出。原站播放与上游验证另测 |

联动交互改动另用专用构建运行 [Test-LinkedInteractionWindow.ps1](项目经验/专题/多端设计/Windows仓库交互窗口验收.md)，复核手机操作指引、私密字段、菜单、确认与取消、换码和断开。加 `-VerifyExpiry` 等待真实到期。受控回环窗口通过后，另用已授权的手机验证仓库实际保存与登录。

**投屏与接收**。在独立测试目录用至少 45 秒的有声 MP4 跑 `PairedCast` 和 `CastReception`。电脑 PCM 只进内存，浏览器导航前静音。检查旧码撤销、短断重连、暂停接回、反向发送、拒绝再接收、远程定位、音量恢复及退出清理。第二段中断后丢弃一次写入回执，比较续传文件 SHA-256，另测取消和关页。

按原生、增强、音乐、增强、原生、增强切换，每次查时间、音轨、输出类型和视频提交（至少 8 次）。常规回归可加 `-VerifyCastDiscovery` 检查五次定向 SSDP 应答和刷新。真机 Safari、局域网、扬声器与无线接收端单独记录。

#### 播放样本与判据

给 `scripts/run-winui-playback.ps1` 另传 `-Processors` 和 `-Site`，用 `-Modes` 指定软硬解。分别测 `-LongPause`、连续定位和 `-Site CloudFixture -Media <样片> -Hover`，核对图像、误差、悬停声音与退出。操作前观察用 `-SteadySeconds 55`，普通样本观察 12–120 秒，长片观察可延至 1,800 秒。

- 记录首帧前后和每个异常时段的解码损失、UI 调度、GC、[DXGI 提交](https://learn.microsoft.com/en-us/windows/win32/api/dxgi/nf-dxgi-idxgiswapchain-getlastpresentcount)及独立队列损失。集中丢失 3 帧以上、队列丢帧或持续提交间隔超过 500 毫秒时，查锁帧、回调、纹理上传、绘制与提交。提交次数不能当成屏幕实际刷新次数。
- 定位回报 `TimingsMs` 与推进耗时 `ProgressMs` 分列，检查新画面首提和间隔。受控样片或固定类型和作品编号的内存音频长片可加 `-TraceNative`。对比 `native-events.log`、`diagnostic.log` 和缩略图回调，查 D3D11 首次等待及超过 12 毫秒的等待。管道接收时间受缓冲和调度影响。
- 联网站点使用 `-DecodeToMemory`。剧集和电影用 `-Site JPian` 配 `-Genre drama` 或 `movie`，动画用 `-Site DMmodu` 或 `giri` 配 `-Genre animation`。用 `-SamplePage` 选页，按随机种子抽片和集，排除短剧、解说、预告与动态漫，核对实际片长超过 30 分钟。
- 复测传 `-SampleSeed`、`-SampleRank`、`-SampleLine` 与 `-ExpectedSampleId`，来源更新后重核片名和集号。插播检查 `window.jsonl` 的 `cleanup`、实播时长与定位后音画。分开报告清单识别和播放。
- 分片阻塞测试使用本机 200 秒连续音画样本，`index.m3u8` 包含 50 个 4 秒的独立分片，文件依次为 `chunk-000.ts` 至 `chunk-049.ts`。给 `scripts/run-winui-playback.ps1` 传入 `-Site CloudFixture -Media <清单> -DecodeToMemory -SteadySeconds 16`，分别追加 `-SeekDuringStall` 和 `-StopDuringStall`。再加 `-DisableSmartPrefetch` 各跑一次。第 6 片只传开头，随后停 34 秒。检查快进目的片在阻塞期间已请求且 3.5 秒内音画推进，单独停止在 2.5 秒内完成。检查自动退出和后续重开。
- 长稳态用 `-SteadySeconds 1800`。从片头正常播放，稳态期间不得定位或更换媒体会话。实际时间与播放位置都至少推进 30 分钟，两者之差最多 2 秒。解码 PCM 累计时长与媒体推进之差最多 1 秒。UI 调度、画面提交间隔和回调间隔分别验收。暂停和连续拖动分开看定位回报 `settleMs` 与画面、PCM 和时钟共同推进耗时 `progressMs`，后者含 150 毫秒时钟推进阈值。门槛仍包括时间戳告警和丢缓冲。
- 当没有可用的扬声器端点时，只有明确传入 `-DecodeToMemory` 才使用测试音频回调。验证非零 PCM、时钟、定位和音画推进，单独注明实际输出设备、听感和回环采集未测。CI 也采用该模式。不要改系统音量或把静音当成音频通过。

构建正式包时，先裁剪插件，再用独立的 PowerShell 进程调用 `scripts/New-LibVlcPluginCache.ps1`。仅索引随包的 x64 插件，不打开音视频。用 `scripts/Test-PublishedAssets.ps1 -AppDirectory $app -RequireVlcCache` 校验发布树和安装结果。插件列表、路径或修改时间变化后应重新构建。仍保留 LibVLC 对陈旧索引的扫描回退。
测试结束重新构建常规 Release。`Test-PublishedAssets.ps1` 从程序集元数据拒绝测试入口，核对协议、免责声明、扫码发送与接收页面、内置组件、默认放映室的两份图片、缺图插画、MiSans 字体及许可。完整检查清单见[3.0 复验](项目经验/复验/流光影院3.0-2026-12-14.md)。

`Test-PublishedAssets.ps1` 默认逐字节比对。跨环境复核时先验证分发文件的 SHA-256 与 GitHub 构建来源，再对解压目录加 `-CompareCheckout`。此开关仅允许字体声明与场景 SVG 在 LF 和 CRLF 间整份转换。二进制资产、混合换行、字节序标记与正文差异仍按失败处理。

### 高码率和独立音轨

用 [New-SplitClockFixture.ps1](../scripts/New-SplitClockFixture.ps1) 的 `-OutputDirectory` 生成 128 秒 1440p60 画面和三条独立 AAC 轨道。在另一个终端运行 `node scripts/av-clock-fixture.mjs <样片目录>`。端口 41793 仅供本机合成样片使用。主窗口仍使用独立 QA 构建、隔离的 `TV_DATA_ROOT`、测试仓库和正常的 `-Media` 参数。

必要时并行运行 `scripts/Test-WinUIFrameMotion.ps1 -AppDirectory <独立窗口测试目录> -Report <隔离目录内的计数.csv>`，仅对合成测试窗口比较像素，保留时间与变化计数。画面有静态区域，媒体统计也可能在等待下一次读取时一起停止更新。复核原生输出、连续时间区间和多项指标后再判断是否真的停顿。

- 内存输出使用 `-Site CloudFixture -SplitClock steady -DecodeToMemory -Hover -SteadySeconds 40`。分别记录起播损失、持续播放、悬停预览和关闭。结合 `short`、`long`、`early`、`audio` 和 `jitter` 复测短抖动、长断流与音频迟到。
- 系统音频使用 `-Site CloudFixture -NativeClock jitter -SteadySeconds 80`。断供对照用 `-NativeClock outage -SteadySeconds 76`，加 `-RecoverSplit -AudioVariants` 验证分轨重开。设备晚到用 `-NativeClock steady -LateEndpoint -AudioVariants`，只应恢复一次。应用默认静音。兼容后端另加 `-UseDirectSound` 对照，设备晚到只测 WASAPI。
- 稳定和抖动组全程不应重开或丢音频，累计视频丢帧和音频迟到各不超过 4 次，冲刷不超过 2 次。记录整段最大呈现间隔、取样间隔、音频统计积压与追补后未覆盖时长，再查尾段音画。依据 `window.jsonl` 中的损失计数变化、暂停前快照和恢复时刻定位起点。失败也保留脱敏汇总。
- `-NativeClock jitter -AudioVariants -VerifyPauseFrames -SteadySeconds 58` 使用上面的 1440p60 合成图，从暂停前后的 7 帧测量画面时间。时间线上有倒退时，即便音视频丢失计数为零也要追查。测试脚本结束时清除帧图。性能长测单独运行，排除截图成本。仅在用户明确允许时用 `-AudibleProbe` 对合成样片做短时低音量检查。
- 在常规构建上用 `scripts/run-release-regressions.ps1 -ClockMode proxy-pause -ClockNetwork jitter -PlaybackStressSeconds 80` 单独复验静音设备输出。用 `-ClockMode proxy -ClockNetwork jitter -DecodeToMemory -PlaybackStressSeconds 88` 检查波形。两者都使用正式的分片并发上限。分离音轨只有在持续丢包、冲刷和漂移同时达标时才允许跳过原地校时，重开次数仍限一次。
- 核对单调时钟、播放进度、音频缓冲、连续迟到、冲刷、静音插入、丢帧及自愈次数。发生手动暂停、定位、选择音轨或更换媒体时，旧操作不能复写当前进度或自动恢复声音。保留首帧和异常窗口的原始计数。

### 双端联动与 Android 发行

当前源码版本为 Windows 3.3.3（程序集 `3.3.3.0`，紧急修复 3.3.2 `FetchCoverWithHedgeAsync` 海报片单 UI 死循环并撤回 Windows 3.3.2 草稿）与 Android 3.3.2（`versionCode 30302`），更新内容见 [3.3.3 发行记录](releases/release-3.3.3.md)。Android 3.3.2 的覆盖升级基线为官方 3.3.1（版本码 `30301` → `30302`），签名与 `-UpgradeFrom` 示例以 Android 仓 `CONTRIBUTING.md` 和 `scripts/Test-ReleaseDocs.ps1` 校验为准。最终发版验证已完成：Windows 全量回归 2098 checks passed（含新增 4 项 `HedgeFirstNonNullAsync` 回归）、Java 引擎 10 套回归通过、中继 19 项通过、实窗 `PageNavigationSmoke` 与含 80 张海报片单的实窗渲染复验通过、9 仓清单实测 9/9 通过；Android 全量 JVM 1,054+ tests 0 failures、`lintRelease` 0 errors、跨端 `test-site-link-jvm.ps1` 912 项适配检查通过，Redmi K50 真机完成 `PlatformDeviceTest`、`VaultDeviceTest`、`LinkedDeviceTest`、`ReadingDeviceTest`、`RepoPullRefreshDeviceTest` 及 8/9 仓 ARM64 清单解析（第 8 仓为已知直连 `Connection reset` 外部网络限制），未测实体终端边界如实写入发行记录。

用已签名候选包分别运行 [Android 覆盖升级检查](../scripts/Test-AndroidApkUpgrade.ps1)。默认使用本机归档的 3.0.6 原包覆盖到 3.2.0，版本码从 30006 升到 30200。历史复验可用 `-UpgradeFrom` 指向已核验的 3.0.3 原包，`-Tag` 指定目标版本。脚本先验证基线摘要、包名、双方签名和版本递增，随后只在固定配置的空白只读模拟器临时盘中安装旧版、导入本机测试仓、收藏并播放，再覆盖安装。

```powershell
pwsh -NoProfile -File scripts/Test-AndroidApkUpgrade.ps1 -Apk $apk -Profile phone
pwsh -NoProfile -File scripts/Test-AndroidApkUpgrade.ps1 -Apk $apk -Profile tv
```

核对 UID 与首次安装时间保持不变。3.2.0 首次启动时，每份正文应在前台阅读满 5 秒后才能确认。脚本核对页面、页码、按钮禁用和启用状态，并从发起页面切换计时。采样未看到倒计时应单独报告，不能据等待时长判定通过。协议页首次先在倒计时内点「不同意」，检查离线首页、本地文件与已下载媒体入口、重启仍离线。再点「重新阅读用户协议」，等待「同意」可用后进入完整应用。应用控件限定正式包，系统全屏引导仅识别系统所属的中英文提示，不能代点权限弹窗。

两种布局都从「蓝光原画」选第 2 集，返回详情核对实际选中状态和非零进度。手机核对原主题、仓库和站点数、观看与收藏数，以及历史中的片名、第 2 集、来源和相同秒级进度。电视核对大屏布局、旧收藏、原选集、相同秒级续播点和九键搜索。前后台切换时计时暂停及离线网络隔离另用 Android 仓的 `ReadingDeviceTest` 验证。宽屏 AOSP 布局测试不能证明实体电视自动识别或真实蓝牙配对保留。

- [Android 项目](https://github.com/binchen6/Liuguang-Cinema-Android)独立维护，放在本地 `Android` 子目录或通过参数 `-AndroidDirectory` 指向其他检出目录。电脑端不能依赖该目录才能构建。参照[构建与验证说明](https://github.com/binchen6/Liuguang-Cinema-Android/blob/main/CONTRIBUTING.md)准备公开资源和 SDK。
- 先运行 `scripts/test-site-link-jvm.ps1`。再用专用模拟器的调试包分别运行局域网与媒体 `scripts/test-site-link-android.ps1 -Serial <模拟器序列号> -VerifyMedia`、USB 数据线 ADB 反向隧道 `-Cable` 与蓝牙中继 `-RadioRelaySerial <第二台模拟器>`。访客包用 `-PisolatedQa=true`，大批量偏好与收藏同步加 `-BulkSync`。传入 `-RadioRelaySerial` 时，第二台模拟器只转发蓝牙连接中的加密流量（Android 17 模拟器需同时授予 `ACCESS_LOCAL_NETWORK`）。模拟器不能覆盖物理蓝牙适配器、网卡切换和厂商后台策略。
- 在没有账号的临时 AVD 上加 `-VerifyPhoneProxy`，分别走 `-Cable` 和模拟器网络。脚本通过 `Android/qa/make-link-media.ps1` 校验并复用自制样片。检查原站未实现播放方法时能调用本站代理、首尾字节一致、目录缓存失效、续播、反向与正向跳时、音视频持续解码、自然结束、断线后旧输入失效和同一绑定重新解析。蓝牙不得协商媒体转发。此用例不计作第三方站点或真实网盘账号实播。
- `scripts/test-android-cast.ps1` 接收 `-Serial`、`-AppDirectory`、`-FixtureDirectory` 和 `-Media`。用临时配置和自制样片检查双向投屏、重新选集、暂停和取回。两项设备脚本使用 [Write-AndroidGuestFile.ps1](../scripts/Write-AndroidGuestFile.ps1) 通过标准输入向模拟器应用的私有目录传递临时内容。核对字节摘要，避免宿主终端添加编码前缀。退出时恢复 `TV_DATA_ROOT`，清理本次启动的进程和临时邀请。
- 实体设备使用传输专用调试包，按[三路实机联动](项目经验/专题/多端设计/三路实机联动.md)区分 `Lan`、`Usb`、`Radio` 和 `Recovery`。记录接入介质、进度回写、真实画面与音频、断线恢复和会话撤销。
- 启动蓝牙测试前检查两台模拟器的 `dumpsys bluetooth_manager` 均为 `ON` 且仍互相绑定。若日志出现 `Unable to connect to packet streamer`，先检查虚拟网络服务的临时目录与端口，再启动两台模拟器。只在绑定和授权范围内交换数据，密钥、登录状态和媒体凭据不得出现在日志或发布物中。
- 按[四套布局与遥控路径](项目经验/专题/多端设计/Android与TV.md)和[验收表](项目经验/专题/多端设计/状态与验收.md)逐项验证。Android 独立发版。联动改动需验证两端分批、重连、不同步范围和旧端降级。使用 `-BulkSync` 复查超过两批的收藏，虚拟与实体蓝牙分开记录。
- 在 Android 独立仓库等主分支通过后建空草稿，再推新标签。核对标签 CI 的提交与归档摘要，用原证书签名，执行 `Test-ReleaseApk.ps1 -Signed -UpgradeFrom`。下载草稿的 APK、原生源码和摘要，逐件核对。按本节的手机、电视升级步骤验收，保留原数据，关闭跨端同步。公开后在旧版检查更新，核对发布页、下载及系统安装提示。

发版前双端以正常应用入口进行人工验收，测试用例仅作辅助。两端分别打新版本、构建、验收与归档，更新记录写明各自的改动和联动兼容性。Windows 同时检查主窗口、站点读取、解码、安装升级和配对前后的行为。人工检查导航、所有设置分区、键盘、返回、弹层、深浅主题与小屏、大字，再按协议和媒体类型分层抽查七仓首页、刷新、搜索、详情、换线、画质、授权、续播与三路联动。记录真实失败和未测设备，不以“无 bug”替代验收证据。

原生目录加载改动先在无账号独立包运行 `LinkedDeviceTest` 的单仓 native、双仓同库/会话重建、仓库外宿主依赖和取消用例；已有站点测试包含数据时使用 `-PisolatedQa=siteLink`，核对成对包名，不清空旧包。回归必须检查实际 `OK` 测试数与失败标志，ADB 退出码为零不代表用例通过。只读装载副本、ABI、版本化依赖、缺符号和 JNI 边界分别记录。Android 站点修复另跑 `HomeDeviceTest` 的切仓搜索、显式刷新和详情自动查源，`VaultDeviceTest` 的分集进度保留，以及 `PlayerSettingsDeviceTest` 的并发设置和清晰度交互。七仓地址仅通过私有管道写入调试包缓存，`DirectoryInventoryDeviceTest` 的清单与场景回归分开运行；记录逐行失败、目录专用和授权交互，不把解析地址计为解码通过。真实网盘扫码、物理蓝牙、手机/电视覆盖升级未完成时不得正式公开，保留候选包与明确未测范围。

Android 高帧率测试用 `qa/make-hfr.ps1` 复用素材。`qa/Test-Hfr.ps1` 的 `baseline,normal,burst,scarce` 使用隔离回归包。`reject` 单独使用无账号的游客包，覆盖拒绝、超时、回退和取消。分别记录地址解析、首包、播放时钟、交帧、屏幕刷新率与音频欠载。具体命令见 [Android 测试指南](https://github.com/binchen6/Liuguang-Cinema-Android/blob/main/CONTRIBUTING.md)。

### 安装与升级

适配包分两路验收。先带旧版在线包升级应用，验证随包更新、线上版本确认、重启与再次检查。另用正式标签索引和独立目录验证实际下载、校验及替换，确保没有命中内置副本。分别记录在线索引来源、成功数、失败数和解压文件比对结果。复测 Windows 返回直连和明确配置代理的场景。见[3.0.1 升级实测与待办](项目经验/复验/3.0.1升级实测与待办.md)。

- 本地试包用 `scripts/build-installer.ps1 -ForceFullUpdate -ReleaseDirectory artifacts/installers/<独立子目录>`。安装器编译暂存目录要建在已校验的输出目录下。同一磁盘上的移动会保留文件的原完整性标签。禁止通过关掉保护或忽略标签检查解决安装失败。
- 用 `scripts/Test-InstallerLaunchSpeed.ps1 -InstallerPath <安装包> -Runs 4 -AssertIssSettings` 检查两个安装脚本及可见向导。分别报告进程创建、启动命令返回和窗口可见时间。默认冷、热上限是 2500、1000 毫秒，CI 显式指定 3500、1200 毫秒。请保留第一次结果。系统检查、文件签名、磁盘和运行负载都可能影响结果，不能把任一区间直接归因于安全软件。
- 在独立用户环境验证全新安装和卸载。Windows 发布任务用新建的临时数据目录执行注册版卸载，传入 `/KEEPDATA`，检查主程序、随附运行时和字体移除且测试数据完整保留。用户当前会话内测试便携覆盖时使用 `/PORTABLE /NOICONS /NORELAUNCH /NOCLOSEAPPLICATIONS` 与明确的隔离目标目录，确认旧清单文件被清理、自建文件保留。再核对附件哈希、全量文件、中文路径启动和本地媒体二次唤起。
- 本机有正在使用的注册版时，运行 `scripts/Test-FullInstallerUpgrade.ps1 -PortableOnly`，增量脚本 `scripts/Test-IncrementalUpgrade.ps1` 省去 `-BaseInstallerPath`。两者都显式指定测试目录，仅读核对安装记录与文件关联。测试进程退出和 DLL 占用的用例只针对临时副本。注册版升级留给独立用户或 CI。注册表备份或恢复核对失败时应报告失败并保留回退文件，不得重建整个扩展名关联项。
- 升级测试保留用户的 `TEMP`、`TMP`。用 `icacls` 只读核对测试程序、更新缓存和解压目录的完整性标签。安装器无法创建临时目录时可能还没有日志。托盘常驻导致占用时，查日志里的 `Calling RestartManager`、登记数量和进程识别结果。用正常用户环境复核，禁止修改权限或标签绕开失败。
- 公开后验证旧版提示的版本、包类型、大小和 SHA-256，分别检查 GitHub API 和网页回退。按附件所在行读取网页估算值，缺失时保留未知状态。主分支在下载前检查临时目录，验证不可写时保留窗口。安装和重新启动仅用隔离副本，核对更新日志、文件摘要和新版检查结果。

QA 构建后重新构建未定义 `WINUI_PLAYBACK_QA` 的常规 Release，再检查安装包与便携版。

## GitHub 正式发布

Windows 3.2.0 的版本记录与草稿正文均保留 `<!-- [FORCE-FULL-UPDATE] -->` 标记。只提供完整安装包与便携包，各附一份 SHA-256。这个版本的工作流、归档和远端验收均只接受上述四个文件。Android 3.2.0 在独立仓库发布，验证同一签名、手机和电视的保留数据升级，并分别校验 APK 和原生源码压缩包。

归档完整更新时，[归档脚本](../scripts/archive-release.ps1)会对草稿和当前构建版本先核对远端正文标记、四个文件的准确名称、上传完成状态和非零大小。缺少远端标记、重复文件、多出的摘要或其他附件都会中止归档。核对后才下载并校验文件摘要。修正草稿后重新执行，保留原标签。已公开的历史版本沿用当时的归档规则。CI 的 `-BaselineOnly` 仅为覆盖升级取旧版文件，不能代替当前版归档验收。

[离线归档自检](../scripts/Test-ReleaseArchive.ps1)在独立测试目录内用合成数据覆盖普通版、完整更新、旧版、基线和文件损坏，检查无暂存目录残留。实测中摘要错误后的临时文件偶尔仍被占用，清理错误可能掩盖校验失败。脚本仅对本轮归档暂存目录的 I/O 错误间隔 200 毫秒重试，最多两次，仍失败时报告原始错误和清理故障。真实发行仍需完成下列远端步骤。

Windows 流水线运行适配包校验时，保持该步骤的 `PYTHONIOENCODING=utf-8`。重定向输出时按系统代码页编码可能导致中文报告写入失败。Java SQLite 回归须用独立进程读回中文路径下的原数据库。

1. 对照上一个公开版本整理 `docs/releases/release-<版本>.md`，同步 Directory.Build.props。核对远端提交、标签与发行状态。确认无敏感内容，检查主文档和经验。
2. 先创建同名、无附件的 Release 草稿，关闭预发行标志。使用正式版本号和新标签。推送目标提交和新标签，检查[发布工作流](../.github/workflows/release.yml)。
3. 检查构建、安装、升级、回归及附件上传。内置组件发布至主分支后，在对应提交上运行 `run-release-regressions.ps1 -AppDirectory $app -WidgetsOnly -VerifyPublishedWidgets`。逐个核对官方下载地址与包内脚本，以独立目录的临时旧版本验证更新预览、确认替换和重新读回。用 `scripts/archive-release.ps1 -Tag <标签>` 归档到本机 `artifacts/installers`。逐项验证安装包、便携包、适用的增量包和 SHA-256。完整更新不得混入增量包。
4. 只有验证通过才从草稿直接公开为正式版，并设为 Latest。核对远端提交、标签、正式版标志、更新通道、下载地址及资产清单。七仓适配包有变动时，主程序发布后再发布同版 ZIP 和索引，核对两端 SHA-256。失败保留草稿和日志，避免改写公开标签或覆盖其他版本。撤回后明确基线，验证保留版本仍可下载。

更多细节见 [构建与归档](项目经验/专题/development.md) 和 [签名与系统提示](项目经验/专题/smart-app-control.md)。

安装器的共用逻辑位于 `installer/Common.iss`。完整和增量脚本共享关闭进程、文件锁及安装边界检查（含 UNC 与映射网络盘 `DRIVE_REMOTE` 预检跳过）；增量脚本在默认路径不存在 `TV.exe` 时继续回退到快捷方式查找。发布流水线检查六份主文档和链接、七份内置适配包、Java 目录兼容、中继生成物、升级与安装后回归。外部参考包未配置时只执行不需要该资源的 Java 组，不能计作完整的外部协议实测。详见 [旧版恢复与升级](项目经验/旧版恢复与升级.md) 与 [七仓与深度优化](项目经验/复验/七仓适配与深度优化-2026-12-14.md)。
