# 现代渲染：D3D12 与可选 DXR

本项目提供 D3D12 现代渲染引擎与可选 DXR 全局光照，只消费 `Yukiori.Core` 中立快照，不引用或支持 MME / Effects，也不内置任何具体游戏的画风着色器实现。

- 默认内置风格为 `"mmd"`：完整保留原版 PMX 配色、球面贴图、自阴影、Native 光源、ToonPalette GI 与描边行为，根签名仅使用基线寄存器（`b0..b3`、`b0 space1`、`t0..t6`、`s0..s1`）。
- 外部画风插件通过 [Styles/D3D12PluginStyleContracts.cs](Styles/D3D12PluginStyleContracts.cs) 与 [Styles/D3D12StylePresetDefinition.cs](Styles/D3D12StylePresetDefinition.cs) 注册，并通过 [Styles/D3D12SurfaceStyleMap.cs](Styles/D3D12SurfaceStyleMap.cs) 逐材质绑定通用着色器模块与绘制数据。
- Modern V2 管线由 [ModernV2/ModernV2Renderer.cs](ModernV2/ModernV2Renderer.cs) 与 [ModernV2/RenderGraph/ModernV2RenderGraph.cs](ModernV2/RenderGraph/ModernV2RenderGraph.cs) 编排，使用 DXC SM6.0+ 模块化着色器库（[ModernV2/ModernV2ShaderLibrary.cs](ModernV2/ModernV2ShaderLibrary.cs)）与插件表面桥接（[ModernV2/ModernV2PluginSurfaceBridge.cs](ModernV2/ModernV2PluginSurfaceBridge.cs)），并按需生成 MikkTSpace 切线角点与径向种子流（[D3D12TangentCornerGeometry.cs](D3D12TangentCornerGeometry.cs)）。
- 普通 PMX 材质的通用风格化明暗（[Styles/D3D12StylizedShading.cs](Styles/D3D12StylizedShading.cs)）、材质调整（[Styles/D3D12PmxMaterialTreatment.cs](Styles/D3D12PmxMaterialTreatment.cs)）及平滑法线描边几何 pass（[ModernV2/Passes/ModernV2GeometryPasses.cs](ModernV2/Passes/ModernV2GeometryPasses.cs)）均为引擎侧与游戏无关的通用能力。
- 主链为 [D3D12FrameSession](D3D12FrameSession.cs) → Modern V2 / OriginalFrame / Geometry & Outline / Post 各 pass → 内置 RayGi / Denoiser / Smaa / FSR / XeSS / AlphaResolve → [D3D12SwapchainPresenter](D3D12SwapchainPresenter.cs)。
- 运行时可写路径：DXC / FXC / PSO 缓存优先显式参数、`MMD_DXC_CACHE`、既有工作区 cache；独立安装默认 `LocalApplicationData/MDA/Dxc`。
