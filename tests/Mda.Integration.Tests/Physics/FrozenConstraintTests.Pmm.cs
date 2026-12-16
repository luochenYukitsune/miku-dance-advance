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
using Yukiori.Physics.Runtime;
using Xunit;
using static Mda.Integration.Tests.RealtimeMotionBoundaryTests;

namespace Mda.Integration.Tests;

public sealed partial class FrozenConstraintTests
{
    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, false)]
    public void PmmUnboundBallFollowsOnlyTheAttachment(ProjectPhysicsBackend backend, bool shared, bool splitRoots)
    {
        var child = Model([Bone("pivot", 1), splitRoots ? Append(3) : Bone("root"), Bone("tip", 0, 1),
            Bone("aux"), Bone("end", 3, 1), Goal("auxGoal", 4, 1, [3]), Goal("goal", 2, 1, [0], 1, 8)], -1, 2);
        var parent = Model([Bone("root")], null, 0);
        var delta = new Vector3(-1, 1, 0);
        var plan = Import(ParentTrack(child, delta), child, parent);
        ICharacterPhysicsMutableBackend world = null!;
        using var playback = new PmmProjectPlayback(plan, new Dictionary<int, OriginalFrameScene>
            { [0] = Rest(child), [1] = Rest(parent) }, (_, _) => world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null), shared);
        foreach (bool ik in new[] { false, true })
        foreach (int parts in new[] { 1, 4, 8 })
        {
            playback.Seek(0, ik);
            var start = new Vector3(0, 2, 0);
            Near(start, world.GetBodyWorldTransform(0).Translation);
            for (int i = 1; i <= parts; i++)
            {
                playback.Advance((double)i / parts, 1d / (30 * parts), ik);
                // Half steps may refresh the skin, but cannot consume a collider displacement.
                float progress = (4 * i / parts) / 4f;
                Near(splitRoots ? start : start + progress * delta, world.GetBodyWorldTransform(0).Translation);
            }
            Near(splitRoots ? Vector3.Zero : delta, playback.GetBoneWorldTransform(0, 0).Translation);
            Near(Vector3.UnitY, playback.GetBoneWorldTransform(0, 6).Translation);
            Near(splitRoots && !ik ? Vector3.UnitX : Vector3.UnitY, playback.GetBoneWorldTransform(0, 2).Translation);
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    public void FirstModelSlotPreservesTheHeldLink(ProjectPhysicsBackend backend, bool shared)
    {
        foreach (bool ik in new[] { false, true })
        foreach (bool halves in new[] { false, true })
        {
            var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
            using var scene = Switching(HeldChain(0, 1), Vector3.UnitX, -1, ik, shared, world);
            if (halves) for (int i = 0; i < 4; i++) Tick(scene, true);
            else scene.Advance(1d / 30, Token);
            var bones = scene.GetBoneWorldMatrices(scene.Actors[1].ObjectId);
            float x = ik ? 1 : 0;
            Assert.Equal(0, bones[1].M41);
            Assert.Equal(x, bones[0].M41);
            Assert.Equal(x + 2, bones[3].M41);
            Assert.Equal(x, scene.Frame.Surface.Snapshot.GetVertex(3).Position.X);
            Assert.Equal(x, world.GetBodyWorldTransform(0).M41);
            scene.Advance(1d / 30, Token);
            Assert.Equal(0, world.GetBodyWorldTransform(0).M41);
            Assert.Equal(0, scene.Frame.Surface.Snapshot.GetVertex(3).Position.X);
        }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    public void FirstModelSlotReachesTheMovingGoal(ProjectPhysicsBackend? backend, bool shared)
    {
        foreach (bool ik in new[] { false, true })
        foreach (bool halves in new[] { false, true })
        {
            var world = backend is { } kind ? ProjectPhysicsRuntime.CreateRigid(kind, Vector3.Zero, null) : null;
            using var scene = Switching(SplitChain(true), new(-1, 1, 0), -1, ik, shared, world);
            if (halves) for (int i = 0; i < 4; i++) Tick(scene, true);
            else scene.Advance(1d / 30, Token);
            Check();
            scene.Seek(1, Token);
            Check();

            void Check()
            {
                var bones = scene.GetBoneWorldMatrices(scene.Actors[1].ObjectId);
                Near(Vector3.Zero, bones[1].Translation);
                Near(Vector3.UnitY, bones[6].Translation);
                Near(ik ? Vector3.UnitY : Vector3.UnitX, bones[2].Translation);
                Near(ik ? Vector3.UnitY : Vector3.UnitX, scene.Frame.Surface.Snapshot.GetVertex(4).Position);
            }
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, .4f)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, 3f)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, .4f)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, 3f)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, .4f)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, 3f)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, .4f)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, 3f)]
    public void SwitchedColliderUsesCompletedBonesAtEveryTick(ProjectPhysicsBackend backend, bool late, float other)
    {
        var child = Model([late ? Append(1, after: true) : Bone("root"), Bone("source"),
            Bone("tip", 1, 1), Goal("goal", 2, 1, [1])], 0, 0);
        foreach (bool split in new[] { false, true })
        {
            var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
            using var scene = Switching(child, new(.25f, 0, 0), 0, true, true, world, other);
            // Parent at frame 1, ground at 2, detached at 3. All three switches occur on solver ticks.
            for (int tick = split ? 1 : 4; tick <= 13; tick++)
            {
                scene.Advance(!split && tick == 4 ? 1d / 30 : 1d / 120, Token);
                float x = !late && tick is >= 4 and < 8 ? .25f : 0;
                Assert.Equal(x, world.GetBodyWorldTransform(0).M41);
                Assert.Equal(x, scene.Frame.Surface.Snapshot.GetVertex(3).Position.X);
                float neighbor = world.GetBodyWorldTransform(1).M41;
                float skin = scene.Frame.Surface.Snapshot.GetVertex(6).Position.X;
                if (late || other == 3 || tick < 4)
                {
                    Assert.Equal(other, neighbor);
                    Assert.Equal(0, skin);
                }
                else if (tick == 5)
                {
                    Assert.True(neighbor > other);
                    Assert.True(skin > 0);
                }
            }
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    public void SwitchedColliderKeepsTheLastSimulatedLocal(ProjectPhysicsBackend backend, bool shared)
    {
        var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
        var push = new VmdMotion { MorphKeyframes = [new() { MorphName = "push", Weight = 1 },
            new() { MorphName = "push", Frame = 1, Weight = 1 }] };
        using var scene = Switching(FreeBall(), Vector3.UnitX, 0, true, shared, world, childMotion: push);
        // The four unit impulses finish before any slot change. Ground and detach
        // remove the parent translation, never the integrated local displacement.
        for (int frame = 1; frame <= 4; frame++)
        {
            scene.Advance(1d / 30, Token);
            var offset = new Vector3(10f / 120 + (frame == 2 ? 1 : 0), 0, 0);
            Near(offset, scene.GetBoneWorldMatrices(scene.Actors[1].ObjectId)[0].Translation);
            Near(offset + new Vector3(0, 2, 0), world.GetBodyWorldTransform(0).Translation);
        }
    }

    private static SceneAnimationSession Switching(PmxModel child, Vector3 delta, int subject, bool ik,
        bool shared, ICharacterPhysicsMutableBackend? world, float? other = null, VmdMotion? childMotion = null, int? firstSlot = null)
    {
        var parent = FreeBall();
        var layout = new SceneCompositionEditor();
        var a = layout.Add("parent", "parent.pmx", ModelRole.Character, Rest(parent));
        var b = layout.Add("child", "child.pmx", ModelRole.Character, Rest(child));
        var controls = ScenePmmControlState.Create(ParentTrack(child, delta, subject, firstSlot ?? (childMotion is null ? 1 : 2)), [new(b.Id, 0, child), new(a.Id, 1, parent)]);
        var motion = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Translation = delta },
            new() { BoneName = "root", Translation = delta, Frame = 65 }] };
        var actors = new List<SceneActorMotion>
        {
            new(a.Id, parent, motion, PhysicsEnabled: false),
            new(b.Id, child, childMotion ?? new VmdMotion(), PhysicsEnabled: world is not null, IkEnabled: ik)
        };
        if (other is float x)
        {
            var neighbor = FreeBall(center: new(x, 2, 0));
            var c = layout.Add("neighbor", "neighbor.pmx", ModelRole.Character, Rest(neighbor));
            actors.Add(new(c.Id, neighbor, new Travel(0, 65, 0).Motion(false)));
        }
        return new(layout.Objects, actors, _ => world!, sharedPhysicsFactory: shared ? () => world! : null,
            pmmControls: controls, cancellationToken: Token);
    }

    private static PmmProjectImportPlan Import(PmmDocument document, PmxModel child, PmxModel? parent = null, PmxModel? root = null)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllBytes(Path.Combine(dir.FullName, "child.pmx"), PmxWriter.ToBytes(child));
            if (parent is not null) File.WriteAllBytes(Path.Combine(dir.FullName, "parent.pmx"), PmxWriter.ToBytes(parent));
            if (root is not null) File.WriteAllBytes(Path.Combine(dir.FullName, "root.pmx"), PmxWriter.ToBytes(root));
            var plan = PmmProjectImport.Prepare(document, Path.Combine(dir.FullName, "scene.pmm"), cancellationToken: Token);
            Assert.Equal(root is not null ? 3 : parent is null ? 1 : 2, plan.Models.Count);
            return plan;
        }
        finally { dir.Delete(recursive: true); }
    }

    private static PmmDocument ParentTrack(PmxModel child, Vector3 delta, int? switchedSubject = null, int first = 1)
    {
        var slot = new PmmOutsideParent(0, 1, 0);
        var detached = new PmmOutsideParent(0, -1, -1);
        PmmOutsideParent[] switches = switchedSubject switch
        {
            null => [],
            -1 => [slot, detached],
            _ => [slot, new(0, -2, -1), detached]
        };
        byte[] linear = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 4).SelectMany(curve => curve).ToArray();
        return ControlledProject(3, [new()
            {
                Name = new(0, "child", []), Path = new(0, "child.pmx", []), Visible = true,
                SelectedMorphIndices = [-1, -1, -1, -1], OutsideParentSubjectBoneIndices = [switchedSubject ?? -1],
                BoneNames = child.Bones.Select(b => new PmmString(0, b.Name, [])).ToArray(),
                InitialBoneKeyframes = child.Bones.Select((_, i) => new PmmBoneKeyframe
                    { ObjectIndex = i, Rotation = Quaternion.Identity, Interpolation = linear }).ToArray(),
                BoneStates = child.Bones.Select((_, i) => new PmmBoneState(i, Vector3.Zero, Quaternion.Identity, false, false, 0)).ToArray(),
                LastFrame = switches.Length + first - 1,
                InitialModelKeyframe = new() { Visible = true, NextIndex = switches.Length == 0 ? 0 : 1,
                    OutsideParents = [switches.Length == 0 ? slot : detached] },
                ModelKeyframes = switches.Select((value, i) => new PmmModelKeyframe
                {
                    RecordIndex = i + 1, ObjectIndex = i + 1, PreviousIndex = i, NextIndex = i + 1 == switches.Length ? 0 : i + 2,
                    Frame = i + first, Visible = true, OutsideParents = [value]
                }).ToArray(),
                OutsideParentStates = [new(0, 0, int.MaxValue, slot)]
            }, new()
            {
                Index = 1, TransformOrderIndex = 1, DrawOrderIndex = 1, LastFrame = 1, Visible = true,
                Name = new(0, "parent", []), Path = new(0, "parent.pmx", []), SelectedMorphIndices = [-1, -1, -1, -1],
                BoneNames = [new(0, "root", [])], BoneStates = [new(0, Vector3.Zero, Quaternion.Identity, false, false, 0)],
                InitialBoneKeyframes = [new() { NextIndex = 1, Rotation = Quaternion.Identity, Interpolation = linear }],
                BoneKeyframes = [new() { RecordIndex = 1, ObjectIndex = 1, Frame = 1, Translation = delta,
                    Rotation = Quaternion.Identity, Interpolation = linear }], InitialModelKeyframe = new() { Visible = true }
            }]);
    }

    private static PmmDocument ControlledProject(int gravityEnd, PmmModel[] models)
    {
        var document = new PmmDocument
        {
            AnsiCodePage = 932, PanelStates = new byte[7], OutputWidth = 640, OutputHeight = 480, CameraFov = 30,
            Camera = new() { Position = new(0, 0, -10), Perspective = true, InitialKeyframe = new()
                { Distance = -10, Perspective = true, Interpolation = new byte[24], Fov = 30, ParentModelIndex = -1, ParentBoneIndex = -1 } },
            Settings = new() { PhysicsSimulationMode = 1, EdgeColorRgb = [0, 0, 0], UnknownMatrix = new byte[64],
                SelectionTrailerFlag = 0, CameraLookAtModelIndex = -1, CameraLookAtBoneIndex = -1 },
            Models = models,
            Light = new() { Color = Vector3.One, Direction = -Vector3.UnitY, InitialKeyframe = new() { Color = Vector3.One, Direction = -Vector3.UnitY } },
            Gravity = new() { InitialKeyframe = new() { NextIndex = 1, Direction = -Vector3.UnitY, Acceleration = 0 },
                Keyframes = [new() { ObjectIndex = 1, Frame = gravityEnd, Direction = -Vector3.UnitY, Acceleration = 0 }] }
        };
        return PmmReader.Read(new MemoryStream(PmmWriter.ToBytes(document)), new() { AnsiCodePage = 932 });
    }
}
