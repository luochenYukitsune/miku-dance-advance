// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Yukiori.Application.MotionEditing;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class TimelineDecoupleRegressionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class NoPhysicsProvider : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject item)
            => throw new InvalidOperationException("Unexpected independent physics backend allocation.");
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings)
            => throw new InvalidOperationException("Unexpected shared physics backend allocation.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void C07_ProjectResolveLightParentTransformMatchesAnimationSession(bool useBoneParent)
    {
        var model = EditedMotionProjectTests.Model();
        var layout = new SceneCompositionEditor();
        var item = layout.Add("actor", Path.GetFullPath("c07-fixture.pmx"), ModelRole.Character, EditedMotionProjectTests.Rest(model));
        layout.SetTransform(item.Id, new(3, 4, 5), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f), 2f);
        item = layout.Objects[0];
        var motion = new VmdMotion
        {
            BoneKeyframes =
            [
                new() { BoneName = "root", Frame = 0 },
                new() { BoneName = "root", Frame = 30, Translation = new(3, 2, 1), Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.7f) }
            ]
        };

        var parent = new SceneLightParent(item.Id, useBoneParent ? 0 : null);
        using var project = new SceneProjectSession(layout, new(),
            [new(item.Id, model, motion, PhysicsEnabled: false)], new NoPhysicsProvider(), cancellationToken: Token);
        using var animation = new SceneAnimationSession(layout.Objects,
            [new(item.Id, model, motion, PhysicsEnabled: false)], _ => throw new InvalidOperationException(), cancellationToken: Token);

        project.Seek(15, Token);
        animation.Seek(15, Token);

        var expected = animation.ResolveLightParentTransform(parent);
        var actual = project.ResolveLightParentTransform(parent);
        Assert.Equal(expected, actual);

        Assert.Throws<ArgumentException>(() => project.ResolveLightParentTransform(new SceneLightParent(Guid.NewGuid(), null)));
    }

    [Fact]
    public void C09_VmdMotionSnapshotIsByteIdenticalToMotionEditorAndSceneTrackEditorExports()
    {
        byte[] boneCurve = Enumerable.Range(0, 64).Select(i => (byte)((i * 7 + 13) % 128)).ToArray();
        byte[] cameraCurve = Enumerable.Range(0, 24).Select(i => (byte)((i * 11 + 5) % 128)).ToArray();
        var sourceBones = new List<VmdBoneKeyframe>
        {
            new()
            {
                BoneName = "root",
                Frame = 0,
                Translation = new(1.25f, -2.5f, 3.75f),
                Rotation = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.3f, -0.4f, 0.5f)),
                Interpolation = boneCurve
            },
            new()
            {
                BoneName = "root",
                Frame = 12,
                Translation = new(-0.5f, 4f, 0.25f),
                Rotation = Quaternion.Identity,
                Interpolation = boneCurve
            }
        };
        var sourceMorphs = new List<VmdMorphKeyframe>
        {
            new() { MorphName = "blink", Frame = 4, Weight = 0.75f },
            new() { MorphName = "blink", Frame = 4, Weight = 0.25f }
        };
        var sourceIk = new List<VmdIkKeyframe>
        {
            new() { Frame = 6, Visible = false, Switches = [new("ik_l", false), new("ik_r", true)] }
        };
        var sourceCameras = new List<VmdCameraKeyframe>
        {
            new()
            {
                Frame = 10,
                Distance = -32.5f,
                Interest = new(0.5f, 10.5f, -1.25f),
                Rotation = new(0.1f, -0.2f, 0.3f),
                ViewAngle = 35,
                Perspective = false,
                Interpolation = cameraCurve
            }
        };
        var sourceLights = new List<VmdLightKeyframe>
        {
            new() { Frame = 3, Color = new(0.6f, 0.5f, 0.4f), Direction = new(-0.5f, -1.0f, 0.5f) }
        };
        var sourceShadows = new List<VmdSelfShadowKeyframe>
        {
            new() { Frame = 9, Mode = 2, Distance = 0.045f }
        };
        var sourceDiagnostics = new List<string> { "diag-1" };

        var source = new VmdMotion
        {
            ModelName = "test-model",
            BoneKeyframes = sourceBones,
            MorphKeyframes = sourceMorphs,
            IkKeyframes = sourceIk,
            CameraKeyframes = sourceCameras,
            LightKeyframes = sourceLights,
            SelfShadowKeyframes = sourceShadows,
            Diagnostics = sourceDiagnostics
        };

        var motionEditor = new MotionEditor(source);
        var sceneTrackEditor = new SceneTrackEditor(source);
        var motionEditorExport = motionEditor.ExportMotion();
        var sceneTrackEditorExport = sceneTrackEditor.ExportMotion();
        var clipboard = sceneTrackEditor.CopySelection([new SceneKeyframeAddress(SceneTrackKind.Camera, 10)]);

        // Mutate original backing lists and arrays to verify deep detachment.
        boneCurve[0] = 0;
        cameraCurve[0] = 0;
        sourceBones.Clear();
        sourceMorphs.Clear();
        sourceIk.Clear();
        sourceCameras.Clear();
        sourceLights.Clear();
        sourceShadows.Clear();
        sourceDiagnostics.Clear();

        static byte[] Serialize(VmdMotion motion)
        {
            using var stream = new MemoryStream();
            VmdWriter.Write(stream, motion);
            return stream.ToArray();
        }

        byte[] motionBytes = Serialize(motionEditorExport);
        byte[] sceneTrackBytes = Serialize(sceneTrackEditorExport);
        byte[] secondExportBytes = Serialize(sceneTrackEditor.ExportMotion());

        Assert.Equal(motionBytes, sceneTrackBytes);
        Assert.Equal(motionBytes, secondExportBytes);
        Assert.Equal(["diag-1"], motionEditorExport.Diagnostics);
        Assert.Equal(["diag-1"], sceneTrackEditorExport.Diagnostics);
        Assert.Equal(10u, clipboard.SourceStartFrame);
        Assert.Equal(13, sceneTrackEditorExport.BoneKeyframes[0].Interpolation[0]);
        Assert.Equal(5, sceneTrackEditorExport.CameraKeyframes[0].Interpolation[0]);
        Assert.Throws<ArgumentNullException>(() => new SceneTrackEditor(null!));
        Assert.Throws<ArgumentNullException>(() => new MotionEditor(null!));
    }

    [Fact]
    public async Task C10_OfflineFrameRunnerRunProjectAsyncRetainsPublicSignatureAndMatchesRunAsync()
    {
        var method = typeof(OfflineFrameRunner).GetMethod(
            nameof(OfflineFrameRunner.RunProjectAsync),
            BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(method);
        Assert.Equal(typeof(Task<OfflineFrameRunResult>), method!.ReturnType);

        var parameters = method.GetParameters();
        Assert.Equal(8, parameters.Length);
        Assert.Equal(("session", typeof(SceneProjectSession), false), (parameters[0].Name, parameters[0].ParameterType, parameters[0].IsOptional));
        Assert.Equal(("plan", typeof(OfflineFramePlan), false), (parameters[1].Name, parameters[1].ParameterType, parameters[1].IsOptional));
        Assert.Equal(("capture", typeof(Func<OfflineFrame, CancellationToken, ValueTask>), false), (parameters[2].Name, parameters[2].ParameterType, parameters[2].IsOptional));
        Assert.Equal(("progress", typeof(IProgress<OfflineFrameProgress>), true), (parameters[3].Name, parameters[3].ParameterType, parameters[3].IsOptional));
        Assert.Equal(("cancellationToken", typeof(CancellationToken), true), (parameters[4].Name, parameters[4].ParameterType, parameters[4].IsOptional));
        Assert.Equal(("sceneInputRequests", typeof(IEnumerable<SceneObjectRenderRequest>), true), (parameters[5].Name, parameters[5].ParameterType, parameters[5].IsOptional));
        Assert.Equal(("overlapCapture", typeof(bool), true), (parameters[6].Name, parameters[6].ParameterType, parameters[6].IsOptional));
        Assert.Equal(("includeExportMetadata", typeof(bool), true), (parameters[7].Name, parameters[7].ParameterType, parameters[7].IsOptional));
        Assert.Null(parameters[3].DefaultValue);
        Assert.Null(parameters[5].DefaultValue);
        Assert.Equal(false, parameters[6].DefaultValue);
        Assert.Equal(false, parameters[7].DefaultValue);

        var model = EditedMotionProjectTests.Model();
        var layout = new SceneCompositionEditor();
        var actor = layout.Add("actor", Path.GetFullPath("c10-fixture.pmx"), ModelRole.Character, EditedMotionProjectTests.Rest(model));
        var motion = new VmdMotion
        {
            BoneKeyframes =
            [
                new() { BoneName = "root", Frame = 0 },
                new() { BoneName = "root", Frame = 10, Translation = new(10, 0, 0) }
            ]
        };

        using var project = new SceneProjectSession(layout, new(),
            [new(actor.Id, model, motion, PhysicsEnabled: false)], new NoPhysicsProvider(), cancellationToken: Token);
        using var animation = new SceneAnimationSession(layout.Objects,
            [new(actor.Id, model, motion, PhysicsEnabled: false)], _ => throw new InvalidOperationException(), cancellationToken: Token);

        var plan = new OfflineFramePlan(64, 48, new(30), 0, 5);
        var projectVertices = new List<Vector3>();
        var animationVertices = new List<Vector3>();

        var projectResult = await OfflineFrameRunner.RunProjectAsync(project, plan, (frame, _) =>
        {
            projectVertices.Add(frame.Scene.Surface.Snapshot.Vertices[0].Position);
            return ValueTask.CompletedTask;
        }, cancellationToken: Token);

        var animationResult = await OfflineFrameRunner.RunAsync(animation, plan, (frame, _) =>
        {
            animationVertices.Add(frame.Scene.Surface.Snapshot.Vertices[0].Position);
            return ValueTask.CompletedTask;
        }, cancellationToken: Token);

        Assert.Equal(animationResult, projectResult);
        Assert.Equal(animationVertices, projectVertices);
    }

    [Fact]
    public void C11_SceneMotionDetachmentPreservesPublicNamespaceContractAndRoundTripBehavior()
    {
        Assert.Equal("Yukiori.Application", typeof(SceneMotionDetachment).Namespace);
        Assert.Equal("Yukiori.Application", typeof(SceneDetachedOutsideParent).Namespace);
        Assert.Equal("Yukiori.Application", typeof(SceneDetachedMatrixConverter).Namespace);

        var loadMethod = typeof(PmxCharacterLoader).GetMethod(
            nameof(PmxCharacterLoader.Load),
            BindingFlags.Public | BindingFlags.Static | BindingFlags.ExactBinding,
            null,
            [
                typeof(Stream),
                typeof(Stream),
                typeof(SceneMotionDetachment),
                typeof(int),
                typeof(IReadOnlyList<VmdNameOverride>),
                typeof(PmxReadOptions)
            ],
            null);
        Assert.NotNull(loadMethod);
        var detachmentParam = loadMethod!.GetParameters()[2];
        Assert.Equal("detachment", detachmentParam.Name);
        Assert.True(detachmentParam.IsOptional);
        Assert.Null(detachmentParam.DefaultValue);

        var offset = Matrix4x4.CreateTranslation(1.5f, -2.25f, 3.75f);
        var parent = new SceneDetachedOutsideParent(Guid.NewGuid(), "hand", Guid.NewGuid(), "grip", offset);
        var detachment = new SceneMotionDetachment(["boneA"], ["morphA"], ["ikA"], [parent]);
        Assert.False(detachment.IsEmpty);

        string json = JsonSerializer.Serialize(detachment);
        var restored = JsonSerializer.Deserialize<SceneMotionDetachment>(json);
        Assert.NotNull(restored);
        Assert.Equal(detachment.BoneNames, restored!.BoneNames);
        Assert.Equal(detachment.MorphNames, restored.MorphNames);
        Assert.Equal(detachment.IkNames, restored.IkNames);
        Assert.Equal(detachment.OutsideParents, restored.OutsideParents);

        var filtered = detachment.Filter(new VmdMotion
        {
            BoneKeyframes = [new() { BoneName = "boneA", Frame = 1 }, new() { BoneName = "boneB", Frame = 2 }],
            MorphKeyframes = [new() { MorphName = "morphA", Frame = 1 }, new() { MorphName = "morphB", Frame = 2 }],
            IkKeyframes = [new() { Frame = 3, Switches = [new("ikA", true), new("ikB", false)] }]
        });
        Assert.Equal("boneB", Assert.Single(filtered.BoneKeyframes).BoneName);
        Assert.Equal("morphB", Assert.Single(filtered.MorphKeyframes).MorphName);
        Assert.Equal("ikB", Assert.Single(Assert.Single(filtered.IkKeyframes).Switches).BoneName);
    }
}
