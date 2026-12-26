---
title: D3D12 渲染扩展
---

# Direct3D 12 渲染管线扩展

在 Modern 工程里启用水墨赛璐璐，切换材质模式并核对描边。

如果你使用的是公开预发行版 **v0.7.1-dev**（`Mmd.Modern.App.exe`，API 2），请看[对应版插件手册](https://github.com/luochenYukitsune/miku-dance-advance/blob/fddc89f6e295bf2dc51ee08bc055114ba4e7b9a6/docs/development/plugins.md)。不要将下文生成的插件导入这个版本。

以下操作使用[主线固定版本](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/Yukiori.slnx)和从同一版本构建的 `Mda.App.exe`。请先按[构建说明](../build.md)在 Windows x64 上准备 .NET SDK 10.0.102（`latestPatch`）、锁定依赖和宿主。示例直接引用仓内源码，不需要另找插件 SDK 下载。清单填 `"apiVersion": 3`，托管契约用 `Yukiori.Plugins.Contracts` 4.0.0。

Modern V2 需要支持 Shader Model 6.0+、Resource Binding Tier 2+、Root Signature 1.1 的 D3D12 环境和可用的 DXC。主线已移除 V1 回退。Classic 独立运行，处理 .fx 与 .emm，不执行本文的渲染扩展。

## 在 Modern 工程中试用水墨赛璐璐

本路线使用仓内官方示例 `Mda.CustomStylePlugin`（完整源码见 [`Mda.CustomStylePlugin.csproj`](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/examples/Mda.CustomStylePlugin/Mda.CustomStylePlugin.csproj)、[`mda-plugin.json`](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/examples/Mda.CustomStylePlugin/mda-plugin.json) 与 [`CustomInkCelStyleDefinition.cs`](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/examples/Mda.CustomStylePlugin/CustomInkCelStyleDefinition.cs)）。该示例位于 `examples/Mda.CustomStylePlugin/`，目录与 `.csproj` 同名，自带 `packages.lock.json` 和 `mda-plugin.json`，并以 `Private=false` 引用契约程序集。

备份原工程与现有插件，只用自制工程副本和可信插件。在干净的源码仓库根目录打开 PowerShell，以下命令在同一会话依次运行。

```powershell
$project = 'examples/Mda.CustomStylePlugin/Mda.CustomStylePlugin.csproj'
dotnet restore $project --locked-mode
if ($LASTEXITCODE -ne 0) { throw "请检查 SDK 与锁定依赖" }
$out = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
dotnet publish $project -c Release --no-restore -o $out
if ($LASTEXITCODE -ne 0) { throw "请先处理编译或发布错误" }
Get-ChildItem -LiteralPath $out -Recurse -File
```

还原失败时先检查 SDK、项目路径与依赖源，保留 `packages.lock.json`。检查新目录 `$out`，根目录应有 `mda-plugin.json` 与 `Mda.CustomStylePlugin.dll`，清单 ID 应为 `mda.style.custom-ink-cel`。检查私有依赖，不能夹带新旧契约 DLL。若有多余副本，请检查契约引用的 `Private="false"` 并发布到新目录。

检查完成再运行下面两行，将目录内容打成 ZIP 并显示路径。若压缩失败或包内缺件，回到发布步骤生成新目录，不覆盖原件。

```powershell
Compress-Archive -Path (Join-Path $out '*') -DestinationPath "$out.zip" -ErrorAction Stop
Write-Output "$out.zip"
```

启动同版 `Mda.App.exe`，选择 **帮助 → 插件 → 导入插件…**，打开上一步输出的 ZIP。导入不会自动启用。若有同 ID 的包，导入会被拒绝。先核实已有版本，停用本身不会移走旧文件。需要换包时先备份，关闭宿主后将旧的用户插件移出扫描目录，再重开导入。不要改随附插件。

画风扩展需要在编辑器进程内执行。启用之前，先核实包及其依赖的来源。进程内依赖须单独授权。

1. 选中 **水墨赛璐璐（示例）**，点击 **启用**。此包声明 `rendering.styles`。在“允许在编辑器中运行？”中核准来源后点 **信任并启用**。拒绝则保持未启用。若启用失败，先按[迁移与排错](migration-and-troubleshooting.md)检查诊断。
2. 打开含模型的 Modern 工程副本，在检查器 **画风 → 工程默认画风** 选择 **水墨赛璐璐（示例）**（`custom-ink-cel`）。只跟随工程画风的模型会随之切换。若无变化，先确认模型没有单独指定画风。
3. 在 **工程级画风全局参数** 改动水墨轮廓强度、宣纸暖调或边缘高光强度，比较调整前后的轮廓和颜色。
4. 选中模型，打开 **模型 → 材质与画风…**，在支持的材质上一次只试一种附加模式。对比“水墨边缘高光”和“水墨描边染色”。若要检查重开，另存为新的 `.pma` 并重新打开，核对所选画风和参数。遇到缺失提示，保留原引用，先检查插件是否启用。

下面分别说明 `rendering.styles`、`rendering.postprocess` 和 `rendering.environment`。这三类扩展均超出默认独立进程支持范围。随附的星穹铁道、鸣潮、终末地画风也采用 Modern V2。

## 一、Modern V2 画风插件 ABI（`StyleShaderAbiVersion.V2`）

宿主使用 DXC 编译模块，通过虚拟头文件与统一的资源索引访问逐材质数据。

完整契约定义见仓内源码 [`src/Yukiori.Plugins.Contracts/RenderingStyleV2Contracts.cs`](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/src/Yukiori.Plugins.Contracts/RenderingStyleV2Contracts.cs)。

### 1.1 接入 V2 画风接口

在开发与发布 Modern V2 画风插件时，务必先区分**清单版本、托管契约版本、着色器 ABI** 以及**两类加载失败边界**：

- **三层版本关系**：
  - 插件清单 `mda-plugin.json`：`apiVersion` 仍为 **`3`**（不要填 `4`），并声明 `"capabilities": ["rendering.styles"]` 与 `"providesStyles": ["custom-ink-cel"]`（示例完整清单见 [`examples/Mda.CustomStylePlugin/mda-plugin.json`](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/examples/Mda.CustomStylePlugin/mda-plugin.json)）。
  - 托管契约依赖：必须针对 `Yukiori.Plugins.Contracts` `4.0.0` 重编入口程序集及**所有私有托管依赖**，且打包时不夹带契约 DLL（`Private=false`）。
  - 着色器 ABI：画风定义实现 `IModernV2RenderingStyleDefinition` 并返回 `StyleShaderAbiVersion.V2`。更新插件清单的 `apiVersion` 不会迁移画风着色器。
- **整包拒载 vs 加载后逐定义跳过（两类独立诊断）**：
  1. **加载前拒载整包**。旧 API 1、2 或旧名 `Mmd.Modern.Plugins.Contracts` 的引用都需迁移。引用 3.0.0.0 的 API 3 入口若声明 `rendering.styles`，即使省略 `providesStyles` 也会被拒绝。私有依赖中的旧画风类型引用也会阻止整包加载。不依赖旧画风的原 API 3 命令等可能兼容，仍须通过包检查。
  2. **4.0.0 加载后逐定义跳过**：若插件已基于 `Yukiori.Plugins.Contracts` `4.0.0` 加载，但其中某个画风定义未实现 `IModernV2RenderingStyleDefinition` 或缺少 V2 ABI，编辑器构建画风目录时会跳过该定义并记录诊断（若直接构建 `D3D12ViewStyleCatalog`，此类定义会触发 `NotSupportedException`）。

除了 `IRenderingStyleDefinition` 的公共成员（可继承 `RenderingStyleDefinitionBase`），还要实现 `IModernV2RenderingStyleDefinition` 的三个成员。

- `SupportedShaderAbi`：返回 `StyleShaderAbiVersion.V2`。
- `GetV2ShaderModules()`：返回一组 `StyleV2ShaderModule`，每个模块声明 `ModuleId`、`HlslSource`、入口函数名（表面默认 `StyleV2ShaderAbi.DefaultSurfaceEntryPoint` 即 `"MdaV2EvaluateSurface"`；描边染色默认 `StyleV2ShaderAbi.DefaultOutlineColorEntryPoint` 即 `"MdaV2EvaluateOutlineColor"`）、`Features`（`StyleV2SurfaceFeatures`）、`GeometryInputs`（`StyleV2GeometryInputs`）、可选虚拟头文件 `IncludeFiles`（`StyleV2ShaderIncludeFile`）、预处理器宏 `Defines` 与缓存键后缀 `CacheKeySuffix`。
- `StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)` 按材质构建绘制数据。材质语义枚举从 `Body` 到 `Translucent` 共 11 个值，对应 `Yukiori.Core.MaterialSemanticRole` 的 0–10。着色器另有空角色等编号，比较时用 ShaderInterop.hlsli 中的 `MDA_ROLE_*` 常量，勿硬编码 C# 枚举值。

#### 模块注册与模块选择（水墨赛璐璐示例拆解）

以 [`CustomInkCelStyleDefinition.cs`](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/examples/Mda.CustomStylePlugin/CustomInkCelStyleDefinition.cs) 为例，同一个画风通过 4 个 `StyleV2ShaderModule` 组织默认表面、高光变体与描边染色变体：

| `ModuleId` | 嵌入资源 | `EntryPoint` | 关键 `Features` / `Defines` / `CacheKeySuffix` | 用途 |
|---|---|---|---|---|
| `default` | `Shaders.V2.CustomInkCelV2.hlsli` | `MdaV2EvaluateSurface` | `CustomSurfaceEval \| PreserveV2AmbientFeedback`，`GeometryInputs = FrontFace` | 默认水墨赛璐璐表面 |
| `ink-rim-accent` | 同上表面源码 | `MdaV2EvaluateSurface` | 同上，附加宏 `INK_RIM_ACCENT=1`，`CacheKeySuffix = "accent"` | 启用“水墨边缘高光”模式时的表面变体 |
| `ink-outline-tint` | 同上表面源码 | `MdaV2EvaluateSurface` | 在默认特性上增加 `CustomOutlineColor`，`CacheKeySuffix = "outline-tint"` | 启用“水墨描边染色”模式时的表面变体 |
| `ink-outline-tint-outline` | `Shaders.V2.CustomInkCelV2Outline.hlsli` | `MdaV2EvaluateOutlineColor` | `CustomOutlineColor`，`CacheKeySuffix = "outline-tint-outline"` | 与 `ink-outline-tint` 配对的轻量描边模块 |

以下片段节选自 `examples/Mda.CustomStylePlugin/CustomInkCelStyleDefinition.cs` 的 `BuildV2MaterialDrawData` 方法，展示如何在逐材质绘制构建阶段根据绑定模式选择 `ShaderModuleId` 与 `FeatureOverride`（完整可运行源码见[固定提交链接](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/examples/Mda.CustomStylePlugin/CustomInkCelStyleDefinition.cs)）：

```csharp
// 上下文：examples/Mda.CustomStylePlugin/CustomInkCelStyleDefinition.cs -> BuildV2MaterialDrawData（节选）
string moduleId = accentBinding is not null
    ? AccentModeId
    : outlineTintBinding is not null
        ? OutlineTintModeId
        : DefaultModuleId;

var features = StyleV2SurfaceFeatures.CustomSurfaceEval | StyleV2SurfaceFeatures.PreserveV2AmbientFeedback;
if (outlineTintBinding is not null)
    features |= StyleV2SurfaceFeatures.CustomOutlineColor;

return new StyleV2DrawData(
    ShaderModuleId: moduleId,
    SurfaceContract: new StyleV2MaterialSurfaceContract(SemanticRole: semanticRole),
    ConstantBufferData: cbuffer,
    TextureBindings: SharedTextureBindings,
    FeatureOverride: features);
```

### 1.2 逐材质契约与资源限制

`StyleV2DrawData` 由核心绑定字段与可选覆盖项组成（完整定义见 [`RenderingStyleV2Contracts.cs`](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/src/Yukiori.Plugins.Contracts/RenderingStyleV2Contracts.cs)）：

1. **`ShaderModuleId`**：指向 `GetV2ShaderModules()` 中注册的表面模块 ID。若同时注册了名为 `"<ShaderModuleId>-outline"`（如水墨示例中的 `"ink-outline-tint-outline"`）或 `"outline"` 的描边模块，且 `FeatureOverride` 未关闭 `StyleV2SurfaceFeatures.CustomOutlineColor`，在执行描边时，宿主会在 `OutlinePass.hlsl` 中调用你的轻量描边函数。
2. **`SurfaceContract`（`StyleV2MaterialSurfaceContract`）**：逐材质声明如何融入 V2 管线，默认值均已兼顾通用角色着色：
   - `SemanticRole`（默认 `Body`）：11 类语义角色。
   - `AmbientFeedbackStrength`（默认 `1f`）：环境光染权重。
   - `HairOnFaceShadowReceiveStrength`（默认 `1f`）：刘海投脸接收权重。
   - `SphereNormalBlendStrength`（默认 `0f`）：脸部球面法线平滑混合度。
   - `RimMaskWeight`（默认 `1f`）：边缘光遮罩权重。
   - `SsaoMaskWeight`（默认 `1f`）：SSAO 屏蔽权重。
   - `ReactiveMaskWeight`（默认 `0f`）：TAA / 超分反应遮罩权重。
   - `EnableEyeOverHairStencil`（默认 `false`）：是否参与眉眼透发模板。
   - `UseSmoothNormalOutline`（默认 `true`）：是否启用平滑法线描边。
   - `EnableCharacterMipmaps`（默认 `true`）与 `MipBias`（默认 `-0.5f`）：角色贴图 Mipmap 与防闪烁偏移。
3. **`ConstantBufferData`（CBuffer 绑定）**：纯字节缓冲区，使用 `StyleConstantBufferBuilder` 按 **16 字节对齐**写入并在末尾调用 `.PadTo16()`。在 V2 HLSL 中通过 `MdaV2LoadPluginFloat4(drawData, byteOffset)` 按字节偏移读取，**不再依赖旧 V1 画风的 `cbuffer : register(b0, space2)`**。
   - 颜色空间提示：水墨示例在把全局颜色参数 `InkWarmTint` 写入 `ConstantBufferData` 前，先在 C# 端将其由 sRGB 转成线性空间（`SrgbChannelToLinear`），再打包进两个 `Vector4`（32 字节），避免在像素着色器中重复解码。
4. **`TextureBindings`（纹理与程序化 LUT 绑定）**：最多绑定 **`8` 个** 2D 纹理槽位（`SlotIndex` 范围 `0..7`，对应 `D3D12V2StylePluginAdapter.MaxPluginTextureSlots`），在 HLSL 中通过 `MdaV2SamplePluginTex2D(drawData, slotIndex, samplerIdx, uv, fallbackColor)` 采样。
   常量最多 4096 字节。结构化缓冲最多 4 个槽（0–3）。同类绑定不能重用槽号。
5. **`BufferBindings` 与 `FeatureOverride`**：可选传入 `StyleBufferBinding` 列表，或按材质动态覆写 `StyleV2SurfaceFeatures`。此外 `StyleV2DrawData` 还提供可选 init 属性：`SourceTangentUvChannel`、`TrackSourceRadialSeeds`、`StylizedShadingOverride`、`TreatmentOverride`、`FaceEyeOverride` 与 `PreserveDirectLightPalette`。

#### 程序化 LUT 纹理模式（水墨赛璐璐示例）

当画风需要自定义色带、掠射墨边曲线或边缘高光曲线，又不想依赖外部贴图文件时，可以在静态初始化阶段构造不可变的 `StyleInlineTexture`，使用稳定的 `AssetKey` 标识同一份资源。以下片段节选自 `examples/Mda.CustomStylePlugin/CustomInkCelStyleDefinition.cs`（完整源码见[固定提交链接](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/examples/Mda.CustomStylePlugin/CustomInkCelStyleDefinition.cs)）：

```csharp
// 上下文：examples/Mda.CustomStylePlugin/CustomInkCelStyleDefinition.cs -> 静态字段与 CreateInkRampLut（节选）
private static readonly StyleInlineTexture InkRampLutTexture = CreateInkRampLut();

private static readonly StyleTextureBinding[] SharedTextureBindings =
[
    new(
        SlotIndex: 0,
        InlineTexture: InkRampLutTexture,
        Encoding: StyleTextureEncoding.Linear,
        MipRule: StyleTextureMipRule.PointNoMip)
];
```

`CreateInkRampLut()` 生成一张 `256×4`、`Rgba8Unorm`、`PointNoMip` 的程序化纹理（`AssetKey: "custom-ink-cel:lut:256x4"`），将四条一维曲线打包到 4 行中，以 `StyleTextureEncoding.Linear` 绑定到槽位 `0`：

- **Row 0**：二阶赛璐璐阶跃与冷色阴影权重。
- **Row 1**：宣纸暖调高光包络与饱和度保持曲线。
- **Row 2**：掠射轮廓墨边压暗曲线（以 `1 - NdotV` 采样）。
- **Row 3**：强调边缘高光（Ink Rim Accent）的锐利阶跃与包络。

### 1.3 标准虚拟 `.hlsli` 头文件（`ModernV2/`）

`StyleV2ShaderAbi` 为以下五个标准路径定义常量。宿主还提供 `ModernV2/Common.hlsli` 等共享头。

| 虚拟路径（`StyleV2ShaderAbi.*`） | 提供的内容与用途 |
|---|---|
| `ModernV2/ShaderInterop.hlsli` | 角色枚举 `MDA_ROLE_*`、语义标志 `MDA_SEM_*`、材质标志 `MDA_MAT_*`、内置无绑定采样器索引 `MDA_SAMPLER_*`、`FrameConstantsCB` 与 `DrawConstantsData` |
| `ModernV2/SurfaceContract.hlsli` | `MdaV2SurfaceInput`、`MdaV2SurfaceOutput`、`MdaV2OutlineInput`、`MdaV2CreateDefaultSurfaceOutput`、`MdaV2LoadPluginFloat4` 与 `MdaV2SamplePluginTex2D` |
| `ModernV2/MaterialCommon.hlsli` | 线性空间反照率采样 `MdaV2SampleLinearAlbedo`、球面贴图、Toon 色带采样 `MdaV2SampleToonRamp`、脸部平滑球面法线 `MdaV2BlendFaceSphereNormal`、暖色明暗交界与阴影色相偏移 `MdaV2ApplyTerminatorAndShadowHue`、UV 切线 Kajiya-Kay 各向异性发丝高光 `MdaV2EvaluateHairAnisotropicSpecular` |
| `ModernV2/ShadowSampling.hlsli` | 角色阴影组合 `MdaV2SampleCharacterShadow`（PCSM ∩ CSM）、舞台地面阴影 `MdaV2SampleStageShadow`（融合角色 PCSM 与 CSM 贴地投影）、单路 `MdaV2SamplePcsm` / `MdaV2SampleSceneCsm`、4-tap 抗锯齿刘海投脸 `MdaV2SampleHairOnFaceShadow`、暖色发影染色 `MdaV2ApplyWarmHairShadowTint` 与脸部 SDF 阴影合成 `MdaV2EvaluateFaceSdfLighting` |
| `ModernV2/LightingFeedback.hlsli` | 低频色彩环境光 `MdaV2ComputeLowFrequencyAmbient`（仅漫反射染色、不对角色加写实镜面反射）、`MdaV2BeginRayGiAmbient`、PMX 环境光收敛 `MdaV2ResolveAmbientBase` 与分档多光源响应 `MdaV2EvaluateAdditionalNativeLights` |

除宿主内置虚拟头外，若你的插件有多个模块需要共享辅助函数，可通过 `StyleV2ShaderModule.IncludeFiles` 提供自定义 `StyleV2ShaderIncludeFile(VirtualPath, HlslSource)`，同样由 DXC `IDxcIncludeHandler` 解析。

### 1.4 最小 V2 表面与描边模块示例

下方是分开的教学片段。完整示例请对照[入口](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/examples/Mda.CustomStylePlugin/CustomInkCelPlugin.cs)、[表面](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/examples/Mda.CustomStylePlugin/Shaders/V2/CustomInkCelV2.hlsli)和[描边](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/examples/Mda.CustomStylePlugin/Shaders/V2/CustomInkCelV2Outline.hlsli)。

- **表面模块**：引入所需虚拟头并实现 `MdaV2EvaluateSurface`（对应 `StyleV2ShaderAbi.DefaultSurfaceEntryPoint`），由宿主包含进 `BasePass.hlsl` 经 DXC 编译。
- **轻量描边模块**：单独建一份只引入必要结构体的描边模块并实现 `MdaV2EvaluateOutlineColor`（对应 `StyleV2ShaderAbi.DefaultOutlineColorEntryPoint`），避免在描边阶段重复计算完整表面光照。

```hlsl
// 上下文：最小 V2 表面模块教学片段（MyStyleV2Default.hlsli，EntryPoint = StyleV2ShaderAbi.DefaultSurfaceEntryPoint）
#include "ModernV2/MaterialCommon.hlsli"
#include "ModernV2/ShadowSampling.hlsli"
#include "ModernV2/LightingFeedback.hlsli"

MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput sIn, DrawConstantsData drawData)
{
    MdaV2SurfaceOutput sOut = MdaV2CreateDefaultSurfaceOutput(sIn);
    float4 params0 = MdaV2LoadPluginFloat4(drawData, 0u); // 读取前 16 字节插件常量
    float shadowScale = params0.x > 0.0 ? params0.x : 1.0;

    float4 albedo = MdaV2SampleLinearAlbedo(drawData, sIn.Uv, sIn.VertexColor);
    float3 lightDir = SafeNormalize(g_PrimaryLightDirAndStrength.xyz, float3(0, 1, 0));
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
// 上下文：最小 V2 轻量描边模块教学片段（MyStyleV2Outline.hlsli，EntryPoint = StyleV2ShaderAbi.DefaultOutlineColorEntryPoint）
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

自定义画风插件需实现 `IRenderingStyleProvider`，返回一个或多个 `IRenderingStyleDefinition`；面向 Modern V2 渲染的画风还必须实现 §1.1 的 `IModernV2RenderingStyleDefinition`。建议继承 `RenderingStyleDefinitionBase`——它内置了日/中/英材质部位自动猜测（`Body` / `Face` / `Eye` / `Hair`）以及安全的参数基线（例如 `DefaultStylizedShading.Contrast` 默认为 `0f`）。

以下成员定义在[画风基础契约](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/src/Yukiori.Plugins.Contracts/RenderingStyleContracts.cs)。

- **`MaterialModes`（材质附加模式）**：返回一组 `StyleMaterialModeDescriptor`，声明允许绑定的部位（`AllowedRoles`）、局部参数（`StyleParameterDescriptor`）、局部贴图槽位（`StyleTextureSlotDescriptor`）与可选骨骼实时追踪（`SupportsBoneTracking`）。若某模式完全接管该部位的普通 PMX 调节，可将 `ReplacesOrdinaryPmxTreatment` 设为 `true`。
  - 水墨示例提供两个模式：`ink-rim-accent`（`水墨边缘高光`，带 `AccentBoost` 参数）与 `ink-outline-tint`（`水墨描边染色`，开启描边着色钩子），均允许用于 `Body`、`Hair`、`Face`、`Eye`。
- **`StyleParameters`（工程级全局参数）**：检查器将参数保存到工程 `OptionalExtensions["org.mda.style-global-parameters"]`。在 `BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)` 中通过 `context.StyleGlobalParameters` 读取。
  - 水墨示例提供 `InkEdgeStrength`（Float）、`InkWarmTint`（Color3）与 `RimHighlightIntensity`（Float）。
- **`ValidateMaterial`** 返回校验结果。水墨示例会拒绝同一材质绑定多个水墨模式、未知的模式 ID，以及超出 0–3 范围或非有限的 `AccentBoost`。
- **`GetSceneTextureRequests` / `RequiresSourceGeometry` / `GetBoneTransformRequest`**：声明需要解析的场内贴图、是否提取源几何 / MikkTSpace 切线，以及需按帧求值的骨骼世界朝向。

> 升级画风时保留插件 ID、画风 ID、模式 ID 和参数键。另存副本检查缺席与重装。使用 `storage.project` 时，一次请求绑定发起时的工程。切档使绑定失效时，确认目标后再发起新请求。详见[迁移与排错](migration-and-troubleshooting.md)。

### 2.2 旧 V1 `space2` 资源绑定（仅供迁移对照）

下表仅用于识别旧 V1 画风源码中的绑定；迁移画风表面或描边时请按 §1.2 使用 Modern V2 逐材质资源（`MdaV2LoadPluginFloat4` / `MdaV2SamplePluginTex2D`），**不要直接照搬旧画风的 `space2` 寄存器布局**。屏幕空间后处理（§3）和程序化天空（§4）仍使用各自的 `space2` 契约。

| 寄存器 / 空间 | 类型与上限 | C# 端绑定方式 |
|---|---|---|
| `b0, space2` | 常量缓冲区（上限 `4096` 字节） | 用 `StyleConstantBufferBuilder` 按 HLSL 16 字节寄存器对齐规则写入，末尾记得 `.PadTo16()` |
| `t0..t11, space2` | 最多 `12` 个 `Texture2D<float4>` | `StyleTextureBinding`（引用场景纹理索引或 CPU `StyleInlineTexture`，支持 `Linear`/`SrgbColor` 与 4 种 Mip 规则） |
| `t12..t15, space2` | 最多 `4` 个 `StructuredBuffer<T>` | `StyleBufferBinding`（支持宿主计算的 `MikkTangentCorners` 或自定义 `CustomStructured`） |
| `s0..s3, space2` | `4` 个内置静态采样器 | HLSL 直接可用：`MdaLinearWrapSampler`、`MdaLinearClampSampler`、`MdaPointWrapSampler`、`MdaPointClampSampler` |

### 2.3 旧 V1 几何输入与钩子（仅供迁移对照）

旧 V1 源码通过已移除的 `StyleShaderModule.GeometryRequirements`（`StyleGeometryRequirements` 枚举）声明额外几何输入。以下是旧版顶点成员与宏，**不是 V2 接口**；迁移时请改用 `StyleV2ShaderModule.GeometryInputs`（`StyleV2GeometryInputs` 支持 `Uv1`–`Uv4`、`VertexColor`、`SmoothNormal`、`Tangent`、`RawRadialSeeds`、`FrontFace`、`ModelSpacePosition`、`ModelSpaceNormal`）：

- `SubTextureUv` → `MDA_STYLE_GEOM_SUB_TEXTURE_UV`（`SurfaceOutput.AdditionalUv : TEXCOORD4`）
- `FrontFace` → `MDA_STYLE_GEOM_FRONT_FACE`（像素入口 `bool mdaFront : SV_IsFrontFace`）
- `PrimitiveId` → `MDA_STYLE_GEOM_PRIMITIVE_ID`（像素入口 `uint mdaPrimitive : SV_PrimitiveID`）
- `MikkTangentCorners` → `MDA_STYLE_GEOM_MIKK_TANGENT_CORNERS`
- `RawRadialSeeds` → `MDA_STYLE_GEOM_RAW_RADIAL_SEEDS`（`SurfaceOutput.RawSeed : TEXCOORD5`）
- `ModelSpacePosition` → `MDA_STYLE_GEOM_MODEL_POSITION`（`SurfaceOutput.ModelPosition : TEXCOORD6`）
- `ModelSpaceNormal` → `MDA_STYLE_GEOM_MODEL_NORMAL`（`SurfaceOutput.ModelNormal : TEXCOORD7`）

下表列出旧 `StyleShaderHookMask` 的 7 个表面像素钩子与 4 个顶点/描边钩子，便于在旧源码中定位待迁移逻辑。**Modern V2 不会编译或调用这些 V1 钩子，Classic 也不会执行它们。**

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

- **表面逻辑迁入 `MdaV2EvaluateSurface`**：将旧光照、色带、反照率变换与高光等像素钩子整合到 `MdaV2EvaluateSurface`，注册为 `StyleV2ShaderModule`，并在 `BuildV2MaterialDrawData` 中返回对应 `ShaderModuleId`。宿主会将模块包含进 `BasePass.hlsl` 并用 DXC 编译。
- **描边颜色迁入 `MdaV2EvaluateOutlineColor`**：按 §1.4 单独实现 `MdaV2EvaluateOutlineColor`，注册为 `<ShaderModuleId>-outline` 或 `outline`。若设置了 `FeatureOverride`，必须保留 `StyleV2SurfaceFeatures.CustomOutlineColor` 才会启用该描边模块。宿主将其包含进 `OutlinePass.hlsl` 的像素阶段；旧 `OutlineVertex`、`VertexDeform` 与自定义顶点插值没有对应的 V2 插件钩子。
- **共享 HLSL 拆分**：可通过 `IncludeFiles` 提供表面与描边共用的 `.hlsli`，但共享头文件应仅依赖两边都可访问的类型与资源。表面专用代码留在表面模块，并将旧 `FrameConstants` 和画风 `space2` 访问改写为 V2 虚拟头文件与逐材质资源契约。
- **完整迁移清单与常见故障**：更多契约升级步骤、拒载诊断与排查方法请参阅[迁移与故障排查](migration-and-troubleshooting.md)。

---

## 三、屏幕空间后处理管线（`rendering.postprocess`）

在清单中声明 `"rendering.postprocess"` 并注册 `IPostProcessEffectProvider`，即可返回自定义的 `IPostProcessEffectDefinition`。与 `rendering.styles` 相同，后处理不在默认进程外白名单（仅 `editor.commands`）内，启用前需确认信任与进程内运行，且 Classic 后端不会执行后处理插件。

### 3.1 四个合成挂点与子 Pass

| `PostProcessHookPoint` | 在管线中的执行时机 | 能否读场景深度 |
|---|---|---|
| `BeforePostProcess` | 场景与 SSAO/DepthRim 之后、AA 与超分之前 | 可以（将 `NeedsSceneDepth` 设为 `true`） |
| `BeforeBloom` | AA / 超分 / Diffusion 之后、Bloom 之前 | 否（绑定白色占位图） |
| `AfterToneCurve` | 色调曲线之后、可选的 RCAS 锐化之前 | 否 |
| `FinalOutput` | 可选的 RCAS 锐化之后、编辑器辅助线之前 | 否 |

每个效果含 1–4 个串行子 Pass。后处理仍用 FXC SM 5.1 和独立的 `space2` 绑定（`b0`、`t0..t11`、`t12..t15`、`s0..s3`），切勿将它套用于 V2 画风。需要场景深度时，仅在 `BeforePostProcess` 请求并确认深度可用。宿主还在 `space0` 提供以下输入。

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

以下为单子 Pass HLSL 最小片段（对应 `Mda.ShowcasePlugin` 双 Pass 后处理中的子 Pass 1，演示如何在后处理中使用 `b0, space2` 与 `MdaSampleSceneColor`）：

```hlsl
// 上下文：屏幕空间后处理子 Pass 1 片段（对照 Mda.ShowcasePlugin，基于 MdaSceneColor 做暖色染色）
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

