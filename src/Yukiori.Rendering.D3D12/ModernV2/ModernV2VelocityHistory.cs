// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.ExceptionServices;
using Yukiori.Core;
using Vortice.Direct3D12;

namespace Yukiori.Rendering.D3D12.ModernV2;

/// <summary>Resolved previous-frame camera and vertex-buffer motion inputs for a single Modern V2 frame.</summary>
internal readonly record struct ModernV2FrameMotionState(
    Matrix4x4 PrevViewProj,
    Matrix4x4 PrevWorld,
    Vector2 PrevJitter,
    ulong TopologyHash,
    ID3D12Resource? PrevVertexBuffer);

/// <summary>
/// Exclusive owner of Modern V2 previous-frame motion matrices, projection jitter, and double-buffered
/// previous-vertex history buffers with fence-safe GPU retirement and abort rollback.
/// </summary>
internal sealed class ModernV2VelocityHistory : IDisposable
{
    private readonly D3D12GpuRuntime runtime;

    private Matrix4x4 committedPrevViewProj = Matrix4x4.Identity;
    private Matrix4x4 committedPrevWorld = Matrix4x4.Identity;
    private Vector2 committedPrevJitter = Vector2.Zero;
    private bool hasCommittedPrev;
    private Matrix4x4 pendingViewProj;
    private Matrix4x4 pendingWorld;
    private Vector2 pendingJitter;
    private bool hasPendingCommit;
    private ID3D12Resource? committedPrevVertexBuffer;
    private ulong committedPrevVertexCapacityBytes;
    private int committedPrevVertexCount;
    private int committedPrevIndexCount;
    private ulong committedPrevTopologyHash;
    private bool hasCommittedPrevVertices;
    private ID3D12Resource? stagingPrevVertexBuffer;
    private ulong stagingPrevVertexCapacityBytes;
    private ID3D12Resource? pendingNewStagingVertexBuffer;
    private ulong pendingNewStagingCapacityBytes;
    private int pendingPrevVertexCount;
    private int pendingPrevIndexCount;
    private ulong pendingPrevTopologyHash;
    private bool pendingPrevVertexCopied;
    private bool disposed;

    internal ModernV2VelocityHistory(D3D12GpuRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        this.runtime = runtime;
    }

    internal static ModernV2FrameMotionState CreateStaticMotion(
        SceneSnapshot scene,
        Matrix4x4 currentViewProj,
        ID3D12Resource? currentVertexBuffer,
        bool emptyScene) =>
        new(currentViewProj, scene.World, Vector2.Zero, 0UL, emptyScene ? null : currentVertexBuffer);

