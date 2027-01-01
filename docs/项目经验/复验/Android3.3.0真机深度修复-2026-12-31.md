# Android 3.3.0 真机深度修复与复验（2026-12-31）

> 脱敏说明：本记录不含任何私有仓库地址、凭据、令牌或个人账号信息。测试设备为 Redmi K50（Android 16 / API 36，`arm64-v8a`）；正式版 `cn.liuguang.cinema`（`3.2.3` / `30203`）全程未覆盖、未清除。

## 问题与改动摘要

1. **仓库级播放方案与惰性播放窗口**
   - 将原「优先使用本站的播放方案」统一改为仓库级 **「优先使用本仓库的播放方案」**（`local.playback.repoFiles.<sourceSha>`，不参与跨端同步，自动清理旧单站键）。
   - 关闭本仓库播放方案时，`Catalog.linkedCloud` 与 `Catalog.componentFirst` 放开 `SHARED`/`LINKED`/`NATIVE` 及 `UC` 与可识别 `CloudEpisode`/`push://` 直达应用网盘流程（保留 `DETACHED`/无痕拦截）。
   - `DirectoryHost` 将所有 `player` 操作统一设为 `lazyWindow = true`，消除未弹窗前强制展示「等待站点响应」及 `>= 950ms` 阻塞；`DirectoryWindow` + `Init.java` 增加主线程未取到窗口时的异步唤起与受限重放（`<= 2` 次）。
2. **统一授权回显与原生扫码持久化**
   - `DirectoryContext` 分离 `nativeSink` 与 `cookieBridge`，确保原仓库实现下扫码写入即时跨进程暂存；仅吞掉空值、与桥接值一致的回显及 `lg_site=` 标记，不再丢弃全新扫码凭据。
   - `DirectoryDialogActivity.cancelled()` 与 `DirectoryService.finally` 补齐文件差异对账并暂存；`DirectoryHost` 在超时路径保留已暂存的交互扫码凭据。
   - 扩展 `SHARED_FILE_MAP`、`credentialDirs()`、`providerForFile` 与 `Path.credentialAlias`（覆盖 `TVBox`、`sdcard/TVBox`、`.quark`/`.uc`/`.baidu`/`.ali`/`.aliyun`、`uctvtoken` 与百度 `/api/quota` 只读目标），初始化前预建标准目录以缓解 `File.createNewFile()` ENOENT。
3. **初始化、`.so` 下载、超时与加载器死循环修复**
   - `Path.download` 拆分 `DOWNLOAD_MAX = 64 MiB`、修复重定向先于目录/存在判断、替换前解锁只读目标并在 API 34+ 自动回锁 `.so`/`.jar`/`.dex`。
   - `DirectoryTransport` 为非隔离非无痕原生运行时提供 `registerNativeFallback` / `downloadClient()`（无 Cookie 且阻断 `lg_site=`；隔离/对端保持 `scope.client`）。
   - `DirectoryRuntime` 扩展 `isWritableDclFailure`（`must be read-only` / `must be a readable file`，排除 `Read-only file system`），新增 `alignedZipCache`；根据 `DirectoryQA:D` 现场日志捕获的 `StackOverflowError`，为 `JarFirstClassLoader` 添加 `inFlight` 线程重入保护并移除 `findInDelegates` 中的 `child.loadClass` 回环。
   - `DirectoryHost` 在 `initializing(true)` 期间动态延长截止时间至 60s（外层 65s，`DirectorySessions` 非交互 68s）；`DirectoryService` 将 `RuntimeLru` 升至 12、`lanes` 改为 `ConcurrentHashMap<String, ReentrantLock>`（上限 128）、`directClient` 放宽至 `10s/20s/35s`、`startupDelays` 扩至 7 档并识别 `jar not initialized` / `正在更新` / `正在下载`。
