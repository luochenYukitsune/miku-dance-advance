// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Mda.App;
using Yukiori.Animation;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class CreatorWorkflowAcceptanceTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void SyntheticCorpusGeometryVmdAndGalleryIndexContractsHold()
    {
        string root = CreateTempDirectory("mda-creator-contract-");
        try
        {
            var corpus = SyntheticCreatorCorpus.MaterializeCorpus(Path.Combine(root, "assets"));
            PmxModel leadDisk = PmxReader.Read(corpus.LeadPmxPath);
            PmxModel partnerDisk = PmxReader.Read(corpus.PartnerPmxPath);
            PmxModel stageDisk = PmxReader.Read(corpus.StagePmxPath);

            // [B1] Every triangle on characters and stage must have non-degenerate LH CW outward winding
            // consistent with outward vertex normals.
            foreach (PmxModel model in new[] { leadDisk, partnerDisk, stageDisk })
            {
                Assert.NotEmpty(model.Faces);
                foreach (PmxTriangle tri in model.Faces)
                {
                    PmxVertex vA = model.Vertices[tri.A];
                    PmxVertex vB = model.Vertices[tri.B];
                    PmxVertex vC = model.Vertices[tri.C];
                    Vector3 cross = Vector3.Cross(vB.Position - vA.Position, vC.Position - vA.Position);
                    Assert.True(cross.LengthSquared() > 1e-8f, $"Degenerate triangle in {model.Name}.");
                    Vector3 faceNormal = Vector3.Normalize(cross);
                    Vector3 avgVertexNormal = Vector3.Normalize(vA.Normal + vB.Normal + vC.Normal);
                    Assert.True(Vector3.Dot(faceNormal, avgVertexNormal) > 0f,
                        $"Inverted triangle winding in {model.Name}: faceNormal={faceNormal}, avgVertexNormal={avgVertexNormal}.");
                    Assert.True(Vector3.Dot(faceNormal, vA.Normal) > 0f
                        && Vector3.Dot(faceNormal, vB.Normal) > 0f
                        && Vector3.Dot(faceNormal, vC.Normal) > 0f,
                        $"Triangle vertex normal opposes face normal in {model.Name}.");
                }
            }

            // Back hair ribbon binds mid-chain bone 34 (後髪2) and points outward (+Z).
            var backHairVerts = leadDisk.Vertices.Where(v => v.BoneIndices.Contains(34)).ToArray();
            Assert.NotEmpty(backHairVerts);
            Assert.All(backHairVerts, v => Assert.True(v.Normal.Z > 0f, $"Back hair normal should face +Z, got {v.Normal}."));

            // SoftBody pins and rigid-body anchors must not overlap on the same vertex.
            PmxSoftBody laceSoftBody = Assert.Single(leadDisk.SoftBodies);
            Assert.NotEmpty(laceSoftBody.PinVertexIndices);
            Assert.NotEmpty(laceSoftBody.Anchors);
            Assert.Empty(laceSoftBody.Anchors.Select(a => a.VertexIndex).Intersect(laceSoftBody.PinVertexIndices));

            // [B2] Bone interpolation follows MMD 4x16 shifted 64B layout, each keyframe owns an independent array,
            // and VmdSelfShadowKeyframe.Distance uses raw VMD scale S = 0.1 - L / 100000.
            byte[] expectedSmooth64 = PmmMotionAdapter.ConvertBoneInterpolation(
            [
                32, 16, 96, 112,
                32, 16, 96, 112,
                32, 16, 96, 112,
                32, 16, 96, 112,
            ]);
            var expectedCurve = new BezierCurve(32f / 127f, 16f / 127f, 96f / 127f, 112f / 127f);
            var expectedBoneCurves = new BoneCurves(expectedCurve, expectedCurve, expectedCurve, expectedCurve);

            foreach (VmdMotion motion in new[] { corpus.LeadMotion, corpus.PartnerMotion })
            {
                var seenArrays = new HashSet<object>(ReferenceEqualityComparer.Instance);
                foreach (VmdBoneKeyframe key in motion.BoneKeyframes)
                {
                    Assert.True(seenArrays.Add(key.Interpolation), "Bone keyframes must not share a mutable interpolation array.");
                    Assert.Equal(expectedSmooth64, key.Interpolation);
                }
            }

            static VmdMotion ReadVmd(string path) { using var s = File.OpenRead(path); return VmdReader.Read(s); }
            VmdMotion leadRoundtrip = ReadVmd(corpus.LeadVmdPath);
            MotionClip leadClip = MmdBoneMotionAdapter.Convert(leadRoundtrip);
            Assert.NotEmpty(leadClip.Tracks);
            Assert.All(leadClip.Tracks, track => Assert.All(track.Keys, k => Assert.Equal(expectedBoneCurves, k.Curves)));

            var seenCamArrays = new HashSet<object>(ReferenceEqualityComparer.Instance);
            foreach (VmdCameraKeyframe camKey in corpus.SceneMotion.CameraKeyframes)
                Assert.True(seenCamArrays.Add(camKey.Interpolation), "Camera keyframes must not share a mutable interpolation array.");

            VmdMotion sceneRoundtrip = ReadVmd(corpus.SceneCameraLightVmdPath);
            var sceneTracks = new VmdSceneTracks(sceneRoundtrip);
            PmmCameraPose cam0 = sceneTracks.CameraAt(0)!.Value;
            PmmLightPose light0 = sceneTracks.LightAt(0)!.Value;
            foreach (double frame in new[] { 0d, 45d })
            {
                VmdSelfShadowPose shadow = sceneTracks.SelfShadowAt(frame)!.Value;
                Assert.InRange(shadow.Distance, 0.001f, 0.1f);
                var shadowOpts = PmmOriginalSelfShadowAdapter.Create(cam0, light0, shadow, Matrix4x4.Identity);
                Assert.NotNull(shadowOpts);
            }

            // Gallery HTML index hardening: traversal guard, same-dir no-op copy, and rel="noopener noreferrer".
            string galleryOut = Path.Combine(root, "gallery-out");
            string baselineSrc = Path.Combine(root, "gallery-base");
            Directory.CreateDirectory(galleryOut);
            Directory.CreateDirectory(baselineSrc);
            byte[] stubPng = SyntheticCreatorCorpus.CreateProceduralPng(2, 2, (_, _) => (32, 64, 96, 255));
            File.WriteAllBytes(Path.Combine(baselineSrc, "01-main-dark.png"), stubPng);
            File.WriteAllBytes(Path.Combine(galleryOut, "01-main-dark.png"), stubPng);

            Assert.Throws<InvalidOperationException>(() =>
                UiGalleryCaptureTests.WriteGalleryIndexHtml(galleryOut, baselineSrc, "zh-CN", ["../escape"]));
            Assert.Throws<InvalidOperationException>(() =>
                UiGalleryCaptureTests.WriteGalleryIndexHtml(galleryOut, baselineSrc, "zh-CN", ["sub/shot"]));

            UiGalleryCaptureTests.WriteGalleryIndexHtml(galleryOut, baselineSrc, "zh-CN", ["01-main"]);
            string copiedBaselinePng = Path.Combine(galleryOut, "baseline", "01-main-dark.png");
            Assert.True(File.Exists(copiedBaselinePng));
            Assert.Equal(stubPng, File.ReadAllBytes(copiedBaselinePng));
            string html = File.ReadAllText(Path.Combine(galleryOut, "index.html"), Encoding.UTF8);
            Assert.Contains("target=\"_blank\" rel=\"noopener noreferrer\"", html, StringComparison.Ordinal);
            Assert.DoesNotContain("target=\"_blank\">", html, StringComparison.Ordinal);
            Assert.Contains("src=\"01-main-dark.png\"", html, StringComparison.Ordinal);
            Assert.Contains("src=\"baseline/01-main-dark.png\"", html, StringComparison.Ordinal);
            Assert.Contains("src=\"01-main-light.png\"", html, StringComparison.Ordinal);

            // Re-running with baselineDirectory == output/baseline must not throw on self-copy.
            UiGalleryCaptureTests.WriteGalleryIndexHtml(galleryOut, Path.Combine(galleryOut, "baseline"), "zh-CN", ["01-main"]);
            Assert.True(File.Exists(Path.Combine(galleryOut, "baseline", "01-main-dark.png")));
        }
        finally
        {
            SafeDeleteTempDirectory(root, "mda-creator-contract-");
        }
    }

    [Fact]
    public async Task DualCharactersStageWorkflowCoversPhysicsStylesReloadMigrationRecoveryAndExportPlan()
        => await session.Dispatch(async () =>
    {
        string root = CreateTempDirectory("mda-creator-e2e-");
        try
        {
            string sourceDir = Path.Combine(root, "source-assets");
            string migratedDir = Path.Combine(root, "migrated");
            string pluginDir = Path.Combine(root, "plugins");
            string cacheDir = Path.Combine(root, "cache-main");
            string reopenCacheDir = Path.Combine(root, "cache-reopen");
            string recoveryCacheDir = Path.Combine(root, "cache-recovery");
            string recoveryStoreDir = Path.Combine(root, "recovery-store");
            string exportDir = Path.Combine(root, "exports");

            Directory.CreateDirectory(migratedDir);
            Directory.CreateDirectory(exportDir);

            // 1. Materialize deterministic copyright-free corpus & verify PMX 2.1 / VMD roundtrip contracts.
            var corpus = SyntheticCreatorCorpus.MaterializeCorpus(sourceDir);
            PmxModel leadDisk = PmxReader.Read(corpus.LeadPmxPath);
            PmxModel partnerDisk = PmxReader.Read(corpus.PartnerPmxPath);
            PmxModel stageDisk = PmxReader.Read(corpus.StagePmxPath);

            Assert.True(leadDisk.Header.IsVersion21);
            Assert.InRange(leadDisk.Bones.Count, 30, 50);
            Assert.InRange(leadDisk.Materials.Count, 8, 10);
            Assert.Contains(leadDisk.Bones, b => (b.Flags & PmxBoneFlags.Ik) != 0 && b.IkLinks.Count >= 2);
            Assert.Contains(leadDisk.Bones, b => (b.Flags & PmxBoneFlags.AppendRotate) != 0);
            Assert.Contains(leadDisk.Bones, b => (b.Flags & PmxBoneFlags.AppendTranslate) != 0);
            Assert.True(leadDisk.RigidBodies.Count >= 8);
            Assert.True(leadDisk.Joints.Count >= 6);
            Assert.NotEmpty(leadDisk.SoftBodies);
            Assert.True(leadDisk.Morphs.Select(m => m.Type).Distinct().Count() >= 5);
            Assert.Equal(leadDisk.Textures, partnerDisk.Textures);
            Assert.NotEmpty(stageDisk.RigidBodies);

            static VmdMotion ReadVmd(string path) { using var stream = File.OpenRead(path); return VmdReader.Read(stream); }
            VmdMotion leadVmd = ReadVmd(corpus.LeadVmdPath);
            VmdMotion partnerVmd = ReadVmd(corpus.PartnerVmdPath);
            VmdMotion sceneVmd = ReadVmd(corpus.SceneCameraLightVmdPath);
            Assert.True(leadVmd.BoneKeyframes.Count >= 24);
            Assert.True(leadVmd.MorphKeyframes.Count >= 6);
            Assert.NotEmpty(leadVmd.IkKeyframes);
            Assert.True(partnerVmd.BoneKeyframes.Count >= 16);
            Assert.True(sceneVmd.CameraKeyframes.Count >= 4);
            Assert.True(sceneVmd.LightKeyframes.Count >= 3);

            // 2. Load dual complex characters + stage into Modern workspace with bundled official style plugins.
            await using var plugins = CreateBundledPluginService(pluginDir, Path.Combine(pluginDir, "enabled.json"));
            await plugins.InitializeAsync(Token);
            Assert.Equal(3, plugins.CurrentStyleCatalog.Styles.Count);

            using var workspace = new EditorProjectWorkspace { PackageCacheDirectory = cacheDir };
            workspace.AttachPluginService(plugins);

            Guid leadId = workspace.AddModel(
                corpus.LeadPmxPath,
                EditorProjectWorkspace.LoadModelAsset(corpus.LeadPmxPath, Token),
                ModelRole.Character);
            Guid partnerId = workspace.AddModel(
                corpus.PartnerPmxPath,
                EditorProjectWorkspace.LoadModelAsset(corpus.PartnerPmxPath, Token),
                ModelRole.Character);
            Guid stageId = workspace.AddModel(
                corpus.StagePmxPath,
                EditorProjectWorkspace.LoadModelAsset(corpus.StagePmxPath, Token),
                ModelRole.Environment);

            Assert.Equal(3, workspace.Session!.Objects.Count);

            // Verify same-name different-content textures stay isolated per model (coat material index 5).
            var leadSource = workspace.Session.Objects.Single(o => o.Id == leadId).Source;
            var partnerSource = workspace.Session.Objects.Single(o => o.Id == partnerId).Source;
            string leadCoatHash = MaterialDiffuseTextureSha256(leadSource, 5);
            string partnerCoatHash = MaterialDiffuseTextureSha256(partnerSource, 5);
            Assert.NotEqual(leadCoatHash, partnerCoatHash);

            // Verify automatic semantic role classification covers Face / Eye / Hair / Body.
            var guessedRoles = leadDisk.Materials.Select(m => D3D12CharacterMaterialRoleGuess.Guess(m.Name)).Distinct().ToArray();
            Assert.Contains(D3D12CharacterMaterialRole.Face, guessedRoles);
            Assert.Contains(D3D12CharacterMaterialRole.Eye, guessedRoles);
            Assert.Contains(D3D12CharacterMaterialRole.Hair, guessedRoles);
            Assert.Contains(D3D12CharacterMaterialRole.Body, guessedRoles);

            // 3. Bind duo multi-segment VMDs + scene camera/light VMD + author unregistered drafts.
            workspace.BindMotion(leadId, SceneMotionAsset.FromMotion(leadVmd, Path.GetFileName(corpus.LeadVmdPath)));
            workspace.BindMotion(partnerId, SceneMotionAsset.FromMotion(partnerVmd, Path.GetFileName(corpus.PartnerVmdPath)));
            workspace.CommitSceneMotion(sceneVmd);

            var leadActor = workspace.Motions.Single(m => m.ObjectId == leadId);
            var animationVm = new EditorAnimationViewModel { CurrentFrame = 15 };
            var sceneVm = new EditorSceneInspectorViewModel { CurrentFrame = 15 };
            sceneVm.SetSceneMotion(workspace.Session.CaptureAuthoredContent().SceneMotion);
            animationVm.SetActor(leadId, leadActor.Model, leadActor.Motion);
            animationVm.SelectBone(1); // センター
            animationVm.PositionX = 1.75m;
            sceneVm.CameraCenterX = 2.5m;
            sceneVm.SetSelfShadowDraft(new VmdSelfShadowPose(2, 0.046f));
            Assert.True(animationVm.HasAnyDraft);
            Assert.True(sceneVm.HasCameraDraft);
            Assert.True(sceneVm.HasSelfShadowDraft);

            // 4. Real BepuMmd physics playback + high-speed seek / jump-back determinism.
            Assert.Equal(ProjectPhysicsBackend.BepuMmd, workspace.Session.Settings.Physics.DefaultRigidBackend);
            Assert.Equal(ProjectPhysicsBackend.BepuMmd, workspace.Session.Settings.Physics.EffectiveBackend);

            SceneObjectRenderRequest[] probeBones =
            [
                new(leadId, boneIndices: [1, 12, 23, 35, 38]), // Center, ArmTwist(Append), LeftAnkle(IK), Hair3, SkirtFront2
                new(partnerId, boneIndices: [1, 23, 35]),
            ];

            workspace.Session.Seek(0, Token);
            var frame0Snap = workspace.Session.CaptureRenderSnapshot(probeBones);
            var frame0LeadBones = frame0Snap.SceneInputs[leadId].BoneWorldMatrices;
            var frame0Vertices = workspace.Session.Frame.Surface.Snapshot.Vertices.ToArray();

            for (int f = 1; f <= 36; f++)
                workspace.Session.Advance(1d / 30d, Token);

            var frame36Snap = workspace.Session.CaptureRenderSnapshot(probeBones);
            var frame36LeadBones = frame36Snap.SceneInputs[leadId].BoneWorldMatrices;
            var frame36Vertices = workspace.Session.Frame.Surface.Snapshot.Vertices.ToArray();

            Assert.All(frame36Vertices, v =>
            {
                Assert.True(float.IsFinite(v.Position.X) && float.IsFinite(v.Position.Y) && float.IsFinite(v.Position.Z));
                Assert.True(float.IsFinite(v.Normal.X) && float.IsFinite(v.Normal.Y) && float.IsFinite(v.Normal.Z));
            });
            Assert.NotEqual(frame0LeadBones[1].Translation, frame36LeadBones[1].Translation); // Center moved
            Assert.NotEqual(frame0LeadBones[23].Translation, frame36LeadBones[23].Translation); // IK target moved
            Assert.NotEqual(frame0LeadBones[12], frame36LeadBones[12]); // Append twist responded
            Assert.True(Vector3.Distance(frame0LeadBones[35].Translation, frame36LeadBones[35].Translation) > 0.05f); // Dynamic hair chain moved
            Assert.Contains(Enumerable.Range(0, frame36Vertices.Length), i =>
                Vector3.Distance(frame0Vertices[i].Position, frame36Vertices[i].Position) > 0.05f);

            // Rapid seek & jump-back sequence: repeated visits to the same frame reproduce identical bone & vertex results.
            int[] rapidSeeks = [45, 12, 60, 0, 30, 15, 30, 60];
            var capturedByFrame = new Dictionary<int, (Matrix4x4 HairBone, Vector3[] Verts)>();
            foreach (int targetFrame in rapidSeeks)
            {
                workspace.Session.Seek(targetFrame, Token);
                Assert.Equal(targetFrame, workspace.Session.CurrentFrame);
                var snap = workspace.Session.CaptureRenderSnapshot(probeBones);
                var hairMat = snap.SceneInputs[leadId].BoneWorldMatrices[35];
                var verts = workspace.Session.Frame.Surface.Snapshot.Vertices.ToArray().Select(v => v.Position).ToArray();
                Assert.All(verts, p => Assert.True(float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z)));
                if (capturedByFrame.TryGetValue(targetFrame, out var prior))
                {
                    Assert.Equal(prior.HairBone, hairMat);
                    Assert.Equal(prior.Verts, verts);
                }
                else
                {
                    capturedByFrame[targetFrame] = (hairMat, verts);
                }
            }

            // 5. Switch rendering styles + edit material outline + external texture hot-reload + lighting rig group.
            Assert.True(workspace.SetDefaultRenderingStyle(RenderingPresetReference.BuiltIn(RenderingStyleId.StarRail)));
            Assert.Equal("star-rail", workspace.Session.RenderingStyles.DefaultStyle.StableId);

            // Partner overrides to endfield via model properties; Lead adjusts cloth outline to 145%.
            var leadProps = new EditorModelPropertiesViewModel(workspace, leadId);
            Assert.Equal(9, leadProps.Materials.Count);
            leadProps.Materials[5].OutlinePercent = 145m;
            Assert.True(leadProps.TryCreate(out var leadDraft), leadProps.ValidationMessage);
            workspace.ApplyModelProperties(leadDraft!);

            var partnerProps = new EditorModelPropertiesViewModel(workspace, partnerId);
            int endfieldIdx = partnerProps.StyleChoices.ToList().FindIndex(c => c.Reference == new RenderingPresetReference("endfield"));
            Assert.True(endfieldIdx > 0);
            partnerProps.StyleIndex = endfieldIdx;
            Assert.True(partnerProps.TryCreate(out var partnerDraft), partnerProps.ValidationMessage);
            workspace.ApplyModelProperties(partnerDraft!);
            Assert.Equal("endfield", workspace.Session.GetRenderingStyle(partnerId).StableId);

            // Hot-reload external same-name different-content texture variant on Lead without affecting Partner.
            string leadCoatTexPath = Path.Combine(Path.GetDirectoryName(corpus.LeadPmxPath)!, "tex", "cloth_coat.png");
            string variantCoatTexPath = Path.Combine(corpus.AlternateTextureVariantDirectory, "tex", "cloth_coat.png");
            File.Copy(variantCoatTexPath, leadCoatTexPath, overwrite: true);

            var reloadResult = await workspace.ReloadModelMaterialsAsync(leadId, Token);
            Assert.Equal(1, reloadResult.ReloadedModelCount);
            string reloadedLeadCoatHash = MaterialDiffuseTextureSha256(
                workspace.Session.Objects.Single(o => o.Id == leadId).Source, 5);
            Assert.NotEqual(leadCoatHash, reloadedLeadCoatHash);
            Assert.Equal(partnerCoatHash, MaterialDiffuseTextureSha256(
                workspace.Session.Objects.Single(o => o.Id == partnerId).Source, 5));
            _ = workspace.CaptureRenderBinding();

            // Undo & Redo hot-reload cleanly.
            Assert.True(workspace.Undo());
            Assert.Equal(leadCoatHash, MaterialDiffuseTextureSha256(
                workspace.Session.Objects.Single(o => o.Id == leadId).Source, 5));
            Assert.True(workspace.Redo());
            Assert.Equal(reloadedLeadCoatHash, MaterialDiffuseTextureSha256(
                workspace.Session.Objects.Single(o => o.Id == leadId).Source, 5));

            // Author a 3-light studio rig with a light group and a stage-only environment fill receiver mask.
            var rigGroup = new SceneLightGroup(Guid.NewGuid(), "主舞台补光组", Enabled: true, Intensity: 1.15f);
            var keyArea = new NativeSceneLight(
                Guid.NewGuid(), "柔光主补光", SceneLightKind.Area,
                new Vector3(-5.5f, 13.5f, -9.0f), Quaternion.Identity, new Vector3(1.0f, 0.96f, 0.92f),
                Intensity: 1.8f, Range: 42f, AreaSize: new Vector2(4.5f, 3.0f), GroupId: rigGroup.Id);
            var rimPoint = new NativeSceneLight(
                Guid.NewGuid(), "轮廓点光", SceneLightKind.Point,
                new Vector3(5.0f, 14.0f, 4.5f), Quaternion.Identity, new Vector3(0.75f, 0.88f, 1.0f),
                Intensity: 1.4f, Range: 35f, GroupId: rigGroup.Id);
            var stageFill = new NativeSceneLight(
                Guid.NewGuid(), "舞台环境补光", SceneLightKind.Point,
                new Vector3(0f, 9.0f, 2.0f), Quaternion.Identity, new Vector3(0.82f, 0.86f, 0.96f),
                Intensity: 0.25f, Range: 48f, CastShadows: false,
                Receivers: new(SceneLightReceiverMode.Include, [stageId]));
            workspace.EditLighting(new EditorLightingDraft(new SceneLightingSnapshot([keyArea, rimPoint, stageFill], [rigGroup])));

            var litRender = workspace.Session.CaptureRenderSnapshot().Scene;
            Assert.NotNull(litRender.Lighting);
            Assert.Equal(3, workspace.Session.Lighting.Lights.Count);
            Assert.Single(workspace.Session.Lighting.Groups);

            // 6. Capture recovery checkpoint + save .pma + delete ALL original sources + migrate & reopen + recover.
            workspace.Session.Seek(15, Token);
            var lightInspector = new EditorLightInspector();
            lightInspector.SetLighting(workspace.Session.Lighting, keyArea.Id, workspace.DocumentId);
            lightInspector.ViewModel!.Lights[0].PositionX = -4.25m;
            var recoveryState = EditorRecoverySessionState.Capture(animationVm, sceneVm, workspace.Motions) with
            {
                NativeLighting = lightInspector.CaptureRecoveryState(workspace.Session.Lighting, EditorInspectorPage.Lighting, workspace.DocumentId)
            };
            using var recoveryJson = JsonDocument.Parse(recoveryState.ToJsonBytes());
            var recoveryStore = new EditorRecoveryStore(recoveryStoreDir);
            using (var recoveryLease = await recoveryStore.CreateSessionAsync(null, "CreatorSession.pma", Token))
            using (var recoverySnap = workspace.CaptureRecoverySnapshot(Token))
            {
                await recoveryStore.WriteCheckpointAsync(
                    recoveryLease,
                    new(null, "CreatorSession.pma", 1, recoveryJson.RootElement),
                    (path, ct) => Task.Run(() => recoverySnap.Save(path, ct), ct),
                    Token);
            } // Lease disposed without clean shutdown marker to simulate abnormal termination.

            string originalPma = Path.Combine(sourceDir, "creator-project.pma");
            string migratedPma = Path.Combine(migratedDir, "creator-project-moved.pma");
            workspace.Save(originalPma, Token);
            File.Copy(originalPma, migratedPma);

            // Keep WAV bytes in memory for step 7, then wipe the entire source asset directory.
            byte[] wavBytes = File.ReadAllBytes(corpus.AudioWavPath);
            Directory.Delete(sourceDir, recursive: true);
            Assert.False(Directory.Exists(sourceDir));

            // Reopen migrated .pma in a brand-new workspace and plugin service with zero source files on disk.
            await using var reopenedPlugins = CreateBundledPluginService(pluginDir, Path.Combine(pluginDir, "enabled.json"));
            await reopenedPlugins.InitializeAsync(Token);
            using var reopened = new EditorProjectWorkspace { PackageCacheDirectory = reopenCacheDir };
            reopened.AttachPluginService(reopenedPlugins);
            reopened.Open(migratedPma, Token);

            Assert.Equal(3, reopened.Session!.Objects.Count);
            Assert.Equal("star-rail", reopened.Session.RenderingStyles.DefaultStyle.StableId);
            Assert.Equal("endfield", reopened.Session.GetRenderingStyle(partnerId).StableId);
            Assert.Equal(ProjectPhysicsBackend.BepuMmd, reopened.Session.Settings.Physics.EffectiveBackend);
            Assert.Equal(3, reopened.Session.Lighting.Lights.Count);
            Assert.Single(reopened.Session.Lighting.Groups);
            Assert.Equal(reloadedLeadCoatHash, MaterialDiffuseTextureSha256(
                reopened.Session.Objects.Single(o => o.Id == leadId).Source, 5));
            Assert.Equal(partnerCoatHash, MaterialDiffuseTextureSha256(
                reopened.Session.Objects.Single(o => o.Id == partnerId).Source, 5));

            var reopenedLeadProps = new EditorModelPropertiesViewModel(reopened, leadId);
            Assert.Equal(145m, reopenedLeadProps.Materials[5].OutlinePercent);

            // Reopened migrated project must preserve authored motions & scene tracks and produce animated pose deltas.
            var reopenedLeadMotion = reopened.Motions.Single(m => m.ObjectId == leadId).Motion;
            var reopenedPartnerMotion = reopened.Motions.Single(m => m.ObjectId == partnerId).Motion;
            var reopenedSceneMotion = reopened.Session.CaptureAuthoredContent().SceneMotion!.Motion;
            Assert.Equal(leadVmd.BoneKeyframes.Count, reopenedLeadMotion.BoneKeyframes.Count);
            Assert.Equal(leadVmd.MorphKeyframes.Count, reopenedLeadMotion.MorphKeyframes.Count);
            Assert.Equal(partnerVmd.BoneKeyframes.Count, reopenedPartnerMotion.BoneKeyframes.Count);
            Assert.Equal(sceneVmd.CameraKeyframes.Count, reopenedSceneMotion.CameraKeyframes.Count);
            Assert.Equal(sceneVmd.LightKeyframes.Count, reopenedSceneMotion.LightKeyframes.Count);

            reopened.Session.Seek(0, Token);
            var reopenedFrame0 = reopened.Session.CaptureRenderSnapshot([new(leadId, boneIndices: [1])]).SceneInputs[leadId].BoneWorldMatrices[1].Translation;
            reopened.Session.Seek(24, Token);
            reopened.Session.Advance(1d / 30d, Token);
            var reopenedFrame25 = reopened.Session.CaptureRenderSnapshot([new(leadId, boneIndices: [1])]).SceneInputs[leadId].BoneWorldMatrices[1].Translation;
            Assert.NotEqual(reopenedFrame0, reopenedFrame25);
            Assert.All(reopened.Session.Frame.Surface.Snapshot.Vertices.ToArray(), v =>
                Assert.True(float.IsFinite(v.Position.X) && float.IsFinite(v.Position.Y) && float.IsFinite(v.Position.Z)));

            // Verify crash recovery checkpoint restoration with unregistered bone, camera, self-shadow & native-light UI drafts.
            var recoverable = Assert.Single(await new EditorRecoveryStore(recoveryStoreDir).ListRecoverableAsync(Token));
            var checkpoint = Assert.Single(recoverable.Checkpoints);
            using var recoveredWorkspace = new EditorProjectWorkspace { PackageCacheDirectory = recoveryCacheDir };
            recoveredWorkspace.AttachPluginService(reopenedPlugins);
            var restoredState = recoveredWorkspace.OpenRecovery(checkpoint, Token);
            Assert.Equal(15, recoveredWorkspace.Session!.CurrentFrame);
            Assert.True(recoveredWorkspace.IsDirty);
            Assert.Equal(3, recoveredWorkspace.Session.Objects.Count);
            Assert.Equal(-4.25m, restoredState.NativeLighting!.Lights[0].PositionX);
            var restoredLightInspector = new EditorLightInspector();
            restoredLightInspector.RestoreRecoveryState(restoredState.NativeLighting, recoveredWorkspace.Session.Lighting, recoveredWorkspace.DocumentId);
            Assert.Equal(keyArea.Id, restoredLightInspector.ViewModel!.SelectedLight!.Id);
            Assert.Equal(-4.25m, restoredLightInspector.ViewModel.SelectedLight.PositionX);
            Assert.Equal(-5.5f, recoveredWorkspace.Session.Lighting.Lights[0].Position.X);
            var restoredAnim = new EditorAnimationViewModel();
            var restoredScene = new EditorSceneInspectorViewModel();
            restoredState.Restore(restoredAnim, restoredScene, recoveredWorkspace.Motions);
            Assert.True(restoredAnim.HasAnyDraft);
            Assert.Equal(1.75m, restoredAnim.PositionX);
            Assert.True(restoredScene.HasCameraDraft);
            Assert.Equal(2.5m, restoredScene.CameraCenterX);
            Assert.True(restoredScene.HasSelfShadowDraft);
            Assert.Equal(new VmdSelfShadowPose(2, 0.046f), restoredScene.SelfShadowPose);

            // 7. Offline export plan & audio track alignment verification (headless, zero GPU).
            var audioTrack = new SceneMediaTrack(
                Guid.NewGuid(), SceneMediaKind.Audio,
                SceneMediaAsset.FromBytes(wavBytes, "stage_beat.wav"), 0, true);
            EditorSceneAudioInputs.Validate([audioTrack]);
            reopened.Session.Edit(edit => edit.Media.Add(audioTrack), Token);

            reopened.Session.Seek(0, Token);
            Assert.Equal(0L, Assert.Single(reopened.Session.SampleMedia(true)).MediaTicks);
            reopened.Session.Seek(30, Token);
            Assert.Equal(TimeSpan.TicksPerSecond, Assert.Single(reopened.Session.SampleMedia(true)).MediaTicks);

            var recordingEngine = new RecordingExportEngine();
            using var exportWorkspace = new EditorProjectWorkspace(recordingEngine)
            {
                PackageCacheDirectory = Path.Combine(root, "cache-export"),
            };
            exportWorkspace.Open(migratedPma, Token);
            exportWorkspace.Session!.Edit(edit => edit.Media.Add(audioTrack), Token);
            exportWorkspace.Session.Seek(5, Token);

            var plan = new OfflineFramePlan(64, 36, new(30), 10, 12);
            var quality = new ViewQualityOptions(Gi: new RayGiOptions(LightingMode.Legacy));
            var request = new ExportRequest(plan, quality);
            var preset = new ViewOutputPresetDefinition(
                "test.creator.export", "Creator Export",
                new(128, 72, quality),
                new(64, 36, new(30), quality));
            string exportJobDir = Path.Combine(exportDir, "seq-job");
            var exportDraft = new OutputSettingsDraft(
                preset, request, OutputMediaKind.PngSequence, exportJobDir, true, new Vector4(0.05f, 0.06f, 0.09f, 0f), null);
            exportDraft.Validate();

            var exportResult = await EditorExportService.ExportAsync(exportWorkspace, exportDraft, null, null, token: Token);
            Assert.Equal(3, exportResult.CompletedFrames);
            Assert.Equal(recordingEngine.Id, exportResult.BackendId);
            Assert.Equal([10d, 11d, 12d], recordingEngine.Binding.Renderer.SampledFrames);
            Assert.Equal(5, exportWorkspace.Session.CurrentFrame); // Live session cursor preserved.

            string[] pngOutputs = Directory.GetFiles(exportJobDir, "*.png").OrderBy(p => p, StringComparer.Ordinal).ToArray();
            Assert.Equal(3, pngOutputs.Length);
            var frameHashes = new HashSet<string>(StringComparer.Ordinal);
            foreach (string pngFile in pngOutputs)
            {
                var (w, h, rgba) = DecodePngRgba(File.ReadAllBytes(pngFile));
                Assert.Equal((64, 36), (w, h));
                Assert.Contains(Enumerable.Range(0, w * h), i => rgba[i * 4 + 3] == 255);
                Assert.True(frameHashes.Add(Convert.ToHexStringLower(SHA256.HashData(rgba))),
                    $"Expected exported frame {Path.GetFileName(pngFile)} to have distinct rendered pixels.");
            }
        }
        finally
        {
            SafeDeleteTempDirectory(root, "mda-creator-e2e-");
        }
        return true;
    }, Token).WaitAsync(TimeSpan.FromMinutes(2), Token);

    [Fact]
    public async Task OffscreenUiGalleryRendersNonBlankDualThemeEditorFramesAndValidIndexHtml()
        => await session.Dispatch(async () =>
    {
        string root = CreateTempDirectory("mda-creator-gallery-obs-");
        try
        {
            string corpusDir = Path.Combine(root, "corpus");
            string pluginDir = Path.Combine(root, "plugins");
            string galleryDir = Path.Combine(root, "gallery");
            Directory.CreateDirectory(galleryDir);

            var corpus = SyntheticCreatorCorpus.MaterializeCorpus(corpusDir);
            await using var plugins = CreateBundledPluginService(pluginDir, Path.Combine(pluginDir, "enabled.json"));
            await plugins.InitializeAsync(Token);

            var themePixelHashes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (bool light in new[] { false, true })
            {
                string theme = light ? "light" : "dark";
                var variant = light ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
                var window = new EditorWindow(false, new EditorPreferences { Language = "zh-CN" })
                {
                    RequestedThemeVariant = variant,
                    Width = 1280,
                    Height = 800
                };
                var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
                viewport.IsSuspended = true;
                using var shell = new EditorShellViewModel();
                shell.Workspace.PackageCacheDirectory = Path.Combine(root, "cache-" + theme);
                shell.AttachPluginService(plugins);
                window.DataContext = shell;
                shell.SelectedThemeIndex = light ? 1 : 0;
                window.Show();
                try
                {
                    Guid leadId = shell.Workspace.AddModel(corpus.LeadPmxPath, EditorProjectWorkspace.LoadModelAsset(corpus.LeadPmxPath, Token), ModelRole.Character);
                    shell.Workspace.AddModel(corpus.StagePmxPath, EditorProjectWorkspace.LoadModelAsset(corpus.StagePmxPath, Token), ModelRole.Environment);
                    shell.RefreshWorkspace(leadId);
                    shell.ShowInspectorPage(EditorInspectorPage.Animation);
                    for (int i = 0; i < 3; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    Dispatcher.UIThread.RunJobs();

                    string pngPath = Path.Combine(galleryDir, $"01-main-{theme}.png");
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    frame!.Save(pngPath);
                    byte[] savedPng = File.ReadAllBytes(pngPath);
                    Assert.True(savedPng.Length > 256);
                    Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, savedPng[..8]);
                    Assert.Equal("IHDR", Encoding.ASCII.GetString(savedPng, 12, 4));
                    int pngWidth = BinaryPrimitives.ReadInt32BigEndian(savedPng.AsSpan(16));
                    int pngHeight = BinaryPrimitives.ReadInt32BigEndian(savedPng.AsSpan(20));
                    Assert.Equal((frame.PixelSize.Width, frame.PixelSize.Height), (pngWidth, pngHeight));
                    Assert.True(pngWidth >= 1000 && pngHeight >= 600, $"Unexpected captured UI frame size: {pngWidth}x{pngHeight}");

                    using var fb = frame.Lock();
                    int byteCount = fb.RowBytes * fb.Size.Height;
                    byte[] pixels = new byte[byteCount];
                    Marshal.Copy(fb.Address, pixels, 0, byteCount);
                    var distinctColors = new HashSet<uint>();
                    int opaquePixels = 0;
                    for (int y = 0; y < fb.Size.Height; y++)
                    {
                        int rowOffset = y * fb.RowBytes;
                        for (int x = 0; x < fb.Size.Width; x++)
                        {
                            int p = rowOffset + x * 4;
                            byte c0 = pixels[p + 0], c1 = pixels[p + 1], c2 = pixels[p + 2], a = pixels[p + 3];
                            if (a > 0) opaquePixels++;
                            distinctColors.Add(((uint)c0 << 24) | ((uint)c1 << 16) | ((uint)c2 << 8) | a);
                        }
                    }
                    int totalPixels = fb.Size.Width * fb.Size.Height;
                    Assert.True(opaquePixels > totalPixels / 2, $"Expected mostly opaque UI frame for {theme}, got {opaquePixels}/{totalPixels}.");
                    Assert.True(distinctColors.Count >= 16, $"Expected non-blank UI chrome for {theme}, got only {distinctColors.Count} distinct colors.");
                    themePixelHashes[theme] = Convert.ToHexStringLower(SHA256.HashData(pixels));
                }
                finally
                {
                    window.DataContext = null;
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }

            Assert.NotEqual(themePixelHashes["dark"], themePixelHashes["light"]);

            UiGalleryCaptureTests.WriteGalleryIndexHtml(galleryDir, baselineDirectory: null, "zh-CN", ["01-main"]);
            string indexPath = Path.Combine(galleryDir, "index.html");
            Assert.True(File.Exists(indexPath));
            string html = File.ReadAllText(indexPath, Encoding.UTF8);
            Assert.Contains("src=\"01-main-dark.png\"", html, StringComparison.Ordinal);
            Assert.Contains("src=\"01-main-light.png\"", html, StringComparison.Ordinal);
            Assert.Contains("1 views", html, StringComparison.Ordinal);
        }
        finally
        {
            SafeDeleteTempDirectory(root, "mda-creator-gallery-obs-");
        }
        return true;
    }, Token).WaitAsync(TimeSpan.FromMinutes(2), Token);

    [Fact]
    [Trait("Category", "Gpu")]
    public async Task DualCharactersAndStageD3D12ExportProducesNonBlankStylizedFrame()
        => await session.Dispatch(async () =>
    {
        using (var probe = new D3D12FrameSession())
        {
            _ = probe.QueryRayGiCapabilities();
        }

        string root = CreateTempDirectory("mda-creator-gpu-");
        try
        {
            string sourceDir = Path.Combine(root, "assets");
            string pluginDir = Path.Combine(root, "plugins");
            string cacheDir = Path.Combine(root, "cache");
            string outputPng = Path.Combine(root, "stylized-duo-stage.png");

            var corpus = SyntheticCreatorCorpus.MaterializeCorpus(sourceDir);

            await using var plugins = CreateBundledPluginService(pluginDir, Path.Combine(pluginDir, "enabled.json"));
            await plugins.InitializeAsync(Token);

            using var workspace = new EditorProjectWorkspace { PackageCacheDirectory = cacheDir };
            workspace.AttachPluginService(plugins);

            Guid leadId = workspace.AddModel(
                corpus.LeadPmxPath, EditorProjectWorkspace.LoadModelAsset(corpus.LeadPmxPath, Token), ModelRole.Character);
            Guid partnerId = workspace.AddModel(
                corpus.PartnerPmxPath, EditorProjectWorkspace.LoadModelAsset(corpus.PartnerPmxPath, Token), ModelRole.Character);
            workspace.AddModel(
                corpus.StagePmxPath, EditorProjectWorkspace.LoadModelAsset(corpus.StagePmxPath, Token), ModelRole.Environment);

            workspace.BindMotion(leadId, SceneMotionAsset.FromMotion(corpus.LeadMotion, "duo_lead.vmd"));
            workspace.BindMotion(partnerId, SceneMotionAsset.FromMotion(corpus.PartnerMotion, "duo_partner.vmd"));
            workspace.CommitSceneMotion(corpus.SceneMotion);
            Assert.True(workspace.SetDefaultRenderingStyle(RenderingPresetReference.BuiltIn(RenderingStyleId.StarRail)));

            var keyLight = new NativeSceneLight(
                Guid.NewGuid(), "主补光", SceneLightKind.Area,
                new Vector3(-4f, 14f, -10f), Quaternion.Identity, new Vector3(1f, 0.96f, 0.92f),
                Intensity: 2.0f, Range: 45f, AreaSize: new Vector2(4f, 3f));
            workspace.EditLighting(new EditorLightingDraft(new SceneLightingSnapshot([keyLight])));
            workspace.Session!.Seek(15, Token);

            var quality = new ViewQualityOptions(Gi: new RayGiOptions(LightingMode.Legacy));
            var plan = new OfflineFramePlan(256, 144, new(30), 15, 15);
            var request = new ExportRequest(plan, quality);
            var preset = new ViewOutputPresetDefinition(
                "test.creator.gpu", "Creator GPU",
                new(256, 144, quality),
                new(256, 144, new(30), quality));
            var background = new Vector4(0.02f, 0.03f, 0.05f, 1f);
            var draft = new OutputSettingsDraft(preset, request, OutputMediaKind.PngImage, outputPng, false, background, null);
            draft.Validate();

            var result = await EditorExportService.ExportAsync(workspace, draft, null, null, token: Token);
            Assert.Equal(1, result.CompletedFrames);
            Assert.True(File.Exists(outputPng));

            var (width, height, rgba) = DecodePngRgba(File.ReadAllBytes(outputPng));
            Assert.Equal((256, 144), (width, height));

            int pixelCount = width * height;
            int nonBackgroundPixels = 0;
            var distinctColors = new HashSet<uint>();
            for (int i = 0; i < pixelCount; i++)
            {
                byte r = rgba[i * 4 + 0];
                byte g = rgba[i * 4 + 1];
                byte b = rgba[i * 4 + 2];
                byte a = rgba[i * 4 + 3];
                if (Math.Abs(r - 5) > 12 || Math.Abs(g - 8) > 12 || Math.Abs(b - 13) > 12)
                    nonBackgroundPixels++;
                distinctColors.Add(((uint)r << 24) | ((uint)g << 16) | ((uint)b << 8) | a);
            }

            Assert.True(nonBackgroundPixels > pixelCount / 10,
                $"Expected stylized duo+stage render to cover >10% of frame, got {nonBackgroundPixels}/{pixelCount}.");
            Assert.True(distinctColors.Count >= 64,
                $"Expected non-flat rendered image with rich shading, got only {distinctColors.Count} distinct colors.");
        }
        finally
        {
            SafeDeleteTempDirectory(root, "mda-creator-gpu-");
        }
        return true;
    }, Token).WaitAsync(TimeSpan.FromMinutes(3), Token);

    private static EditorPluginService CreateBundledPluginService(string installDir, string prefsPath) => new(
        installDir,
        prefsPath,
        new PluginHostInfo(new Version(0, 1, 29), 3, "zh-CN"),
        [TestStylePlugins.BundledPluginsRoot],
        EditorPluginAuthorization.IsBundled,
        tracksAppLanguage: false);

    private static string MaterialDiffuseTextureSha256(OriginalFrameScene source, int materialIndex)
    {
        int texIdx = source.Surface.Snapshot.Materials[materialIndex].DiffuseTexture;
        Assert.True(texIdx >= 0, $"Material {materialIndex} expected a bound diffuse texture.");
        var tex = source.Surface.Snapshot.Textures[texIdx];
        Assert.True(tex.Width > 0 && tex.Height > 0);
        return Convert.ToHexStringLower(SHA256.HashData(tex.Rgba.ToArray()));
    }

    private static (int Width, int Height, byte[] Rgba) DecodePngRgba(byte[] png)
    {
        Assert.True(png.Length >= 8);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
        int width = 0, height = 0;
        bool sawIhdr = false;
        using var compressed = new MemoryStream();
        for (int p = 8; p < png.Length;)
        {
            Assert.True(p + 12 <= png.Length, "Truncated PNG chunk header.");
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(p));
            Assert.True(length >= 0 && p + 12L + length <= png.Length, "PNG chunk length exceeds buffer.");
            string type = Encoding.ASCII.GetString(png, p + 4, 4);
            if (type == "IHDR")
            {
                Assert.Equal(13, length);
                width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(p + 8));
                height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(p + 12));
                Assert.Equal((byte)8, png[p + 16]); // 8-bit depth
                Assert.Equal((byte)6, png[p + 17]); // RGBA color type
                sawIhdr = true;
            }
            if (type == "IDAT")
                compressed.Write(png.AsSpan(p + 8, length));
            p += length + 12;
        }
        Assert.True(sawIhdr && width > 0 && height > 0);
        compressed.Position = 0;
        using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        zlib.CopyTo(raw);
        byte[] rows = raw.ToArray();
        byte[] rgba = new byte[width * height * 4];
        Assert.Equal(height * (width * 4 + 1), rows.Length);
        for (int y = 0; y < height; y++)
        {
            Assert.Equal(0, rows[y * (width * 4 + 1)]);
            rows.AsSpan(y * (width * 4 + 1) + 1, width * 4).CopyTo(rgba.AsSpan(y * width * 4));
        }
        return (width, height, rgba);
    }

    private static string CreateTempDirectory(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void SafeDeleteTempDirectory(string directory, string expectedPrefix)
    {
        if (!Directory.Exists(directory)) return;
        string full = Path.GetFullPath(directory);
        string tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(full).StartsWith(expectedPrefix, StringComparison.Ordinal)
            || (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Unexpected temporary directory cleanup target.");
        Directory.Delete(full, recursive: true);
    }

    private sealed class RecordingExportEngine : IEditorRenderEngine
    {
        internal RecordingExportEngine() => Binding = new(this);
        public string Id => "test.creator.export-engine";
        public IEditorProjectPersistence Persistence => new EditorModernProjectPersistence(this);
        internal RecordingExportBinding Binding { get; }
        public IEditorRenderBinding EmptyBinding => throw new InvalidOperationException("Export must bind the project.");
        public IEditorRenderBinding Bind(EditorProjectWorkspace workspace)
        {
            Assert.True(Dispatcher.UIThread.CheckAccess());
            return Binding;
        }
    }

    private sealed class RecordingExportBinding(RecordingExportEngine owner) : IEditorRenderBinding
    {
        public IEditorRenderEngine Engine => owner;
        internal RecordingExportRenderer Renderer { get; } = new();
        public IEditorViewportRenderer CreatePreview(nint window, ViewRenderRequest request)
            => throw new InvalidOperationException("Offline export cannot borrow preview.");
        public ExportRequest PrepareExport(ExportRequest request) => request;
        public IViewRenderer CreateCapture(ViewRenderRequest request, Vector4 background) => Renderer;
    }

    private sealed class RecordingExportRenderer : IViewRenderer
    {
        public ViewRendererCapabilities Capabilities => new("test.creator.export-engine", 4096, 4096, true, false);
        internal List<double> SampledFrames { get; } = [];
        public ValueTask<FrameBufferLease> CaptureAsync(OfflineFrame frame, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.True(frame.Scene.Surface.Snapshot.Vertices.Length > 100);
            SampledFrames.Add(frame.Sample.SampledSourceFrame.ToDouble());
            byte[] rgba = new byte[frame.Width * frame.Height * 4];
            for (int i = 0; i < frame.Width * frame.Height; i++)
            {
                rgba[i * 4 + 0] = (byte)((i + SampledFrames.Count * 23) & 0xFF);
                rgba[i * 4 + 1] = 110;
                rgba[i * 4 + 2] = 175;
                rgba[i * 4 + 3] = 255;
            }
            return ValueTask.FromResult(new FrameBufferLease(frame.Width, frame.Height, frame.Width * 4, rgba, static () => { }));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);
}
