// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Yukiori.Core;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class ModernV2ProjectWiringTests
{
    [Fact]
    public void SceneLightingExposureEvRoundTripsThroughApplicationPersistence()
    {
        var editor = new SceneLightingEditor();
        editor.UpdateSettings(new SceneLightingSettings(EnvironmentStrength: 1.5f, ExposureEv: -1.25f));
        string sidecar = editor.SerializeSidecar();

        var reloaded = new SceneLightingEditor();
        Assert.True(reloaded.TryLoadSidecar(sidecar, out string? error), error);
        Assert.Equal(-1.25f, reloaded.Settings.ExposureEv);
        Assert.Equal(1.5f, reloaded.Settings.EnvironmentStrength);
    }

    [Fact]
    public void ModernV2OriginalFrameOptionsPreserveToneMappingExposureFeedbackShadowAndFeatureControls()
    {
        var options = new OriginalFrameOptions(
            OriginalAlphaBlendMode.Normal,
            WriteDepth: true,
            Transp: false,
            PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = new ModernV2Options(
                ToneMapping: ModernV2ToneMappingMode.AgX,
                ExposureEv: 0.6f,
                Shadow: new ModernV2ShadowOptions(
                    EnableHairOnFaceShadow: true,
                    HairOnFaceShadowStrength: 0.7f,
                    EnableContactShadow: true,
                    ContactShadowStrength: 0.8f),
                LightingFeedback: new ModernV2LightingFeedbackOptions(
                    ChromaticAmbientTintStrength: 0.9f),
                Features: new ModernV2FeatureOptions(
                    EnableEyeOverHairStencil: true,
                    EyeOverHairOpacity: 0.5f))
        };

        Assert.Equal(RenderPipelineMode.ModernV2, options.PipelineMode);
        Assert.NotNull(options.ModernV2);
        Assert.Equal(ModernV2ToneMappingMode.AgX, options.ModernV2!.ToneMapping);
        Assert.Equal(0.6f, options.ModernV2.ExposureEv);
        Assert.Equal(0.9f, options.ModernV2.EffectiveLightingFeedback.ChromaticAmbientTintStrength);
        Assert.True(options.ModernV2.EffectiveShadow.EnableHairOnFaceShadow);
        Assert.Equal(0.7f, options.ModernV2.EffectiveShadow.HairOnFaceShadowStrength);
        Assert.True(options.ModernV2.EffectiveShadow.EnableContactShadow);
        Assert.Equal(0.8f, options.ModernV2.EffectiveShadow.ContactShadowStrength);
        Assert.True(options.ModernV2.EffectiveFeatures.EnableEyeOverHairStencil);
        Assert.Equal(0.5f, options.ModernV2.EffectiveFeatures.EyeOverHairOpacity);
    }

    [Fact]
    public void ProjectSceneAssemblerIncrementalSmoothNormalsTracksMixedModelWorldAndPoseChanges()
    {
        var cacheType = typeof(ProjectSceneAssembler).GetNestedType("CompositionCache", BindingFlags.NonPublic)!;
        var composeMethod = cacheType.GetMethod("Compose", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var cache = Activator.CreateInstance(cacheType, [null])!;
        OriginalFrameScene Compose(OriginalFrameScene? baseline, Guid[] ids, OriginalFrameScene[] sources, params OriginalFrameScene[] frames)
        {
            try { return (OriginalFrameScene)composeMethod.Invoke(cache, [baseline, ids, sources, frames, Vector3.One, Vector3.UnitY])!; }
            catch (TargetInvocationException error) when (error.InnerException is not null)
            { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
        }

        OriginalFrameScene MakeTriangleFrame(Vector3 normal, SceneSmoothNormals? smoothNormals)
        {
            SceneVertex[] verts =
            [
                new(new(0, 0, 0), normal, Vector2.Zero),
                new(new(1, 0, 0), normal, Vector2.UnitX),
                new(new(0, 1, 0), normal, Vector2.UnitY),
            ];
            uint[] indices = [0, 1, 2];
            var snap = new SceneSnapshot(
                verts,
                indices,
                [new SceneMaterial("mat", 0, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 1f)],
                smoothNormals: smoothNormals);
            var outline = new OriginalOutlineData(
                verts.Select(v => new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 1f, 0)),
                [new OriginalOutlineMaterial(1f, Vector4.One)]);
            var outlineOpts = new OriginalOutlineOptions(Vector4.UnitW, Matrix4x4.Identity, Vector3.UnitZ, 30f, 1f);
            return new OriginalFrameScene(new OriginalStyleScene(snap, [new OriginalStyleMaterialBinding(Vector3.One)]), outline, outlineOpts);
        }

        OriginalFrameScene Reframe(OriginalFrameScene source, SceneSnapshot snapshot)
            => new(new OriginalStyleScene(snapshot, source.Surface.Materials, source.Surface.Profile), source.Outline, source.OutlineOptions, materials: source.Materials);

        var smoothA = new SceneSmoothNormals([Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ]);
        var actorA = MakeTriangleFrame(Vector3.UnitZ, smoothA);
        var actorB = MakeTriangleFrame(Vector3.UnitY, smoothNormals: null);

        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid()];
        OriginalFrameScene[] sources = [actorA, actorB];

        var baseline = Compose(null, ids, sources, actorA, actorB);
        Assert.NotNull(baseline.Surface.Snapshot.SmoothNormals);
        Assert.Equal(Vector3.UnitZ, baseline.Surface.Snapshot.SmoothNormals!.Normals[0]);
        Assert.True(Vector3.Distance(Vector3.UnitY, baseline.Surface.Snapshot.SmoothNormals.Normals[3]) < 1e-4f);

        // (a) Rotating Actor B (World change only, SmoothNormals == null) must update Actor B's slice in combined SmoothNormals.
        var worldRot = Matrix4x4.CreateRotationZ(-MathF.PI * 0.5f);
        var actorBRotated = Reframe(actorB, actorB.Surface.Snapshot.WithWorld(worldRot));
        var afterRotate = Compose(baseline, ids, sources, actorA, actorBRotated);
        Assert.NotNull(afterRotate.Surface.Snapshot.SmoothNormals);
        Assert.Equal(Vector3.UnitZ, afterRotate.Surface.Snapshot.SmoothNormals!.Normals[0]);
        Assert.True(Vector3.Distance(Vector3.UnitX, afterRotate.Surface.Snapshot.SmoothNormals.Normals[3]) < 1e-4f);

        // (b) Updating Actor B's vertex normals with unchanged World (sameWorld == true) must also update Actor B's slice.
        var deformedVerts = actorBRotated.Surface.Snapshot.Vertices.ToArray();
        for (int i = 0; i < deformedVerts.Length; i++)
            deformedVerts[i] = deformedVerts[i] with { Position = deformedVerts[i].Position + new Vector3(0.1f, 0f, 0f), Normal = Vector3.UnitZ };
        var actorBDeformed = Reframe(actorBRotated, actorBRotated.Surface.Snapshot.WithDeformedVertices(deformedVerts));
        var afterDeform = Compose(afterRotate, ids, sources, actorA, actorBDeformed);
        Assert.NotNull(afterDeform.Surface.Snapshot.SmoothNormals);
        Assert.Equal(Vector3.UnitZ, afterDeform.Surface.Snapshot.SmoothNormals!.Normals[0]);
        Assert.True(Vector3.Distance(Vector3.UnitZ, afterDeform.Surface.Snapshot.SmoothNormals.Normals[3]) < 1e-4f);
    }
}
