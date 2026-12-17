// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using Yukiori.Animation;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

/// <summary>
/// Pure-CPU, non-timing functional and contract tests covering:
/// 1) Stage 3A layered <see cref="CharacterAnimationController"/> evaluation feeding
///    <see cref="OriginalFrameScene"/> and <see cref="ModernV2SceneAnalyzer"/> without triggering
///    redundant CPU vertex materialization under deferred skinning;
/// 2) Multi-frame <see cref="D3D12CaptureTimingState"/> progression, stale/reused slot rejection,
///    and <see cref="D3D12CaptureTiming.ToMilliseconds"/> boundary arithmetic;
/// 3) <see cref="D3D12ViewCaptureMemory"/> / <see cref="D3D12CaptureMemoryOptions"/> headroom policy
///    and <see cref="PreviewQualityResourceEstimator"/> VRAM budget monotonicity and parameter clamping.
/// These tests are strictly non-timing correctness contracts and must not be interpreted as performance
/// benchmarks; real CPU/GPU timing requires a coordinated quiet, strictly serial ABBA session.
/// </summary>
public sealed class CaptureTimingAndMemoryBudgetContractTests
{
    private static readonly PropertyInfo DeferVertexSkinningProperty =
        typeof(CharacterAnimationController).GetProperty(
            "DeferVertexSkinning",
            BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMemberException(typeof(CharacterAnimationController).FullName, "DeferVertexSkinning");

    [Fact]
    public void LayeredCharacterEvaluationUpdatesFaceBasisWithoutMaterializingDeferredVertices()
    {
        var model = CreateLayeredFaceCharacterPmx();
        var baseMotion = CreateBaseHeadAndSmileMotion();
        var overrideHeadMotion = CreateHeadYawMotion(yawRadians: MathF.PI / 3f); // +60 deg at frame 10
        var expressionMotion = CreateSmileMotion(startWeight: 0.2f, endWeight: 1.0f);
        var gazeLeft = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.25f, -0.08f, 0f));
        var gazeRight = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(-0.18f, -0.08f, 0f));

        using var deferredActor = CreateController(model, baseMotion, deferVertexSkinning: true);
        using var eagerActor = CreateController(model, baseMotion, deferVertexSkinning: false);
        Assert.True(deferredActor.UsesDeferredVertexSkinning);
        Assert.False(eagerActor.UsesDeferredVertexSkinning);

        var overrideLayer = new BoneMotionLayer(MmdBoneMotionAdapter.Convert(overrideHeadMotion), ["head"]);
        var gazeMap = new Dictionary<string, Quaternion>(StringComparer.Ordinal)
        {
            ["eyeL"] = gazeLeft,
            ["eyeR"] = gazeRight
        };

        foreach (var actor in new[] { deferredActor, eagerActor })
        {
            actor.SetBoneLayer(overrideLayer, weight: 0.75f);
            actor.SetExpressionLayer(expressionMotion, ["smile"], weight: 0.8f);
            var gazeDiagnostics = actor.SetGazeLayer(gazeMap, weight: 1.0f);
            Assert.Empty(gazeDiagnostics);
        }

        var frameMaterials = PmxOriginalFrameAdapter.FromMaterials(model);
        double[] sequence = [0.0, 2.5, 5.25, 7.75, 10.0];
        float previousYaw = float.NegativeInfinity;

        for (int s = 0; s < sequence.Length; s++)
        {
            double frame = sequence[s];
            var deferredSample = s % 2 == 0
                ? deferredActor.SampleAt(frame)
                : deferredActor.Advance(frame, elapsedSeconds: (frame - sequence[s - 1]) / 30.0);
            var eagerSample = s % 2 == 0
                ? eagerActor.SampleAt(frame)
                : eagerActor.Advance(frame, elapsedSeconds: (frame - sequence[s - 1]) / 30.0);

            var deferredFrameScene = WrapOriginalFrameScene(deferredSample.Surface, deferredSample.Outline, frameMaterials);
            var eagerFrameScene = WrapOriginalFrameScene(eagerSample.Surface, eagerSample.Outline, frameMaterials);

            // Semantic classification matches Face (material 0) and Eye (material 1).
            Assert.Equal(MaterialSemanticRole.Face,
                ModernV2SceneAnalyzer.ResolveSemanticRole(deferredFrameScene.Surface.Snapshot.Materials[0], deferredFrameScene.Materials[0], null, 0));
            Assert.Equal(MaterialSemanticRole.Eye,
                ModernV2SceneAnalyzer.ResolveSemanticRole(deferredFrameScene.Surface.Snapshot.Materials[1], deferredFrameScene.Materials[1], null, 1));

            Assert.True(deferredFrameScene.Surface.Snapshot.HasDeferredDeformation);
            Assert.False(deferredFrameScene.Surface.Snapshot.IsDeferredDeformationMaterialized);

            var deferredBasis = ModernV2SceneAnalyzer.ComputeFaceBasisWorld(deferredFrameScene.Surface.Snapshot, [0]);

            // Computing the face basis for Modern V2 must never trigger CPU vertex materialization.
            Assert.False(deferredFrameScene.Surface.Snapshot.IsDeferredDeformationMaterialized);

            var eagerBasis = ModernV2SceneAnalyzer.ComputeFaceBasisWorld(eagerFrameScene.Surface.Snapshot, [0]);
            Assert.True(Vector3.Distance(eagerBasis.Center, deferredBasis.Center) < 1e-4f,
                $"Frame {frame}: FaceCenter mismatch deferred={deferredBasis.Center} eager={eagerBasis.Center}");
            Assert.True(Vector3.Distance(eagerBasis.Forward, deferredBasis.Forward) < 1e-4f,
                $"Frame {frame}: FaceForward mismatch deferred={deferredBasis.Forward} eager={eagerBasis.Forward}");
            Assert.True(Vector3.Distance(eagerBasis.Right, deferredBasis.Right) < 1e-4f,
                $"Frame {frame}: FaceRight mismatch deferred={deferredBasis.Right} eager={eagerBasis.Right}");

            // Orthonormal basis and exact alignment with the evaluated head bone world transform.
            Assert.InRange(deferredBasis.Forward.Length(), 0.999f, 1.001f);
            Assert.InRange(deferredBasis.Right.Length(), 0.999f, 1.001f);
            Assert.True(MathF.Abs(Vector3.Dot(deferredBasis.Forward, deferredBasis.Right)) < 1e-4f);

            var headWorld = deferredActor.BoneWorldMatrices[1];
            Vector3 expectedForward = Vector3.Normalize(Vector3.TransformNormal(-Vector3.UnitZ, headWorld));
            Assert.True(Vector3.Distance(expectedForward, deferredBasis.Forward) < 1e-3f,
                $"Frame {frame}: FaceForward={deferredBasis.Forward} did not match head world forward={expectedForward}");

            // Eye bones inherit head rotation composed with their LookAt gaze local rotations.
            var eyeLWorld = deferredActor.BoneWorldMatrices[2];
            var eyeRWorld = deferredActor.BoneWorldMatrices[3];
            Vector3 expectedEyeLForward = Vector3.Normalize(Vector3.TransformNormal(-Vector3.UnitZ, Matrix4x4.CreateFromQuaternion(gazeLeft) * headWorld));
            Vector3 actualEyeLForward = Vector3.Normalize(Vector3.TransformNormal(-Vector3.UnitZ, eyeLWorld));
            Assert.True(Vector3.Distance(expectedEyeLForward, actualEyeLForward) < 1e-3f);
            Assert.NotEqual(actualEyeLForward, Vector3.Normalize(Vector3.TransformNormal(-Vector3.UnitZ, eyeRWorld)));

            // Yaw around +Y increases monotonically across the fractional frames as the head turns.
            float currentYaw = MathF.Atan2(-deferredBasis.Forward.X, -deferredBasis.Forward.Z);
            if (s > 0)
                Assert.True(currentYaw > previousYaw, $"Expected monotonic head yaw increase at frame {frame}: prev={previousYaw}, cur={currentYaw}");
            previousYaw = currentYaw;
        }
    }

    [Fact]
    public void AdditiveBoneLayerAndGazeChangesPreserveDeferredFaceBasisContract()
    {
        var model = CreateLayeredFaceCharacterPmx();
        var baseMotion = CreateBaseHeadAndSmileMotion();
        var additiveHeadMotion = CreateHeadYawMotion(yawRadians: MathF.PI / 4f); // +45 deg delta from frame 0
        var expressionMotion = CreateSmileMotion(startWeight: 0.0f, endWeight: 0.6f);
        var frameMaterials = PmxOriginalFrameAdapter.FromMaterials(model);

        using var baseOnly = CreateController(model, baseMotion, deferVertexSkinning: true);
        using var additiveDeferred = CreateController(model, baseMotion, deferVertexSkinning: true);
        using var additiveEager = CreateController(model, baseMotion, deferVertexSkinning: false);

        var additiveLayer = BoneMotionLayer.CreateAdditive(MmdBoneMotionAdapter.Convert(additiveHeadMotion), ["head"], referenceFrame: 0.0);
        foreach (var actor in new[] { additiveDeferred, additiveEager })
        {
            actor.SetBoneLayer(additiveLayer, weight: 0.5f);
            actor.SetExpressionLayer(expressionMotion, ["smile"], weight: 0.5f, referenceFrame: 0.0);
        }

        var baseSnap = WrapOriginalFrameScene(baseOnly.SampleAt(4.5).Surface, baseOnly.CurrentSample.Outline, frameMaterials).Surface.Snapshot;
        var addDefSnap = WrapOriginalFrameScene(additiveDeferred.SampleAt(4.5).Surface, additiveDeferred.CurrentSample.Outline, frameMaterials).Surface.Snapshot;
        var addEagSnap = WrapOriginalFrameScene(additiveEager.SampleAt(4.5).Surface, additiveEager.CurrentSample.Outline, frameMaterials).Surface.Snapshot;

        var baseBasis = ModernV2SceneAnalyzer.ComputeFaceBasisWorld(baseSnap, [0]);
        var addDefBasis = ModernV2SceneAnalyzer.ComputeFaceBasisWorld(addDefSnap, [0]);
        var addEagBasis = ModernV2SceneAnalyzer.ComputeFaceBasisWorld(addEagSnap, [0]);

        Assert.False(baseSnap.IsDeferredDeformationMaterialized);
        Assert.False(addDefSnap.IsDeferredDeformationMaterialized);
        Assert.True(Vector3.Distance(addEagBasis.Forward, addDefBasis.Forward) < 1e-4f);
        Assert.True(Vector3.Distance(addEagBasis.Center, addDefBasis.Center) < 1e-4f);
        Assert.True(Vector3.Distance(baseBasis.Forward, addDefBasis.Forward) > 0.05f,
            "Additive head layer must visibly rotate the Modern V2 FaceForward basis.");

        // Updating gaze alone rotates the eyes without altering the head-bound face basis or triggering CPU materialization.
        var eyeBefore = additiveDeferred.BoneWorldMatrices[2];
        Assert.Empty(additiveDeferred.SetGazeLayer(
            new Dictionary<string, Quaternion>(StringComparer.Ordinal)
            {
                ["eyeL"] = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.35f)
            },
            weight: 1.0f));
        var afterGazeSnap = WrapOriginalFrameScene(additiveDeferred.SampleAt(4.5).Surface, additiveDeferred.CurrentSample.Outline, frameMaterials).Surface.Snapshot;
        var afterGazeBasis = ModernV2SceneAnalyzer.ComputeFaceBasisWorld(afterGazeSnap, [0]);

        Assert.False(afterGazeSnap.IsDeferredDeformationMaterialized);
        Assert.NotEqual(eyeBefore, additiveDeferred.BoneWorldMatrices[2]);
        Assert.True(Vector3.Distance(addDefBasis.Forward, afterGazeBasis.Forward) < 1e-5f);
        Assert.True(Vector3.Distance(addDefBasis.Center, afterGazeBasis.Center) < 1e-5f);
    }

    [Fact]
    public void MultiFrameCaptureTimingStateRejectsStaleHandlesReusedSlotsAndValidatesTickBoundaries()
    {
        var priorHandles = new List<(long FrameId, ulong Fence, D3D12CaptureTimingState State)>();
        const ulong baseFence = 100;

        for (long frameId = 1; frameId <= 8; frameId++)
        {
            ulong expectedFence = baseFence + (ulong)frameId;
            var current = new D3D12CaptureTimingState(frameId, expectedFence);

            // Recording lifecycle guards.
            Assert.Throws<InvalidOperationException>(() => current.End());
            current.Begin();
            Assert.Throws<InvalidOperationException>(() => current.Begin());
            Assert.Throws<InvalidOperationException>(() =>
                current.RequireReadable(frameId, isRecording: false, actualSubmittedFence: expectedFence, completedFence: expectedFence));

            current.End();
            Assert.Throws<InvalidOperationException>(() => current.End());

            // Must reject while still recording, before submission, or before fence completion.
            Assert.Throws<InvalidOperationException>(() =>
                current.RequireReadable(frameId, isRecording: true, actualSubmittedFence: expectedFence, completedFence: expectedFence));
            Assert.Throws<InvalidOperationException>(() =>
                current.RequireReadable(frameId, isRecording: false, actualSubmittedFence: expectedFence - 1, completedFence: expectedFence));
            Assert.Throws<InvalidOperationException>(() =>
                current.RequireReadable(frameId, isRecording: false, actualSubmittedFence: expectedFence, completedFence: expectedFence - 1));

            // Valid once closed and fence completed (including when fence has completed further ahead).
            current.RequireReadable(frameId, isRecording: false, actualSubmittedFence: expectedFence, completedFence: expectedFence);
            current.RequireReadable(frameId, isRecording: false, actualSubmittedFence: expectedFence + 2, completedFence: expectedFence + 2);

            // Stale frameId probe against current handle must fail.
            Assert.Throws<InvalidOperationException>(() =>
                current.RequireReadable(frameId - 1, isRecording: false, actualSubmittedFence: expectedFence, completedFence: expectedFence));

            // Every prior frame handle becomes unreadable as soon as the runtime advances to a newer frameId / reused slot.
            foreach (var prior in priorHandles)
            {
                Assert.Throws<InvalidOperationException>(() =>
                    prior.State.RequireReadable(frameId, isRecording: false, actualSubmittedFence: expectedFence, completedFence: expectedFence));
                Assert.Throws<InvalidOperationException>(() =>
                    prior.State.RequireReadable(frameId, isRecording: true, actualSubmittedFence: expectedFence, completedFence: expectedFence));
            }

            priorHandles.Add((frameId, expectedFence, current));
        }

        // Exact ToMilliseconds boundary checks (including zero delta and high-ulong non-overflow arithmetic).
        Assert.Equal(0.0, D3D12CaptureTiming.ToMilliseconds(12_345, 12_345, 10_000_000));
        Assert.Equal(2.5, D3D12CaptureTiming.ToMilliseconds(1_000_000, 1_025_000, 10_000_000), precision: 12);
        Assert.Equal(0.5, D3D12CaptureTiming.ToMilliseconds(0, 12_000, 24_000_000), precision: 12);
        ulong highBegin = ulong.MaxValue - 100_000;
        ulong highEnd = highBegin + 50_000;
        Assert.Equal(5.0, D3D12CaptureTiming.ToMilliseconds(highBegin, highEnd, 10_000_000), precision: 12);
        Assert.Throws<ArgumentOutOfRangeException>(() => D3D12CaptureTiming.ToMilliseconds(10, 20, 0));
        Assert.Throws<InvalidOperationException>(() => D3D12CaptureTiming.ToMilliseconds(21, 20, 10_000_000));
    }

    [Fact]
    public void CaptureMemoryMappingAndHeadroomSelectionFollowMonotonicPolicyBoundaries()
    {
        Assert.Equal(D3D12CaptureMemoryOptions.Auto, D3D12ViewCaptureMemory.Map(ViewCaptureMemoryMode.Auto));
        Assert.Equal(D3D12CaptureMemoryOptions.Default, D3D12ViewCaptureMemory.Map(ViewCaptureMemoryMode.PreferSpeed));
        Assert.Equal(D3D12CaptureMemoryOptions.LowMemory, D3D12ViewCaptureMemory.Map(ViewCaptureMemoryMode.LowMemory));
        Assert.Throws<ArgumentOutOfRangeException>(() => D3D12ViewCaptureMemory.Map((ViewCaptureMemoryMode)42));

        D3D12CaptureMemoryOptions.Default.Validate();
        D3D12CaptureMemoryOptions.Auto.Validate();
        D3D12CaptureMemoryOptions.LowMemory.Validate();
        Assert.Throws<ArgumentOutOfRangeException>(() => new D3D12CaptureMemoryOptions((D3D12CaptureMemoryMode)99).Validate());

        const ulong headroom = 512UL * 1024 * 1024;

        // Auto switches to LowMemory strictly when the estimated GI reservation exceeds available headroom.
        Assert.Equal(D3D12CaptureMemoryMode.Default, D3D12CaptureMemoryOptions.Auto.Select(null, headroom));
        Assert.Equal(D3D12CaptureMemoryMode.Default, D3D12CaptureMemoryOptions.Auto.Select(headroom - 1, headroom));
        Assert.Equal(D3D12CaptureMemoryMode.Default, D3D12CaptureMemoryOptions.Auto.Select(headroom, headroom));
        Assert.Equal(D3D12CaptureMemoryMode.LowMemory, D3D12CaptureMemoryOptions.Auto.Select(headroom + 1, headroom));
        Assert.Equal(D3D12CaptureMemoryMode.LowMemory, D3D12CaptureMemoryOptions.Auto.Select(1UL, 0UL));

        // Explicit modes never flip regardless of headroom.
        Assert.Equal(D3D12CaptureMemoryMode.Default, D3D12CaptureMemoryOptions.Default.Select(ulong.MaxValue, 0UL));
        Assert.Equal(D3D12CaptureMemoryMode.LowMemory, D3D12CaptureMemoryOptions.LowMemory.Select(null, ulong.MaxValue));
        Assert.Equal(D3D12CaptureMemoryMode.LowMemory, D3D12CaptureMemoryOptions.LowMemory.Select(0UL, ulong.MaxValue));
    }

    [Fact]
    public void PreviewQualityResourceEstimatorMemoryBudgetIsMonotonicAcrossResolutionsPresetsAndFeatures()
    {
        // 1. Viewport resolution monotonicity at fixed ModernV2 quality.
        var balanced = ViewQualityPresets.Create(BuiltInPreviewPresetKind.Balanced);
        var res720 = PreviewQualityResourceEstimator.Estimate(balanced, 1280, 720);
        var res1080 = PreviewQualityResourceEstimator.Estimate(balanced, 1920, 1080);
        var res1440 = PreviewQualityResourceEstimator.Estimate(balanced, 2560, 1440);
        var res4k = PreviewQualityResourceEstimator.Estimate(balanced, 3840, 2160);
        Assert.True(res720.EstimatedRenderBufferBytes < res1080.EstimatedRenderBufferBytes);
        Assert.True(res1080.EstimatedRenderBufferBytes < res1440.EstimatedRenderBufferBytes);
        Assert.True(res1440.EstimatedRenderBufferBytes < res4k.EstimatedRenderBufferBytes);
        Assert.True(res720.EstimatedRenderBufferMiB < res4k.EstimatedRenderBufferMiB);

        // 2. Built-in preset monotonicity at both 1080p and 4K.
        foreach (var (vw, vh) in new[] { (1920, 1080), (3840, 2160) })
        {
            var perf = PreviewQualityResourceEstimator.Estimate(ViewQualityPresets.Create(BuiltInPreviewPresetKind.Performance), vw, vh);
            var bal = PreviewQualityResourceEstimator.Estimate(ViewQualityPresets.Create(BuiltInPreviewPresetKind.Balanced), vw, vh);
            var high = PreviewQualityResourceEstimator.Estimate(ViewQualityPresets.Create(BuiltInPreviewPresetKind.High), vw, vh);
            var ultra = PreviewQualityResourceEstimator.Estimate(ViewQualityPresets.Create(BuiltInPreviewPresetKind.UltraRayTraced), vw, vh);

            Assert.True(perf.EstimatedRenderBufferBytes <= bal.EstimatedRenderBufferBytes);
            Assert.True(bal.EstimatedRenderBufferBytes <= high.EstimatedRenderBufferBytes);
            Assert.True(high.EstimatedRenderBufferBytes < ultra.EstimatedRenderBufferBytes);
            Assert.True(perf.LoadTier <= bal.LoadTier);
            Assert.True(bal.LoadTier <= high.LoadTier);
            Assert.True(high.LoadTier <= ultra.LoadTier);
        }

        // 3. Pipeline mode monotonicity: Classic < ModernV2 < PathTracing.
        var modernV2Base = new ViewQualityOptions(Antialiasing: FrameAntialiasing.Off, PipelineMode: RenderPipelineMode.ModernV2)
        {
            Shadow = new ViewShadowOptions(1024)
        };
        var classicEst = PreviewQualityResourceEstimator.Estimate(modernV2Base, 1920, 1080, isClassicEngine: true);
        var modernV2Est = PreviewQualityResourceEstimator.Estimate(modernV2Base, 1920, 1080);
        var pathTracingEst = PreviewQualityResourceEstimator.Estimate(
            new ViewQualityOptions(PipelineMode: RenderPipelineMode.PathTracing, PathTracing: PathTracingOptions.Default), 1920, 1080);
        Assert.True(classicEst.EstimatedRenderBufferBytes < modernV2Est.EstimatedRenderBufferBytes);
        Assert.True(modernV2Est.EstimatedRenderBufferBytes < pathTracingEst.EstimatedRenderBufferBytes);

        // 4. MSAA, Shadow resolution, SSAA, and post-processing feature monotonicity.
        var msaaOff = PreviewQualityResourceEstimator.Estimate(new ViewQualityOptions(Antialiasing: FrameAntialiasing.Off, PipelineMode: RenderPipelineMode.ModernV2) { Shadow = new ViewShadowOptions(0) }, 1920, 1080);
        var msaa2 = PreviewQualityResourceEstimator.Estimate(new ViewQualityOptions(Antialiasing: FrameAntialiasing.Msaa2X, PipelineMode: RenderPipelineMode.ModernV2) { Shadow = new ViewShadowOptions(0) }, 1920, 1080);
        var msaa4 = PreviewQualityResourceEstimator.Estimate(new ViewQualityOptions(Antialiasing: FrameAntialiasing.Msaa4X, PipelineMode: RenderPipelineMode.ModernV2) { Shadow = new ViewShadowOptions(0) }, 1920, 1080);
        var msaa8 = PreviewQualityResourceEstimator.Estimate(new ViewQualityOptions(Antialiasing: FrameAntialiasing.Msaa8X, PipelineMode: RenderPipelineMode.ModernV2) { Shadow = new ViewShadowOptions(0) }, 1920, 1080);
        Assert.True(msaaOff.EstimatedRenderBufferBytes < msaa2.EstimatedRenderBufferBytes);
        Assert.True(msaa2.EstimatedRenderBufferBytes < msaa4.EstimatedRenderBufferBytes);
        Assert.True(msaa4.EstimatedRenderBufferBytes < msaa8.EstimatedRenderBufferBytes);

        var shadow0 = msaaOff;
        var shadow1k = PreviewQualityResourceEstimator.Estimate(new ViewQualityOptions(Antialiasing: FrameAntialiasing.Off, PipelineMode: RenderPipelineMode.ModernV2) { Shadow = new ViewShadowOptions(1024) }, 1920, 1080);
        var shadow2k = PreviewQualityResourceEstimator.Estimate(new ViewQualityOptions(Antialiasing: FrameAntialiasing.Off, PipelineMode: RenderPipelineMode.ModernV2) { Shadow = new ViewShadowOptions(2048) }, 1920, 1080);
        var shadow4k = PreviewQualityResourceEstimator.Estimate(new ViewQualityOptions(Antialiasing: FrameAntialiasing.Off, PipelineMode: RenderPipelineMode.ModernV2) { Shadow = new ViewShadowOptions(4096) }, 1920, 1080);
        Assert.True(shadow0.EstimatedRenderBufferBytes < shadow1k.EstimatedRenderBufferBytes);
        Assert.True(shadow1k.EstimatedRenderBufferBytes < shadow2k.EstimatedRenderBufferBytes);
        Assert.True(shadow2k.EstimatedRenderBufferBytes < shadow4k.EstimatedRenderBufferBytes);

        var ssaa1Gi = PreviewQualityResourceEstimator.Estimate(new ViewQualityOptions(Gi: new RayGiOptions(LightingMode.SoftwareRayTracing), Antialiasing: FrameAntialiasing.Off, SpatialSamples: 1, PipelineMode: RenderPipelineMode.ModernV2) { Shadow = new ViewShadowOptions(0) }, 1280, 720);
        var ssaa2Gi = PreviewQualityResourceEstimator.Estimate(new ViewQualityOptions(Gi: new RayGiOptions(LightingMode.SoftwareRayTracing), Antialiasing: FrameAntialiasing.Off, SpatialSamples: 2, PipelineMode: RenderPipelineMode.ModernV2) { Shadow = new ViewShadowOptions(0) }, 1280, 720);
        var ssaa4Gi = PreviewQualityResourceEstimator.Estimate(new ViewQualityOptions(Gi: new RayGiOptions(LightingMode.SoftwareRayTracing), Antialiasing: FrameAntialiasing.Off, SpatialSamples: 4, PipelineMode: RenderPipelineMode.ModernV2) { Shadow = new ViewShadowOptions(0) }, 1280, 720);
        Assert.True(ssaa1Gi.EstimatedRenderBufferBytes < ssaa2Gi.EstimatedRenderBufferBytes);
        Assert.True(ssaa2Gi.EstimatedRenderBufferBytes < ssaa4Gi.EstimatedRenderBufferBytes);

        var withSsao = PreviewQualityResourceEstimator.Estimate(new ViewQualityOptions(Antialiasing: FrameAntialiasing.Off, PipelineMode: RenderPipelineMode.ModernV2) { Shadow = new ViewShadowOptions(0), ScreenSpaceAo = new ScreenSpaceAoOptions(true, 0.5f, 1.5f, 8) }, 1920, 1080);
        var withDiff = PreviewQualityResourceEstimator.Estimate(new ViewQualityOptions(Antialiasing: FrameAntialiasing.Off, Diffusion: new ViewDiffusionOptions(Enabled: true), PipelineMode: RenderPipelineMode.ModernV2) { Shadow = new ViewShadowOptions(0) }, 1920, 1080);
        var withSharp = PreviewQualityResourceEstimator.Estimate(new ViewQualityOptions(Antialiasing: FrameAntialiasing.Off, PipelineMode: RenderPipelineMode.ModernV2) { Shadow = new ViewShadowOptions(0), Sharpening = new ViewSharpeningOptions(Enabled: true) }, 1920, 1080);
        Assert.True(withSsao.EstimatedRenderBufferBytes > msaaOff.EstimatedRenderBufferBytes);
        Assert.True(withDiff.EstimatedRenderBufferBytes > msaaOff.EstimatedRenderBufferBytes);
        Assert.True(withSharp.EstimatedRenderBufferBytes > msaaOff.EstimatedRenderBufferBytes);

        // 5. Temporal upscaling preset ladders (FSR, XeSS, DLSS) are monotonically non-decreasing toward NativeAA.
        ViewTemporalQualityPreset[] fsrLadder =
        [
            ViewTemporalQualityPreset.UltraPerformance,
            ViewTemporalQualityPreset.Performance,
            ViewTemporalQualityPreset.Balanced,
            ViewTemporalQualityPreset.Quality,
            ViewTemporalQualityPreset.NativeAa
        ];
        AssertTemporalLadderMonotonic(fsrLadder.Select(p => new ViewQualityOptions(
            TemporalUpscaling: new ViewTemporalUpscalingOptions { Mode = ViewTemporalUpscalingMode.Fsr, QualityPreset = p },
            PipelineMode: RenderPipelineMode.ModernV2) { Shadow = new ViewShadowOptions(0) }));

        ViewXeSsQuality[] xessLadder =
        [
            ViewXeSsQuality.UltraPerformance,
            ViewXeSsQuality.Performance,
            ViewXeSsQuality.Balanced,
            ViewXeSsQuality.Quality,
            ViewXeSsQuality.UltraQuality,
            ViewXeSsQuality.NativeAa
        ];
        AssertTemporalLadderMonotonic(xessLadder.Select(p => new ViewQualityOptions(
            TemporalUpscaling: new ViewTemporalUpscalingOptions { Mode = ViewTemporalUpscalingMode.XeSs, XeSsQuality = p },
            PipelineMode: RenderPipelineMode.ModernV2) { Shadow = new ViewShadowOptions(0) }));

        ViewDlssQuality[] dlssLadder =
        [
            ViewDlssQuality.UltraPerformance,
            ViewDlssQuality.Performance,
            ViewDlssQuality.Balanced,
            ViewDlssQuality.Quality,
            ViewDlssQuality.UltraQuality,
            ViewDlssQuality.NativeAa
        ];
        AssertTemporalLadderMonotonic(dlssLadder.Select(p => new ViewQualityOptions(
            TemporalUpscaling: new ViewTemporalUpscalingOptions { Mode = ViewTemporalUpscalingMode.Dlss, DlssQuality = p },
            PipelineMode: RenderPipelineMode.ModernV2) { Shadow = new ViewShadowOptions(0) }));
    }

    [Fact]
    public void PreviewQualityResourceEstimatorBudgetThresholdsAndParameterClampingAreDeterministic()
    {
        Assert.Throws<ArgumentNullException>(() => PreviewQualityResourceEstimator.Estimate(null!, 1920, 1080));

        var quality = ViewQualityPresets.Create(BuiltInPreviewPresetKind.High);

        // Zero or null adapter budget disables over-budget reporting without fabricating ratios.
        foreach (ulong? budget in new ulong?[] { null, 0UL })
        {
            var est = PreviewQualityResourceEstimator.Estimate(quality, 1920, 1080, adapterBudgetBytes: budget);
            Assert.Null(est.AdapterBudgetBytes);
            Assert.Null(est.AdapterBudgetMiB);
            Assert.Null(est.BudgetUsageRatio);
            Assert.False(est.IsOverBudget);
        }

        // Exact budget threshold boundary: bytes == budget is within budget; bytes == budget + 1 is over budget.
        var baseline = PreviewQualityResourceEstimator.Estimate(quality, 1920, 1080);
        ulong exactBytes = checked((ulong)baseline.EstimatedRenderBufferBytes);

        var atExact = PreviewQualityResourceEstimator.Estimate(quality, 1920, 1080, adapterBudgetBytes: exactBytes);
        Assert.False(atExact.IsOverBudget);
        Assert.Equal(1.0, atExact.BudgetUsageRatio!.Value, precision: 12);
        Assert.Equal(exactBytes / (1024d * 1024d), atExact.AdapterBudgetMiB!.Value, precision: 12);

        var oneByteShort = PreviewQualityResourceEstimator.Estimate(quality, 1920, 1080, adapterBudgetBytes: exactBytes - 1);
        Assert.True(oneByteShort.IsOverBudget);
        Assert.True(oneByteShort.BudgetUsageRatio!.Value > 1.0);

        var oneByteOver = PreviewQualityResourceEstimator.Estimate(quality, 1920, 1080, adapterBudgetBytes: exactBytes + 1);
        Assert.False(oneByteOver.IsOverBudget);
        Assert.True(oneByteOver.BudgetUsageRatio!.Value < 1.0);

        // Viewport clamping and non-finite / out-of-range RenderScale clamping.
        var fallbackViewport = PreviewQualityResourceEstimator.Estimate(new ViewQualityOptions(), 0, -10);
        Assert.Equal(1280, fallbackViewport.ViewportWidth);
        Assert.Equal(720, fallbackViewport.ViewportHeight);

        var clampedMaxViewport = PreviewQualityResourceEstimator.Estimate(new ViewQualityOptions(), 8192, 8192);
        Assert.Equal(4096, clampedMaxViewport.ViewportWidth);
        Assert.Equal(4096, clampedMaxViewport.ViewportHeight);
        Assert.Equal(4096, clampedMaxViewport.RenderWidth);
        Assert.Equal(4096, clampedMaxViewport.RenderHeight);

        foreach (float nonFinite in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            var nf = PreviewQualityResourceEstimator.Estimate(new ViewQualityOptions { RenderScale = nonFinite }, 1920, 1080);
            Assert.Equal(1920, nf.RenderWidth);
            Assert.Equal(1080, nf.RenderHeight);
        }

        var lowScale = PreviewQualityResourceEstimator.Estimate(new ViewQualityOptions { RenderScale = 0.1f }, 1280, 720);
        Assert.Equal(640, lowScale.RenderWidth);
        Assert.Equal(360, lowScale.RenderHeight);

        var highScale = PreviewQualityResourceEstimator.Estimate(new ViewQualityOptions { RenderScale = 5.0f }, 1280, 720);
        Assert.Equal(1920, highScale.RenderWidth);
        Assert.Equal(1080, highScale.RenderHeight);

        // Classic engine exact footprint and budget boundary.
        var classic = PreviewQualityResourceEstimator.Estimate(quality, 1920, 1080, adapterBudgetBytes: 1920UL * 1080UL * 12UL, isClassicEngine: true);
        Assert.True(classic.IsClassicEngine);
        Assert.Equal(1920, classic.RenderWidth);
        Assert.Equal(1080, classic.RenderHeight);
        Assert.Equal(1920L * 1080L * 12L, classic.EstimatedRenderBufferBytes);
        Assert.Equal(PreviewPerformanceLoadTier.Light, classic.LoadTier);
        Assert.False(classic.IsOverBudget);

        var classicOver = PreviewQualityResourceEstimator.Estimate(quality, 1920, 1080, adapterBudgetBytes: 1920UL * 1080UL * 12UL - 1UL, isClassicEngine: true);
        Assert.True(classicOver.IsOverBudget);
    }

    private static void AssertTemporalLadderMonotonic(IEnumerable<ViewQualityOptions> ladder)
    {
        PreviewQualityResourceEstimate? prev = null;
        foreach (var quality in ladder)
        {
            var cur = PreviewQualityResourceEstimator.Estimate(quality, 3840, 2160);
            if (prev is not null)
            {
                Assert.True(cur.RenderWidth >= prev.RenderWidth);
                Assert.True(cur.RenderHeight >= prev.RenderHeight);
                Assert.True(cur.EstimatedRenderBufferBytes >= prev.EstimatedRenderBufferBytes);
            }
            prev = cur;
        }
    }

    private static CharacterAnimationController CreateController(PmxModel model, VmdMotion motion, bool deferVertexSkinning)
    {
        var restSurface = PmxOriginalStyleAdapter.FromRestPose(model).Scene;
        var restOutline = PmxOriginalOutlineAdapter.FromRestPose(model);
        var controller = new CharacterAnimationController(model, motion, restSurface, restOutline);
        DeferVertexSkinningProperty.SetValue(controller, deferVertexSkinning);
        return controller;
    }

    private static OriginalFrameScene WrapOriginalFrameScene(
        OriginalStyleScene surface,
        OriginalOutlineData outline,
        IReadOnlyList<OriginalFrameMaterialFlags> materials)
        => new(
            surface,
            outline,
            new OriginalOutlineOptions(Vector4.Zero, Matrix4x4.Identity, new Vector3(0f, 15f, -20f), 30f, 1f),
            materials: materials);

    private static PmxModel CreateLayeredFaceCharacterPmx()
    {
        var headOrigin = new Vector3(0f, 15f, 0f);
        var faceVertices = new[]
        {
            headOrigin + new Vector3(-0.5f, -0.5f, 0f),
            headOrigin + new Vector3( 0.5f, -0.5f, 0f),
            headOrigin + new Vector3( 0.5f,  0.5f, 0f),
            headOrigin + new Vector3(-0.5f,  0.5f, 0f)
        };
        var eyeOrigin = new Vector3(-0.3f, 15.2f, -0.4f);
        var eyeVertices = new[]
        {
            eyeOrigin + new Vector3(-0.1f, -0.1f, 0f),
            eyeOrigin + new Vector3( 0.1f, -0.1f, 0f),
            eyeOrigin + new Vector3( 0.0f,  0.1f, 0f)
        };

        var vertices = new List<PmxVertex>(faceVertices.Length + eyeVertices.Length);
        foreach (var pos in faceVertices)
        {
            vertices.Add(new PmxVertex
            {
                Position = pos,
                Normal = -Vector3.UnitZ,
                Uv = Vector2.Zero,
                AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [1, -1, -1, -1],
                BoneWeights = [1f, 0f, 0f, 0f],
                EdgeScale = 1f
            });
        }
        foreach (var pos in eyeVertices)
        {
            vertices.Add(new PmxVertex
            {
                Position = pos,
                Normal = -Vector3.UnitZ,
                Uv = Vector2.Zero,
                AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [2, -1, -1, -1],
                BoneWeights = [1f, 0f, 0f, 0f],
                EdgeScale = 1f
            });
        }

        return new PmxModel
        {
            Header = new()
            {
                Version = 2,
                HeaderDataSize = 8,
                TextEncoding = PmxTextEncoding.Utf8,
                AdditionalUvCount = 0,
                VertexIndexSize = 1,
                TextureIndexSize = 1,
                MaterialIndexSize = 1,
                BoneIndexSize = 1,
                MorphIndexSize = 1,
                RigidBodyIndexSize = 1
            },
            Name = "layered-actor",
            EnglishName = "",
            Comment = "",
            EnglishComment = "",
            Textures = [],
            Vertices = vertices.ToArray(),
            Faces =
            [
                new(0, 2, 1),
                new(0, 3, 2),
                new(4, 6, 5)
            ],
            Materials =
            [
                new()
                {
                    Name = "FaceSkin",
                    EnglishName = "FaceSkin",
                    Diffuse = Vector4.One,
                    Specular = Vector3.Zero,
                    SpecularPower = 1f,
                    Ambient = Vector3.Zero,
                    DrawMode = PmxDrawModeFlags.None,
                    EdgeColor = Vector4.Zero,
                    EdgeSize = 0f,
                    TextureIndex = -1,
                    SphereTextureIndex = -1,
                    SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Separate,
                    ToonTextureIndex = -1,
                    Memo = "",
                    FaceVertexCount = 6
                },
                new()
                {
                    Name = "EyeIris",
                    EnglishName = "EyeIris",
                    Diffuse = Vector4.One,
                    Specular = Vector3.Zero,
                    SpecularPower = 1f,
                    Ambient = Vector3.Zero,
                    DrawMode = PmxDrawModeFlags.None,
                    EdgeColor = Vector4.Zero,
                    EdgeSize = 0f,
                    TextureIndex = -1,
                    SphereTextureIndex = -1,
                    SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Separate,
                    ToonTextureIndex = -1,
                    Memo = "",
                    FaceVertexCount = 3
                }
            ],
            Bones =
            [
                new()
                {
                    Name = "root",
                    EnglishName = "",
                    Position = Vector3.Zero,
                    ParentIndex = -1,
                    DeformDepth = 0,
                    Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate
                },
                new()
                {
                    Name = "head",
                    EnglishName = "",
                    Position = headOrigin,
                    ParentIndex = 0,
                    DeformDepth = 0,
                    Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate
                },
                new()
                {
                    Name = "eyeL",
                    EnglishName = "",
                    Position = eyeOrigin,
                    ParentIndex = 1,
                    DeformDepth = 0,
                    Flags = PmxBoneFlags.AllowRotate
                },
                new()
                {
                    Name = "eyeR",
                    EnglishName = "",
                    Position = new Vector3(0.3f, 15.2f, -0.4f),
                    ParentIndex = 1,
                    DeformDepth = 0,
                    Flags = PmxBoneFlags.AllowRotate
                }
            ],
            Morphs =
            [
                new()
                {
                    Name = "smile",
                    EnglishName = "",
                    ControlPanel = 1,
                    Type = PmxMorphType.Position,
                    PositionOffsets =
                    [
                        new PmxMorph.PositionOffset(0, new Vector3(0f, 0.05f, 0f)),
                        new PmxMorph.PositionOffset(1, new Vector3(0f, 0.05f, 0f))
                    ]
                }
            ],
            DisplayFrames = [],
            Joints = [],
            RigidBodies = [],
            SoftBodies = []
        };
    }

    private static VmdMotion CreateBaseHeadAndSmileMotion() => new()
    {
        ModelName = "layered-actor",
        BoneKeyframes =
        [
            new VmdBoneKeyframe { BoneName = "root", Frame = 0, Translation = Vector3.Zero, Rotation = Quaternion.Identity },
            new VmdBoneKeyframe { BoneName = "root", Frame = 10, Translation = new Vector3(1.5f, 0f, -0.5f), Rotation = Quaternion.Identity },
            new VmdBoneKeyframe { BoneName = "head", Frame = 0, Translation = Vector3.Zero, Rotation = Quaternion.Identity },
            new VmdBoneKeyframe { BoneName = "head", Frame = 10, Translation = Vector3.Zero, Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 6f) }
        ],
        MorphKeyframes =
        [
            new VmdMorphKeyframe { MorphName = "smile", Frame = 0, Weight = 0.0f },
            new VmdMorphKeyframe { MorphName = "smile", Frame = 10, Weight = 0.2f }
        ]
    };

    private static VmdMotion CreateHeadYawMotion(float yawRadians) => new()
    {
        ModelName = "layered-actor",
        BoneKeyframes =
        [
            new VmdBoneKeyframe { BoneName = "head", Frame = 0, Translation = Vector3.Zero, Rotation = Quaternion.Identity },
            new VmdBoneKeyframe { BoneName = "head", Frame = 10, Translation = Vector3.Zero, Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawRadians) }
        ]
    };

    private static VmdMotion CreateSmileMotion(float startWeight, float endWeight) => new()
    {
        ModelName = "layered-actor",
        MorphKeyframes =
        [
            new VmdMorphKeyframe { MorphName = "smile", Frame = 0, Weight = startWeight },
            new VmdMorphKeyframe { MorphName = "smile", Frame = 10, Weight = endWeight }
        ]
    };
}
