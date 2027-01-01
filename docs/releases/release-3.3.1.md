# 流光影院 Windows 3.3.1

本版将电脑端与安卓端版本号继续对齐到 **3.3.1**（Windows `Version` / `InformationalVersion` 为 `3.3.1`，程序集与文件版本为 `3.3.1.0`；Android `versionName` 为 `3.3.1`、`versionCode` 为 `30301`）。电脑端重点修复站点解析与深度解析联动报错、跨端授权粒度和 Android↔Android 同步入口，并补齐 `.mp3` 等伪装后缀视频识别与可选 TMDB 元数据；安卓端带来网盘转存管理删除、150% 字号、常驻授权提醒、媒体通知封面标题、横屏片头片尾与连续切集、弹幕修复、通用站点窗口适配、点播整仓下拉同步、共享封面动效与流畅度打磨。

## 电脑端更新

- **双端联动与深度解析修复**：修复手机暂时无法读取站点、原生窗口未就绪与目录交互误判导致的解析联动报错；目录故障与能力缺口改为不泄露凭据/路径的固定机器码，电脑端按操作类型、连接介质与分段转发能力给出可执行中文指引。优化手机端授权交互，避免逐站点重复手动允许电脑交互与媒体转发。
- **Android↔Android 数据同步**：新增手机到手机一次性加密同步。使用 TLS 1.2/1.3、临时证书 SHA-256 pin、一次性口令 HMAC 双向证明和六位安全码，按双方范围与方向交集同步，不写入电脑配对身份。真实 TLS 回环 21 项测试通过；用户指定发布后自行做双机实测。
- **伪装音乐后缀视频识别（`Mp3VideoOverride`）**：针对 `.mp3`、`.flac` 等伪装成音频文件名的视频剧集，结合系列标题和同目录继承自动标记并播放为视频，避免被 `Content-Type: audio/*` 或后缀重新改回音乐模式；用户仍可手动切回音频。
- **可选 TMDB 元数据服务（`TmdbService`）**：新增开关、v3 API Key / v4 Token 配置（DPAPI 保存）、连通性验证、自定义镜像与有界缓存；详情页补充演职员与影片元数据，不替代本机片源身份。

## 安卓端 3.3.1 更新要点

- **通用站点适配与全仓刷新**：修复原生窗口提前备好、惰性窗口一次性投递、原生凭据覆盖、窗口关闭回执与纯失败消息误判，解决部分站点“站点播放接口未返回内容，请检查线路或授权状态”和“二维码弹窗打开失败，请重试”。摸鱼与饭太硬仓库的样本原生窗口、交互配置、凭据复用、选集、切线与解析实测未再出现上述两类误报，适配均为通用协议行为，不按仓库名或地址硬编码。手机点播页下拉改为当前仓库清单加全部站点的有界并行同步，支持取消与旧运行隔离。
- **网盘与字号**：云盘页可管理并安全删除当前账号“流光影院”目录中的已转存副本，删除前实时核对远端目标并跳过正在播放文件；界面字号上限扩展至 150%。
- **通知与联动授权**：授权成功提醒设为 `ongoing` 且无 `autoCancel`，点击回 App 后取消；媒体通知统一标题、副标题与有界封面预取，避免换集串图。ALI 授权复测与跨仓复用通过。
- **播放器体验**：跳过片头片尾接入横屏底部菜单并支持当前时间一键保存，TV 支持上键快速唤起；针对手机、平板、TV 优化横屏控制层密度、画面完整性与焦点流转；修复弹幕未完全离屏即消失的问题，改进连续跳进度、提前切集与长播稳定性。
- **动效与 TV 策略**：共享封面从 Compose `sharedElement` 改为自持的“封面行程”——来源封面与详情海报把窗口矩形写进同一个锚点，壳层用一个临界阻尼弹簧在两者之间插值，进入与返回共用同一条曲线和同一份矩形，返回就是进入的倒放，彻底消除原先返回时封面直接落到终点、只剩淡入淡出的阉割现象。封面上的标题、评分、进度等装饰在起飞前淡出、落位后淡入，飞行层不再中途切断它们；飞行层复用来源封面已解析的图片请求，不重复解析、下载或解码。首页根页面在行程期间保留合成，返回不再整页重建。详情页按用户要求禁用预测性手势返回，使用标准返回回调；TV 模式与“减少动态效果”不启用行程，TV 菜单不再创建 `MenuOrigin`。真实加载空态保留低数量单层扫光骨架。
- **搜索页返回与播放器手势**：修复详情页「搜索相关片源」返回时画面冻结约 1 秒的问题。根因是搜索结果流式到达时每张封面的 85ms 交叉淡入同时在飞，离开帧排在这些图层与纹理工作之后；改为搜索页封面不做交叉淡入，其余页面观感不变，返回最慢帧由 1020–1400ms 降到 226–248ms。播放器横屏下亮度/音量竖向手势不再接管通知栏下拉、底部小横条与左右返回手势带（`WindowInsets.systemGestures` 与上/下 32dp、左/右 40dp 取较大者），竖屏与关闭「手势调节」时行为不变。
- **原画与 BAIDU 修复**：通过受控上传夹具新建远端测试目录、上传样片并创建短期分享，QUARK、UC、BAIDU 的 `controlledOriginalPlayback` 全部完成视频帧解码与撤权；发现 BAIDU `/api/filemetas` 数组字段为 `info` 而代码只读 `list` 的真实产品问题，已兼容 `info ?: list` 并补回归测试。

