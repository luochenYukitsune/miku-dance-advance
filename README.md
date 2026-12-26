# MikuDance Advance

**MikuDance Advance（MDA）** 是 Windows x64 上的 MMD 动画编辑器。你可以给角色摆姿势、编排镜头，把动画导出成视频。编辑器使用的角色库 **Yukiori（雪织）** 也能单独接入 .NET 10 应用。

- **我想做动画。** 下载 [v0.7.1-dev Windows x64 安装器](https://github.com/luochenYukitsune/miku-dance-advance/releases/download/v0.7.1-dev/MDA-0.7.1-dev-win-x64-setup.exe)，用[预发行页](https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.7.1-dev)的 `SHA256SUMS.txt` 核对下载，再按[安装版的第一段动画教程](https://github.com/luochenYukitsune/miku-dance-advance/blob/fddc89f6e295bf2dc51ee08bc055114ba4e7b9a6/docs/guide/first-animation.md)操作。
- **我想写程序。** 从[接入第一个角色](docs/development/first-character.md)开始。在仓库外用自己的时钟驱动角色，读出骨骼位置和表情变化。要给编辑器添加工具，转到[插件开发](docs/development/plugins.md)。

<a id="当前状态速览"></a>

## 用哪个版本的文档

安装版的程序名是 `Mmd.Modern.App.exe`。它使用插件清单 API 2，配套资料见[同版用户指南](https://github.com/luochenYukitsune/miku-dance-advance/blob/fddc89f6e295bf2dc51ee08bc055114ba4e7b9a6/docs/guide/index.md)和[同版插件手册](https://github.com/luochenYukitsune/miku-dance-advance/blob/fddc89f6e295bf2dc51ee08bc055114ba4e7b9a6/docs/development/plugins.md)。此版未提供 MDA 便携包或独立 SDK。其他版本请查[发布记录](https://github.com/luochenYukitsune/miku-dance-advance/releases)。

本仓库和[在线文档](https://luochenyukitsune.github.io/miku-dance-advance/)介绍**主线源码**。主线编辑器 `Mda.App.exe` 尚无对应的正式公开发行版。要使用下文的功能，请先[从源码构建](docs/development/build.md)。只做角色接入可按角色教程单独打包。

<a id="一眼看懂yukiori-底座两种驱动与-mda-编辑器"></a>
<a id="给创作者mda-帮你省下哪些折腾"></a>
<a id="6-步做出第一段动画"></a>

## 在时间轴上做动画

导入带贴图的角色，在第 0 和 30 帧登记两种姿势，到第 31 帧保持姿势再登记一次。保存并重开工程后，起始帧填 0，结束帧填 31，以 30 fps 导出包含第 30 帧的 MP4。也可以载入配套的 VMD，按实际动作范围试导。具体操作见[主线第一段动画](docs/guide/first-animation.md)。

<a id="现代引擎-vs-传统引擎怎么选"></a>
<a id="鼠标与键盘操控速查表"></a>
<a id="3d-视口相机与拖放"></a>
<a id="骨骼灯光与时间轴"></a>
<a id="电脑与显卡配置要求三档速查"></a>

启动时选择的引擎同时用于预览和导出。新建现代工程（`.pma`）使用 D3D12。需要旧式 MME 效果或打开传统工程（`.pmc`）时，准备好 D3D9 和相应资源，重新启动并选传统引擎。升级旧工程时另存新文件，保留原件。详见[用户指南中的操作、硬件要求和恢复方法](docs/guide/index.md)。

<a id="给开发者三条上手路径与-sdk-边界"></a>

## 在应用中连续驱动角色

同一套模型和动作也能交给应用里的 Yukiori 求值。比如收到“挥手”事件时，应用先为新动作创建控制器，用 `SampleAt` 在当前帧试算。成功后再[切换动作](docs/development/first-character.md#中途切换另一段-vmd先准备后切换)，用 `Advance` 按经过的时间继续推进。若加载失败，角色可以继续播放原动作。

这条路线无需 MDA 工程。[最小示例](scripts/sdk/sample/Quickstart.cs)只演示定位、推进一次和读取姿态。事件循环、时钟和角色的生命周期由你的应用管理。

[本地 SDK](scripts/sdk/README.md) 用于验证和集成测试，尚未发布到公共 NuGet。可依赖的范围见[单角色契约 1.0.0](scripts/sdk/CONTRACT.md)。

<a id="插件与安全提醒"></a>

## 扩展或自动操作编辑器

主线插件使用清单 API 3 和 `Yukiori.Plugins.Contracts` 4.0.0。API 1、2 插件和使用已移除接口的旧画风需要[迁移](docs/development/plugins/migration-and-troubleshooting.md)。非画风 API 3 插件仍可在满足兼容条件时使用旧契约 3。仅提供命令的插件默认在独立进程运行，有些扩展需要在编辑器内运行。两种方式都可能访问当前用户的文件和网络，只启用可信来源的插件。

需要批量操作工程时，先看 [C# 无界面批处理](docs/development/command-batch.md)。已有命令宿主的应用可[接入 MCP](docs/development/mcp-command-host.md)。

## 特别鸣谢与开源许可

特别鸣谢浅忆QanYi（[LyaQanYi (浅忆QanYi)](https://github.com/LyaQanYi)）为本项目提供技术支持。

当前主线获授权改授的原创代码与文档采用 **MPL-2.0**（不附 Exhibit B）。已按 **AGPL-3.0-only** 发布的历史版本保留原许可。详见 [LICENSE](LICENSE) 与 [LICENSING.md](LICENSING.md)。

第三方组件遵循[各自的许可](THIRD_PARTY_NOTICES.md)。模型、动作、音频和贴图的权利归原权利人所有，分享前请逐项确认授权。

Copyright (c) 2026 luochen Yukitsune