4. **访问所有文件权限（`MANAGE_EXTERNAL_STORAGE`）**
   - 新增清单声明、`SystemIntegration.PERM_ALL_FILES` / `hasAllFilesAccess` / `openAllFilesAccessSettings`、`PermissionUse.AllFiles` 与 `AllFilesPermissionPrompt` 弹窗（`LifecycleResumeEffect` 返回自动刷新站点）。
   - `IReadPublic.aidl` 新增 `oneway void requestStoragePermission()`，衔接 `Init.checkPermission()`、`STORAGE`/`PERMISSION` 故障；`Path.ALL_FILES_ALLOWED` 使用 `ThreadLocal` 隔离并经 `Init.bind()` 传播。
5. **MP3 后缀伪装视频按剧集转 MP4**
   - 新增 `player/Mp3VideoOverride.kt`（`local.mp3AsMp4.v1`，上限 256 LRU，无痕仅存内存不落盘，支持多集作品与单文件网盘目录分组）。
   - `CloudRangeProxy` 支持 `forceContentType` 覆盖；`PlaybackService` 接入 `Mp3VideoOverride.apply` 与 `setMp3AsMp4()`；在 `SoundStage`、`PlaybackOptions`（更多/画面）与 `TvPlayback` 增加开关。（更正：本节早期写作 `forceContentType = "video/mp4"` 与 `mp4FirstExtractorsFactory()` 已被后续生产实现替代，实际为 `forceContentType = "application/octet-stream"`、提示名 `media.bin` 与 `videoFirstExtractorsFactory()`，与 `docs/playback.md` 一致。）

## 验证结果

### 自动化测试与静态检查
- JVM 单元测试（`:app:testDebugUnitTest`，含新增 `Release331RegressionTest`）：**889 total / 888 passed / 0 failed / 0 errors / 1 skipped**
- Node JS 沙箱测试（`Android/qa/test-*.mjs`）：**6 / 6 passed**
- Android Lint（`:app:lintDebug`）：**0 errors / 61 warnings / 1 hint**
- 真机单元测试（`sitelinkqa.debug.test`）：`VaultDeviceTest` + `DirectoryPreferenceDeviceTest` + `DirectoryTransportDeviceTest` + `DirectoryWindowDeviceTest`：**22 / 22 passed**（15.406s）
- `ControlledAccountDeviceTest`：按设计限制仅允许 `cn.liuguang.cinema.qa.debug` 包名（在 `sitelinkqa.debug` 上 2 项触发 `check` 拒绝，未放宽守卫）。

### 9 仓真机探针对比（Redmi K50，`Limit=10, Parallel=3, Decode, SampleMs=1500`）

| 仓库编号 | 基线（`baseline-1231` / `1231b`） | 复验（`postfix-1231` / `1231b`） | 说明 |
| --- | --- | --- | --- |
| 1 | `decodeOk=2 fail=1 timeouts=0 maxHome=7764ms` | `decodeOk=2 fail=1 timeouts=0 maxHome=4991ms` | 首页提速；1 项回环直连被 SSRF 策略拦截（符合预期） |
| 2 | `decodeOk=2 timeouts=0 maxHome=4092ms dirErrs=[dir-query]` | `decodeOk=2 timeouts=0 maxHome=3594ms dirErrs=[]` | 首轮复验抓到 `JarFirstClassLoader` `StackOverflowError`（2×），修复后 `postfix-1231b` 清零且无超时/目录报错 |
| 3 | `decodeOk=4 timeouts=0 maxHome=9073ms maxPlay=7514ms dirErrs=[dir-permission]` | `decodeOk=4 timeouts=0 maxHome=8291ms maxPlay=3923ms dirErrs=[dir-permission×2]` | 播放解析提速近一倍；GoProxy 启动正常 |
| 4 | `decodeOk=1 timeouts=7 maxHome=4533ms` | `decodeOk=2 timeouts=3 maxHome=4441ms` | 超时显著下降，解码成功数翻倍 |
| 5 | `decodeOk=0 timeouts=6 maxHome=11844ms dirErrs=[dir-query]` | `decodeOk=0 timeouts=0 maxHome=8742ms dirErrs=[dir-query]` | `postfix-1231b` 超时清零；残留 1 项为上游 `AiQwMkv.searchContent` `JSON.typeMismatch` |
| 6 | `decodeOk=5 timeouts=0 dirErrs=[dir-query×3]` | `decodeOk=4 timeouts=0 dirErrs=[dir-query×3]` | `DirectoryTransport$Expired` 彻底清零；残留 3 项为上游 `AppYQK` `JSON.typeMismatch` |
| 7 | `decodeOk=3 fail=1 (403) dirErrs=[dir-missing×3]` | `decodeOk=3 fail=1 (403) dirErrs=[dir-missing×3]` | 缺失上游 JAR 类 `Douban2`；Android 16 SELinux 拒绝 `Runtime.exec`（`error=13, Permission denied`，不绕过） |
| 8 | 导入失败（`unread=1`） | 导入失败（`unread=1`） | 本地 JSON 合法（75 条），真机请求报 `SocketException: Connection reset`（ICMP ping 通，属设备网络/远端 RST） |
| 9（25 子仓 / 2011 站） | `decodeOk=3 timeouts=2 maxHome=6122ms` | `decodeOk=3 timeouts=1 maxHome=4516ms` | 首页耗时与超时均改善 |

