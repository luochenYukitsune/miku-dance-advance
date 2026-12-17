// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Xunit;

namespace Yukiori.ViewOutput.Tests;

/// <summary>
/// Pure-CPU, non-timing functional and resource-lifecycle contract tests for <see cref="ExportCoordinator"/>,
/// padded-stride <see cref="FrameBufferLease"/> single-lease reuse, <see cref="ExportRunHooks"/>, and failure
/// diagnostic keys. These tests verify correctness only and must never be used to infer runtime performance;
/// real throughput measurements require quiet, strictly serial ABBA runs.
/// </summary>
public sealed class ExportPipelineParityAndLeaseTests
{
    private const byte PaddingSentinel = 0xA5;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SerialAndOverlappedExportsProduceIdenticalPixelsPosesAndReuseSingleLeaseWithPaddedStride()
    {
        var serial = await RunParityScenarioAsync(overlapCapture: false, stridePaddingBytes: 12);
        var overlapped = await RunParityScenarioAsync(overlapCapture: true, stridePaddingBytes: 12);

        Assert.Equal(serial.Result, overlapped.Result);
        Assert.Equal(16, serial.Result.CompletedFrames);
        Assert.Equal(serial.Samples, overlapped.Samples);
        Assert.Equal(serial.ProcessorTrace, overlapped.ProcessorTrace);
        Assert.Equal(serial.PoseSnapshots.Count, overlapped.PoseSnapshots.Count);
        Assert.Equal(serial.Result.CompletedFrames, serial.PoseSnapshots.Count);

        for (int i = 0; i < serial.PoseSnapshots.Count; i++)
        {
            AssertPoseSnapshotBitEqual(serial.PoseSnapshots[i], overlapped.PoseSnapshots[i]);
            Assert.Equal(serial.PackedFrames[i], overlapped.PackedFrames[i]);
        }

        // Verify the pose and pixels actually evolve across the run (not a constant frame).
        Assert.NotEqual(serial.PackedFrames[0], serial.PackedFrames[^1]);
        Assert.NotEqual(serial.PoseSnapshots[0].HeadWorld, serial.PoseSnapshots[^1].HeadWorld);
        Assert.NotEqual(serial.PoseSnapshots[0].SmileWeight, serial.PoseSnapshots[^1].SmileWeight);

        // Single-lease reuse and 100% return invariant in both serial and overlapped modes.
        foreach (var run in new[] { serial, overlapped })
        {
            Assert.Equal(1, run.MaximumOutstanding);
            Assert.Equal(0, run.Outstanding);
            Assert.Equal(run.Result.CompletedFrames, run.Captures);
            Assert.Equal(run.Captures, run.Releases);
            Assert.Equal(1, run.PoolTotalAllocated);
            Assert.Equal(1, run.PoolRetainedCount);
            Assert.True(run.OutputPublished);
            Assert.Equal(ExportTaskState.Completed, run.FinalState);
            Assert.True(run.SinkCompleted);
            Assert.False(run.SinkAborted);
            Assert.True(run.SinkDisposed);
            Assert.Equal(1, run.RendererDisposals);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FrameProcessorFailureReturnsLeaseAndPopulatesDiagnosticKeys(bool overlapCapture)
    {
        const int width = 4;
        const int height = 3;
        const int stridePadding = 16;
        int stride = width * 4 + stridePadding;

        var expectedFailure = new InvalidOperationException("synthetic processor failure on frame 2");
        var abortCleanupError = new IOException("secondary sink abort failure");
        var disposeCleanupError = new IOException("secondary renderer dispose failure");

        var pool = new FrameBufferPool(stride * height, maximumRetained: 1);
        var renderer = new PooledPaddedPoseRenderer(pool, stridePadding)
        {
            DisposeError = disposeCleanupError
        };
        var sink = new VerifyingPaddedSink(stridePadding)
        {
            AbortError = abortCleanupError
        };

        var coordinator = ExportCoordinator.ForProject(
            ct => ValueTask.FromResult(CreateAnimatedProjectSession(out _, out _, ct)),
            (_, _) => ValueTask.FromResult<IViewRenderer>(renderer));
        coordinator.OverlapCapture = overlapCapture;

        var hooks = new ExportRunHooks(
            [
                new DelegateProcessor(order: 1, (ctx, _) =>
                {
                    if (ctx.FrameIndex == 2)
                        throw expectedFailure;
                    ctx.RgbaPixels.Span[0] ^= 0x33;
                    return ValueTask.CompletedTask;
                })
            ],
            outputDirectory: "export-hooks-failure");

        var plan = new OfflineFramePlan(width, height, new OfflineFrameRate(30), 0, 5);
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.RunAsync(new ExportRequest(plan), sink, hooks, cancellationToken: Token));

        Assert.Same(expectedFailure, actual);
        Assert.Equal("frame_processor.process", actual.Data["MDA.ViewOutput.Phase"]);
        Assert.Equal(false, actual.Data[ExportCoordinator.OutputPublishedDataKey]);
        Assert.False(coordinator.OutputPublished);
        Assert.Equal(ExportTaskState.Failed, coordinator.State);

        var cleanupErrors = Assert.IsAssignableFrom<IReadOnlyList<Exception>>(actual.Data["ViewOutputCleanupErrors"]);
        Assert.Equal(2, cleanupErrors.Count);
        Assert.Same(abortCleanupError, cleanupErrors[0]);
        Assert.Equal("sink.abort", cleanupErrors[0].Data["MDA.ViewOutput.Phase"]);
        Assert.Same(disposeCleanupError, cleanupErrors[1]);
        Assert.Equal("renderer.dispose", cleanupErrors[1].Data["MDA.ViewOutput.Phase"]);

        Assert.Equal(1, renderer.MaximumOutstanding);
        Assert.Equal(0, renderer.Outstanding);
        Assert.Equal(renderer.Captures, renderer.Releases);
        Assert.Equal(3, renderer.Captures);
        Assert.Equal(1, pool.TotalAllocated);
        Assert.Equal(1, pool.RetainedCount);
        Assert.Equal(1, renderer.Disposals);
        Assert.True(sink.Aborted);
        Assert.False(sink.AbortTokenWasCancelled);
        Assert.True(sink.Disposed);
        Assert.False(sink.Completed);
        Assert.Equal(2, sink.PackedFrames.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MidRunCancellationReturnsSinglePooledLeaseWithPhaseAndUnpublishedKey(bool overlapCapture)
    {
        const int width = 4;
        const int height = 3;
        const int stridePadding = 12;
        int stride = width * 4 + stridePadding;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var pool = new FrameBufferPool(stride * height, maximumRetained: 1);
        var renderer = new PooledPaddedPoseRenderer(pool, stridePadding);
        var sink = new VerifyingPaddedSink(stridePadding);

        var coordinator = ExportCoordinator.ForProject(
            ct => ValueTask.FromResult(CreateAnimatedProjectSession(out _, out _, ct)),
            (_, _) => ValueTask.FromResult<IViewRenderer>(renderer));
        coordinator.OverlapCapture = overlapCapture;

        var hooks = new ExportRunHooks(
            [
                new DelegateProcessor(order: 0, (ctx, ct) =>
                {
                    if (ctx.FrameIndex == 1)
                    {
                        cts.Cancel();
                        ct.ThrowIfCancellationRequested();
                    }
                    return ValueTask.CompletedTask;
                })
            ]);

        var plan = new OfflineFramePlan(width, height, new OfflineFrameRate(30), 0, 6);
        var actual = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            coordinator.RunAsync(new ExportRequest(plan), sink, hooks, cancellationToken: cts.Token));

        Assert.Equal("frame_processor.process", actual.Data["MDA.ViewOutput.Phase"]);
        Assert.Equal(false, actual.Data[ExportCoordinator.OutputPublishedDataKey]);
        Assert.False(coordinator.OutputPublished);
        Assert.Equal(ExportTaskState.Cancelled, coordinator.State);

        Assert.Equal(1, renderer.MaximumOutstanding);
        Assert.Equal(0, renderer.Outstanding);
        Assert.Equal(renderer.Captures, renderer.Releases);
        Assert.Equal(2, renderer.Captures);
        Assert.Equal(1, pool.TotalAllocated);
        Assert.Equal(1, pool.RetainedCount);
        Assert.Equal(1, renderer.Disposals);
        Assert.True(sink.Aborted);
        Assert.False(sink.AbortTokenWasCancelled);
        Assert.True(sink.Disposed);
        Assert.Single(sink.PackedFrames);
    }

    [Fact]
    public async Task SinkCompleteFailureAndPostPublishCleanupFailureReportExactDiagnosticKeysAndReturnLease()
    {
        const int width = 4;
        const int height = 2;
        const int stridePadding = 20;
        int stride = width * 4 + stridePadding;

        // Case 1: Sink.CompleteAsync fails (output NOT published) + renderer.DisposeAsync also fails.
        {
            var completeError = new IOException("sink complete failed");
            var disposeError = new IOException("renderer dispose failed after complete error");
            var pool = new FrameBufferPool(stride * height, maximumRetained: 1);
            var renderer = new PooledPaddedPoseRenderer(pool, stridePadding) { DisposeError = disposeError };
            var sink = new VerifyingPaddedSink(stridePadding) { CompleteError = completeError };
            var coordinator = ExportCoordinator.ForProject(
                ct => ValueTask.FromResult(CreateAnimatedProjectSession(out _, out _, ct)),
                (_, _) => ValueTask.FromResult<IViewRenderer>(renderer));

            var hooks = new ExportRunHooks([new DelegateProcessor(0, (_, _) => ValueTask.CompletedTask)]);
            var plan = new OfflineFramePlan(width, height, new OfflineFrameRate(30), 0, 2);

            var actual = await Assert.ThrowsAsync<IOException>(() =>
                coordinator.RunAsync(new ExportRequest(plan), sink, hooks, cancellationToken: Token));

            Assert.Same(completeError, actual);
            Assert.Equal("sink.complete", actual.Data["MDA.ViewOutput.Phase"]);
            Assert.Equal(false, actual.Data[ExportCoordinator.OutputPublishedDataKey]);
            Assert.False(coordinator.OutputPublished);
            Assert.Equal(ExportTaskState.Failed, coordinator.State);

            var cleanupErrors = Assert.IsAssignableFrom<IReadOnlyList<Exception>>(actual.Data["ViewOutputCleanupErrors"]);
            Assert.Single(cleanupErrors);
            Assert.Same(disposeError, cleanupErrors[0]);
            Assert.Equal("renderer.dispose", cleanupErrors[0].Data["MDA.ViewOutput.Phase"]);

            Assert.Equal(1, renderer.MaximumOutstanding);
            Assert.Equal(0, renderer.Outstanding);
            Assert.Equal(3, renderer.Captures);
            Assert.Equal(3, renderer.Releases);
            Assert.Equal(1, pool.TotalAllocated);
            Assert.Equal(1, pool.RetainedCount);
            Assert.True(sink.Aborted);
            Assert.True(sink.Disposed);
            Assert.False(sink.Completed);
        }

        // Case 2: Sink.CompleteAsync succeeds (output IS published), then renderer.DisposeAsync fails.
        {
            var disposeError = new IOException("renderer dispose failed after publish");
            var pool = new FrameBufferPool(stride * height, maximumRetained: 1);
            var renderer = new PooledPaddedPoseRenderer(pool, stridePadding) { DisposeError = disposeError };
            var sink = new VerifyingPaddedSink(stridePadding);
            var coordinator = ExportCoordinator.ForProject(
                ct => ValueTask.FromResult(CreateAnimatedProjectSession(out _, out _, ct)),
                (_, _) => ValueTask.FromResult<IViewRenderer>(renderer));

            var hooks = new ExportRunHooks([new DelegateProcessor(0, (_, _) => ValueTask.CompletedTask)]);
            var plan = new OfflineFramePlan(width, height, new OfflineFrameRate(30), 0, 2);

            var actual = await Assert.ThrowsAsync<IOException>(() =>
                coordinator.RunAsync(new ExportRequest(plan), sink, hooks, cancellationToken: Token));

            Assert.Same(disposeError, actual);
            Assert.Equal("renderer.dispose", actual.Data["MDA.ViewOutput.Phase"]);
            Assert.Equal(true, actual.Data[ExportCoordinator.OutputPublishedDataKey]);
            Assert.True(coordinator.OutputPublished);
            Assert.Equal(ExportTaskState.Failed, coordinator.State);

            var cleanupErrors = Assert.IsAssignableFrom<IReadOnlyList<Exception>>(actual.Data["ViewOutputCleanupErrors"]);
            Assert.Single(cleanupErrors);
            Assert.Same(disposeError, cleanupErrors[0]);

            Assert.Equal(1, renderer.MaximumOutstanding);
            Assert.Equal(0, renderer.Outstanding);
            Assert.Equal(3, renderer.Captures);
            Assert.Equal(3, renderer.Releases);
            Assert.Equal(1, pool.TotalAllocated);
            Assert.Equal(1, pool.RetainedCount);
            Assert.True(sink.Completed);
            Assert.False(sink.Aborted);
            Assert.True(sink.Disposed);
        }
    }

    private static async Task<ParityRunOutput> RunParityScenarioAsync(bool overlapCapture, int stridePaddingBytes)
    {
        const int width = 5;
        const int height = 3;
        int stride = width * 4 + stridePaddingBytes;

        var pool = new FrameBufferPool(stride * height, maximumRetained: 1);
        var renderer = new PooledPaddedPoseRenderer(pool, stridePaddingBytes);
        var sink = new VerifyingPaddedSink(stridePaddingBytes);
        var trace = new List<string>();
        var poseSnapshots = new List<PoseSnapshot>();
        Guid expectedModelId = Guid.Empty;
        Guid expectedLightId = Guid.Empty;

        var coordinator = ExportCoordinator.ForProject(
            ct => ValueTask.FromResult(CreateAnimatedProjectSession(out expectedModelId, out expectedLightId, ct)),
            (_, _) => ValueTask.FromResult<IViewRenderer>(renderer));
        coordinator.OverlapCapture = overlapCapture;

        // Register out-of-order and tied Order values to verify stable deterministic execution.
        var procSecondTie = new DelegateProcessor(order: 20, (ctx, _) =>
        {
            trace.Add($"p20-a:{ctx.FrameIndex}");
            var span = ctx.RgbaPixels.Span;
            for (int i = 0; i < span.Length; i += 4)
                span[i + 1] = unchecked((byte)((span[i + 1] * 3) + 7));
            return ValueTask.CompletedTask;
        });
        var procFirst = new DelegateProcessor(order: -5, (ctx, _) =>
        {
            trace.Add($"p-5:{ctx.FrameIndex}");
            Assert.Equal("parity-out", ctx.OutputDirectory);
            Assert.Equal(width * height * 4, ctx.RgbaPixels.Length);
            Assert.NotNull(ctx.Frame.Scene.Lighting);
            Assert.Single(ctx.Frame.Scene.Lighting!.EffectiveLights);
            Assert.Equal(expectedLightId, ctx.Frame.Scene.Lighting.EffectiveLights[0].Id);

            var pose = Assert.Single(ctx.Frame.ExportModelPoses);
            Assert.Equal(expectedModelId, pose.ObjectId);
            Assert.Equal("actor", pose.Name);
            Assert.Equal(ModelRole.Character, pose.Role);
            Assert.True(pose.BoneWorldMatrices.TryGetValue("root", out var rootWorld));
            Assert.True(pose.BoneWorldMatrices.TryGetValue("head", out var headWorld));
            Assert.True(pose.MorphWeights.TryGetValue("smile", out float smileWeight));
            poseSnapshots.Add(new(ctx.FrameIndex, rootWorld, headWorld, smileWeight));

            var span = ctx.RgbaPixels.Span;
            byte frameMask = unchecked((byte)((ctx.FrameIndex * 19) + 5));
            for (int i = 0; i < span.Length; i += 4)
            {
                span[i] ^= frameMask;
                span[i + 1] = unchecked((byte)(span[i + 1] + 11));
            }
            return ValueTask.CompletedTask;
        });
        var procThirdTie = new DelegateProcessor(order: 20, (ctx, _) =>
        {
            trace.Add($"p20-b:{ctx.FrameIndex}");
            var span = ctx.RgbaPixels.Span;
            for (int i = 0; i < span.Length; i += 4)
                span[i + 2] = unchecked((byte)(span[i + 2] ^ span[i + 1]));
            return ValueTask.CompletedTask;
        });

        var hooks = new ExportRunHooks([procSecondTie, procFirst, procThirdTie], outputDirectory: "parity-out");
        var plan = new OfflineFramePlan(width, height, new OfflineFrameRate(60000, 1001), 0, 8);
        var result = await coordinator.RunAsync(new ExportRequest(plan), sink, hooks, cancellationToken: Token);

        return new ParityRunOutput(
            result,
            sink.Samples,
            sink.PackedFrames,
            trace,
            poseSnapshots,
            renderer.MaximumOutstanding,
            renderer.Outstanding,
            renderer.Captures,
            renderer.Releases,
            renderer.Disposals,
            pool.TotalAllocated,
            pool.RetainedCount,
            coordinator.OutputPublished,
            coordinator.State,
            sink.Completed,
            sink.Aborted,
            sink.Disposed);
    }

    private static void AssertPoseSnapshotBitEqual(PoseSnapshot expected, PoseSnapshot actual)
    {
        Assert.Equal(expected.FrameIndex, actual.FrameIndex);
        AssertMatrixBitEqual(expected.RootWorld, actual.RootWorld);
        AssertMatrixBitEqual(expected.HeadWorld, actual.HeadWorld);
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.SmileWeight), BitConverter.SingleToInt32Bits(actual.SmileWeight));
    }

