---
title: MDA 使用文档
---

<div class="hero">
  <span class="hero-badge">Windows x64 · Direct3D 12 + Direct3D 9 双引擎</span>
  <h1>MikuDance Advance 文档站</h1>
  <p>面向 MMD 动画编辑与渲染的桌面软件。既可以沿用传统 MMD／MME 工作流，也能在现代 Direct3D 12 引擎中使用画风插件、分簇前向光照、路径追踪和扩展工具链。</p>
  <div class="hero-actions">
    <a class="btn-primary" href="guide/first-animation.html">完成第一段动画</a>
    <a class="btn-secondary" href="development/plugins.html">插件 API 2 开发手册</a>
    <a class="btn-secondary" href="https://github.com/luochenYukitsune/miku-dance-advance/releases" target="_blank" rel="noopener">下载安装包</a>
  </div>
</div>

## 文档导航

### 开始使用

<div class="card-grid">
  <a class="doc-card" href="guide/first-animation.html">
    <strong>第一段动画</strong>
    <span>从安装软件、导入模型与动作，到打关键帧、保存工程并导出视频的完整上手步骤。</span>
  </a>
  <a class="doc-card" href="guide/index.html">
    <strong>用户指南</strong>
    <span>目录结构、双引擎功能、时间轴编辑、预览画质、视频导出以及插件管理与排错。</span>
  </a>
</div>

### 插件开发（API 2）

<div class="card-grid">
  <a class="doc-card" href="development/plugins.html">
    <strong>插件开发总览</strong>
    <span>API 2 架构原则、清单格式（mda-plugin.json）与五大能力域 20 项权限说明。</span>
  </a>
  <a class="doc-card" href="development/plugins/quickstart.html">
    <strong>快速上手与打包</strong>
    <span>从零建立插件项目、共享契约配置、publish 打包 ZIP 与导入调试流程。</span>
  </a>
  <a class="doc-card" href="development/plugins/workspace-and-storage.html">
    <strong>工程操控、事件与存储</strong>
    <span>只读快照、UI 线程撤销事务、11 类事件订阅，以及设置与工程可选扩展持久化。</span>
  </a>
  <a class="doc-card" href="development/plugins/ui-and-menus.html">
    <strong>命令、菜单与界面控件</strong>
    <span>顶栏与右键菜单、19 种声明式 UI 节点、右栏聚合页签与独立弹出工具窗。</span>
  </a>
  <a class="doc-card" href="development/plugins/rendering-d3d12.html">
    <strong>D3D12 渲染扩展</strong>
    <span>表面画风与顶点/描边钩子、4 挂点后处理效果栈，以及可选天空与环境光 IBL。</span>
  </a>
  <a class="doc-card" href="development/plugins/io-and-export.html">
    <strong>导入导出与离线渲染</strong>
    <span>自定义格式读写、离线逐帧像素与骨骼元数据处理器，以及自定义输出封装器。</span>
  </a>
  <a class="doc-card" href="development/plugins/migration-and-troubleshooting.html">
    <strong>从 API 1 迁移与排错</strong>
    <span>API 1 到 API 2 变更对照清单，以及编译、加载、着色器宏与回退常见问题处理。</span>
  </a>
</div>

### 开发与构建

<div class="card-grid">
  <a class="doc-card" href="development/build.html">
    <strong>从源码构建</strong>
    <span>准备 .NET SDK 与原生依赖、编译全解决方案、跑测试以及 GitHub Actions 发版流程。</span>
  </a>
</div>

## 安装与版本说明

安装包和更新日志统一发布在 [GitHub Releases](https://github.com/luochenYukitsune/miku-dance-advance/releases)。下载 `MDA-<版本>-win-x64-setup.exe` 直接安装即可，带有 `Pre-release` 标记的版本为预发布版。

## 特别鸣谢

特别鸣谢浅忆QanYi（[LyaQanYi (浅忆QanYi)](https://github.com/LyaQanYi)）为本项目提供技术支持。

Copyright (c) 2026 luochen Yukitsune。原创代码采用 AGPL-3.0-only 许可，第三方组件保留各自原有许可。
