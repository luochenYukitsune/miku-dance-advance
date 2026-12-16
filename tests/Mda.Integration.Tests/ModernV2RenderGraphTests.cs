// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2.RenderGraph;
using Vortice;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class ModernV2RenderGraphTests
{
    private const ulong Mb = 1024UL * 1024UL;
    private const ulong Kb = 1024UL;

    [Fact]
    public void DagCompilation_OrdersOutOfOrderProducerBeforeConsumer_AndPreservesSubmissionOrder()
    {
        using var graph = new ModernV2RenderGraph();
        graph.BeginGraph();

        var output = graph.ImportVirtualTexture("Output", ResourceStates.Common, ResourceStates.Present, 128, 128, Format.R8G8B8A8_UNorm);
        var sceneColor = graph.CreateTransientTexture(new("SceneColor", 128, 128, Format.R16G16B16A16_Float));

        // Declare consumer BEFORE producer: DAG compiler must schedule producer first.
        graph.AddPass("Composite", b =>
        {
            b.Read(sceneColor, RgResourceUsage.PixelShaderRead);
            b.Write(output, RgResourceUsage.RenderTarget);
        }, _ => { });

        graph.AddPass("Scene", b =>
        {
            b.Write(sceneColor, RgResourceUsage.RenderTarget);
        }, _ => { });

        var compiled = graph.Compile();
        Assert.Equal(["Scene", "Composite"], compiled.ExecutedPasses.Select(p => p.Name).ToArray());
        Assert.Empty(compiled.CulledPassNames);

        // Verify same-resource RAW / WAW / WAR ordering preserves submission order.
        graph.BeginGraph();
        var out1 = graph.ImportVirtualTexture("Out1", ResourceStates.Common, ResourceStates.CopySource, 64, 64, Format.R8G8B8A8_UNorm);
        var out2 = graph.ImportVirtualTexture("Out2", ResourceStates.Common, ResourceStates.CopySource, 64, 64, Format.R8G8B8A8_UNorm);
        var shared = graph.CreateTransientTexture(new("Shared", 64, 64, Format.R8G8B8A8_UNorm));

        graph.AddPass("Opaque", b => b.Write(shared, RgResourceUsage.RenderTarget), _ => { });
        graph.AddPass("Transparent", b => b.Write(shared, RgResourceUsage.RenderTarget), _ => { });
        graph.AddPass("Snapshot", b =>
        {
            b.Read(shared, RgResourceUsage.PixelShaderRead);
            b.Write(out1, RgResourceUsage.RenderTarget);
        }, _ => { });
        graph.AddPass("PostRewrite", b => b.Write(shared, RgResourceUsage.RenderTarget), _ => { });
        graph.AddPass("Final", b =>
        {
            b.Read(shared, RgResourceUsage.PixelShaderRead);
            b.Write(out2, RgResourceUsage.RenderTarget);
        }, _ => { });

        var ordered = graph.Compile();
        Assert.Equal(
            ["Opaque", "Transparent", "Snapshot", "PostRewrite", "Final"],
            ordered.ExecutedPasses.Select(p => p.Name).ToArray());
    }

    [Fact]
    public void DagCompilation_DetectsCyclesAndUnwrittenTransientReads()
    {
        using var graph = new ModernV2RenderGraph();
        graph.BeginGraph();

        var texA = graph.CreateTransientTexture(new("TexA", 64, 64, Format.R8G8B8A8_UNorm));
        var texB = graph.CreateTransientTexture(new("TexB", 64, 64, Format.R8G8B8A8_UNorm));

        graph.AddPass("PassA", b =>
        {
            b.Read(texA, RgResourceUsage.PixelShaderRead);
            b.Write(texB, RgResourceUsage.RenderTarget);
            b.HasSideEffects();
        }, _ => { });

        graph.AddPass("PassB", b =>
        {
            b.Read(texB, RgResourceUsage.PixelShaderRead);
            b.Write(texA, RgResourceUsage.RenderTarget);
        }, _ => { });

        var cycleEx = Assert.Throws<InvalidOperationException>(() => graph.Compile());
        Assert.Contains("cyclic", cycleEx.Message, StringComparison.OrdinalIgnoreCase);

        // Live pass reading a transient texture that no pass ever writes must throw.
        graph.BeginGraph();
        var neverWritten = graph.CreateTransientTexture(new("NeverWritten", 32, 32, Format.R8G8B8A8_UNorm));
        var output = graph.ImportVirtualTexture("Out", ResourceStates.Common, ResourceStates.Present, 32, 32, Format.R8G8B8A8_UNorm);
        graph.AddPass("BadReader", b =>
        {
            b.Read(neverWritten, RgResourceUsage.PixelShaderRead);
            b.Write(output, RgResourceUsage.RenderTarget);
        }, _ => { });

        var unwrittenEx = Assert.Throws<InvalidOperationException>(() => graph.Compile());
        Assert.Contains("NeverWritten", unwrittenEx.Message);
    }

    [Fact]
    public void DeadPassCulling_EliminatesUnreferencedChainsAndDeadReaders_WhileKeepingRoots()
    {
        using var graph = new ModernV2RenderGraph();
        graph.BeginGraph();

        var importedOut = graph.ImportVirtualTexture("ImportedOut", ResourceStates.Common, ResourceStates.CopySource, 128, 128, Format.R8G8B8A8_UNorm);
        var dead1 = graph.CreateTransientTexture(new("Dead1", 128, 128, Format.R8G8B8A8_UNorm));
        var dead2 = graph.CreateTransientTexture(new("Dead2", 128, 128, Format.R8G8B8A8_UNorm));
        var dead3 = graph.CreateTransientTexture(new("Dead3", 128, 128, Format.R8G8B8A8_UNorm));
        var liveColor = graph.CreateTransientTexture(new("LiveColor", 128, 128, Format.R8G8B8A8_UNorm));
        var sideInput = graph.CreateTransientTexture(new("SideInput", 64, 64, Format.R8G8B8A8_UNorm));

        graph.AddPass("DeadProducer", b => b.Write(dead1, RgResourceUsage.RenderTarget), _ => { });
        graph.AddPass("DeadMiddle", b =>
        {
            b.Read(dead1, RgResourceUsage.PixelShaderRead);
            b.Write(dead2, RgResourceUsage.RenderTarget);
        }, _ => { });
        graph.AddPass("LiveProducer", b => b.Write(liveColor, RgResourceUsage.RenderTarget), _ => { });
        // Dead WAR reader of liveColor that writes only to an unconsumed transient texture.
        graph.AddPass("DeadReaderOfLive", b =>
        {
            b.Read(liveColor, RgResourceUsage.PixelShaderRead);
            b.Write(dead3, RgResourceUsage.RenderTarget);
        }, _ => { });
        graph.AddPass("LiveOverwrite", b => b.Write(liveColor, RgResourceUsage.RenderTarget), _ => { });
        graph.AddPass("LiveOutput", b =>
        {
            b.Read(liveColor, RgResourceUsage.PixelShaderRead);
            b.Write(importedOut, RgResourceUsage.RenderTarget);
        }, _ => { });
        graph.AddPass("SideProducer", b => b.Write(sideInput, RgResourceUsage.RenderTarget), _ => { });
        graph.AddPass("SideEffectConsumer", b =>
        {
            b.Read(sideInput, RgResourceUsage.PixelShaderRead);
            b.HasSideEffects();
        }, _ => { });
        graph.AddPass("ExplicitNonCullable", _ => { }, _ => { }, allowCull: false);

        var compiled = graph.Compile();
        Assert.Equal(9, compiled.TotalDeclaredPasses);
        Assert.Equal(["DeadProducer", "DeadMiddle", "DeadReaderOfLive"], compiled.CulledPassNames.ToArray());
        Assert.Equal(
            ["LiveProducer", "LiveOverwrite", "LiveOutput", "SideProducer", "SideEffectConsumer", "ExplicitNonCullable"],
            compiled.ExecutedPasses.Select(p => p.Name).ToArray());

        // Culled transient resources must never receive heap placements.
        Assert.False(compiled.TryGetPlacement(dead1, out _));
        Assert.False(compiled.TryGetPlacement(dead2, out _));
        Assert.False(compiled.TryGetPlacement(dead3, out _));
        Assert.True(compiled.TryGetPlacement(liveColor, out _));
        Assert.True(compiled.TryGetPlacement(sideInput, out _));
        Assert.Equal(2, compiled.TransientResourceCount);
    }

    [Fact]
    public void BarrierPlanning_ComputesTransitionsUavHazardsCombinedReadsAndFinalStates()
    {
        using var graph = new ModernV2RenderGraph();
        graph.BeginGraph();

        var importedOut = graph.ImportVirtualTexture("Out", ResourceStates.Common, ResourceStates.CopySource, 64, 64, Format.R8G8B8A8_UNorm);
        var color = graph.CreateTransientTexture(new("Color", 64, 64, Format.R8G8B8A8_UNorm));
        var depth = graph.CreateTransientTexture(new("Depth", 64, 64, Format.R32_Typeless, ResourceFlags.AllowDepthStencil, DsvFormat: Format.D32_Float, SrvFormat: Format.R32_Float));
        var uavBuf = graph.CreateTransientBuffer(new("UavBuf", 4096UL, ResourceFlags.AllowUnorderedAccess));

        // Pass 0: write color (RT), depth (DepthWrite), uavBuf (UAV write).
        graph.AddPass("P0_Init", b =>
        {
            b.Write(color, RgResourceUsage.RenderTarget);
            b.Write(depth, RgResourceUsage.DepthWrite);
            b.Write(uavBuf, RgResourceUsage.UnorderedAccess);
        }, _ => { });

        // Pass 1: uavBuf UAV write (WAW -> needs UAV barrier!), color ShaderRead (PS|NonPS), depth combined DepthRead|PixelShaderRead.
        graph.AddPass("P1_ComputeAndRead", b =>
        {
            b.Write(uavBuf, RgResourceUsage.UnorderedAccess);
            b.Read(color, RgResourceUsage.ShaderRead);
            b.Read(depth, RgResourceUsage.DepthRead);
            b.Read(depth, RgResourceUsage.PixelShaderRead);
        }, _ => { });

        // Pass 2: uavBuf UAV read (RAW -> needs UAV barrier!), color PixelShaderRead (subset of ShaderRead -> 0 transition!).
        graph.AddPass("P2_UavRead1", b =>
        {
            b.Read(uavBuf, RgResourceUsage.UnorderedAccess);
            b.Read(color, RgResourceUsage.PixelShaderRead);
            b.HasSideEffects();
        }, _ => { });

        // Pass 3: uavBuf UAV read again (RAR -> 0 UAV barrier!).
        graph.AddPass("P3_UavRead2", b =>
        {
            b.Read(uavBuf, RgResourceUsage.UnorderedAccess);
            b.HasSideEffects();
        }, _ => { });

        // Pass 4: uavBuf UAV write (WAR -> needs UAV barrier!).
        graph.AddPass("P4_UavWriteAfterRead", b =>
        {
            b.Write(uavBuf, RgResourceUsage.UnorderedAccess);
        }, _ => { });

        // Pass 5: uavBuf NonPixelShaderRead (transition UAV -> NonPixelShaderResource), write importedOut (Common -> RenderTarget).
        graph.AddPass("P5_Finish", b =>
        {
            b.Read(uavBuf, RgResourceUsage.NonPixelShaderRead);
            b.Read(color, RgResourceUsage.CopySource);
            b.Write(importedOut, RgResourceUsage.RenderTarget);
        }, _ => { });

        var compiled = graph.Compile();
        Assert.Equal(6, compiled.ExecutedPasses.Count);

        // Pass 0: textures start in first usage state (0 transitions); transient buffer starts in Common -> UnorderedAccess (1 transition).
        var p0 = compiled.ExecutedPasses[0];
        var bufId = new RgResourceId(RgResourceKind.Buffer, uavBuf.Index);
        Assert.Single(p0.TransitionBarriers);
        Assert.Equal(new RgTransitionBarrierPlan(bufId, ResourceStates.Common, ResourceStates.UnorderedAccess), p0.TransitionBarriers[0]);
        Assert.Empty(p0.UavBarriers);

        // Pass 1: WAW UAV barrier on uavBuf; transitions for color (RT -> PS|NonPS) and depth (DepthWrite -> DepthRead|PS).
        var p1 = compiled.ExecutedPasses[1];
        Assert.Single(p1.UavBarriers);
        Assert.Equal(bufId, p1.UavBarriers[0].Resource);
        Assert.Contains(p1.TransitionBarriers, t =>
            t.Resource == new RgResourceId(RgResourceKind.Texture, color.Index) &&
            t.Before == ResourceStates.RenderTarget &&
            t.After == (ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource));
        Assert.Contains(p1.TransitionBarriers, t =>
            t.Resource == new RgResourceId(RgResourceKind.Texture, depth.Index) &&
            t.Before == ResourceStates.DepthWrite &&
            t.After == (ResourceStates.DepthRead | ResourceStates.PixelShaderResource));

        // Pass 2: RAW UAV barrier on uavBuf; NO redundant transition on color (already PS|NonPS superset of PS!).
        var p2 = compiled.ExecutedPasses[2];
        Assert.Single(p2.UavBarriers);
        Assert.Empty(p2.TransitionBarriers);

        // Pass 3: RAR on uavBuf -> 0 UAV barriers, 0 transitions!
        var p3 = compiled.ExecutedPasses[3];
        Assert.Empty(p3.UavBarriers);
        Assert.Empty(p3.TransitionBarriers);

        // Pass 4: WAR on uavBuf -> 1 UAV barrier!
        var p4 = compiled.ExecutedPasses[4];
        Assert.Single(p4.UavBarriers);
        Assert.Empty(p4.TransitionBarriers);

        // Pass 5: uavBuf UAV -> NonPixelShaderResource, color (PS|NonPS) -> CopySource, importedOut Common -> RenderTarget.
        var p5 = compiled.ExecutedPasses[5];
        Assert.Equal(3, p5.TransitionBarriers.Count);
        Assert.Contains(p5.TransitionBarriers, t =>
            t.Resource == new RgResourceId(RgResourceKind.Texture, color.Index) &&
            t.Before == (ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource) &&
            t.After == ResourceStates.CopySource);

        // Final transition: importedOut RenderTarget -> CopySource.
        Assert.Single(compiled.FinalTransitions);
        Assert.Equal(
            new RgTransitionBarrierPlan(new(RgResourceKind.Texture, importedOut.Index), ResourceStates.RenderTarget, ResourceStates.CopySource),
            compiled.FinalTransitions[0]);

        Assert.Equal(3, compiled.UavBarrierCount);
        Assert.Equal(7, compiled.TransitionBarrierCount);

        // Validation: Write with read-only usage and conflicting same-pass states must fail fast.
        graph.BeginGraph();
        var badTex = graph.CreateTransientTexture(new("BadTex", 16, 16, Format.R8G8B8A8_UNorm));
        Assert.Throws<ArgumentException>(() =>
            graph.AddPass("BadWrite", b => b.Write(badTex, RgResourceUsage.PixelShaderRead), _ => { }));
        Assert.Throws<InvalidOperationException>(() =>
            graph.AddPass("Conflict", b =>
            {
                b.Write(badTex, RgResourceUsage.RenderTarget);
                b.Read(badTex, RgResourceUsage.PixelShaderRead);
            }, _ => { }));
    }

    [Fact]
    public void AliasingSolver_PacksNonOverlappingIntervalsByCategory_AndComputesExactMinimalAliasingBarriers()
    {
        var sizes = new Dictionary<string, RgAllocationInfo>
        {
            ["RtA"] = new(4 * Mb, 64 * Kb),
            ["RtB"] = new(4 * Mb, 64 * Kb),
            ["RtC"] = new(2 * Mb, 64 * Kb),
            ["RtD"] = new(4 * Mb, 64 * Kb),
            ["Depth"] = new(2 * Mb, 64 * Kb),
            ["UavTex1"] = new(1 * Mb, 64 * Kb),
            ["UavTex2"] = new(1 * Mb, 64 * Kb),
            ["Buf1"] = new(512 * Kb, 64 * Kb),
            ["Buf2"] = new(512 * Kb, 64 * Kb),
        };

        using var graph = new ModernV2RenderGraph(q =>
        {
            string name = q.TextureDesc?.Name ?? q.BufferDesc!.Name;
            return sizes[name];
        });
        graph.BeginGraph();

        var importedOut = graph.ImportVirtualTexture("Out", ResourceStates.Common, ResourceStates.CopySource, 128, 128, Format.R8G8B8A8_UNorm);

        // RtDsTexture category:
        var rtA = graph.CreateTransientTexture(new("RtA", 512, 512, Format.R16G16B16A16_Float, ResourceFlags.AllowRenderTarget));
        var rtB = graph.CreateTransientTexture(new("RtB", 512, 512, Format.R16G16B16A16_Float, ResourceFlags.AllowRenderTarget));
        var rtC = graph.CreateTransientTexture(new("RtC", 512, 512, Format.R8G8B8A8_UNorm, ResourceFlags.AllowRenderTarget));
        var rtD = graph.CreateTransientTexture(new("RtD", 512, 512, Format.R16G16B16A16_Float, ResourceFlags.AllowRenderTarget));
        var depth = graph.CreateTransientTexture(new("Depth", 512, 512, Format.D32_Float, ResourceFlags.AllowDepthStencil));

        // NonRtDsTexture category (UAV-only texture):
        var uavTex1 = graph.CreateTransientTexture(new("UavTex1", 256, 256, Format.R16G16B16A16_Float, ResourceFlags.AllowUnorderedAccess));
        var uavTex2 = graph.CreateTransientTexture(new("UavTex2", 256, 256, Format.R16G16B16A16_Float, ResourceFlags.AllowUnorderedAccess));

        // Buffer category:
        var buf1 = graph.CreateTransientBuffer(new("Buf1", 512 * Kb, ResourceFlags.AllowUnorderedAccess));
        var buf2 = graph.CreateTransientBuffer(new("Buf2", 512 * Kb, ResourceFlags.AllowUnorderedAccess));

        // Pass 0: Write RtA, Depth, Buf1
        graph.AddPass("P0", b =>
        {
            b.Write(rtA, RgResourceUsage.RenderTarget);
            b.Write(depth, RgResourceUsage.DepthWrite);
            b.Write(buf1, RgResourceUsage.UnorderedAccess);
            b.HasSideEffects();
        }, _ => { });

        // Pass 1: Read RtA, Depth, Buf1; Write UavTex1
        graph.AddPass("P1", b =>
        {
            b.Read(rtA, RgResourceUsage.PixelShaderRead);
            b.Read(depth, RgResourceUsage.DepthRead);
            b.Read(buf1, RgResourceUsage.NonPixelShaderRead);
            b.Write(uavTex1, RgResourceUsage.UnorderedAccess);
            b.HasSideEffects();
        }, _ => { });

        // Pass 2: Read UavTex1; Write RtB, Buf2 (RtA & Buf1 ended at P1 -> RtB aliases RtA, Buf2 aliases Buf1!)
        graph.AddPass("P2", b =>
        {
            b.Read(uavTex1, RgResourceUsage.ShaderRead);
            b.Write(rtB, RgResourceUsage.RenderTarget);
            b.Write(buf2, RgResourceUsage.UnorderedAccess);
            b.HasSideEffects();
        }, _ => { });

        // Pass 3: Read RtB, Buf2; Write UavTex2 (UavTex1 ended at P2 -> UavTex2 aliases UavTex1!)
        graph.AddPass("P3", b =>
        {
            b.Read(rtB, RgResourceUsage.PixelShaderRead);
            b.Read(buf2, RgResourceUsage.NonPixelShaderRead);
            b.Write(uavTex2, RgResourceUsage.UnorderedAccess);
            b.HasSideEffects();
        }, _ => { });

        // Pass 4: Read UavTex2; Write RtC (2MB at offset 0 -> aliases [0, 2MB) of RtB, leaving [2MB, 4MB) owned by RtB!)
        graph.AddPass("P4", b =>
        {
            b.Read(uavTex2, RgResourceUsage.ShaderRead);
            b.Write(rtC, RgResourceUsage.RenderTarget);
            b.HasSideEffects();
        }, _ => { });

        // Pass 5: Read Depth; Write RtD (4MB at offset 0 -> overlaps RtC [0,2MB) AND RtB [2MB,4MB)!), Write importedOut
        graph.AddPass("P5", b =>
        {
            b.Read(depth, RgResourceUsage.DepthRead);
            b.Write(rtD, RgResourceUsage.RenderTarget);
            b.Write(importedOut, RgResourceUsage.RenderTarget);
        }, _ => { });

        var compiled = graph.Compile();

        // Check lifetime intervals.
        Assert.Equal((0, 1), (compiled.GetLifetime(rtA).FirstPassIndex, compiled.GetLifetime(rtA).LastPassIndex));
        Assert.Equal((2, 3), (compiled.GetLifetime(rtB).FirstPassIndex, compiled.GetLifetime(rtB).LastPassIndex));
        Assert.Equal((4, 4), (compiled.GetLifetime(rtC).FirstPassIndex, compiled.GetLifetime(rtC).LastPassIndex));
        Assert.Equal((5, 5), (compiled.GetLifetime(rtD).FirstPassIndex, compiled.GetLifetime(rtD).LastPassIndex));
        Assert.Equal((0, 5), (compiled.GetLifetime(depth).FirstPassIndex, compiled.GetLifetime(depth).LastPassIndex));

        // Verify all 3 heap categories are strictly segregated and tightly packed.
        var rtDsPlan = compiled.HeapPlans[RgHeapCategory.RtDsTexture];
        var nonRtDsPlan = compiled.HeapPlans[RgHeapCategory.NonRtDsTexture];
        var bufPlan = compiled.HeapPlans[RgHeapCategory.Buffer];

        Assert.Equal(6 * Mb, rtDsPlan.TotalHeapBytes);       // 16 MB unaliased -> 6 MB aliased (10 MB saved!)
        Assert.Equal(1 * Mb, nonRtDsPlan.TotalHeapBytes);    // 2 MB unaliased -> 1 MB aliased (1 MB saved!)
        Assert.Equal(512 * Kb, bufPlan.TotalHeapBytes);      // 1 MB unaliased -> 512 KB aliased (512 KB saved!)

        ulong expectedUnaliased = 16 * Mb + 2 * Mb + 1 * Mb;
        ulong expectedAliased = 6 * Mb + 1 * Mb + 512 * Kb;
        Assert.Equal(expectedUnaliased, compiled.TotalUnaliasedBytes);
        Assert.Equal(expectedAliased, compiled.AliasedHeapBytes);
        Assert.Equal(expectedUnaliased - expectedAliased, compiled.AliasingSavingsBytes);

        // Verify non-overlap invariant for every pair of lifetime-overlapping resources in every heap.
        foreach (var (_, plan) in compiled.HeapPlans)
        {
            for (int i = 0; i < plan.Placements.Count; i++)
            {
                var a = plan.Placements[i];
                Assert.Equal(0UL, a.Offset % a.Alignment);
                for (int j = i + 1; j < plan.Placements.Count; j++)
                {
                    var b = plan.Placements[j];
                    bool lifetimesOverlap = a.FirstPassIndex <= b.LastPassIndex && b.FirstPassIndex <= a.LastPassIndex;
                    if (lifetimesOverlap)
                    {
                        bool memoryOverlaps = a.Offset < b.EndOffset && b.Offset < a.EndOffset;
                        Assert.False(memoryOverlaps, $"Lifetime-overlapping resources {a.Name} and {b.Name} overlapped in heap memory.");
                    }
                }
            }
        }

        // Verify exact minimal PriorAliasedResources ownership chain.
        Assert.True(compiled.TryGetPlacement(rtA, out var pA));
        Assert.True(compiled.TryGetPlacement(rtB, out var pB));
        Assert.True(compiled.TryGetPlacement(rtC, out var pC));
        Assert.True(compiled.TryGetPlacement(rtD, out var pD));
        Assert.True(compiled.TryGetPlacement(depth, out var pDepth));

        Assert.Equal(0UL, pA.Offset);
        Assert.Equal(0UL, pB.Offset);
        Assert.Equal(0UL, pC.Offset);
        Assert.Equal(0UL, pD.Offset);
        Assert.Equal(4 * Mb, pDepth.Offset);

        Assert.Empty(pA.PriorAliasedResources);
        Assert.Equal([new RgResourceId(RgResourceKind.Texture, rtA.Index)], pB.PriorAliasedResources);
        // RtC only overlaps RtB (which already superseded RtA at [0, 4MB)), so RtA must NOT be redundantly emitted!
        Assert.Equal([new RgResourceId(RgResourceKind.Texture, rtB.Index)], pC.PriorAliasedResources);
        // RtD spans [0, 4MB): [0, 2MB) was last owned by RtC, and [2MB, 4MB) is STILL last owned by RtB!
        Assert.Equal(2, pD.PriorAliasedResources.Count);
        Assert.Contains(new RgResourceId(RgResourceKind.Texture, rtB.Index), pD.PriorAliasedResources);
        Assert.Contains(new RgResourceId(RgResourceKind.Texture, rtC.Index), pD.PriorAliasedResources);
        Assert.False(pDepth.IsAliased);
        Assert.Empty(pDepth.PriorAliasedResources);

        // Total aliasing barriers: RtA->RtB (1), RtB->RtC (1), RtB->RtD + RtC->RtD (2), UavTex1->UavTex2 (1), Buf1->Buf2 (1) = 6.
        Assert.Equal(6, compiled.AliasingBarrierCount);
        Assert.Equal(8, compiled.AliasedResourceCount); // All 9 transient resources except Depth.
        // Distinct aliased RT/DS resources requiring DiscardResource: RtB, RtC, RtD = 3 (RtD deduplicated across 2 prior owners!).
        Assert.Equal(3, compiled.PlannedAliasedDiscardCount);
        Assert.Equal(3, compiled.ToStatistics().DiscardedAliasedResourceCount);
    }

    [Fact]
    public void BeginGraph_ResetsAllPriorDeclarationsAndStats()
    {
        using var graph = new ModernV2RenderGraph();
        graph.BeginGraph();
        var t1 = graph.CreateTransientTexture(new("Old", 64, 64, Format.R8G8B8A8_UNorm));
        graph.AddPass("DeadOld", b => b.Write(t1, RgResourceUsage.RenderTarget), _ => { });
        var first = graph.Compile();
        Assert.Equal(1, first.TotalDeclaredPasses);
        Assert.Empty(first.ExecutedPasses);

        graph.BeginGraph();
        var outTex = graph.ImportVirtualTexture("FreshOut", ResourceStates.Common, ResourceStates.Present, 32, 32, Format.R8G8B8A8_UNorm);
        graph.AddPass("FreshPass", b => b.Write(outTex, RgResourceUsage.RenderTarget), _ => { });
        var second = graph.Compile();
        Assert.Equal(1, second.TotalDeclaredPasses);
        Assert.Single(second.ExecutedPasses);
        Assert.Equal("FreshPass", second.ExecutedPasses[0].Name);
        Assert.Equal(0, second.TransientResourceCount);
    }

    [Fact]
    public void AliasingSolver_RespectsMixedAlignments_AndImportedOnlyFinalTransitions()
    {
        var sizes = new Dictionary<string, RgAllocationInfo>
        {
            ["Small64K"] = new(64 * Kb, 64 * Kb),
            ["Msaa4M"] = new(4 * Mb, 4 * Mb),
            ["SecondMsaa4M"] = new(4 * Mb, 4 * Mb),
        };

        using var graph = new ModernV2RenderGraph(q => sizes[q.TextureDesc!.Name]);
        graph.BeginGraph();

        var small = graph.CreateTransientTexture(new("Small64K", 64, 64, Format.R8G8B8A8_UNorm));
        var msaaA = graph.CreateTransientTexture(new("Msaa4M", 512, 512, Format.R16G16B16A16_Float));
        var msaaB = graph.CreateTransientTexture(new("SecondMsaa4M", 512, 512, Format.R16G16B16A16_Float));

        // Small64K lives [0, 1], Msaa4M lives [0, 0], SecondMsaa4M lives [1, 1] -> SecondMsaa4M aliases Msaa4M at 0, Small64K at 4MB!
        graph.AddPass("P0", b =>
        {
            b.Write(small, RgResourceUsage.RenderTarget);
            b.Write(msaaA, RgResourceUsage.RenderTarget);
            b.HasSideEffects();
        }, _ => { });
        graph.AddPass("P1", b =>
        {
            b.Read(small, RgResourceUsage.PixelShaderRead);
            b.Write(msaaB, RgResourceUsage.RenderTarget);
            b.HasSideEffects();
        }, _ => { });

        var compiled = graph.Compile();
        Assert.True(compiled.TryGetPlacement(msaaA, out var pMsaaA));
        Assert.True(compiled.TryGetPlacement(msaaB, out var pMsaaB));
        Assert.True(compiled.TryGetPlacement(small, out var pSmall));
        Assert.Equal(0UL, pMsaaA.Offset % (4 * Mb));
        Assert.Equal(0UL, pMsaaB.Offset % (4 * Mb));
        Assert.Equal(pMsaaA.Offset, pMsaaB.Offset);
        Assert.Equal(4 * Mb, pSmall.Offset);
        Assert.Equal(4 * Mb, compiled.HeapPlans[RgHeapCategory.RtDsTexture].HeapAlignment);
        Assert.Equal(8 * Mb, compiled.AliasedHeapBytes); // Aligned up to 4MB heap alignment.

        // Imported-only graph with zero passes must still plan finalState transition.
        graph.BeginGraph();
        var imported = graph.ImportVirtualTexture("PassThrough", ResourceStates.RenderTarget, ResourceStates.Present, 32, 32, Format.R8G8B8A8_UNorm);
        var noPassCompiled = graph.Compile();
        Assert.Empty(noPassCompiled.ExecutedPasses);
        Assert.Single(noPassCompiled.FinalTransitions);
        Assert.Equal(
            new RgTransitionBarrierPlan(new(RgResourceKind.Texture, imported.Index), ResourceStates.RenderTarget, ResourceStates.Present),
            noPassCompiled.FinalTransitions[0]);
    }
}

