# 流光影院 2.2.2-beta.6

[FORCE-FULL-UPDATE]

本次为 beta5 诊断包回归修复、播放加载提速、在线悬停缩略图、站点验证、七仓通用适配及画质/码率/色彩算法深度优化预发行，仅提供完整安装包、便携包及 SHA-256，不含增量包。稳定通道不会自动安装此 beta；beta 后续可以更新到同数字版本的正式版。

## 播放解析、4K/HDR 与稳定性

- 修复 beta5 4K 10-bit HEVC 播放误降级软解问题：`PlayerService` 不再将 `d3d11va` 探测到 `HEVC Main10` 前的正常日志 `Unsupported bitdepth 10 for HEVC Main profile` 误判为硬解失败，避免撕毁正常硬解链路。
- 修复 HDR 表面转换器递归崩溃（`chain: Too high level of recursion` / `Failed to create video converter`）引发的 `StalledClock` 死循环：新增 `VideoConverterFailed` 检测并在渲染失败时自动回退至 SDR 输出重新起播。
- 大幅缩短在线视频解析与起播耗时：复用 HLS 主清单已解析分辨率，仅在色彩还原、原生 HDR 或未知高度清晰度增强场景下才探测 HLS 首片；收紧远程 MP4/MKV 头部探测（512 KB → 64 KB，总预算 800 ms）、HLS 探测预算（850 ms）以及 `ParseNetwork` 超时（1200 ms → 500 ms）。
- 修复在线播放音轨偶发丢失（`audio -> -1`）与暂停恢复跳音/无声：移除播放中音轨短暂掉至 `-1` 时跳过音轨描述刷新的死区，确保及时重绑并在稳定播放 15 秒后重置重绑计数。
- 修复退出应用时“结束播放”卡死 15 秒触发看门狗强杀：`PlayerService` 新增带超时边界的 `StopAsync`，`PlayerViewModel.PrepareLeaveAsync(forExit: true)` 先取消缩略图任务并对 `_loadGate` 与停止操作设限，`MainWindow` 退出流程统一接入。

## 在线进度条悬浮缩略图

- 修复 `PlayerViewModel.IsSeekThumbnailDecodeDeferred()` 误传 `userInitiated: false` 导致 `SuspendRemoteCapture` 开启期间用户悬停缩略图被无限推迟的问题。
- 放行含 `#EXT-X-DISCONTINUITY` 的未加密 MPEG-TS HLS 点播清单单分片预览（仍对加密 `#EXT-X-KEY`、`#EXT-X-MAP` 与 `#EXT-X-BYTERANGE` 保留安全回退）。
- 完善在线抓帧链路与命中率：缓存命中同时校验量化时间桶（修复被动采帧命中漏判）；识别代理/无后缀 HLS 时间轴并携带 `PreviewUserAgent` 跳过冷启动预拉；恢复可拖动在线流的温解码器复用与 6x 关键帧追赶；10-bit 流缩略图强制软解避免硬解失败；修正绝对 PTS 双重偏移与短分片 `EndReached` 帧提交；仅在抓取失败时触发退避冷却，并在单清晰度重流播放中停用后台邻近预取避免抢占主播放带宽。

## 站点验证、加载占位与通用/七仓适配

- 修复站点验证通过后仍无法完成或重复弹窗验证：重定向（`http → https`、`apex ↔ www`）保留并合并已验证站点会话 Cookie 与 UA；新增 `IsSameSiteOrUpgrade` 同站升级判定并补全 Turnstile 与 JSON `code: 4001` 验证识别；图片验证码表单提交跟随重定向并避免二次请求触发搜索冷却；浏览器验证同时归集目标域与跳转域 Cookie 并双向写入；验证完成后立即清空站点目录/搜索/详情缓存再重试；`WoggNativeProvider` 不再将普通 403 死站误判为安全验证。
- 彻底治理“爬虫正在加载，请稍后刷新”占位：统一 `SpiderVodClient` 占位判定，对仅返回占位项的 `home`/`category`/`search` 请求自动退避重试并在后处理过滤，禁止路由层缓存纯占位响应，并在首页、分类翻页与搜索视图层统一过滤。
- 完善 XBPQ 通用规则引擎：修复详情图与 `player_aaaa` 解析中的空串 `??` 死分支，接入浏览器安全验证检测，并补齐 `二次截取`、`搜索二次截取`、`搜索数组`、`搜索标题`、`搜索图片`、`搜索副标题`、`搜索链接`、`搜索后缀` 与 `;post` 表单搜索支持。
- 强化 App/通用协议与路由回退：`AndroidAppVodProvider` 保留真实 HTTP 状态码、支持 `qijiappapi` / `getappapi` 路径互备、安全处理空 `data` 与安全验证并纳入换源高优先级；`UniversalProtocolVodProvider` 补全 `csp_SP360` 等接口的非对象/数组 JSON 保护；`VodClientRouter` 支持 `UniversalProtocolVodProvider` 与 `AndroidAppVodProvider` 在协议不匹配时自动回退至 RepoPack 或外部 JAR 并记住回退路由。
- 扩展 CatVod Java 引擎荐片适配（`Bridge` / `JianpianModern`）：除 `site` 外同时兼容纯 HTTP(S) URL 字符串与 `url` / `siteUrl` / `host` 键，并更新打包后的 `catvod-engine.jar`。
- 保持官方稳定版 LibVLC 3.0.24，不迁移到 API 不兼容的 VLC 4 夜间版。

