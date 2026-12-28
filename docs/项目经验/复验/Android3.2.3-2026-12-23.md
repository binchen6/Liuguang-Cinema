# Android 3.2.3 通用解析、统一授权闭环、缓冲/ABR 重构、本地包导入与 Redmi K50 真机复验（2026-12-23）

本记录对应 Android `3.2.3`（`versionCode 30203`，标签 `v3.2.3`）。全部改动均严格保持协议级通用实现，不针对私有测试仓库或单站硬编码，所有真机验证均在隔离测试包与 Redmi K50（Android 16 / API 36，`arm64-v8a`，Wi-Fi 在线）完成，不含私有地址或账号明文。

## 关键根因与通用修复

1. **通用分集解析提速、兼容性增强与自动换线恢复**：
   - 在 `EpisodeAddress.kt` 诊断实测（Input 4 第 16、17、20、29、30、39、40 站）中发现两个核心阻断点：
     - `permitsEmptyText` 原先仅靠 20 条 `benignEmptyHints` 白名单判断良性空返回，导致非权限类解析错误消息被判定为 `emptyAddress = false`，阻断了 `RouteRecovery.resolveSameEpisode` 切换到正常备用线路（例如第 17 站 `line=0` 空地址、`line=1`/`line=2` 可解析）。现改为严格拒绝词排除策略（长度 ≤ 240、先剥离良性失效短语、扩展地区/版权/风控/验证码/频繁/限流等拒绝词库），同时保留 `permitsEmptyResponse` 结构/状态码检查与 `alternate` 的严格空提示校验。
     - `EMPTY_PLAYER` 兜底嗅探将含 `@` 分隔的蜘蛛内部元组（如第 39、40 站 `idLen=62, at=3`）直接送入 `WebSniffer`，返回 HTTP 400 的 `MediaPageFailure` 穿透了 `playbackAttempt` 并中断了换线。现对 `id.count { it == '@' } >= 2` 跳过无效嗅探，并将 `MediaPageFailure` 捕获回退为 `throw e` 以继续尝试同集备用线路。
   - 修复 `WebSniffer.kt` 死代码 bug：轮询数组为 `longArrayOf(0L, 350L, 800L, 1400L, 2200L)`，而 HTML 文本正则提取分支误写 `wait == 700L`，导致 `extractMedia` 从未执行；现修复为 `800L`，并补充带引号协议相对地址（`//host/...`）提取（遵守 `publicOnly` 校验）、3 秒 `fastProbe` 直链探测及 `path`/`query` 分离防误匹配。
   - 新增 `ParserHealth` 健康度排序与最多 3 路交错并发波次解析；`parse=1 && !jx` 网页嗅探失败后回退公网解析器池；`MAX_AUTO_LINES` 扩至 5、自动换线预算升至 14 秒；兼容非首位 `do=` 代理参数重排及本机代理 3xx 重定向头继承。
2. **网盘 / B 站仓库级统一授权闭环与单仓清除**：
   - 新增 `DirectoryNativeCredentials.kt` 并扩展 `IReadPublic.aidl`、`DirectoryContext.java`、`Path.java`、`DirectoryHost.kt`、`SiteCookieCall.kt`、`SiteAccountDialogs.kt` 与 `CinemaModel.kt`。
   - 流程闭环：播放网盘/B 站资源未登录时弹出统一授权（保留回退原仓库实现选项），授权成功后自动关联并复用至当前仓库且默认回交原站实现播放；仓库设置页可实时读取已登录状态与已保存 Cookie；单仓清除仅作用于当前仓库，并通过 `clearedInCall` 防护阻止回写覆盖。
   - 修复原生扫码弹窗关闭后凭据未能跨进程持久化对账、非主线程窗口拦截与切回原仓库实现后不重新发起播放的问题。
3. **缓冲、预存缓存、ABR 与 B 站体验重构**：
   - 点播缓冲上限扩至 128 MiB（15–30 秒后置回拖缓冲），`WarmCache` 扩至 384 MiB 并纳入 `referer`（严格过滤凭据查询参数）。
   - `CloudRangeProxy` 扩容连接池与并发调度，新增按路由 8 MiB `CloudBlockCache` 并统一自适应分块策略。
   - 重构 `AdaptiveQuality` / `AdaptiveVideo` / `LinkGuard`：消除稳态余量充足时的双惩罚，优先单步降档并延长稳定观测周期，避免过度压缩画质。
   - `BiliClient` / `IndexedVideo` / `PlaybackService`：新增硬解 HEVC 偏好探测、多 `<BaseURL>` 备用 CDN 故障切换与下一集后台预解析。