[Trait("Category", "Gpu")]
public sealed class ModernV2RenderGraphGpuTests
{
    [Fact]
    public void MultiPassAliasedGraph_WithTransientRtsDepthUavAndBuffers_SavesVramAndHasZeroDebugErrors()
    {
        using var runtime = new D3D12GpuRuntime();
        using var graph = new ModernV2RenderGraph(runtime);

        const int width = 128;
        const int height = 128;
        var stageAColor = new Color4(1.0f, 0.0f, 0.0f, 1.0f);         // RGBA (255, 0, 0, 255) -> top half
        var stageBColor = new Color4(0.2f, 0.6f, 0.8f, 1.0f);         // RGBA (51, 153, 204, 255) -> bottom half

        using var finalOutput = runtime.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, width, height, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
            ResourceStates.Common);
        finalOutput.Name = "Test.FinalOutput";

        using var outRtvHeap = runtime.Device.CreateDescriptorHeap(new DescriptorHeapDescription(DescriptorHeapType.RenderTargetView, 1));
        var outRtv = outRtvHeap.GetCPUDescriptorHandleForHeapStart();
        runtime.Device.CreateRenderTargetView(finalOutput, null, outRtv);

        bool sawRtA = false;
        bool sawRtBAliasedFlag = false;
        bool sawRtBSecondPassClearFlag = true;
        bool deadPassRan = false;