## 清晰度增强、码率自适应与色彩还原算法优化

- **清晰度增强**（`EnhancedVideo.hlsl`，保持 96 字节 16B 对齐 cbuffer 与 `ps_4_0` 编译）：新增方向各向异性门控边沿对齐（消除斜边锯齿且不模糊文字与边角细节）、CAS 对比度自适应局部余量调制、输入/输出双域高光与暗部保护（避免 HDR→SDR 映射后高光过锐），并将过冲包络升级为梯度衰减模型抑制字幕与线条振铃。
- **色彩还原**（`EnhancedVideo.hlsl`、`VideoColorRestorer.cs`）：HLG 着色器对齐 ITU-R BT.2100 动态系统伽马（随 `PeakNits` 动态计算）；BT.2020→BT.709 色域映射与高光去饱和统一升级为 C1 连续保亮度/保色相软膝压缩（常规色域零偏移，高饱和梯度无硬截断断层）；`ObserveP010` 新增 2.39:1 上下黑边自动剔除，避免宽银幕黑边拉低均值亮度与峰值百分位。
- **码率自适应**（`AdaptivePlaybackController.cs`）：`NetworkThroughputMeter.Record` 改为按字节量加权 EWMA 与有界样本方差，避免小体积接口探测或瞬时缓存尖峰破坏带宽稳定性；在目标码率安全系数中引入缓冲耗尽速率与高 RTT 平滑阻尼。

## 全仓审计安全与稳定性修复

- 修复 LibVLC 异步 Lambda 提前释放原生串行锁、增强渲染帧格式切换越界读取/截图 UAF、WASAPI 激活 COM 所有权与高对比度 XAML 崩溃。
- JS 沙箱改为无站点会话的公网 HTTP 通道，阻断本地文件、私网/回环、跨站存储与第三方镜像脚本供应链；Python/Java 外部代码加载补充受管路径、真实解压上限和 IPC 行读取上限。
- 资源包阻断 Zip-Slip、尾点可执行文件、符号链接与重解析点；更新、镜像、图片、WebDAV、百炼上传/转写地址均限制协议、重定向与目标源，防止凭据跨源泄露和 SSRF。
- 修复云盘块缓存上游快照/淘汰/释放、账号 Cookie 与 refresh token 代际串写、EPG 频道索引与时间格式、ContentDialog 互斥/云登录取消、数据库备份危险设置导入及 NAS/清理目录边界。
- 修复 HLS/DASH 边界、自适应非标画质、缩略图缓冲所有权、歌词/字幕长时间轴、诊断日志轮转与脱敏、Python/Java 进程生命周期等审计问题。
- 发布版默认保持空壳：不导入任何仓库地址、不启用任何仓库适配包；点播空状态提供“导入仓库”和“播放本地视频”入口。手动下载适配包前校验对应仓库，未导入时直接提示仓库地址，本地 ZIP 导入后同样检查并提示。

## 验证记录

- CatVod Java 引擎：`mvn -f engine\catvod\pom.xml -B -q package -DskipTests`（JDK 17）构建通过并更新运行目录 `runtime/catvod-engine.jar`；6 组核心 Java 回归全部通过。
- Release x64 主程序构建：0 警告、0 错误。
- `scripts/run-release-regressions.ps1`：629/629 通过（含 `EnhancedVideo.hlsl` D3DCompile `ps_4_0` 字节码与 96 字节对齐校验、播放/仓库适配，以及本次新增的公网地址、深递归、磁力拷贝、ZIP 尾点、备份导入、非标画质、长时间字幕和百炼 URL 安全回归）。
- Relay Node 测试 19/19 通过；七个内置 RepoPack 的真实 ZIP/SHA-256 校验通过；WinUI 空壳引导、直播、媒体库、网盘、投屏、设置页面导航与设置分区冒烟通过。

上游不可用、验证码等待、闭源原生保护或不受支持的桌面协议仍按实际情况提示，不以模拟结果宣称所有站点均可使用。

## 下载

- `TV-Setup-2.2.2-x64.exe`：Windows x64 完整安装包。
- `TV-2.2.2-win-x64-portable.zip`：免安装便携包。
- 两个 `.sha256` 文件为对应包的校验值。
