---
title: D3D12 渲染扩展
---

# Direct3D 12 渲染管线扩展

Domain 3 通过三项能力向现代 Direct3D 12 管线开放扩展：`rendering.styles`（Modern V2 表面/描边画风）、`rendering.postprocess`（屏幕空间后处理效果栈）以及 `rendering.environment`（可选天空与环境光 IBL）。

可选装的传统渲染引擎（Classic，Direct3D 9 / MME）是独立后端，不是现代引擎的自动回退路径；它不加载也不执行这些现代渲染插件，依然保持原版 MMD/MME 着色行为。

> **Modern V2 是现代引擎唯一的画风管线**（DXC SM 6.0+ 模块化 `.hlsli`）；V1 前向 / 分簇前向管线及自动硬件回退已退役。
> - 清单仍用 API 3。画风需用 `Yukiori.Plugins.Contracts` 4.0.0 重编。编辑器构建目录时会跳过缺少 V2 ABI 的定义并记录诊断。直接构建 `D3D12ViewStyleCatalog` 时这类定义会触发 `NotSupportedException`。
> - 随附的三套官方画风（`星穹铁道`、`鸣潮`、`终末地`）均基于 `IModernV2RenderingStyleDefinition` 实现模块化着色器，新插件请直接实现 V2 接口。

---

## 一、Modern V2 画风插件 ABI（`StyleShaderAbiVersion.V2`）

过去在 V1 里，插件把片段源码用字符串拼接进宿主大着色器（FXC SM 5.1），一旦同时开表面钩子和描边钩子就容易遇到寄存器或常量宏冲突。**Modern V2 改用 DXC SM 6.0+ 原生 `#include` 模块化编译与模拟无绑定资源（Simulated Bindless）**——也就是把所有材质参数和贴图编号放到统一的全局根签名表里按索引直接读取，配合 `ID3D12PipelineLibrary` 管线缓存，彻底省去字符串拼接与反复切换签名的开销，并让插件直接接入线性 HDR、刘海投脸、眉眼透发与 TAA 反应遮罩。

### 1.1 接入 V2 画风接口

在继承 `RenderingStyleDefinitionBase`（仍属于 `IRenderingStyleDefinition`）的同时实现 `IModernV2RenderingStyleDefinition`：

- `SupportedShaderAbi`：返回 `StyleShaderAbiVersion.V2`。插件 API 3 与画风着色器 ABI V2 是不同的契约；更新插件清单的 `apiVersion` 不会迁移画风着色器。
- `GetV2ShaderModules()`：返回一组 `StyleV2ShaderModule`，每个模块声明自己的 `ModuleId`、HLSL 源码、入口函数名（默认表面求值 `StyleV2ShaderAbi.DefaultSurfaceEntryPoint`，即 `"MdaV2EvaluateSurface"`；描边染色为 `StyleV2ShaderAbi.DefaultOutlineColorEntryPoint`，即 `"MdaV2EvaluateOutlineColor"`）、`Features`（`StyleV2SurfaceFeatures`）、`GeometryInputs`（`StyleV2GeometryInputs`）以及随模块打包的虚拟头文件 `IncludeFiles`（`StyleV2ShaderIncludeFile`）。
- `BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)`：按材质与细分部位角色（`Body`、`Face`、`Eye`、`Eyebrow`、`Eyelash`、`Hair`、`Skin`、`Cloth`、`Metal`、`Stage`、`Translucent` 共 11 类）返回 `StyleV2DrawData`。

### 1.2 逐材质契约与资源限制

`StyleV2DrawData` 由四部分组成：