        var ctx = runtime.Begin();
        RgExecutionStatistics stats;
        try
        {
            graph.BeginGraph();

            var hOut = graph.ImportTexture(
                "FinalOutput",
                finalOutput,
                ResourceStates.Common,
                ResourceStates.CopySource,
                width,
                height,
                Format.R8G8B8A8_UNorm,
                rtv: outRtv);

            var hRtA = graph.CreateTransientTexture(new(
                "RtStageA",
                width,
                height,
                Format.R8G8B8A8_UNorm,
                ResourceFlags.AllowRenderTarget,
                OptimizedClearValue: new ClearValue(Format.R8G8B8A8_UNorm, stageAColor)));

            var hDepth = graph.CreateTransientTexture(new(
                "SceneDepth",
                width,
                height,
                Format.R32_Typeless,
                ResourceFlags.AllowDepthStencil,
                OptimizedClearValue: new ClearValue(Format.D32_Float, 1.0f, 0),
                DsvFormat: Format.D32_Float,
                SrvFormat: Format.R32_Float));

            var hRtBridge = graph.CreateTransientTexture(new(
                "RtBridge",
                width,
                height,
                Format.R8G8B8A8_UNorm,
                ResourceFlags.AllowRenderTarget));

            // RtStageB is declared with identical size & RT flag, used strictly after RtStageA & SceneDepth finish -> MUST alias!
            var hRtB = graph.CreateTransientTexture(new(
                "RtStageB",
                width,
                height,
                Format.R8G8B8A8_UNorm,
                ResourceFlags.AllowRenderTarget,
                OptimizedClearValue: new ClearValue(Format.R8G8B8A8_UNorm, stageBColor)));

            // Non-RT/DS textures in separate Tier-1/Tier-2 compatible heap category.
            var hUavTexA = graph.CreateTransientTexture(new(
                "UavTexA",
                width,
                height,
                Format.R8G8B8A8_UNorm,
                ResourceFlags.AllowUnorderedAccess));
            var hUavTexB = graph.CreateTransientTexture(new(
                "UavTexB",
                width,
                height,
                Format.R8G8B8A8_UNorm,
                ResourceFlags.AllowUnorderedAccess));

            // Buffers in separate Buffer heap category.
            var hBufA = graph.CreateTransientBuffer(new("BufA", 65536UL, ResourceFlags.AllowUnorderedAccess));
            var hBufB = graph.CreateTransientBuffer(new("BufB", 65536UL, ResourceFlags.AllowUnorderedAccess));

            var hDead = graph.CreateTransientTexture(new("DeadUnused", width, height, Format.R8G8B8A8_UNorm));

            // Dead pass that must be culled cleanly.
            graph.AddPass("DeadPass", b => b.Write(hDead, RgResourceUsage.RenderTarget), _ => deadPassRan = true);

            // Pass 0: Clear RtStageA (RED) & SceneDepth (1.0), write BufA & UavTexA.
            graph.AddPass("Pass0_RenderStageA", b =>
            {
                b.Write(hRtA, RgResourceUsage.RenderTarget);
                b.Write(hDepth, RgResourceUsage.DepthWrite);
                b.Write(hUavTexA, RgResourceUsage.CopyDest);
                b.Write(hBufA, RgResourceUsage.UnorderedAccess);
            }, pass =>
            {
                sawRtA = !pass.WasAliasedAndNeedsClear(hRtA);
                pass.Commands.ClearRenderTargetView(pass.GetRtv(hRtA), stageAColor);
                pass.Commands.ClearDepthStencilView(pass.GetDsv(hDepth), ClearFlags.Depth, 1.0f, 0);
            });

            // Pass 1: Copy RtStageA -> RtBridge (preserving RED before RtStageA's heap range is reused!), read Depth & BufA & UavTexA.
            graph.AddPass("Pass1_PreserveStageA", b =>
            {
                b.Read(hRtA, RgResourceUsage.CopySource);
                b.Read(hDepth, RgResourceUsage.DepthRead);
                b.Read(hUavTexA, RgResourceUsage.CopySource);
                b.Read(hBufA, RgResourceUsage.NonPixelShaderRead);
                b.Write(hRtBridge, RgResourceUsage.CopyDest);
            }, pass =>
            {
                pass.Commands.CopyResource(pass.GetResource(hRtBridge), pass.GetResource(hRtA));
            });

            // Pass 2: RtStageB takes over RtStageA's aliased memory! Clear RtStageB to TEAL; UavTexB aliases UavTexA; BufB aliases BufA.
            graph.AddPass("Pass2_RenderAliasedStageB", b =>
            {
                b.Write(hRtB, RgResourceUsage.RenderTarget);
                b.Write(hUavTexB, RgResourceUsage.CopyDest);
                b.Write(hBufB, RgResourceUsage.UnorderedAccess);
            }, pass =>
            {
                sawRtBAliasedFlag = pass.WasAliasedAndNeedsClear(hRtB);
                pass.Commands.ClearRenderTargetView(pass.GetRtv(hRtB), stageBColor);
            });

            // Pass 3: Compose top half from RtBridge (RED) and bottom half from RtStageB (TEAL) into FinalOutput.
            graph.AddPass("Pass3_ComposeOutput", b =>
            {
                b.Read(hRtBridge, RgResourceUsage.CopySource);
                b.Read(hRtB, RgResourceUsage.CopySource);
                b.Read(hUavTexB, RgResourceUsage.CopySource);
                b.Read(hBufB, RgResourceUsage.NonPixelShaderRead);
                b.Write(hOut, RgResourceUsage.CopyDest);
            }, pass =>
            {
                sawRtBSecondPassClearFlag = pass.WasAliasedAndNeedsClear(hRtB);
                var dst = pass.GetResource(hOut);
                var topBox = new Box(0, 0, 0, width, height / 2, 1);
                var bottomBox = new Box(0, height / 2, 0, width, height, 1);
                pass.Commands.CopyTextureRegion(new TextureCopyLocation(dst, 0), 0, 0, 0, new TextureCopyLocation(pass.GetResource(hRtBridge), 0), topBox);
                pass.Commands.CopyTextureRegion(new TextureCopyLocation(dst, 0), 0, height / 2, 0, new TextureCopyLocation(pass.GetResource(hRtB), 0), bottomBox);
            });

            stats = graph.Execute(ctx);
            runtime.Wait(runtime.Submit());
        }
        catch
        {
            runtime.Abort();
            throw;
        }

