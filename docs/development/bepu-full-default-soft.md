# BepuMmd 独立软体验收

独立世界由 `MmdBepuSoftBodyBackend` 持有。三角材质与绳索在同一角色内按全局顶点编号建立公共质点；质量按源材质累加，结构约束保留各自的材料，钉点取并集。不相连且坐标相同的两个顶点仍可各自运动。软体的公共拓扑校验位于引擎中立物理模块，两种后端共用。Core、渲染器和原生依赖均无需参与托管解算。

每个 120 Hz 步按源配置处理拉伸、拓扑弯曲、面积、闭合腔室的有向体积及压力、基于质量的刚性形状拟合、阻尼与五种气动模型。每个固定步内的 XPBD 约束保留累积乘子。面积加权法线按变形后的三角形计算。绳索保留零面法线，由播放层使用蒙皮法线。气动力、阻尼和簇参数都有独立的正负对照。开放曲面没有封闭体积，压力只作用于闭合且绕序一致的区域。

球、旋转盒、胶囊和有限地面都遵守组及掩码。独立软体的刚体代理由外部驱动；局部锚随刚体转动，运动学 Near 每步加一次朝向刚体原点的速度。需要向动态刚体传力的 Near 须走双向绑定。多个软组件可按双向掩码产生顶点与三角面的接触，修正按面顶点的重心权重分配。启用簇的材质使用对应的硬度和冲量分割参数。两种数值实现的簇与接触离散方式不同，实际差异见下表。

初始化与重置先构造完整候选。代理更新在写入前预检完整批次，时间步使用预分配快照，遇到后续组件数值溢出时恢复已推进组件的位置、速度及代理历史。采样返回独立数组，外部持有的快照不会因求解器前进而改变。

## 真实材质网格回放

授权验证库的 18 个 PMX 都是 2.0。选取两份现有角色的原材质几何，在内存中附加软体配置，以产品 PMX 2.1 Writer/Reader 往返。每个连通部分在上端设置钉点，角色原文件在运行前后哈希一致。以下数值描述此次临时绑定，各后端每份网格推进 360 步。节点误差以 PMX 模型单位计。

|角色|材质|质点 / 三角 / 钉点|节点 RMS|节点 P95|节点峰值|峰值帧|
|---|---:|---:|---:|---:|---:|---:|
|7|21|114 / 130 / 22|0.117479|0.285668|0.629003|55|
|8|24|762 / 962 / 64|0.041405|0.083631|0.439320|45|

在 0、15、30、60、90 帧使用相同机位比较两种后端。下表分别列各视图的峰值轮廓差与峰值色差，分母均为两图前景的并集。

|角色|视图|峰值轮廓差（帧）|峰值色差（帧）|
|---|---|---:|---:|
|7|正面全身|0.000%（0）|0.028%（30）|
|7|仅该材质|13.895%（60）|26.883%（60）|
|7|含整角色遮挡的材质机位|0.000%（0）|0.065%（15）|
|8|正面全身|0.003%（60）|0.133%（60）|
|8|仅该材质|7.194%（90）|15.799%（60）|
|8|含整角色遮挡的材质机位|0.065%（30）|0.353%（30）|

## 确定性与回收

两个独立进程分别写出 27,840 字节的节点 ID、位置及法线轨迹，文件逐字节相同。SHA-256 为 `cad1be193d8c5e3b16cdf24a40b5f11c269d84514b56baee59e9bbb811dab771`。布料和绳索各跑 3,600 个固定步，托管末帧节点平均高度约 0.020000，Bullet 约 0.020679。

另一个独立进程连续创建并释放 100 个世界，每十轮执行完整 GC，100 个弱引用全部释放。11 个采样点的进程句柄范围 265–265，回收后托管堆首尾 11,428,768 → 11,429,968 字节，含测试自身保存的弱引用和日志。

## 可复现的公开回归

下列命令在锁定还原、Release 构建后分别运行。各过滤器之间有重叠。

```powershell
dotnet test tests/Mda.Integration.Tests/Mda.Integration.Tests.csproj -c Release --no-build --no-restore --filter 'Category!=Gpu&(FullyQualifiedName~SoftBody|FullyQualifiedName~SoftBodies|FullyQualifiedName~SoftWorld|FullyQualifiedName~ManagedSoft)'
dotnet test tests/Yukiori.Application.Tests/Yukiori.Application.Tests.csproj -c Release --no-build --no-restore --filter 'Category!=Gpu&FullyQualifiedName~Soft'
dotnet test tests/Mda.Integration.Tests/Mda.Integration.Tests.csproj -c Release --no-build --no-restore --filter 'Category!=Gpu&FullyQualifiedName~Coupled'
dotnet test tests/Yukiori.Application.Tests/Yukiori.Application.Tests.csproj -c Release --no-build --no-restore --filter 'Category!=Gpu&(FullyQualifiedName~Coupled|FullyQualifiedName~SharedSoftBody)'
```

|顺序|通过|失败|跳过|
|---|---:|---:|---:|
|1|80|0|0|
|2|137|0|0|
|3|100|0|0|
|4|52|0|0|

主测试程序集增加生命周期 8 项、组件间表面 7 项、边界 41 项、力学 17 项。初次集成的半强度体积夹具观测到 0.0753666 的误差，修正 VC 到顺应度的映射后，原精度断言通过。
