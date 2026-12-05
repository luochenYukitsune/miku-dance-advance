# BepuMmd 全物理默认后端验收

新工程已默认使用 BepuMmd，纯刚体、独立软体、双向软体和离线导出可在移除全部 Bullet 库的进程中完成。历史项目按文件中的选择回放。四档稳态性能在刚体阶段通过；最终冻结版性能复测因机器负载未取得样本。

## 哪些工程会改变

新建动画工程使用格式 v10。文件保存 `settings.physics.backend = 0` 和 `defaultRigidBackend = 3`。下次打开时，即使宿主默认策略更新，仍能找到创作时的求解器。编辑器在「文件 → 工程物理引擎」显示继承的具体后端，切换后可以撤销。

|输入或操作|有效行为|
|---|---|
|静态场景布局、v2–v9 工程继承默认|打开时固定 Bullet；用带工程设置的入口保存成 v10 后记录值 1|
|旧工程显式选择 1 / 2 / 3|依次保留 Bullet、早期 Bepu、BepuMmd|
|新工程继承默认、显式 BepuMmd|刚体、独立软体、双向耦合全部由托管实现负责|
|显式 Bullet 或历史固定值 1|刚体及双向耦合使用 Bullet 刚体所有者；独立软体使用 Bullet 软体所有者|
|早期 Bepu|刚体按历史实现运行，独立软体使用 Bullet，请求双向耦合产生本地化能力诊断|
|PMA、PMC、跨渲染引擎转换|以项目内部版本校验清单；两种格式保留同一有效后端|
|Plugin API 2 只改分辨率、重复设置继承默认|保留项目原来记录的具体后端。显式选择后再切回继承，记录当前新工程默认；Undo/Redo 恢复整份设置|
|PMM|导入按原版 Bullet 解释。导出预检识别有效后端；需要原版物理的工程可以从菜单切到 Bullet 后再预检|

v10 要求继承设置带有已知的具体后端；显式选项必须省略该字段。读取先校验字段是否出现、是否重复、枚举值与版本是否一致，再预取依赖、解析模型和构造物理世界。无设置的底层历史保存 API 仍按原格式写入，产品新建与带设置的保存使用 v10。

## 四档严格串行 A/B/B/A

阶段一在加入软体前取得四档正式实测，吞吐、姿态 P50/P95、整帧 P50/P95 共 20/20 项达标。下列耗时、分配与吞吐均来自阶段一的 16 个正式槽。

每档的同一产品按 Bullet、BepuMmd、BepuMmd、Bullet 顺序启动四个独立进程。每槽预热 120 帧、测 180 帧（720 个固定子步）和 5 次跳帧。下表为两槽等权均值，毫秒列按 Bullet → BepuMmd 排列。接受首个通过预注册 CPU/GPU 背景负载条件的完整组。

|角色（刚体数）|FPS|阶段一吞吐比|冻结版追加计时|姿态 P50|姿态 P95|整帧 P50|整帧 P95|整帧 P95 降幅|
|---|---:|---:|---:|---:|---:|---:|---:|---:|
|标准单人（324）|190.29 → 235.13|1.2356×|未取得样本|4.768 → 3.714|5.884 → 5.538|5.064 → 4.037|6.512 → 5.960|8.5%|
|高密单人（604）|82.85 → 160.38|1.9358×|未取得样本|11.328 → 5.858|14.757 → 7.907|11.671 → 6.198|15.142 → 8.351|44.8%|
|三人（972）|61.31 → 90.59|1.4776×|未取得样本|15.492 → 10.189|18.746 → 13.449|16.044 → 10.665|19.381 → 14.061|27.4%|
|五人（1,620）|36.00 → 59.95|1.6653×|未取得样本|27.109 → 16.082|31.391 → 19.597|27.685 → 16.683|32.034 → 20.193|37.0%|

### 固定步、同步、跳帧和内存

