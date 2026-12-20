// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Physics;

namespace Yukiori.Application;

public sealed partial class CharacterAnimationController
{
    private PmxSoftBodyPlayback? softBodies;
    private ISoftBodyBackend? softBackend;
    private string? softBackendName;
    // Only populated while a shared sample is being completed; coordinates remain model-local.
    private Matrix4x4[]? sharedSoftRigidWorlds;
    public bool SupportsSoftBodies => model.SoftBodies.Count != 0;
    public bool SoftBodiesEnabled => softBodies is not null || UsesCoupledSoftBodies;
    internal bool UsesSoftBodyBackend(ISoftBodyBackend backend) => OwnsBackend(backend);
    internal void SetSoftBodyGravity(Vector3 gravity)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (UsesCoupledSoftBodies) return; // Acceleration belongs to the one numerical owner.
        (softBodies ?? throw new InvalidOperationException("Enable the soft solver before setting gravity.")).SetGravity(gravity);
    }
    /// <summary>Transfers ownership. Prepare a reset candidate before replacing an existing soft solver.
    /// This independent soft world receives actual rigid transforms but cannot push impulses back into the rigid solver.</summary>
    public void EnableSoftBodies(ISoftBodyBackend backend, double frame, bool enableIk = true, bool enableMorphs = true)
    {
        ObjectDisposedException.ThrowIf(disposed, this); ArgumentNullException.ThrowIfNull(backend);
        if (UsesSoftBodyBackend(backend)) throw new InvalidOperationException("A replacement soft solver requires a newly owned backend.");
        PmxSoftBodyPlayback? candidate = null;
        bool transferred = false;
        try
        {
            ValidateFrame(frame);
            if (!SupportsSoftBodies) throw new NotSupportedException("Model contains no PMX soft bodies.");
            if (UsesCoupledSoftBodies) throw new InvalidOperationException("Disable coupled soft content before attaching a standalone soft world.");
            if (sharedPhysicsStatus is not null) throw new NotSupportedException("Soft bodies must be explicitly synchronized after shared rigid steps.");
            double requestedFrame = frame;
            double local = Math.Min(frame, DurationFrames);
            var prepared = PrepareMorphs(local, enableMorphs);
            if (physics is not null && (physics.IsFaulted || frozenReprojector.HasFrozenAnchor
                || (physics.CurrentFrame != requestedFrame && physics.CurrentFrame != local) || sampledFrame != local
                || sampledIk != enableIk || sampledMorphs != enableMorphs || sampledPose is null))
                throw new InvalidOperationException("Sample or reset rigid physics at the requested frame and options before enabling soft bodies.");
            var pose = physics is not null ? sampledPose! : animator.Sample(local, Evaluation(local, enableIk, enableMorphs));
            transferred = true; candidate = new(model, backend);
            candidate.Reset(pose.Vertices, SoftRigidWorlds(pose.BoneWorldMatrices));
            var scene = CreateScene(pose, prepared, candidate.Apply(pose.Vertices));
            var previous = softBodies; softBodies = candidate; candidate = null;
            StorePreparedScene(pose, local, enableIk, enableMorphs, prepared, scene, atReset: physics is null || sampledAtReset);
            if (physics?.CurrentFrame is { } currentSource)
                markerTracker.SetCursor(currentSource);
            softBackend = backend;
            softBackendName = backend.GetType().Name;
            diagnostics.Retire(previous, "Retired standalone soft cleanup failed");
        }
        catch (Exception error)
        {
            PhysicsCleanup.DisposeAfterFailure(transferred ? candidate : backend, error);
            throw;
        }
    }
    public void DisableSoftBodies()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var shared = sharedCoupledSoftBodies;
        sharedCoupledSoftBodies = null;
        var coupled = physics?.DetachCoupledSoftBodies();
        var old = softBodies;
        softBodies = null; softBackend = null; softBackendName = null;
        sampledFrame = null; completedEnd = null;
        diagnostics.Retire(shared, "Shared soft binding cleanup failed");
        diagnostics.Retire(coupled, "Coupled soft binding cleanup failed");
        diagnostics.Retire(old, "Retired standalone soft cleanup failed");
    }
    private Matrix4x4[] SoftRigidWorlds(IReadOnlyList<Matrix4x4> boneWorlds)
    {
        if (sharedSoftRigidWorlds is not null) return sharedSoftRigidWorlds;
        if (physics is not null) return physics.GetBodyWorldTransforms();
        var adapted = PmxCharacterPhysicsAdapter.Convert(model).Definition;
        return adapted.Bodies.Select((body, index) => body.BoneIndex < 0 ? adapted.BodyRestWorldTransforms[index]
            : adapted.BodyBoneOffsets[index] * boneWorlds[body.BoneIndex]).ToArray();
    }
    private SceneVertex[] ApplySoftBodies(SceneVertex[] skinned, IReadOnlyList<Matrix4x4> boneWorlds, double? elapsed)
    {
        if (CoupledSoftBodies is { } coupled) return coupled.Apply(skinned);
        if (softBodies is null) return skinned;
        var rigidWorlds = SoftRigidWorlds(boneWorlds);
        if (elapsed.HasValue) return softBodies.Advance(elapsed.Value, skinned, rigidWorlds);
        softBodies.Reset(skinned, rigidWorlds); return softBodies.Apply(skinned);
    }
}
