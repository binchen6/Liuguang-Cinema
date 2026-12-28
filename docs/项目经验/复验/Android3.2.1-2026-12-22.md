# Android 3.2.1 站点通用适配、仓库统一授权、动效与真机复验（2026-12-22）

本文记录 Android `3.2.1`（`versionCode 30201`）面向通用站点兼容、仓库级统一授权、分场景动效、四模式与 TV 遥控体验优化的定位依据、通用实现、关键踩坑及 Redmi K50 真机实测结论。所有样本统计均已脱敏，不包含真实仓库地址、账号凭据或外部链接。

## 一、核心问题定位与通用解法

1. **详情页点击播放不弹网盘扫码或异常退出**
   - **根因**：`com.github.catvod.Init.run(Runnable)` 原实现误将 UI 回调投递至后台线程池而非 Main Looper，触发 `AlertDialog` 线程异常；本地原生 `player` 请求未按需携带 `_window` 句柄；`DirectoryQrAssist.watch()` 在多窗口与非 `BitmapDrawable` 渲染下缺少兜底。
   - **通用解法**：修正 `Init.run/post/postDelayed` 主线程调度并补齐 `activity()/getCurrentActivity()/get()`、`EXECUTOR` 4–24 弹性池与 `DirectoryWindow.ensureOpen()`；本地原生播放手势开启 `_windowLazy=true` 惰性窗口接管；加固 `DirectoryQrAssist` 多窗口容错。

2. **目录站打开子目录误报「目录路径过长，请返回上一级」**
   - **根因**：目录/分类/文件标识上限 `8192` 对长路径目录偏小，且路径长度与目录深度（64 层）共用同一报错文案；部分返回使用 `cate` 对象承载 `id`/`name`。
   - **通用解法**：统一将 `MAX_DIRECTORY_ID` 提升至 `65536`，拆分路径超长与层级过深文案，补齐 `cate` 兜底字段并按 `site.hash + id` 匹配祖先目录。

3. **多站并发搜索失败与超时**
   - **根因**：多站仓库内大量站点复用同一 `csp_*` 爬虫类，`DirectorySessions` 按接口加互斥锁保护静态字段，但 `SearchBatch` 原本在 18s 单站超时窗口内同时并发多个同接口站点，导致排队即耗尽超时；同时 `DirectoryRuntime.spiders` 8 槽 LRU 频繁淘汰触发网络重初始化；脚本沙箱缺少多值 `Set-Cookie`、大小写无关头、`DELETE` 与真实 `GB18030` 编解码，XBPQ 缺少 POST/GBK 检索。
   - **通用解法**：`searchOrder` 优先当前仓库并对复用同一接口的站点交错排序；`SearchBatch` 在超时窗口外建立按接口串行闸门 `Semaphore(1)`，每 JAR 并发上限提至 4、爬虫实例 LRU 扩至 32；补齐 `ScriptSandbox` 与 `XbpqEngine` 协议能力且禁止缓存空搜索结果。

4. **第三方爬虫后台线程异常导致 `:directory_native` 进程连带崩溃**
   - **现象（真机实测捕获）**：2 仓首轮实测出现 30+ 处 `dir-pipe-empty`，`logcat -b crash` 定位到第三方 JAR 自行派生线程调用缺失的可选原生钩子抛出 `NoSuchMethodError`，触发系统默认未捕获异常处理器杀死整个 `:directory_native` 进程，拖垮所有并发请求。
   - **通用解法**：在 `DirectoryService.onCreate()` 安装辅助进程级非主线程异常护栏（仅拦截非 Main Looper 且非 `VirtualMachineError` 的未捕获异常，仅记录错误类名），并在 `Init.bind()` 同步兜底。复测 2 仓时单 PID 全程存活，**`dir-pipe-empty` 从 30+ 降至 0**，解析成功站点数从 18 升至 25。

5. **仓库级统一网盘 / B 站授权与返回原仓库实现**
   - 由原单站授权升级为按仓库维度授权（`repo:<sourceSha>.<login>`）并记录原实现偏好（`local.siteOriginal.<sourceSha>.<login>`）；在 `com.github.catvod.utils.Path` 与 `DirectoryContext` 间建立严格线程局部的实时凭据桥接（不落盘、仅匹配明确平台凭据文件名）；拦截通用「请先登录」与指定平台交互，本机未登录自动弹出统一登录页，始终保留「返回原仓库实现」入口。

6. **分场景动效体系与 `PressFeedback` 修饰符链修复**
   - 依据 `TransitionStyle`（`Card / Menu / Pill`）为卡片平铺一镜到底、菜单行展开、搜索胶囊、全屏播放器、应用内悬浮小窗及轻弹层设计差异化曲线与时长；Android 12+ 将背景硬件毛玻璃退让直接绑定至 `SeekableTransitionState`，预测返回随指实时解模糊、静止即释放 `renderEffect`。
   - 真机截图审查发现 `PressFeedback.kt` 漏写 `this.then(pointer)` 导致底栏/快捷入口丢弃前置 `weight`/`fillMaxWidth` 修饰符，已第一时间修复并在四模式真机截图复验。

## 二、测试与真机复验记录

