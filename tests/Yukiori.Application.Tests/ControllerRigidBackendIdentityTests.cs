// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Formats;
using Yukiori.Physics;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class ControllerRigidBackendIdentityTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ActiveBackendAliasRejectsBeforeResetOrErrorPathDisposal(bool withSoft, bool invalidFrame)
    {
        using var controller = Controller(); var active = new ProbeRigid();
        controller.EnablePhysicsAt(active, 0);
        var soft = new ProbeSoft(); if (withSoft) controller.EnableSoftBodies(soft, 0);
        var before = controller.Advance(3, .1); int initializations = active.Initializations, softResets = soft.Resets;
        Assert.Throws<InvalidOperationException>(() => controller.EnablePhysicsAt(active, invalidFrame ? double.NaN : 3));
        Assert.Equal(initializations, active.Initializations); Assert.Equal(0, active.Disposals);
        Assert.Equal(softResets, soft.Resets); Assert.Equal(0, soft.Batches);
        Assert.Same(before.Surface, controller.CurrentSample.Surface);
        int steps = active.Steps; controller.Advance(4, 1d / 30); Assert.True(active.Steps > steps);
        controller.Dispose(); Assert.Equal(1, active.Disposals);
    }

    [Fact]
    public void FailedFreshCandidateRetainsIdentityThenDisableAllowsAnotherFreshOwner()
    {
        using var controller = Controller(); var active = new ProbeRigid(); controller.EnablePhysicsAt(active, 0);
        var failed = new ProbeRigid { FailInitialize = true };
        Assert.Throws<InvalidOperationException>(() => controller.EnablePhysicsAt(failed, 0));
        Assert.Equal(1, failed.Disposals); Assert.Equal(0, active.Disposals);
        int initializations = active.Initializations;
        Assert.Throws<InvalidOperationException>(() => controller.EnablePhysicsAt(active, 0));
        Assert.Equal(initializations, active.Initializations); Assert.Equal(0, active.Disposals);
        controller.DisablePhysics(); Assert.Equal(1, active.Disposals);
        var replacement = new ProbeRigid(); controller.EnablePhysicsAt(replacement, 0);
        controller.Advance(1, 1d / 30); Assert.True(replacement.Steps > 0);
        controller.Dispose(); Assert.Equal(1, replacement.Disposals); Assert.Equal(1, active.Disposals);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void FailedCandidateKeepsOriginalExceptionAndUncommittedTime(int failureCall)
    {
        using var controller = Controller();
        var active = new ProbeRigid();
        controller.EnablePhysicsAt(active, 0);
        var before = controller.Advance(0, 1d / 240);
        var failure = new InvalidOperationException("initialize");
        var cleanup = new IOException("cleanup");
        var candidate = new ProbeRigid { FailureCall = failureCall, Failure = failure, CleanupError = cleanup };

        var error = Assert.Throws<InvalidOperationException>(() => controller.EnablePhysicsAt(candidate, 0));
        Assert.Same(failure, error);
        Assert.Same(cleanup, error.Data["Physics.CleanupException"]);
        Assert.Equal(1, candidate.Disposals);
        Assert.Equal(0, active.Disposals);
        Assert.Same(before.Surface, controller.CurrentSample.Surface);
        controller.Advance(0, 1d / 240);
        Assert.Equal(1, active.Steps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SoftWriteFailureBlocksEvenZeroTimeUntilACompleteReset(bool withRigid)
    {
        using var controller = Controller();
        using var other = Controller();
        var rigid = new ProbeRigid();
        if (withRigid) controller.EnablePhysicsAt(rigid, 0);
        var soft = new ProbeSoft { Offset = 7 };
        controller.EnableSoftBodies(soft, 0);
        other.EnableSoftBodies(new ProbeSoft { Offset = 20 }, 0);
        var saved = controller.CurrentSample;
        var point = saved.Surface.Snapshot.GetVertex(4).Position;
        var bones = controller.BoneWorldMatrices;
        foreach (uint frame in new uint[] { 6, 12 })
        {
            soft.FailWrite = true;
            Assert.Throws<IOException>(() => controller.ResetPhysics(frame));
            Assert.True(controller.PhysicsFaulted);
            int samples = soft.Samples, steps = rigid.Steps;
            Assert.Throws<InvalidOperationException>(() => controller.Advance(0, 0));
            Assert.Throws<InvalidOperationException>(() => controller.Advance(12, 1d / 120));
            Assert.Equal(samples, soft.Samples);
            Assert.Equal(steps, rigid.Steps);
            Assert.Same(saved.Surface, controller.CurrentSample.Surface);
            Assert.Same(bones, controller.BoneWorldMatrices);
            Assert.Equal(point, controller.CurrentSample.Surface.Snapshot.GetVertex(4).Position);
            Assert.False(other.PhysicsFaulted);
            Assert.Equal(point.Z + 13, other.Advance(frame, 0).Surface.Snapshot.GetVertex(4).Position.Z);
        }

        soft.FailWrite = false;
        var reset = controller.SampleAt(0);
        Assert.False(controller.PhysicsFaulted);
        Assert.Equal(point, reset.Surface.Snapshot.GetVertex(4).Position);
        soft.FailWrite = true;
        Assert.Throws<IOException>(() => controller.Advance(1, 1d / 120));
        Assert.Throws<InvalidOperationException>(() => controller.Advance(1, 0));
        Assert.Same(reset.Surface, controller.CurrentSample.Surface);
        soft.FailWrite = false;
        controller.ResetPhysics(0);
        Assert.Equal(point.Z + 1, controller.Advance(1, 1d / 120).Surface.Snapshot.GetVertex(4).Position.Z);
        Assert.Equal(point, saved.Surface.Snapshot.GetVertex(4).Position);
    }

    [Fact]
    public void ReplacementAndDisableReportRetirementOnlyAfterDetachingTheOldOwner()
    {
        using var controller = Controller();
        var rigid = new ProbeRigid { CleanupError = new IOException("old rigid") };
        var old = new ProbeSoft { CleanupError = new IOException("old cloth") };
        var next = new ProbeSoft { Offset = 5, CleanupError = new IOException("new cloth") };
        controller.EnablePhysicsAt(rigid, 0);
        controller.EnableSoftBodies(old, 0);
        controller.EnableSoftBodies(next, 0);
        Assert.Contains("old cloth", Assert.Single(controller.CleanupDiagnostics));
        var position = controller.CurrentSample.Surface.Snapshot.GetVertex(4).Position;
        controller.DisablePhysics();
        Assert.Equal(position.Z + 1, controller.Advance(1, 1d / 120).Surface.Snapshot.GetVertex(4).Position.Z);
        Assert.DoesNotContain(controller.Diagnostics, s => s.Contains("bone-only motion preview", StringComparison.Ordinal));
        controller.DisableSoftBodies();
        Assert.False(controller.PhysicsEnabled);
        controller.Advance(1, 0);
        controller.Advance(2, 1d / 120);
        Assert.Equal(3, controller.CleanupDiagnostics.Count);
        Assert.All(controller.CleanupDiagnostics, note => Assert.Contains(note, controller.Diagnostics));
        controller.Dispose();
        Assert.Equal((1, 1, 1), (rigid.Disposals, old.Disposals, next.Disposals));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedSoftCandidateCannotReplaceTheCurrentOwnerOrMaskItsFailure(bool initialize)
    {
        using var controller = Controller();
        var old = new ProbeSoft();
        controller.EnableSoftBodies(old, 0);
        var saved = controller.CurrentSample;
        var failure = new IOException("candidate");
        var cleanup = new IOException("cleanup");
        var candidate = new ProbeSoft { InitializationError = initialize ? failure : null,
            SampleError = initialize ? null : failure, CleanupError = cleanup };
        var error = Assert.Throws<IOException>(() => controller.EnableSoftBodies(candidate, 0));
        Assert.Same(failure, error);
        Assert.Same(cleanup, error.Data["Physics.CleanupException"]);
        Assert.Same(saved.Surface, controller.CurrentSample.Surface);
        Assert.Equal((1, 0), (candidate.Disposals, old.Disposals));
        controller.Advance(1, 1d / 120);
        Assert.Equal(1, old.Steps);
    }

    [Fact]
    public void CloseAttemptsBothOwnersOnceAndKeepsTheFirstFailure()
    {
        var controller = Controller();
        var rigid = new ProbeRigid { CleanupError = new IOException("rigid") };
        var soft = new ProbeSoft { CleanupError = new IOException("cloth") };
        controller.EnablePhysicsAt(rigid, 0);
        controller.EnableSoftBodies(soft, 0);
        var error = Assert.Throws<IOException>(controller.Dispose);
        Assert.Same(rigid.CleanupError, error);
        Assert.Same(soft.CleanupError, error.Data["Physics.CleanupException"]);
        controller.Dispose();
        Assert.False(controller.PhysicsEnabled);
        Assert.Equal((1, 1), (rigid.Disposals, soft.Disposals));
        Assert.Throws<ObjectDisposedException>(() => controller.Advance(0, 0));
    }

    [Theory]
    [InlineData(false, "Disabled rigid backend cleanup failed: ")]
    [InlineData(true, "Retired coupled world cleanup failed: ")]
    public void CoupledRetirementReportsBothFailuresAfterCommit(bool replace, string prefix)
    {
        using var controller = Controller();
        var old = new CoupledProbe { CleanupError = new IOException("world") };
        controller.EnableCoupledPhysicsAt(old, 0);
        var binding = Assert.Single(old.Bindings);
        binding.CleanupError = new IOException("binding");
        var before = controller.CleanupDiagnostics;
        var next = replace ? new CoupledProbe() : null;

        if (next is null) controller.DisablePhysics();
        else controller.EnableCoupledPhysicsAt(next, 0);

        Assert.Equal(replace, controller.PhysicsEnabled);
        Assert.Equal(replace, controller.UsesCoupledSoftBodies);
        Assert.False(controller.PhysicsFaulted);
        controller.Advance(1, 1d / 120);
        if (next is not null) Assert.Equal(1, next.Steps);
        Assert.Empty(before);
        string[] expected = [prefix + "binding", prefix + "world"];
        Assert.Equal(expected, controller.CleanupDiagnostics);
        Assert.Equal(expected, controller.Diagnostics.Where(note => note.StartsWith(prefix, StringComparison.Ordinal)));
        controller.Dispose();
        Assert.Equal((1, 1), (binding.Disposals, old.Disposals));
        if (next is not null) Assert.Equal((1, 1), (Assert.Single(next.Bindings).Disposals, next.Disposals));
    }

    [Fact]
    public void RetirementReadsOnlyCleanupRecordsOnceInDisposalOrder()
    {
        using var controller = Controller();
        var first = new IOException("first");
        var nested = new IOException("nested");
        first.Data["vendor"] = new IOException("unrelated");
        first.Data["Physics.CleanupException"] = nested;
        nested.Data["Physics.CleanupException"] = first;
        var old = new CoupledProbe { CleanupError = new IOException("last") };
        controller.EnableCoupledPhysicsAt(old, 0);
        Assert.Single(old.Bindings).CleanupError = first;

        controller.DisablePhysics();

        const string prefix = "Disabled rigid backend cleanup failed: ";
        Assert.Equal(new[] { prefix + "first", prefix + "nested", prefix + "last" }, controller.CleanupDiagnostics);
    }

    [Fact]
    public void CoupledBindingHasOneOwnerAcrossFailureResetDisableAndClose()
    {
        using var controller = Controller();
        var bad = new CoupledProbe { FailBinding = true };
        Assert.Throws<IOException>(() => controller.EnableCoupledPhysicsAt(bad, 0));
        Assert.Equal(1, bad.Disposals);
        Assert.Equal(1, Assert.Single(bad.Bindings).Disposals);
        var owner = new CoupledProbe();
        controller.EnableCoupledPhysicsAt(owner, 0);
        controller.ResetPhysics(1);
        controller.DisableSoftBodies();
        controller.Advance(2, 1d / 120);
        controller.Dispose();
        Assert.Equal(2, owner.Bindings.Count);
        Assert.All(owner.Bindings, binding => Assert.Equal(1, binding.Disposals));
        Assert.Equal(1, owner.Disposals);
    }

    [Fact]
    public void StandalonePlaybackRequiresResetBeforeReadingNodesAfterAWriteFailure()
    {
        var model = PmxSoftBodyTests.MaterialFixture();
        var vertices = PmxOriginalStyleAdapter.FromRestPose(model).Scene.Snapshot.Vertices.ToArray();
        var backend = new ProbeSoft();
        using var playback = new PmxSoftBodyPlayback(model, backend);
        playback.Reset(vertices);
        backend.FailWrite = true;
        Assert.Throws<IOException>(() => playback.Reset(vertices));
        Assert.Throws<InvalidOperationException>(() => playback.Apply(vertices));
        Assert.Throws<InvalidOperationException>(() => playback.Advance(0, vertices));
        Assert.Equal(0, backend.Samples);
        backend.FailWrite = false;
        playback.Reset(vertices);
        Assert.Equal(vertices[4].Position, playback.Apply(vertices)[4].Position);
        Assert.Equal(vertices[4].Position.Z + 1, playback.Advance(1d / 120, vertices)[4].Position.Z);
    }

    [Fact]
    public void OneObjectCannotBeOwnedByTwoSolvers()
    {
        using var controller = Controller();
        var backend = new DualBackend();
        controller.EnablePhysicsAt(backend, 0);
        Assert.Throws<InvalidOperationException>(() => controller.EnableSoftBodies(backend, 0));
        controller.Advance(0, 1d / 120);
        Assert.Equal(1, backend.Steps);
        Assert.Equal(0, backend.Disposals);
        controller.Dispose();
        Assert.Equal(1, backend.Disposals);
    }

    private sealed class DualBackend : ProbeRigid, ISoftBodyBackend
    {
        public void Initialize(IReadOnlyList<SoftBodyDefinition> definitions, IReadOnlyList<PhysicsBodyDefinition> colliders) { }
        public void Reset(ReadOnlySpan<Vector3> targets, ReadOnlySpan<Matrix4x4> rigids) { }
        public void Step(float seconds, ReadOnlySpan<Vector3> targets, ReadOnlySpan<Matrix4x4> rigids) { }
        public IReadOnlyList<SoftBodySample> Sample() => [];
        public void SetGravity(Vector3 gravity) { }
    }

    private sealed class CoupledProbe : ProbeRigid, ICharacterSoftBodyProvider
    {
        public bool FailBinding;
        public readonly List<Binding> Bindings = [];
        public ICharacterSoftBodyBinding CreateSoftBodyBinding(IReadOnlyList<int> slots)
        {
            var binding = new Binding(FailBinding);
            Bindings.Add(binding);
            return binding;
        }
    }

    private sealed class Binding(bool fail) : ICharacterSoftBodyBinding
    {
        public int Disposals;
        public Exception? CleanupError;
        public IReadOnlyList<string> Diagnostics => [];
        public void Initialize(IReadOnlyList<SoftBodyDefinition> definitions, ReadOnlySpan<Vector3> positions)
        {
            if (fail) throw new IOException("binding");
        }
        public void SetTargets(ReadOnlySpan<Vector3> positions) { }
        public IReadOnlyList<SoftBodySample> Sample() => [];
        public void SetFrozen(bool frozen) { }
        public void Rebase(Matrix4x4 delta) { }
        public void Dispose() { Disposals++; if (CleanupError is not null) throw CleanupError; }
    }

    private static CharacterAnimationController Controller()
    {
        var source = PmxSoftBodyTests.MaterialFixture();
        var model = new PmxModel
        {
            Header = source.Header, Name = source.Name, EnglishName = source.EnglishName, Comment = source.Comment, EnglishComment = source.EnglishComment,
            Vertices = source.Vertices, Faces = source.Faces, Textures = source.Textures, Materials = source.Materials, Bones = source.Bones,
            Morphs = source.Morphs, DisplayFrames = source.DisplayFrames, Joints = source.Joints, SoftBodies = source.SoftBodies,
            RigidBodies = [new() { Name = "body", EnglishName = "", BoneIndex = 0, Group = 0, CollisionGroup = 0,
                Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(.1f), Translation = new(100), Rotation = Vector3.Zero, Mass = 1,
                TranslationDamping = 0, RotationDamping = 0, Repulsion = 0, Friction = 0, Operation = PmxRigidBodyOperation.Dynamic }]
        };
        return new(model, new() { BoneKeyframes = [new() { BoneName = "root" }, new() { BoneName = "root", Frame = 60 }] },
            PmxOriginalStyleAdapter.FromRestPose(model).Scene, PmxOriginalOutlineAdapter.FromRestPose(model));
    }

    private class ProbeRigid : ICharacterPhysicsBackend
    {
        private Matrix4x4[] worlds = [];
        public int Initializations, Disposals, Steps;
        public bool FailInitialize;
        public int FailureCall;
        public Exception? Failure, CleanupError;
        public string Name => "identity probe";
        public IReadOnlyList<string> Diagnostics => [];
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> transforms)
        {
            ObjectDisposedException.ThrowIf(Disposals != 0, this);
            Initializations++;
            if (Initializations == FailureCall) throw Failure!;
            if (FailInitialize) throw new InvalidOperationException("injected initialize");
            worlds = transforms.ToArray();
        }
        public void SetKinematicTarget(int index, Matrix4x4 world, float seconds) => worlds[index] = world;
        public Matrix4x4 GetBodyWorldTransform(int index) { ObjectDisposedException.ThrowIf(Disposals != 0, this); return worlds[index]; }
        public void Step(float seconds)
        { ObjectDisposedException.ThrowIf(Disposals != 0, this); Steps++; for (int i = 0; i < worlds.Length; i++) worlds[i].Translation += new Vector3(0, -seconds, 0); }
        public void Dispose() { Disposals++; if (CleanupError is not null) throw CleanupError; }
    }

    private sealed class ProbeSoft : ISoftBodyBackend, ISoftBodyRigidProxyUpdater
    {
        private int[] ids = []; private Vector3[] positions = [];
        public int Resets, Batches, Steps, Samples, Disposals;
        public float Offset;
        public bool FailWrite;
        public Exception? InitializationError, SampleError, CleanupError;
        public IReadOnlyList<string> Diagnostics => [];
        public void Initialize(IReadOnlyList<SoftBodyDefinition> definitions, IReadOnlyList<PhysicsBodyDefinition> colliders)
        {
            if (InitializationError is not null) throw InitializationError;
            ids = definitions.SelectMany(definition => definition.VertexIndices).Distinct().ToArray();
        }
        public void Reset(ReadOnlySpan<Vector3> targets, ReadOnlySpan<Matrix4x4> rigids)
        {
            Resets++;
            Steps = 0;
            positions = targets.ToArray();
            Write(Offset);
        }
        public void Step(float seconds, ReadOnlySpan<Vector3> targets, ReadOnlySpan<Matrix4x4> rigids)
        {
            Steps++;
            Write(1);
        }
        private void Write(float amount)
        {
            foreach (int id in ids) positions[id].Z += FailWrite ? 100 : amount;
            if (FailWrite) throw new IOException("after writing nodes");
        }
        public IReadOnlyList<SoftBodySample> Sample()
        {
            Samples++;
            if (SampleError is not null) throw SampleError;
            return [new(ids, ids.Select(id => positions[id]).ToArray(), new Vector3[ids.Length])];
        }
        public void UpdateRigidProxies(ReadOnlySpan<Matrix4x4> rigids) => Batches++;
        public void SetGravity(Vector3 gravity) { }
        public void Dispose() { Disposals++; if (CleanupError is not null) throw CleanupError; }
    }
}