    private static void AssertMatrixBitEqual(Matrix4x4 expected, Matrix4x4 actual)
    {
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.M11), BitConverter.SingleToInt32Bits(actual.M11));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.M12), BitConverter.SingleToInt32Bits(actual.M12));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.M13), BitConverter.SingleToInt32Bits(actual.M13));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.M14), BitConverter.SingleToInt32Bits(actual.M14));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.M21), BitConverter.SingleToInt32Bits(actual.M21));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.M22), BitConverter.SingleToInt32Bits(actual.M22));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.M23), BitConverter.SingleToInt32Bits(actual.M23));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.M24), BitConverter.SingleToInt32Bits(actual.M24));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.M31), BitConverter.SingleToInt32Bits(actual.M31));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.M32), BitConverter.SingleToInt32Bits(actual.M32));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.M33), BitConverter.SingleToInt32Bits(actual.M33));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.M34), BitConverter.SingleToInt32Bits(actual.M34));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.M41), BitConverter.SingleToInt32Bits(actual.M41));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.M42), BitConverter.SingleToInt32Bits(actual.M42));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.M43), BitConverter.SingleToInt32Bits(actual.M43));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.M44), BitConverter.SingleToInt32Bits(actual.M44));
    }

    private static SceneProjectSession CreateAnimatedProjectSession(out Guid modelId, out Guid lightId, CancellationToken ct)
    {
        var model = new PmxModel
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
            Name = "actor",
            EnglishName = "",
            Comment = "",
            EnglishComment = "",
            Textures = [],
            Faces = [new(0, 1, 2)],
            Materials =
            [
                new()
                {
                    Name = "face",
                    EnglishName = "",
                    Diffuse = Vector4.One,
                    Specular = Vector3.Zero,
                    SpecularPower = 1,
                    Ambient = Vector3.Zero,
                    DrawMode = PmxDrawModeFlags.None,
                    EdgeColor = Vector4.Zero,
                    EdgeSize = 0,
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
                    Position = new Vector3(0f, 10f, 0f),
                    ParentIndex = 0,
                    DeformDepth = 0,
                    Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate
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
                    PositionOffsets = [new PmxMorph.PositionOffset(2, new Vector3(0f, 0.25f, 0f))]
                }
            ],
            DisplayFrames = [],
            Joints = [],
            RigidBodies = [],
            SoftBodies = [],
            Vertices =
            [
                new PmxVertex
                {
                    Position = new Vector3(-1f, 9f, 0f),
                    Normal = -Vector3.UnitZ,
                    Uv = Vector2.Zero,
                    AdditionalUvs = [],
                    WeightType = PmxVertexWeightType.Bdef1,
                    BoneIndices = [1, -1, -1, -1],
                    BoneWeights = [1f, 0f, 0f, 0f],
                    EdgeScale = 1f
                },
                new PmxVertex
                {
                    Position = new Vector3(1f, 9f, 0f),
                    Normal = -Vector3.UnitZ,
                    Uv = Vector2.UnitX,
                    AdditionalUvs = [],
                    WeightType = PmxVertexWeightType.Bdef1,
                    BoneIndices = [1, -1, -1, -1],
                    BoneWeights = [1f, 0f, 0f, 0f],
                    EdgeScale = 1f
                },
                new PmxVertex
                {
                    Position = new Vector3(0f, 11f, 0f),
                    Normal = -Vector3.UnitZ,
                    Uv = Vector2.UnitY,
                    AdditionalUvs = [],
                    WeightType = PmxVertexWeightType.Bdef1,
                    BoneIndices = [1, -1, -1, -1],
                    BoneWeights = [1f, 0f, 0f, 0f],
                    EdgeScale = 1f
                }
            ]
        };

        var rest = new OriginalFrameScene(
            PmxOriginalStyleAdapter.FromRestPose(model).Scene,
            PmxOriginalOutlineAdapter.FromRestPose(model),
            new(Vector4.Zero, Matrix4x4.Identity, new(0, 10, 20), 30, 1),
            materials: PmxOriginalFrameAdapter.FromMaterials(model));

        var composition = new SceneCompositionEditor();
        var obj = composition.Add("actor", "actor.pmx", ModelRole.Character, rest);
        composition.SetTransform(obj.Id, new Vector3(2f, 0f, -1f), Quaternion.Identity, 1f);
        modelId = obj.Id;

        lightId = new Guid("11111111-2222-3333-4444-555555555555");
        var lighting = new SceneLightingEditor();
        lighting.Add(new NativeSceneLight(lightId, "KeyPoint", SceneLightKind.Point, new Vector3(3f, 12f, -4f), Quaternion.Identity, Vector3.One));

        var motion = new VmdMotion
        {
            ModelName = "actor",
            BoneKeyframes =
            [
                new VmdBoneKeyframe { BoneName = "root", Frame = 0, Translation = Vector3.Zero, Rotation = Quaternion.Identity },
                new VmdBoneKeyframe { BoneName = "root", Frame = 10, Translation = new Vector3(4f, 1f, 0f), Rotation = Quaternion.Identity },
                new VmdBoneKeyframe { BoneName = "head", Frame = 0, Translation = Vector3.Zero, Rotation = Quaternion.Identity },
                new VmdBoneKeyframe { BoneName = "head", Frame = 10, Translation = Vector3.Zero, Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 3f) }
            ],
            MorphKeyframes =
            [
                new VmdMorphKeyframe { MorphName = "smile", Frame = 0, Weight = 0.1f },
                new VmdMorphKeyframe { MorphName = "smile", Frame = 10, Weight = 0.9f }
            ]
        };

        return new SceneProjectSession(
            composition,
            lighting,
            [new SceneActorMotion(obj.Id, model, motion, PhysicsEnabled: false)],
            new NoPhysicsProvider(),
            cancellationToken: ct);
    }

    private sealed record PoseSnapshot(long FrameIndex, Matrix4x4 RootWorld, Matrix4x4 HeadWorld, float SmileWeight);

    private sealed record ParityRunOutput(
        ExportResult Result,
        IReadOnlyList<OfflineFrameSample> Samples,
        IReadOnlyList<byte[]> PackedFrames,
        IReadOnlyList<string> ProcessorTrace,
        IReadOnlyList<PoseSnapshot> PoseSnapshots,
        int MaximumOutstanding,
        int Outstanding,
        int Captures,
        int Releases,
        int RendererDisposals,
        int PoolTotalAllocated,
        int PoolRetainedCount,
        bool OutputPublished,
        ExportTaskState FinalState,
        bool SinkCompleted,
        bool SinkAborted,
        bool SinkDisposed);

    private sealed class NoPhysicsProvider : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject actor)
            => throw new InvalidOperationException("No physics in pure-CPU export contract test.");
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings)
            => throw new InvalidOperationException("No physics in pure-CPU export contract test.");
    }

    private sealed class DelegateProcessor(
        int order,
        Func<ExportFrameContext, CancellationToken, ValueTask> callback) : IExportFrameProcessor
    {
        public int Order => order;
        public ValueTask ProcessFrameAsync(ExportFrameContext context, CancellationToken cancellationToken = default)
            => callback(context, cancellationToken);
    }

    private sealed class PooledPaddedPoseRenderer(FrameBufferPool pool, int stridePaddingBytes) : IViewRenderer
    {
        public ViewRendererCapabilities Capabilities { get; } = new("test-cpu-padded-pooled", 4096, 4096, true, false);
        public int Captures, Releases, Outstanding, MaximumOutstanding, Disposals;
        public Exception? DisposeError;

        public ValueTask<FrameBufferLease> CaptureAsync(OfflineFrame frame, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int tightRow = frame.Width * 4;
            int stride = tightRow + stridePaddingBytes;
            Captures++;

            // Derive deterministic pose-dependent bytes from evaluated scene geometry and export metadata.
            var topVertex = frame.Scene.Surface.Snapshot.Vertices[2].Position;
            int poseHash = HashCode.Combine(
                BitConverter.SingleToInt32Bits(topVertex.X),
                BitConverter.SingleToInt32Bits(topVertex.Y),
                BitConverter.SingleToInt32Bits(topVertex.Z),
                frame.Sample.Index);

            byte[] buffer = pool.Rent();
            try
            {
                var span = buffer.AsSpan(0, stride * frame.Height);
                for (int y = 0; y < frame.Height; y++)
                {
                    int rowStart = y * stride;
                    for (int x = 0; x < frame.Width; x++)
                    {
                        int px = rowStart + x * 4;
                        span[px] = unchecked((byte)(poseHash + x * 13 + y * 29));
                        span[px + 1] = unchecked((byte)((poseHash >> 8) + x * 7 + y * 3));
                        span[px + 2] = unchecked((byte)((poseHash >> 16) + frame.Sample.Index * 5 + x));
                        span[px + 3] = 255;
                    }
                    span.Slice(rowStart + tightRow, stridePaddingBytes).Fill(PaddingSentinel);
                }

                int live = Interlocked.Increment(ref Outstanding);
                int prevMax;
                while (live > (prevMax = Volatile.Read(ref MaximumOutstanding)))
                {
                    if (Interlocked.CompareExchange(ref MaximumOutstanding, live, prevMax) == prevMax)
                        break;
                }

                return ValueTask.FromResult(new FrameBufferLease(
                    frame.Width,
                    frame.Height,
                    stride,
                    buffer,
                    () =>
                    {
                        Interlocked.Increment(ref Releases);
                        Interlocked.Decrement(ref Outstanding);
                        pool.Return(buffer);
                    }));
            }
            catch
            {
                pool.Return(buffer);
                throw;
            }
        }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            if (DisposeError is not null) throw DisposeError;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class VerifyingPaddedSink(int expectedStridePaddingBytes) : IFrameSink
    {
        public bool Begun, Completed, Aborted, Disposed, AbortTokenWasCancelled;
        public Exception? CompleteError;
        public Exception? AbortError;
        public List<OfflineFrameSample> Samples { get; } = [];
        public List<byte[]> PackedFrames { get; } = [];

        public ValueTask BeginAsync(ExportRequest request, CancellationToken cancellationToken = default)
        {
            Begun = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask WriteAsync(OfflineFrameSample sample, FrameBufferLease frame, CancellationToken cancellationToken = default)
        {
            int tightRow = frame.Width * 4;
            Assert.Equal(tightRow + expectedStridePaddingBytes, frame.Stride);
            var src = frame.Pixels.Span;
            var packed = new byte[tightRow * frame.Height];
            for (int y = 0; y < frame.Height; y++)
            {
                int rowStart = y * frame.Stride;
                src.Slice(rowStart, tightRow).CopyTo(packed.AsSpan(y * tightRow, tightRow));
                var padding = src.Slice(rowStart + tightRow, expectedStridePaddingBytes);
                for (int p = 0; p < padding.Length; p++)
                    Assert.Equal(PaddingSentinel, padding[p]);
            }

            Samples.Add(sample);
            PackedFrames.Add(packed);
            return ValueTask.CompletedTask;
        }

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default)
        {
            if (CompleteError is not null) throw CompleteError;
            Completed = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask AbortAsync(Exception? error, CancellationToken cancellationToken = default)
        {
            Aborted = true;
            AbortTokenWasCancelled = cancellationToken.IsCancellationRequested;
            if (AbortError is not null) throw AbortError;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
