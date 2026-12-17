// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Xunit;

namespace Mda.Integration.Tests;

[Trait("Category", "Gpu")]
public sealed class D3D12CulledOutlineWorkTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FullyCulledHullSkipsPackingAndUploadThenReentersWithCurrentGeometry(bool modern)
    {
        var source = D3D12OriginalOutlineTests.Box();
        var snapshot = source.Surface.Snapshot;
        var hiddenCamera = snapshot.Camera with
        {
            Eye = snapshot.Camera.Eye + new Vector3(100, 0, 0),
            Target = snapshot.Camera.Target + new Vector3(100, 0, 0),
        };
        OriginalFrameScene Frame(bool hidden, bool culling, OriginalFrameScene pose) =>
            new(pose.Surface, pose.Outline, pose.OutlineOptions, D3D12OriginalFrameTests.Options() with
            {
                EnableFrustumCulling = culling,
                CameraOverride = hidden ? hiddenCamera : null,
            }, pose.Materials.Select(m => m with { CharacterOutlineStyle = modern ? new(1.5f, new(1, 0, 0, 1)) : null }));
        var offset = new Vector3(.3f, .1f, 0);
        var vertices = snapshot.Vertices.ToArray().Select(v => v with { Position = v.Position + offset }).ToArray();
        var moved = new OriginalFrameScene(new(snapshot.WithDeformedVertices(vertices), source.Surface.Materials, source.Surface.Profile),
            new(source.Outline!.Vertices.Select(v => v with { Position = v.Position + offset }), source.Outline.Materials),
            source.OutlineOptions, materials: source.Materials);

        using (var runtime = new D3D12GpuRuntime())
        using (var cache = new D3D12GpuCache(runtime))
        using (var bindless = new ModernV2Bindless(runtime))
        using (var textures = new ModernV2TextureManager(runtime))
        {
            var analyzer = new ModernV2SceneAnalyzer(cache, textures);
            foreach (var (pose, hidden) in new[] { (source, true), (source, false), (moved, true), (moved, false) })
            {
                var context = runtime.Begin();
                try
                {
                    bindless.BeginFrame();
                    long uploads = runtime.BufferUploads;
                    var prepared = analyzer.Prepare(context, Frame(hidden, true, pose), ModernV2Options.Default,
                        bindless, 67, 49, null, null, null);
                    if (hidden)
                    {
                        Assert.Empty(prepared.OutlineDraws);
                        Assert.Null(prepared.VertexExtrasBuffer);
                        Assert.Equal(uploads, runtime.BufferUploads);
                    }
                    else
                    {
                        Assert.Single(prepared.OutlineDraws);
                        Assert.NotNull(prepared.VertexExtrasBuffer);
                        Assert.Equal(uploads + 1, runtime.BufferUploads);
                    }
                }
                finally { runtime.Abort(); }
            }
        }

        using var session = new D3D12FrameSession();
        using var fresh = new D3D12FrameSession();
        var invisible = session.Capture(Frame(true, true, source), 67, 49);
        int culledDraws = session.ModernV2Statistics!.SceneDrawCalls;
        Assert.Equal(invisible.Rgba, fresh.Capture(Frame(true, false, source), 67, 49).Rgba);
        Assert.True(fresh.ModernV2Statistics!.SceneDrawCalls > culledDraws);
        var visible = session.Capture(Frame(false, true, source), 67, 49);
        Assert.False(invisible.Rgba.AsSpan().SequenceEqual(visible.Rgba));
        Assert.Equal(invisible.Rgba, session.Capture(Frame(true, true, moved), 67, 49).Rgba);
        var reentered = session.Capture(Frame(false, true, moved), 67, 49);
        Assert.False(visible.Rgba.AsSpan().SequenceEqual(reentered.Rgba));
        Assert.Equal(fresh.Capture(Frame(false, true, moved), 67, 49).Rgba, reentered.Rgba);
    }
}