|角色|步进均值|步进 P50|步进 P95|共享同步 P50|共享同步 P95|跳帧 P50|跳帧 P95|托管分配 B/帧|Gen0/1/2|
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
|标准单人（324）|0.973 → 0.686|0.932 → 0.643|1.176 → 1.008|4.278 → 3.143|5.270 → 4.692|127.672 → 96.407|141.548 → 110.300|593566 → 593913|6/0/0 → 6/0/0|
|高密单人（604）|2.459 → 1.021|2.299 → 1.018|3.712 → 1.456|10.677 → 5.226|13.950 → 7.093|298.784 → 161.135|332.621 → 166.644|871374 → 872154|10.5/9/0.5 → 11/10.5/1|
|三人（972）|3.182 → 1.886|3.012 → 1.827|4.409 → 3.096|14.527 → 9.160|17.553 → 12.243|307.256 → 252.500|323.097 → 271.003|1771730 → 1772264|22/22/0 → 22/22/0|
|五人（1,620）|5.542 → 2.875|5.266 → 2.878|7.639 → 3.949|25.696 → 14.680|29.610 → 17.724|549.307 → 398.766|590.325 → 429.090|2936617 → 2936529|37/37/0 → 36/36/0|

### 十六个原始采样槽

启动至首帧包含模型和渲染初始化。下表列出每槽稳态姿态最大值，可与 P95 区分。

|角色|槽|FPS|姿态 P50|姿态 P95|姿态 Max|整帧 P50|整帧 P95|跳帧 P95|启动至首帧|
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
|标准单人（324）|1-A1|186.903|4.806|5.820|8.353|5.119|6.736|144.921|1713.451|
|标准单人（324）|1-B1|232.680|3.981|4.803|7.786|4.274|5.200|110.958|2206.843|
|标准单人（324）|1-B2|237.573|3.447|6.274|9.853|3.800|6.719|109.641|2204.087|
|标准单人（324）|1-A2|193.671|4.730|5.949|7.410|5.008|6.288|138.176|1595.585|
|高密单人（604）|6-A1|82.658|11.447|14.376|19.013|11.792|14.721|332.277|1665.941|
|高密单人（604）|6-B1|154.684|5.903|8.095|9.978|6.270|8.609|178.813|2185.374|
|高密单人（604）|6-B2|166.082|5.814|7.718|9.117|6.126|8.094|154.474|2000.788|
|高密单人（604）|6-A2|83.042|11.210|15.138|20.283|11.550|15.562|332.966|1685.994|
|三人（972）|3-A1|60.103|15.883|19.491|21.602|16.449|20.267|323.803|2179.145|
|三人（972）|3-B1|91.747|10.079|13.471|15.033|10.509|14.055|278.107|2601.457|
|三人（972）|3-B2|89.441|10.298|13.426|15.604|10.822|14.067|263.899|2615.880|
|三人（972）|3-A2|62.516|15.101|18.002|19.386|15.639|18.494|322.390|1997.813|
|五人（1,620）|5-A1|34.858|28.230|32.128|35.574|28.812|32.824|585.583|2228.109|
|五人（1,620）|5-B1|60.275|16.015|19.141|29.144|16.603|19.715|417.206|3073.037|
|五人（1,620）|5-B2|59.629|16.148|20.054|27.956|16.762|20.671|440.974|3072.408|
|五人（1,620）|5-A2|37.145|25.987|30.653|33.188|26.557|31.244|595.066|2259.048|

### 切换默认后的性能证据

最终候选已通过工厂身份、九模型逐字节轨迹、接触和导出复核。2026-12-05 03:11:52 至 04:14:48（UTC+8）另用相同预注册协议复测性能。62 分 56 秒共尝试 57 次预检，记录 789 个四秒窗口。后台进程 CPU 门槛为 0.9 个逻辑核，观察到的最低、中位和最高值为 1.420、1.871、3.463 核，达标窗口为零。一次 Windows GPU 性能计数器中断后已按原协议重试。四档合计运行 0 槽、受理 0 组。归档包含已冻结的产品、每次窗口、注册规则及续跑标记。

阶段一的四档门槛和阶段四的功能验收均有独立证据。最终二进制的四档吞吐、P50/P95 仍待静默环境复测。阶段一从启动到首帧多用约 0.42–0.83 秒，这部分开销与稳态播放分别计量。[阶段一剖析、候选取舍与全部数据](bepu-full-default-rigid.md)

## 软体、刚软耦合与视觉边界

独立软体支持三角网格、绳索、公共质点、钉点、刚体锚点、气动、面积与封闭体积以及球、盒、胶囊碰撞。双向模式在 120 Hz 固定子步交换接触和锚点的线、角冲量。动态 Near、跨角色碰撞、冻结面、位置重定基和释放后的所有者检查均有独立对照。[独立软体报告](bepu-full-default-soft.md) · [双向耦合报告](bepu-full-default-coupled.md)

