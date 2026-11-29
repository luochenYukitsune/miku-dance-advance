---
title: D3D12 渲染扩展
---

# Direct3D 12 渲染管线扩展

Domain 3 通过三项能力向现代 Direct3D 12 管线开放扩展：`rendering.styles`（表面画风、顶点与描边着色器钩子）、`rendering.postprocess`（屏幕空间后处理效果栈）以及 `rendering.environment`（可选天空与环境光 IBL）。

传统渲染引擎（Direct3D 9 / MME）不加载也不执行这些现代渲染插件，依然保持原版 MMD/MME 着色行为。

---

## 一、表面画风与着色器钩子（`rendering.styles`）

### 1.1 画风定义与 `RenderingStyleDefinitionBase`

自定义画风需要实现 `IRenderingStyleProvider`，返回一个或多个 `IRenderingStyleDefinition`。建议直接继承 `RenderingStyleDefinitionBase`——它已经内置了日/中/英材质部位自动猜测（`Body` / `Face` / `Eye` / `Hair`）和安全的参数基线（例如 `DefaultStylizedShading.Contrast` 默认为 `0f`）。

几个常用的核心接口：

- **`MaterialModes`**：返回一组 `StyleMaterialModeDescriptor`，定义允许绑定的部位、动态参数（`StyleParameterDescriptor`）、局部贴图槽位（`StyleTextureSlotDescriptor`）和可选骨骼实时追踪（`SupportsBoneTracking`）。如果某个模式完全接管该部位的普通 PMX 调节，可以把 `ReplacesOrdinaryPmxTreatment` 设为 `true`。
- **`StyleParameters`**：返回工程级的全局画风参数列表。宿主会在右侧“画风”检查器动态渲染对应控件，并将用户输入保存到工程 `OptionalExtensions["org.mda.style-global-parameters"]`。在 `BuildMaterialDrawData(StyleDrawContext)` 时直接通过 `context.StyleGlobalParameters` 读取。
- **`ValidateMaterial`**：校验必填贴图、参数区间或源纹理尺寸，失败时返回 `StyleValidationResult.Error(...)`，界面会即时标红提示本地化诊断信息。
- **`GetSceneTextureRequests` / `RequiresSourceGeometry` / `GetBoneTransformRequest`**：声明需要解析的场内贴图、是否提取源几何/MikkTSpace 切线，以及需按帧求值的骨骼世界朝向。

### 1.2 统一 `space2` 资源绑定 ABI

单次绘制的资源上限由 `StyleResourceLimits` 规定：

| 寄存器 / 空间 | 类型与上限 | C# 端绑定方式 |
|---|---|---|
| `b0, space2` | 常量缓冲区（上限 `4096` 字节） | 用 `StyleConstantBufferBuilder` 按 HLSL 16 字节寄存器对齐规则写入，末尾记得 `.PadTo16()` |
| `t0..t11, space2` | 最多 `12` 个 `Texture2D<float4>` | `StyleTextureBinding`（引用场景纹理索引或 CPU `StyleInlineTexture`，支持 `Linear`/`SrgbColor` 与 4 种 Mip 规则） |
| `t12..t15, space2` | 最多 `4` 个 `StructuredBuffer<T>` | `StyleBufferBinding`（支持宿主计算的 `MikkTangentCorners` 或自定义 `CustomStructured`） |
| `s0..s3, space2` | `4` 个内置静态采样器 | HLSL 直接可用：`MdaLinearWrapSampler`、`MdaLinearClampSampler`、`MdaPointWrapSampler`、`MdaPointClampSampler` |

### 1.3 几何输入与表面/顶点/描边钩子

在 `StyleShaderModule.GeometryRequirements`（`StyleGeometryRequirements` 枚举）中按位声明额外几何输入，汇编器会自动注入顶点成员与对应宏：

- `SubTextureUv` → `MDA_STYLE_GEOM_SUB_TEXTURE_UV`（`SurfaceOutput.AdditionalUv : TEXCOORD4`）
- `FrontFace` → `MDA_STYLE_GEOM_FRONT_FACE`（像素入口 `bool mdaFront : SV_IsFrontFace`）
- `PrimitiveId` → `MDA_STYLE_GEOM_PRIMITIVE_ID`（像素入口 `uint mdaPrimitive : SV_PrimitiveID`）
- `MikkTangentCorners` → `MDA_STYLE_GEOM_MIKK_TANGENT_CORNERS`
- `RawRadialSeeds` → `MDA_STYLE_GEOM_RAW_RADIAL_SEEDS`（`SurfaceOutput.RawSeed : TEXCOORD5`）
- `ModelSpacePosition` → `MDA_STYLE_GEOM_MODEL_POSITION`（`SurfaceOutput.ModelPosition : TEXCOORD6`）
- `ModelSpaceNormal` → `MDA_STYLE_GEOM_MODEL_NORMAL`（`SurfaceOutput.ModelNormal : TEXCOORD7`）

