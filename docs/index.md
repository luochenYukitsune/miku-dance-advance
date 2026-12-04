---
title: MDA 使用文档
---

<div class="gh-hero">
  <div class="gh-hero-copy">
    <span class="gh-hero-eyebrow">MikuDanceAdvance</span>
    <h1>MDA 使用与扩展文档</h1>
    <p class="gh-hero-lead">基于 .NET 10 和 Avalonia UI 的 MikuMikuDance 创作工具，支持现代 Direct3D 12 与传统 D3D9／MME 渲染。新工程使用 MMD BEPU 2.4.0 处理刚体与软体，原版 MMD 兼容工程可选 Bullet 2.75。开发者可通过 Plugin API 2 扩展编辑器。</p>
    <div class="gh-hero-actions">
      <a class="btn-primary" href="guide/first-animation.html">快速开始</a>
      <a class="btn-secondary" href="development/plugins.html">插件开发手册</a>
    </div>
  </div>
  <div class="gh-hero-art" aria-hidden="true">
    <img class="gh-hero-logo" src="site/mda-logo.png" alt="MDA — MikuDanceAdvance">
  </div>
</div>

<h2 class="gh-section-title">推荐入门</h2>

<div class="gh-featured-grid">
  <a class="gh-featured-item" href="guide/first-animation.html">
    <span class="gh-featured-tag">新手上手</span>
    <span class="gh-featured-title">制作第一段动画</span>
    <span class="gh-featured-desc">从导入 PMX 模型、加载 VMD 动作与音乐，到调整镜头光照并导出视频的完整流程。</span>
  </a>
  <a class="gh-featured-item" href="guide/index.html">
    <span class="gh-featured-tag">日常操作</span>
    <span class="gh-featured-title">用户使用指南</span>
    <span class="gh-featured-desc">窗口分区、快捷键体系、时间轴编辑、物理切换，以及 Modern 与 Classic 双引擎选择说明。</span>
  </a>
  <a class="gh-featured-item" href="development/plugins.html">
    <span class="gh-featured-tag">扩展开发</span>
    <span class="gh-featured-title">Plugin API 2 概览</span>
    <span class="gh-featured-desc">面向现代端（D3D12）的正式插件扩展体系：接口分层、生命周期、能力边界与设计约定。</span>
  </a>
</div>

<h2 class="gh-section-title">全部文档与专题</h2>

<div class="gh-article-grid">
  <a class="gh-article-card" href="development/plugins/quickstart.html">
    <span class="gh-article-title">快速上手与打包</span>
    <span class="gh-article-desc">创建标准插件工程、配置清单文件、调试加载目录与分发型插件包结构。</span>
  </a>
  <a class="gh-article-card" href="development/plugins/workspace-and-storage.html">
    <span class="gh-article-title">工程操控、事件与存储</span>
    <span class="gh-article-desc">读写场景模型/动作/时间轴状态，响应工程事件，并在配置或 .pmm 工程中持久化插件数据。</span>
  </a>
  <a class="gh-article-card" href="development/plugins/ui-and-menus.html">
    <span class="gh-article-title">命令、菜单与界面控件</span>
    <span class="gh-article-desc">注册主菜单命令、快捷键与自定义窗口，接入插件设置面板与通用对话提示。</span>
  </a>
  <a class="gh-article-card" href="development/plugins/rendering-d3d12.html">
    <span class="gh-article-title">D3D12 渲染扩展</span>
    <span class="gh-article-desc">在 Modern 渲染管线中注入阶段挂点、自定义后处理 Pass 与离屏渲染目标。</span>
  </a>
  <a class="gh-article-card" href="development/plugins/io-and-export.html">
    <span class="gh-article-title">导入导出与离线渲染</span>
    <span class="gh-article-desc">扩展格式导入导出适配器，对接离线出片管线或自定义图像/视频帧编码流程。</span>
  </a>
  <a class="gh-article-card" href="development/plugins/migration-and-troubleshooting.html">
    <span class="gh-article-title">从 API 1 迁移与排错</span>
    <span class="gh-article-desc">API 1 与 API 2 对照清单、常见加载与签名报错排查步骤及兼容性提示。</span>
  </a>
  <a class="gh-article-card" href="development/build.html">
    <span class="gh-article-title">从源码构建</span>
    <span class="gh-article-desc">本地编译环境准备、.NET SDK 与原生依赖说明、常见测试分类及调试运行方式。</span>
  </a>
</div>

## 安装与版本说明

安装包和更新日志统一发布在 [GitHub Releases](https://github.com/luochenYukitsune/miku-dance-advance/releases)。下载 `MDA-<版本>-win-x64-setup.exe` 直接安装即可，带有 `Pre-release` 标记的版本为预发布版。

## 特别鸣谢

特别鸣谢浅忆QanYi（[LyaQanYi (浅忆QanYi)](https://github.com/LyaQanYi)）为本项目提供技术支持。

Copyright (c) 2026 luochen Yukitsune。原创代码采用 AGPL-3.0-only 许可，第三方组件保留各自原有许可。
