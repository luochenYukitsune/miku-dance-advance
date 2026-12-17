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

public sealed class PluginExportTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FrameProcessorsRunInOrderWithExactRationalTimingAndFullMetadata()
    {
        var log = new List<string>();
        ExportFrameContext? capturedContext = null;

        var processorHighOrder = new DelegateFrameProcessor(order: 10, (ctx, _) =>
        {
            log.Add("high");
            capturedContext = ctx;
            return ValueTask.CompletedTask;
        });
        var processorLowOrder = new DelegateFrameProcessor(order: 5, (ctx, _) =>
        {
            log.Add("low");
            return ValueTask.CompletedTask;
        });

        var renderer = new CustomShapeRenderer(stridePaddingBytes: 0, fillByte: 10);
        var sink = new CapturingSink();
        Guid modelId = Guid.Empty;
        var lightId = Guid.NewGuid();

        var coordinator = ExportCoordinator.ForProject(
            ct => ValueTask.FromResult(CreateProjectSession(out modelId, lightId, ct)),
            (_, _) => ValueTask.FromResult<IViewRenderer>(renderer));

        var hooks = new ExportRunHooks(
            [processorHighOrder, processorLowOrder],
            outputDirectory: "out-dir");

        var plan = new OfflineFramePlan(2, 2, new OfflineFrameRate(60000, 1001), 0, 1);
        var result = await coordinator.RunAsync(new ExportRequest(plan), sink, hooks, cancellationToken: Token);

        Assert.Equal(2, result.CompletedFrames);
        Assert.Equal(["low", "high", "low", "high"], log);
        Assert.NotNull(capturedContext);
        Assert.Equal(1, capturedContext!.FrameIndex);
        Assert.Equal(2, capturedContext.TotalFrames);
        Assert.Equal(new OfflineFrameTime(1001, 60000), capturedContext.Sample.PresentationTime);
        Assert.Equal("out-dir", capturedContext.OutputDirectory);

        // Full metadata verification on OfflineFrame
        Assert.NotNull(capturedContext.Frame.Scene.Lighting);
        Assert.Single(capturedContext.Frame.Scene.Lighting!.EffectiveLights);
        Assert.Equal(lightId, capturedContext.Frame.Scene.Lighting.EffectiveLights[0].Id);
        Assert.Equal("TestPoint", capturedContext.Frame.Scene.Lighting.EffectiveLights[0].Name);

        Assert.Single(capturedContext.Frame.ExportModelPoses);
        var modelPose = capturedContext.Frame.ExportModelPoses[0];
        Assert.Equal(modelId, modelPose.ObjectId);
        Assert.Equal("actor", modelPose.Name);
        Assert.Equal(ModelRole.Character, modelPose.Role);
        Assert.True(modelPose.BoneWorldMatrices.ContainsKey("root"));
        Assert.True(modelPose.MorphWeights.TryGetValue("smile", out float smileWeight));
        Assert.InRange(smileWeight, 0.79f, 0.81f);
        Assert.Equal(new Vector3(5f, 2f, 0f), modelPose.BoneWorldMatrices["root"].Translation);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 16)]
    [InlineData(true, 16)]
    public async Task FrameProcessorPixelModificationsReachSinkInSerialAndOverlappedModesIncludingPaddedStride(
        bool overlapCapture,
        int stridePaddingBytes)
    {
        var processor = new DelegateFrameProcessor(order: 0, (ctx, _) =>
        {
            var span = ctx.RgbaPixels.Span;
            Assert.Equal(ctx.Width * ctx.Height * 4, span.Length);
            for (int i = 0; i < span.Length; i += 4)
            {
                span[i] = (byte)(255 - span[i]);
                span[i + 1] = (byte)(span[i + 1] + 1);
            }
            return ValueTask.CompletedTask;
        });

        var renderer = new CustomShapeRenderer(stridePaddingBytes, fillByte: 100);
        var sink = new CapturingSink();
        var fixture = new OutputFixture();
        var coordinator = new ExportCoordinator(fixture.CreateSession, (_, _) => ValueTask.FromResult<IViewRenderer>(renderer))
        {
            OverlapCapture = overlapCapture
        };

        var hooks = new ExportRunHooks([processor]);
        var plan = new OfflineFramePlan(4, 3, new OfflineFrameRate(30), 0, 3);
        var result = await coordinator.RunAsync(new ExportRequest(plan), sink, hooks, cancellationToken: Token);

        Assert.Equal(4, result.CompletedFrames);
        Assert.Equal(0, renderer.Outstanding);
        Assert.Equal(4, renderer.Releases);
        Assert.Equal(4, sink.CapturedFrames.Count);
        foreach (var frame in sink.CapturedFrames)
        {
            Assert.Equal(4 * 3 * 4, frame.Length);
            for (int i = 0; i < frame.Length; i += 4)
            {
                Assert.Equal((byte)155, frame[i]);
                Assert.Equal((byte)101, frame[i + 1]);
            }
        }
    }

    [Fact]
    public async Task SidecarOnlyFrameProcessorLeavesPixelsUntouched()
    {
        var sidecarFrames = new List<long>();
        var processor = new DelegateFrameProcessor(order: 1, (ctx, _) =>
        {
            sidecarFrames.Add(ctx.FrameIndex);
            return ValueTask.CompletedTask;
        });

        var renderer = new CustomShapeRenderer(stridePaddingBytes: 8, fillByte: 42);
        var sink = new CapturingSink();
        var fixture = new OutputFixture();
        var coordinator = new ExportCoordinator(fixture.CreateSession, (_, _) => ValueTask.FromResult<IViewRenderer>(renderer));
        var hooks = new ExportRunHooks([processor]);

        await coordinator.RunAsync(new ExportRequest(new OfflineFramePlan(3, 2, new OfflineFrameRate(30), 0, 2)), sink, hooks, cancellationToken: Token);

        Assert.Equal([0L, 1L, 2L], sidecarFrames);
        Assert.Equal(3, sink.CapturedFrames.Count);
        foreach (var frame in sink.CapturedFrames)
            Assert.All(frame, b => Assert.Equal((byte)42, b));
    }

    [Fact]
    public async Task FrameProcessorFailureAndCancellationAbortSinkWithPhaseAndReleaseLease()
    {
        var expected = new InvalidOperationException("processor boom");
        var failingProcessor = new DelegateFrameProcessor(0, (_, _) => throw expected);
        var renderer = new CustomShapeRenderer(0, 1);
        var sink = new TestSink();
        var fixture = new OutputFixture();
        var coordinator = new ExportCoordinator(fixture.CreateSession, (_, _) => ValueTask.FromResult<IViewRenderer>(renderer));
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.RunAsync(
                new ExportRequest(new OfflineFramePlan(2, 2, new OfflineFrameRate(30), 0, 1)),
                sink,
                new ExportRunHooks([failingProcessor]),
                cancellationToken: Token));

        Assert.Same(expected, actual);
        Assert.Equal("frame_processor.process", actual.Data["MDA.ViewOutput.Phase"]);
        Assert.False(coordinator.OutputPublished);
        Assert.True(sink.Aborted);
        Assert.False(sink.AbortTokenWasCancelled);
        Assert.True(sink.Disposed);
        Assert.Equal(0, renderer.Outstanding);
        Assert.Equal(1, renderer.Releases);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var cancelProcessor = new DelegateFrameProcessor(0, (_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        });
        var renderer2 = new CustomShapeRenderer(0, 1);
        var sink2 = new TestSink();
        var coordinator2 = new ExportCoordinator(new OutputFixture().CreateSession, (_, _) => ValueTask.FromResult<IViewRenderer>(renderer2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            coordinator2.RunAsync(
                new ExportRequest(new OfflineFramePlan(2, 2, new OfflineFrameRate(30), 0, 5)),
                sink2,
                new ExportRunHooks([cancelProcessor]),
                cancellationToken: cts.Token));

        Assert.True(sink2.Aborted);
        Assert.False(sink2.AbortTokenWasCancelled);
        Assert.Equal(0, renderer2.Outstanding);
        Assert.Equal(1, renderer2.Releases);
        Assert.Equal(ExportTaskState.Cancelled, coordinator2.State);
    }

    private static SceneProjectSession CreateProjectSession(out Guid modelId, Guid lightId, CancellationToken ct)
    {
        var model = new PmxModel
        {
            Header = new()
            {
                Version = 2, HeaderDataSize = 8, TextEncoding = PmxTextEncoding.Utf8, AdditionalUvCount = 0,
                VertexIndexSize = 1, TextureIndexSize = 1, MaterialIndexSize = 1, BoneIndexSize = 1, MorphIndexSize = 1, RigidBodyIndexSize = 1
            },
            Name = "actor", EnglishName = "", Comment = "", EnglishComment = "", Textures = [], Faces = [new(0, 1, 2)],
            Materials = [new()
            {
                Name = "mat", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1,
                Ambient = Vector3.Zero, DrawMode = PmxDrawModeFlags.None, EdgeColor = Vector4.Zero, EdgeSize = 0, TextureIndex = -1,
                SphereTextureIndex = -1, SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Separate, ToonTextureIndex = -1, Memo = "", FaceVertexCount = 3
            }],
            Bones = [new() { Name = "root", EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate }],
            Morphs = [new() { Name = "smile", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Position, PositionOffsets = [new PmxMorph.PositionOffset(0, new Vector3(0, 0.1f, 0))] }],
            DisplayFrames = [], Joints = [], RigidBodies = [], SoftBodies = [],
            Vertices = new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY }.Select(position => new PmxVertex
            {
                Position = position, Normal = Vector3.UnitZ, Uv = Vector2.Zero, AdditionalUvs = [], WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [0, -1, -1, -1], BoneWeights = [1, 0, 0, 0], EdgeScale = 1
            }).ToArray()
        };

        var rest = new OriginalFrameScene(
            PmxOriginalStyleAdapter.FromRestPose(model).Scene,
            PmxOriginalOutlineAdapter.FromRestPose(model),
            new(Vector4.Zero, Matrix4x4.Identity, new(0, 0, 10), 30, 1),
            materials: PmxOriginalFrameAdapter.FromMaterials(model));

        var composition = new SceneCompositionEditor();
        var obj = composition.Add("actor", "actor.pmx", ModelRole.Character, rest);
        composition.SetTransform(obj.Id, new Vector3(5f, 0f, 0f), Quaternion.Identity, 1f);
        modelId = obj.Id;

        var lighting = new SceneLightingEditor();
        lighting.Add(new NativeSceneLight(lightId, "TestPoint", SceneLightKind.Point, new Vector3(1, 2, 3), Quaternion.Identity, Vector3.One));

        var motion = new VmdMotion
        {
            ModelName = "actor",
            BoneKeyframes =
            [
                new VmdBoneKeyframe { BoneName = "root", Frame = 0, Translation = new Vector3(0, 2, 0), Rotation = Quaternion.Identity },
                new VmdBoneKeyframe { BoneName = "root", Frame = 30, Translation = new Vector3(0, 2, 0), Rotation = Quaternion.Identity }
            ],
            MorphKeyframes =
            [
                new VmdMorphKeyframe { MorphName = "smile", Frame = 0, Weight = 0.8f },
                new VmdMorphKeyframe { MorphName = "smile", Frame = 30, Weight = 0.8f }
            ]
        };

        return new SceneProjectSession(
            composition,
            lighting,
            [new SceneActorMotion(obj.Id, model, motion, PhysicsEnabled: false)],
            new NoPhysicsProvider(),
            cancellationToken: ct);
    }

    private sealed class NoPhysicsProvider : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject actor)
            => throw new InvalidOperationException("No physics.");
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings)
            => throw new InvalidOperationException("No physics.");
    }

    private sealed class DelegateFrameProcessor(
        int order,
        Func<ExportFrameContext, CancellationToken, ValueTask> callback) : IExportFrameProcessor
    {
        public int Order => order;
        public ValueTask ProcessFrameAsync(ExportFrameContext context, CancellationToken cancellationToken = default)
            => callback(context, cancellationToken);
    }

    private sealed class CustomShapeRenderer(int stridePaddingBytes, byte fillByte) : IViewRenderer
    {
        public ViewRendererCapabilities Capabilities { get; } = new("test-custom", 4096, 4096, true, false);
        public int Releases, Outstanding;

        public ValueTask<FrameBufferLease> CaptureAsync(OfflineFrame frame, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int tightRow = frame.Width * 4;
            int stride = tightRow + stridePaddingBytes;
            byte[] buffer = new byte[stride * frame.Height];
            for (int y = 0; y < frame.Height; y++)
                buffer.AsSpan(y * stride, tightRow).Fill(fillByte);
            Outstanding++;
            return ValueTask.FromResult(new FrameBufferLease(frame.Width, frame.Height, stride, buffer, () =>
            {
                Releases++;
                Outstanding--;
            }));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CapturingSink : IFrameSink
    {
        public List<byte[]> CapturedFrames { get; } = [];
        public ValueTask BeginAsync(ExportRequest request, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask WriteAsync(OfflineFrameSample sample, FrameBufferLease frame, CancellationToken cancellationToken = default)
        {
            int tightRow = frame.Width * 4;
            byte[] tightlyPacked = new byte[tightRow * frame.Height];
            var src = frame.Pixels.Span;
            for (int y = 0; y < frame.Height; y++)
                src.Slice(y * frame.Stride, tightRow).CopyTo(tightlyPacked.AsSpan(y * tightRow, tightRow));
            CapturedFrames.Add(tightlyPacked);
            return ValueTask.CompletedTask;
        }
        public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask AbortAsync(Exception? error, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