|验证|结果|
|---|---|
|独立软体确定性、长测|布和绳各 3,600 步；两个进程的 27,840 字节节点轨迹完全一致|
|独立软体回收|100 轮，100/100 弱引用释放。11 次完整 GC 后句柄均为 265；含测试记录的活堆 11,428,768 → 11,429,968 B|
|共享耦合长测|每进程 3,600 播放帧、14,400 固定步，102 次 Seek、25 次回零、32 次添加、30 次移除、4,224 个冻结子步。两进程 8,827,200 字节轨迹相同|
|耦合世界回收|100 轮，400/400 弱引用释放。11 次 GC 后句柄均为 269，含测试记录的活堆 11,562,216 → 11,594,280 B|
|真实网格力学|7、8 号材质动态 Near 最大边长比分别为 1.108、1.520；同条件 Bullet 为 1.132、1.524。冻结面碰撞探针在两后端的最大实体穿深均为 0|
|真实网格画面|独立软体 30 对、耦合 234 对同机位画面；7、8 号 Near 材质局部轮廓差最大 36.35%、14.27%。全身图与材质放大图可分别检查；轮廓差是两种轨迹差异，不直接计为实体穿深|

本地 18 个原始角色是 PMX 2.0，其中 9 个含刚体物理。软体验证在内存中把两件原有三角材质转成 PMX 2.1，并配合公开合成模型。原作者设计的 PMX 2.1 布料权重和动态 Near 场景仍缺少独立样本。对于要复现已出片的项目，保留工程内的 Bullet 选择；两种求解器在无弹簧长发和袖口仍可形成可见的分叉。[刚体轮廓归因](bepu-rigid-round4-accuracy.md)

### 九个含刚体角色的最终回放

每个角色和后端各开两个独立进程，预热 30 帧再采集 90 帧，共 36 个进程、1,236,240 个骨矩阵。18/18 组跨进程逐字节一致，也分别与 PR #52 基线逐字节一致。

另开 18 个进程，在冻结的正式程序集上观察两个求解器实际参与响应的正接触深度。四个阶段共 10,818 子步，648/648 个聚合统计值与上轮相同；带探针的 18 个骨矩阵摘要也与本轮无探针回放相同。下表仅列 360 个播放子步。两端的接触点集合可以不同，按各自正响应点取最近秩 P95。

|角色|点数 Bullet / BepuMmd|P95 Bullet / BepuMmd|峰值 Bullet / BepuMmd|地面峰值 Bullet / BepuMmd|
|---|---:|---:|---:|---:|
|1|10488 / 22581|0.05303 / 0.01237|0.32910 / 0.16553|0.00000 / 0.00000|
|2|109223 / 114093|0.04231 / 0.04035|0.17027 / 0.08861|0.00000 / 0.00000|
|3|0 / 0|0.00000 / 0.00000|0.00000 / 0.00000|0.00000 / 0.00000|
|4|8156 / 19457|0.04622 / 0.00790|0.14056 / 0.03743|0.00000 / 0.00000|
|5|8179 / 19465|0.04618 / 0.00787|0.14702 / 0.03743|0.00000 / 0.00000|
|6|52045 / 119452|0.10744 / 0.05646|0.32530 / 0.12981|0.00000 / 0.00000|
|7|13799 / 32155|0.04035 / 0.02535|0.15237 / 0.14207|0.05114 / 0.01562|
|8|7687 / 17274|0.04307 / 0.01986|0.16201 / 0.07999|0.00000 / 0.00000|
|9|0 / 0|0.00000 / 0.00000|0.00000 / 0.00000|0.00000 / 0.00000|

## 零 Bullet 的应用和离线视频

验证从编辑器 Release 输出复制隔离应用，移除 Bullet 托管程序集、刚体及软体原生 DLL，并去除隔离副本依赖清单中的对应条目。进程启动时记录托管加载、未解析的程序集和原生库请求及进程模块。使用同一个产品工厂验证实际刚体、独立软体与耦合绑定类型。