`StyleShaderHookMask` 共开放 **7 个表面像素钩子** 与 **4 个新增 opt-in 顶点/描边钩子**（未启用时零额外编译与运行开销，启用后纳入 FXC SM 5.1 缓存）：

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

### 多目标共用 HLSL 的避坑要点（必读）

同一个 `StyleShaderModule` 的源码会被汇编器分别编译到不同阶段（表面 VS、表面 PS、角色描边 VS/PS 以及原版描边 `CompileOriginalOutline`）。其中：
- 目标区分宏有 `MDA_STYLE_TARGET_VS`、`MDA_STYLE_TARGET_PS`、`MDA_STYLE_TARGET_OUTLINE`、`MDA_STYLE_TARGET_OUTLINE_VS`、`MDA_STYLE_TARGET_OUTLINE_PS`、`MDA_STYLE_TARGET_ORIGINAL_OUTLINE`。
- 表面像素着色器才会注入 `FrameConstants`（如 `IncomingLight`、`ShadowOptions`、`EyePosition`、`GroundDirection`）。而 `CompileOriginalOutline` 在编译时虽然会保留 `MDA_STYLE_HOOK_*` 宏，但**不会注入 `FrameConstants`，也不会定义 `MDA_STYLE_TARGET_PS`**。

因此，只要同一个 `StyleShaderModule` 同时包含访问 `FrameConstants` 的表面像素钩子，以及 `OutlineVertex` / `OutlineColor` / `VertexDeform` 等多阶段钩子，就必须用 `#ifdef MDA_STYLE_TARGET_PS` 包住仅属于表面像素阶段的钩子，否则在编译原版描边时会触发 FXC `error X3004: undeclared identifier`：

```hlsl
cbuffer MyStyleConstants : register(b0, space2) {
    float4 InkParams;
};

#ifdef MDA_STYLE_TARGET_PS
float MdaStyleLightResponse(SurfaceOutput v, float3 n, float3 l, float visibility) {
    // 可以安全读取 FrameConstants 或采样空间贴图
    return saturate(dot(n, l)) * visibility;
}
#endif

#if defined(MDA_STYLE_HOOK_OUTLINE_COLOR) && defined(MDA_STYLE_TARGET_OUTLINE_PS)
float4 MdaStyleOutlineColor(SurfaceOutput v, float4 outlineColor) {
    return float4(outlineColor.rgb * InkParams.rgb, outlineColor.a);
}
#endif
```

---

## 二、屏幕空间后处理管线（`rendering.postprocess`）

声明 `"rendering.postprocess"` 并注册 `IPostProcessEffectProvider`，即可返回自定义的 `IPostProcessEffectDefinition`。

### 2.1 四个合成挂点与子 Pass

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

### 2.2 最小双 Pass 后处理片段（对照 `Mda.Api2ShowcasePlugin`）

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

## 三、天空与环境光 IBL（`rendering.environment`）

声明 `"rendering.environment"` 并注册 `ISkyEnvironmentProvider`，即可提供可选天空环境。

### 3.1 默认关闭与角色材质隔离红线

为了不破坏原版 MMD 配色与三渲二观感，新工程默认处于关闭态（`SkyEnvironmentConfig(Enabled: false)`）。只有用户或工程显式启用了某个 `EnvironmentId` 后，天空环境才会介入：

- **背景与场景材质**：背景渲染、Path Tracing / RayGI 间接漫反射，以及标为场景用途（`UseSceneLighting` / `WorkspaceModelRole.Environment`）的材质会采样天空漫反射与辐射度。
- **角色材质默认隔离**：宿主通过 `MdaSkyFlags.y` 与 `MdaSkyFlags.z` 守卫，**角色材质默认不接任何写实环境镜面反射**。只有当插件在返回的 `SkyEnvironmentBuildResult` 中显式设置 `AllowCharacterDiffuseAmbient = true` 时，支持环境光的着色器才能调用 `MdaSampleSkyDiffuse(float3 worldNormal)` 获取温和的漫反射环境球光。

### 3.2 三种天空来源（`SkyEnvironmentSourceKind`）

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