- 全局日志核验：`DirectoryTransport$Expired` **0 次**；修复后 `postfix-1231b` `StackOverflowError` **0 次**。
- 权限与启动核验：`cn.liuguang.cinema.debug`（`3.3.0` / `30300`）已声明 `MANAGE_EXTERNAL_STORAGE`，系统设置页 `ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION` 在 Redmi K50 正常打开（249ms），冷启动无崩溃（1444ms）。

## 第二轮深度修复（统一授权回显、非网盘详情提速、伪装音乐后缀自动播放与 TV 遥控改造）

1. **统一授权在仓库设置站点的回显与锁争用消除**
   - `DirectoryContext`、`Path`、`DirectoryNativeCredentials` 与 `SiteAccounts` 扩展 `*.cookie`、`ali_tk` / `ali_tk.txt`、`files/aowu/`、`files/Pizazz/` 及最多 16 个非符号链接 `files/` 直接子目录（排除外部存储镜像及缓存目录），使仓库设置站点的网盘登录页直接识别统一授权投影。
   - 将 `scratchInitLock` / `cachedScratchRoot` 与 `syncCredLock` 解耦，消除原有 `3.265s` 级监视器锁争用；增加 `(hash, length, mtime)` 增量写入跳过、`TRANSIENT_IPC_ERROR` 防护与 `removeSyncedFileIfUnmodified()`（保留用户手动扫码覆盖后的原生凭据文件）。
2. **非网盘详情首次失败恢复与目录解析提速**
   - `DirectoryHost` / `DirectoryRuntime` / `DirectoryService` 收紧 `_snapshotFiles` 触发条件并改用 `length:mtime` 首检与 `fileDiffDone` 去重；对只读非交互 `detail` 的瞬时空结果、网络/传输/查询故障及直连 HTTP `IOException` 增加单次短重试（传输故障先失效会话）；`CinemaModel` 在 `open()` / `resolvePlayback()` 取消预取并收紧 `autoAggregate`，首页预取延后至 900ms 且仅取首项。
3. **伪装音乐后缀视频自动无损识别与播放**
   - 完善 `player/Mp3VideoOverride.kt`：非音乐剧集自动识别并无损按视频容器播放 `.mp3`/`.flac` 等伪装后缀，同剧集自动继承；不确定的单文件条目在容器轨道发现视频后自动晋升；仅在必要、不确定或手动切回时提示/切换。
4. **TV 大屏尺度与遥控体验改造**
   - `Design.kt` / `TvChrome.kt` / `TvShelf.kt` / `TelevisionHome.kt` / `TelevisionDetail.kt` / `LargeRooms.kt` / `SettingsPage.kt` / `TvMenu.kt` / `TvPlayback.kt` / `TvSource.kt` / `Live.kt` / `TvRemote.kt` 等：默认 `TV_DEFAULT_FONT_BOOST = 1.18f` 并放大各栏/卡片/剧集/设置尺寸；「搜索」移至「点播」左侧；默认焦点避开「返回」/「关闭」落在常用内容上；菜单与分组支持 75ms 防抖焦点自动切换（不自动触发删除、起播或全站搜索）；主要方向边界支持循环回绕。

