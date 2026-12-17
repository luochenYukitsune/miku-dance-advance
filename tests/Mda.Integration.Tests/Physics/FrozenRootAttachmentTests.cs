// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Physics.Runtime;
using Xunit;
using static Mda.Integration.Tests.RealtimeMotionBoundaryTests;

namespace Mda.Integration.Tests;

public sealed class FrozenRootAttachmentTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 0, null, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 0, 0f, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 0, .5f, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, -1, .5f, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, -1, .5f, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, 0, null, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, 0, 0f, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, 0, .5f, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, -1, .5f, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, -1, .5f, true)]
    public void ColliderAndVerticesFollowTheParentActuallyUsedAfterIk(
        ProjectPhysicsBackend backend, int subject, float? appendWeight, bool afterPhysics)
    {
        // An append from an IK link schedules a late ordinary-parent rebuild even at
        // zero weight. The effector is already at its goal, so IK itself adds no motion.
        var model = Collider([
            new() { Name = "root", EnglishName = "", ParentIndex = -1, Position = Vector3.Zero, DeformDepth = 0,
                Flags = (appendWeight.HasValue ? PmxBoneFlags.AppendTranslate : PmxBoneFlags.None)
                    | (afterPhysics ? PmxBoneFlags.DeformAfterPhysics : PmxBoneFlags.None),
                AppendBoneIndex = appendWeight.HasValue ? 1 : -1, AppendWeight = appendWeight.GetValueOrDefault() },
            Bone("source", Vector3.Zero), Bone("tip", Vector3.UnitX, 1),
            new() { Name = "goal", EnglishName = "", ParentIndex = -1, Position = Vector3.UnitX, DeformDepth = 0,
                Flags = PmxBoneFlags.Ik, IkTargetBoneIndex = 2, IkIterationCount = 1, IkLimit = MathF.PI,
                IkLinks = [new(1, false, Vector3.Zero, Vector3.Zero)] }
        ]);
        var parentModel = FreeBall();
        var neighbor = FreeBall(center: new(.4f, 2, 0));
        var layout = new SceneCompositionEditor();
        var parent = layout.Add("parent", "parent.pmx", ModelRole.Character, Rest(parentModel));
        var child = layout.Add("child", "child.pmx", ModelRole.Character, Rest(model));
        var other = layout.Add("other", "other.pmx", ModelRole.Character, Rest(neighbor));
        foreach (bool split in new[] { false, true })
        {
            var token = split ? Token : CancellationToken.None;
            var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
            using var scene = new SceneAnimationSession(layout.Objects,
                [new(parent.Id, parentModel, new Travel(0, 65, 65).Motion(false), PhysicsEnabled: false),
                 new(child.Id, model, new VmdMotion()), new(other.Id, neighbor, new Travel(0, 65, 0).Motion(false))],
                _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => world,
                outsideParents: [new(child.Id, subject, parent.Id, 0, Matrix4x4.Identity)], cancellationToken: token);
            Assert.Equal(new Vector3(0, 2, 0), world.GetBodyWorldTransform(0).Translation);
            if (split) scene.Advance(1d / 240, token);
            scene.Advance(split ? 1d / 240 : 1d / 120, token);
            Assert.Equal(.25f, scene.GetBoneWorldMatrices(parent.Id)[0].M41);
            float x = appendWeight.HasValue ? 0 : .25f;
            Assert.Equal(x, scene.GetBoneWorldMatrices(child.Id)[0].M41);
            Assert.Equal(x, scene.Frame.Surface.Snapshot.GetVertex(3).Position.X);
            Assert.Equal(new Vector3(x, 2, 0), world.GetBodyWorldTransform(0).Translation);

            // Only the ordinary attachment closes the gap from .4 to .15 (radii sum to .2).
            scene.Advance(3d / 120, token);
            Assert.Equal(4, scene.SharedPhysicsStepCount);
            Assert.Equal(1, scene.CurrentFrame);
            var body = world.GetBodyWorldTransform(1).Translation;
            var vertex = scene.Frame.Surface.Snapshot.GetVertex(6).Position;
            if (appendWeight.HasValue)
            {
                Assert.Equal(new Vector3(.4f, 2, 0), body);
                Assert.Equal(new Vector3(0, 4, 0), vertex);
            }
            else
            {
                Assert.True(body.X > .4f);
                Assert.True(vertex.X > 0);
            }
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, true)]
    public void PmmGroundSwitchPreservesTheRestSpaceCollider(ProjectPhysicsBackend backend, bool shared, bool detach)
    {
        foreach (bool nested in new[] { false, true })
        {
            // The ground frame is T(2) even with an ordinary parent at X=3.
            // Its displacement from the subject's model-space rest frame is zero.
            var root = Bone("root", new(2, 0, 0), nested ? 1 : -1);
            var model = Collider(nested ? [root, Bone("parent", new(3, 0, 0))] : [root]);
            var layout = new SceneCompositionEditor();
            var actor = layout.Add("child", "child.pmx", ModelRole.Character, Rest(model));
            var controls = ScenePmmControlState.Create(GroundTrack(model, detach), [new(actor.Id, 0, model)]);
            ObservedWorld world = null!;
            ObservedWorld Create() => world = new(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
            using var scene = new SceneAnimationSession(layout.Objects, [new(actor.Id, model, new VmdMotion())],
                _ => Create(), sharedPhysicsFactory: shared ? Create : null, pmmControls: controls, cancellationToken: Token);
            Assert.Equal(shared, scene.UsesSharedPhysicsWorld);
            Check(0, detach);
            scene.Advance(3d / 120, Token);
            Check(.75, detach);
            scene.Advance(1d / 120, Token);
            Check(1, !detach);
            scene.Advance(1d / 120, Token);
            Check(1.25, !detach);

            void Check(double frame, bool grounded)
            {
                Assert.Equal(frame, scene.CurrentFrame);
                Assert.Equal(grounded ? 1 : 0, controls.Sample(frame).GroundOutsideParents.Count);
                Assert.Equal(0, scene.Actors[0].LocalFrame);
                Assert.Equal(2f, scene.GetBoneWorldMatrices(actor.Id)[0].M41);
                Assert.Equal(Vector3.Zero, scene.Frame.Surface.Snapshot.GetVertex(0).Position);
                Assert.Equal(new Vector3(2, 2, 0), world.DynamicBodyPosition);
            }
        }
    }

    private static PmxBone Bone(string name, Vector3 position, int parent = -1) => new()
    {
        Name = name, EnglishName = "", Position = position, ParentIndex = parent, DeformDepth = 0, Flags = PmxBoneFlags.None
    };

    private static PmxModel Collider(PmxBone[] bones)
    {
        var source = BepuWorkflowFixture.Model();
        var model = new PmxModel
        {
            Header = source.Header, Name = "child", EnglishName = "", Comment = "", EnglishComment = "",
            Faces = source.Faces, Materials = source.Materials, Textures = [], DisplayFrames = [], SoftBodies = [], Joints = [],
            Bones = bones, Vertices = BallVertices(Vector3.Zero, 0), Morphs = [],
            RigidBodies = [Ball(-1, bones[0].Position + new Vector3(0, 2, 0), PmxRigidBodyOperation.Dynamic)]
        };
        return PmxReader.Read(new MemoryStream(PmxWriter.ToBytes(model)));
    }

    private static PmmDocument GroundTrack(PmxModel model, bool detach)
    {
        static PmmOutsideParent Slot(bool ground) => new(0, ground ? -2 : -1, -1);
        byte[] linear = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 4).SelectMany(curve => curve).ToArray();
        var document = new PmmDocument
        {
            AnsiCodePage = 932, PanelStates = new byte[7], OutputWidth = 640, OutputHeight = 480, CameraFov = 30,
            Camera = new() { InitialKeyframe = new() { Interpolation = new byte[24], Fov = 30, ParentModelIndex = -1, ParentBoneIndex = -1 } },
            Settings = new() { PhysicsSimulationMode = 1, EdgeColorRgb = [0, 0, 0], UnknownMatrix = new byte[64],
                SelectionTrailerFlag = 0, CameraLookAtModelIndex = -1, CameraLookAtBoneIndex = -1 },
            Models = [new()
            {
                Name = new(0, model.Name, []), Path = new(0, "child.pmx", []), Visible = true, LastFrame = 1,
                SelectedMorphIndices = [-1, -1, -1, -1], OutsideParentSubjectBoneIndices = [0],
                BoneNames = model.Bones.Select(b => new PmmString(0, b.Name, [])).ToArray(),
                InitialBoneKeyframes = model.Bones.Select((_, i) => new PmmBoneKeyframe
                    { ObjectIndex = i, Rotation = Quaternion.Identity, Interpolation = linear }).ToArray(),
                BoneStates = model.Bones.Select((_, i) => new PmmBoneState(i, Vector3.Zero, Quaternion.Identity, false, false, 0)).ToArray(),
                InitialModelKeyframe = new() { Visible = true, NextIndex = 1, OutsideParents = [Slot(detach)] },
                ModelKeyframes = [new() { RecordIndex = 1, ObjectIndex = 1, Frame = 1, Visible = true, OutsideParents = [Slot(!detach)] }],
                OutsideParentStates = [new(0, 0, int.MaxValue, Slot(!detach))]
            }],
            Gravity = new()
            {
                InitialKeyframe = new() { NextIndex = 1, Direction = -Vector3.UnitY, Acceleration = 0 },
                Keyframes = [new() { ObjectIndex = 1, Frame = 3, Direction = -Vector3.UnitY, Acceleration = 0 }]
            }
        };
        return PmmReader.Read(new MemoryStream(PmmWriter.ToBytes(document)), new() { AnsiCodePage = 932 });
    }
}