1. **`ShaderModuleId`**：指向 `GetV2ShaderModules()` 中注册的表面模块 ID。若同时注册了名为 `"<ShaderModuleId>-outline"` 或 `"outline"` 的描边模块（且 `FeatureOverride` 未关闭 `StyleV2SurfaceFeatures.CustomOutlineColor`），宿主会自动在 `OutlinePass.hlsl` 中调用你的轻量描边函数。
2. **`SurfaceContract`（`StyleV2MaterialSurfaceContract`）**：逐材质声明如何融入 V2 管线——包括环境光染权重 `AmbientFeedbackStrength`、刘海投脸接收权重 `HairOnFaceShadowReceiveStrength`、普通脸部球面法线平滑混合度 `SphereNormalBlendStrength`、边缘光遮罩 `RimMaskWeight`、SSAO 屏蔽权重 `SsaoMaskWeight`、TAA/超分反应遮罩 `ReactiveMaskWeight`、是否参与眉眼透发模板 `EnableEyeOverHairStencil`、是否启用平滑法线描边 `UseSmoothNormalOutline`、以及角色贴图防闪烁开关 `EnableCharacterMipmaps` 与 `MipBias`（默认 `-0.5f`）。
3. **`ConstantBufferData`**：纯字节缓冲区（建议用 `StyleConstantBufferBuilder` 按 **16 字节对齐**写入），在 HLSL 中通过 `MdaV2LoadPluginFloat4(drawData, byteOffset)` 读取，不依赖单独的 `cbuffer : register(b0, space2)`。
4. **`TextureBindings`**：最多绑定 **`8` 个** 2D 纹理槽位（`SlotIndex` 范围 `0..7`，对应 `D3D12V2StylePluginAdapter.MaxPluginTextureSlots`），在 HLSL 中用 `MdaV2SamplePluginTex2D(drawData, slotIndex, samplerIdx, uv, fallbackColor)` 读取。

### 1.3 标准虚拟 `.hlsli` 头文件（`ModernV2/`）

宿主内置了五份标准虚拟头文件（由 DXC `IDxcIncludeHandler` 直接解析，无需手工复制文件），定义在 `StyleV2ShaderAbi` 常量中：

| 虚拟路径（`StyleV2ShaderAbi.*`） | 提供的内容与用途 |
|---|---|
| `ModernV2/ShaderInterop.hlsli` | 角色枚举 `MDA_ROLE_*`、语义标志 `MDA_SEM_*`、材质标志 `MDA_MAT_*`、内置无绑定采样器索引 `MDA_SAMPLER_*`、`FrameConstantsCB` 与 `DrawConstantsData` |
| `ModernV2/SurfaceContract.hlsli` | `MdaV2SurfaceInput`、`MdaV2SurfaceOutput`、`MdaV2OutlineInput`、`MdaV2CreateDefaultSurfaceOutput`、`MdaV2LoadPluginFloat4` 与 `MdaV2SamplePluginTex2D` |
| `ModernV2/MaterialCommon.hlsli` | 线性空间反照率采样 `MdaV2SampleLinearAlbedo`、球面贴图、Toon 色带采样 `MdaV2SampleToonRamp`、脸部平滑球面法线 `MdaV2BlendFaceSphereNormal`、暖色明暗交界与阴影色相偏移 `MdaV2ApplyTerminatorAndShadowHue`、UV 切线 Kajiya-Kay 各向异性发丝高光 `MdaV2EvaluateHairAnisotropicSpecular` |
| `ModernV2/ShadowSampling.hlsli` | 角色阴影组合 `MdaV2SampleCharacterShadow`（PCSM ∩ CSM）、舞台地面阴影 `MdaV2SampleStageShadow`（融合角色 PCSM 与 CSM 贴地投影）、单路 `MdaV2SamplePcsm` / `MdaV2SampleSceneCsm`、4-tap 抗锯齿刘海投脸 `MdaV2SampleHairOnFaceShadow`、暖色发影染色 `MdaV2ApplyWarmHairShadowTint` 与脸部 SDF 阴影合成 `MdaV2EvaluateFaceSdfLighting` |
| `ModernV2/LightingFeedback.hlsli` | 低频色彩环境光 `MdaV2ComputeLowFrequencyAmbient`（仅漫反射染色、不对角色加写实镜面反射）、PMX 环境光收敛 `MdaV2ResolveAmbientBase` 与分档多光源响应 `MdaV2EvaluateAdditionalNativeLights` |

