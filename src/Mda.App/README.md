# GUI：MDA Avalonia 桌面编辑器与视口编排

`Mda.App` 是 MDA 的正式 Avalonia 桌面编辑器入口（[项目](Mda.App.csproj)），主窗口为 [EditorWindow](EditorWindow.axaml)，核心壳层与动画状态由 [EditorShellViewModel](EditorShellViewModel.cs) 与 [EditorAnimationViewModel](EditorAnimationViewModel.cs) 编排。通过 `scripts/run-editor.ps1` 从源码启动编辑器，完整用户操作与构建前置条件见[完整用户指南](../../docs/guide/index.md) 与[从源码构建](../../docs/development/build.md)。

- **工作台与时间轴**：[Controls/EditorTimeline.cs](Controls/EditorTimeline.cs) 管理帧尺、关键帧选择、游标与时间轴交互；视口交互与帧分发由 [LightViewportInteraction](LightViewportInteraction.cs) 与 [ViewportFrameDispatch](ViewportFrameDispatch.cs) 协作完成。
- **渲染与兼容宿主**：现代 D3D12 视口经 `Yukiori.ViewOutput` / `Yukiori.ViewOutput.D3D12` 接入；传统 D3D9/MME 兼容路径经 [EditorClassicCompatHost](EditorClassicCompatHost.cs) 在应用层独立装配，与 `Yukiori.*` 中立运行时保持解耦（边界说明见[运行时与包边界](../../docs/development/yukiori-runtime-boundaries.md)）。
- **导出与本地化**：[OutputSettingsWindow](OutputSettingsWindow.axaml) 与 [EditorExportRange](EditorExportRange.cs) 管理图像序列/视频导出范围与预设；三语界面文案（`zh-CN` / `en` / `ja`）与校验规则见 [Assets/Localization/README.md](Assets/Localization/README.md)。
- **验证入口**：壳层与工作流验证脚本位于 `scripts/verify-editor-shell.ps1` 与 `scripts/verify-editor-workflow.ps1`；独立离屏与视口诊断工具见 [Yukiori.ViewOutput.Stage](../../tools/Yukiori.ViewOutput.Stage/README.md) 与[源码入口](../README.md)。
