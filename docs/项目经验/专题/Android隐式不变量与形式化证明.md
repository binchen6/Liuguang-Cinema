# Android 隐式不变量与形式化证明

本文记录对流光影院 Android 端（`Android/`）的系统性审计所识别的隐式不变量、发现的反例、修复方案，以及对应的属性测试（PBT）见证。

> 说明：所有属性测试均位于独立 Android 仓库 `Liuguang-Cinema-Android` 的零依赖确定性框架 [PropertyTest.kt](https://github.com/binchen6/Liuguang-Cinema-Android/blob/main/app/src/test/java/cn/liuguang/cinema/testutil/PropertyTest.kt)（支持 `PBT_SEED` 与 `PBT_TRIALS` 环境变量及贪心收缩）。

## 1. 安全与 SSRF 边界

| 编号 | 隐式不变量 | 反例 / 风险 | 修复 | PBT 见证 |
| --- | --- | --- | --- | --- |
| S1 | 外部/跟踪器/镜像地址不得指向环回、内网、CGNAT、保留地址或含 userinfo | 原 `MagnetStream` 仅检查 `127.`、`10.`、`192.168.`、`169.254.`，漏过 `172.16/12`、`0.0.0.0`、`100.64/10`、`[::1]`、`fc00::/7`、`fe80::/10` 及 userinfo | `TorrentInputParser.isPublicHost` 与 `isSafeTrackerUrl` 完整覆盖 IPv4/IPv6 保留段与 `.local/.lan/.internal/.arpa` | `MagnetPropertyTest#trackerSsrfFilterBlocksPrivateIpv4Ipv6CgnatAndLocalHosts` |
| S2 | TMDB 自定义 API/图片镜像必须为公开 HTTPS 端点 | 任意 `http://` 或内网地址可能造成凭证泄露或 SSRF | `TmdbService.sanitizeBase` 强制 `https://` + `Net.isPublicEndpoint` | `TmdbPropertyTest#sanitizeBaseRejectsInsecureAndPrivateMirrors` |
| S3 | 网盘 Cookie 仅在官方 HTTPS 同域（含 UC `ucweb.com`）发送，禁止重定向重放 Cookie | 重定向回同 URL 若不消费一次性授权可能泄露凭据 | `Servers.allowDriveCookie` + `DriveMediaAccess` 一次性 `AtomicBoolean` 守卫 | `CloudDrivePropertyTest#allowDriveCookieEnforcesHttpsPublicAndProviderDomains`、`DriveDirectPlaybackTest` |
| S4 | 网页 URL 校验不得允许显式 `:0` 端口或二次 `URI` 解析差异 | 旧 `String.web()` 双重解析且未拒绝 `:0` | 重写 `String.web()` 拒绝 `:0` 并仅在 query 内放行 `[]{}|^` | `CoreInvariantsPropertyTest#webUrlRejectsPortZeroAndAllowsQueryBrackets` |
| S5 | 本地仓库 ZIP 解包与别名解析必须 Fail-Closed 防符号链接逃逸 | `canonicalFile` 早于 `hasSymlinkUpTo` 调用，畸形 EOCD/ZIP64 可绕过检测 | 先执行 `hasSymlinkUpTo` 再解析 `canonicalFile`；`hasSymlinkEntry` 校验 EOCD 边界并拒绝 ZIP64/多盘（截断的 22..64 字节 EOCD 亦 Fail-Closed 拒绝） | `LocalRepositoryStorageTest`、`CatalogCompatPropertyTest#truncatedZipEocdFailsClosedInSymlinkCheck` |

## 2. 隐私与无痕模式（No-Write）

| 编号 | 隐式不变量 | 反例 / 风险 | 修复 |
| --- | --- | --- | --- |
| P1 | `private == true` 时不得写入本地偏好、进度、封面缓存、TMDB 缓存或同步游标 | 多处 UI/缓存回调（`EpisodeOrder.save`、`EpisodeTiming.save`、`catalogLayout.*`、`CoverArt`、`DeviceSync`）缺少写前/落盘前重检 | 全部写入点及异步落盘回调均增加 `!store.flag("private")` 守卫；切换无痕时清空 TMDB 内存缓存 |
| P2 | 敏感凭据（`ai.key`、`tmdb.apiKey`、`local.repoNativeCreds.v1.*`）必须纳入脱敏与本地保留集合，且不得同步进 `LinkedChoices` | `linkSensitiveValues()` 原先未覆盖 `tmdb.apiKey` 与原生凭据；`PreferenceInteropTest` 严格断言同步键集合 | `Vault.loadedKeys(prefix)` 纳入敏感值脱敏；`tmdb.*` 保持纯本地、`tmdb.apiKey` 加入 `LocalMaintenance.preservedKeys` |

## 3. 并发、取消与会话边界

| 编号 | 隐式不变量 | 反例 / 风险 | 修复 |
| --- | --- | --- | --- |
| C1 | 磁力/种子会话若在 `open()` 完成后协程被取消或 `!accept()`，必须立即释放临时会话与目录 | 4 处调用点（`CinemaModel` x2、`Library`、`TvPushDialog`）存在僵尸会话泄漏 | 所有调用点在 `CancellationException`、`!accept()` 或 `play()` 异常路径调用 `MagnetStream.close(opened.film.id)` |
| C2 | `erase()` 清理临时磁力目录不得依赖 `canonicalFile == absoluteFile` | Android 上 `/data/data` 为 `/data/user/0` 符号链接，导致条件永假、磁盘泄漏 | 改为校验 `root.canonicalFile.parentFile == cacheDir.canonicalFile` 且名称匹配 `p2p-[0-9a-f-]{36}` |
| C3 | 32 位 ARM 上 `libtorrent4j` 不得使用 `mmap` 磁盘 I/O | 缺省 `mmap` 易触发 OOM / `SIGBUS` | 启用 `SessionParams.setPosixDiskIO()` |
| C4 | 站点扫码凭证在用户点击返回后不得被 `dismissed` 标志丢弃，且不得误删非 `SHARED` 原生凭证文件 | `DirectoryHost` 在 `dismissed` 时丢弃 `pendingNativeCreds`；`DirectoryContext.syncSharedCredentialFiles` 误删 `uc.txt`/`ali_token.txt`；`detectClearedSyncedProviders` 扫描 `cache/` | `pendingNativeCreds` 改为合并保留并在退出时落盘；`syncedFileHashes` 保证仅删宿主同步且未改写的文件；仅在显式操作且位于 `files/` 下检测清空 |

## 4. 存储与 CRDT 收敛

| 编号 | 隐式不变量 | 反例 / 风险 | 修复 | PBT 见证 |
| --- | --- | --- | --- | --- |
| D1 | 偏好与单作品选择合并（`mergePreferences` / `WorkChoices.apply`）在相等时间戳下必须满足交换律、幂等律 | 原先未定义 `existing.at == record.at` 时的决胜规则 | 增加字典序确定性决胜 `existing.value >= record.value` | `AuthPersistencePropertyTest#workChoicesApplyHasDeterministicTieBreakOnEqualTimestamps` |
| D2 | 原生凭据 `merge()` 必须幂等且严格受限于 `MAX_TOTAL` | 多次回放可能膨胀或超限 | 校验字节长度与字段上限并覆盖写同键 | `AuthPersistencePropertyTest#nativeCredentialMergeIsIdempotentAndRespectsSizeBounds` |
| D3 | `DirectoryNativeCredentials` 按服务清理不得误伤无关配置键（如 `quality`、`validity`、`normalize`） | 原先子串匹配 `ali` 误删普通配置 | 改为精确词边界正则 `ucMatch` / `aliMatch` | `AuthPersistencePropertyTest` |

## 5. 播放、解析与 Range 协议

| 编号 | 隐式不变量 | 反例 / 风险 | 修复 | PBT 见证 |
| --- | --- | --- | --- | --- |
| M1 | `HlsTimeline.toOriginal(p)` 对任意输入 `p` 必须单调不减且落在 `[0, originalMs]` | 负值或超出 `cleanMs` 的位置可能越界 | 先 `coerceIn(0, cleanMs)` 再累加偏移 | `CoreInvariantsPropertyTest#hlsTimelineToOriginalIsMonotonicAndClamped` |
| M2 | `DirectoryMedia.Frame.matches` 对开放式 `bytes=start-` 应兼容 RFC 9110 截断 206 前缀，同时拒绝错位/越界/闭合不匹配 | 旧逻辑拒绝合理短 206 前缀，导致部分代理播放失败 | 放行 `last == null && start == first && bytes > 0 && start + bytes <= total`，保留全部负例断言 | `DirectoryMediaTest#openClosedClippedAndSuffixRangesMatchOnlyTheirOriginalCoordinates` |
| M3 | `EpisodeAddress` 仅在 `#` 后出现明确协议头时视为多画质串，不得把单链接 `#fragment` 误拆 | 宽泛计数导致含 `#fragment` 的非法回环代理被拆成两段绕过拒绝 | 要求匹配 `#(?:[^#]*\$)?(?:https?://\|proxy://\|//)` | `PlayerEnvelopeTest#loopbackIsNeverOpenedOrUsedAsAGenericRedirect` |
| M4 | 百度 `dlink` 返回 `http://` 时需升级 `https://`；`errno == 31326` 或空 `dlink` 才可回退官方 HLS 流，其他拒绝必须直抛 | 非 SVIP / 防盗链失败无法播放，而误捕获会吞掉权限拒绝 | `DrivePlayerReply` 仅对百度升级协议；`DriveFileAddress` 精准分流 `31326` / 空地址 | `CloudDrivePropertyTest#baiduHttpDlinkIsUpgradedToHttpsAndAccepted`、`DriveDirectPlaybackTest` |
| M5 | 磁力多文件包默认应选中自然排序第 1 集并过滤宣传样片，而非最大文件 | 原先 `maxByOrNull(size)` 选中中间集且 `E10` 排在 `E2` 前 | `TorrentFileCatalog.filterAndSort` 引入中位数样片过滤与补零自然序键 | `MagnetPropertyTest#fileCatalogSortsNaturallyFiltersSamplesAndDefaultsToEpisode1` |
| M6 | 滑块/进度计算 `railFraction` 在 `NaN`、`±Infinity` 或越界输入下必须返回 `[0, 1]` 有限值 | 异常时长可能触发 UI 布局崩溃 | `isFinite()` 检查 + `coerceIn(0f, 1f)` | `TvRemotePropertyTest#railFractionIsAlwaysFiniteAndClampedInUnitInterval` |

## 6. 类加载、兼容层与加密算法

| 编号 | 隐式不变量 | 反例 / 风险 | 修复 | PBT 见证 |
| --- | --- | --- | --- | --- |
| L1 | `BootstrapParent` 不得让宿主类（如 `kotlin.*`）无故查询 `owner.lookup`，也不得强行将 `okhttp3.*` 列为 parent-first | 破坏 `DirectoryCompatibilityTest` 隔离契约 | 仅对 `shimPrefixes` 启用 JAR 优先委派，移除 `okhttp3./okio.` 强制 parent-first | `DirectoryCompatibilityTest` |
| L2 | `DirectoryPackage.zipOffset` 必须基于 EOCD 精确回算 ZIP 起点 | 图片头内嵌入 `PK\x03\x04` 字节会骗过前向扫描 | 优先通过 `PK\x05\x06` EOCD 计算 `eocd - cdSize - cdOffset`，覆盖 PNG/JPEG/GIF/WebP/BMP | `CatalogCompatPropertyTest#zipOffsetLocatesExactZipStartAcrossImagePrefixes` |
| L3 | `Modules.js` 中 `CryptoJS.AES` 在 ECB 模式下不得执行 CBC 的 IV 异或 | 原先无论 `cfg.mode` 为何均执行 IV 异或，导致所有 ECB 站点解密失败 | 区分 `isEcb`，补齐 `ZeroPadding` 与 `HmacMD5/SHA1/SHA256` | Node `crypto` 字节级交叉验证（已通过） |
| L4 | `LocalProxyEndpoint` 必须支持单参数、合法非零端口、JSON 头内嵌公开 URL，且仍拦截内网 SSRF | 原先过于严格误拒合法代理路由 | 放宽至 `2..64` 字段并拒绝 `:0` 端口，校验 JSON 内嵌地址公共性 | `CatalogCompatPropertyTest` |
| L5 | `TMDB` 元数据增强不得修改 `Episode.name`、`Film.year`/`area`/`director` | 修改会破坏续播键 `historyKey`、选集顺序与跨端 `WorkMatch` | 仅以 `DetailState.tmdb` 与 `Artwork` 覆盖层呈现 | `TmdbPropertyTest#parseTitleStripsReleaseNoiseAndIsIdempotent` |
