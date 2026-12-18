// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using System.Threading.Channels;
using Avalonia.Headless;
using Avalonia.Threading;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

// Deterministic non-GPU verification through the real EditorViewportHost dispatch/worker loop.
[Collection(QualityLoadingCollection.Name)]
public sealed class EditorPathTracingAccumulationTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession dispatcher = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const BindingFlags InternalInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    public async ValueTask DisposeAsync() => await Task.Run(dispatcher.Dispose).ConfigureAwait(false);

    [Fact]
    public async Task StationaryPathTracingAccumulatesToDefault256CapAndStopsAutomatically() => await dispatcher.Dispatch(async () =>
    {
        var defaultPt = PathTracingOptions.Default;
        Assert.True(defaultPt.ProgressiveAccumulation);
        Assert.Equal(256, defaultPt.MaxAccumulatedFrames);

        var renderer = new PathTracingContractRenderer();
        var quality = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1,
            PipelineMode: RenderPipelineMode.PathTracing,
            PathTracing: defaultPt);
        using var f = Create(_ => renderer, host => host.Quality = quality);

        EditorViewportPresentationStatistics? last = null;
        for (int expected = 1; expected <= defaultPt.MaxAccumulatedFrames; expected++)
        {
            last = await Next(f.Callbacks);
            var pt = Assert.IsType<EditorViewportPathTracingStatistics>(last.Frame?.PathTracing);
            Assert.True(pt.Active);
            Assert.True(pt.ProgressiveAccumulation);
            Assert.Equal(expected, pt.AccumulatedFrames);
            Assert.Equal(256, pt.MaxAccumulatedFrames);
            Assert.Equal(expected == 1, pt.HistoryReset);
            Assert.Equal(expected == 1 ? "FirstFrame" : "None", pt.HistoryResetReason);
            Assert.Equal(expected < 256, pt.CanContinueProgressiveAccumulation);
        }

        Assert.Equal(256, last!.PresentCount);
        Assert.False(last.Frame!.PathTracing!.CanContinueProgressiveAccumulation);
        await AssertIdleAsync(f, renderer, expectedPresents: 256);
        return true;
    }, Token);

    [Fact]
    public async Task CameraMotionMaterialAndLightingChangesResetHistoryAndResumeConvergence() => await dispatcher.Dispatch(async () =>
    {
        var ptOptions = new PathTracingOptions(
            ShadingMode: PathTracingShadingMode.ToonHybrid,
            SamplesPerFrame: 4,
            MaxBounces: 4,
            ProgressiveAccumulation: true,
            MaxAccumulatedFrames: 4,
            InteractiveSamplesPerFrame: 1);
        var quality = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1,
            PipelineMode: RenderPipelineMode.PathTracing,
            PathTracing: ptOptions);

        var sceneOverride = new MutableSceneOverride();
        var renderer = new PathTracingContractRenderer();
        using var f = Create(_ => renderer, host =>
        {
            host.Quality = quality;
            host.FrameDecorator = sceneOverride.Decorate;
        });

        // Initial stationary convergence: 1 -> 2 -> 3 -> 4 and stop.
        var initial = await CollectUntilConvergedAsync(f, expectedFrames: 4);
        Assert.Equal("FirstFrame", initial[0].Frame!.PathTracing!.HistoryResetReason);
        Assert.Equal(4, initial[0].Frame!.PathTracing!.EffectiveSamplesPerFrame);
        Assert.Equal(4, initial[^1].Frame!.PathTracing!.AccumulatedFrames);
        await AssertIdleAsync(f, renderer, expectedPresents: 4);

        // 1) Camera change resets history and re-converges to cap.
        f.Host.SetCameraPose(new PmmCameraPose(new(1f, 10f, 0f), new(0.1f, 0.2f, 0f), -42f, 30f, true));
        var afterCamera = await CollectUntilConvergedAsync(f, expectedFrames: 4);
        Assert.True(afterCamera[0].Frame!.PathTracing!.HistoryReset);
        Assert.Equal("CameraChanged", afterCamera[0].Frame!.PathTracing!.HistoryResetReason);
        Assert.Equal(1, afterCamera[0].Frame!.PathTracing!.EffectiveSamplesPerFrame);
        Assert.Equal(4, afterCamera[1].Frame!.PathTracing!.EffectiveSamplesPerFrame);
        Assert.Equal(4, afterCamera[^1].Frame!.PathTracing!.AccumulatedFrames);
        await AssertIdleAsync(f, renderer, expectedPresents: 8);

        // 2) Motion/geometry change resets history and re-converges to cap.
        sceneOverride.MoveVertices(0.5f);
        f.Host.RequestRender();
        var afterMotion = await CollectUntilConvergedAsync(f, expectedFrames: 4);
        Assert.True(afterMotion[0].Frame!.PathTracing!.HistoryReset);
        Assert.Equal("SceneGeometryChanged", afterMotion[0].Frame!.PathTracing!.HistoryResetReason);
        Assert.Equal(1, afterMotion[0].Frame!.PathTracing!.EffectiveSamplesPerFrame);
        Assert.Equal(4, afterMotion[1].Frame!.PathTracing!.EffectiveSamplesPerFrame);
        Assert.Equal(4, afterMotion[^1].Frame!.PathTracing!.AccumulatedFrames);
        await AssertIdleAsync(f, renderer, expectedPresents: 12);

        // 3) Material change resets history and re-converges to cap.
        sceneOverride.SetMaterialDiffuse(new Vector4(0.8f, 0.4f, 0.2f, 1f));
        f.Host.RequestRender();
        var afterMaterial = await CollectUntilConvergedAsync(f, expectedFrames: 4);
        Assert.True(afterMaterial[0].Frame!.PathTracing!.HistoryReset);
        Assert.Equal("SceneMaterialChanged", afterMaterial[0].Frame!.PathTracing!.HistoryResetReason);
        Assert.Equal(1, afterMaterial[0].Frame!.PathTracing!.EffectiveSamplesPerFrame);
        Assert.Equal(4, afterMaterial[1].Frame!.PathTracing!.EffectiveSamplesPerFrame);
        Assert.Equal(4, afterMaterial[^1].Frame!.PathTracing!.AccumulatedFrames);
        await AssertIdleAsync(f, renderer, expectedPresents: 16);

        // 4) Lighting change resets history and re-converges to cap.
        f.Host.SetLightPose(new PmmLightPose(new(0.9f, 0.8f, 0.7f), Vector3.Normalize(new(0.4f, -0.8f, 0.4f))));
        var afterLighting = await CollectUntilConvergedAsync(f, expectedFrames: 4);
        Assert.True(afterLighting[0].Frame!.PathTracing!.HistoryReset);
        Assert.Equal("LightingChanged", afterLighting[0].Frame!.PathTracing!.HistoryResetReason);
        Assert.Equal(1, afterLighting[0].Frame!.PathTracing!.EffectiveSamplesPerFrame);
        Assert.Equal(4, afterLighting[1].Frame!.PathTracing!.EffectiveSamplesPerFrame);
        Assert.Equal(4, afterLighting[^1].Frame!.PathTracing!.AccumulatedFrames);
        await AssertIdleAsync(f, renderer, expectedPresents: 20);
        return true;
    }, Token);

    [Fact]
    public async Task PlaybackAndInteractiveDraggingPreserveDownsamplingAndResumeFullConvergenceWhenIdle() => await dispatcher.Dispatch(async () =>
    {
        var ptOptions = new PathTracingOptions(
            ShadingMode: PathTracingShadingMode.Physical,
            SamplesPerFrame: 4,
            MaxBounces: 4,
            ProgressiveAccumulation: true,
            MaxAccumulatedFrames: 3,
            InteractiveSamplesPerFrame: 1);
        var quality = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1,
            PipelineMode: RenderPipelineMode.PathTracing,
            PathTracing: ptOptions);

        var sceneOverride = new MutableSceneOverride();
        int playbackTick = 0;
        var renderer = new PathTracingContractRenderer { PacesPresentation = true, GateFramePermits = true };
        using var f = Create(_ => renderer, host =>
        {
            host.Quality = quality;
            host.FrameDecorator = sceneOverride.Decorate;
            host.PlaybackAdvance = () =>
            {
                playbackTick++;
                sceneOverride.MoveVertices(playbackTick * 0.25f);
            };
        });
        try
        {
            // Initial frame 1 -> 3 convergence (release permits 0, 1, 2).
            for (int i = 0; i < 3; i++)
            {
                Assert.Equal(i, await Next(renderer.PermitWaits));
                renderer.ReleasePermit(i);
                var stat = await Next(f.Callbacks);
                Assert.Equal(i + 1, stat.Frame!.PathTracing!.AccumulatedFrames);
            }
            await AssertIdleAsync(f, renderer, expectedPresents: 3);

            // Start playback: every presented playback frame must preserve Interactive=true -> 1 spp.
            f.Host.SetPlaybackActive(true);
            Assert.Equal(3, await Next(renderer.PermitWaits));
            renderer.ReleasePermit(3);
            var playStat1 = await Next(f.Callbacks);
            Assert.True(renderer.LastFrameInteractive);
            Assert.Equal(1, playStat1.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            Assert.Equal(1, playStat1.Frame!.PathTracing!.AccumulatedFrames);

            Assert.Equal(4, await Next(renderer.PermitWaits));
            renderer.ReleasePermit(4);
            var playStat2 = await Next(f.Callbacks);
            Assert.True(renderer.LastFrameInteractive);
            Assert.Equal(1, playStat2.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            Assert.Equal(1, playStat2.Frame!.PathTracing!.AccumulatedFrames);

            // Wait until the next playback permit is queued, then stop playback.
            // Releasing downsampled interactive history must reset and converge cleanly at full 4 spp (1 -> 2 -> 3).
            Assert.Equal(5, await Next(renderer.PermitWaits));
            f.Host.SetPlaybackActive(false);
            renderer.ReleasePermit(5);
            var stopped1 = await Next(f.Callbacks);
            Assert.False(renderer.LastFrameInteractive);
            Assert.True(stopped1.Frame!.PathTracing!.HistoryReset);
            Assert.Equal(PathTracingHistoryKey.InteractiveSampleUpgradeResetReason, stopped1.Frame!.PathTracing!.HistoryResetReason);
            Assert.Equal(4, stopped1.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            Assert.Equal(1, stopped1.Frame!.PathTracing!.AccumulatedFrames);

            Assert.Equal(6, await Next(renderer.PermitWaits));
            renderer.ReleasePermit(6);
            var stopped2 = await Next(f.Callbacks);
            Assert.False(renderer.LastFrameInteractive);
            Assert.Equal(4, stopped2.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            Assert.Equal(2, stopped2.Frame!.PathTracing!.AccumulatedFrames);

            Assert.Equal(7, await Next(renderer.PermitWaits));
            renderer.ReleasePermit(7);
            var stopped3 = await Next(f.Callbacks);
            Assert.False(renderer.LastFrameInteractive);
            Assert.Equal(4, stopped3.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            Assert.Equal(3, stopped3.Frame!.PathTracing!.AccumulatedFrames);
            await AssertIdleAsync(f, renderer, expectedPresents: 8);

            // Interactive scrubbing/dragging: preserves Interactive=true (1 spp) and does not spin accumulation mid-drag.
            f.Host.SetInteractiveScrubbing(true);
            sceneOverride.MoveVertices(10f);
            f.Host.RequestRender();
            Assert.Equal(8, await Next(renderer.PermitWaits));
            renderer.ReleasePermit(8);
            var dragStat = await Next(f.Callbacks);
            Assert.True(renderer.LastFrameInteractive);
            Assert.Equal(1, dragStat.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            Assert.Equal(1, dragStat.Frame!.PathTracing!.AccumulatedFrames);
            await AssertIdleAsync(f, renderer, expectedPresents: 9);

            // Releasing interactive scrub resets downsampled history and converges full 4 spp up to cap (1 -> 2 -> 3) and stops.
            f.Host.SetInteractiveScrubbing(false);
            Assert.Equal(9, await Next(renderer.PermitWaits));
            renderer.ReleasePermit(9);
            var resumed1 = await Next(f.Callbacks);
            Assert.False(renderer.LastFrameInteractive);
            Assert.True(resumed1.Frame!.PathTracing!.HistoryReset);
            Assert.Equal(PathTracingHistoryKey.InteractiveSampleUpgradeResetReason, resumed1.Frame!.PathTracing!.HistoryResetReason);
            Assert.Equal(4, resumed1.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            Assert.Equal(1, resumed1.Frame!.PathTracing!.AccumulatedFrames);

            Assert.Equal(10, await Next(renderer.PermitWaits));
            renderer.ReleasePermit(10);
            var resumed2 = await Next(f.Callbacks);
            Assert.False(renderer.LastFrameInteractive);
            Assert.Equal(4, resumed2.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            Assert.Equal(2, resumed2.Frame!.PathTracing!.AccumulatedFrames);

            Assert.Equal(11, await Next(renderer.PermitWaits));
            renderer.ReleasePermit(11);
            var resumed3 = await Next(f.Callbacks);
            Assert.False(renderer.LastFrameInteractive);
            Assert.Equal(4, resumed3.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            Assert.Equal(3, resumed3.Frame!.PathTracing!.AccumulatedFrames);
            await AssertIdleAsync(f, renderer, expectedPresents: 12);

            // Non-progressive mode with SamplesPerFrame > InteractiveSamplesPerFrame:
            // dragging renders at 1 spp; releasing upgrades once to 4 spp and stops.
            var nonProgressive = quality with { PathTracing = ptOptions with { ProgressiveAccumulation = false } };
            f.Host.Quality = nonProgressive;
            f.Host.SetInteractiveScrubbing(true);
            Assert.Equal(12, await Next(renderer.PermitWaits));
            renderer.ReleasePermit(12);
            var nonProgDrag = await Next(f.Callbacks);
            Assert.True(renderer.LastFrameInteractive);
            Assert.Equal(1, nonProgDrag.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            await AssertIdleAsync(f, renderer, expectedPresents: 13);

            f.Host.SetInteractiveScrubbing(false);
            Assert.Equal(13, await Next(renderer.PermitWaits));
            renderer.ReleasePermit(13);
            var nonProgFinal = await Next(f.Callbacks);
            Assert.False(renderer.LastFrameInteractive);
            Assert.Equal(4, nonProgFinal.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            await AssertIdleAsync(f, renderer, expectedPresents: 14);
        }
        finally
        {
            renderer.ReleaseAllPermits();
        }
        return true;
    }, Token);

    [Fact]
    public async Task NonPathTracingDisabledProgressiveEmptySceneAndSuspendNeverSpinIdle() => await dispatcher.Dispatch(async () =>
    {
        // 1) ModernV2 (no path tracing) renders once and stays idle.
        var v2Renderer = new PathTracingContractRenderer();
        using (var v2Fixture = Create(_ => v2Renderer, host => host.Quality = new ViewQualityOptions(PipelineMode: RenderPipelineMode.ModernV2)))
        {
            var stat = await Next(v2Fixture.Callbacks);
            Assert.Null(stat.Frame?.PathTracing);
            await AssertIdleAsync(v2Fixture, v2Renderer, expectedPresents: 1);
        }

        // 2) PathTracing with ProgressiveAccumulation=false renders once and stays idle.
        var noProgRenderer = new PathTracingContractRenderer();
        var noProgQuality = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1,
            PipelineMode: RenderPipelineMode.PathTracing,
            PathTracing: new PathTracingOptions(ProgressiveAccumulation: false, MaxAccumulatedFrames: 256));
        using (var noProgFixture = Create(_ => noProgRenderer, host => host.Quality = noProgQuality))
        {
            var stat = await Next(noProgFixture.Callbacks);
            Assert.False(stat.Frame!.PathTracing!.CanContinueProgressiveAccumulation);
            await AssertIdleAsync(noProgFixture, noProgRenderer, expectedPresents: 1);
        }

        // 3) Empty scene with ProgressiveAccumulation=true stops at 1 frame (never loops on EmptyScene).
        var emptyRenderer = new PathTracingContractRenderer();
        var ptQuality = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1,
            PipelineMode: RenderPipelineMode.PathTracing,
            PathTracing: new PathTracingOptions(ProgressiveAccumulation: true, MaxAccumulatedFrames: 16));
        using (var emptyFixture = Create(_ => emptyRenderer, host => host.Quality = ptQuality, emptyScene: true))
        {
            var stat = await Next(emptyFixture.Callbacks);
            Assert.Equal(PathTracingHistoryKey.EmptySceneResetReason, stat.Frame!.PathTracing!.HistoryResetReason);
            Assert.False(stat.Frame!.PathTracing!.CanContinueProgressiveAccumulation);
            await AssertIdleAsync(emptyFixture, emptyRenderer, expectedPresents: 1);
        }

        // 4) Suspending mid-accumulation halts immediately; unsuspending resumes cleanly to cap.
        var suspendRenderer = new PathTracingContractRenderer { GateFramePermits = true };
        var suspendQuality = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1,
            PipelineMode: RenderPipelineMode.PathTracing,
            PathTracing: new PathTracingOptions(ProgressiveAccumulation: true, MaxAccumulatedFrames: 3));
        using (var suspendFixture = Create(_ => suspendRenderer, host => host.Quality = suspendQuality))
        {
            try
            {
                Assert.Equal(0, await Next(suspendRenderer.PermitWaits));
                suspendRenderer.ReleasePermit(0);
                var frame1 = await Next(suspendFixture.Callbacks);
                Assert.Equal(1, frame1.Frame!.PathTracing!.AccumulatedFrames);

                // Permit 1 is queued for frame 2; suspend cancels it and stops all work.
                Assert.Equal(1, await Next(suspendRenderer.PermitWaits));
                suspendFixture.Host.IsSuspended = true;
                await AssertIdleAsync(suspendFixture, suspendRenderer, expectedPresents: 1);

                // Resuming completes frames 2 and 3 and stops at cap.
                suspendFixture.Host.IsSuspended = false;
                Assert.Equal(2, await Next(suspendRenderer.PermitWaits));
                suspendRenderer.ReleasePermit(2);
                var frame2 = await Next(suspendFixture.Callbacks);
                Assert.Equal(2, frame2.Frame!.PathTracing!.AccumulatedFrames);

                Assert.Equal(3, await Next(suspendRenderer.PermitWaits));
                suspendRenderer.ReleasePermit(3);
                var frame3 = await Next(suspendFixture.Callbacks);
                Assert.Equal(3, frame3.Frame!.PathTracing!.AccumulatedFrames);
                await AssertIdleAsync(suspendFixture, suspendRenderer, expectedPresents: 3);
            }
            finally
            {
                suspendRenderer.ReleaseAllPermits();
            }
        }
        return true;
    }, Token);

    [Fact]
    public async Task StopPlaybackWithoutInFlightFrameOrPacingResumesFullSamplesAndAccumulation() => await dispatcher.Dispatch(async () =>
    {
        var ptOptions = new PathTracingOptions(
            ShadingMode: PathTracingShadingMode.Physical,
            SamplesPerFrame: 4,
            MaxBounces: 4,
            ProgressiveAccumulation: true,
            MaxAccumulatedFrames: 3,
            InteractiveSamplesPerFrame: 1);
        var quality = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1,
            PipelineMode: RenderPipelineMode.PathTracing,
            PathTracing: ptOptions);

        var sceneOverride = new MutableSceneOverride();
        // PacesPresentation = false and PlaybackAdvance = null: playback renders 1 spp and stops idle
        // with zero in-flight frames or frame permits.
        var renderer = new PathTracingContractRenderer { PacesPresentation = false };
        using var f = Create(_ => renderer, host =>
        {
            host.Quality = quality;
            host.FrameDecorator = sceneOverride.Decorate;
        });

        await CollectUntilConvergedAsync(f, expectedFrames: 3);
        await AssertIdleAsync(f, renderer, expectedPresents: 3);

        // Start playback without pacing; render one downsampled playback frame and verify idle at 1 spp.
        f.Host.SetPlaybackActive(true);
        sceneOverride.MoveVertices(1.25f);
        f.Host.RequestRender();
        var playStat = await Next(f.Callbacks);
        Assert.True(renderer.LastFrameInteractive);
        Assert.Equal(1, playStat.Frame!.PathTracing!.EffectiveSamplesPerFrame);
        Assert.Equal(1, playStat.Frame!.PathTracing!.AccumulatedFrames);
        await AssertIdleAsync(f, renderer, expectedPresents: 4);

        // Stop playback while completely idle (no in-flight frame): must reset downsampled history,
        // upgrade to 4 spp, and converge cleanly to cap (1 -> 2 -> 3).
        f.Host.SetPlaybackActive(false);
        var resumed1 = await Next(f.Callbacks);
        Assert.False(renderer.LastFrameInteractive);
        Assert.True(resumed1.Frame!.PathTracing!.HistoryReset);
        Assert.Equal(PathTracingHistoryKey.InteractiveSampleUpgradeResetReason, resumed1.Frame!.PathTracing!.HistoryResetReason);
        Assert.Equal(4, resumed1.Frame!.PathTracing!.EffectiveSamplesPerFrame);
        Assert.Equal(1, resumed1.Frame!.PathTracing!.AccumulatedFrames);

        var resumed2 = await Next(f.Callbacks);
        Assert.False(renderer.LastFrameInteractive);
        Assert.Equal(4, resumed2.Frame!.PathTracing!.EffectiveSamplesPerFrame);
        Assert.Equal(2, resumed2.Frame!.PathTracing!.AccumulatedFrames);

        var resumed3 = await Next(f.Callbacks);
        Assert.False(renderer.LastFrameInteractive);
        Assert.Equal(4, resumed3.Frame!.PathTracing!.EffectiveSamplesPerFrame);
        Assert.Equal(3, resumed3.Frame!.PathTracing!.AccumulatedFrames);
        await AssertIdleAsync(f, renderer, expectedPresents: 7);

        // Same no-in-flight-frame stop in non-progressive mode: upgrades once from 1 spp to 4 spp and stops.
        f.Host.Quality = quality with { PathTracing = ptOptions with { ProgressiveAccumulation = false } };
        var nonProgInitial = await Next(f.Callbacks);
        Assert.Equal(4, nonProgInitial.Frame!.PathTracing!.EffectiveSamplesPerFrame);
        await AssertIdleAsync(f, renderer, expectedPresents: 8);

        f.Host.SetPlaybackActive(true);
        sceneOverride.MoveVertices(2.5f);
        f.Host.RequestRender();
        var nonProgPlay = await Next(f.Callbacks);
        Assert.True(renderer.LastFrameInteractive);
        Assert.Equal(1, nonProgPlay.Frame!.PathTracing!.EffectiveSamplesPerFrame);
        await AssertIdleAsync(f, renderer, expectedPresents: 9);

        f.Host.SetPlaybackActive(false);
        var nonProgStopped = await Next(f.Callbacks);
        Assert.False(renderer.LastFrameInteractive);
        Assert.Equal(4, nonProgStopped.Frame!.PathTracing!.EffectiveSamplesPerFrame);
        await AssertIdleAsync(f, renderer, expectedPresents: 10);
        return true;
    }, Token);

    [Fact]
    public async Task ReleasingInteractionWhileInteractiveFrameIsInFlightUpgradesAfterPresent() => await dispatcher.Dispatch(async () =>
    {
        var ptOptions = new PathTracingOptions(
            ShadingMode: PathTracingShadingMode.Physical,
            SamplesPerFrame: 4,
            MaxBounces: 4,
            ProgressiveAccumulation: false,
            MaxAccumulatedFrames: 4,
            InteractiveSamplesPerFrame: 1);
        var quality = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1,
            PipelineMode: RenderPipelineMode.PathTracing,
            PathTracing: ptOptions);

        var renderer = new PathTracingContractRenderer { GatePresents = true };
        using var f = Create(_ => renderer, host => host.Quality = quality);
        try
        {
            // Initial non-interactive 4 spp frame.
            Assert.Equal(0, await Next(renderer.PresentStarts));
            renderer.ReleasePresent(0);
            var initial = await Next(f.Callbacks);
            Assert.Equal(4, initial.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            await AssertIdleAsync(f, renderer, expectedPresents: 1);

            // Start interactive scrub and wait until the interactive frame is mid-PresentAsync.
            f.Host.SetInteractiveScrubbing(true);
            f.Host.RequestRender();
            Assert.Equal(1, await Next(renderer.PresentStarts));

            // Release scrub BEFORE PresentAsync completes: old Statistics still reports 4 spp, so
            // recovery relies on ShouldRequestNextFrameAfterPresent seeing presentedFrame.TemporalState.Interactive.
            f.Host.SetInteractiveScrubbing(false);
            renderer.ReleasePresent(1);
            var inFlightInteractive = await Next(f.Callbacks);
            Assert.True(renderer.LastFrameInteractive);
            Assert.Equal(1, inFlightInteractive.Frame!.PathTracing!.EffectiveSamplesPerFrame);

            // Post-present scheduling must automatically request the upgraded 4 spp frame and stop.
            Assert.Equal(2, await Next(renderer.PresentStarts));
            renderer.ReleasePresent(2);
            var upgraded = await Next(f.Callbacks);
            Assert.False(renderer.LastFrameInteractive);
            Assert.Equal(4, upgraded.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            await AssertIdleAsync(f, renderer, expectedPresents: 3);
        }
        finally
        {
            renderer.ReleaseAll();
        }
        return true;
    }, Token);

    [Fact]
    public async Task MainLightCameraGizmoPilotModeAndLightControllerReleaseResumePathTracing() => await dispatcher.Dispatch(async () =>
    {
        var ptOptions = new PathTracingOptions(
            ShadingMode: PathTracingShadingMode.Physical,
            SamplesPerFrame: 4,
            MaxBounces: 4,
            ProgressiveAccumulation: true,
            MaxAccumulatedFrames: 3,
            InteractiveSamplesPerFrame: 1);
        var quality = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1,
            PipelineMode: RenderPipelineMode.PathTracing,
            PathTracing: ptOptions);

        var scenePose = new PmmCameraPose(new Vector3(0, 10, 0), Vector3.Zero, -45f, 30f, true);
        var inspector = new EditorSceneInspectorViewModel(scenePose);
        // Deliberately pass no-op redraw delegates so recovery depends on EditorViewportHost.Input.cs.
        var mainLight = new EditorMainLightViewport(inspector, () => true, () => { });
        var cameraCtrl = new EditorCameraViewportController(
            inspector, _ => null, () => false, () => { }, () => { }, () => { });

        var renderer = new PathTracingContractRenderer();
        using var f = Create(_ => renderer, host =>
        {
            host.Quality = quality;
            host.MainLightViewport = mainLight;
            host.CameraController = cameraCtrl;
            // Passively reflect inspector.LightPose without calling RequestRender, so release recovery
            // is proven to come solely from EditorViewportHost.Input.cs.
            host.FrameDecorator = frame => frame with { Light = inspector.LightPose };
        }, width: 640, height: 480);

        await CollectUntilConvergedAsync(f, expectedFrames: 3);
        await AssertIdleAsync(f, renderer, expectedPresents: 3);

        // 1) MainLightViewport normal WM_LBUTTONUP (0x202) release resumes path tracing from 1 spp.
        var rawMainFrame = new PreviewFrame(640, 480, 0,
            new(new(SceneSnapshot.CreateEmpty(f.Host.CurrentCamera), [])), null, null, null) { ResolvedCamera = f.Host.CurrentCamera };
        var mainHandlePx = mainLight.Decorate(rawMainFrame, f.Host.CurrentCamera).Scene.EditorOverlay!.Lines
            .First(line => line.Shape == ViewportOverlayShape.Circle).Start * new Vector2(640, 480);
        int mainEndX = (int)MathF.Round(mainHandlePx.X) + 18;
        int mainEndY = (int)MathF.Round(mainHandlePx.Y) - 10;
        Assert.True(mainLight.TryBegin(mainHandlePx, f.Host.CurrentCamera, 640, 480));
        Assert.True(mainLight.IsDragging);
        mainLight.Move(new Vector2(mainEndX, mainEndY));
        f.Host.RequestRender();
        var mainDragFrame = await Next(f.Callbacks);
        Assert.True(renderer.LastFrameInteractive);
        Assert.Equal(1, mainDragFrame.Frame!.PathTracing!.EffectiveSamplesPerFrame);
        Assert.Equal(1, mainDragFrame.Frame!.PathTracing!.AccumulatedFrames);
        await AssertIdleAsync(f, renderer, expectedPresents: 4);

        InvokeWindowMessage(f.Host, 0x202, nint.Zero, PackPoint(mainEndX, mainEndY));
        Assert.False(mainLight.IsDragging);
        var mainResumed1 = await Next(f.Callbacks);
        Assert.False(renderer.LastFrameInteractive);
        Assert.True(mainResumed1.Frame!.PathTracing!.HistoryReset);
        Assert.Equal(PathTracingHistoryKey.InteractiveSampleUpgradeResetReason, mainResumed1.Frame!.PathTracing!.HistoryResetReason);
        Assert.Equal(4, mainResumed1.Frame!.PathTracing!.EffectiveSamplesPerFrame);
        Assert.Equal(1, mainResumed1.Frame!.PathTracing!.AccumulatedFrames);
        var mainResumed2 = await Next(f.Callbacks);
        Assert.Equal(2, mainResumed2.Frame!.PathTracing!.AccumulatedFrames);
        var mainResumed3 = await Next(f.Callbacks);
        Assert.Equal(3, mainResumed3.Frame!.PathTracing!.AccumulatedFrames);
        await AssertIdleAsync(f, renderer, expectedPresents: 7);

        // 2) CameraController normal WM_LBUTTONUP (0x202) release in free-camera mode resumes path tracing.
        f.Host.SetCameraPilotMode(false, initializeFreeViewOffset: true);
        await CollectUntilConvergedAsync(f, expectedFrames: 3);
        await AssertIdleAsync(f, renderer, expectedPresents: 10);

        Assert.True(LightViewportInteraction.TryProject(
            scenePose.CreateCamera().Eye, f.Host.CurrentCamera, 640, 480, out var eyePx));
        Assert.True(cameraCtrl.TryBeginDrag(eyePx, f.Host.CurrentCamera, 640, 480, isDoubleClick: false));
        Assert.True(cameraCtrl.IsDragging);
        f.Host.RequestRender();
        var camDragFrame = await Next(f.Callbacks);
        Assert.True(renderer.LastFrameInteractive);
        Assert.Equal(1, camDragFrame.Frame!.PathTracing!.EffectiveSamplesPerFrame);
        await AssertIdleAsync(f, renderer, expectedPresents: 11);

        InvokeWindowMessage(f.Host, 0x202, nint.Zero, PackPoint((int)eyePx.X, (int)eyePx.Y));
        Assert.False(cameraCtrl.IsDragging);
        var camResumed = await Next(f.Callbacks);
        Assert.False(renderer.LastFrameInteractive);
        Assert.Equal(4, camResumed.Frame!.PathTracing!.EffectiveSamplesPerFrame);
        while (camResumed.Frame!.PathTracing!.CanContinueProgressiveAccumulation)
            camResumed = await Next(f.Callbacks);
        Assert.Equal(3, camResumed.Frame!.PathTracing!.AccumulatedFrames);
        int presentsAfterCameraGizmo = renderer.PresentCount;
        await AssertIdleAsync(f, renderer, expectedPresents: presentsAfterCameraGizmo);

        // 3) SetCameraPilotMode with unchanged pilot mode while dragButton != 0 clears dragButton and recovers.
        typeof(EditorViewportHost).GetField("dragButton", InternalInstance)!.SetValue(f.Host, 0x201u);
        f.Host.RequestRender();
        var orbitDragFrame = await Next(f.Callbacks);
        Assert.True(renderer.LastFrameInteractive);
        Assert.Equal(1, orbitDragFrame.Frame!.PathTracing!.EffectiveSamplesPerFrame);
        await AssertIdleAsync(f, renderer, expectedPresents: presentsAfterCameraGizmo + 1);

        f.Host.SetCameraPilotMode(pilot: false);
        var pilotRecovered = await Next(f.Callbacks);
        Assert.False(renderer.LastFrameInteractive);
        Assert.Equal(4, pilotRecovered.Frame!.PathTracing!.EffectiveSamplesPerFrame);
        int presentsAfterPilotRecovery = renderer.PresentCount;
        await AssertIdleAsync(f, renderer, expectedPresents: presentsAfterPilotRecovery);

        // 4) LightController uses unified IsDragging predicate: parameterPreview (IsInteracting && !IsDragging)
        // never gets stuck in interactive mode, and dragging + WM_LBUTTONUP (0x202) cleanly recovers.
        using var lightWorkspace = new EditorProjectWorkspace();
        var dummyModel = MorphApplicationTests.Model([]);
        string dummyPath = Path.Combine(Path.GetTempPath(), "mda-pt-accum-light-fixture.pmx");
        lightWorkspace.AddModel(dummyPath, EditorProjectWorkspace.CreateModelAsset(dummyModel, dummyPath, Token), ModelRole.Prop);
        var pointLight = new NativeSceneLight(Guid.NewGuid(), "key", SceneLightKind.Point, f.Host.CurrentCamera.Target, Quaternion.Identity, Vector3.One);
        lightWorkspace.EditLighting(new(new([pointLight]), pointLight.Id));
        var lightCtrl = new EditorLightViewportController(lightWorkspace, lightWorkspace.EditLighting, () => { });
        lightCtrl.Select(pointLight.Id);
        f.Host.LightController = lightCtrl;
        Assert.True(lightCtrl.SetParameterPreview(new(lightWorkspace.Session!.Lighting, pointLight.Id)));
        Assert.True(lightCtrl.IsInteracting);
        Assert.False(lightCtrl.IsDragging);
        f.Host.RequestRender();
        var previewFrame = await Next(f.Callbacks);
        Assert.False(renderer.LastFrameInteractive);
        Assert.Equal(4, previewFrame.Frame!.PathTracing!.EffectiveSamplesPerFrame);
        Assert.True(lightCtrl.SetParameterPreview(null));

        // Present a frame decorated by LightController so TryBeginDrag can pick the light handle,
        // then verify WM_LBUTTONUP (0x202) recovers from 1 spp -> 4 spp with a no-op redraw delegate.
        var lightSnapshot = lightWorkspace.Session!.CaptureRenderSnapshot();
        var lightDecorated = lightCtrl.DecorateFrame(new PreviewFrame(640, 480, lightSnapshot.SourceFrame, lightSnapshot.Scene,
            lightSnapshot.Camera, lightSnapshot.Light, lightSnapshot.SelfShadow) { ResolvedCamera = f.Host.CurrentCamera });
        lightCtrl.FramePresented(lightDecorated);
        Assert.True(LightViewportInteraction.TryProject(pointLight.Position, f.Host.CurrentCamera, 640, 480, out var lightPx));
        int lx = (int)MathF.Round(lightPx.X), ly = (int)MathF.Round(lightPx.Y);
        Assert.True(lightCtrl.TryBeginDrag(lx, ly, 640, 480, f.Host.CurrentCamera));
        Assert.True(lightCtrl.IsDragging);
        f.Host.RequestRender();
        var lightDragFrame = await Next(f.Callbacks);
        Assert.True(renderer.LastFrameInteractive);
        Assert.Equal(1, lightDragFrame.Frame!.PathTracing!.EffectiveSamplesPerFrame);
        int presentsDuringLightDrag = renderer.PresentCount;
        await AssertIdleAsync(f, renderer, expectedPresents: presentsDuringLightDrag);

        InvokeWindowMessage(f.Host, 0x202, nint.Zero, PackPoint(lx, ly));
        Assert.False(lightCtrl.IsDragging);
        var lightResumed = await Next(f.Callbacks);
        Assert.False(renderer.LastFrameInteractive);
        Assert.Equal(4, lightResumed.Frame!.PathTracing!.EffectiveSamplesPerFrame);
        while (lightResumed.Frame!.PathTracing!.CanContinueProgressiveAccumulation)
            lightResumed = await Next(f.Callbacks);
        await AssertIdleAsync(f, renderer, expectedPresents: renderer.PresentCount);
        return true;
    }, Token);

    [Fact]
    public async Task EmptySceneInteractionReleaseDoesNotTriggerExtraRenderAndBoundsAreValidated() => await dispatcher.Dispatch(async () =>
    {
        // Defensive bounds on PathTracingHistoryKey helpers.
        Assert.False(PathTracingHistoryKey.CanContinueProgressiveAccumulation(true, true, -1, 256, "None"));
        Assert.False(PathTracingHistoryKey.CanContinueProgressiveAccumulation(true, true, 0, 0, "None"));
        Assert.False(PathTracingHistoryKey.CanContinueProgressiveAccumulation(true, true, 1, 256, PathTracingHistoryKey.EmptySceneResetReason));
        Assert.True(PathTracingHistoryKey.CanContinueProgressiveAccumulation(true, true, 0, 256, "FirstFrame"));

        Assert.False(PathTracingHistoryKey.CanUpgradeInteractiveSamples(false, 4, 1, "None"));
        Assert.False(PathTracingHistoryKey.CanUpgradeInteractiveSamples(true, 0, 0, "None"));
        Assert.False(PathTracingHistoryKey.CanUpgradeInteractiveSamples(true, 4, 4, "None"));
        Assert.False(PathTracingHistoryKey.CanUpgradeInteractiveSamples(true, 4, 1, PathTracingHistoryKey.EmptySceneResetReason));
        Assert.True(PathTracingHistoryKey.CanUpgradeInteractiveSamples(true, 4, 1, "None"));

        // Empty scene with SamplesPerFrame > InteractiveSamplesPerFrame:
        // releasing interactive scrub must NOT trigger any redundant empty-scene render.
        var emptyRenderer = new PathTracingContractRenderer();
        var ptQuality = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1,
            PipelineMode: RenderPipelineMode.PathTracing,
            PathTracing: new PathTracingOptions(
                SamplesPerFrame: 4,
                ProgressiveAccumulation: true,
                MaxAccumulatedFrames: 16,
                InteractiveSamplesPerFrame: 1));
        using var emptyFixture = Create(_ => emptyRenderer, host => host.Quality = ptQuality, emptyScene: true);

        var initial = await Next(emptyFixture.Callbacks);
        Assert.Equal(PathTracingHistoryKey.EmptySceneResetReason, initial.Frame!.PathTracing!.HistoryResetReason);
        Assert.False(initial.Frame!.PathTracing!.CanUpgradeInteractiveSamples);
        await AssertIdleAsync(emptyFixture, emptyRenderer, expectedPresents: 1);

        emptyFixture.Host.SetInteractiveScrubbing(true);
        emptyFixture.Host.RequestRender();
        var interactiveEmpty = await Next(emptyFixture.Callbacks);
        Assert.True(emptyRenderer.LastFrameInteractive);
        Assert.Equal(1, interactiveEmpty.Frame!.PathTracing!.EffectiveSamplesPerFrame);
        Assert.Equal(4, interactiveEmpty.Frame!.PathTracing!.RequestedSamplesPerFrame);
        Assert.Equal(PathTracingHistoryKey.EmptySceneResetReason, interactiveEmpty.Frame!.PathTracing!.HistoryResetReason);
        Assert.False(interactiveEmpty.Frame!.PathTracing!.CanUpgradeInteractiveSamples);
        await AssertIdleAsync(emptyFixture, emptyRenderer, expectedPresents: 2);

        // Releasing scrub on an empty scene must stay completely idle (no redundant 3rd render).
        emptyFixture.Host.SetInteractiveScrubbing(false);
        await AssertIdleAsync(emptyFixture, emptyRenderer, expectedPresents: 2);
        return true;
    }, Token);

    [Fact]
    public async Task CappedInteractiveHistoryWithMaxAccumulatedFramesOneResetsAndDispatchesFullSamplesOnRelease() => await dispatcher.Dispatch(async () =>
    {
        var ptOptions = new PathTracingOptions(
            ShadingMode: PathTracingShadingMode.Physical,
            SamplesPerFrame: 4,
            MaxBounces: 4,
            ProgressiveAccumulation: true,
            MaxAccumulatedFrames: 1,
            InteractiveSamplesPerFrame: 1);
        var quality = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1,
            PipelineMode: RenderPipelineMode.PathTracing,
            PathTracing: ptOptions);

        // 1) Idle release after interactive 1 spp frame hits MaxAccumulatedFrames=1 cap.
        var sceneOverride = new MutableSceneOverride();
        var renderer = new PathTracingContractRenderer();
        using (var f = Create(_ => renderer, host =>
        {
            host.Quality = quality;
            host.FrameDecorator = sceneOverride.Decorate;
        }))
        {
            var initial = await Next(f.Callbacks);
            Assert.Equal(4, initial.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            Assert.Equal(1, initial.Frame!.PathTracing!.AccumulatedFrames);
            Assert.Equal(1, renderer.TraceDispatchCount);
            await AssertIdleAsync(f, renderer, expectedPresents: 1);

            // Drag + move reaches MaxAccumulatedFrames=1 at 1 spp.
            f.Host.SetInteractiveScrubbing(true);
            sceneOverride.MoveVertices(0.75f);
            f.Host.RequestRender();
            var dragStat = await Next(f.Callbacks);
            Assert.True(renderer.LastFrameInteractive);
            Assert.Equal(1, dragStat.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            Assert.Equal(1, dragStat.Frame!.PathTracing!.AccumulatedFrames);
            Assert.False(dragStat.Frame!.PathTracing!.CanContinueProgressiveAccumulation);
            Assert.True(dragStat.Frame!.PathTracing!.CanUpgradeInteractiveSamples);
            Assert.Equal(2, renderer.TraceDispatchCount);
            await AssertIdleAsync(f, renderer, expectedPresents: 2);

            // Releasing scrub MUST reset capped interactive history and dispatch a real full 4 spp trace.
            f.Host.SetInteractiveScrubbing(false);
            var upgraded = await Next(f.Callbacks);
            Assert.False(renderer.LastFrameInteractive);
            Assert.True(upgraded.Frame!.PathTracing!.HistoryReset);
            Assert.Equal(PathTracingHistoryKey.InteractiveSampleUpgradeResetReason, upgraded.Frame!.PathTracing!.HistoryResetReason);
            Assert.Equal(4, upgraded.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            Assert.Equal(1, upgraded.Frame!.PathTracing!.AccumulatedFrames);
            Assert.False(upgraded.Frame!.PathTracing!.CanContinueProgressiveAccumulation);
            Assert.False(upgraded.Frame!.PathTracing!.CanUpgradeInteractiveSamples);
            Assert.Equal(3, renderer.TraceDispatchCount);
            await AssertIdleAsync(f, renderer, expectedPresents: 3);

            // Subsequent stationary render at full 4 spp cap hits alreadyConverged (zero extra trace dispatches).
            f.Host.RequestRender();
            var stationary = await Next(f.Callbacks);
            Assert.False(stationary.Frame!.PathTracing!.HistoryReset);
            Assert.Equal("None", stationary.Frame!.PathTracing!.HistoryResetReason);
            Assert.Equal(4, stationary.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            Assert.Equal(1, stationary.Frame!.PathTracing!.AccumulatedFrames);
            Assert.Equal(3, renderer.TraceDispatchCount);
            await AssertIdleAsync(f, renderer, expectedPresents: 4);
        }

        // 2) In-flight release while interactive 1 spp frame with MaxAccumulatedFrames=1 is mid-PresentAsync.
        var inFlightOverride = new MutableSceneOverride();
        var gatedRenderer = new PathTracingContractRenderer { GatePresents = true };
        using (var f = Create(_ => gatedRenderer, host =>
        {
            host.Quality = quality;
            host.FrameDecorator = inFlightOverride.Decorate;
        }))
        {
            try
            {
                Assert.Equal(0, await Next(gatedRenderer.PresentStarts));
                gatedRenderer.ReleasePresent(0);
                var initial = await Next(f.Callbacks);
                Assert.Equal(4, initial.Frame!.PathTracing!.EffectiveSamplesPerFrame);
                Assert.Equal(1, gatedRenderer.TraceDispatchCount);

                f.Host.SetInteractiveScrubbing(true);
                inFlightOverride.MoveVertices(1.5f);
                f.Host.RequestRender();
                Assert.Equal(1, await Next(gatedRenderer.PresentStarts));

                // Release before the interactive frame finishes presenting.
                f.Host.SetInteractiveScrubbing(false);
                gatedRenderer.ReleasePresent(1);
                var inFlightInteractive = await Next(f.Callbacks);
                Assert.True(gatedRenderer.LastFrameInteractive);
                Assert.Equal(1, inFlightInteractive.Frame!.PathTracing!.EffectiveSamplesPerFrame);
                Assert.Equal(1, inFlightInteractive.Frame!.PathTracing!.AccumulatedFrames);
                Assert.Equal(2, gatedRenderer.TraceDispatchCount);

                // Post-present scheduling requests full 4 spp; renderer must reset history and actually trace.
                Assert.Equal(2, await Next(gatedRenderer.PresentStarts));
                gatedRenderer.ReleasePresent(2);
                var upgraded = await Next(f.Callbacks);
                Assert.False(gatedRenderer.LastFrameInteractive);
                Assert.True(upgraded.Frame!.PathTracing!.HistoryReset);
                Assert.Equal(PathTracingHistoryKey.InteractiveSampleUpgradeResetReason, upgraded.Frame!.PathTracing!.HistoryResetReason);
                Assert.Equal(4, upgraded.Frame!.PathTracing!.EffectiveSamplesPerFrame);
                Assert.Equal(1, upgraded.Frame!.PathTracing!.AccumulatedFrames);
                Assert.Equal(3, gatedRenderer.TraceDispatchCount);
                await AssertIdleAsync(f, gatedRenderer, expectedPresents: 3);
            }
            finally
            {
                gatedRenderer.ReleaseAll();
            }
        }
        return true;
    }, Token);

    [Fact]
    public async Task MultiFrameCappedInteractiveHistoryResetsAndConvergesFullSamplesOnRelease() => await dispatcher.Dispatch(async () =>
    {
        var ptOptions = new PathTracingOptions(
            ShadingMode: PathTracingShadingMode.Physical,
            SamplesPerFrame: 4,
            MaxBounces: 4,
            ProgressiveAccumulation: true,
            MaxAccumulatedFrames: 3,
            InteractiveSamplesPerFrame: 1);
        var quality = new ViewQualityOptions(
            Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1,
            PipelineMode: RenderPipelineMode.PathTracing,
            PathTracing: ptOptions);

        var sceneOverride = new MutableSceneOverride();
        var renderer = new PathTracingContractRenderer();
        using var f = Create(_ => renderer, host =>
        {
            host.Quality = quality;
            host.FrameDecorator = sceneOverride.Decorate;
        });

        await CollectUntilConvergedAsync(f, expectedFrames: 3);
        Assert.Equal(3, renderer.TraceDispatchCount);
        await AssertIdleAsync(f, renderer, expectedPresents: 3);

        // Hold interactive scrub and accumulate 3 interactive 1 spp frames all the way to MaxAccumulatedFrames=3.
        f.Host.SetInteractiveScrubbing(true);
        sceneOverride.MoveVertices(2.0f);
        for (int expectedAccum = 1; expectedAccum <= 3; expectedAccum++)
        {
            f.Host.RequestRender();
            var interactiveFrame = await Next(f.Callbacks);
            Assert.True(renderer.LastFrameInteractive);
            Assert.Equal(1, interactiveFrame.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            Assert.Equal(expectedAccum, interactiveFrame.Frame!.PathTracing!.AccumulatedFrames);
            Assert.Equal(expectedAccum == 1, interactiveFrame.Frame!.PathTracing!.HistoryReset);
        }
        Assert.Equal(6, renderer.TraceDispatchCount);

        // One more stationary interactive frame at cap skips tracing while preserving downsampled provenance.
        f.Host.RequestRender();
        var cappedInteractive = await Next(f.Callbacks);
        Assert.True(renderer.LastFrameInteractive);
        Assert.Equal(1, cappedInteractive.Frame!.PathTracing!.EffectiveSamplesPerFrame);
        Assert.Equal(3, cappedInteractive.Frame!.PathTracing!.AccumulatedFrames);
        Assert.False(cappedInteractive.Frame!.PathTracing!.CanContinueProgressiveAccumulation);
        Assert.True(cappedInteractive.Frame!.PathTracing!.CanUpgradeInteractiveSamples);
        Assert.Equal(6, renderer.TraceDispatchCount);
        await AssertIdleAsync(f, renderer, expectedPresents: 7);

        // Release scrub: MUST reset capped interactive history and dispatch 3 real full 4 spp frames (1 -> 2 -> 3).
        f.Host.SetInteractiveScrubbing(false);
        var upgraded = await CollectUntilConvergedAsync(f, expectedFrames: 3);
        Assert.False(renderer.LastFrameInteractive);
        Assert.True(upgraded[0].Frame!.PathTracing!.HistoryReset);
        Assert.Equal(PathTracingHistoryKey.InteractiveSampleUpgradeResetReason, upgraded[0].Frame!.PathTracing!.HistoryResetReason);
        Assert.All(upgraded, stat => Assert.Equal(4, stat.Frame!.PathTracing!.EffectiveSamplesPerFrame));
        Assert.Equal(9, renderer.TraceDispatchCount);
        await AssertIdleAsync(f, renderer, expectedPresents: 10);

        // Subsequent stationary request stays converged with zero additional trace dispatches.
        f.Host.RequestRender();
        var postConverged = await Next(f.Callbacks);
        Assert.False(postConverged.Frame!.PathTracing!.HistoryReset);
        Assert.Equal("None", postConverged.Frame!.PathTracing!.HistoryResetReason);
        Assert.Equal(3, postConverged.Frame!.PathTracing!.AccumulatedFrames);
        Assert.Equal(9, renderer.TraceDispatchCount);
        await AssertIdleAsync(f, renderer, expectedPresents: 11);
        return true;
    }, Token);

    private static nint PackPoint(int x, int y) => new((y << 16) | (x & 0xffff));

    private static void InvokeWindowMessage(EditorViewportHost host, uint message, nint wParam, nint lParam)
    {
        var method = typeof(EditorViewportHost).GetMethod("OnWindowMessage", InternalInstance)!;
        method.Invoke(host, [nint.Zero, message, wParam, lParam]);
    }

    private static async Task<List<EditorViewportPresentationStatistics>> CollectUntilConvergedAsync(Fixture f, int expectedFrames)
    {
        var list = new List<EditorViewportPresentationStatistics>(expectedFrames);
        for (int i = 0; i < expectedFrames; i++)
        {
            var stat = await Next(f.Callbacks);
            list.Add(stat);
            Assert.Equal(i + 1, stat.Frame!.PathTracing!.AccumulatedFrames);
        }
        Assert.False(list[^1].Frame!.PathTracing!.CanContinueProgressiveAccumulation);
        return list;
    }

    private static async Task AssertIdleAsync(Fixture f, PathTracingContractRenderer renderer, int expectedPresents)
    {
        await Task.Delay(60, Token);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(expectedPresents, renderer.PresentCount);
        Assert.False(f.Callbacks.Reader.TryRead(out _));
        Assert.False(renderer.PermitWaits.Reader.TryRead(out _));
        Assert.False(f.Errors.Reader.TryRead(out _));
    }

    private static Task<T> Next<T>(Channel<T> channel) =>
        channel.Reader.ReadAsync(Token).AsTask().WaitAsync(Timeout, Token);

    private sealed class MutableSceneOverride
    {
        private SceneSnapshot? currentMesh;

        public void MoveVertices(float offsetX)
        {
            if (currentMesh is null) return;
            currentMesh = currentMesh.WithDeformedVertices(
            [
                new(new(-1f + offsetX, 0f, 0f), -Vector3.UnitZ, new(0, 1)),
                new(new(1f + offsetX, 0f, 0f), -Vector3.UnitZ, new(1, 1)),
                new(new(0f + offsetX, 2f, 0f), -Vector3.UnitZ, new(0.5f, 0)),
            ]);
        }

        public void SetMaterialDiffuse(Vector4 diffuse)
        {
            if (currentMesh is null) return;
            var prev = currentMesh.Materials[0];
            currentMesh = currentMesh.WithMaterials([prev with { Diffuse = diffuse }]);
        }

        public PreviewFrame Decorate(PreviewFrame frame)
        {
            currentMesh ??= frame.Scene.Surface.Snapshot;
            if (ReferenceEquals(currentMesh, frame.Scene.Surface.Snapshot)) return frame;
            var s = frame.Scene;
            var surface = new OriginalStyleScene(currentMesh, s.Surface.Materials, s.Surface.Profile);
            return frame with
            {
                Scene = new(surface, s.Outline, s.OutlineOptions, s.Options, s.Materials, s.Lighting, s.EditorOverlay)
            };
        }
    }

    private static OriginalFrameScene BuildBaseScene()
    {
        var camera = new SceneCamera(new(0, 10, -45), new(0, 10, 0), Vector3.UnitY, 20f, 0.1f, 500f, VerticalFovDegrees: 30f, LeftHanded: true);
        SceneVertex[] vertices =
        [
            new(new(-1f, 0f, 0f), -Vector3.UnitZ, new(0, 1)),
            new(new(1f, 0f, 0f), -Vector3.UnitZ, new(1, 1)),
            new(new(0f, 2f, 0f), -Vector3.UnitZ, new(0.5f, 0)),
        ];
        var mesh = new SceneSnapshot(vertices, [0u, 1u, 2u],
            [new SceneMaterial("tri", 0, 3, Vector4.One, Vector3.One * 0.2f, Vector3.One * 0.4f, 16f)], [], camera: camera);
        var outline = new OriginalOutlineData(vertices.Select(v =>
            new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 1, 0)).ToArray(),
            [new(1, Vector4.One)]);
        return new OriginalFrameScene(
            new(mesh, [new(new(0.5f))]),
            outline,
            new(Vector4.Zero, Matrix4x4.Identity, new(0, 0, 10), 30, 1),
            new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false),
            [new OriginalFrameMaterialFlags(true, true, false)]);
    }

    private static Fixture Create(
        Func<ViewRenderRequest, IEditorViewportRenderer> factory,
        Action<EditorViewportHost>? configure = null,
        bool emptyScene = false,
        int width = 64,
        int height = 64)
    {
        SceneProjectSession? project = null;
        if (!emptyScene)
        {
            var layout = new SceneCompositionEditor();
            layout.Add("triangle", "triangle.pmx", ModelRole.Character, BuildBaseScene());
            project = new SceneProjectSession(layout, new(), [], new StarMcBodyViewProfileTests.NoPhysics(), cancellationToken: Token);
        }
        var host = new EditorViewportHost(() => (width, height), factory);
        var f = new Fixture(host, project);
        if (project is not null)
            host.SnapshotProvider = requests => project.CaptureRenderSnapshot(requests);
        host.FramePresented += value => f.Callbacks.Writer.TryWrite(value);
        host.Error += value => f.Errors.Writer.TryWrite(value);
        configure?.Invoke(host);
        host.Project = project;
        host.RequestRender();
        return f;
    }

    private sealed class Fixture(EditorViewportHost host, SceneProjectSession? project) : IDisposable
    {
        public EditorViewportHost Host { get; } = host;
        public SceneProjectSession? Project { get; } = project;
        public Channel<EditorViewportPresentationStatistics> Callbacks { get; } = Channel.CreateUnbounded<EditorViewportPresentationStatistics>();
        public Channel<Exception> Errors { get; } = Channel.CreateUnbounded<Exception>();
        public void Dispose() { Host.Dispose(); Project?.Dispose(); }
    }

    // Exercises the real D3D12RealtimeViewRenderer.ApplyRealtimePathTracingOptions + PathTracingHistoryKey
    // + D3D12RealtimeViewRenderer.ToViewPresentationStatistics + EditorViewportRenderer.ToPresentationStatistics
    // contract without requiring a GPU device.
    private sealed class PathTracingContractRenderer : IEditorViewportRenderer
    {
        private readonly object gate = new();
        private readonly List<TaskCompletionSource> permits = [];
        private readonly List<TaskCompletionSource> presentGates = [];
        private ViewQualityOptions quality = new();
        private PathTracingHistoryKey? committedKey;
        private int accumulatedFrames;
        private long presents;
        private long traceDispatches;
        private EditorViewportPresentationStatistics statistics = new(0, 0, 0, 0, 64, 64, 2, null);

        public bool PacesPresentation { get; init; }
        public bool GateFramePermits { get; init; }
        public bool GatePresents { get; init; }
        public bool LastFrameInteractive { get; private set; }
        public int PresentCount => (int)Volatile.Read(ref presents);
        public int TraceDispatchCount => (int)Volatile.Read(ref traceDispatches);
        public Channel<int> PermitWaits { get; } = Channel.CreateUnbounded<int>();
        public Channel<int> PresentStarts { get; } = Channel.CreateUnbounded<int>();
        public string AdapterName => "pt-contract-headless";
        public bool IsWarp => false;
        public ViewRendererCapabilities Capabilities { get; } = new("pt-contract", 4096, 4096, false, true);
        public IReadOnlyList<SceneObjectRenderRequest> SceneInputRequests => [];
        public EditorViewportPresentationStatistics Statistics { get { lock (gate) return statistics; } }

        public ValueTask WaitForNextFrameAsync(CancellationToken cancellationToken = default)
        {
            if (!GateFramePermits) return ValueTask.CompletedTask;
            TaskCompletionSource signal;
            int index;
            lock (gate)
            {
                index = permits.Count;
                signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
                permits.Add(signal);
            }
            PermitWaits.Writer.TryWrite(index);
            return new(signal.Task.WaitAsync(cancellationToken));
        }

        public void ReleasePermit(int index)
        {
            lock (gate) permits[index].TrySetResult();
        }

        public void ReleaseAllPermits()
        {
            lock (gate) foreach (var p in permits) p.TrySetResult();
        }

        public void ReleasePresent(int index)
        {
            lock (gate) presentGates[index].TrySetResult();
        }

        public void ReleaseAll()
        {
            lock (gate)
            {
                foreach (var p in permits) p.TrySetResult();
                foreach (var g in presentGates) g.TrySetResult();
            }
        }

        public ValueTask UpdateQualityAsync(ViewQualityOptions next, CancellationToken cancellationToken = default)
        {
            lock (gate) quality = next;
            return ValueTask.CompletedTask;
        }

        public async ValueTask PresentAsync(PreviewFrame frame, CancellationToken cancellationToken = default)
        {
            if (GatePresents)
            {
                TaskCompletionSource signal;
                int index;
                lock (gate)
                {
                    index = presentGates.Count;
                    signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    presentGates.Add(signal);
                }
                PresentStarts.Writer.TryWrite(index);
                await signal.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            ViewQualityOptions currentQuality;
            lock (gate) currentQuality = quality;

            LastFrameInteractive = frame.TemporalState.Interactive;
            var resolvedScene = D3D12ViewScene.Resolve(
                frame.Scene, frame.Camera, frame.Light, frame.SelfShadow, frame.MorphChannels,
                currentQuality, frame.ResolvedCamera, frame.CameraParentTransform);
            var preparedScene = D3D12RealtimeViewRenderer.ApplyRealtimePathTracingOptions(
                resolvedScene, currentQuality, frame.TemporalState);

            D3D12PathTracingStatistics? ptStats = null;
            var ptOptions = preparedScene.Options?.PathTracing;

            if (ptOptions is not null)
            {
                var decision = D3D12PathTracingRenderer.EvaluateFrameHistory(
                    preparedScene, frame.Width, frame.Height, ptOptions,
                    capture: false, committedKey, accumulatedFrames);

                if (preparedScene.Surface.Snapshot.Indices.Length == 0)
                {
                    committedKey = decision.CurrentKey;
                    accumulatedFrames = 1;
                    ptStats = new D3D12PathTracingStatistics(
                        true, false, "PathTracing-Contract", ptOptions.ShadingMode,
                        ptOptions.SamplesPerFrame, decision.EffectiveSamplesPerFrame, ptOptions.MaxBounces,
                        ptOptions.ProgressiveAccumulation, 1, ptOptions.MaxAccumulatedFrames,
                        true, PathTracingHistoryKey.EmptySceneResetReason,
                        ptOptions.FireflyClamp, ptOptions.Denoiser, frame.Width, frame.Height, 0);
                }
                else
                {
                    if (!decision.AlreadyConverged)
                        Interlocked.Increment(ref traceDispatches);
                    committedKey = decision.NextCommittedKey;
                    accumulatedFrames = decision.NextAccumulatedFrames;
                    ptStats = new D3D12PathTracingStatistics(
                        true, false, "PathTracing-Contract", ptOptions.ShadingMode,
                        ptOptions.SamplesPerFrame, decision.EffectiveSamplesPerFrame, ptOptions.MaxBounces,
                        ptOptions.ProgressiveAccumulation, decision.NextAccumulatedFrames, ptOptions.MaxAccumulatedFrames,
                        decision.ResetHistory, decision.ResetReason ?? "None",
                        ptOptions.FireflyClamp, ptOptions.Denoiser, frame.Width, frame.Height, decision.AlreadyConverged ? 0 : 1);
                }
            }
            else
            {
                committedKey = null;
                accumulatedFrames = 0;
            }

            long count = Interlocked.Increment(ref presents);
            var nativeFrame = new D3D12FrameStatistics(count, 1, 0, 0, 0, count, 0, 0, 0, 0, 0,
                (ulong)count, (ulong)count, 0, 0, "headless", "contract")
            {
                PipelineMode = currentQuality.PipelineMode,
                PathTracing = ptStats,
            };
            var nativePresentation = new D3D12PresentationStatistics(count, 0, 0, 0, frame.Width, frame.Height, 2, nativeFrame);
            var viewStats = D3D12RealtimeViewRenderer.ToViewPresentationStatistics(nativePresentation);
            var editorStats = EditorViewportRenderer.ToPresentationStatistics(viewStats);
            lock (gate) statistics = editorStats;
        }

        public ValueTask ResizeAsync(int width, int height, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync()
        {
            ReleaseAll();
            return ValueTask.CompletedTask;
        }
    }
}