    internal static ulong ComputeVertexTopologyHash(SceneSnapshot scene)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offsetBasis;
        void Mix(int value)
        {
            hash ^= unchecked((uint)value);
            hash *= prime;
        }
        Mix(scene.VertexCount);
        Mix(scene.Indices.Length);
        Mix(scene.Materials.Count);
        for (int i = 0; i < scene.Materials.Count; i++)
        {
            var mat = scene.Materials[i];
            Mix((int)mat.StartIndex);
            Mix((int)mat.IndexCount);
        }
        return hash;
    }

    internal ModernV2FrameMotionState ResolveForFrame(
        SceneSnapshot scene,
        SceneCamera camera,
        Matrix4x4 currentViewProj,
        ID3D12Resource? currentVertexBuffer,
        bool emptyScene,
        bool resetVelocityHistory,
        bool recordPendingVelocity)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        Matrix4x4 prevViewProj = (!resetVelocityHistory && hasCommittedPrev) ? committedPrevViewProj : currentViewProj;
        Matrix4x4 prevWorld = (!resetVelocityHistory && hasCommittedPrev) ? committedPrevWorld : scene.World;
        Vector2 prevJitter = (!resetVelocityHistory && hasCommittedPrev) ? committedPrevJitter : camera.ProjectionJitterPixels;
        ulong topologyHash = emptyScene ? 0UL : ComputeVertexTopologyHash(scene);
        ID3D12Resource? prevVertexBuffer = emptyScene
            ? null
            : ResolvePreviousVertexBuffer(scene, currentVertexBuffer, resetVelocityHistory, topologyHash);

        if (recordPendingVelocity)
        {
            pendingViewProj = currentViewProj;
            pendingWorld = scene.World;
            pendingJitter = camera.ProjectionJitterPixels;
            hasPendingCommit = true;
            runtime.OnAbort(AbortFrame);
        }

        return new ModernV2FrameMotionState(prevViewProj, prevWorld, prevJitter, topologyHash, prevVertexBuffer);
    }

    internal void CompletePendingVertexCapture(
        D3D12RecordingContext context,
        SceneSnapshot scene,
        ID3D12Resource? vertexBuffer,
        ulong topologyHash,
        bool emptyScene)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!emptyScene && vertexBuffer is not null)
            CapturePreviousVertexBuffer(context, scene, vertexBuffer, topologyHash);
        else
            MarkPendingVertexCaptureSkipped();
    }

    internal void MarkPendingVertexCaptureSkipped()
    {
        pendingPrevVertexCopied = false;
    }

    internal void CapturePreviousVertexBuffer(
        D3D12RecordingContext context,
        SceneSnapshot scene,
        ID3D12Resource vertexBuffer,
        ulong topologyHash)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        pendingPrevVertexCopied = false;

        ulong requiredBytes = checked((ulong)scene.VertexCount * 32UL);
        if (requiredBytes == 0UL)
            return;

        if (pendingNewStagingVertexBuffer is not null)
        {
            RetireBufferSafe(pendingNewStagingVertexBuffer);
            pendingNewStagingVertexBuffer = null;
            pendingNewStagingCapacityBytes = 0;
        }

        ID3D12Resource dst;
        var commands = context.Commands;
        if (stagingPrevVertexBuffer is not null && stagingPrevVertexCapacityBytes >= requiredBytes)
        {
            dst = stagingPrevVertexBuffer;
            commands.ResourceBarrierTransition(dst, ResourceStates.VertexAndConstantBuffer, ResourceStates.CopyDest);
        }
        else
        {
            pendingNewStagingVertexBuffer = runtime.Device.CreateCommittedResource(
                HeapType.Default, ResourceDescription.Buffer(requiredBytes), ResourceStates.CopyDest);
            pendingNewStagingCapacityBytes = requiredBytes;
            dst = pendingNewStagingVertexBuffer;
        }

        commands.ResourceBarrierTransition(vertexBuffer, ResourceStates.VertexAndConstantBuffer, ResourceStates.CopySource);
        commands.CopyBufferRegion(dst, 0, vertexBuffer, 0, requiredBytes);
        commands.ResourceBarrierTransition(vertexBuffer, ResourceStates.CopySource, ResourceStates.VertexAndConstantBuffer);
        commands.ResourceBarrierTransition(dst, ResourceStates.CopyDest, ResourceStates.VertexAndConstantBuffer);

        pendingPrevVertexCount = scene.VertexCount;
        pendingPrevIndexCount = scene.Indices.Length;
        pendingPrevTopologyHash = topologyHash;
        pendingPrevVertexCopied = true;
    }

    internal void CommitFrame()
    {
        if (disposed || !hasPendingCommit)
            return;

        committedPrevViewProj = pendingViewProj;
        committedPrevWorld = pendingWorld;
        committedPrevJitter = pendingJitter;
        hasCommittedPrev = true;

        if (pendingPrevVertexCopied)
        {
            if (pendingNewStagingVertexBuffer is not null)
            {
                RetireBufferSafe(stagingPrevVertexBuffer);
                stagingPrevVertexBuffer = pendingNewStagingVertexBuffer;
                stagingPrevVertexCapacityBytes = pendingNewStagingCapacityBytes;
                pendingNewStagingVertexBuffer = null;
                pendingNewStagingCapacityBytes = 0;
            }
            (committedPrevVertexBuffer, stagingPrevVertexBuffer) = (stagingPrevVertexBuffer, committedPrevVertexBuffer);
            (committedPrevVertexCapacityBytes, stagingPrevVertexCapacityBytes) = (stagingPrevVertexCapacityBytes, committedPrevVertexCapacityBytes);
            committedPrevVertexCount = pendingPrevVertexCount;
            committedPrevIndexCount = pendingPrevIndexCount;
            committedPrevTopologyHash = pendingPrevTopologyHash;
            hasCommittedPrevVertices = true;
        }
        else
        {
            hasCommittedPrevVertices = false;
        }

        pendingPrevVertexCopied = false;
        hasPendingCommit = false;
    }

    internal void AbortFrame()
    {
        var pending = pendingNewStagingVertexBuffer;
        pendingNewStagingVertexBuffer = null;
        pendingNewStagingCapacityBytes = 0;
        pendingPrevVertexCopied = false;
        hasPendingCommit = false;
        pending?.Dispose();
    }

    internal void InvalidateHistory()
    {
        AbortFrame();
        hasCommittedPrev = false;
        hasCommittedPrevVertices = false;
    }

    private ID3D12Resource? ResolvePreviousVertexBuffer(
        SceneSnapshot scene,
        ID3D12Resource? currentVertexBuffer,
        bool resetVelocityHistory,
        ulong topologyHash)
    {
        if (!resetVelocityHistory
            && hasCommittedPrev
            && hasCommittedPrevVertices
            && committedPrevVertexBuffer is not null
            && committedPrevVertexCount == scene.VertexCount
            && committedPrevIndexCount == scene.Indices.Length
            && committedPrevTopologyHash == topologyHash)
        {
            return committedPrevVertexBuffer;
        }
        return currentVertexBuffer;
    }

    private void RetireBufferSafe(ID3D12Resource? resource)
    {
        if (resource is null)
            return;
        try
        {
            runtime.RetireAfterFence(resource, runtime.SubmittedFence);
        }
        catch (ObjectDisposedException)
        {
            resource.Dispose();
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        var committed = committedPrevVertexBuffer;
        var staging = stagingPrevVertexBuffer;
        var pending = pendingNewStagingVertexBuffer;

        committedPrevVertexBuffer = null;
        committedPrevVertexCapacityBytes = 0;
        committedPrevVertexCount = 0;
        committedPrevIndexCount = 0;
        committedPrevTopologyHash = 0;
        hasCommittedPrev = false;
        hasCommittedPrevVertices = false;

        stagingPrevVertexBuffer = null;
        stagingPrevVertexCapacityBytes = 0;

        pendingNewStagingVertexBuffer = null;
        pendingNewStagingCapacityBytes = 0;
        pendingPrevVertexCount = 0;
        pendingPrevIndexCount = 0;
        pendingPrevTopologyHash = 0;
        pendingPrevVertexCopied = false;
        hasPendingCommit = false;

        List<Exception>? exceptions = null;
        void RetireCollecting(ID3D12Resource? resource)
        {
            if (resource is null)
                return;
            try
            {
                RetireBufferSafe(resource);
            }
            catch (Exception ex)
            {
                (exceptions ??= []).Add(ex);
            }
        }

        RetireCollecting(committed);
        RetireCollecting(staging);
        RetireCollecting(pending);

        if (exceptions is { Count: 1 })
            ExceptionDispatchInfo.Capture(exceptions[0]).Throw();
        if (exceptions is { Count: > 1 })
            throw new AggregateException(exceptions);
    }
}