### 第二轮验证结果（当前代码与最终构建）

- **JVM 单元测试**（`:app:testDebugUnitTest`，含新增 `cookieAndAliTkAliasesMatchProvidersWithoutFalsePositives` 与 `tvWrapFocusIndexAndScaleDefaults`）：**893 total / 0 failed / 0 errors / 1 skipped**
- **Node JS 沙箱测试**（`Android/qa/test-*.mjs`）：**6 / 6 passed**
- **Android Lint**（`:app:lintDebug`）：**0 errors / 61 warnings / 1 hint**
- **隔离账号真机回归**（`cn.liuguang.cinema.qa.debug`，未卸载/未清数据）：
  - `ControlledAccountDeviceTest#controlledPreferences`（`-e verifyControlledAccounts 1`）：`QUARK` / `UC` / `BAIDU` / `BILI` 均为 **`matched-and-revoked`**；`ALI` 为 `missing-or-expired`（测试机账号未登录/已过期），因此该用例整体及 `controlledCrossRepositoryReuse` 在 `ALI` 处报错退出。
  - `ControlledAccountDeviceTest#controlledOriginalPlayback`（`BILI`）：**PASS**（`videoFrames=27 audioBuffers=74 positionMs=1012 revoked=true`，6.882s）。
  - `Mp3VideoOverrideDeviceTest`（`-e mp3Qa 1`，延迟前台拉起 `MainActivity`，使用复用 `cinema.mp4` 样片并在 `finally` 清理）：**PASS**（8.573s）：`case1=ok auto=true frames=13 size=1280x720`、`case2=ok flac=true frames=11 size=1280x720`、`case3=ok promoted=true frames=5 size=1280x720`、`case4=ok optOut=true privateMemoryOnly=true`。
- **Redmi K50 `cn.liuguang.cinema.debug` 实机核验**（去日志前同逻辑构建）：
  - 稳态 `syncFiles` 从每次 240 次写入降至 **0 次**，应用进程 **`Long monitor contention` 0 次**。
  - 删除手动 `files/aowu/quark.cookie` + `quark.auth` 并重启后，统一授权投影写入 792 字节，仓库 1 设置站点网盘登录显示 **`已登录`**（0 手动扫码）。
  - 仓库 1 `玩偶┃4K` 开启「优先使用本仓库的播放方案」：`DirectoryWindowQA` 耗时 **`579ms`**（`presented=false`，无二维码弹窗、无未登录提示），正常起播恢复。
  - 仓库 1 `浮舟┃APP` 首次打开详情页一次性加载 **8 线路 / 20 集**（含 `uiautomator dump` 约 4s 共 `6196ms`），0 写入、0 锁争用警告。
  - TV 横屏模式核验：「搜索」位于「点播」左侧无重叠，字号与卡片明显放大，设置页焦点下移自动切组并从底部回绕顶部，顶栏左右边缘循环回绕并自动切页，「浏览片架」默认聚焦内容而非「关闭」，TV 搜索默认聚焦输入框而非「返回」。最终安装干净构建（已移除全部 `DirectoryAuthQA` 临时日志）后已恢复 `cn.liuguang.cinema.debug` 为「自动 · 常规手机」与竖屏。