第二个子 Pass 用 `MdaSamplePrevPassColor(input.Uv)` 读取前一步输出并叠加暗角。参见[两段 HLSL、子 Pass 注册与常量](https://github.com/luochenYukitsune/miku-dance-advance/blob/ebe3f2f1234b19ebbcf18f129953c73dc28d25b8/examples/Mda.ShowcasePlugin/ShowcaseRenderingExtensions.cs)。效果顺序、开关与参数保存在 `org.mda.postprocess-stack` 可选扩展。缺少插件时保留数据，先安装并授权匹配版本，再重开副本核对。

---

## 四、天空与环境光 IBL（`rendering.environment`）

在清单中声明 `"rendering.environment"` 并注册 `ISkyEnvironmentProvider`，即可提供可选天空与环境光。该能力同样仅作用于现代 D3D12 管线，不在 Classic 下运行，且不属于默认进程外白名单（仅 `editor.commands`）。

### 4.1 默认关闭与角色材质隔离红线

为避免破坏原版 MMD 配色与三渲二观感，新工程默认处于关闭状态（`SkyEnvironmentConfig(Enabled: false)`）。仅当用户或工程显式启用某个 `EnvironmentId` 后，天空环境才会介入：

- **背景与场景材质**：背景渲染、Path Tracing / RayGI 间接漫反射，以及标为场景用途（`UseSceneLighting` / `WorkspaceModelRole.Environment`）的材质会采样天空漫反射与辐射度。
- **角色材质默认不接天空漫反射**：宿主按逐材质天空角色分配环境光，显式分配优先于材质名称推断。仅当插件通过 `SkyEnvironmentBuildResult.AllowCharacterDiffuseAmbient` 显式允许角色接收天空漫反射后，角色才会接入低频天空环境染色。
- 低频漫反射由 `ModernV2/LightingFeedback.hlsli` 处理。参考上面的 `MdaV2BeginRayGiAmbient`，传入 `sIn.MaterialFlags` 以保留独立的天空角色。只取低频项可用 `MdaV2ComputeLowFrequencyAmbient(sIn.WorldNormal, isCharacter, MdaV2SkyCharacter(sIn.MaterialFlags))`。请将它与内置表面按材质控制的预滤波反射分开处理。
- **天空颜色与增益**：`AmbientTint` 的 `0..1` 分量按 sRGB 解码，高于 `1` 的分量保留为线性增益。背景、RayGI、路径追踪和预滤波反射均以线性值乘以 `Intensity`。

### 4.2 三种天空来源（`SkyEnvironmentSourceKind`）

1. **`Equirectangular`**：传入单张全景 `StyleInlineTexture`（支持 `Rgba16Float`、`Rgba32Float`、`Rgba8Unorm*`）。
2. **`Cubemap`**：传入按 `+X, -X, +Y, -Y, +Z, -Z` 顺序排列的 6 张尺寸和格式相同的正方形纹理。
3. **`Procedural`**：传入一段实现 `float3 MdaSampleProceduralSky(float3 dir)` 的 HLSL（`ProceduralHlslSource`）。程序化天空使用自身 `b0, space2` 常量缓冲区，并可直接读取宿主的 `MdaPrimaryLightDirection` 与 `MdaPrimaryLightColor`：

```hlsl
// 上下文：ProceduralHlslSource 程序化天空最小片段（通过 b0, space2 读取天空参数）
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
