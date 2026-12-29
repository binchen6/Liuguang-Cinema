# Android 3.2.5 复验记录（2026-12-29）

本文仅保留脱敏后的结构化计数与验证结论，不包含任何私有测试地址、账号、凭据或签名材料。

## 变更范围摘要

1. **消除 `DirectoryFault.STORAGE`**：`DirectoryRuntime` 先以正常 umask 执行 `Init.init`，仅在 Android 14+ 可写动态代码加载拒绝或静默空加载器时触发只读重试；`DirectoryContext.normalizeScratchDirectories()` 恢复目录（`0700`）与非代码文件（`0600`）权限；区分 `HttpURLConnection`/`OkHttp` HTTP 404 `FileNotFoundException`（`NETWORK`）与真实存储权限异常；补齐 `getDataDir`/`openFileInput`/`openFileOutput`/`getDatabasePath`/`openOrCreateDatabase` 沙箱重定向及 `Path` 对 `/sdcard/` 常见目录与凭据文件的映射，并在 `spider.init` 后复守辅助进程线程盾。
2. **统一网盘鉴权与原站防反复扫码**：新增 `DirectoryTransport.openNative()` 允许缓存原生组件携带站点头/Cookie 并放宽同站 eTLD+1 `Referer`/`Origin`；`SiteAccounts` 支持 4 字符键（`ucck`/`bdck`）、`.bilibili_cookie`/`uc_token` 别名、`repoStatus()` 原仓库实现与摘要漂移检测，且 `bindings()` 保留 `SiteAccess.CHANGED` 行以确保切号后返回空串而非 `"-"`；`SiteCookiePolicy.clean()` 保留身份字段（上限扩至 `8192`）；`DirectoryNativeCredentials` 深度扩至 5 层、支持 `no_backup`/`ext_files_*`/过滤后 `cache/` 与凭据优先淘汰，并新增带词界/前缀边界的 `filterCredentialsOnly`（排除 `last_check`、`valid`、`panel` 等非凭据字段）；`DirectoryHost` 修复 `dismissed` 死代码、`committedInCall` 守卫，并仅在交互写入时触发 `CatalogMemo` 失效；`Vault` 同账号阿里令牌续期及 `local.repoNativeCreds.v1.*` 写入不再递增 `siteAccountRevision`。
3. **通用适配、深度审计修复与 R8 规则**：支持 PNG（`IEND`+4 / `**`）/GIF/WebP/BMP 伪装配置及 AES 解密 `GB18030` 回退、`#` 注释 JSON 区分、`CatalogCodec` 空 `"action": {}` 与代理 `$` 保护、`JarFirstClassLoader` 兜底、ZIP `24000` 条目上限与非本机 ABI `.so` 跳过、`XbpqEngine` `[firstPage]`、`LivePlaylist`/`LiveCodec`、`Modules.js`/`Python.js`、`IjkInput`/`IjkEngine`、磁力引擎、联动、桌面组件、Compose 弹窗动画软锁与窄屏 `TabletPanel`、自动画中画弹窗守卫及 R8 `AlertDialog`/`zxing`/`BarcodeEncoder`/`res/raw/keep.xml`。

## 本地验证

| 检查项 | 结果 |
| --- | --- |
| Node JS 沙箱测试（`Android/qa/test-*.mjs`） | 6/6 PASS |
| Gradle JVM 单元测试（含新增 `Release325RegressionTest` 13 项） | 869/869 执行，0 失败（1 跳过） |
| `:app:lintRelease` | PASS（0 错误） |
| `:app:assembleRelease` + `Test-ReleaseApk.ps1`（未签名） | PASS（`v3.2.5 (30205)`，API 26–37，3 ABIs，IJK 15 校验，ELF64/ZIP 16 KiB，SHA-256 `E0502F57369B20AA06F07769D949DE23525C45A3726523E549A31640EDD5CD6F`） |
| 正式签名 APK（CI 产物 `691b036`）与 `3.2.4 -> 3.2.5` 连续性校验 | PASS（`30204 -> 30205`，同签名 `ec4cfb37ef3e86e0470b4790c6e044832dd37929c41bf2c9a5d625aa7695e429`） |

## 模拟器验证（只读固定配置）