- **未覆盖/受限项**：
  - `cn.liuguang.cinema.qa.debug` 中 `ALI` 缺失/已过期，`controlledPreferences` 与 `controlledCrossRepositoryReuse` 未能完整跑完 `ALI` 分支。（3.3.1 轮已完成 ALI 官方续期并补测 ALI 的 `controlledPreferences` 为 `matched-and-revoked`、`controlledCrossRepositoryReuse` 五服务全过，见下文。）
  - `QUARK` / `UC` / `BAIDU` 的 `controlledOriginalPlayback` 需在设备 `cache/` 预置 `drive-qa-public-*` 样片，本轮未提供故未执行。
  - `MANAGE_EXTERNAL_STORAGE` 在本轮记录时设备处于 `allow`，本轮未强行撤销后实测“拒绝→弹窗→授权→自动刷新”闭环。（后续 3.3.1 轮设备授权已撤销，闭环仍待完成，见下方 3.3.1 段落。）
  - 仓库设置站点「已登录」实机点检在本轮仅覆盖仓库 1，仓库 2–6 尚未逐仓点检；带内置扫码弹窗仓库的 `t0→t1→t2` 延时与跨重启持久化也未在本轮逐一复测。（3.3.1 轮已完成仓库 2–6 点检及现有授权跨重启持久化；内置扫码 `t0/t1/t2` 延时分段仍未做，见下文。）
  - TV「浏览片架」`UP` 键回绕核验在本轮记录时节点 bounds 尚未补充文字确认，当时标为未定；已在下方 3.3.1 段落补全实测 bounds 与可见性结论。

## 未测范围与已知限制

- 干净的 `cn.liuguang.cinema.debug` 安装内，除仓库 1 统一授权实测外，其余仓库的真实个人账号设置页「已登录」人工点选与跨重启复验在本轮记录时仍待补测。（其中仓库 2–6 已在 3.3.1 轮完成点检与冷重启复用核验，见下文；仓库 7–9 等其余仓库不在该点检范围内。）
- 仓库 7 外置可执行程序受 Android 16 SELinux 禁止 `Runtime.exec`（`EACCES`），不能也不应绕过系统安全限制。
- 仓库 8 远端 CDN 在当前测试网络上出现 `Connection reset`，无法在设备侧完成导入与站点探测。
- 仓库 3 个别站点 `dir-permission`、仓库 5 `AiQwMkv` / 仓库 6 `AppYQK` 上游 JSON 结构异常与仓库 7 上游缺少 `Douban2` 类仍需上游组件修正或另行专项适配。

## 3.3.1 版本对齐与最终复验记录（当前事实）

本节记录 3.3.1 版本对齐与最终一轮复验结果，并替代上文所有已被更新的中间状态（包括早先的 938 JVM 记录、“`controlledPreferences` 五服务本轮全测”说法、“仓库 2–6 点检进行中”以及“`MANAGE_EXTERNAL_STORAGE` 仍处于撤销状态”等中间描述）。当前所有代码改动保留在工作区，**未提交、未推送、未建标签**。3.3.1 保持候选状态，**暂不公开发布**，本节不构成最终发版通过结论。

### 版本与文档对齐

- Android `app/build.gradle` 为 `versionCode = 30301`、`versionName = '3.3.1'`；`CHANGELOG.md` 写入本版功能（网盘转存管理删除、150% 字号、授权成功提醒持续展示、媒体通知封面标题、返回/TV 动效、弹幕、横屏片头片尾与连续切集、联动错误/统一授权、双手机加密同步）；`README.md`、`CONTRIBUTING.md`、`THIRD_PARTY.md` 同步 3.3.1 版本、3.3.0 → 3.3.1 升级基线（`30300` → `30301`）、原生源码链接与签名/`-UpgradeFrom` 示例。
- PC `Directory.Build.props` 为 `Version` / `InformationalVersion` `3.3.1`、`AssemblyVersion` / `FileVersion` `3.3.1.0`；新增 `docs/releases/release-3.3.1.md`，根 `README.md` 与 `docs/README.md` 指向 3.3.1 发行记录，并同步 `docs/playback.md`、`docs/design-guide.md`、`docs/repository-site-adaptation.md`、`docs/release.md` 与 `docs/项目经验/README.md`。
- **伪装音乐后缀视频生产实现**：`PlaybackService.open()` 在 `sniffVideo` 为真且走 `CloudRangeProxy` 单文件代理时使用 `forceContentType = "application/octet-stream"` 与提示名 `media.bin`（回环路径 `/cloud/<token>/media.bin`），EXO 侧用 `videoFirstExtractorsFactory()`（`Mp4Extractor`、`FragmentedMp4Extractor`、`MatroskaExtractor`、`TsExtractor`、`FlvExtractor`、`PsExtractor` 优先，其余默认解析器随后，`Mp3Extractor` 最后），与 `docs/playback.md` 一致，不再写成 `video/mp4` 或 `mp4FirstExtractorsFactory()`。

