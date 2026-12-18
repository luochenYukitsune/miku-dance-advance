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
    private const BindingFlags InternalStatic = BindingFlags.NonPublic | BindingFlags.Static;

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
            Assert.Equal(5, await Next(renderer.PermitWaits));
            f.Host.SetPlaybackActive(false);
            renderer.ReleasePermit(5);
            var stopped1 = await Next(f.Callbacks);
            Assert.False(renderer.LastFrameInteractive);
            Assert.Equal(4, stopped1.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            Assert.Equal(2, stopped1.Frame!.PathTracing!.AccumulatedFrames);

            Assert.Equal(6, await Next(renderer.PermitWaits));
            renderer.ReleasePermit(6);
            var stopped2 = await Next(f.Callbacks);
            Assert.False(renderer.LastFrameInteractive);
            Assert.Equal(4, stopped2.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            Assert.Equal(3, stopped2.Frame!.PathTracing!.AccumulatedFrames);
            await AssertIdleAsync(f, renderer, expectedPresents: 7);

            // Interactive scrubbing/dragging: preserves Interactive=true (1 spp) and does not spin accumulation mid-drag.
            f.Host.SetInteractiveScrubbing(true);
            sceneOverride.MoveVertices(10f);
            f.Host.RequestRender();
            Assert.Equal(7, await Next(renderer.PermitWaits));
            renderer.ReleasePermit(7);
            var dragStat = await Next(f.Callbacks);
            Assert.True(renderer.LastFrameInteractive);
            Assert.Equal(1, dragStat.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            Assert.Equal(1, dragStat.Frame!.PathTracing!.AccumulatedFrames);
            await AssertIdleAsync(f, renderer, expectedPresents: 8);

            // Releasing interactive scrub resumes full-quality progressive accumulation up to cap (2 -> 3) and stops.
            f.Host.SetInteractiveScrubbing(false);
            Assert.Equal(8, await Next(renderer.PermitWaits));
            renderer.ReleasePermit(8);
            var resumed1 = await Next(f.Callbacks);
            Assert.False(renderer.LastFrameInteractive);
            Assert.Equal(4, resumed1.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            Assert.Equal(2, resumed1.Frame!.PathTracing!.AccumulatedFrames);

            Assert.Equal(9, await Next(renderer.PermitWaits));
            renderer.ReleasePermit(9);
            var resumed2 = await Next(f.Callbacks);
            Assert.False(renderer.LastFrameInteractive);
            Assert.Equal(4, resumed2.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            Assert.Equal(3, resumed2.Frame!.PathTracing!.AccumulatedFrames);
            await AssertIdleAsync(f, renderer, expectedPresents: 10);

            // Non-progressive mode with SamplesPerFrame > InteractiveSamplesPerFrame:
            // dragging renders at 1 spp; releasing upgrades once to 4 spp and stops.
            var nonProgressive = quality with { PathTracing = ptOptions with { ProgressiveAccumulation = false } };
            f.Host.Quality = nonProgressive;
            f.Host.SetInteractiveScrubbing(true);
            Assert.Equal(10, await Next(renderer.PermitWaits));
            renderer.ReleasePermit(10);
            var nonProgDrag = await Next(f.Callbacks);
            Assert.True(renderer.LastFrameInteractive);
            Assert.Equal(1, nonProgDrag.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            await AssertIdleAsync(f, renderer, expectedPresents: 11);

            f.Host.SetInteractiveScrubbing(false);
            Assert.Equal(11, await Next(renderer.PermitWaits));
            renderer.ReleasePermit(11);
            var nonProgFinal = await Next(f.Callbacks);
            Assert.False(renderer.LastFrameInteractive);
            Assert.Equal(4, nonProgFinal.Frame!.PathTracing!.EffectiveSamplesPerFrame);
            await AssertIdleAsync(f, renderer, expectedPresents: 12);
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
        bool emptyScene = false)
    {
        SceneProjectSession? project = null;
        if (!emptyScene)
        {
            var layout = new SceneCompositionEditor();
            layout.Add("triangle", "triangle.pmx", ModelRole.Character, BuildBaseScene());
            project = new SceneProjectSession(layout, new(), [], new StarMcBodyViewProfileTests.NoPhysics(), cancellationToken: Token);
        }
        var host = new EditorViewportHost(() => (64, 64), factory);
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

    // Exercises the real D3D12ViewQuality.PathTracing + PathTracingHistoryKey + ToViewPresentationStatistics
    // + EditorViewportRenderer.ToPresentationStatistics contract without requiring a GPU device.
    private sealed class PathTracingContractRenderer : IEditorViewportRenderer
    {
        private readonly object gate = new();
        private readonly List<TaskCompletionSource> permits = [];
        private ViewQualityOptions quality = new();
        private PathTracingHistoryKey? committedKey;
        private int accumulatedFrames;
        private long presents;
        private EditorViewportPresentationStatistics statistics = new(0, 0, 0, 0, 64, 64, 2, null);

        public bool PacesPresentation { get; init; }
        public bool GateFramePermits { get; init; }
        public bool LastFrameInteractive { get; private set; }
        public int PresentCount => (int)Volatile.Read(ref presents);
        public Channel<int> PermitWaits { get; } = Channel.CreateUnbounded<int>();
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

        public ValueTask UpdateQualityAsync(ViewQualityOptions next, CancellationToken cancellationToken = default)
        {
            lock (gate) quality = next;
            return ValueTask.CompletedTask;
        }

        public ValueTask PresentAsync(PreviewFrame frame, CancellationToken cancellationToken = default)
        {
            ViewQualityOptions currentQuality;
            lock (gate) currentQuality = quality;

            LastFrameInteractive = frame.TemporalState.Interactive;
            var resolvedScene = D3D12ViewScene.Resolve(
                frame.Scene, frame.Camera, frame.Light, frame.SelfShadow, frame.MorphChannels,
                currentQuality, frame.ResolvedCamera, frame.CameraParentTransform);

            D3D12PathTracingStatistics? ptStats = null;
            var ptOptions = D3D12ViewQuality.PathTracing(
                currentQuality, frame.TemporalState, interactive: frame.TemporalState.Interactive,
                scenePathTracing: resolvedScene.Options?.PathTracing);

            if (ptOptions is not null)
            {
                var currentKey = PathTracingHistoryKey.Create(resolvedScene, frame.Width, frame.Height, ptOptions);
                string? resetReason = PathTracingHistoryKey.EvaluateResetReason(committedKey, currentKey, ptOptions.ResetHistory);
                bool resetHistory = resetReason is not null;
                bool interactiveMotion = ptOptions.Interactive
                    || (ptOptions.ProgressiveAccumulation && resetReason is "CameraChanged" or "SceneGeometryChanged" or "SceneMaterialChanged" or "LightingChanged");
                int effectiveSpp = interactiveMotion
                    ? Math.Min(ptOptions.SamplesPerFrame, ptOptions.InteractiveSamplesPerFrame)
                    : ptOptions.EffectiveSamplesPerFrame;

                if (resolvedScene.Surface.Snapshot.Indices.Length == 0)
                {
                    committedKey = currentKey;
                    accumulatedFrames = 1;
                    ptStats = new D3D12PathTracingStatistics(
                        true, false, "PathTracing-Contract", ptOptions.ShadingMode,
                        ptOptions.SamplesPerFrame, effectiveSpp, ptOptions.MaxBounces,
                        ptOptions.ProgressiveAccumulation, 1, ptOptions.MaxAccumulatedFrames,
                        true, PathTracingHistoryKey.EmptySceneResetReason,
                        ptOptions.FireflyClamp, ptOptions.Denoiser, frame.Width, frame.Height, 0);
                }
                else
                {
                    int previous = resetHistory ? 0 : accumulatedFrames;
                    bool alreadyConverged = !resetHistory && ptOptions.ProgressiveAccumulation && previous >= ptOptions.MaxAccumulatedFrames;
                    int next = alreadyConverged ? previous : Math.Min(previous + 1, ptOptions.MaxAccumulatedFrames);
                    committedKey = currentKey;
                    accumulatedFrames = next;
                    ptStats = new D3D12PathTracingStatistics(
                        true, false, "PathTracing-Contract", ptOptions.ShadingMode,
                        ptOptions.SamplesPerFrame, effectiveSpp, ptOptions.MaxBounces,
                        ptOptions.ProgressiveAccumulation, next, ptOptions.MaxAccumulatedFrames,
                        resetHistory, resetReason ?? "None",
                        ptOptions.FireflyClamp, ptOptions.Denoiser, frame.Width, frame.Height, alreadyConverged ? 0 : 1);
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
            var toView = typeof(D3D12RealtimeViewRenderer).GetMethod("ToViewPresentationStatistics", InternalStatic)!;
            var viewStats = (ViewPresentationStatistics)toView.Invoke(null, [nativePresentation])!;
            var editorStats = EditorViewportRenderer.ToPresentationStatistics(viewStats);
            lock (gate) statistics = editorStats;
            return ValueTask.CompletedTask;
        }

        public ValueTask ResizeAsync(int width, int height, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync()
        {
            ReleaseAllPermits();
            return ValueTask.CompletedTask;
        }
    }
}