- 单人刚体、单人独立软体、单人动态 Near、共享独立软体及共享动态 Near 共五种新建工程。五种场景经 v10 PMA 保存、重开、播放和来回跳帧，所有者、骨矩阵和顶点均经校验；上述 Bullet 请求与加载计数均为 0。
- 从源帧 7 开始，各场景分别按 30、60 FPS 离屏导出两次，ffprobe 检出 20 个 HEVC，每次分别解码 12 或 24 帧，共 360 帧。每个文件的各帧都有画面变化；相同配置的两次导出对应帧 SHA-256 完全相同。
- 三个阳性对照检验探针的检出能力。显式 Bullet 在剥离托管程序集时于工厂处报 FileNotFoundException；仅移除原生库时在初始化处报 DllNotFoundException；完整包中可观察到原生库加载和刚体位移。
- 隔离进程另用 7、8 号真实材质各跑独立软体与动态 Near，四组各 360 子步。节点、刚体和骨矩阵分别与阶段二、三的冻结轨迹逐字节一致，两个动态 Near 残差均为 0。

## 最终回归与复现

|组|通过|失败|跳过|总计|
|---|---:|---:|---:|---:|
|主测试全部非 GPU|4923|2|6|4931|
|Application 全部非 GPU|1927|0|0|1927|
|Plugin API 2 相关非 GPU|79|0|0|79|
|GPU 骨蒙皮|6|0|0|6|
|GPU 导出|1|0|0|1|
|工厂、产品工作流、隔离工程（与主测试重合）|46|0|0|46|

主测试两项失败均在调用 Windows CreateSymbolicLink 时返回权限错误。相同恢复用例在冻结的迁移前程序集独立复测，结果为 25 通过、2 失败、0 跳过；此前主线验收也记录了同名两项。未更改 Windows 权限或测试断言。主测试的六项可选素材用例与先前记录相同。[前次逐项基线](bepu-rigid-round4-data.md)

仓内公开的物理剥离脚本另起四个进程，三项缺件对照和五种完整工程用例 8/0/0。脚本只读取已构建的测试目录，将隔离副本写入一个新的目录。手工构造 PMD toon 材质包的三项测试已改为从内层工程读取实际版本，保留原材质解析和错误断言，3/0/0。

单独执行的迁移及 PMM 回归为 323 通过、0 失败、0 跳过，其中 38 个新增参数实例全部发现并通过。三语真实菜单操作 3/0/0，Plugin API 2 工作区事务定向组 7/0/0。各定向组均与全量测试重合。

### 仓库测试命令

在任务工作树的 PowerShell 中按顺序运行。依赖使用锁定模式，原生 Bullet 兼容、DXC、FFmpeg 等测试先决条件及其构建属性见[构建指南](build.md)。所有缓存路径从工作区变量派生。GPU 两组分别等待上组结束。

