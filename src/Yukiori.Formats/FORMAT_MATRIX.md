<!--
Copyright (c) 2026 luochen Yukitsune.
SPDX-License-Identifier: MPL-2.0
This Source Code Form is subject to the terms of the Mozilla Public
License, v. 2.0. If a copy of the MPL was not distributed with this
file, You can obtain one at https://mozilla.org/MPL/2.0/.
-->

# 无界面格式读写与保真边界

“保留”指表内样本的字段或语义。逐字节保留另行注明。导入、写出均指可直接调用的库接口，不代表编辑器入口、渲染或物理重放。跨格式预估来自 `VrmMetadataReader.EvaluatePreWriteLoss`，不能作为实际写出证据。下列测试文件名相对 [Formats.Tests](../../tests/Yukiori.Formats.Tests)。

| 格式与版本 | 导入 | 写出 | 同格式往返与验证举例 | 近似、丢失或不支持 |
|---|---|---|---|---|
| PMD 1.0 | Core `PmdReader` | Core `PmdWriter` | `PmdWriterTests` 含可选段、未知尾部及无动画段的样本 | 超宽或不可编码的名称、无法放回的段拒写。PMX 降级另看 `PmdExportDiagnosticsTests` |
| PMX 2.0 / 2.1 | `PmxReader` | `PmxWriter` | `PmxWriterTests` 核对完整夹具、附加 UV、索引符号与编码 | 2.0 拒绝 QDEF、Flip、Impulse、软体。格式可表示与编辑权重有效性分开 |
| VMD 0001 / 0002 | `VmdReader`，CP932 / 936 | `VmdWriter`，默认 0002，0001 需指定 | `VmdLegacyVersionTests`、`VmdRawNameTests` 覆盖六段、原名载荷与跨帧编码冲突 | 旧版头部名称限 10 字节。不同轨道同类名称编码碰撞拒写，NUL 后填充不保证保留 |
| VPD 文本 | `VpdReader`，CP932 / UTF-8 | `VpdWriter` | `VpdReaderTests`、`VpdWriterTests` 核对索引、姿势、表情扩展。两种解码命中不同骨骼另见 [Application 的绑定测试](../../tests/Yukiori.Application.Tests/VpdMotionAdapterTests.cs) | 文本布局和注释不随数据模型保存。只解码不能确定绑定目标 |
| PMM v1 / v2 | `PmmReader` | `PmmWriter` | `PmmV1Tests` 与 `PmmWriterTests` 含稀疏链接、原始字符串、未知尾部和编辑帧 | v1 的模型轨道依赖外部元数据，缺少时不猜长度。v2 专属字段不能直接写入 v1 |
| glTF 2.0 JSON | `GltfReader.Read` | `GltfWriter.WriteJson` | 自制 GLB 转 data URI JSON 后读回，核对位置、变形、索引、逆绑定矩阵、两个图元材质槽、关节、图像切片及 `EXT_custom_studio_meta.revision = 42` | JSON 不承载额外 GLB 块。外部 URI 不等于资源已随文件交付 |
| GLB 2.0 | `GltfReader.Read` | `GltfWriter.WriteGlb` | 从流当前偏移写出，调用方跳过前缀后读回上述字段、extras、材质扩展和自制 TEST 块的类型与字节 | 保留扩展数据不表示理解其运行语义。容器布局和 JSON 排版可变化 |
| VRM 0.x，样本 0.0 | GLB + `VrmMetadataReader`，`VRM` | 含原扩展的 `GltfDocument` 写回 GLB | 重读核标题和首个表情首个绑定的归一化权重 | 转 PMX 预估保留表情变形绑定，近似 MToon 着色参数和弹簧骨，截断表情材质颜色绑定，丢失授权元数据、UV 动画及未知扩展 |
| VRM 1.0 | GLB + `VrmMetadataReader`，`VRMC_vrm` | 含原扩展的 `GltfDocument` 写回 GLB | 重读核版本枚举 `Vrm1` 和弹簧骨碰撞体总数 2，未逐一核对形状或原始版本字符串。双代根扩展同时存在时拒读 | 预估转标准 glTF 丢失 MToon 和弹簧骨，本例含胶囊碰撞体，降到 0.x 时预估弹簧骨截断，转 PMX 丢失表情覆盖与纹理变换 |
| Binary FBX 7400 / 7500 | `FbxReader.Read` | `FbxWriter.Write` | `FbxRoundtripTests` 分别核对两种记录宽度、三角形顺序、逐面材质、控制点法线与 UV、自定义字符串、错误前目标保护 | 仅下述静态子集。双精度输入转单精度有误差时报告。重建不保留导出器元数据与原始布局 |
| ASCII FBX、其他 Binary 版本 | 不支持 | 不支持 | 类型或版本不符会拒绝 | 保留原件，不能靠改版本号转换 |

表中仅列举部分断言。glTF 和 VRM 的样本与断言见 [GltfVrmRoundtripTests](../../tests/Yukiori.Formats.Tests/GltfVrmRoundtripTests.cs)。VRM 属性读取和扩展透传没有提供独立的全量 VRM 角色生成器。

## 跨格式写出与写前检查

