---
title: MDA 与 Yukiori 使用文档
---

<div class="gh-hero">
  <div class="gh-hero-copy">
    <span class="gh-hero-eyebrow">MikuDance Advance · Yukiori</span>
    <h1>让第一个角色动起来</h1>
    <p class="gh-hero-lead">在 MDA 里给角色做一段动画，或把 Yukiori 接入自己的 .NET 应用。先看你用的是哪个版本。</p>
    <div class="gh-hero-actions">
      <a class="btn-primary" href="https://github.com/luochenYukitsune/miku-dance-advance/blob/fddc89f6e295bf2dc51ee08bc055114ba4e7b9a6/docs/guide/first-animation.md">安装版动画教程</a>
      <a class="btn-secondary" href="development/first-character.html">在应用中驱动角色</a>
    </div>
  </div>
  <div class="gh-hero-art" aria-hidden="true">
    <img class="gh-hero-logo" src="site/mda-logo.png" alt="">
  </div>
</div>

<a id="安装包与电脑配置要求速览"></a>

## 如果你下载了安装包

Windows x64 用户在 [v0.7.1-dev 预发行页](https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.7.1-dev) 选 `MDA-0.7.1-dev-win-x64-setup.exe`，用 `SHA256SUMS.txt` 核对下载。安装后启动 `Mmd.Modern.App.exe`，按[同版动画教程](https://github.com/luochenYukitsune/miku-dance-advance/blob/fddc89f6e295bf2dc51ee08bc055114ba4e7b9a6/docs/guide/first-animation.md)操作。菜单或插件有疑问，查[同版用户指南](https://github.com/luochenYukitsune/miku-dance-advance/blob/fddc89f6e295bf2dc51ee08bc055114ba4e7b9a6/docs/guide/index.md)或 [API 2 插件手册](https://github.com/luochenYukitsune/miku-dance-advance/blob/fddc89f6e295bf2dc51ee08bc055114ba4e7b9a6/docs/development/plugins.md)。

<a id="一眼分清-yukiori两种驱动与-mda"></a>

<h2 id="sec-0">如果你使用主线源码</h2>

本站以下内容对应[主线源码](https://github.com/luochenYukitsune/miku-dance-advance)，当前没有对应的正式发行版。要运行编辑器，先按[构建指南](development/build.md)准备 Windows x64 环境、.NET SDK 和原生组件。

<div class="gh-article-grid">
  <a class="gh-article-card" href="guide/first-animation.html">
    <span class="gh-article-title">用主线 MDA 做第一段动画</span>
    <span class="gh-article-desc">运行 Mda.App.exe，导入带贴图的角色。即使没有动作文件，也能登记两帧姿态，保存、重开并导出一段视频。</span>
  </a>
  <a class="gh-article-card" href="development/first-character.html">
    <span class="gh-article-title">用 Yukiori 读取姿态</span>
    <span class="gh-article-desc">从源码打包本地单角色 SDK。用示例模型在仓库外算出骨骼位置和表情，接入自己的时钟。无需启动 MDA。</span>
  </a>
</div>

MDA 负责时间轴、工程和撤销。在自己的应用里，你可以[收到事件再切换动作](development/first-character.md#中途切换另一段-vmd先准备后切换)，自行管理输入、时钟和角色的生命周期。单角色 SDK 供本地验证，未在公共 NuGet 发布。

### 打开已有工程

`.pma` 选现代渲染引擎（D3D12），`.pmc` 选传统渲染引擎（D3D9）。选错时先保存手头工作，重启后重新选择。遇到缺少贴图、旧式特效、工程升级或分享问题，查[用户指南](guide/index.md)。

<h3 id="sec-3">让编辑器执行任务</h3>

- 在 C# 程序中调用工程命令，先跑通[无界面批处理](development/command-batch.md)。需要通过 MCP 调用时，再看[命令宿主接入](development/mcp-command-host.md)。
- 给 MDA 增加功能，从[插件开发](development/plugins.md)和[打包第一个插件](development/plugins/quickstart.md)开始。主线使用清单 API 3 与 `Yukiori.Plugins.Contracts` 4.0.0。安装版插件请先看[迁移与排错](development/plugins/migration-and-troubleshooting.md)。
- 按扩展目标查阅[工程与事件](development/plugins/workspace-and-storage.md)、[菜单与面板](development/plugins/ui-and-menus.md)、[D3D12 渲染](development/plugins/rendering-d3d12.md)或[格式与导出](development/plugins/io-and-export.md)。

## 特别鸣谢与许可

特别鸣谢浅忆QanYi（[LyaQanYi (浅忆QanYi)](https://github.com/LyaQanYi)）为本项目提供技术支持。

Copyright (c) 2026 luochen Yukitsune。当前主线获授权改授的原创代码和文档采用标准 MPL-2.0（不附 Exhibit B）。按 AGPL-3.0-only 发布的历史版本保留原许可。详见 [LICENSE](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/LICENSE)、[LICENSING.md](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/LICENSING.md) 和[第三方声明](https://github.com/luochenYukitsune/miku-dance-advance/blob/main/THIRD_PARTY_NOTICES.md)。导入的模型、动作、音频和贴图归原权利人所有。
