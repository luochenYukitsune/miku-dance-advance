---
title: MDA 使用文档
---

<div class="gh-hero">
  <div class="gh-hero-copy">
    <span class="gh-hero-eyebrow">Yukiori · MikuDance Advance</span>
    <h1>Yukiori 技术底座与 MDA 文档</h1>
    <p class="gh-hero-lead"><strong>Yukiori（雪织）</strong>是面向虚拟角色与场景的通用技术底座（C# / .NET 10，首批面向 Windows x64），支持<strong>时间轴驱动</strong>与<strong>运行时驱动</strong>；<strong>MDA（MikuDance Advance）</strong>是首个落地产品——装好即可导模型、摆灯光、出视频的 MMD 动画制作与渲染编辑器。</p>
    <div class="gh-hero-actions">
      <a class="btn-primary" href="guide/first-animation.html">5 分钟做第一段动画</a>
      <a class="btn-secondary" href="development/first-character.html">用 Yukiori 接入第一个角色</a>
    </div>
  </div>
  <div class="gh-hero-art" aria-hidden="true">
    <img class="gh-hero-logo" src="site/mda-logo.png" alt="MDA — MikuDanceAdvance">
  </div>
</div>

<h2 class="gh-section-title">先看这三份就够了</h2>

<div class="gh-featured-grid">
  <a class="gh-featured-item" href="guide/first-animation.html">
    <span class="gh-featured-tag">给创作者</span>
    <span class="gh-featured-title">做出第一段动画</span>
    <span class="gh-featured-desc">从下载安装包、拖进 PMX 模型与 VMD 动作（或手 K 两帧），到切画风、摆灯光并试导第一段视频。</span>
  </a>
  <a class="gh-featured-item" href="guide/index.html">
    <span class="gh-featured-tag">日常速查</span>
    <span class="gh-featured-title">完整用户指南</span>
    <span class="gh-featured-desc">鼠标键盘速查表、现代卡通 V2 调色/阴影对照、视口直接摆灯、物理与双引擎切换，以及导出与排错。</span>
  </a>
  <a class="gh-featured-item" href="development/first-character.html">
    <span class="gh-featured-tag">给开发者</span>
    <span class="gh-featured-title">用 Yukiori 接入第一个角色</span>
    <span class="gh-featured-desc">从源码生成本地单角色 SDK、跑通验证示例，再把 PMX/VMD 角色和骨骼/表情求值接入独立的 .NET 10 程序。</span>
  </a>
</div>

## 一眼分清 Yukiori、两种驱动与 MDA