### 1.4 最小 V2 表面与描边模块示例

表面模块（如 `MyStyleV2Default.hlsli`）只需引入所需头文件并实现 `MdaV2EvaluateSurface`；如需自定义描边颜色，另建一份只引入 `Common.hlsli` 与 `SurfaceContract.hlsli` 的轻量描边模块（如 `MyStyleV2Outline.hlsli`），避免在描边阶段重算完整表面光照：

```hlsl
// 表面模块：MyStyleV2Default.hlsli
#include "ModernV2/MaterialCommon.hlsli"
#include "ModernV2/ShadowSampling.hlsli"
#include "ModernV2/LightingFeedback.hlsli"

MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput sIn, DrawConstantsData drawData)
{
    MdaV2SurfaceOutput sOut = MdaV2CreateDefaultSurfaceOutput(sIn);
    float4 params0 = MdaV2LoadPluginFloat4(drawData, 0u); // 读取前 16 字节插件常量
    float shadowScale = params0.x > 0.0 ? params0.x : 1.0;

    float4 albedo = MdaV2SampleLinearAlbedo(drawData, sIn.Uv, sIn.VertexColor);
    float3 lightDir = normalize(g_PrimaryLightDirAndStrength.xyz);
    bool inPcsm = false;
    float vis = MdaV2SamplePcsm(sIn.WorldPosition, sIn.WorldNormal, lightDir, sIn.ScreenUv * g_ViewportMetrics.xy, inPcsm);
    float hairVis = (sIn.SemanticRole == MDA_ROLE_FACE)
        ? MdaV2SampleHairOnFaceShadow(sIn.WorldPosition, sIn.ScreenUv, shadowScale)
        : 1.0;

    float lit = min(saturate(dot(sIn.WorldNormal, lightDir) * 1.35 + 0.15), min(vis, hairVis));
    bool isCharacter = (sIn.SemanticFlags & MDA_SEM_IS_CHARACTER) != 0u;
    MdaV2GiContext gi = MdaV2BeginRayGiAmbient(drawData, sIn.WorldNormal, sIn.ScreenUv,
        isCharacter, !isCharacter, sIn.MaterialFlags);
    float3 ambientBase = gi.AmbientBase;

    sOut.ColorLinear = albedo.rgb * (g_PrimaryLightColorAndFloor.rgb * g_PrimaryLightDirAndStrength.w * MdaV2SampleToonRamp(drawData, lit) + ambientBase);
    sOut.Alpha = albedo.a;
    return sOut;
}
```

```hlsl
// 轻量描边模块：MyStyleV2Outline.hlsli（EntryPoint = StyleV2ShaderAbi.DefaultOutlineColorEntryPoint）
#include "ModernV2/Common.hlsli"
#include "ModernV2/SurfaceContract.hlsli"

float3 MdaV2EvaluateOutlineColor(MdaV2OutlineInput oIn, DrawConstantsData drawData)
{
    return drawData.OutlineColorAndWidth.rgb;
}
```

---

## 二、画风基础契约与 V1 迁移对照

### 2.1 画风定义与 `RenderingStyleDefinitionBase`

自定义画风需要实现 `IRenderingStyleProvider`，返回一个或多个 `IRenderingStyleDefinition`，供 Modern V2 渲染的画风还须实现 §1.1 的 V2 接口。建议继承 `RenderingStyleDefinitionBase`——它已经内置了日/中/英材质部位自动猜测（`Body` / `Face` / `Eye` / `Hair`）和安全的参数基线（例如 `DefaultStylizedShading.Contrast` 默认为 `0f`）。

几个常用的核心接口：