- **手机模拟器 9 仓抽测**（`phone`，x86_64，首次同意免责声明与用户协议后运行）：`#1–#8` 全部 `instrumentation=complete`，**`dir-storage=0`**。因 Windows 宿主机运行 `198.18.0.0/15` Fake-IP TUN，`PublicLookup.synthetic()` 按安全策略拒绝 `#9` 与模拟器公网解码请求；ARM-only 原生库仓在真机 ARM64 验收。
- **手机签名升级测试**（远端回下 CI 正式签名包，`3.0.6 -> 3.2.5`）：`PHONE_UPGRADE_EXIT=0`，UID/首次安装时间一致，免责声明 6.52s、拒绝与离线重启、用户协议 6.15s、仓库/主题/收藏/历史与第 2 集续播（`00:10`）全部通过。
- **电视签名升级测试**（远端回下 CI 正式签名包，`3.0.6 -> 3.2.5`）：`TV_UPGRADE_EXIT=0`，UID/首次安装时间一致，免责声明 6.43s、拒绝与离线重启、用户协议 6.19s、TV 仓库/布局/收藏/第 2 集续播（`00:12`）及升级后电视键盘全部通过（同时在 `scripts/Test-AndroidApkUpgrade.ps1` 中补加等待 `^已导入 · 1$` 以消除 3.0.6 基线冷启动导入竞态）。

## 真机验证（Redmi K50，`arm64-v8a`，Android 16）

使用空白隔离包 `cn.liuguang.cinema.inventoryqa.debug`（未动正式版、`qa.debug` 与 `sitelinkqa.debug`）：

- **发版前修复后的全 9 仓 ARM64 `v2` 抽测（`-Limit 8 -Parallel 3 -Decode -SampleMs 1500`）**：
  - `repos=9 failed=0 raw=2596`（#9 多仓展开 24 个子仓、`failed=2` 对应 2 处不可达/本地路径条目，1907 站点、103 直播源）。
  - 故障统计：**`settings-changed=0`、`account-changed=0`、`dir-storage=0`、`dir-native=0`、`dir-update=0`、`dir-init=0`、`dir-contract=0`**；`dir-permission=1`（#3 第 6 站播放）、`dir-missing=3`（#7 第 1 站）、`dir-query=5`（#5/#6 个别子目录或详情）。
  - 真机解码：`resolved=true=15`、**`decode=ok=11`、`decode=audio=1`、`decode=failed=3`**（均为上游 `ERROR_CODE_IO_NETWORK_CONNECTION_FAILED`）。主进程零崩溃、零 ANR；补充探测 #5 仓 `8..15` 号站点后，第 15 站实现 `resolved=true`、`decode=ok`（`frames=39 audio=93 pos=1545`）。至此 #1–#7 与 #9 共 8 个仓真机硬解出帧，#8 UZ 仓解析成功（上游网络拒绝）。
  - `:directory_native` 隔离子进程仍观测到 1 次第三方后台线程 `NoSuchMethodError`（缺失可选 `DexNative.danmuStart()V`），未引发 `PIPE_EMPTY` 或波及主进程。
- **`VaultDeviceTest`**：
  - 修复前首轮 18/19 通过，定位到 Stage 2 中 `SiteAccounts.bindings()` 过滤 `SiteAccess.CHANGED` 导致 `SiteCookieCall.access()` 返回 `"-"` 而非 `""`。
  - 含 `bindings()` 与 `filterCredentialsOnly` / `Vault` 修复重建安装至 `inventoryqa.debug` 后复测 **`OK (19 tests)`（19/19 通过）**。

## 正式发布记录

- **仓库与标签**：`binchen6/Liuguang-Cinema-Android` `main` 提交 `691b0361f1ee7072075a8d18472a35c58c0f63e7`，附注标签 `v3.2.5`，已正式公开为 **Latest**（[v3.2.5 Release](https://github.com/binchen6/Liuguang-Cinema-Android/releases/tag/v3.2.5)）。
- **CI 流水线**：`main` CI run `52483024120`（PASS）与标签 `v3.2.5` CI run `52484923056`（`draft` 3s、`android` 11m1s，PASS）。
- **正式附件与校验**：
  - `Liuguang-Cinema-Android-3.2.5.apk`（`60,128,448` B，SHA-256 `ffbd0f45bbbf4c2062ac44bb3408cdd53fd3cf8d998eeb00ab76f426539f888d`）
  - `Liuguang-Cinema-Android-3.2.5-native-sources.zip`（`71,955,831` B，SHA-256 `999f4e34070f9dede7407536a50ef42234640d55d31b687a477c60e772246cf8`）
  - 配套 `.sha256` 文件均已上传并远端回下核对字节数与摘要一致；签名证书 SHA-256 `ec4cfb37ef3e86e0470b4790c6e044832dd37929c41bf2c9a5d625aa7695e429`。

## 未测 / 已知限制

- 仓库内实际登录态与原站点扫码持久化流程需由用户在真实网盘/B 站账号下交互确认。
