# 源码入口

本页提供 `src/` 下的模块导航；组件与运行时边界见[运行时与包边界](../docs/development/yukiori-runtime-boundaries.md)，构建方式见[从源码构建](../docs/development/build.md)，[SOURCE_INDEX.json](SOURCE_INDEX.json) 保存实际逐文件归属、依赖与 SHA。文件被索引不等于目标功能已全部验收。

## 模块导航

- **Yukiori 核心与动画/物理**：[Yukiori.Core](Yukiori.Core/README.md) 中立合同；[Yukiori.Formats](Yukiori.Formats/README.md)、[Yukiori.Animation](Yukiori.Animation/README.md)、[Yukiori.Physics](Yukiori.Physics/README.md)、[Yukiori.Physics.Bullet](Yukiori.Physics.Bullet/README.md)、[Yukiori.Physics.Bepu](Yukiori.Physics.Bepu/README.md)、[Yukiori.Physics.Runtime](Yukiori.Physics.Runtime/Yukiori.Physics.Runtime.csproj)、[Yukiori.Application](Yukiori.Application/README.md)。核心算法不引用 Avalonia / Vortice。
- **现代渲染（D3D12）**：[Yukiori.Rendering.D3D12](Yukiori.Rendering.D3D12/README.md) 现代渲染设备、完整帧、Modern V2 管线、画风扩展与可选 DXR GI / AA / 超分。
- **传统兼容模式（D3D9 / MME）**：[Mda.Rendering.D3D9.Compatibility](Mda.Rendering.D3D9.Compatibility/Mda.Rendering.D3D9.Compatibility.csproj) 与 [Mda.ViewOutput.D3D9.Compatibility](Mda.ViewOutput.D3D9.Compatibility/Mda.ViewOutput.D3D9.Compatibility.csproj) 原生兼容渲染路径。
- **插件契约与加载器**：[Yukiori.Plugins.Contracts](Yukiori.Plugins.Contracts/Yukiori.Plugins.Contracts.csproj) 与 [Yukiori.Plugins](Yukiori.Plugins/Yukiori.Plugins.csproj)，接口说明见[插件开发总览](../docs/development/plugins.md)。
- **GUI 编辑器**：[Mda.App](Mda.App/README.md) Avalonia 桌面编辑器主程序、时间轴、视口编排与本地化资源。
- **视图与输出**：[Yukiori.ViewOutput](Yukiori.ViewOutput/README.md) 中立协调与 PNG 输出、[Yukiori.ViewOutput.FFmpeg](Yukiori.ViewOutput.FFmpeg/README.md) 视频编码、[Yukiori.ViewOutput.D3D12](Yukiori.ViewOutput.D3D12/README.md) D3D12 适配三个独立项目；复用 Application 离线时钟与现有 GPU 渲染会话。

以上保持核心、渲染、兼容、插件、GUI 与视图输出模块职责分离。`tests/`、`tools/Yukiori.ViewOutput.Stage/` 等验证与诊断工具不是新增产品模块，`.slnx` 仅作逻辑分组。

## 常用入口

从项目根调用 [run-editor.ps1](../scripts/run-editor.ps1)、[run-app.ps1](../scripts/run-app.ps1) 或 [verify.ps1](../scripts/verify.ps1)，参数与前置条件见[项目 README](../README.md) 与[从源码构建](../docs/development/build.md)。GPU 检查会使用设备／窗口，按任务范围选择；多个 MSBuild 不并行运行。

工程播放与离线导出通过 `ProjectPhysicsRuntime` 解析工程保存的求解器。`Yukiori.Physics.Bepu` 提供新工程默认的 MMD BEPU 2.4.0，负责刚体、独立软体和双向耦合。[运行时工厂](Yukiori.Physics.Runtime/ProjectPhysicsRuntime.cs) · [BEPU 模块](Yukiori.Physics.Bepu/README.md) · [默认求解器验收](../docs/development/bepu-full-default-acceptance.md)

`Yukiori.Physics.Bullet` 负责 Bullet 2.75 兼容路径。对应的刚体和软体桥接分别位于 [native/Mmd.Modern.Bullet](../native/Mmd.Modern.Bullet/mmd_bullet.h) 和 [native/Mmd.Modern.Bullet.SoftBody](../native/Mmd.Modern.Bullet.SoftBody/README.md)。

构建缓存与离线打包输出目录均放在检出外的工作目录（详见[从源码构建](../docs/development/build.md)）。新增目录和索引文件名使用英文，保留许可声明与 `packages.lock.json` 依赖锁文件。