- **`MaterialModes`**：返回一组 `StyleMaterialModeDescriptor`，定义允许绑定的部位、动态参数（`StyleParameterDescriptor`）、局部贴图槽位（`StyleTextureSlotDescriptor`）和可选骨骼实时追踪（`SupportsBoneTracking`）。如果某个模式完全接管该部位的普通 PMX 调节，可以把 `ReplacesOrdinaryPmxTreatment` 设为 `true`。
- **`StyleParameters`**：定义工程级全局参数。检查器将输入保存到工程 `OptionalExtensions["org.mda.style-global-parameters"]`。在 `BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)` 中通过 `context.StyleGlobalParameters` 读取。
- **`ValidateMaterial`**：校验必填贴图、参数区间或源纹理尺寸，失败时返回 `StyleValidationResult.Error(...)`，界面会即时标红提示本地化诊断信息。
- **`GetSceneTextureRequests` / `RequiresSourceGeometry` / `GetBoneTransformRequest`**：声明需要解析的场内贴图、是否提取源几何/MikkTSpace 切线，以及需按帧求值的骨骼世界朝向。

### 2.2 旧 V1 `space2` 资源绑定（仅供迁移对照）

下表用于识别旧画风源码中的绑定；迁移表面或描边时请按 §1.2 使用 V2 逐材质资源，不要直接照搬旧画风的 `space2` 寄存器布局。后处理和程序化天空仍使用各自的 `space2` 契约（见 §3、§4）。

| 寄存器 / 空间 | 类型与上限 | C# 端绑定方式 |
|---|---|---|
| `b0, space2` | 常量缓冲区（上限 `4096` 字节） | 用 `StyleConstantBufferBuilder` 按 HLSL 16 字节寄存器对齐规则写入，末尾记得 `.PadTo16()` |
| `t0..t11, space2` | 最多 `12` 个 `Texture2D<float4>` | `StyleTextureBinding`（引用场景纹理索引或 CPU `StyleInlineTexture`，支持 `Linear`/`SrgbColor` 与 4 种 Mip 规则） |
| `t12..t15, space2` | 最多 `4` 个 `StructuredBuffer<T>` | `StyleBufferBinding`（支持宿主计算的 `MikkTangentCorners` 或自定义 `CustomStructured`） |
| `s0..s3, space2` | `4` 个内置静态采样器 | HLSL 直接可用：`MdaLinearWrapSampler`、`MdaLinearClampSampler`、`MdaPointWrapSampler`、`MdaPointClampSampler` |

### 2.3 旧 V1 几何输入与钩子（仅供迁移对照）

旧源码通过 `StyleShaderModule.GeometryRequirements`（`StyleGeometryRequirements` 枚举）声明额外几何输入。以下是旧版顶点成员与宏，不是 V2 接口；迁移时按需声明 `StyleV2ShaderModule.GeometryInputs`：

- `SubTextureUv` → `MDA_STYLE_GEOM_SUB_TEXTURE_UV`（`SurfaceOutput.AdditionalUv : TEXCOORD4`）
- `FrontFace` → `MDA_STYLE_GEOM_FRONT_FACE`（像素入口 `bool mdaFront : SV_IsFrontFace`）
- `PrimitiveId` → `MDA_STYLE_GEOM_PRIMITIVE_ID`（像素入口 `uint mdaPrimitive : SV_PrimitiveID`）
- `MikkTangentCorners` → `MDA_STYLE_GEOM_MIKK_TANGENT_CORNERS`
- `RawRadialSeeds` → `MDA_STYLE_GEOM_RAW_RADIAL_SEEDS`（`SurfaceOutput.RawSeed : TEXCOORD5`）
- `ModelSpacePosition` → `MDA_STYLE_GEOM_MODEL_POSITION`（`SurfaceOutput.ModelPosition : TEXCOORD6`）
- `ModelSpaceNormal` → `MDA_STYLE_GEOM_MODEL_NORMAL`（`SurfaceOutput.ModelNormal : TEXCOORD7`）