### 已通过项（最终实测事实）

1. **Android 全量 JVM 与 Lint**：最终 `:app:testDebugUnitTest` 为 **943 tests / 0 failures / 0 errors / 1 skipped**；Android Lint 为 **0 errors / 63 warnings**。（早先的 938 通过 / 1 跳过为中间轮次结果，已由本次最终全量替代。）
2. **PC 全量与其他 PC 回归**：PC 全量回归 **2094 checks passed**；联动 912、桌面 149、伪装视频 45、播放压力 56 等其他 PC 回归均已通过。唯一例外是下方单列的 `PageNavigationSmoke` 主窗口冒烟未完成，不得将 PC 全量或分项通过写成主窗口冒烟通过。
3. **3.3.1 QA 包覆盖升级**：3.3.1 QA 包在签名匹配后覆盖安装成功，`versionCode = 30301`，`firstInstallTime` 不变。
4. **统一授权与跨仓复用**：
   - 阿里云盘（ALI）官方续期打通后，`ControlledAccountDeviceTest#controlledPreferences` **本轮只复测了 ALI**，结果为 **`matched-and-revoked`**；其余四服务（QUARK / UC / BAIDU / BILI）的 `matched-and-revoked` 来自第二轮既有记录，**本轮未逐项重跑 `controlledPreferences`**。
   - 跨仓授权复用 `controlledCrossRepositoryReuse`（`crossRepo`）**五个服务全过**（夸克、UC、百度、B 站、阿里云盘）。
5. **仓库 2–6 点检与持久化**：仓库 2–6 均已逐仓点检，应用「已登录」均为 **5 项**；冷重启后五仓的已复用状态仍在。测试期间临时新增的仓库已移除，恢复为原始 **1 个**仓库。现有授权的跨重启持久化已验证（内置扫码 `t0/t1/t2` 延时分段未测，见阻断项）。
6. **伪装后缀视频真机测试（`Mp3VideoOverrideDeviceTest`）**：**通过**；case1 / case2 / case3 / case4 的实际视频帧解码以及 `flac`、`promote`、`privateMemoryOnly` 断言全部通过。此前偶发未起的根因是 **HyperOS BAL**（后台 Activity 启动限制），需在执行 `am instrument` 后由 shell **延迟拉起 `MainActivity`** 才能稳定进入前台测试流程。
7. **EXO 长播压力（`extendedExo`）**：结果 **OK**，`Time 1160.956s`，原始指标 `final1150357 elapsed1149754 stalls0 maxOffset546 maxSampleGap592 minBuffer11952`，全程 **`dropped=0`**（无丢帧），`stalls=0`。
8. **平台与系统适配测试**：`PlatformDeviceTest` **2 个用例通过**，权限检查计数 **13**。
9. **授权通知测试（`AuthorizationNotificationDeviceTest`）**：全类 **4 个用例连续两遍通过**。真机 OEM（HyperOS）行为实测如下：
   - 应用代码侧不再给成功通知设置 120 秒 `timeoutAfter`，但 HyperOS 会把未设 timeout 的通知改为默认 **`PT72H` = `259200000` ms**（72 小时），并非永久无限期驻留。
   - 成功通知为 **`ongoing` 且无 `autoCancel`**（`autoCancel=false`），**2.5 秒后仍在**；**真实点击通知卡片回到 App 后通知取消**（移除）。
   - OEM 报告 **`promotedAllowed=false`**、**`hasPromotableCharacteristics=false`**，因此**原生 Live Update 晋升与物理超级岛（物理岛）渲染未证实**，不能写成已通过。
10. **其他已通过的检查**：TV「浏览片架」在「精选推荐」按 `UP` 回绕到「继续观看」，焦点 `bounds[316,437][2988,653]` 可见且非「关闭」；网盘定向 27 项、媒体定向 23 项通过；PhoneSync 真实 TLS 回环 21 项通过。

### 未测、未闭环与发布阻断项（明确保留）