4. **完善本地片源包导入**：
   - 新增 `LocalRepositoryStorage.kt`，支持 UTF-8 / GB18030 ZIP 自动解压（含 EOCD 符号链接拒绝与路径穿越防护）、SAF 文件夹递归暂存、主配置智能识别、`clan://localhost/...`、`assets://...`、`http://127.0.0.1:9978/file/...`、`file:///sdcard/...` 及 `./`/`../` 相对路径全映射与跨包隔离。
   - 「片源管理」优化为「本地文件 / 本地文件夹」双入口并更新引导文案。

## 验证结果汇总（Redmi K50 / Android 16）

| 验证项 | 范围与结果 | 异常 / 崩溃 |
| --- | --- | --- |
| JVM 单元测试 & Lint | `:app:testDebugUnitTest` 824 项通过（0 失败，1 跳过）；`:app:lintRelease` 0 错误 | 0 |
| 文档校验 | `Test-ReleaseDocs.ps1`：9 份文档、51 条本地链接全部通过 | 0 |
| 设备测试（`-PisolatedQa=true`） | `DirectoryTransportDeviceTest` 1/1 通过；`VaultDeviceTest` 19/19 通过；`ControlledAccountDeviceTest#controlledPreferences` 对本机已有登录的 `QUARK` / `UC` / `BAIDU` / `BILI` 均 `matched-and-revoked`（`ALI` 在该测试包未登录/过期） | 0 |
| Input 1（88 站，`0..24`） | 12/14 非授权站解析成功，11/14 实机解码 `ok`（`stalls=0, dropped=0`） | 0 |
| Input 2（49 站，定向 + `0..24`） | 定向 10 站 8/10 解码（7 `ok` + 1 音频）；`0..24` 中 10/14 非目录站解码成功，0 例「站点没有返回可播放地址」 | 0 |
| Input 4（101 站，修复后复验） | 定向复验：第 17 站自动恢复至 `line=2` 解析成功，第 19/21 站 `decode=ok`，第 39 站由 `HTTP 400` 阻断改为自动恢复至 `line=1` 并 `decode=ok`（`hls, stalls=0, dropped=0`）；`0..24` 广域复验（`-e recover 1 -e decode 1`）：9/9 已解析站全部 `decode=ok`（0 解码失败，含第 17 站自动恢复至 `line=1` `mp4` 播放 `stalls=0, dropped=0`；2 交互授权、6 纯目录、1 菜单、1 缺播放器、3 上游全线空地址、1 播放超时） | 0 |
| 人工 UI 与本地包入口核查 | 启动 `inventoryqa.debug`，核查首页、「片源管理」（`本地文件` / `本地文件夹` 排版清晰无截断）、点击 `本地文件` 正常拉起系统 `DocumentsUI` 选择器、「我的」页，且 `logcat -b crash` 无崩溃或 ANR | 0 |
| 正式版原地覆盖升级 | `cn.liuguang.cinema` `3.2.2 (30202)` → `3.2.3 (30203)`，`appId=10281` 与 `firstInstallTime=2026-12-19 21:02:21` 保持不变，冷启动 972ms 正常渲染，保留既有数据，无崩溃或 ANR；签名证书 SHA-256 `ec4cfb37ef3e86e0470b4790c6e044832dd37929c41bf2c9a5d625aa7695e429` | 0 |

## 发布校验摘要

- 标签 / 提交：`v3.2.3` / `9e484b48303b2cbbf10f295aed262cba98df048e`
- `Liuguang-Cinema-Android-3.2.3.apk`：`3de5a26684a4c5b9457eebc068cc9a7581733226845efd9bcf76c0a24f1f2ea9`
- `Liuguang-Cinema-Android-3.2.3-native-sources.zip`：`034c92ae4114016aaa58ef47536aa2cf40e2d95b64f9494b6e18b120cd4a4bbb`

## 经验与踩坑记录

- **HyperOS 后台拉起限制**：`am instrument` 会先强停目标进程，导致后台 `Context.startActivity` 触发 30 秒 `foreground-request` 超时。通过 `Start-Process` 异步拉起 `am instrument`、延迟 3 秒后显式执行 `adb shell am start -W -n <pkg>/cn.liuguang.cinema.MainActivity` 可 100% 稳定进入前台测试。
- **轮询数组与提取分支错位**：`WebSniffer.pageMedia` 修改等待数组时漏改 `wait == 700L` 判断，导致正则回退提取长期处于死代码状态。
- **上游空返回与真实拒绝的边界**：`benignEmptyHints` 白名单容易漏掉上游多变的非权限错误文本，改为受控拒绝词排除 + 结构/状态码双重校验后显著提升了同集备用线路恢复率。
- **未测范围**：未对正式账号包执行 `controlledCrossRepositoryReuse`（因该隔离测试包缺少有效 `ALI` 会话）；折叠屏铰链物理传感仍需真机硬件复验；本次未实播验证全部 9 组仓库的所有站点。