## 验证结果

- **Android**：全量 JVM `961 tests / 0 failures / 0 errors / 1 skipped`；`lintDebug` 与 `lintRelease` 均 0 issues；`SharedElementDeviceTest`（两项）、`SettingsMotionDeviceTest`、`SearchReturnDeviceTest`、`TvKeypadDeviceTest`（4 项）与 `SitePredictionDeviceTest` 真机通过；`TvCatalogPredictionsTest`、`SearchRelevanceTest`、`DiscoveryTest`、`TitlePronunciationsTest` 通过。搜索页返回最慢帧 `workMax=226–248ms`；真实站点预测抽测中过期 query 回写 0 次、无痕模式请求 0 次。共享封面干净帧指标（`captureFrames=0`，Redmi 手机模式）：进入 `intervalP50=8.25ms`、`intervalP95=24.75ms`、`late=0`；返回 `intervalP50=8.25ms`、`intervalP95=16.51–24.73ms`、`late=0`；改造前同一夹具为进入 `intervalP50=16.51ms`/`intervalP95=33.02ms`、返回 `intervalP50=16.50ms`/`intervalP95=49.53ms`/`late=1`。QA 包以匹配签名覆盖升级至 `30301`，`firstInstallTime` 不变。
- **Windows**：全量回归 **2094 checks passed**；Windows 解锁后 `Test-PageNavigationSmoke.ps1` 通过（主窗口、主导航、设置分区与空配置提示）；`Test-ReleaseArchive.ps1` 与文档检查通过。
- **网盘原画**：QUARK `videoFrames=28 audioBuffers=73 positionMs=1095`；UC `videoFrames=56 audioBuffers=0 positionMs=1055`（不以音频计数作通过判据）；BAIDU `videoFrames=27 audioBuffers=70 positionMs=1044`，三者 `revoke` 均通过，远端测试目录、分享和本地回执均已清理。
- **联动与仓库**：ALI `controlledPreferences` 复测为 `matched-and-revoked`，`controlledCrossRepositoryReuse` 五服务全过；仓库 2–6 已登录点检与现有授权跨重启持久化完成，临时仓库清理后恢复原始 1 个仓库。`Mp3VideoOverrideDeviceTest` 与 `extendedExo` 长播（1160.956s，dropped=0、stalls=0）通过。授权通知全类 4 项和 `PlatformDeviceTest` 通过。TV「浏览片架」UP 回绕到「继续观看」，bounds `[316,437][2988,653]`。

## 保留边界与未测范围

- `MANAGE_EXTERNAL_STORAGE` 撤销后测试站触发上游 `NullPointerException`，未形成完整权限弹窗到自动刷新闭环；用户要求跳过有上游问题的站点，权限已恢复 allow。
- 内置扫码弹窗 `t0/t1/t2` 延时分段未测；现有授权的跨重启持久化已验证。
- 小米 15 Pro 已断开，真实双手机同步和 OEM 物理超级岛由用户在发布后自行验证；HyperOS 将未设超时的通知记为默认 `PT72H`，`promotedAllowed=false` / `hasPromotableCharacteristics=false` 下不宣称物理 Live Update 已验证。
- 仓库 7 的 SELinux `Runtime.exec`（EACCES）与上游缺 `Douban2`、仓库 8 网络 `Connection reset`、仓库 3 个别 `dir-permission` 和仓库 5/6 个别上游 JSON 异常保持外部限制记录。
- 搜索发现四项开关默认开启（用户主动关闭值保留），站点预测与 TV 九键/拼音混合预测的未提交实现已随本版一起通过全量 JVM、Lint 与真机回归；TV 九键连按已用真实 `KeyEvent` 序列在仪器测试中验证字符串循环与 950ms 超时，TV 预测的实体电视验证仍需在符合 `TelevisionDeviceTest` 规则的隔离环境补做，本次不宣称已验证。
- 共享封面打开方向仍存在一次详情页首帧绘制尖峰（`draw` 阶段 100–230ms，随图片缓存状态波动），来源是详情页整页首次绘制而非行程本身；改造前同一位置同样存在且 `workP95` 更高。返回方向首帧为 100–140ms 的合成尖峰。本轮手机动效实测在 Redmi 手机模式完成，DPI 已恢复物理 560。