1. **Windows `PageNavigationSmoke` 主窗口冒烟未完成（阻断）**：两次运行都因**首次阅读按钮 5 秒倒计时**且窗口 **`foreground=false`** 而未能完成流程，**不得写主窗口通过**。PC 全量 2094 checks 与其他 PC 回归通过均不能替代该项。
2. **原画测试未做（阻断）**：`drive-qa-public-quark` / `drive-qa-public-uc` / `drive-qa-public-baidu` 当前在测试设备上**仍不存在**，夸克、UC、百度的原画 `controlledOriginalPlayback` **未做**，不能用 B 站 `controlledOriginalPlayback` 通过替代。
3. **`MANAGE_EXTERNAL_STORAGE` 授权闭环未形成（阻断）**：撤销该权限后实测仓库 3 第 6 站实际播放，在授权（允许权限）后遇到**上游 `NullPointerException`**，**没有形成「权限弹窗 → 授权 → 自动刷新」闭环**。测试后**两个包的 `MANAGE_EXTERNAL_STORAGE` 权限均已恢复为 `allow`**，但该项仍列为**未闭环**，**不能写通过**。
4. **内置扫码 `t0 / t1 / t2` 延时分段未做（阻断）**：内置扫码弹窗的 `t0` / `t1` / `t2` 延时分段未测；已验证的仅为**现有授权跨重启持久化**。
5. **真实双手机同步未测（阻断）**：当前**无第二台 Android 设备、无 AVD**。双手机加密同步仅完成**真实 TLS 回环 21 项**通过，真实两台 Android 手机之间的扫码邀请、TLS 证书 pin、断线/取消恢复与数据双向合并未测。
6. **原生 Live Update 晋升与物理岛渲染未证实（阻断）**：受 HyperOS 默认 `PT72H` 超时与 `promotedAllowed=false` / `hasPromotableCharacteristics=false` 限制，常驻仅证实为 `ongoing` + 无 `autoCancel` + 点击卡片回 App 取消的通知行为，原生 Live Update 晋升和物理超级岛渲染未证实。
7. **正式发版流程未执行（阻断）**：尚未制作并核验正式签名包的 `-UpgradeFrom` 升级、未建草稿与标签、未跑标签 CI、未做下载归档与摘要复核，也未公开。上述阻断项全部关闭并走完发版流程前，**3.3.1 保持候选、暂不发布**。


## 2027-01-01 3.3.1 最终发版收口（本节取代上文所有“暂不发布/候选阻断”结论）

### 已完成的补充验证