- **测试设备**：Redmi K50（`1440×3200`，`560 dpi`，Android 16 / API 36，`arm64-v8a`，隔离测试包 `cn.liuguang.cinema.sitelinkqa.debug`，未清空主应用 `cn.liuguang.cinema`）。
- **离线单元测试与静态检查**：
  - `:app:testDebugUnitTest`：**通过**（814+ 用例全绿，含 `Wave1FixesTest`、`Wave1SearchAndXbpqTest`、`UnifiedRepoAuthAndSearchTest`、`PhoneMotionTest`）。
  - `node Android/qa/test-directory-search.mjs`：**通过**。
  - `:app:lintRelease`：**通过（0 错误）**。
  - `Android/scripts/Test-ReleaseDocs.ps1`：**通过（9 文档，51 本地链接）**。
- **真机专项与站点复验**：
  - `VaultDeviceTest` + `PlatformDeviceTest`：**21/21 通过**（含真实 AndroidKeyStore 仓库级授权隔离与阿里刷新版本隔离）。
  - `LinkedDeviceTest` 目录会话子集：**3/3 通过**。
  - 多仓清单检查：9/9 输入全部读取成功（`failed=0`，共 2,692 原始条目）。
  - 1、5 仓与 2 仓（补丁后）真机场景含真实解码与换线（235 站全覆盖）：
    - 1 仓（88 站）：超时由基线 5 降至 1，首页 82、筛选 40、搜索 46、详情 71、解析 52、音视频 43、纯音频 6、交互 13（零 `dir-pipe-empty`）。
    - 2 仓（49 站，辅助进程护栏后）：首页 41、分类 33、筛选 13/13（100%）、目录下钻 2/2（100%）、搜索 16、详情 35、解析 25、音视频 21、纯音频 2、解码达标率 92.0%（23/25），**`dir-pipe-empty` 降至 0**。
    - 5 仓（98 站）：首页 80、分类 76、详情 67、解析 48、音视频 40、纯音频 4、交互 12（目录下钻实测展开 30–140 张子目录卡片无路径过长报错）。
    - 专项验证：原生窗口播放扫码交互（`window=1`）成功弹出 `DirectoryDialogActivity` 并捕获网盘授权交互零崩溃；B 站站点实测硬解出帧与音频推进达标（零卡顿/零丢帧）。
  - 四模式 UI 与 TV 遥控巡检：手机、小屏手机、平板与横屏大屏电视四模式真机截图无遮挡/无挤压，TV 顶栏、搜索、设置双栏、我的、媒体库方向键焦点清晰可达，全过程 `logcat -b crash` 主进程零崩溃。
- **未测范围与边界说明**：
  - 3、4、6、7、8、9 仓本轮仅完成全量清单读取与盘搜定向复核，未在实机逐站跑完完整解码长扫；单站上游防替代身份校验（如返回不匹配片名与封面时拒绝替换）按安全契约保留。
  - 实体物理遥控器与 HDR 外接屏未在本机复测，TV 遥控通过 ADB 标准 `KEYCODE_DPAD_*` 键值在横屏大屏电视模式下验证。

## 三、正式发布与归档核验

- **仓库与标签**：`binchen6/Liuguang-Cinema-Android`，提交 `ef36baeb39e5cc9aedd0a64fec9d646b6f964c73`，标签 `v3.2.1`（`versionCode 30201`）。
- **GitHub Actions CI**：
  - `main` 分支校验：`51001897540`（`android` 全绿通过，12m18s）。
  - `v3.2.1` 标签发布构建：`51004078688`（`draft` 3s + `android` 1m17s 全绿通过）。
- **离线签名与升级校验**：
  - CI 未签名产物核验：`app-release-unsigned.apk` SHA-256 `50bc1acd65cdfa4191f0ad00ac9200515b7f9c6a66e762afd974abad2bb4fdcd`，`commit.txt` 匹配 `ef36baeb39e5cc9aedd0a64fec9d646b6f964c73`。
  - 签名证书 SHA-256：`ec4cfb37ef3e86e0470b4790c6e044832dd37929c41bf2c9a5d625aa7695e429`。
  - `Test-ReleaseApk.ps1 -Tag v3.2.1 -Signed -UpgradeFrom Liuguang-Cinema-Android-3.2.0.apk`：**PASS**（`cn.liuguang.cinema 30200 -> 30201`，API 26–37，TV + Mobile 启动器，3 ABIs，IJK 15 项摘要，ELF64/ZIP 16 KiB 对齐）。
- **正式发布附件（上传后全部回下核验字节与摘要一致）**：
  - `Liuguang-Cinema-Android-3.2.1.apk`：`131,827,030` 字节，SHA-256 `aa386c09f125074dca9ee3b8ffa365807628ac676a8582d94dfee47a25401686`。
  - `Liuguang-Cinema-Android-3.2.1-native-sources.zip`：`71,955,830` 字节，SHA-256 `b7c91d6843e1c9978210196e10e57083c30e4343d80eafde6745fdbcf4f41dd6`。
  - 对应 `.sha256` 校验文件均随同发布。
- **Redmi K50 实机原地覆盖升级**：
  - 官方主应用 `cn.liuguang.cinema` 通过 `adb install -r` 从 `3.0.6 (30006)` 平滑升级至 `3.2.1 (30201)`，`firstInstallTime=2026-12-19 21:02:21` 完整保留，冷启动 `802ms`，`logcat -b crash` 零崩溃。