        Assert.False(deadPassRan);
        Assert.True(sawRtA);
        Assert.True(sawRtBAliasedFlag);
        Assert.False(sawRtBSecondPassClearFlag);

        Assert.Equal(5, stats.TotalDeclaredPasses);
        Assert.Equal(4, stats.ExecutedPasses);
        Assert.Equal(1, stats.CulledPasses);
        Assert.Equal(8, stats.TransientResourceCount);
        Assert.True(stats.AliasedResourceCount >= 4, $"Expected >= 4 aliased transient resources, got {stats.AliasedResourceCount}.");
        Assert.True(stats.AliasingSavingsBytes > 0UL, $"Expected positive VRAM aliasing savings, got {stats.AliasingSavingsBytes}.");
        Assert.True(stats.AliasedHeapBytes < stats.TotalUnaliasedBytes);
        Assert.True(stats.AliasingBarrierCount >= 3, $"Expected >= 3 aliasing barriers across RT/DS, UAV texture, and Buffer heaps, got {stats.AliasingBarrierCount}.");
        Assert.True(stats.DiscardedAliasedResourceCount >= 1, $"Expected >= 1 DiscardResource call on aliased RT/DS resource, got {stats.DiscardedAliasedResourceCount}.");
        Assert.True(stats.TransitionBarrierCount > 0);

