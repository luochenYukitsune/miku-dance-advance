// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Vortice.D3DCompiler;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class ClusteredLightingAndPathTracingMathTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void DepthSlicingCoversNearToFarMonotonicallyAndRoundTrips(bool orthographic, bool leftHanded)
    {
        float near = 0.25f, far = 250f;
        int gridZ = 24;
        float prevFar = near;
        for (int z = 0; z < gridZ; z++)
        {
            var (dNear, dFar) = ClusteredLightingMath.SliceDepthBounds(z, near, far, gridZ, orthographic);
            Assert.True(dFar > dNear, $"Slice {z}: {dNear}..{dFar}");
            Assert.InRange(MathF.Abs(dNear - prevFar), 0f, 1e-4f);
            float mid = orthographic ? 0.5f * (dNear + dFar) : MathF.Sqrt(dNear * dFar);
            Assert.Equal(z, ClusteredLightingMath.SliceFromViewDepth(mid, near, far, gridZ, orthographic));
            prevFar = dFar;
        }
        Assert.InRange(MathF.Abs(prevFar - far), 0f, 1e-3f);
        Assert.Equal(0, ClusteredLightingMath.SliceFromViewDepth(near * 0.5f, near, far, gridZ, orthographic));
        Assert.Equal(gridZ - 1, ClusteredLightingMath.SliceFromViewDepth(far * 2f, near, far, gridZ, orthographic));
        _ = leftHanded;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void BuiltClusterAabbsTightlyContainSampledFrustumFragments(bool orthographic, bool leftHanded)
    {
        var camera = new SceneCamera(
            Eye: new Vector3(1.5f, 3.0f, leftHanded ? -15f : 15f),
            Target: new Vector3(0.5f, 2.0f, 0f),
            Up: Vector3.UnitY,
            OrthographicHeight: 16f,
            Near: 0.5f,
            Far: 100f,
            VerticalFovDegrees: orthographic ? null : 45f,
            LeftHanded: leftHanded)
        {
            ProjectionJitterPixels = new Vector2(0.25f, -0.15f),
        };

        int width = 1280, height = 720;
        var grid = ClusterGridDimensions.Default;
        var aabbs = ClusteredLightingMath.BuildAllClusterAabbs(grid, camera, width, height);
        Assert.Equal(grid.TotalClusters, aabbs.Length);

        var view = ClusteredLightingMath.CreateViewMatrix(camera);
        var proj = ClusteredLightingMath.CreateProjectionMatrix(camera, width, height);
        Assert.True(Matrix4x4.Invert(view * proj, out var invViewProj));

        // Sample interior points across the frustum and confirm each fragment's view-space position
        // falls inside the AABB of the cluster chosen by ClusterIndexForFragment.
        foreach (int cx in new[] { 0, 5, 11, 15 })
        foreach (int cy in new[] { 0, 3, 6, 8 })
        foreach (int cz in new[] { 0, 5, 12, 23 })
        {
            float px = (cx + 0.5f) / grid.X * width;
            float py = (cy + 0.5f) / grid.Y * height;
            float ndcX = (px / width) * 2f - 1f;
            float ndcY = 1f - (py / height) * 2f;

            var (dNear, dFar) = ClusteredLightingMath.SliceDepthBounds(cz, camera.Near, camera.Far, grid.Z, orthographic);
            float midDepth = orthographic ? 0.5f * (dNear + dFar) : MathF.Sqrt(dNear * dFar);
            float viewZ = leftHanded ? midDepth : -midDepth;

            // Project a point on that viewZ plane to clip space to recover exact NDC Z.
            var clipProbe = Vector4.Transform(new Vector4(0, 0, viewZ, 1), proj);
            float ndcZ = clipProbe.Z / clipProbe.W;
            var worldH = Vector4.Transform(new Vector4(ndcX, ndcY, ndcZ, 1), invViewProj);
            Vector3 worldPos = new Vector3(worldH.X, worldH.Y, worldH.Z) / worldH.W;
            Vector3 viewPos = Vector3.Transform(worldPos, view);

            int clusterIdx = ClusteredLightingMath.ClusterIndexForFragment(
                px, py, worldPos, width, height, grid, view, camera.Near, camera.Far, leftHanded, orthographic);
            Assert.Equal(grid.ClusterIndex(cx, cy, cz), clusterIdx);

            var aabb = aabbs[clusterIdx];
            const float eps = 1e-3f;
            Assert.True(viewPos.X >= aabb.Min.X - eps && viewPos.X <= aabb.Max.X + eps, $"X {viewPos.X} outside [{aabb.Min.X}, {aabb.Max.X}]");
            Assert.True(viewPos.Y >= aabb.Min.Y - eps && viewPos.Y <= aabb.Max.Y + eps, $"Y {viewPos.Y} outside [{aabb.Min.Y}, {aabb.Max.Y}]");
            Assert.True(viewPos.Z >= aabb.Min.Z - eps && viewPos.Z <= aabb.Max.Z + eps, $"Z {viewPos.Z} outside [{aabb.Min.Z}, {aabb.Max.Z}]");
        }
    }

    [Fact]
    public void ClusteredLightCullingHasZeroFalseNegativesAndCullsOutOfRangeLights()
    {
        var camera = new SceneCamera(new Vector3(0, 2, -20), new Vector3(0, 2, 0), Vector3.UnitY, 20f, 0.5f, 80f, VerticalFovDegrees: 45f, LeftHanded: true);
        int width = 640, height = 360;
        var grid = ClusterGridDimensions.Default;
        var view = ClusteredLightingMath.CreateViewMatrix(camera);
        var aabbs = ClusteredLightingMath.BuildAllClusterAabbs(grid, camera, width, height);

        var directional = new NativeSceneLight(Guid.NewGuid(), "dir", SceneLightKind.Directional, Vector3.Zero, Quaternion.Identity, Vector3.One, 1f, 10f);
        var nearLeftPoint = new NativeSceneLight(Guid.NewGuid(), "pt-left", SceneLightKind.Point, new Vector3(-6, 2, -10), Quaternion.Identity, Vector3.One, 2f, 4f);
        var farRightSpot = new NativeSceneLight(Guid.NewGuid(), "spot-right", SceneLightKind.Spot, new Vector3(8, 3, 15),
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI), Vector3.One, 3f, 8f, 0.2f, 0.45f);
        var centerArea = new NativeSceneLight(Guid.NewGuid(), "area", SceneLightKind.Area, new Vector3(0, 2, 0),
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI), Vector3.One, 2f, 5f, AreaSize: new Vector2(3f, 2f));

        NativeSceneLight[] nativeLights = [directional, nearLeftPoint, farRightSpot, centerArea];
        ClusterLightEntry[] entries = nativeLights.Select(ClusteredLightingMath.FromNativeLight).ToArray();
        var (ranges, indices) = ClusteredLightingMath.CullLights(grid, aabbs, view, entries);

        int dirClusters = 0, pointClusters = 0, spotClusters = 0, areaClusters = 0;
        for (int c = 0; c < grid.TotalClusters; c++)
        {
            var r = ranges[c];
            for (uint k = 0; k < r.Count; k++)
            {
                uint li = indices[r.Offset + k];
                if (li == 0) dirClusters++;
                else if (li == 1) pointClusters++;
                else if (li == 2) spotClusters++;
                else if (li == 3) areaClusters++;
            }
        }

        // Directional hits all clusters; local lights hit a strict non-empty subset.
        Assert.Equal(grid.TotalClusters, dirClusters);
        Assert.InRange(pointClusters, 1, grid.TotalClusters / 2);
        Assert.InRange(spotClusters, 1, grid.TotalClusters / 2);
        Assert.InRange(areaClusters, 1, grid.TotalClusters / 2);

        // Zero false negatives: sample world positions across the scene and verify every affecting light is in its cluster.
        var proj = ClusteredLightingMath.CreateProjectionMatrix(camera, width, height);
        var vp = view * proj;
        for (int ix = -8; ix <= 8; ix += 2)
        for (int iy = 0; iy <= 4; iy += 2)
        for (int iz = -12; iz <= 18; iz += 3)
        {
            var wp = new Vector3(ix, iy, iz);
            var clip = Vector4.Transform(new Vector4(wp, 1), vp);
            if (clip.W <= 0) continue;
            float ndcX = clip.X / clip.W, ndcY = clip.Y / clip.W, ndcZ = clip.Z / clip.W;
            if (ndcX < -1 || ndcX > 1 || ndcY < -1 || ndcY > 1 || ndcZ < 0 || ndcZ > 1) continue;
            float px = (ndcX * 0.5f + 0.5f) * width;
            float py = (0.5f - ndcY * 0.5f) * height;
            int clusterIdx = ClusteredLightingMath.ClusterIndexForFragment(
                px, py, wp, width, height, grid, view, camera.Near, camera.Far, camera.LeftHanded, false);

            var r = ranges[clusterIdx];
            var assigned = new HashSet<uint>();
            for (uint k = 0; k < r.Count; k++) assigned.Add(indices[r.Offset + k]);

            for (int li = 0; li < entries.Length; li++)
            {
                float dist = Vector3.Distance(wp, entries[li].WorldPosition);
                bool withinBound = entries[li].Kind == SceneLightKind.Directional
                    || dist <= entries[li].Range + entries[li].AreaExtent;
                if (entries[li].Kind == SceneLightKind.Spot && withinBound && dist > 1e-4f)
                {
                    float cosA = Vector3.Dot(Vector3.Normalize(wp - entries[li].WorldPosition), entries[li].WorldDirection);
                    withinBound = cosA >= MathF.Cos(entries[li].OuterConeRadians);
                }
                if (withinBound)
                    Assert.Contains((uint)li, assigned);
            }
        }
    }

    [Fact]
    public void PathTracingHistoryKeyDetectsEveryResetTriggerAndRetainsStationaryFrames()
    {
        var baseFrame = CreateUnitTestFrame();
        var options = new PathTracingOptions(
            ShadingMode: PathTracingShadingMode.ToonHybrid,
            SamplesPerFrame: 2,
            MaxBounces: 4,
            ProgressiveAccumulation: true,
            MaxAccumulatedFrames: 128,
            FireflyClamp: 10f,
            Denoiser: RayGiDenoiser.TemporalSpatial,
            UseHardwareRayTracing: true);

        var key0 = PathTracingHistoryKey.Create(baseFrame, 640, 360, options);
        Assert.Equal("FirstFrame", PathTracingHistoryKey.EvaluateResetReason(null, key0, explicitReset: false));
        Assert.Null(PathTracingHistoryKey.EvaluateResetReason(key0, key0, explicitReset: false));

        // Changing SamplesPerFrame / MaxAccumulatedFrames / Denoiser alone does NOT reset history.
        var tweakedNonReset = options with { SamplesPerFrame = 4, MaxAccumulatedFrames = 256, Denoiser = RayGiDenoiser.Spatial };
        var keyNonReset = PathTracingHistoryKey.Create(baseFrame, 640, 360, tweakedNonReset);
        Assert.Null(PathTracingHistoryKey.EvaluateResetReason(key0, keyNonReset, explicitReset: false));

        // Explicit reset & Progressive disabled
        Assert.Equal("ExplicitReset", PathTracingHistoryKey.EvaluateResetReason(key0, key0, explicitReset: true));
        var keyNoProg = PathTracingHistoryKey.Create(baseFrame, 640, 360, options with { ProgressiveAccumulation = false });
        Assert.Equal("ProgressiveDisabled", PathTracingHistoryKey.EvaluateResetReason(key0, keyNoProg, explicitReset: false));

        // Resize, Generation, CameraCut
        Assert.Equal("Resized", PathTracingHistoryKey.EvaluateResetReason(key0, PathTracingHistoryKey.Create(baseFrame, 641, 360, options), false));
        Assert.Equal("GenerationChanged", PathTracingHistoryKey.EvaluateResetReason(key0, PathTracingHistoryKey.Create(baseFrame, 640, 360, options with { HistoryGeneration = 1 }), false));
        Assert.Equal("CameraCut", PathTracingHistoryKey.EvaluateResetReason(key0, PathTracingHistoryKey.Create(baseFrame, 640, 360, options with { CameraCutKey = 2 }), false));

        // Structural path-tracing parameter changes
        Assert.Equal("SettingsChanged", PathTracingHistoryKey.EvaluateResetReason(key0, PathTracingHistoryKey.Create(baseFrame, 640, 360, options with { ShadingMode = PathTracingShadingMode.Physical }), false));
        Assert.Equal("SettingsChanged", PathTracingHistoryKey.EvaluateResetReason(key0, PathTracingHistoryKey.Create(baseFrame, 640, 360, options with { MaxBounces = 6 }), false));
        Assert.Equal("SettingsChanged", PathTracingHistoryKey.EvaluateResetReason(key0, PathTracingHistoryKey.Create(baseFrame, 640, 360, options with { FireflyClamp = 20f }), false));
        Assert.Equal("SettingsChanged", PathTracingHistoryKey.EvaluateResetReason(key0, PathTracingHistoryKey.Create(baseFrame, 640, 360, options with { UseHardwareRayTracing = false }), false));

        // Camera change
        var movedCamera = baseFrame.Surface.Snapshot.Camera with { Eye = new Vector3(1, 2, -10) };
        var movedCamFrame = new OriginalFrameScene(baseFrame.Surface,
            options: baseFrame.Options! with { CameraOverride = movedCamera }, materials: baseFrame.Materials, lighting: baseFrame.Lighting);
        Assert.Equal("CameraChanged", PathTracingHistoryKey.EvaluateResetReason(key0, PathTracingHistoryKey.Create(movedCamFrame, 640, 360, options), false));

        // Geometry change (deformed vertex)
        var verts = baseFrame.Surface.Snapshot.Vertices.ToArray();
        verts[0] = verts[0] with { Position = verts[0].Position + new Vector3(0.1f, 0, 0) };
        var deformed = baseFrame.Surface.Snapshot.WithDeformedVertices(verts);
        var deformedFrame = new OriginalFrameScene(new OriginalStyleScene(deformed, baseFrame.Surface.Materials, baseFrame.Surface.Profile),
            options: baseFrame.Options, materials: baseFrame.Materials, lighting: baseFrame.Lighting);
        Assert.Equal("SceneGeometryChanged", PathTracingHistoryKey.EvaluateResetReason(key0, PathTracingHistoryKey.Create(deformedFrame, 640, 360, options), false));

        // Material change
        var tintedMats = baseFrame.Surface.Snapshot.Materials.Select(m => m with { Diffuse = new Vector4(0.2f, 0.8f, 0.3f, 1f) }).ToArray();
        var tintedFrame = new OriginalFrameScene(new OriginalStyleScene(baseFrame.Surface.Snapshot.WithMaterials(tintedMats), baseFrame.Surface.Materials, baseFrame.Surface.Profile),
            options: baseFrame.Options, materials: baseFrame.Materials, lighting: baseFrame.Lighting);
        Assert.Equal("SceneMaterialChanged", PathTracingHistoryKey.EvaluateResetReason(key0, PathTracingHistoryKey.Create(tintedFrame, 640, 360, options), false));

        // Lighting change
        var lightId = Guid.NewGuid();
        var receiverObjA = Guid.NewGuid();
        var receiverObjB = Guid.NewGuid();
        var pointLight = new NativeSceneLight(lightId, "L", SceneLightKind.Point, new Vector3(0, 2, -2), Quaternion.Identity, Vector3.One, 2f, 10f);
        var litFrame = new OriginalFrameScene(baseFrame.Surface, options: baseFrame.Options, materials: baseFrame.Materials,
            lighting: new SceneLightingSnapshot([pointLight]));
        Assert.Equal("LightingChanged", PathTracingHistoryKey.EvaluateResetReason(key0, PathTracingHistoryKey.Create(litFrame, 640, 360, options), false));

        // Per-light receiver mask changes on material flags and on lights both invalidate history.
        var keyLit = PathTracingHistoryKey.Create(litFrame, 640, 360, options);
        var materialReceiverFrame = new OriginalFrameScene(baseFrame.Surface, options: baseFrame.Options,
            materials: [baseFrame.Materials[0] with { LightReceiverObjectId = receiverObjA }],
            lighting: litFrame.Lighting);
        Assert.Equal("SceneMaterialChanged", PathTracingHistoryKey.EvaluateResetReason(keyLit, PathTracingHistoryKey.Create(materialReceiverFrame, 640, 360, options), false));

        var lightReceiverIncludeA = new OriginalFrameScene(baseFrame.Surface, options: baseFrame.Options, materials: baseFrame.Materials,
            lighting: new SceneLightingSnapshot([pointLight with { Receivers = new SceneLightReceivers(SceneLightReceiverMode.Include, [receiverObjA]) }]));
        var keyIncludeA = PathTracingHistoryKey.Create(lightReceiverIncludeA, 640, 360, options);
        Assert.Equal("LightingChanged", PathTracingHistoryKey.EvaluateResetReason(keyLit, keyIncludeA, false));

        var lightReceiverIncludeB = new OriginalFrameScene(baseFrame.Surface, options: baseFrame.Options, materials: baseFrame.Materials,
            lighting: new SceneLightingSnapshot([pointLight with { Receivers = new SceneLightReceivers(SceneLightReceiverMode.Include, [receiverObjB]) }]));
        Assert.Equal("LightingChanged", PathTracingHistoryKey.EvaluateResetReason(keyIncludeA, PathTracingHistoryKey.Create(lightReceiverIncludeB, 640, 360, options), false));

        var lightReceiverExcludeA = new OriginalFrameScene(baseFrame.Surface, options: baseFrame.Options, materials: baseFrame.Materials,
            lighting: new SceneLightingSnapshot([pointLight with { Receivers = new SceneLightReceivers(SceneLightReceiverMode.Exclude, [receiverObjA]) }]));
        Assert.Equal("LightingChanged", PathTracingHistoryKey.EvaluateResetReason(keyIncludeA, PathTracingHistoryKey.Create(lightReceiverExcludeA, 640, 360, options), false));

        // Background change
        var bgFrame = new OriginalFrameScene(baseFrame.Surface,
            options: baseFrame.Options! with { BackgroundColor = new Vector4(0.5f, 0.5f, 0.5f, 1f) }, materials: baseFrame.Materials, lighting: baseFrame.Lighting);
        Assert.Equal("BackgroundChanged", PathTracingHistoryKey.EvaluateResetReason(key0, PathTracingHistoryKey.Create(bgFrame, 640, 360, options), false));

        // Interactive downsampling -> non-interactive full sampling resets history; same-budget or reverse does not.
        var interactiveDownsampled = PathTracingHistoryKey.Create(baseFrame, 640, 360, options with { SamplesPerFrame = 4, InteractiveSamplesPerFrame = 1, Interactive = true });
        var fullNonInteractive = PathTracingHistoryKey.Create(baseFrame, 640, 360, options with { SamplesPerFrame = 4, InteractiveSamplesPerFrame = 1, Interactive = false });
        Assert.True(interactiveDownsampled.InteractiveDownsampled);
        Assert.False(fullNonInteractive.InteractiveDownsampled);
        Assert.Equal(PathTracingHistoryKey.InteractiveSampleUpgradeResetReason, PathTracingHistoryKey.EvaluateResetReason(interactiveDownsampled, fullNonInteractive, false));
        Assert.Null(PathTracingHistoryKey.EvaluateResetReason(interactiveDownsampled, interactiveDownsampled, false));
        Assert.Null(PathTracingHistoryKey.EvaluateResetReason(fullNonInteractive, interactiveDownsampled, false));
    }

    [Fact]
    public void D3D12PathTracingHistoryDecisionResetsCappedInteractiveHistoryAndConvergesCleanly()
    {
        var baseFrame = CreateUnitTestFrame();

        // 1) MaxAccumulatedFrames = 1: interactive 1 spp reaches cap, release to 4 spp MUST reset and trace.
        var cap1Full = new PathTracingOptions(
            ShadingMode: PathTracingShadingMode.Physical,
            SamplesPerFrame: 4,
            MaxBounces: 4,
            ProgressiveAccumulation: true,
            MaxAccumulatedFrames: 1,
            InteractiveSamplesPerFrame: 1);
        var cap1Interactive = cap1Full with { Interactive = true };

        var f1 = D3D12PathTracingRenderer.EvaluateFrameHistory(baseFrame, 320, 180, cap1Interactive, capture: false, committedKey: null, committedAccumulatedFrames: 0);
        Assert.True(f1.ResetHistory);
        Assert.Equal("FirstFrame", f1.ResetReason);
        Assert.False(f1.AlreadyConverged);
        Assert.Equal(1, f1.EffectiveSamplesPerFrame);
        Assert.Equal(1, f1.NextAccumulatedFrames);
        Assert.True(f1.NextCommittedKey.InteractiveDownsampled);

        var f2 = D3D12PathTracingRenderer.EvaluateFrameHistory(baseFrame, 320, 180, cap1Full, capture: false, f1.NextCommittedKey, f1.NextAccumulatedFrames);
        Assert.True(f2.ResetHistory);
        Assert.Equal(PathTracingHistoryKey.InteractiveSampleUpgradeResetReason, f2.ResetReason);
        Assert.False(f2.AlreadyConverged);
        Assert.Equal(4, f2.EffectiveSamplesPerFrame);
        Assert.Equal(0, f2.PreviousAccumulatedFrames);
        Assert.Equal(1, f2.NextAccumulatedFrames);
        Assert.False(f2.NextCommittedKey.InteractiveDownsampled);

        // Subsequent stationary full-sample request at cap must converge and skip tracing cleanly.
        var f3 = D3D12PathTracingRenderer.EvaluateFrameHistory(baseFrame, 320, 180, cap1Full, capture: false, f2.NextCommittedKey, f2.NextAccumulatedFrames);
        Assert.False(f3.ResetHistory);
        Assert.Null(f3.ResetReason);
        Assert.True(f3.AlreadyConverged);
        Assert.Equal(4, f3.EffectiveSamplesPerFrame);
        Assert.Equal(1, f3.NextAccumulatedFrames);

        // Non-interactive camera change with MaxAccumulatedFrames = 1 must trace full samples immediately.
        var movedCamera = baseFrame.Surface.Snapshot.Camera with { Eye = new Vector3(2, 10, -45) };
        var movedFrame = new OriginalFrameScene(baseFrame.Surface,
            options: baseFrame.Options! with { CameraOverride = movedCamera }, materials: baseFrame.Materials, lighting: baseFrame.Lighting);
        var movedSingle = D3D12PathTracingRenderer.EvaluateFrameHistory(movedFrame, 320, 180, cap1Full, capture: false, f3.NextCommittedKey, f3.NextAccumulatedFrames);
        Assert.True(movedSingle.ResetHistory);
        Assert.Equal("CameraChanged", movedSingle.ResetReason);
        Assert.False(movedSingle.AlreadyConverged);
        Assert.Equal(4, movedSingle.EffectiveSamplesPerFrame);

        // 2) Multi-frame cap (MaxAccumulatedFrames = 3): interactive frames reach cap 3, stay capped on extra
        // interactive frames, then release resets and converges 1 -> 2 -> 3 at full 4 spp before stopping.
        var cap3Full = cap1Full with { MaxAccumulatedFrames = 3 };
        var cap3Interactive = cap3Full with { Interactive = true };
        PathTracingHistoryKey? committedKey = null;
        int accumulated = 0;
        for (int i = 1; i <= 3; i++)
        {
            var step = D3D12PathTracingRenderer.EvaluateFrameHistory(baseFrame, 320, 180, cap3Interactive, capture: false, committedKey, accumulated);
            Assert.False(step.AlreadyConverged);
            Assert.Equal(1, step.EffectiveSamplesPerFrame);
            Assert.Equal(i, step.NextAccumulatedFrames);
            Assert.True(step.NextCommittedKey.InteractiveDownsampled);
            committedKey = step.NextCommittedKey;
            accumulated = step.NextAccumulatedFrames;
        }

        // Extra stationary interactive frame at cap skips tracing while preserving downsampled provenance.
        var cappedInteractive = D3D12PathTracingRenderer.EvaluateFrameHistory(baseFrame, 320, 180, cap3Interactive, capture: false, committedKey, accumulated);
        Assert.True(cappedInteractive.AlreadyConverged);
        Assert.True(cappedInteractive.NextCommittedKey.InteractiveDownsampled);
        committedKey = cappedInteractive.NextCommittedKey;
        accumulated = cappedInteractive.NextAccumulatedFrames;

        // Release to full sampling resets capped interactive history and converges cleanly to cap 3.
        for (int i = 1; i <= 3; i++)
        {
            var step = D3D12PathTracingRenderer.EvaluateFrameHistory(baseFrame, 320, 180, cap3Full, capture: false, committedKey, accumulated);
            Assert.Equal(i == 1, step.ResetHistory);
            Assert.Equal(i == 1 ? PathTracingHistoryKey.InteractiveSampleUpgradeResetReason : null, step.ResetReason);
            Assert.False(step.AlreadyConverged);
            Assert.Equal(4, step.EffectiveSamplesPerFrame);
            Assert.Equal(i, step.NextAccumulatedFrames);
            Assert.False(step.NextCommittedKey.InteractiveDownsampled);
            committedKey = step.NextCommittedKey;
            accumulated = step.NextAccumulatedFrames;
        }

        // Converged full-sample history remains clean across a stationary interactive click + release.
        var stationaryClick = D3D12PathTracingRenderer.EvaluateFrameHistory(baseFrame, 320, 180, cap3Interactive, capture: false, committedKey, accumulated);
        Assert.False(stationaryClick.ResetHistory);
        Assert.True(stationaryClick.AlreadyConverged);
        Assert.False(stationaryClick.NextCommittedKey.InteractiveDownsampled);

        var stationaryRelease = D3D12PathTracingRenderer.EvaluateFrameHistory(baseFrame, 320, 180, cap3Full, capture: false, stationaryClick.NextCommittedKey, stationaryClick.NextAccumulatedFrames);
        Assert.False(stationaryRelease.ResetHistory);
        Assert.True(stationaryRelease.AlreadyConverged);
        Assert.Equal(3, stationaryRelease.NextAccumulatedFrames);
    }

    [Fact]
    public void ModernV2AndPathTracingResolveShadersCompileCleanly()
    {
        const ShaderFlags flags = ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness;
        var ct = TestContext.Current.CancellationToken;

        // Path tracing resolve shaders compile cleanly with FXC.
        Assert.NotEmpty(D3D12FxcShaderCache.Compile(D3D12PathTracingShaders.ResolveSource, "VSResolve", "pathtrace-resolve.hlsl", "vs_5_1", flags, cancellationToken: ct));
        Assert.NotEmpty(D3D12FxcShaderCache.Compile(D3D12PathTracingShaders.ResolveSource, "PSResolve", "pathtrace-resolve.hlsl", "ps_5_1", flags, cancellationToken: ct));

        // Modern V2 core shaders compile cleanly with DXC.
        var dxc = DxcShaderCompiler.GetOrCreateShared();
        var compiled = dxc.CompilePixel(
            global::Yukiori.Rendering.D3D12.ModernV2.ModernV2ShaderLibrary.ReadEmbedded("BasePass.hlsl"),
            "PSMainV2",
            "ps_6_0",
            global::Yukiori.Rendering.D3D12.ModernV2.ModernV2ShaderLibrary.SharedIncludeSource,
            sourceName: "ModernV2/BasePass.hlsl");
        Assert.NotEmpty(compiled.Dxil);
    }

    [Fact]
    public void PathTracingShaderSourceEnforcesCoreContracts()
    {
        string traceSrc = D3D12PathTracingShaders.TraceShaderSource(hardware: false, textureMorph: false, subTexture: false);
        Assert.Contains("ray.TMax = rayLen;", traceSrc, StringComparison.Ordinal);
        Assert.Contains("if (toonMode && PtLightColorEnv.w > 0.0)", traceSrc, StringComparison.Ordinal);
        Assert.Contains("bool keepPreviousGuide = !hasGuide && !resetHistory && progressive && PtConfig.z > 0u;", traceSrc, StringComparison.Ordinal);
        Assert.Contains("PtHitPosition(", traceSrc, StringComparison.Ordinal);
        Assert.DoesNotContain(".TMin = PtTuning.x;", traceSrc, StringComparison.Ordinal);
        Assert.Contains("max(PT_PI * d * d, 1e-12)", traceSrc, StringComparison.Ordinal);
        Assert.Contains("float pSpec = clamp(max(F.x, max(F.y, F.z)), 0.05, 0.95);", traceSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("roughness < 0.95", traceSrc, StringComparison.Ordinal);
        Assert.Contains("PtMorphSphere(sp, !isMultiply, extra0.SphereMultiply, extra0.SphereAdd)", traceSrc, StringComparison.Ordinal);
        Assert.Contains("float3 FDiff = PtFresnelSchlick(max(dot(hv, hDiff), 0.0), f0);", traceSrc, StringComparison.Ordinal);
        Assert.Contains("float3 kD = (1.0 - FDiff) * (1.0 - metallic);", traceSrc, StringComparison.Ordinal);
        Assert.Contains("float3 centerRgb = straightAlpha ? (center.rgb / center.a) : center.rgb;", D3D12PathTracingShaders.DenoiserSource, StringComparison.Ordinal);
        Assert.Contains("straightAlpha ? (filteredRgb * center.a) : filteredRgb", D3D12PathTracingShaders.DenoiserSource, StringComparison.Ordinal);
    }

    [Fact]
    public void PathTracingComputeAndDenoiserShadersCompileCleanlyWithDxc()
    {
        string? dxcPath;
        try { dxcPath = DxcShaderCompiler.ResolveCompilerPath(); }
        catch (Exception ex) { Assert.Skip($"DXC compiler unavailable: {ex.Message}"); return; }
        Assert.False(string.IsNullOrWhiteSpace(dxcPath));

        var compiler = new DxcShaderCompiler(dxcPath);
        foreach (bool textureMorph in new[] { false, true })
        foreach (bool subTexture in new[] { false, true })
        {
            var sw = compiler.CompileCompute(
                D3D12PathTracingShaders.TraceShaderSource(hardware: false, textureMorph, subTexture),
                "CSPathTrace", "cs_6_0");
            Assert.NotEmpty(sw.Dxil);

            var hw = compiler.CompileCompute(
                D3D12PathTracingShaders.TraceShaderSource(hardware: true, textureMorph, subTexture),
                "CSPathTrace", "cs_6_5",
                new Dictionary<string, string?> { ["PT_HARDWARE"] = "1" });
            Assert.NotEmpty(hw.Dxil);
        }

        var denoise = compiler.CompileCompute(D3D12PathTracingShaders.DenoiserSource, "CSDenoise", "cs_6_0");
        Assert.NotEmpty(denoise.Dxil);
    }

    [Fact]
    public void ClusteredMathHandlesTinyClipSpansAndSmallPerspectiveNear()
    {
        // Tiny positive span (Near=1, Far=1+4 ULP) must distribute across all slices without clamping denominator to 1e-6.
        float tinyNear = 1f;
        float tinyFar = BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(tinyNear) + 4);
        float midDepth = 0.5f * (tinyNear + tinyFar);

        Assert.Equal(0, ClusteredLightingMath.SliceFromViewDepth(tinyNear, tinyNear, tinyFar, 8, orthographic: true));
        Assert.InRange(ClusteredLightingMath.SliceFromViewDepth(midDepth, tinyNear, tinyFar, 8, orthographic: true), 3, 5);
        Assert.Equal(7, ClusteredLightingMath.SliceFromViewDepth(tinyFar, tinyNear, tinyFar, 8, orthographic: true));

        Assert.Equal(0, ClusteredLightingMath.SliceFromViewDepth(tinyNear, tinyNear, tinyFar, 8, orthographic: false));
        Assert.InRange(ClusteredLightingMath.SliceFromViewDepth(midDepth, tinyNear, tinyFar, 8, orthographic: false), 3, 5);
        Assert.Equal(7, ClusteredLightingMath.SliceFromViewDepth(tinyFar, tinyNear, tinyFar, 8, orthographic: false));

        // Small valid perspective Near (1e-9) must still project slices onto their target view Z instead of falling back to scale=1.
        var grid = new ClusterGridDimensions(4, 4, 8, 32);
        var tinyNearCamera = new SceneCamera(
            Eye: new Vector3(0, 0, -5f),
            Target: Vector3.Zero,
            Up: Vector3.UnitY,
            OrthographicHeight: 4f,
            Near: 1e-9f,
            Far: 1f,
            VerticalFovDegrees: 45f);
        var proj = ClusteredLightingMath.CreateProjectionMatrix(tinyNearCamera, 128, 128);
        Assert.True(Matrix4x4.Invert(proj, out var invProj));
        var farSliceAabb = ClusteredLightingMath.BuildClusterAabb(1, 1, 7, grid, invProj, tinyNearCamera.Near, tinyNearCamera.Far, tinyNearCamera.LeftHanded, orthographic: false);
        var (expectedNear, expectedFar) = ClusteredLightingMath.SliceDepthBounds(7, tinyNearCamera.Near, tinyNearCamera.Far, 8, orthographic: false);
        Assert.InRange(-farSliceAabb.Max.Z, expectedNear * 0.99f, expectedNear * 1.01f);
        Assert.InRange(-farSliceAabb.Min.Z, expectedFar * 0.99f, expectedFar * 1.01f);
    }

    [Fact]
    public void ModernV2PluginShaderPreservesPluginCommentsContainingNativeLoopAnchor()
    {
        const string commentAnchor = "// [loop] for(uint i=0;i<g_AuxIndices.w;i++) {";
        const string commentNativeDirect = "// float3 NativeDirect(MdaV2SurfaceInput input)";
        var spec = new global::Yukiori.Rendering.D3D12.ModernV2.ModernV2PluginSurfaceShaderSpec(
            "comment-anchor-v2-test",
            $"{commentAnchor}\n{commentNativeDirect}\n"
            + """
            MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData) {
                return MdaV2CreateDefaultSurfaceOutput(input);
            }
            """);

        var dxc = DxcShaderCompiler.GetOrCreateShared();
        var compiled = global::Yukiori.Rendering.D3D12.ModernV2.ModernV2ShaderAbi.CompilePluginPixel(dxc, spec);
        Assert.NotEmpty(compiled.Dxil);
    }

    [Fact]
    public void EmptySceneBackgroundResolverMatchesPathTracingResolveContract()
    {
        static float SrgbToLinear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        var bg = new Vector4(0.5f, 0.3f, 0.8f, 1f);
        var toon = D3D12PathTracingRenderer.ResolveEmptyBackground(bg, PathTracingShadingMode.ToonHybrid, straightAlpha: false);
        Assert.Equal(SrgbToLinear(0.5f), toon.R, 5);
        Assert.Equal(SrgbToLinear(0.3f), toon.G, 5);
        Assert.Equal(SrgbToLinear(0.8f), toon.B, 5);
        Assert.Equal(1f, toon.A, 5);

        var physical = D3D12PathTracingRenderer.ResolveEmptyBackground(bg, PathTracingShadingMode.Physical, straightAlpha: false);
        Assert.Equal(SrgbToLinear(0.5f), physical.R, 5);
        Assert.Equal(SrgbToLinear(0.3f), physical.G, 5);
        Assert.Equal(SrgbToLinear(0.8f), physical.B, 5);
        Assert.Equal(1f, physical.A, 5);

        var semi = new Vector4(0.5f, 0.3f, 0.8f, 0.5f);
        var physicalStraight = D3D12PathTracingRenderer.ResolveEmptyBackground(semi, PathTracingShadingMode.Physical, straightAlpha: true);
        Assert.Equal(SrgbToLinear(0.5f) * 0.5f, physicalStraight.R, 5);
        Assert.Equal(SrgbToLinear(0.3f) * 0.5f, physicalStraight.G, 5);
        Assert.Equal(SrgbToLinear(0.8f) * 0.5f, physicalStraight.B, 5);
        Assert.Equal(0.5f, physicalStraight.A, 5);

        var transparent = D3D12PathTracingRenderer.ResolveEmptyBackground(new Vector4(0.5f, 0.5f, 0.5f, 0f), PathTracingShadingMode.Physical, straightAlpha: true);
        Assert.Equal(0f, transparent.R, 5);
        Assert.Equal(0f, transparent.G, 5);
        Assert.Equal(0f, transparent.B, 5);
        Assert.Equal(0f, transparent.A, 5);
    }

    [Fact]
    public void PhysicalStageSelectsMixedLightingForDefaultViewAndKeepsForwardShadows()
    {
        var source = CreateUnitTestFrame();
        var shadow = new OriginalSelfShadowOptions(Matrix4x4.Identity, 256, 256, true, false,
            OriginalTextureSampling.PointClamp, OriginalDepthComparison.Less);
        var stage = new OriginalFrameScene(source.Surface, options: source.Options! with { SelfShadow = shadow },
            materials: source.Materials.Select(m => m with { PhysicalStage = true }));
        var quality = new global::Yukiori.ViewOutput.ViewQualityOptions(Antialiasing: FrameAntialiasing.Smaa1X);
        var caps = new D3D12RayGiCapabilities(false, true, 60, 0, false, false, true, true, false, null);
        var resolved = global::Yukiori.ViewOutput.D3D12.D3D12ViewQuality.ResolvePhysicalStage(quality, stage, () => caps);
        Assert.Equal(RenderPipelineMode.PathTracing, resolved.PipelineMode);
        Assert.Equal(PathTracingShadingMode.PhysicalWithStyledCharacters, resolved.EffectivePathTracing.ShadingMode);
        Assert.Equal(FrameAntialiasing.Off, resolved.Antialiasing);
        var frame = global::Yukiori.ViewOutput.D3D12.D3D12ViewScene.Resolve(stage, null, null, null,
            new Dictionary<Guid, global::Yukiori.Application.CharacterMorphChannels>(), resolved);
        Assert.Same(shadow, frame.Options!.SelfShadow);
        Assert.Equal(FrameAntialiasing.Smaa1X, quality.Antialiasing);
        Assert.Same(quality, global::Yukiori.ViewOutput.D3D12.D3D12ViewQuality.ResolvePhysicalStage(quality, source, () => throw new InvalidOperationException()));
        foreach (var fallback in new[] { caps with { Compute = false }, caps with { ShaderModel = 51 }, caps with { CompilerAvailable = false },
                     caps with { IsWarp = true }, caps with { SoftwareImplementationReady = false } })
            Assert.Same(quality, global::Yukiori.ViewOutput.D3D12.D3D12ViewQuality.ResolvePhysicalStage(quality, stage, () => fallback));
        foreach (var explicitQuality in new[] { quality with { Antialiasing = FrameAntialiasing.Taa },
                     quality with { Antialiasing = FrameAntialiasing.Msaa4X }, quality with { SpatialSamples = 4 },
                     quality with { PipelineMode = RenderPipelineMode.PathTracing, Antialiasing = FrameAntialiasing.Off,
                         PathTracing = new PathTracingOptions(PathTracingShadingMode.Physical) } })
            Assert.Same(explicitQuality, global::Yukiori.ViewOutput.D3D12.D3D12ViewQuality.ResolvePhysicalStage(explicitQuality, stage,
                () => throw new InvalidOperationException()));
    }

    [Fact]
    public void ViewQualityPathTracingPreservesSceneOverrideWhenViewOverrideIsNull()
    {
        var scenePt = new PathTracingOptions(
            ShadingMode: PathTracingShadingMode.Physical,
            SamplesPerFrame: 8,
            MaxBounces: 6,
            ProgressiveAccumulation: false,
            MaxAccumulatedFrames: 64,
            InteractiveSamplesPerFrame: 2,
            FireflyClamp: 25f,
            Denoiser: RayGiDenoiser.Spatial,
            UseHardwareRayTracing: false);
        var viewQualityNullPt = new Yukiori.ViewOutput.ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1,
            PipelineMode: RenderPipelineMode.PathTracing,
            PathTracing: null);
        var state = new Yukiori.ViewOutput.ViewTemporalFrameState
        {
            HistoryGeneration = 7,
            CameraCutKey = 13,
            ResetHistory = true,
        };

        var resolved = Yukiori.ViewOutput.D3D12.D3D12ViewQuality.PathTracing(
            viewQualityNullPt, state, interactive: true, scenePathTracing: scenePt);
        Assert.NotNull(resolved);
        Assert.Equal(scenePt.ShadingMode, resolved!.ShadingMode);
        Assert.Equal(scenePt.SamplesPerFrame, resolved.SamplesPerFrame);
        Assert.Equal(scenePt.MaxBounces, resolved.MaxBounces);
        Assert.Equal(scenePt.FireflyClamp, resolved.FireflyClamp);
        Assert.Equal(scenePt.Denoiser, resolved.Denoiser);
        Assert.Equal(scenePt.UseHardwareRayTracing, resolved.UseHardwareRayTracing);
        Assert.Equal(7, resolved.HistoryGeneration);
        Assert.Equal(13, resolved.CameraCutKey);
        Assert.True(resolved.ResetHistory);
        Assert.True(resolved.Interactive);

        // Explicit view-level PathTracing takes precedence over scene-level override.
        var explicitViewPt = new PathTracingOptions(PathTracingShadingMode.ToonHybrid, SamplesPerFrame: 2, MaxBounces: 3);
        var overrideQuality = viewQualityNullPt with { PathTracing = explicitViewPt };
        var overridden = Yukiori.ViewOutput.D3D12.D3D12ViewQuality.PathTracing(
            overrideQuality, state, interactive: false, scenePathTracing: scenePt);
        Assert.Equal(PathTracingShadingMode.ToonHybrid, overridden!.ShadingMode);
        Assert.Equal(2, overridden.SamplesPerFrame);
        Assert.Equal(3, overridden.MaxBounces);
        Assert.False(overridden.Interactive);
    }

    [Fact]
    public async Task ShaderPrewarmerCoversClusteredForwardAndPathTracingSpecs()
    {
        var ct = TestContext.Current.CancellationToken;
        var baseFrame = CreateUnitTestFrame();
        var light = new NativeSceneLight(Guid.NewGuid(), "pt", SceneLightKind.Point, new Vector3(0, 1, -2), Quaternion.Identity, Vector3.One, 2f, 10f);

        // 1. Modern V2 spec & prewarm
        var modernV2Frame = new OriginalFrameScene(baseFrame.Surface,
            options: baseFrame.Options! with { PipelineMode = RenderPipelineMode.ModernV2 },
            materials: baseFrame.Materials,
            lighting: new SceneLightingSnapshot([light]));
        var modernV2Spec = D3D12ShaderPrewarmer.SpecFromScene(modernV2Frame);
        Assert.Equal(RenderPipelineMode.ModernV2, modernV2Spec.PipelineMode);
        Assert.True(modernV2Spec.NativeLights);
        Assert.True(modernV2Spec.IncludeModernV2Core);
        await D3D12ShaderPrewarmer.PrewarmAsync(modernV2Spec, maxParallelism: 2, cancellationToken: ct);

        var modernV2ViewSpec = Yukiori.ViewOutput.D3D12.D3D12ViewShaderPrewarm.BuildFromViewRequest(
            new Yukiori.ViewOutput.ViewQualityOptions(PipelineMode: RenderPipelineMode.ModernV2),
            hasNativeLights: true);
        Assert.Equal(RenderPipelineMode.ModernV2, modernV2ViewSpec.PipelineMode);
        Assert.True(modernV2ViewSpec.IncludeModernV2Core);

        // 2. Path Tracing spec (both software and hardware flags, ToonHybrid & Physical) & prewarm
        var ptOptions = new PathTracingOptions(
            ShadingMode: PathTracingShadingMode.ToonHybrid,
            Denoiser: RayGiDenoiser.TemporalSpatial,
            UseHardwareRayTracing: false);
        var ptFrame = new OriginalFrameScene(baseFrame.Surface,
            options: baseFrame.Options! with { PipelineMode = RenderPipelineMode.PathTracing, PathTracing = ptOptions },
            materials: baseFrame.Materials,
            lighting: new SceneLightingSnapshot([light]));
        var ptSpec = D3D12ShaderPrewarmer.SpecFromScene(ptFrame,
            rayGi: new RayGiOptions(LightingMode.HardwareRayTracing, Strength: 4f, SamplesPerPixel: 4));
        Assert.Equal(RenderPipelineMode.PathTracing, ptSpec.PipelineMode);
        Assert.False(ptSpec.Gi);
        Assert.False(ptSpec.PathTracingUseHardware);
        Assert.Equal(RayGiDenoiser.TemporalSpatial, ptSpec.PathTracingDenoiser);
        Assert.Equal(PathTracingShadingMode.ToonHybrid, ptSpec.PathTracingShadingMode);
        await D3D12ShaderPrewarmer.PrewarmAsync(ptSpec, maxParallelism: 2, cancellationToken: ct);

        var ptViewSpec = Yukiori.ViewOutput.D3D12.D3D12ViewShaderPrewarm.BuildFromViewRequest(
            new Yukiori.ViewOutput.ViewQualityOptions(
                Gi: new RayGiOptions(LightingMode.HardwareRayTracing, Strength: 4f),
                Antialiasing: FrameAntialiasing.Off,
                SpatialSamples: 1,
                PipelineMode: RenderPipelineMode.PathTracing,
                PathTracing: new PathTracingOptions(PathTracingShadingMode.Physical, Denoiser: RayGiDenoiser.Off, UseHardwareRayTracing: true)),
            hasDynamicVertices: true);
        Assert.Equal(RenderPipelineMode.PathTracing, ptViewSpec.PipelineMode);
        Assert.False(ptViewSpec.Gi);
        Assert.True(ptViewSpec.PathTracingUseHardware);
        Assert.Equal(RayGiDenoiser.Off, ptViewSpec.PathTracingDenoiser);
        Assert.Equal(PathTracingShadingMode.Physical, ptViewSpec.PathTracingShadingMode);
        Assert.True(ptViewSpec.IncludePositionGather);
    }

    private static OriginalFrameScene CreateUnitTestFrame()
    {
        SceneVertex[] vertices =
        [
            new(new(-1, -1, 0), -Vector3.UnitZ, new(0, 1)),
            new(new(1, -1, 0), -Vector3.UnitZ, new(1, 1)),
            new(new(0, 1, 0), -Vector3.UnitZ, new(0.5f, 0)),
        ];
        uint[] indices = [0, 1, 2];
        var material = new SceneMaterial("tri", 0, 3, new Vector4(0.8f, 0.7f, 0.6f, 1f), Vector3.One * 0.2f, Vector3.One * 0.4f, 16f);
        var snapshot = new SceneSnapshot(vertices, indices, [material],
            camera: new SceneCamera(new Vector3(0, 0, -5), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 50f, VerticalFovDegrees: 45f));
        var style = new OriginalStyleScene(snapshot, [new OriginalStyleMaterialBinding(ToonShadowColor: new Vector3(0.5f, 0.5f, 0.6f))], OriginalStyleProfile.SelectedReference);
        var options = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false);
        return new OriginalFrameScene(style, options: options, materials: [new OriginalFrameMaterialFlags(true, true, false)]);
    }
}