下表列出旧 `StyleShaderHookMask` 的 7 个表面像素钩子与 4 个顶点/描边钩子，便于定位待迁移代码。Modern V2 不会编译或调用这些 V1 钩子，Classic 也不执行它们。

| 钩子标志 (`StyleShaderHookMask`) | 编译宏 | 需实现的 HLSL 函数签名 | 作用位置 |
|---|---|---|---|
| `LightResponse` | `MDA_STYLE_HOOK_LIGHT_RESPONSE` | `float MdaStyleLightResponse(SurfaceOutput v, float3 n, float3 l, float visibility)` | 主光源明暗响应系数 `[0,1]` |
| `PaletteFactor` | `MDA_STYLE_HOOK_PALETTE_FACTOR` | `float3 MdaStylePaletteFactor(SurfaceOutput v, float blend, float nDotL, float visibility)` | 调色板阴影衰减系数 |
| `Specular` | `MDA_STYLE_HOOK_SPECULAR` | `float3 MdaStyleSpecular(SurfaceOutput v, float3 n, float3 h, float3 l, float3 baseColor)` | 替换基础高光计算 |
| `AlbedoTransform` | `MDA_STYLE_HOOK_ALBEDO_TRANSFORM` | `float3 MdaStyleAlbedoTransform(SurfaceOutput v, float3 color)` | 变换主纹理采样后的基础反照率 |
| `PrimarySurfacePost` | `MDA_STYLE_HOOK_PRIMARY_SURFACE_POST` | `float4 MdaStylePrimarySurfacePost(SurfaceOutput v, float4 color)` | 主表面着色完成后的逐像素后处理 |
| `FinalEntryPre` | `MDA_STYLE_HOOK_FINAL_ENTRY_PRE` | `void MdaStyleFinalEntryPre(SurfaceOutput v, uint mdaPrimitive, bool mdaFront)` | 合成间接光与多光源之前的状态准备 |
| `FinalEntryPost` | `MDA_STYLE_HOOK_FINAL_ENTRY_POST` | `float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint mdaPrimitive, bool mdaFront, float4 color)` | 所有光照合成后的最终输出修正 |
| `VertexDeform` | `MDA_STYLE_HOOK_VERTEX_DEFORM` | `void MdaStyleVertexDeform(inout Input v)` | 表面顶点变换前变形（仅 `MDA_STYLE_TARGET_VS`） |
| `VertexCustomData` | `MDA_STYLE_HOOK_VERTEX_CUSTOM_DATA` | `void MdaStyleVertexCustomData(Input v, inout SurfaceOutput o)` | 写入自定义插值 `o.MdaCustom0`（`TEXCOORD8`）和 `o.MdaCustom1`（`TEXCOORD9`） |
| `OutlineVertex` | `MDA_STYLE_HOOK_OUTLINE_VERTEX` | `void MdaStyleOutlineVertex(MdaOutlineVertexInput ov, inout float3 expanded)` | 描边顶点外扩位置微调（`MDA_STYLE_TARGET_OUTLINE_VS`） |
| `OutlineColor` | `MDA_STYLE_HOOK_OUTLINE_COLOR` | `float4 MdaStyleOutlineColor(SurfaceOutput v, float4 outlineColor)` | 描边像素输出染色或透明度调节（`MDA_STYLE_TARGET_OUTLINE_PS`） |

### 将旧表面和描边拆成 V2 模块