| 你想做什么 / 驱动方式 | 对应部分与分工 | 怎么开始 | 当前状态边界 |
|---|---|---|---|
| **做 MMD 动画、摆灯、出视频（时间轴驱动）** | **MDA 编辑器**（`Mda.*` / `Mda.App.exe`，首个落地产品）：按目标帧/时刻求值并处理拖动与回跳，负责工程读写、轨道编辑、撤销恢复、多灯与导出调度 | 去 [GitHub Releases](https://github.com/luochenYukitsune/miku-dance-advance/releases) 获取既有历史安装包，或[从源码构建](development/build.md)体验当前主线，再看[做出第一段动画](guide/first-animation.md) | **基于当前主线（`Yukiori.*` / `Mda.App.exe` / 标准 `MPL-2.0` 不附 Exhibit B）的正式公开 Release 尚未放行**；Releases 中已有历史版本（含 `Pre-release`）维持其发布时的功能范围与 `AGPL-3.0-only` 许可不追溯 |
| **把角色接入自己的实时 .NET 10 程序（运行时驱动）** | **Yukiori 通用技术底座**（`Yukiori.*`）：实时宿主自管主循环、外部时钟、输入与事件，按时间增量连续推进角色，无需 MDA 或工程文件；与时间轴驱动共用同一套底层求值、物理、渲染与资产实现 | 看[用 Yukiori 接入第一个角色](development/first-character.md)，从源码生成本地验证包并集成到宿主工程 | 当前源码可生成本地 `1.0.0` 契约验证包（含可选独立 Bepu / Bullet 刚体）；**尚未公开发布 NuGet 包**，D3D12 硬件离屏示例、软体 SDK 与多角色共享世界不在单角色兼容范围内 |
| **给 MDA 写画风、面板或导出插件** | **Plugin API 3**（`Yukiori.Plugins.Contracts`） | 看[插件开发总览](development/plugins.md)与[快速上手与打包](development/plugins/quickstart.md) | 仅支持 `apiVersion: 3`（不加载 API 1、2）；插件与主程序同进程无沙箱，请只启用信任来源 |

> 时间轴驱动与运行时驱动共用 Yukiori 同一套角色求值、物理、渲染与资产实现；`Yukiori.*` 与 `Mda.*` 同在仓库根目录的统一解决方案 `Yukiori.slnx` 中，从源码构建可参阅[从源码构建](development/build.md)。

## 安装包与电脑配置要求速览

> **发布状态提醒**：基于当前主线（`Yukiori.*` / `Mda.App.exe` / 标准 `MPL-2.0` 不附 Exhibit B）的正式公开 Release **尚未放行**；[GitHub Releases](https://github.com/luochenYukitsune/miku-dance-advance/releases) 中已有的历史版本与 `Pre-release` 预发布版维持其发布时的功能范围与 `AGPL-3.0-only` 许可（不追溯）。

Windows x64 安装向导（`MDA-<版本>-win-x64-setup.exe`）默认带齐现代渲染引擎（现代卡通 V2、`dxc.exe` 着色器编译器、可选 AMD FSR / Intel XeSS 超分运行库）、内置 **FFmpeg / ffprobe** 和默认启用的三套官方 V2 画风插件（`星穹铁道`、`鸣潮`、`终末地`）；仅当需要运行老式 `.fx` / `.emm` 特效，或显卡不支持现代引擎 D3D12 基线时，才需在安装向导额外勾选“传统 MMD / MME 渲染引擎”。

> 目前 MDA 尚未完成最低配置全量测试，下面三档按程序实际的硬件能力检测门槛与日常经验整理：

| 档位 | 系统与 CPU | 显卡要求 | 内存 / 硬盘 |
|---|---|---|---|
| **现代引擎硬件基线** | Windows 10 x64（内置 FFmpeg 上游基线为 Win10 22H2） | 现代引擎需要支持 D3D12 + `SM 6.0 / Tier 2+ / Root Signature 1.1` 的显卡与 DXC；老显卡改用可选装的传统引擎（D3D9） | 建议 16 GB+ 内存，SSD 留 20 GB+ |
| **日常推荐（流畅体验 V2）** | Windows 11 x64，8 核 16 线程 CPU（单核性能很关键） | 支持 D3D12 + `Shader Model 6.0` + `Tier 2+`（约 RTX 20 系及同代或更新），8 GB 显存 | 32 GB 内存，SSD 至少 20 GB |
| **开光追 / 4K 大工程** | Windows 11 x64，高单核 8 核 16 线程及以上 CPU | 支持 `DXR 1.1` + `Shader Model 6.5` 的光追显卡与驱动（启动自动检测，不支持会退回软件计算），建议 12–16 GB 显存 | 64 GB 内存，高速 SSD 另留导出空间 |

<h2 class="gh-section-title">开发与进阶文档</h2>

<div class="gh-article-grid">
  <a class="gh-article-card" href="development/plugins.html">
    <span class="gh-article-title">Plugin API 3 插件开发总览</span>
    <span class="gh-article-desc">了解中立契约架构、清单白名单字段、五大能力域与 21 项权限门控。</span>
  </a>
  <a class="gh-article-card" href="development/plugins/quickstart.html">
    <span class="gh-article-title">插件快速上手与打包</span>
    <span class="gh-article-desc">创建插件工程、写清单文件、本地调试加载与打包成可分享的 .zip 插件包。</span>
  </a>
  <a class="gh-article-card" href="development/plugins/workspace-and-storage.html">
    <span class="gh-article-title">工程操控、事件与存储</span>
    <span class="gh-article-desc">读写场景模型、动作与时间轴，响应编辑器事件，并把插件数据安全存进工程或设置里。</span>
  </a>
  <a class="gh-article-card" href="development/plugins/ui-and-menus.html">
    <span class="gh-article-title">命令、菜单与界面控件</span>
    <span class="gh-article-desc">往顶部菜单、右键菜单加入口，以及在右侧检查器或独立窗口里画出交互面板。</span>
  </a>
  <a class="gh-article-card" href="development/plugins/rendering-d3d12.html">
    <span class="gh-article-title">D3D12 渲染扩展</span>
    <span class="gh-article-desc">编写现代卡通 V2（DXC SM6.0+）画风插件、屏幕空间后处理效果栈与可选天空环境照明（IBL）。</span>
  </a>
  <a class="gh-article-card" href="development/plugins/io-and-export.html">
    <span class="gh-article-title">导入导出与离线渲染</span>
    <span class="gh-article-desc">给软件增加新格式的导入导出入口，或在视频/序列导出时挂接逐帧滤镜与封装器。</span>
  </a>
  <a class="gh-article-card" href="development/plugins/migration-and-troubleshooting.html">
    <span class="gh-article-title">从 API 1、2 迁移与排错</span>
    <span class="gh-article-desc">旧版 API 1、2 升级到 API 3 的对照清单、常见签名与加载报错排查。</span>
  </a>
  <a class="gh-article-card" href="development/build.html">
    <span class="gh-article-title">从源码构建</span>
    <span class="gh-article-desc">本地准备 .NET SDK 10.0.102、Bullet/DXC/超分原生组件，以及运行自动化测试的方法。</span>
  </a>
</div>

## 特别鸣谢与许可

特别鸣谢浅忆QanYi（[LyaQanYi (浅忆QanYi)](https://github.com/LyaQanYi)）为本项目提供技术支持。

Copyright (c) 2026 luochen Yukitsune。当前主线原创代码与文档采用标准 **MPL-2.0** 许可（不附 Exhibit B；历史已发布版本维持 `AGPL-3.0-only` 不追溯，正式公开 Release 尚未放行；详见 [LICENSE](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/LICENSE) 与 [LICENSING.md](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/LICENSING.md)），第三方组件保留各自原有许可（详见 [THIRD_PARTY_NOTICES.md](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/THIRD_PARTY_NOTICES.md)），用户导入的模型、动作、音频和贴图权利归原作者或权利人所有。
