# 项目文档索引

日常安装与使用说明见根目录 [README](../README.md)，图文概览见 [功能介绍](showcase.md)。

## 现行文档

| 文档 | 说明 |
| --- | --- |
| [功能介绍](showcase.md) | 基于最新实机截图的核心卖点与全模块导览 |
| [视觉与材质规范](brand-design-system.md) | 深浅/高对比主题、五层玻璃 `GlassSurface`、`GlassOpticsEngine` 光学引擎与图标令牌 |
| [设计契约](design-guide.md) | 响应式布局（含自建影视库、多屏历史角标与存储管理）、导航与滚轮契约、播放器轻提示/缩略图与 UIA 名称 |
| [动效工程规范](motion-spec.md) | WinUI Composition 物理弹簧、玻璃光学交互动效参数与零空闲开销约束 |
| [开发指南](development.md) | 构建环境、隔离运行、渲染/色彩/弱网/自建库/数据管理代码结构、打包自愈与卸载选项 |
| [代码书写规范](coding-standards.md) | 模块化反重复、C#/WinUI 3 工程规范、控件居中与双主题光学边界 |
| [仓库接口制作与安卓源移植指南](repo-author-guide.md) | 面向仓库作者的零门槛实战手册：从零制作 Windows 原生源、XBPQ/JS/适配包模板与安卓源 5 步移植验收 |
| [仓库与站点适配规范](repository-site-adaptation.md) | 原生、通用与单独适配包的选型，仓库配置、资源包格式及提交验收 |
| [适配扩展与能力协商](repository-adaptation-2026-12-03.md) | 本地仓库 ZIP 导入、扩展适配包、声明式 HTTP/AES 协议、仓库指纹与择优复用 |
| [站点适配与验收](site-verification.md) | 三层适配架构基线、分级标准与回归命令 |
| [站点矩阵](site-matrix.csv) | 逐站首页、分类、搜索、详情与播放实测记录 |
| [投屏与直播回看](casting.md) | 手机接收、设备发送、苹果兼容范围与直播回看 |
| [智能应用控制与签名](smart-app-control.md) | Windows 11 SAC 机制、98.4% 微软签名覆盖与代码签名路径 |
| [第三方代码与许可](../THIRD_PARTY.md) | 上游依赖、仓库资源包与许可证边界 |

## 适配验证记录

| 文档 | 范围 |
| --- | --- |
| [beta.1 验证（2026-12-04）](repository-adaptation-beta-verification.md) | 四仓 1.0.1 包的实测样本、未通过项与预发行更新通道 |
| [七仓深度调试](repository-adaptation-deep-debug.md) | 引擎宿主、可移植 DEX/原生加密转换的当前证据、缺口与发布门槛 |
| [仓库调试矩阵](repository-debug-matrix.csv) | 657 个仓库/站点组合的逐条实测状态（2026-12-06 去重更新） |
| [2.2.2-beta.3 审计台账](releases/release-2.2.2-beta3-audit.md) | 十域全量代码审计、根因缺陷台账与优化前后实测对比 |

## 发行说明

- [2.2.2-beta.5](releases/release-2.2.2-beta.5.md) · 修复高分播放的渲染 CPU 往返与远程预览定位时序；严格校验真实帧时间窗，完善站点验证会话、荐片内置协议与七仓适配，并优化清晰度、码率自适应和色彩还原。
- [2.2.2-beta.4](releases/release-2.2.2-beta.4.md) · 根治在线音频消失/跳帧与暂停后跳音、修复全进度条缩略图预览（含 2K/4K 单码率流）、新增一键导出脱敏诊断包、支持旧版适配包自动在线升级与特殊站点统一跳转页、新增原生 C# XBPQ 引擎与 Java BouncyCastle JCA 兼容、升级七仓 1.0.3 适配包及桌面优先跨仓换源。
- [2.2.2-beta.3](releases/release-2.2.2-beta.3.md) · 十域全量深度治理：播放/渲染/流协议修复、播放态进度条缩略图、片头片尾分层重构、六大弹幕源与中继加固、详情页自动跨站整合、Java 引擎并发与字节码修复、七仓 1.0.2 随包资源及高对比度 1:1 补齐。
- [2.2.2-beta.2](releases/release-2.2.2-beta.2.md) · 合入 2.1.8 音频与关闭修复；跨站搜索并发上限提升到 36；Android 宿主、可移植 DEX 与原生加密转换加固。
- [2.2.2-beta.1](releases/release-2.2.2-beta.1.md) · 本地仓库 ZIP 导入、扩展适配包能力、GetApp/QiJi 原生协议与 beta 升级保护。
- [2.1.8](releases/release-2.1.8.md) · 移除音频自愈策略、硬解不可用改用软解重开、播放中不再启动第二个解码器、关闭无响应修复与音频遥测。
- [2.1.7](releases/release-2.1.7.md) · 修复连续播放与续播音频卡顿、弹幕随媒体快照轻微断续、在线缩略图冷启动等待，并强化预览请求与主播放缓存隔离。
- 更早版本（2.1.6 及以前）见 [releases/](releases/)。