- **表面**：将旧光照、色带和高光等像素钩子的逻辑迁到 `MdaV2EvaluateSurface`，以 `StyleV2ShaderModule` 注册，并在 `BuildV2MaterialDrawData` 中返回对应 `ShaderModuleId`。宿主将模块包含进 `BasePass.hlsl`，用 DXC 编译。
- **描边颜色**：按 §1.4 单独实现 `MdaV2EvaluateOutlineColor`，例如注册 `<ShaderModuleId>-outline` 或 `outline`。若设置了 `FeatureOverride`，须保留 `CustomOutlineColor` 才会选用该描边模块。宿主将模块包含进 `OutlinePass.hlsl` 的像素阶段，同样用 DXC 编译；旧 `OutlineVertex`、`VertexDeform` 和自定义顶点插值没有对应的 V2 插件钩子。
- **共享 HLSL**：可以通过 `IncludeFiles` 提供两边共用的 `.hlsli`，但共享代码应只依赖两个模块都能访问的类型和资源。表面专用代码留在表面模块，按 V2 头文件和逐材质资源契约重写旧 `FrameConstants` 和画风 `space2` 访问。

---

## 三、屏幕空间后处理管线（`rendering.postprocess`）

声明 `"rendering.postprocess"` 并注册 `IPostProcessEffectProvider`，即可返回自定义的 `IPostProcessEffectDefinition`。

### 3.1 四个合成挂点与子 Pass

| `PostProcessHookPoint` | 在管线中的执行时机 | 能否读场景深度 |
|---|---|---|
| `BeforePostProcess` | 场景与 SSAO/DepthRim 之后、AA 与超分之前 | 可以（将 `NeedsSceneDepth` 设为 `true`） |
| `BeforeBloom` | AA / 超分 / Diffusion 之后、Bloom 之前 | 否（绑定白色占位图） |
| `AfterToneCurve` | 色调曲线之后、RCAS 锐化与曝光之前 | 否 |
| `FinalOutput` | 曝光调节之后、编辑器辅助线之前 | 否 |

每个效果可以拆成 **1 到 4 个串行子 Pass**（`PostProcessSubPassDefinition`），比如先做横向高斯模糊再做纵向合成。插件自身参数依然走熟悉的 `space2` ABI（`b0`、`t0..t11`、`t12..t15`、`s0..s3`），而宿主会在 `space0` 自动提供全屏输入上下文：

- **`MdaPostProcessConstants`（`b0, space0`）**：
  - `float4 MdaViewport`（`x=width`, `y=height`, `z=1/width`, `w=1/height`）
  - `float4 MdaTiming`（`x=timeSeconds`, `y=frameIndex`, `z=near`, `w=far`）
  - `float4 MdaAlphaAndDepth`（`x=hookPoint(0..3)`, `y=straightAlphaMode(0..2)`, `z=hasSceneDepth(0|1)`, `w=fovRadiansOrZero`）
  - `float4 MdaCameraPosition`（`xyz=eye`, `w=isOrthographic(0|1)`）
  - `row_major float4x4 MdaViewProjection`、`MdaInvViewProjection`
- **内置采样器与辅助函数**：
  - `MdaSampleSceneColor(float2 uv)`：采样本效果开始前的颜色输入（`MdaSceneColor`, `t0, space0`）
  - `MdaSamplePrevPassColor(float2 uv)`：在多子 Pass 效果中，采样上一个子 Pass 的输出（`MdaPrevPassColor`, `t1, space0`）
  - `MdaLoadSceneDepth(int2 pixel)` / `MdaSampleSceneDepth(float2 uv)`：读取场景深度（`MdaSceneDepth`, `t2, space0`）
- **预定义宏**：`MDA_PP_HOOK_POINT`、`MDA_PP_HAS_SCENE_DEPTH`、`MDA_PP_STRAIGHT_ALPHA`

### 3.2 最小双 Pass 后处理片段（对照 `Mda.ShowcasePlugin`）