- **ALI 与仓库复用**：阿里云盘官方令牌续期后，`controlledPreferences` 的 ALI 分支为 `matched-and-revoked`；`controlledCrossRepositoryReuse` 五个服务全部通过。仓库 2–6 的“已登录”点检与现有授权跨重启持久化完成，临时导入仓库已清理并恢复原始 1 个仓库。
- **三网盘原画样片与真实产品修复**：用户删除旧样本后，使用新增 `ControlledUploadFixtureDeviceTest` 在远端新建独立 QA 目录、上传合成样片并创建短期分享，再运行 `controlledOriginalPlayback`：QUARK `videoFrames=28 audioBuffers=73 positionMs=1095`、UC `videoFrames=56 audioBuffers=0 positionMs=1055`（音频数不作通过判据）、BAIDU `videoFrames=27 audioBuffers=70 positionMs=1044`，三者撤权全部通过；远端目录、分享和本地回执均已清理。根因修复：BAIDU `/api/filemetas` 返回数组字段为 `info`，旧代码只读 `list`；已在白名单和解析处兼容 `info ?: list`，未把提取码写入样本或日志。
- **Windows 主窗口冒烟**：Windows 解锁后 `Test-PageNavigationSmoke.ps1` 通过，覆盖主窗口、主导航、设置分区与空配置提示，输出位于 `artifacts/runs/page-331-unlocked`；PC 全量为 **2094 checks passed**。
- **通用站点与全仓刷新**：原生窗口、惰性窗口一次性投递、凭据覆盖、窗口关闭与误报弹窗修复后，摸鱼与饭太硬样本未再出现 `EMPTY_PLAYER`（“站点播放接口未返回内容”）或“二维码弹窗打开失败”，两仓各有 8 个样本解析出地址，原生 UI、交互配置、凭据复用、选集与切线通过；未做人工扫码后的视频帧验收。下拉刷新改为整仓同步并有回归覆盖。
- **动效与返回收口**：
  - 首页真实加载空态恢复低数量、单层平移的扫光骨架（非 TV、非减少动效）。
  - 共享封面改用官方 `sharedElement`，来源 key 为 `SharedArtworkKey(identity, origin, wide)`；目标左侧主封面按来源选择同一 `wide` 图，宽背景目标不再抢 key。搜索结果行与推荐横幅「详情」按钮补齐 `route.select` 来源，修复点击后只走普通淡入的问题。
  - 去掉详情卡片 `MenuOrigin` 整页缩放与共享封面的叠加、共享期间高斯模糊、未使用的逐帧圆角动画状态，以及 Shell 层因 `sharedRoute.active` 导致的整壳重组。共享边界采用阻尼弹簧。
  - 修复 `SeekableTransitionState` 返回时 outgoing 因 `previous == destination` 条件不成立而静止约 450ms 后跳变的问题，去掉 `moving` 中该错误条件。
  - 按用户最新要求，详情页关闭预测性手势返回并注册标准 `BackHandler`：预测开始/进度/取消后仍停留详情，标准返回回调进入正常返回栈；测试 `SharedElementDeviceTest` 两项全部通过。
  - TV 模式禁用 `SharedScene` 和 `MenuOrigin` 菜单来源，只保留短暂透明度过渡。按用户要求本轮只实测手机模式；Redmi 物理 DPI 恢复为 **560**（`wm density reset`），分辨率 1440×3200，`firstInstallTime` 保持 `2026-12-18 23:23:01`。
- **手机模式性能与测试**：最终全量 JVM **954 tests / 0 failures / 0 errors / 1 skipped**；Lint **0 errors**（warnings 随构建版本在 63–66 间变化，无 error）。干净不截图测量中，共享封面进入 `intervalP50=16.50ms, intervalP95=16.53ms, late=0`，返回 `intervalP50=8.25ms, intervalP95=24.65ms`；详情取消预测事件和标准返回用例通过。设置热首开 8 次 `contentUs` 为 111–164ms，错过 deadline 每轮 1–2 帧。视觉核对使用 `screenrecord` 与 FFmpeg 抽帧，排除了早期 PixelCopy 回调排队造成的时间标签错位。诊断用临时视频、Bitmap 和本地回环服务均已关闭/清理。

### 保留边界（按用户决定不阻塞本次发版）

- `MANAGE_EXTERNAL_STORAGE` 测试遇到仓库上游 NPE，未形成完整权限闭环，用户要求跳过有上游问题的站点，权限已恢复 allow。
- 内置扫码 `t0/t1/t2` 延时分段未测；搜索预测默认开启与 TV 拼音/九键优化已在 3.3.1 实现并回归，见 [3.3.1 发版说明](../../releases/release-3.3.1.md)。
- 小米 15 Pro 已断开，真实双手机同步与 OEM 物理超级岛由用户发布后自测；HyperOS 的 `PT72H` 默认超时和 `promotedAllowed=false` 如实保留，不宣称物理 Live Update 已验证。
- 仓库 7 SELinux `Runtime.exec` / 缺 `Douban2`、仓库 8 `Connection reset`、仓库 3 个别 `dir-permission`、仓库 5/6 上游 JSON 异常继续作为外部限制记录。

### 发版结论

上述自动化、真机手机模式和 Windows 主窗口证据未发现相较 3.3.0 的阻塞性新增回归；双端版本号 `3.3.1`（Android `30301`）可进入草稿、标签 CI、Android 原证书离线签名、归档摘要核对和正式公开流程。正式签名 APK 仍须通过 `Test-ReleaseApk.ps1 -Signed -UpgradeFrom` 以官方 3.3.0 APK 为基线验证后才能上传草稿。
