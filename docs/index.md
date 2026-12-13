---
title: MDA 使用文档
---

<div class="gh-hero">
  <div class="gh-hero-copy">
    <span class="gh-hero-eyebrow">MikuDanceAdvance</span>
    <h1>MDA 使用与扩展文档</h1>
    <p class="gh-hero-lead">运行在 Windows 64 位上的 MMD 动画制作与渲染工具。现代引擎统一采用「现代卡通 V2」出片——强光下稳住发色和白皙肤色、带刘海投脸与眉眼透发、踩地不飘浮；需要跑老式 .fx 特效也能选装传统引擎。内置 FFmpeg，装完就能导视频。</p>
    <div class="gh-hero-actions">
      <a class="btn-primary" href="guide/first-animation.html">5 分钟上手教程</a>
      <a class="btn-secondary" href="guide/index.html">查看完整用户指南</a>
    </div>
  </div>
  <div class="gh-hero-art" aria-hidden="true">
    <img class="gh-hero-logo" src="site/mda-logo.png" alt="MDA — MikuDanceAdvance">
  </div>
</div>

<h2 class="gh-section-title">先看这三份就够了</h2>

<div class="gh-featured-grid">
  <a class="gh-featured-item" href="guide/first-animation.html">
    <span class="gh-featured-tag">新手必看</span>
    <span class="gh-featured-title">做出第一段动画</span>
    <span class="gh-featured-desc">从拖入 PMX 模型、加 VMD 动作或手 K 两帧、切画风摆灯光，到试导一段视频的完整大白话步骤。</span>
  </a>
  <a class="gh-featured-item" href="guide/index.html">
    <span class="gh-featured-tag">日常速查</span>
    <span class="gh-featured-title">用户使用指南</span>
    <span class="gh-featured-desc">鼠标键盘速查表、现代卡通 V2 调色/阴影指南、视口直接摆灯、物理引擎切换，以及导出与报错排查。</span>
  </a>
  <a class="gh-featured-item" href="development/plugins.html">
    <span class="gh-featured-tag">给开发者</span>
    <span class="gh-featured-title">Plugin API 3 插件手册</span>
    <span class="gh-featured-desc">怎么给现代引擎（D3D12）写画风插件、后处理效果、天空环境、自定义导入导出或编辑器面板。</span>
  </a>
</div>

## 安装与配置要求速览

去 [GitHub Releases](https://github.com/luochenYukitsune/miku-dance-advance/releases) 下载 `MDA-<版本>-win-x64-setup.exe` 直接安装即可（带 `Pre-release` 标签的是预发布版）。安装包已经自带 FFmpeg / ffprobe、着色器编译器和三套官方 V2 画风插件（`星穹铁道`、`鸣潮`、`终末地`）；只有需要运行老版 `.fx` / `.emm` 特效时，才需要在安装向导里额外勾选“传统 MMD / MME 渲染引擎”。

> 目前 MDA 尚未完成最低配置全量测试，下面三档按程序实际的硬件检测门槛和日常经验整理：

| 档位 | 系统与 CPU | 显卡要求 | 内存 / 硬盘 |
|---|---|---|---|
| **最低能跑（硬件基线）** | Windows 10 x64（内置 FFmpeg 基线为 Win10 22H2） | 现代引擎需要支持 D3D12 + `SM 6.0 / Tier 2+ / Root Signature 1.1` 的显卡；老显卡改用可选装的传统引擎（D3D9） | 建议 16 GB+ 内存，SSD 留 20 GB+ |
| **日常推荐（流畅体验 V2）** | Windows 11 x64，8 核 16 线程 CPU（单核性能很关键） | 支持 D3D12 + `Shader Model 6.0` + `Tier 2+`（约 RTX 20 系及同代或更新），8 GB 显存 | 32 GB 内存，SSD 至少 20 GB |
| **开光追 / 4K 大工程** | Windows 11 x64，高单核 8 核 16 线程及以上 CPU | 支持 `DXR 1.1` + `Shader Model 6.5` 的光追显卡与驱动（程序自动检测，不支持会退回软件计算），建议 12–16 GB 显存 | 64 GB 内存，高速 SSD 另留充足导出空间 |

<h2 class="gh-section-title">开发与进阶文档</h2>

<div class="gh-article-grid">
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
    <span class="gh-article-desc">本地准备 .NET 10 SDK、Bullet/DXC/超分原生组件，以及运行自动化测试的方法。</span>
  </a>
</div>

## 特别鸣谢

特别鸣谢浅忆QanYi（[LyaQanYi (浅忆QanYi)](https://github.com/LyaQanYi)）为本项目提供技术支持。

Copyright (c) 2026 luochen Yukitsune。原创代码采用 AGPL-3.0-only 许可，第三方组件保留各自原有许可。