| 方向 | 实际写出与独立核对 | 适用范围与写前处理 |
|---|---|---|
| glTF 2.0 JSON / GLB → VMD 0002 | `GltfMotionRetargeter.ConvertToVmd` 生成动作和诊断，`VmdWriter.ToBytes` 写出。[动作测试](../../tests/Yukiori.Formats.Tests/GltfMotionRetargeterTests.cs) 按字节核对骨名、帧号、平移、旋转，并手算末端位置 | 选择一段动画，缓冲区须内嵌。调用方提供目标骨架、源和目标绑定姿态及髋高。支持映射骨骼的线性旋转和位于根节点的髋部线性平移。晚起轨从第 0 帧保持首值 |
| 含 VRM 0.x / 1.0 扩展的 GLB → VMD 0002 | 同一入口使用人形骨骼分配。节点名与分配相反的 0.0 和 1.0 样本分别核对坐标方向及姿态 | 两代坐标转换不同。这里只写骨骼动作。上表中的角色材质、表情和弹簧骨转 PMX 等仍为预估 |
| 中立网格 → PMX | `NeutralMeshConversionCore.InspectForPmx` 预检，`ConvertToPmx` 转换，`PmxWriter.ToBytes` 写出。[输出测试](../../tests/Yukiori.Formats.Tests/InterchangeOutputTests.cs) 独立解析 PMX 2.0 的材质值、三角形归属和绕序 | 按材质归组可改变面序。负的高光指数或描边宽度归零，非有限值分别回退到 5 和 1，并报告近似。声明扩展可恢复时须保有相同 ID 的非空载荷 |

中立网格的 `UnmappedFeatureDescriptor.Fidelity` 描述目标 PMX 实际保留的语义。未映射特性可报告为近似（`Approximated`）、截断（`Truncated`）或丢失（默认 `Lost`）。预检和转换均拒绝 `Preserved`，因为源扩展能恢复也不代表 PMX 能表达该特性。写出前请检查 `Diagnostics.RequiresPreWriteNotice`，保留源文件、关联资源和需要恢复的扩展载荷。

动作按每秒 30 帧取整并报告偏差。同一轨道取整后帧号冲突，或映射旋转轨的祖先含非等比缩放、剪切或反射时，拒绝转换。未映射或不支持的通道（如缩放动画）列为丢失，没有可用通道时拒绝转换。写前检查 `Diagnostics.RequiresPreWriteNotice`。要恢复动作源文件，请保存原件或诊断中 `gltf.source` 的字节副本，VMD 本身不含该副本。

## Binary FBX 交换子集

```csharp
using Yukiori.Formats.Fbx;

// input 和 output 为不同的调用方流。需要保留原件时先复制原始输入。
var document = FbxReader.Read(input);
byte[]? original = document.GetOriginalBytes();
if (document.ImportDiagnostics?.RequiresPreWriteNotice == true)
    return; // 宿主先呈现精度变化并取得选择
FbxWriter.Write(output, document);
```

也可将 `NeutralMeshConversionInput` 传入 `new FbxDocument(mesh, version)` 生成新文件。调用期间保持输入集合不变。读写从流当前位置开始，调用方负责关闭流。写出前在内存中完成校验和编码。目标 I/O 故障仍可能部分写入，宿主应先用私有临时文件成功完成，再替换目标。

- 单个同名 Geometry 和 Model，绑定根节点，右手 Y 向上，厘米，顶点已在目标坐标系中。使用 7400 的 32 位或 7500 的 64 位节点头，未压缩 int32 / double 数组。默认输入和最大输出为 64 MiB，最多 50 万控制点、100 万三角形、1024 种材质和 256 项自定义字符串。
- 单层 `ByVertice / Direct` 法线和 UV。每点各一组，接缝需预先分点。写回原文档时保留 UV 层的 `Name` 字符串（含空串，拒绝内嵌 NUL），没有 `Name` 或新建文档时使用 `UVMap`。`ByPolygon / IndexToDirect` 材质槽按连接顺序解释。多材质要求完整无交叠的 `SubmeshMaterialRange`。相邻同材质面读回时可合并为一个范围。
- 不透明 Phong 的名称、漫反射、环境色、高光色和高光指数。使用 `EdgeEnabled: false`。材质值与着色画面分别验收。`User_` 开头的模型字符串按 `KString` 用户属性保留。其他模型属性、属性模板、额外对象、纹理、蒙皮、动画、变形和物理数据不在子集内。禁止把任意 DCC 文件按此子集无损改存。
- 读回后可用 `GetOriginalBytes()` 独立取回原件，包括创建工具信息。新建文档无输入副本。`ImportDiagnostics` 记录浮点字段的最大绝对转换偏差。读取失败时由宿主保留输入源，非可寻址流需在读取前另存。

## 库与分发

上述读写走既有托管程序集。FBX 仅用 .NET 基础库与项目的中立数据类型，不引入原生桥接、FBX SDK 或新包。自有代码依 [现行许可](../../LICENSING.md) 分发，既有依赖依 [第三方声明](../../THIRD_PARTY_NOTICES.md)。独立验证用的外部工具不随产品分发。
