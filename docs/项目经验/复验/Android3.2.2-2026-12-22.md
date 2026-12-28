# Android 3.2.2 通用适配、四端光效、升级弹窗与 Redmi K50 真机人工复验（2026-12-22）

本记录对应 Android `3.2.2`（`versionCode 30202`，标签 `v3.2.2`）。全部改动均严格保持协议级通用实现，不针对私有测试仓库或单站硬编码，所有验证均在隔离测试包与 Redmi K50（Android 16 / API 36，`arm64-v8a`）完成，不含私有地址或账号明文。

## 关键根因与通用修复

1. **仓库级账号复用与原站播放方案修复**：
   - `JarFirstClassLoader` 加载自带 `Path` 类的目录归档会绕过宿主内存桥接；为显式开启「共享凭据」的非隔离目录会话在私密临时沙箱目录同步 `0600` 凭据文件并在退出/撤销时清除，同时补齐 `quark_ck`、`uc_ck`、`baidu_ck`、`bd_ck`、`bili_ck`、`pan_quark_cookie` 别名并在 `CinemaModel.resolvePlayback` 增加已授权网盘无缝兜底。
   - 切回「返回原仓库实现」后原本 `_cookieMap` 仍会拦截并删除原站扫码写入的 Cookie；现通过 `Vault` 刷新 `siteAccountRevision` 并令 `SiteAccounts.status()/bindings()` 在原站实现模式下完全放行原站存储，同时修复前台扫码窗口提交后丢弃写入的问题、重写 `localhost/127.0.0.1:9978/proxy?do=`、规范化 `proxy://?do=`、解包 `push://` 并保留本地目录爬虫返回的 CDN 请求头。
2. **原生解密子 DEX 引导冲突（跨仓通用大突破）**：
   - 实测未测仓库 Input 7（154 站）初轮仅解析 4 站、140 个 CSP 站点批量报 `dir-query`；抓获 `CAT` 日志定位到 `JarFirstClassLoader.BootstrapParent.findClass` 仅拦截 `Init` 而漏掉内部类 `Init$Loader`，导致子 DEX `InMemoryDexClassLoader` 回退加载外层 `Init$Loader` 引发 `NoSuchFieldError`。
   - 将 `Init$*` 与 `Proxy$*` 内部类纳入 `BootstrapParent` 隔离后，Input 7 同批 154 站从 4 站跃升至 **首页 130 站、解析 76 站、实机解码 66 站（60 视频 + 6 音频）**。
   - 同步排查并加固：单 JAR `SharedPreferences` 命名空间上限 32 → 128；短不透明标识与良性空地址消息自动触发同集备用线路恢复；在 `DirectoryService` 复守未捕获线程盾并新增仅针对第三方 `com.github.catvod.*` 帧的主循环防崩护盾。
3. **片单自动聚合、B 站记录折叠与搜索统一样式**：
   - 详情页扩展片单/推荐/无线路作品的自动聚合触发（优先搜索当前仓库并过滤非可播站），在手机、平板与 TV 三端内嵌「聚合片源」实时列表与一键进入首条片源按钮。
   - 媒体库观看记录将 `film.site == "bili"` 拆入独立可折叠分组（默认折叠、搜索时自动展开、保留管理与遥控器焦点）。
   - 统一手机/小屏 `Tags`、平板 `SearchScopeRail`、TV `TvScopes` 中「仅当前仓」芯片的样式与层级，并经真机人工点击发现单仓折叠未高亮细节后通过 `keepSubset = true` 彻底修复。
4. **通用加载提速、直播审查优化、四端光效与升级弹窗**：
   - 启动预热 `:directory_native` 与当前仓库组件，分类切页复用 `CatalogMemo`（扩至 128 项 / 8MB / 240 片）并静默预取相邻 1–2 个分类，提升 `DirectorySessions` 并发槽位与 OkHttp 连接池保活（实测多仓中位首页耗时降至 1.38s–1.64s）。
   - 直播解析 XMLTV `<channel id><display-name>` 别名与归一化匹配、频道与 EPG 并行加载并缓存、保留频道线路偏好、兼容 `#EXTVLCOPT:http-user-agent`、末尾 `#EXT-X-ENDLIST`、`${(b)...}/${(e)...}` 回看模板与非联动 `rtsp/rtmp/rtmps` 备用线自动恢复。
   - 光效系统按 `OpticsDeviceSpec` 分别校准手机、平板（广域光+悬停）、折叠屏（`FLAT`/`HALF_OPENED` 折痕光衰减与折射缝）与 TV（零传感器开销、遥控器焦点扫光与动画光晕）。
   - 新增 `UpdateOfferDialog`（含「立即更新」「稍后再说」「跳过此版本」「永不检查」与恢复提示入口）。

## 真机脱敏复验汇总（Redmi K50 / Android 16）

| 批次 / 项目 | 范围与结果 | 崩溃数 |
| --- | --- | --- |
| JVM 单元测试 & JS 桥接 & Lint | 全量 JVM 单测（含新增 `OpticsAndUpgradeTest` 等）与 `test-directory-search.mjs` 100% 通过；`:app:lintRelease` 0 错误 | 0 |
| 设备测试 | `VaultDeviceTest` + `UzVideoDeviceTest`（24 项）100% 通过 | 0 |
| 未测仓库全量/抽样实测 | Input 3（43 站，首页 39、解析 16、解码 15）、Input 4（101 站，首页 91、解析 37、解码 30）、Input 6（110 站，首页 91、解析 51、解码 46，中位 1550ms）、Input 7（修复后 154 站，首页 130、解析 76、解码 66，中位 1636ms）、Input 8（UZ 34 站，1 直连解码 + 33 审校）、Input 9（多仓 25 组 60 站抽测，首页 38、解析 17、解码 12，中位 1388ms） | 见护盾加固说明 |
| 人工交互式真机 Debug 与截屏核查 | 覆盖导入片源、点播首页、搜索「仅当前仓」高亮与统一样式、豆瓣片单详情页实时聚合 10+ 可播源并跳转实播、仓库级统一授权弹窗、悬浮小窗实播与观看记录、直播页、媒体库、关于与更新设置、TV 横屏遥控器焦点扫光与 9 键搜索「仅当前仓」 | 0 |
| 正式发布覆盖升级 | `cn.liuguang.cinema` `3.2.1 (30201)` → `3.2.2 (30202)` 同签名原地覆盖升级，数据保留，冷启动正常 | 0 |

## 未测范围说明

- 折叠屏物理铰链实机依赖折叠硬件传感，折痕光衰减、姿态枚举与参数校准已通过 `OpticsAndUpgradeTest` 单元测试验证。
- 多仓 Input 9 全量 2,000+ 站点本次执行 60 站跨组抽测，其余站点待后续按需分批抽检。