```hlsl
// 子 Pass 1：基于 MdaSceneColor 做暖色染色
cbuffer ShowcasePostProcessConstants : register(b0, space2) {
    float4 TintAndStrength;
    float4 VignetteParams;
};

float4 PSMain(MdaPostProcessVSOut input) : SV_Target {
    float4 scene = MdaSampleSceneColor(input.Uv);
    float3 tinted = scene.rgb * TintAndStrength.rgb;
    float3 outRgb = lerp(scene.rgb, tinted, saturate(TintAndStrength.w));
    return float4(max(outRgb, 0.0), scene.a);
}
```

第二个子 Pass 调用 `MdaSamplePrevPassColor(input.Uv)` 接着画暗角。工程保存时，效果栈的顺序、开关与每个效果的 `StyleMaterialBindingData` 参数都存进 `OptionalExtensions["org.mda.postprocess-stack"]`；别人缺插件打开时，UI 会标灰保留参数并安全跳过执行。

---

## 四、天空与环境光 IBL（`rendering.environment`）

声明 `"rendering.environment"` 并注册 `ISkyEnvironmentProvider`，即可提供可选天空环境。

### 4.1 默认关闭与角色材质隔离红线

为了不破坏原版 MMD 配色与三渲二观感，新工程默认处于关闭态（`SkyEnvironmentConfig(Enabled: false)`）。只有用户或工程显式启用了某个 `EnvironmentId` 后，天空环境才会介入：

- **背景与场景材质**：背景渲染、Path Tracing / RayGI 间接漫反射，以及标为场景用途（`UseSceneLighting` / `WorkspaceModelRole.Environment`）的材质会采样天空漫反射与辐射度。
- **角色材质默认隔离**。宿主按逐材质天空角色分配环境光，显式分配优先于材质名称推断。插件通过 `SkyEnvironmentBuildResult.AllowCharacterDiffuseAmbient` 允许角色接收天空光后，插件可像上例一样调用 `MdaV2BeginRayGiAmbient`，由宿主读取 `sIn.MaterialFlags` 中的天空角色。只需低频环境光时，可调用 `MdaV2ComputeLowFrequencyAmbient(sIn.WorldNormal, isCharacter, MdaV2SkyCharacter(sIn.MaterialFlags))`。旧版带 `screenUv` 的重载只使用材质语义，无法识别独立的天空角色。Modern V2 内置表面还会按材质使用受控的预滤波镜面反射，脸部和眼睛始终排除在此反射之外。

- **天空颜色**。`AmbientTint` 的 0～1 分量按 sRGB 解码。高于 1 的分量保留为线性增益。背景、RayGI、路径追踪和预滤波反射都以线性值乘以 `Intensity`。

### 4.2 三种天空来源（`SkyEnvironmentSourceKind`）

1. **`Equirectangular`**：传入单张全景 `StyleInlineTexture`（支持 `Rgba16Float`、`Rgba32Float`、`Rgba8Unorm*`）。
2. **`Cubemap`**：传入按 `+X, -X, +Y, -Y, +Z, -Z` 顺序排列的 6 张立方体面纹理。
3. **`Procedural`**：传入一段实现 `float3 MdaSampleProceduralSky(float3 dir)` 的 HLSL（`ProceduralHlslSource`），里面可直接读取宿主的 `MdaPrimaryLightDirection`、`MdaPrimaryLightColor` 和插件 `b0, space2` 常量缓冲区：

```hlsl
cbuffer StudioSkyConstants : register(b0, space2) {
    float4 ZenithAndGlow;
    float4 HorizonAndPad;
};

float3 MdaSampleProceduralSky(float3 dir) {
    float3 d = normalize(dir);
    float up = saturate(d.y * 0.5 + 0.5);
    float3 baseSky = lerp(HorizonAndPad.rgb, ZenithAndGlow.rgb, pow(up, 0.65));
    float3 sunDir = normalize(-MdaPrimaryLightDirection.xyz);
    float sunLobe = pow(saturate(dot(d, sunDir)), 24.0) * max(ZenithAndGlow.w, 0.0);
    return max(baseSky + MdaPrimaryLightColor.rgb * sunLobe, 0.0);
}
```