        byte[] pixels = ReadTextureRgba(runtime, finalOutput, width, height, ResourceStates.CopySource);
        AssertRegionRgba(pixels, width, 0, height / 2, 255, 0, 0, 255);
        AssertRegionRgba(pixels, width, height / 2, height, 51, 153, 204, 255);

        AssertZeroDebugMessages(runtime);
    }

    [Fact]
    public void PooledHeaps_ReuseAcrossFrames_GrowOnResize_AndRecoverCleanlyAfterAbort()
    {
        using var runtime = new D3D12GpuRuntime();
        using var graph = new ModernV2RenderGraph(runtime);

        var color1 = new Color4(0.0f, 1.0f, 0.0f, 1.0f);   // GREEN
        var color2 = new Color4(0.0f, 0.0f, 1.0f, 1.0f);   // BLUE

        using var output128 = runtime.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, 128, 128, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
            ResourceStates.Common);
        using var output256 = runtime.Device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, 256, 256, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
            ResourceStates.Common);

        // Warm all 3 recording slots and then run 3 more frames to prove heap reuse without further CreateHeap calls.
        long creationsAfterWarmup = 0;
        for (int frame = 0; frame < 6; frame++)
        {
            var expected = (frame % 2 == 0) ? color1 : color2;
            var ctx = runtime.Begin();
            var stats = ExecuteTwoStageAliasedClearCopy(graph, ctx, output128, 128, 128, expected);
            Assert.True(stats.AliasingSavingsBytes > 0UL);
            runtime.Submit();

            if (frame == 2) creationsAfterWarmup = graph.HeapPool!.HeapCreations;
            if (frame >= 3) Assert.Equal(creationsAfterWarmup, graph.HeapPool!.HeapCreations);
        }

        Assert.True(graph.HeapPool!.HeapReuses >= 3, $"Expected >= 3 heap reuses, got {graph.HeapPool.HeapReuses}.");
        runtime.WaitForIdle();

        // Verify exact pixels from the last completed frame (frame 5 -> BLUE).
        byte[] bluePixels = ReadTextureRgba(runtime, output128, 128, 128, ResourceStates.Common);
        AssertRegionRgba(bluePixels, 128, 0, 128, 0, 0, 255, 255);

        // Exercise Abort mid-frame while growing heaps to 256x256: state and fence tracking must roll back cleanly.
        long submissionsBeforeAbort = runtime.Submissions;
        var abortCtx = runtime.Begin();
        ExecuteTwoStageAliasedClearCopy(graph, abortCtx, output256, 256, 256, color1);
        runtime.Abort();
        Assert.False(runtime.IsRecording);
        Assert.Equal(submissionsBeforeAbort, runtime.Submissions);

        // Run subsequent frames at BOTH 256x256 and 128x128 after the aborted recording and verify pixels & 0 debug errors.
        for (int i = 0; i < 3; i++)
        {
            var ctx = runtime.Begin();
            var stats = ExecuteTwoStageAliasedClearCopy(graph, ctx, output256, 256, 256, color1);
            Assert.True(stats.AliasingSavingsBytes > 0UL);
            runtime.Wait(runtime.Submit());
        }

        byte[] greenPixels256 = ReadTextureRgba(runtime, output256, 256, 256, ResourceStates.Common);
        AssertRegionRgba(greenPixels256, 256, 0, 256, 0, 255, 0, 255);

        // Submit one final frame and dispose RenderGraph BEFORE WaitForIdle to verify RetireAfterFence safety.
        var finalCtx = runtime.Begin();
        ExecuteTwoStageAliasedClearCopy(graph, finalCtx, output128, 128, 128, color2);
        ulong finalFence = runtime.Submit();
        graph.Dispose();
        runtime.Wait(finalFence);

        byte[] finalBlue = ReadTextureRgba(runtime, output128, 128, 128, ResourceStates.Common);
        AssertRegionRgba(finalBlue, 128, 0, 128, 0, 0, 255, 255);

        AssertZeroDebugMessages(runtime);
    }

    private static RgExecutionStatistics ExecuteTwoStageAliasedClearCopy(
        ModernV2RenderGraph graph,
        D3D12RecordingContext ctx,
        ID3D12Resource output,
        int width,
        int height,
        Color4 finalColor)
    {
        var tempColor = new Color4(1.0f, 1.0f, 0.0f, 1.0f);
        graph.BeginGraph();

        var hOut = graph.ImportTexture("Out", output, ResourceStates.Common, ResourceStates.Common, width, height, Format.R8G8B8A8_UNorm);
        var hFirst = graph.CreateTransientTexture(new("FirstRt", width, height, Format.R8G8B8A8_UNorm, ResourceFlags.AllowRenderTarget, OptimizedClearValue: new ClearValue(Format.R8G8B8A8_UNorm, tempColor)));
        var hSecond = graph.CreateTransientTexture(new("SecondRt", width, height, Format.R8G8B8A8_UNorm, ResourceFlags.AllowRenderTarget, OptimizedClearValue: new ClearValue(Format.R8G8B8A8_UNorm, finalColor)));

        graph.AddPass("ClearFirst", b => b.Write(hFirst, RgResourceUsage.RenderTarget), pass =>
        {
            pass.Commands.ClearRenderTargetView(pass.GetRtv(hFirst), tempColor);
        });
        graph.AddPass("CopyFirstToOut", b =>
        {
            b.Read(hFirst, RgResourceUsage.CopySource);
            b.Write(hOut, RgResourceUsage.CopyDest);
        }, pass =>
        {
            pass.Commands.CopyResource(pass.GetResource(hOut), pass.GetResource(hFirst));
        });
        graph.AddPass("ClearAliasedSecond", b => b.Write(hSecond, RgResourceUsage.RenderTarget), pass =>
        {
            pass.Commands.ClearRenderTargetView(pass.GetRtv(hSecond), finalColor);
        });
        graph.AddPass("CopySecondToOut", b =>
        {
            b.Read(hSecond, RgResourceUsage.CopySource);
            b.Write(hOut, RgResourceUsage.CopyDest);
        }, pass =>
        {
            pass.Commands.CopyResource(pass.GetResource(hOut), pass.GetResource(hSecond));
        });

        return graph.Execute(ctx);
    }

    private static byte[] ReadTextureRgba(D3D12GpuRuntime runtime, ID3D12Resource texture, int width, int height, ResourceStates currentState)
    {
        var context = runtime.Begin();
        try
        {
            var layouts = new PlacedSubresourceFootPrint[1];
            var rows = new int[1];
            var rowBytes = new ulong[1];
            context.Device.GetCopyableFootprints(texture.Description, 0, 1, 0, layouts, rows, rowBytes, out ulong size);
            using var readback = context.Device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(size), ResourceStates.CopyDest);
            if (currentState != ResourceStates.CopySource)
                context.Commands.ResourceBarrierTransition(texture, currentState, ResourceStates.CopySource);
            context.Commands.CopyTextureRegion(new TextureCopyLocation(readback, layouts[0]), 0, 0, 0, new TextureCopyLocation(texture, 0));
            if (currentState != ResourceStates.CopySource)
                context.Commands.ResourceBarrierTransition(texture, ResourceStates.CopySource, currentState);
            runtime.Wait(runtime.Submit());

            var pixels = new byte[checked(width * height * 4)];
            var data = readback.Map<byte>(0, checked((int)size));
            try
            {
                for (int y = 0; y < height; y++)
                    data.Slice(y * layouts[0].Footprint.RowPitch, width * 4).CopyTo(pixels.AsSpan(y * width * 4));
            }
            finally
            {
                readback.Unmap(0);
            }
            return pixels;
        }
        catch
        {
            runtime.Abort();
            throw;
        }
    }

    private static void AssertRegionRgba(byte[] pixels, int width, int yStart, int yEnd, byte r, byte g, byte b, byte a)
    {
        for (int y = yStart; y < yEnd; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int idx = (y * width + x) * 4;
                Assert.True(
                    pixels[idx] == r && pixels[idx + 1] == g && pixels[idx + 2] == b && pixels[idx + 3] == a,
                    $"Pixel ({x},{y}) expected ({r},{g},{b},{a}) but got ({pixels[idx]},{pixels[idx + 1]},{pixels[idx + 2]},{pixels[idx + 3]}).");
            }
        }
    }

    private static void AssertZeroDebugMessages(D3D12GpuRuntime runtime)
    {
        if (runtime.DebugLayerEnabled)
            Assert.NotNull(runtime.DebugQueue);

        if (runtime.DebugQueue is not { } queue) return;
        var messages = new List<string>();
        for (ulong i = 0; i < queue.NumStoredMessages; i++)
            messages.Add(queue.GetMessage(i).ToString());
        Assert.True(messages.Count == 0, $"D3D12 Debug Layer reported {messages.Count} message(s):{Environment.NewLine}{string.Join(Environment.NewLine, messages)}");
    }
}