```powershell
. ../tools/env.ps1
$env:ModernCacheRoot = Join-Path $env:MDA_WORKSPACE '.dev-cache/feat-bepu-full-default'
$env:MMD_DXC_TEST_CACHE = Join-Path $env:ModernCacheRoot 'dxc-test-cache'
$main = 'tests/Mmd.Modern.Tests/Mmd.Modern.Tests.csproj'
$app = 'tests/Mmd.Modern.Application.Tests/Mmd.Modern.Application.Tests.csproj'
$plugin = 'tests/Mmd.Modern.PluginApi2.E2E.Tests/Mmd.Modern.PluginApi2.E2E.Tests.csproj'
foreach ($project in $main,$app,$plugin) {
    dotnet restore $project --locked-mode --configfile NuGet.Config -p:NuGetAudit=false
    dotnet build $project -c Release --no-restore -p:RestoreLockedMode=true -p:NuGetAudit=false
}
dotnet test $main -c Release --no-build --no-restore --filter 'Category!=Gpu'
dotnet test $app -c Release --no-build --no-restore --filter 'Category!=Gpu'
dotnet test $plugin -c Release --no-build --no-restore --filter 'Category!=Gpu&(FullyQualifiedName~Workspace|FullyQualifiedName~Physics|FullyQualifiedName~Persist|FullyQualifiedName~RoundTrip|FullyQualifiedName~Export|FullyQualifiedName~Undo|FullyQualifiedName~Project|FullyQualifiedName~Settings|FullyQualifiedName~Pma|FullyQualifiedName~Pmm|FullyQualifiedName~T4_NonGpuWorkflowScenarios)'
dotnet test $main -c Release --no-build --no-restore --filter 'Category=Gpu&FullyQualifiedName~D3D12GpuSkinningAcceptanceTests'
dotnet test $main -c Release --no-build --no-restore --filter 'Category=Gpu&FullyQualifiedName~EditorExportPaletteGpuIntegrationTests'
dotnet test $main -c Release --no-build --no-restore --filter 'Category!=Gpu&(FullyQualifiedName~ProjectPhysicsRuntime|FullyQualifiedName~BepuProductWorkflow|FullyQualifiedName~ZeroBullet)'
dotnet test $app -c Release --no-build --no-restore --filter 'FullyQualifiedName~ProjectSettingsTests|FullyQualifiedName~SceneAnimationProjectStoreTests|FullyQualifiedName~SceneModelReplacementTests|FullyQualifiedName~ScenePmmControlsRuntimeTests|FullyQualifiedName~ScenePmmReplacementTests|FullyQualifiedName~PmcProjectStoreTests|FullyQualifiedName~PmaPackagePreflightTests|FullyQualifiedName~PmaProjectStoreTests|FullyQualifiedName~PmmBackgroundRoundtripTests|FullyQualifiedName~ScenePmmCameraParentTests|FullyQualifiedName~SceneProjectAccessoryTests|FullyQualifiedName~SceneRenderingStylesTests'
dotnet test $main -c Release --no-build --no-restore --filter 'FullyQualifiedName~EditorPhysicsBackendMenuTests'
dotnet test $plugin -c Release --no-build --no-restore --filter 'FullyQualifiedName~T1_F11_WorkspaceSnapshotsAndUndoTests'
$testOutput = Join-Path $env:ModernCacheRoot 'bin/Mmd.Modern.Tests/Release/net10.0'
$evidence = Join-Path $env:ModernCacheRoot 'zero-bullet-repeat'
python -B scripts/verify-zero-bullet.py --test-output $testOutput --out $evidence
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/update-source-index.ps1
python -B scripts/check-localization.py
git diff --check 90b41e0
```

### 本次设备实测复现

以下命令使用保存在任务专属缓存的驱动器、已校验的输入编号和编译快照。换机器时应先部署相同测试资产和工具；公开的求解器及测试夹具在仓库内。正式计时采用首次满足噪声门禁的完整四槽，已接纳的槽位受保护。若需重新采样，选用新的试验标记并保留本轮原始记录。

```powershell
. (Join-Path $env:ModernCacheRoot 'session.ps1')
$py = Join-Path $env:MDA_WORKSPACE '.tools/pyimg/Scripts/python.exe'
$gate = Join-Path $env:ModernCacheRoot 'stage4-proof/run.ps1'
& $gate -Action prepare -Tag stage4final
& $gate -Action replay -Tag stage4final
& $gate -Action timing -Tag stage4final
$contact = Join-Path $env:ModernCacheRoot 'final-contacts'
& $py -B (Join-Path $contact 'run.py') 7
& $py -B (Join-Path $contact 'run.py') 1 2 3 4 5 6 8 9
& $py -B (Join-Path $contact 'summarize.py')
$zero = Join-Path $env:ModernCacheRoot 'zero-bullet-proof'
$tag = 'stage4-repeat'
$product = Join-Path $env:ModernCacheRoot 'bin/Mmd.Modern.App/Release/net10.0'
& $py -B (Join-Path $zero 'proof.py') prepare $tag --product $product --entry Mmd.Modern.App
& $py -B (Join-Path $zero 'proof.py') cpu $tag
& $py -B (Join-Path $zero 'proof.py') export $tag
& $py -B (Join-Path $zero 'real-mesh.py') $tag
& $py -B (Join-Path $env:ModernCacheRoot 'hygiene.py')
```

基准构建通过独立缓存中的临时 MSBuild targets 完成。原始模型、材质、视频、单点轨迹、对照图和机器路径均留在本地。


## 交付审计

基线为 PR #52 合入后的 `90b41e0`，工作分支为 `feat/bepu-full-default`。三语各 2,174 个键、884 处界面引用，缺失和错误均为 0。源码索引摘要逐项复算，`git diff --check`、既有文件 BOM/换行、依赖锁文件、二进制、版权素材及私有路径均已核查。四个阶段使用独立本地提交，仓库外保存可复核的完整原始数据、截图和导出逐帧摘要。
