// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Avalonia.Headless;
using Avalonia.Threading;
using Mda.App;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class PluginHeadlessUiTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mda-m3-headless-ui-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public PluginHeadlessUiTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public async Task AvaloniaHeadless_UiThreadMarshaler_AndHostBridge_CommitRollbackAndUndoCleanly()
    {
        await session.Dispatch<bool>(async () =>
        {
            using var shell = new EditorShellViewModel();
            shell.Workspace.PackageCacheDirectory = Path.Combine(_directory, "cache");
            shell.Workspace.PhysicsProviderFactory = () => new NoPhysicsProvider();

            string installDir = Path.Combine(_directory, "Plugins");
            await using var pluginSvc = new EditorPluginService(
                installDir,
                Path.Combine(installDir, "enabled.json"),
                new PluginHostInfo(new Version(0, 2, 0), 3, "zh-CN"),
                workspace: shell.Workspace);
            shell.AttachPluginService(pluginSvc);

            int selectionEvents = 0;
            using var selSub = pluginSvc.EventBus.CreateScope("com.example.ui")
                .Subscribe<SelectionChangedEvent>((_, _) =>
                {
                    Interlocked.Increment(ref selectionEvents);
                    return ValueTask.CompletedTask;
                });

            bool changedOnUi = false;
            shell.Workspace.Changed += (_, _) =>
            {
                changedOnUi = Dispatcher.UIThread.CheckAccess()
                    && SynchronizationContext.Current is AvaloniaSynchronizationContext;
            };

            string pmxPath = WriteTestPmx("headless.pmx");
            var api = shell.Workspace.CreateScopedWorkspaceService(new PluginServiceScope(
                "com.example.ui",
                new PluginHostInfo(new Version(0, 2, 0), 3, "zh-CN"),
                new HashSet<string>(PluginCapabilities.All, StringComparer.Ordinal)));

            var camPose = new CameraSnapshot(
                new Vector3(1f, 11f, -2f),
                new Vector3(0.15f, -0.3f, 0.05f),
                -38f,
                48f,
                false,
                IgnoreParentRotation: true,
                ViewOffset: new Vector2(0.25f, -0.5f));
            var lightPose = new LightSnapshot(new Vector3(0.8f, 0.7f, 0.6f), new Vector3(0.1f, -1f, 0.3f));
            var shadowPose = new SelfShadowSnapshot(2, 150f);

            // Contend editGate and run AddModelAsync + HostBridge drafts from off-UI Task.Run callers
            var contender = Task.Run(() => api.EditAsync("Contender", async _ =>
            {
                Assert.True(Dispatcher.UIThread.CheckAccess());
                Assert.IsType<AvaloniaSynchronizationContext>(SynchronizationContext.Current);
                await Task.Delay(25, Token);
                Assert.True(Dispatcher.UIThread.CheckAccess());
                Assert.IsType<AvaloniaSynchronizationContext>(SynchronizationContext.Current);
            }, Token), Token);

            Guid addedId = Guid.Empty;
            var editTask = Task.Run(() => api.EditAsync("Add and stage on UI", async tx =>
            {
                Assert.True(Dispatcher.UIThread.CheckAccess());
                Assert.IsType<AvaloniaSynchronizationContext>(SynchronizationContext.Current);

                var added = await tx.AddModelAsync(new WorkspaceAddModelRequest(pmxPath, Role: WorkspaceModelRole.Character), Token);
                addedId = added.ObjectId;

                Assert.True(Dispatcher.UIThread.CheckAccess());
                Assert.IsType<AvaloniaSynchronizationContext>(SynchronizationContext.Current);

                tx.SetSelection(new SelectionUpdate(SelectedObjectId: addedId, SelectedBoneIndices: [0]));
                tx.SetBonePoseDraft(addedId, 0, new Vector3(1f, 2f, 3f), Quaternion.Identity);
                tx.SetMorphPoseDraft(addedId, 0, 0.5f);
                tx.SetCameraPose(camPose, registerKeyframe: false);
                tx.SetMainLightPose(lightPose, registerKeyframe: false);
                tx.SetSelfShadowPose(shadowPose, registerKeyframe: false);
            }, Token), Token);

            await contender;
            var editResult = await editTask;
            Assert.True(editResult.Succeeded, editResult.ErrorMessage);
            Assert.True(changedOnUi);
            await Task.Delay(50, Token);
            Assert.Equal(1, Volatile.Read(ref selectionEvents));

            Assert.Equal(addedId, shell.Browser.SelectedModel?.ObjectId);
            Assert.True(shell.Animation.SelectedHasDraft);
            Assert.True(shell.SceneInspector.HasCameraDraft);
            Assert.True(shell.SceneInspector.HasLightDraft);
            Assert.True(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Equal(camPose.LookAt, shell.SceneInspector.CameraPose.LookAt);
            Assert.Equal(camPose.AngleRadians, shell.SceneInspector.CameraPose.Angle);
            Assert.Equal(camPose.Distance, shell.SceneInspector.CameraPose.Distance);
            Assert.Equal(camPose.FovDegrees, shell.SceneInspector.CameraPose.Fov);
            Assert.Equal(camPose.Perspective, shell.SceneInspector.CameraPose.Perspective);
            Assert.Equal(camPose.IgnoreParentRotation, shell.SceneInspector.CameraPose.IgnoreParentRotation);
            Assert.Equal(camPose.ViewOffset, shell.SceneInspector.CameraPose.ViewOffset);
            Assert.Equal(lightPose.Color, shell.SceneInspector.LightPose.Color);
            Assert.Equal(lightPose.Direction, shell.SceneInspector.LightPose.Direction);
            Assert.Equal(shadowPose.Mode, shell.SceneInspector.SelfShadowPose.Mode);
            Assert.Equal(shadowPose.Distance, shell.SceneInspector.SelfShadowPose.Distance);

            // Rollback on throw must leave SceneInspector drafts untouched
            var failed = await Task.Run(() => api.EditAsync("Fail scene draft", tx =>
            {
                tx.SetCameraPose(new CameraSnapshot(Vector3.One, Vector3.Zero, -20f, 30f, true), registerKeyframe: false);
                tx.SetMainLightPose(new LightSnapshot(Vector3.One, Vector3.UnitY), registerKeyframe: false);
                tx.SetSelfShadowPose(new SelfShadowSnapshot(1, 50f), registerKeyframe: false);
                throw new InvalidOperationException("Abort");
            }, Token), Token);
            Assert.False(failed.Succeeded);
            Assert.Equal(camPose.LookAt, shell.SceneInspector.CameraPose.LookAt);
            Assert.Equal(lightPose.Color, shell.SceneInspector.LightPose.Color);
            Assert.Equal(shadowPose.Distance, shell.SceneInspector.SelfShadowPose.Distance);

            // Single-step Undo / Redo reverts and restores HostBridge + SceneInspector drafts
            Assert.True(shell.Workspace.Undo());
            Assert.False(shell.SceneInspector.HasCameraDraft);
            Assert.False(shell.SceneInspector.HasLightDraft);
            Assert.False(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Null(shell.Workspace.Session);

            Assert.True(shell.Workspace.Redo());
            Assert.Equal(addedId, shell.Browser.SelectedModel?.ObjectId);
            Assert.True(shell.SceneInspector.HasCameraDraft);
            Assert.True(shell.SceneInspector.HasLightDraft);
            Assert.True(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Equal(camPose.LookAt, shell.SceneInspector.CameraPose.LookAt);

            // Background SeekAsync floors fractional frame and runs on UI thread
            await Task.Run(() => api.SeekAsync(3.75, runPhysicsPreRoll: false, Token), Token);
            Assert.Equal(3, shell.CurrentFrame);
            Assert.Equal(3.0, shell.Workspace.Session!.CurrentFrame);

            await Task.Delay(50, Token);
            Assert.Equal(3, Volatile.Read(ref selectionEvents));
            return true;
        }, Token);
    }

    [Fact]
    public async Task Shell_RegisterScenePoses_UndoAndPreservesUnrelatedDrafts()
    {
        await session.Dispatch<bool>(async () =>
        {
            using var shell = new EditorShellViewModel();
            shell.Workspace.PackageCacheDirectory = Path.Combine(_directory, "cache-reg");
            shell.Workspace.PhysicsProviderFactory = () => new NoPhysicsProvider();

            string pmxPath = WriteTestPmx("reg_scene.pmx");
            var api = shell.Workspace.CreateScopedWorkspaceService(new PluginServiceScope(
                "com.example.ui.reg",
                new PluginHostInfo(new Version(0, 2, 0), 3, "zh-CN"),
                new HashSet<string>(PluginCapabilities.All, StringComparer.Ordinal)));

            var addRes = await api.EditAsync("Add model", async tx =>
            {
                await tx.AddModelAsync(new WorkspaceAddModelRequest(pmxPath, Role: WorkspaceModelRole.Character), Token);
            }, Token);
            Assert.True(addRes.Succeeded, addRes.ErrorMessage);

            var initialSurface = shell.Workspace.Session!.Frame.Surface;
            var initialLight = new PmmLightPose(initialSurface.Profile.LightAmbient, -initialSurface.Snapshot.LightDirection);
            Assert.Equal(initialLight, shell.SceneInspector.LightPose);

            // Step 1: Register Camera / Light / SelfShadow at frame 0 -> Undo -> Redo
            var regCam1 = new CameraSnapshot(new Vector3(5f, 15f, 5f), new Vector3(0.1f, 0.2f, 0f), -30f, 40f, true);
            var regLight1 = new LightSnapshot(new Vector3(0.9f, 0.8f, 0.7f), new Vector3(0.2f, -0.9f, 0.1f));
            var regShadow1 = new SelfShadowSnapshot(1, 80f);

            var step1Res = await api.EditAsync("Register initial scene poses", tx =>
            {
                tx.SetCameraPose(regCam1, registerKeyframe: true);
                tx.SetMainLightPose(regLight1, registerKeyframe: true);
                tx.SetSelfShadowPose(regShadow1, registerKeyframe: true);
                return ValueTask.CompletedTask;
            }, Token);
            Assert.True(step1Res.Succeeded, step1Res.ErrorMessage);
            Assert.False(shell.SceneInspector.HasCameraDraft);
            Assert.False(shell.SceneInspector.HasLightDraft);
            Assert.False(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Equal(regCam1.LookAt, shell.SceneInspector.CameraPose.LookAt);
            Assert.Equal(regLight1.Color, shell.SceneInspector.LightPose.Color);
            Assert.Equal(regShadow1.Mode, shell.SceneInspector.SelfShadowPose.Mode);
            Assert.Equal(regShadow1.Distance, shell.SceneInspector.SelfShadowPose.Distance);

            Assert.True(shell.Workspace.Undo());
            Assert.False(shell.SceneInspector.HasCameraDraft);
            Assert.False(shell.SceneInspector.HasLightDraft);
            Assert.False(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Equal(new Vector3(0f, 10f, 0f), shell.SceneInspector.CameraPose.LookAt);
            Assert.Equal(initialLight, shell.SceneInspector.LightPose);
            Assert.Equal((byte)0, shell.SceneInspector.SelfShadowPose.Mode);
            Assert.Equal(0f, shell.SceneInspector.SelfShadowPose.Distance);

            Assert.True(shell.Workspace.Redo());
            Assert.False(shell.SceneInspector.HasCameraDraft);
            Assert.False(shell.SceneInspector.HasLightDraft);
            Assert.False(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Equal(regCam1.LookAt, shell.SceneInspector.CameraPose.LookAt);
            Assert.Equal(regLight1.Color, shell.SceneInspector.LightPose.Color);
            Assert.Equal(regShadow1.Mode, shell.SceneInspector.SelfShadowPose.Mode);

            // Step 2: Stage drafts on all 3 channels -> register camera -> unrelated light/shadow drafts preserved -> Undo restores draftCam -> Redo restores regCam2
            var draftCam = new CameraSnapshot(new Vector3(2f, 12f, -3f), Vector3.Zero, -42f, 35f, true);
            var draftLight = new LightSnapshot(new Vector3(0.3f, 0.4f, 0.5f), new Vector3(-0.3f, -0.8f, 0.2f));
            var draftShadow = new SelfShadowSnapshot(2, 120f);
            var stageRes = await api.EditAsync("Stage all 3 drafts", tx =>
            {
                tx.SetCameraPose(draftCam, registerKeyframe: false);
                tx.SetMainLightPose(draftLight, registerKeyframe: false);
                tx.SetSelfShadowPose(draftShadow, registerKeyframe: false);
                return ValueTask.CompletedTask;
            }, Token);
            Assert.True(stageRes.Succeeded, stageRes.ErrorMessage);
            Assert.True(shell.SceneInspector.HasCameraDraft);
            Assert.True(shell.SceneInspector.HasLightDraft);
            Assert.True(shell.SceneInspector.HasSelfShadowDraft);

            var regCam2 = new CameraSnapshot(new Vector3(8f, 20f, 4f), new Vector3(0.05f, -0.1f, 0f), -50f, 45f, true);
            var reg2Res = await api.EditAsync("Register camera preserves other drafts", tx =>
            {
                tx.SetCameraPose(regCam2, registerKeyframe: true);
                return ValueTask.CompletedTask;
            }, Token);
            Assert.True(reg2Res.Succeeded, reg2Res.ErrorMessage);
            Assert.False(shell.SceneInspector.HasCameraDraft);
            Assert.Equal(regCam2.LookAt, shell.SceneInspector.CameraPose.LookAt);
            Assert.True(shell.SceneInspector.HasLightDraft);
            Assert.Equal(draftLight.Color, shell.SceneInspector.LightPose.Color);
            Assert.True(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Equal(draftShadow.Mode, shell.SceneInspector.SelfShadowPose.Mode);
            Assert.Equal(draftShadow.Distance, shell.SceneInspector.SelfShadowPose.Distance);

            Assert.True(shell.Workspace.Undo());
            Assert.True(shell.SceneInspector.HasCameraDraft);
            Assert.Equal(draftCam.LookAt, shell.SceneInspector.CameraPose.LookAt);
            Assert.True(shell.SceneInspector.HasLightDraft);
            Assert.Equal(draftLight.Color, shell.SceneInspector.LightPose.Color);
            Assert.True(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Equal(draftShadow.Distance, shell.SceneInspector.SelfShadowPose.Distance);

            Assert.True(shell.Workspace.Redo());
            Assert.False(shell.SceneInspector.HasCameraDraft);
            Assert.Equal(regCam2.LookAt, shell.SceneInspector.CameraPose.LookAt);
            Assert.True(shell.SceneInspector.HasLightDraft);
            Assert.Equal(draftLight.Color, shell.SceneInspector.LightPose.Color);
            Assert.True(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Equal(draftShadow.Distance, shell.SceneInspector.SelfShadowPose.Distance);

            // Step 3: Stage draftCam at frame 0, then register camera at frame 5 -> frame-0 draftCam preserved
            var stageCamAgain = await api.EditAsync("Stage cam at frame 0", tx =>
            {
                tx.SetCameraPose(draftCam, registerKeyframe: false);
                return ValueTask.CompletedTask;
            }, Token);
            Assert.True(stageCamAgain.Succeeded, stageCamAgain.ErrorMessage);
            Assert.True(shell.SceneInspector.HasCameraDraft);

            var regFrame5 = await api.EditAsync("Register camera at frame 5", tx =>
            {
                tx.SetCameraPose(new CameraSnapshot(new Vector3(99f, 1f, 2f), Vector3.Zero, -25f, 30f, true), registerKeyframe: true, frame: 5);
                return ValueTask.CompletedTask;
            }, Token);
            Assert.True(regFrame5.Succeeded, regFrame5.ErrorMessage);
            Assert.True(shell.SceneInspector.HasCameraDraft);
            Assert.Equal(draftCam.LookAt, shell.SceneInspector.CameraPose.LookAt);

            // Step 4: Throw in 2nd HostDraftActions item rolls back SceneInspector drafts cleanly after MarkChanged
            var realBridge = shell.Workspace.HostBridge!;
            shell.Workspace.HostBridge = new FaultInjectingHostBridge(realBridge, throwOnMainLightApply: true);
            try
            {
                var regCam3 = new CameraSnapshot(new Vector3(77f, 77f, 77f), Vector3.Zero, -33f, 32f, true);
                var failCommit = await api.EditAsync("Fail in 2nd HostDraftActions item", tx =>
                {
                    tx.SetCameraPose(regCam3, registerKeyframe: true);
                    tx.SetMainLightPose(new LightSnapshot(Vector3.One, -Vector3.UnitY), registerKeyframe: true);
                    return ValueTask.CompletedTask;
                }, Token);
                Assert.False(failCommit.Succeeded);
                Assert.True(shell.SceneInspector.HasCameraDraft);
                Assert.Equal(draftCam.LookAt, shell.SceneInspector.CameraPose.LookAt);
                Assert.True(shell.SceneInspector.HasLightDraft);
                Assert.Equal(draftLight.Color, shell.SceneInspector.LightPose.Color);
                Assert.True(shell.SceneInspector.HasSelfShadowDraft);
                Assert.Equal(draftShadow.Distance, shell.SceneInspector.SelfShadowPose.Distance);
                var snapAfterFail = await api.GetSnapshotAsync(Token);
                Assert.Equal(draftCam.LookAt, snapAfterFail.Scene.Camera.LookAt);
            }
            finally
            {
                shell.Workspace.HostBridge = realBridge;
            }

            // Step 5: Same-channel multi-action: draftCam1 then regCam4 -> Undo -> Redo
            var draftCam1 = new CameraSnapshot(new Vector3(11f, 22f, 33f), Vector3.Zero, -41f, 36f, true);
            var regCam4 = new CameraSnapshot(new Vector3(44f, 55f, 66f), new Vector3(0.1f, -0.2f, 0f), -47f, 42f, true);
            var multiRes = await api.EditAsync("Same-channel multi-action", tx =>
            {
                tx.SetCameraPose(draftCam1, registerKeyframe: false);
                tx.SetCameraPose(regCam4, registerKeyframe: true);
                return ValueTask.CompletedTask;
            }, Token);
            Assert.True(multiRes.Succeeded, multiRes.ErrorMessage);
            Assert.False(shell.SceneInspector.HasCameraDraft);
            Assert.Equal(regCam4.LookAt, shell.SceneInspector.CameraPose.LookAt);

            Assert.True(shell.Workspace.Undo());
            Assert.True(shell.SceneInspector.HasCameraDraft);
            Assert.Equal(draftCam.LookAt, shell.SceneInspector.CameraPose.LookAt);

            Assert.True(shell.Workspace.Redo());
            Assert.False(shell.SceneInspector.HasCameraDraft);
            Assert.Equal(regCam4.LookAt, shell.SceneInspector.CameraPose.LookAt);

            return true;
        }, Token);
    }

    private sealed class FaultInjectingHostBridge(IWorkspaceHostBridge inner, bool throwOnMainLightApply) : IWorkspaceHostBridge
    {
        public double CurrentFrame => inner.CurrentFrame;
        public bool IsPlaying => inner.IsPlaying;
        public SelectionSnapshot CaptureSelection() => inner.CaptureSelection();
        public void ApplySelection(SelectionUpdate update, bool publishEvent = false) => inner.ApplySelection(update, publishEvent);
        public IReadOnlyList<PoseDraftSnapshot> CapturePoseDrafts(IReadOnlyList<SceneActorMotion> actors, int frame) => inner.CapturePoseDrafts(actors, frame);
        public Func<Action<bool>> PrepareBonePoseDraft(Guid objectId, int boneIndex, Vector3 translation, Quaternion rotation) => inner.PrepareBonePoseDraft(objectId, boneIndex, translation, rotation);
        public Func<Action<bool>> PrepareClearBonePoseDraft(Guid objectId, int boneIndex) => inner.PrepareClearBonePoseDraft(objectId, boneIndex);
        public Func<Action<bool>> PrepareMorphPoseDraft(Guid objectId, int morphIndex, float weight) => inner.PrepareMorphPoseDraft(objectId, morphIndex, weight);
        public Func<Action<bool>> PrepareClearMorphPoseDraft(Guid objectId, int morphIndex) => inner.PrepareClearMorphPoseDraft(objectId, morphIndex);
        public Action<bool> ApplyBonePoseDraft(Guid objectId, int boneIndex, Vector3 translation, Quaternion rotation) => inner.ApplyBonePoseDraft(objectId, boneIndex, translation, rotation);
        public Action<bool> ClearBonePoseDraft(Guid objectId, int boneIndex) => inner.ClearBonePoseDraft(objectId, boneIndex);
        public Action<bool> ApplyMorphPoseDraft(Guid objectId, int morphIndex, float weight) => inner.ApplyMorphPoseDraft(objectId, morphIndex, weight);
        public Action<bool> ClearMorphPoseDraft(Guid objectId, int morphIndex) => inner.ClearMorphPoseDraft(objectId, morphIndex);
        public CameraSnapshot? CaptureCameraDraft() => inner.CaptureCameraDraft();
        public LightSnapshot? CaptureMainLightDraft() => inner.CaptureMainLightDraft();
        public SelfShadowSnapshot? CaptureSelfShadowDraft() => inner.CaptureSelfShadowDraft();
        public Func<Action<bool>> PrepareCameraDraft(CameraSnapshot pose, bool clearDraft) => inner.PrepareCameraDraft(pose, clearDraft);
        public Func<Action<bool>> PrepareMainLightDraft(LightSnapshot pose, bool clearDraft)
        {
            var innerApply = inner.PrepareMainLightDraft(pose, clearDraft);
            return () =>
            {
                if (throwOnMainLightApply)
                    throw new InvalidOperationException("Injected host draft failure");
                return innerApply();
            };
        }
        public Func<Action<bool>> PrepareSelfShadowDraft(SelfShadowSnapshot pose, bool clearDraft) => inner.PrepareSelfShadowDraft(pose, clearDraft);
        public Func<Action<bool>> PrepareClearSceneDrafts(bool clearCamera, bool clearLight) => inner.PrepareClearSceneDrafts(clearCamera, clearLight);
        public Action<bool> ApplyCameraDraft(CameraSnapshot pose, bool clearDraft) => inner.ApplyCameraDraft(pose, clearDraft);
        public Action<bool> ApplyMainLightDraft(LightSnapshot pose, bool clearDraft)
        {
            if (throwOnMainLightApply)
                throw new InvalidOperationException("Injected host draft failure");
            return inner.ApplyMainLightDraft(pose, clearDraft);
        }
        public Action<bool> ApplySelfShadowDraft(SelfShadowSnapshot pose, bool clearDraft) => inner.ApplySelfShadowDraft(pose, clearDraft);
        public Task SeekAsync(double frame, bool runPhysicsPreRoll, CancellationToken cancellationToken) => inner.SeekAsync(frame, runPhysicsPreRoll, cancellationToken);
    }

    private string WriteTestPmx(string fileName)
    {
        var model = new PmxModel
        {
            Header = new()
            {
                Version = 2, HeaderDataSize = 8, TextEncoding = PmxTextEncoding.Utf8, AdditionalUvCount = 0,
                VertexIndexSize = 1, TextureIndexSize = 1, MaterialIndexSize = 1, BoneIndexSize = 1, MorphIndexSize = 1, RigidBodyIndexSize = 1
            },
            Name = Path.GetFileNameWithoutExtension(fileName), EnglishName = "", Comment = "", EnglishComment = "",
            Textures = [], Faces = [new(0, 1, 2)],
            Materials = [new()
            {
                Name = "mat", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1,
                Ambient = Vector3.Zero, DrawMode = PmxDrawModeFlags.None, EdgeColor = Vector4.Zero, EdgeSize = 1,
                TextureIndex = -1, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Separate, ToonTextureIndex = -1, Memo = "", FaceVertexCount = 3
            }],
            Bones = [new() { Name = "root", EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate }],
            Morphs = [new() { Name = "smile", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Position, PositionOffsets = [new PmxMorph.PositionOffset(0, new Vector3(0, 0.1f, 0))] }],
            DisplayFrames = [], RigidBodies = [], Joints = [], SoftBodies = [],
            Vertices = new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY }.Select(position => new PmxVertex
            {
                Position = position, Normal = Vector3.UnitZ, Uv = Vector2.Zero, AdditionalUvs = [], WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [0, -1, -1, -1], BoneWeights = [1, 0, 0, 0], EdgeScale = 1
            }).ToArray()
        };
        string path = Path.Combine(_directory, fileName);
        File.WriteAllBytes(path, PmxWriter.ToBytes(model));
        return path;
    }

    private sealed class NoPhysicsProvider : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject actor) => new StubPhysics();
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings) => throw new NotSupportedException();
    }

    private sealed class StubPhysics : ICharacterPhysicsBackend
    {
        public string Name => "Stub";
        public IReadOnlyList<string> Diagnostics => Array.Empty<string>();
        public bool SupportsConcurrentIndependentWorlds => true;
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> bodyWorldTransforms) { }
        public void SetKinematicTarget(int bodyIndex, Matrix4x4 worldTransform, float stepSeconds) { }
        public Matrix4x4 GetBodyWorldTransform(int bodyIndex) => Matrix4x4.Identity;
        public void Step(float stepSeconds) { }
        public void Dispose() { }
    }

    public async ValueTask DisposeAsync()
    {
        await Task.Run(session.Dispose).ConfigureAwait(false);
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
