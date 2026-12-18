# Third-party notices

MDA's original contributions use MPL-2.0; this does not replace any license below. See [LICENSING.md](LICENSING.md) and [LICENSE](LICENSE). Third-party portions and their copyright notices remain under their original terms.

## Documentation website

GitHub Pages renders the documentation using the [Minimal theme](https://github.com/pages-themes/minimal), which is released under CC0-1.0. Its stylesheet is supplied by GitHub Pages; `docs/_layouts/default.html` adapts the v0.2.0 layout with MDA document navigation and accessibility changes. The original CC0 dedication is retained at `docs/LICENSE-Minimal.txt`. Local reading-style overrides are MDA's original contributions. The website does not redistribute standalone font files.

## HarmonyOS Sans SC (embedded interface fonts)

- Copyright 2021 Huawei Device Co., Ltd. The MDA interface uses HarmonyOS Sans.
- Source: official OpenHarmony `resources` repository at `0d79cad76b37ba0f3ccb1323c83833c78e0860de`, https://github.com/openharmony/resources/tree/0d79cad76b37ba0f3ccb1323c83833c78e0860de .
- Complete, unmodified Regular, Medium and Bold TTF files are embedded under `src/Mda.App/Assets/Fonts`; exact source URLs and SHA256 identities are in `provenance.json` there. No subsetting, conversion or internal renaming is performed.
- The font uses the dedicated HarmonyOS Sans Fonts License Agreement, not MIT or OFL. Complete copyright and terms are retained in `Assets/Fonts/LICENSE_Fonts`, also copied to `licenses/HarmonyOS-Sans/LICENSE_Fonts` in application output and publish.
- The About dialog identifies the font. These fonts are bundled with MDA software and must not be redistributed as a standalone font product.

## D3D9/MME host source foundation (MIT-derived, optional Classic engine)

- Source: https://github.com/jstzwj/MikuDanceStudio at `bfb6297aa63a37770efcd3f7a599de5dd39be12b`; a third-party behavioral reconstruction, not the original MMD/MMEffect authors' source.
- Fixed source, complete MIT notice, per-file provenance and local changes: `compatibility/d3d9-mme-host/manifest.json`, `UPSTREAM.json`, `upstream/LICENSE` and `patches/` in that directory. The MIT grant covers the retained upstream source and its derived portions; local bridge and validation support have separate provenance.
- Extracted original shaders, textures, icons and other `res` payloads are excluded. No original MMD/MMEffect binary or D3DX runtime binary is redistributed by this source foundation.
- The native Classic bridge links this fixed host and supplies its MMD query adapters. Editor preview and export use that bridge only for the selected Classic engine. The optional Classic component has been delivered in the local installer; this public source snapshot contains its source and build support, not the installer or runtime binaries. This does not claim compatibility with every effect or pixel-identical rendering for every original project.
- Original toon images are read from a local MMD directory explicitly selected by the user, and the images actually used are retained in the user's PMC project. They are not covered by the host's MIT license and are not bundled with MDA or the optional component. Their original terms remain applicable.
- `src/Yukiori.Formats/EmmReader.cs` adapts MikuDanceStudio's MIT `EmmFile` metadata parser (`third_party/mmeffect/src/mmeffect/emm_manager.{cpp,h}` at the same pinned commit above) into CPU-only managed C#. Its full MIT license notice is retained at `src/Yukiori.Formats/LICENSE.MikuDanceStudio.txt` and copied alongside `Yukiori.Formats` build and publish outputs (including Modern-only installations).

## DirectX Shader Compiler (DXC)

- [Microsoft DXC v1.8.2505.1](https://github.com/microsoft/DirectXShaderCompiler/releases/tag/v1.8.2505.1), archive and member hashes in `tools/dxc/manifest.json`. Both the executable and in-process compiler are used.
- Keep `LICENSE-LLVM.txt`, `LICENSE-MIT.txt` and `LICENSE-MS.txt` beside `dxc.exe`, `dxcompiler.dll` and `dxil.dll`. The upstream ReleaseNotes maps `d3d12shader.h` to MIT and other files to LICENSE-LLVM. Review the separately included Microsoft terms for the actual distribution. Source copies are in `tools/dxc/licenses/`.

## FFmpeg (separate executable bundled with the installer)

- Official source/documentation: https://ffmpeg.org/ ; license guidance: https://ffmpeg.org/legal.html .
- ViewOutput invokes an explicit executable through its CLI; no FFmpeg source or binary is embedded in the C# source package. External process use does not remove binary redistribution obligations.
- Starting with public release 0.1.29, the installer includes the FFmpeg-Builds Windows x64 GPL build pinned in `tools/ffmpeg/manifest.json`, under `tools/ffmpeg/`. The source repository contains acquisition metadata, not the executables. Archive and executable hashes are verified before packaging.
- Release attachments provide FFmpeg source at `d838f9f9aeb0e09b4d068e2af20a46a12640696f`, all 129 dependency source archives from the same upstream build run, and complete recipes/patches at `c9fe5114060e507409f7ee07edfd82efaf25d767`, with actual build records, licenses and reconstruction instructions. Download both dependency-sources ZIPs and the build-materials ZIP from MDA Releases. Material transport inside the installer remains separate from these external corresponding-source attachments.
- Actual builds containing libx264/libx265 can be GPL; consult the recorded build license before distributing that binary. The nanoem MPL FFmpeg plugin was reviewed for reference and was not copied.

## SMAA (vendored shader and lookup tables)

- Project: https://github.com/iryoku/smaa
- Commit: `71c806a838bdd7d517df19192a20f0c61b3ca29d`
- Copyright (C) 2013 Jorge Jimenez, Jose I. Echevarria, Belen Masia, Fernando Navarro, Diego Gutierrez.
- Full permission notice and disclaimer: [`third_party/smaa/LICENSE.txt`](third_party/smaa/LICENSE.txt).
- Unmodified `SMAA.hlsl`, `Textures/AreaTex.h`, and `Textures/SearchTex.h` retain their original notices and are embedded with the license in the D3D12 assembly.
- Local adaptation: C# D3D12 resource/pipeline host and separate shader entry wrappers; SMAA 1x, High preset, luma edges, no reprojection, gamma-space neighborhood blending for the existing UNorm color path.

## Saba (reference source, MIT)

- Project: https://github.com/benikabocha/saba
- Commit: `29b8efa8b31c8e746f9a88020fb0ad9dcdcf3332`
- License: MIT, Copyright (c) 2016-2017 benikabocha
- Full text: [`third_party/saba/LICENCE.txt`](third_party/saba/LICENCE.txt)
- Local role: C++ sources are reference/oracle, not linked into product binaries; the C# ports below are built into the product.

Any C# file derived from saba must carry:

```
// Ported from saba (https://github.com/benikabocha/saba) @ 29b8efa8b31c8e746f9a88020fb0ad9dcdcf3332, MIT License, Copyright (c) 2016-2017 benikabocha
```

### PMX reader port

The following PMX reader files are ported from saba's `src/Saba/Model/MMD/PMXFile.h`
and `PMXFile.cpp` at the commit above:

- `src/Yukiori.Formats/PmxModel.cs` (PMX 2.0/2.1 data model)
- `src/Yukiori.Formats/PmxReader.cs` (PMX 2.0/2.1 parser)

Local adaptations: System.Numerics types, strict bounds/encoding validation with
field+offset diagnostics, normalized BDEF1/BDEF2/SDEF weights, and a corrected
QDEF weight read (saba reads `m_boneWeights[4]`, outside the declared array).

### VMD reader and bone animation ports

`src/Yukiori.Formats/VmdMotion.cs`, `VmdReader.cs`, and `src/Yukiori.Animation/CharacterAnimator.cs`, `CharacterRig.cs`, `BezierCurve.cs` adapt VMDFile.h/.cpp, VMDAnimation.cpp and PMXModel.cpp at the same pinned MIT commit. A full license copy is also in `src/Yukiori.Animation/LICENSE.Saba.txt`.

Local adaptations: bounded CP932 reader with raw records; format-neutral immutable rigs/curves; System.Numerics row-vector matrices without OpenGL Z conversion; validated BDEF/SDEF and normals. MMD file-import policy (next-endpoint curves, redundant-block decoding, duplicate overwrite and frame-zero seed) is implemented separately from Saba's preceding-key curve policy, based on the recorded original-artifact analysis.

### IK, append transforms and character physics host

`PmxMorphAdapter.cs`, `PmxMaterialMorphAdapter.cs`, the morph weight importer and `MorphPose`/skinning UV path also adapt pinned Saba `PMXModel.cpp`: base UV XY accumulation and separate material multiply/add factors. Local adaptation preserves immutable baselines, project edge scaling and dynamic resource identities. Texture/sphere/toon material factors and additional UV1..4 are diagnosed rather than claimed supported.

`src/Yukiori.Animation/MmdConstraintEvaluator.cs` and the rig metadata adapt Saba's `MMDIkSolver.cpp`, `MMDNode.cpp` and `PMXModel.cpp`: CCD, single-axis/continuous Euler limits, best-pose rollback and before/after-physics deformation stages. C# PMX policy uses the original-artifact angular-step cap and cumulative animated append translation where the pinned Saba behavior differs. The Saba angle policy is retained for native differential tests; arbitrary original-MMD limit/scheduling equivalence is not claimed.

`src/Yukiori.Physics/CharacterPhysicsDefinition.cs` and `CharacterPhysicsSession.cs` adapt the PMX body/joint frames and bone synchronization from Saba's `MMDPhysics.cpp` / `PMXModel.cpp`. Full MIT notice: `src/Yukiori.Physics/LICENSE.Saba.txt`. BepuPhysics 2.4.0 powers the managed rigid-body solver used by new MDA projects. The separate Bullet 2.75 backend uses the original Bullet numerical implementation through the native bridge described below.

`src/Yukiori.Formats/VpdPose.cs`, `VpdReader.cs`, and `VpdWriter.cs` adapt the pinned Saba VPDFile.h/.cpp text layout, with bounded strict CP932/UTF8 handling and validate-before-write semantics. `src/Yukiori.Application/PmxMorphWeights.cs` adapts PMXModel.cpp group traversal: each path is applied in source order, including repeated leaves, without merging material multipliers or bone rotations. These additions do not implement Flip or Impulse morphs.

## Bullet 2.75 compatibility backend (zlib) and nanoem joint mapping (MIT)

- Bullet source archive: https://storage.googleapis.com/google-code-archive-downloads/v2/code.google.com/bullet/bullet-2.75.zip
- Archive SHA256: `fe2e369593b034c00a1245676edd8417a58c8030a94e061220f0c228ca61fe8f`.
- Unmodified core sources and per-file provenance: `third_party/bullet-2.75/UPSTREAM.json`; license: `third_party/bullet-2.75/BulletLicense.txt` (zlib, Copyright (c) 2003-2006 Erwin Coumans).
- `scripts/build-bullet.py` builds the vendored float32 core plus our C ABI wrapper. It excludes the upstream obsolete C API, enables the supported Windows aligned allocator, and never executes upstream build scripts.
- `native/Mmd.Modern.Bullet/mmd_bullet.cpp` adapts PMX joint field mapping from nanoem's MIT component `nanoem/ext/physics_bullet.cc`, commit `30acffaa29f5d2eb9e997d69418f2e4b97b5894f`. No MPL emapp code is used.
- Full Bullet and nanoem licenses in `src/Yukiori.Physics.Bullet/LICENSE.Bullet.txt` and `LICENSE.Nanoem.txt` are copied alongside managed/native build and publish outputs. The C# backend uses our own ABI; Unity scaling and UMT runtime code are not included.
- Both native builds select BulletCollision and BulletDynamics sources. Keep [the additional credits](src/Yukiori.Physics.Bullet/LICENSE.BulletCredits.txt) and [`GIMPACT-LICENSE-ZLIB.TXT`](src/Yukiori.Physics.Bullet/GIMPACT-LICENSE-ZLIB.TXT) beside both libraries, including the Real-Time Collision Detection credit from `btVoronoiSimplexSolver.cpp`, the Vehicle copyright and the GIMPACT attribution. The source headers retain component-specific terms. For GIMPACT (`src/BulletCollision/Gimpact/`), this project formally elects the **zlib/libpng** license option (secondary fallback: BSD-style; LGPL-2.1-or-later is not elected). Although `bullet-2.75.zip` omits the standalone `GIMPACT-LICENSE-*.TXT` files (its root `LICENSE` states ZLib for `Extras/GIMPACT`), the verbatim upstream `GIMPACT-LICENSE-ZLIB.TXT` (SHA-256 `e01817b7ba3e5d2fd4b938d6073c9d630a0f92ffce2f4ee51afcb053cb267130`, verified byte-identical across official SourceForge GIMPACT 0.2/0.3/0.301/0.302/0.33 archives) is archived verbatim at `src/Yukiori.Physics.Bullet/GIMPACT-LICENSE-ZLIB.TXT` and distributed with the Bullet outputs.
- Scope: native rigid-body/contact/joint solver, not a claim that all original MMD world settings, soft bodies, bone schedules, or cross-model physics are reproduced.

## Independent Bullet 2.75 soft-body solver and tinyxfileloader (2026-10-21)

- `native/Mmd.Modern.Bullet.SoftBody/upstream/BulletSoftBody/` retains 18 unmodified files from the same pinned Bullet 2.75 archive above; exact provenance/hashes and zlib notice are in that directory's `UPSTREAM.json` and `LICENSE.Bullet.txt`.
- `scripts/build-bullet-soft.py` builds a separate ABI/library, preserving the verified rigid library. A documented cache-only value-initialization compatibility patch and legacy narrowing flag permit compilation of the old templates with modern Clang. The vendored solver bytes remain unchanged.
- The new PMX material/node mapping references nanoem's MIT `nanoem/ext/physics_bullet.cc` at the pinned commit above. Full MIT notice is retained in the native soft-body directory and Bullet managed project's `LICENSE.Nanoem.txt`. The independent solver does not provide reverse rigid impulse coupling or near-anchor equivalence.
- `src/Yukiori.Formats/XTextReader.cs` adapts text .x mesh/frame/material parsing from Saba's actual `external/tinyxfileloader/include/tinyxfileloader.h` at the pinned Saba commit. MIT License, Copyright (c) 2016-2017 benikabocha. Full notice: `src/Yukiori.Formats/LICENSE.TinyXFileLoader.txt`, retained in build/publish output. Local coordinates remain left-handed; Saba's OpenGL conversion is not copied. Later binary/MSZIP and triangulation additions are described below.

## Bounded X binary/MSZIP and topology (2026-10-21)

- SharpZipLib 1.4.2 is directly reused for raw DEFLATE completion and input-boundary validation; MIT License, Copyright (c) 2000-2018 SharpZipLib Contributors. Full upstream bytes: `src/Yukiori.Formats/LICENSE.SharpZipLib.txt`, SHA256 `d7fbbc16f871bf24fa5624c7eaf945054b778985f32676dcacba41fddca61133`, retained alongside build/publish outputs. NuGet identity/content hashes are locked in the affected `packages.lock.json` files.
- Source: https://github.com/icsharpcode/SharpZipLib/tree/v1.4.2 . `XMszipReader` adds bounded X framing/history management and uses .NET DeflateStream to verify short-history distances. It does not contain a newly written DEFLATE implementation.
- Assimp v5.4.3 `XFileParser.cpp` and `TriangulateProcess.cpp` (BSD-3-Clause) and Microsoft X/MS-MCI documentation were inspected as format/algorithm references; the C# token reader and planar triangulator are independently written. No Assimp or Wine implementation is included in the product. Actual Assimp test cubes remain stage-only verification inputs with their upstream license; complete cubes contain skinning and remain explicitly outside the static-accessory reader scope.

## babylon-mmd PMX rotation limits (MIT)

- Project: https://github.com/noname0310/babylon-mmd
- Commit: `ccb750db2998ed1067017eaf67f3fc987cfba6f8`
- MIT License, Copyright (c) 2024 noname. Full notice: [`src/Yukiori.Animation/LICENSE.BabylonMmd.txt`](src/Yukiori.Animation/LICENSE.BabylonMmd.txt), retained in build/publish output.
- `src/Yukiori.Animation/MmdIkRotationLimits.cs` adapts the Euler-order, singularity and early-iteration reflection structure from `src/Runtime/ikSolver.ts`, which itself credits Saba. Original-build constants and row-matrix composition are calibrated separately against retained artifact evidence. No TypeScript, WebAssembly or Babylon runtime dependency is introduced; this is a scoped PMX multi-axis limit helper, not complete original-MMD IK or scheduling equivalence.

## nanoem PMM document component (MIT)

- Project: https://github.com/hkrn/nanoem
- Commit: `30acffaa29f5d2eb9e997d69418f2e4b97b5894f`
- The **nanoem component** is MIT/X11; the separate emapp and platform applications use MPL. This project ports the MIT document component only.
- Full notices: [`third_party/nanoem-pmm/LICENSE.MIT`](third_party/nanoem-pmm/LICENSE.MIT), component boundaries: [`LICENSE.md`](third_party/nanoem-pmm/LICENSE.md).
- Verbatim upstream `LICENSE.MPL` from the same pinned commit `30acffaa29f5d2eb9e997d69418f2e4b97b5894f` (SHA-256 `c76f740d1521b9bed9ca7a04ad526c310493c62621b1341d623b431736533b30`) is archived at [`third_party/nanoem-pmm/LICENSE.MPL`](third_party/nanoem-pmm/LICENSE.MPL) solely so the relative link on line 4 of `third_party/nanoem-pmm/LICENSE.md` resolves offline; this project ports the MIT document component only and does not incorporate or distribute `emapp` or platform application components. The upstream project-level `LICENSE.MIT` (`2015-2021`) and C/H file headers (`2015-2023`) are retained verbatim with their separate copyright years.
- `src/Yukiori.Formats/PmmDocument.cs`, `PmmReader.cs`, `PmmWriter.cs` and the PMM link/interpolation adapter adapt `nanoem/ext/document.c`, `document.h`, `document_p.h` into managed C#. No native nanoem library is required by the application.
- In `src/Yukiori.Application`, `MotionEditing/PmmTrackEditorRecords.cs`, `PmmEditedMotionExporter.cs`, `PmmSceneMotionExporter.cs` and `PmmSceneTracks.cs` reference PMM record layout, links, interpolation or scene fields.
- The linked project MIT text carries the 2015-2021 notice. The shared header below is from `nanoem_ext_document.c`, `nanoem_ext_document.h` and `nanoem_ext_document_p.h` under `third_party/nanoem-pmm/`.

```c
/*
   Copyright (c) 2015-2023 hkrn All rights reserved

   This file is part of nanoem component and it's licensed under MIT license. see LICENSE.md for more details.
 */
```

- Local adaptations: bounded reads with field/offset errors, preserved ANSI raw bytes, per-reference CP936/CP932 resolution, sparse object-ID link validation, atomic project preparation and existing C# animation/renderer integration. Native nanoem's dense-index name getter is not used to resolve track ownership.
- Unmodified pinned C source is archived in `third_party/nanoem-pmm/`; it was compiled only for an independent historical local test oracle (previously recorded under `artifacts/stage-20261019-pmm/oracle/`, outside this public source repository and not distributed with MDA). Its results validate file parsing, not all original MMD runtime behavior.
- `PmmSceneTracks.cs` also adapts Saba's pinned `MMDCamera.cpp` / `VMDCameraAnimation.cpp` camera convention; Saba's MIT notice above applies.

## .NET / Avalonia / BepuPhysics / Vortice

The one- through four-point convex contact kernels in
`src/Yukiori.Physics.Bepu/PmxContactProcessor.cs` adapt BEPUphysics 2.4.0
contact equations by caching substep geometry. The ball socket processor in
`src/Yukiori.Physics.Bepu/CachedBallSocket.cs` adapts the same release's
`BallSocketFunctions.Solve` to reuse its constraint projection. Both adapted files
carry prominent Apache-2.0 §4(b) modification notices in their file headers. Both
NuGet packages `BepuPhysics` 2.4.0 and `BepuUtilities` 2.4.0 originate from
`bepu/bepuphysics2` tag `v2.4.0` (`9beac0122935a1d292dc0b5f81f58f59c4e36ffe`),
copyright Bepu Entertainment LLC, licensed under the Apache License, Version 2.0,
and share the single full license text distributed in `src/Yukiori.Physics.Bepu/LICENSE.Bepu.txt`
(EOL-normalized byte-identical to upstream `LICENSE.md`, which ends after §9 without
an appendix). Upstream `v2.4.0` (630 files) contains no `NOTICE` file (Apache-2.0 §4(d)).
[Upstream source and license](https://github.com/bepu/bepuphysics2/tree/v2.4.0)

### Unified rigid/soft capability and native PMA projects (2026-10-21)

The optional coupled owner compiles the same retained Bullet 2.75 core and soft
sources into one library; managed/native ABI boundaries expose owned bindings,
not Bullet object pointers. Standalone soft worlds remain available. Project
adapters add suspended-body contact scheduling and a geometric normal for the
upstream undefined coincident soft/soft contact; no Bullet vendored bytes change.

Both native build scripts compile an explicitly marked cache copy of the contact
solver with binary32 positional-error evaluation ordered as
`(-1/timestep)*(penetration*erp)`. Retained original-artifact assembly and bounded
solver observations establish this arithmetic order. Build manifests record
original/generated sources, header identities and exact compiled input hashes.
This is an intentional semantic adjustment, not merely compiler compatibility.

PMA directly uses the .NET MIT-licensed `System.IO.Compression.ZipArchive` runtime
API. OpenTimelineIO OTIOZ (Apache-2.0), glTF extension documentation, and Krita
format documentation were inspected for packaging/versioning design only; no
OTIO, glTF, or Krita implementation is copied or added as a dependency. Current
PMA package contracts and limits are implemented in
`src/Yukiori.Application/Formats/PmaContracts.cs` and
`src/Yukiori.Application/Formats/PmaProjectStore.cs`.

NuGet packages retain their own licenses; exact resolved versions and content
hashes are pinned in the repository `packages.lock.json` files (notably
`src/Mda.App/packages.lock.json`; historical local audit snapshots such as
`artifacts/dependency-audit.json` are outside this public source repository).
For runtime NuGet packages whose `.nupkg` archives omit embedded license texts
(`Avalonia` 11.3.22, `Avalonia` 11.0.5, `Material.Icons.Avalonia` 2.0.1,
`Material.Icons` 2.0.3, `MicroCom.Runtime` 0.11.0, `SharpGen.Runtime` /
`SharpGen.Runtime.COM` 2.0.0-beta.13, `System.Reactive` 6.0.0 including
`AUTHORS.txt`, `Tmds.DBus.Protocol` 0.21.3 `COPYING`, `Vortice.Windows` 2.3.0,
and `Vortice.Mathematics` 1.4.25), verbatim upstream license and notice originals
are archived under [`third_party/nuget-notices/`](third_party/nuget-notices/manifest.json)
(with pinned upstream anchors and SHA-256 digests in
`third_party/nuget-notices/manifest.json`) and staged to
`licenses/NuGet-upstream/` in packaged editor distributions.

- **Public SDK D3D12 runtime dependencies (`Yukiori.Rendering.D3D12`)**: `SharpGen.Runtime` / `SharpGen.Runtime.COM` 2.0.0-beta.13 (MIT, `SharpGenTools/SharpGenTools` tag `v2.0.0-beta.13`, commit `461a942deb05c6f82489d11eccfb3c05b2d85def`: [`third_party/nuget-notices/UP-10/LICENSE.txt`](third_party/nuget-notices/UP-10/LICENSE.txt)), `Vortice.Direct3D12` / `Vortice.D3DCompiler` / `Vortice.DirectX` / `Vortice.DXGI` 2.3.0 (MIT, `amerkoleci/Vortice.Windows`, commit `ce24a30b0198edeea5a1e1f7ef7ef0e4b6e9fe62`: [`third_party/nuget-notices/UP-13/LICENSE`](third_party/nuget-notices/UP-13/LICENSE)), and `Vortice.Mathematics` 1.4.25 (MIT, `amerkoleci/Vortice.Mathematics`, commit `d5728c1c41b854cb75814005f16e9078c09a91d3`: [`third_party/nuget-notices/UP-14/LICENSE`](third_party/nuget-notices/UP-14/LICENSE)) omit embedded license files in their `.nupkg` archives; these verbatim upstream originals are bundled into `Yukiori.Rendering.D3D12` SDK packages and automatically staged under `Licenses/Yukiori/` alongside build and publish outputs.
- **`Material.Icons` 2.0.3 icon dataset attribution**: `Material.Icons` 2.0.3 (`SKProCH/Material.Icons`, commit `29bbaca9f1dce672c15d13fa63b5ecaa3051a944`, MIT wrapper at `third_party/nuget-notices/UP-06/LICENSE`) embeds 7,334 SVG path strings fetched on `2023-05-14T00:50:17Z` from Pictogrammers Material Design Icons (`Templarian/MaterialDesign-SVG`, strictly bounded between tags `v7.2.96` and `v7.3.67`, 0 root `NOTICE` files). Those icons are governed by the **Pictogrammers Free License** (Icons & Fonts: Apache-2.0; Code: MIT), archived verbatim at `third_party/nuget-notices/UP-06/LICENSE.MaterialDesignIcons` and staged under `licenses/NuGet-upstream/UP-06/LICENSE.MaterialDesignIcons`.

## AMD FidelityFX FSR1 spatial fallback (2026-10-22)

- Upstream: https://github.com/GPUOpen-Effects/FidelityFX-FSR , commit `a21ffb8f6c13233ba336352bdff293894c706575`.
- `third_party/fsr1/ffx_a.h` and `ffx_fsr1.h` are unchanged official FP32 shader headers; MIT, Copyright (c) 2021 Advanced Micro Devices, Inc. Full notice retained in [`third_party/fsr1/LICENSE.txt`](third_party/fsr1/LICENSE.txt), embedded and copied with the D3D12 assembly. Upstream commit and provenance notes are recorded in `third_party/fsr1/UPSTREAM.md` (and optional vendor runtime manifests in `tools/upscaling/manifest.json` and `third_party/*-api/UPSTREAM.json`).
- The independent C#/HLSL wrapper provides EASU and optional RCAS; this is FSR1 spatial fallback, not FSR3/4 temporal reconstruction.
- Newer SDK signed loader/upscaler DLLs are currently an explicit external cache installation for capability/dispatch verification, not vendored FSR1 headers or an unconditional application dependency. Their component-specific terms and provenance are recorded in the current runtime stage; no blanket MIT claim applies to all vendor SDK components.

## AMD FidelityFX current API layouts (2026-10-22)

The optional D3D12 runtime probe/temporal pass uses the public C API field layouts from FidelityFX SDK commit `60f4ea81909200d8542eca14dccb2628b763a9a3` (`ffx_api.h`, `ffx_api_types.h`, `ffx_api_dx12.h`, `ffx_upscale.h`). These headers carry AMD's MIT notice, Copyright (C) 2026 Advanced Micro Devices, Inc. The complete upstream component license document is retained unchanged at [`third_party/fsr-api/LICENSE.md`](third_party/fsr-api/LICENSE.md) and copied alongside build/publish outputs as `LICENSE.FidelityFXApi.md`; the companion upstream third-party notice from the same commit is retained unchanged at [`third_party/fsr-api/3rdpartynotice.md`](third_party/fsr-api/3rdpartynotice.md) and copied alongside build/publish outputs as `NOTICE.FidelityFXApi.3rdpartynotice.md`; `UPSTREAM.json` records provenance. MDA only references the public C API layout and optionally redistributes the unmodified signed DX12 loader/upscaler DLLs (built upstream with `dxheaders`/`d3dx12.h` and DXC shader precompilation); MDA does not incorporate or distribute AMD's `Cauldron2`/`Samples` frameworks or sample-only dependencies listed in `3rdpartynotice.md` (`vcpkg`, `DX12 Agility SDK`, `Microsoft PIX`, `imgui`, `json`, `stb`, `vectormath`). The signed runtime remains an explicit external installation for this milestone; no FSR4 execution is claimed on RTX2080.


## Optional vendor temporal reconstruction APIs (2026-10-22)

- AMD FidelityFX API: SDK2.3 loader and actual FSR provider3.1.5 on the tested RTX2080. Existing complete license, third-party notice and provenance remain in `third_party/fsr-api/`. Optional binary component terms must be checked separately from MIT API headers.
- Intel XeSS: pinned Intel/xess de0fb9c1c510661c571164e1418ceca8101dab69, bundle3.0.2; actual xessGetVersion2.0.2. Independently authored C# ABI and motion-format conversion, no Intel reconstruction implementation source copied. Full Intel Simplified Software License in [`third_party/xess-api/LICENSE.txt`](third_party/xess-api/LICENSE.txt), companion upstream third-party programs notice in [`third_party/xess-api/third-party-programs.txt`](third_party/xess-api/third-party-programs.txt) (fulfilling `LICENSE.txt` §Third party software, as the pinned upstream commit ships `third-party-programs.txt` rather than `third-party-software.txt`), and provenance in `third_party/xess-api/UPSTREAM.json`; both notice texts are retained unchanged in build/publish (`LICENSE.XeSS.txt` and `NOTICE.XeSS.third-party-programs.txt`). In accordance with Intel's no-reverse-engineering terms, closed-source `libxess.dll` redistributions preserve the full upstream notice covering potential runtime-embedded libraries (including `Zstandard` BSD-3-Clause, `DirectX-Headers`, `dxil-spirv`, `RapidJSON`, `Zlib`, `DXVK`, `{fmt}`), while MDA does not incorporate or distribute Intel's official samples or sample assets (`CLI11`, `OpenEXR`, `Blouberg Sunrise HDRI`, `DirectX-Graphics-Samples`, `Vulkan (samples)`, `Droid Sans`). Runtime DLL explicitly installed externally.

## MikkTSpace (optional native tangent generator)

- Official source: https://github.com/mmikk/MikkTSpace at `3e895b49d05ea07e4c2133156cfa94369e19e409`.
- Copyright (C) 2011 Morten S. Mikkelsen. Permissive license and disclaimer retained in [`native/Mmd.Modern.Mikktspace/LICENSE.MikkTSpace.txt`](native/Mmd.Modern.Mikktspace/LICENSE.MikkTSpace.txt).
- Unmodified upstream C/H hashes and origin are pinned in `native/Mmd.Modern.Mikktspace/UPSTREAM.json`. The independently authored C ABI bridge is clearly separate.
- Used only by explicitly selected current-pose packed-normal MatCap materials; no replacement tangent solver is silently substituted. The ordinary MMD path does not load it. Build/install directions are in that folder's README.
- Blender's material equations were studied as a reference; no Blender GPL implementation or third-party plugin asset is included in this bridge.

## Formal editor shell (2026-10-24)

- Compact TextBox, ComboBox and Expander templates in `EditorWindow.axaml` and `OutputSettingsWindow.axaml` are adapted from Avalonia 11.3.22 Simple/Fluent control contracts, with local sizing, color and state changes. Source: https://github.com/AvaloniaUI/Avalonia/tree/11.3.22/src/Avalonia.Themes.Simple/Controls . Verbatim upstream `licence.md` and root `NOTICE.md` for Avalonia 11.3.22 (commit `627ae9ef921621e27e7aa58df2796fbadb50af88`) are archived at [`third_party/nuget-notices/UP-08/licence.md`](third_party/nuget-notices/UP-08/licence.md) and [`third_party/nuget-notices/UP-08/NOTICE.md`](third_party/nuget-notices/UP-08/NOTICE.md) and distributed under `licenses/NuGet-upstream/UP-08/`. The Avalonia 11.3.22 upstream MIT notice follows:

The MIT License (MIT)

Copyright (c) AvaloniaUI OÜ
All Rights Reserved

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:
The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.
THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

- `Avalonia.Controls.DataGrid` 11.0.5 and `Avalonia.Themes.Simple` 11.0.5 (pulled transitively by `SukiUI` 5.3.0; source: https://github.com/AvaloniaUI/Avalonia/tree/11.0.5, commit `31bbdb22a3c9020a725181badd944fb21509e5e1`) carry a distinct upstream MIT copyright notice (`Copyright (c) .NET Foundation and Contributors`, different from Avalonia 11.3.22's `Copyright (c) AvaloniaUI OÜ`). The verbatim upstream `licence.md` (SHA-256 `dafb7de77796bf6adf2544f7b27560f41b11b5be4391b2324e5a6fb335888ecd`) is archived at [`third_party/nuget-notices/UP-09/licence.md`](third_party/nuget-notices/UP-09/licence.md) and distributed under `licenses/NuGet-upstream/UP-09/licence.md`.
- **Avalonia upstream `NOTICE.md` attribution**: both Avalonia 11.3.22 and Avalonia 11.0.5 ship a byte-identical 364-line root `NOTICE.md` (SHA-256 `0e1ecea8b94eaacec8ade631994149d678940d05163b21d6f4be3d5dccb0a08d`) recording 13 upstream sub-components — including **MS-PL** (`Silverlight Toolkit`), **Apache-2.0** (`RichTextKit`), **BSD-3-Clause** (`Metsys.Bson`, `EllipticalArc.java`, `Chromium`, `Flutter`), and **MIT** (`WPF`, `SharpDX`, `wayland-protocols`, `Mono`, `Collections.Pooled`, `WinUI`, `Reactive Extensions`). The verbatim `NOTICE.md` is archived at [`third_party/nuget-notices/UP-08/NOTICE.md`](third_party/nuget-notices/UP-08/NOTICE.md), distributed under `licenses/NuGet-upstream/UP-08/NOTICE.md`, and readable in the About dialog.

- SukiUI 5.3.0, MIT, Copyright (c) 2022 kikipoulet. The existing Avalonia 11.3.22 / Skia 2.88 dependency line is retained. Full notice is embedded at `src/Mda.App/Assets/Icons/LICENSE-SukiUI.txt`; package identity and transitive dependencies are in the App lock file. Upstream: https://github.com/kikipoulet/SukiUI . Local dense toolbar templates are authored for this editor.
- Phosphor Regular icon paths, MIT, Copyright (c) 2023 Phosphor Icons, from https://github.com/phosphor-icons/core at `2b75f3ad12b420c9504ef05df8d2564a28f8500e`. Twelve unmodified path geometries are embedded in `Assets/Icons/PhosphorRegular.axaml`, with full notice in `LICENSE-Phosphor.txt` beside it.
- `scripts/extract-brand-alpha.py` is an asset preparation tool using Pillow, NumPy and SciPy, without adding a product runtime dependency. It implements a scoped white-matte recovery equation and SciPy nearest-feature transform. GIMP Color to Alpha documentation informed the approach; no GEGL implementation is copied. The user-supplied brand reference remains unchanged, and the generated transparent image is separate.
- The frontend-design and Impeccable skills are installed in the user's tool environment, with their own license and provenance records. They and the Impeccable engine are not bundled with MDA.

## Editor TGA and DDS texture decoding (2026-10-25)

- Pfim 0.11.4, MIT, Copyright (c) 2016 Nick Babcock. Pinned package and upstream source: https://github.com/nickbabcock/Pfim/tree/v0.11.4 . The complete upstream notice is retained at `src/Mda.App/LICENSE.Pfim.txt` and copied to build/publish output. No upstream decoder source is copied or modified.
- The editor's adapter validates two-dimensional LDR inputs, normalizes TGA orientation and converts Pfim BGR/BGRA rows to the existing RGBA8 scene contract. PNG/JPEG/BMP continue through the existing Skia codec. Original textures remain read-only.

## Microsoft Visual C++ Runtime for optional upscalers (2026-10-25)

- `scripts/stage-editor-crt.ps1` stages the unchanged x64 `MSVCP140.dll`, `VCRUNTIME140.dll` and `VCRUNTIME140_1.dll` from Microsoft's official `Microsoft.VC.14.51.CRT.Redist.X64.base.vsix`, SHA256 `24a1c8dba0376d9b008ac2ba430d13c06664fc6f163511fd7866485030e289af`. The exact archive entries are under `Contents/VC/Redist/MSVC/14.51.36231/x64/Microsoft.VC145.CRT/`; the script records the actual common DLL file version, hashes and valid Microsoft Corporation signatures, and requires a runtime version at least `14.44.35229.0` for the current native build tools. No DLL is copied from a Windows system directory.
- Official archive: https://download.visualstudio.microsoft.com/download/pr/3984a6ef-2ffc-4c07-962e-bf9e9b862819/24a1c8dba0376d9b008ac2ba430d13c06664fc6f163511fd7866485030e289af/Microsoft.VC.14.51.CRT.Redist.X64.base.vsix . These are Microsoft redistributable binaries, **not permissively licensed open-source components**. The applicable proprietary Microsoft Visual C++ v14 Runtime 2026 license is retained unchanged from https://visualstudio.microsoft.com/wp-content/uploads/2026/07/Visual-C-V14-License-Redistributable_and_Runtime_ENU-2-1.docx ; the official terms page is https://visualstudio.microsoft.com/license-terms/vs2026-ga-visualcpp-v14-redist-runtime/ . Those runtime terms permit installation and use of any number of copies; third-party redistribution additionally requires the applicable Visual Studio developer redistribution rights and conditions in https://learn.microsoft.com/visualstudio/releases/2026/redistribution . Local installation/use and third-party redistribution are distinct permissions.
- Identical copies are placed beside the optional vendor DLLs in `tools/upscaling/fsr/` and `tools/upscaling/xess/`, matching the native loader's DLL-directory dependency search. The original license document and per-file source/signature/SHA256 provenance accompany them in `tools/upscaling/licenses/vc-runtime/`. The script downloads nothing and refuses to replace existing destination files.

## Unicode CP932 mapping
Microsoft CP932 duplicate byte mappings from the Unicode mapping archive are embedded in Yukiori.Formats under Unicode License V3. See src/Yukiori.Formats/Resources/README.md and LICENSE.unicode.txt.
## Experimental D3D9 session bridge

`native/Mmd.Modern.D3D9.Compatibility` contains the project-authored C ABI, frozen-packet parsers, embedded ordinary-surface shader and session lifecycle. It links the fixed host in `compatibility/d3d9-mme-host`; that component's upstream MIT notice and ALTERED provenance remain applicable to its source. The bridge does not contain extracted original MMD/MMEffect resources. Component origins, source hashes and finite capabilities are recorded in its `UPSTREAM.json` and `manifest.json`.

The native DLL imports D3DX9_43. Optional Classic staging accepts only the unchanged, hash-pinned Windows x64 files from Microsoft.DXSDK.D3DX 9.29.952.8, together with its full LICENSE.txt, NOTICE.md, README.md and package identity. These proprietary Microsoft redistributables are not relicensed under MIT or the project's license. The installer requires acceptance of those terms when Classic is selected. No runtime binary is committed in this source tree; successful staging alone does not establish product or installation acceptance.

## Khronos PBR Neutral tone mapping specification (Apache-2.0)

- Modern V2's `PbrNeutral` tone-mapping mode in `src/Yukiori.Rendering.D3D12/Shaders/ModernV2/PostToneMap.hlsl` (lines 63-84) independently implements the published Khronos PBR Neutral mathematical curve specification (https://github.com/KhronosGroup/ToneMapping, Apache-2.0) in clean-room HLSL with local non-negative/division guards without copying upstream shader files; the shader comment aligns with this notice.
