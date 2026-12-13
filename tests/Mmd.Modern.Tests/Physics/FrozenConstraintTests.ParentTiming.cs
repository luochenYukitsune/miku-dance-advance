using System.Numerics;
using Mmd.Modern.Application;
using Mmd.Modern.Core;
using Mmd.Modern.Formats;
using Mmd.Modern.Physics;
using Mmd.Modern.Physics.Runtime;
using Xunit;
using static Mmd.Modern.Tests.RealtimeMotionBoundaryTests;

namespace Mmd.Modern.Tests;

public sealed partial class FrozenConstraintTests
{
    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    public void SceneParentAtLeafEnd(ProjectPhysicsBackend backend, bool post)
    {
        foreach (bool parentFirst in new[] { true, false })
        foreach (bool reverse in new[] { false, true })
        foreach (bool drop in new[] { false, true })
        {
            var (leaf, parent, root) = ChainModels();
            var layout = new SceneCompositionEditor();
            var r = layout.Add("root", "root.pmx", ModelRole.Character, Rest(root));
            var first = reverse ? parent : leaf;
            var second = reverse ? leaf : parent;
            var a = layout.Add("a", "a.pmx", ModelRole.Character, Rest(first));
            var b = layout.Add("b", "b.pmx", ModelRole.Character, Rest(second));
            var p = reverse ? a : b;
            var l = reverse ? b : a;
            var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
            using var scene = new SceneAnimationSession(layout.Objects,
                [new(r.Id, root, new Travel(0, 65, 65).Motion(false), PhysicsEnabled: false),
                 new(l.Id, leaf, new Travel(0, parentFirst ? 4u : 3u, 0).Motion(false)),
                 new(p.Id, parent, new Travel(0, parentFirst ? 3u : 4u, 0).Motion(false))],
                _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => world,
                outsideParents: [new(l.Id, 0, p.Id, post ? 1 : 0, Matrix4x4.Identity),
                    new(p.Id, 0, r.Id, 0, Matrix4x4.Identity)], cancellationToken: Token);
            CheckChain(parentFirst, post, drop, (_, seconds) => scene.Advance(seconds, Token),
                () => scene.GetBoneWorldMatrices(p.Id)[0], () => scene.GetBoneWorldMatrices(l.Id)[0],
                () => scene.Frame.Surface.Snapshot.GetVertex(reverse ? 6 : 3).Position.X, world);
            Assert.Equal(drop ? 11 : 17, scene.SharedPhysicsStepCount);
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    public void PmmParentAtLeafEnd(ProjectPhysicsBackend backend, bool post)
    {
        foreach (bool parentFirst in new[] { true, false })
        foreach (bool drop in new[] { false, true })
        foreach (bool shared in new[] { true, false })
        {
            var (leaf, parent, root) = ChainModels();
            var plan = Import(ControlledProject(65, [
                ChainTrack(0, "child", leaf, parentFirst ? 4 : 3, new(0, 1, post ? 1 : 0)),
                ChainTrack(1, "parent", parent, parentFirst ? 3 : 4, new(0, 2, 0)),
                ChainTrack(2, "root", root, 65, null)]), leaf, parent, root);
            var worlds = new List<ICharacterPhysicsMutableBackend>();
            using var playback = new PmmProjectPlayback(plan, new Dictionary<int, OriginalFrameScene>
                { [0] = Rest(leaf), [1] = Rest(parent), [2] = Rest(root) }, (_, _) =>
                {
                    var rigid = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
                    worlds.Add(rigid);
                    return rigid;
                }, shared);
            playback.Seek(0);
            var world = shared ? Assert.Single(worlds) : worlds.Single(w => w.GetBodyWorldTransform(0).M42 == 6);
            CheckChain(parentFirst, post, drop, (frame, seconds) => playback.Advance(frame, seconds),
                () => playback.GetBoneWorldTransform(1, 0), () => playback.GetBoneWorldTransform(0, 0),
                () => playback.Frame.Surface.Snapshot.GetVertex(0).Position.X, world);
            Assert.Equal(shared ? 1 : 2, playback.PhysicsLastStepCount);
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void ActiveLateParentKeepsItsSolvedHistoryAcrossPreview(ProjectPhysicsBackend backend)
    {
        var parent = Model([Bone("root"), Bone("late", 0, after: true)], 0, 0, operation: PmxRigidBodyOperation.Static);
        var leaf = Model([Bone("root")], 0, 0, center: new(0, 6, 0));
        var layout = new SceneCompositionEditor();
        var p = layout.Add("parent", "p.pmx", ModelRole.Character, Rest(parent));
        var l = layout.Add("leaf", "l.pmx", ModelRole.Character, Rest(leaf));
        var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
        using var scene = new SceneAnimationSession(layout.Objects,
            [new(p.Id, parent, new Travel(0, 65, 65).Motion(false)), new(l.Id, leaf, new VmdMotion())],
            _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => world,
            outsideParents: [new(l.Id, 0, p.Id, 1, Matrix4x4.Identity)], cancellationToken: Token);
        scene.Seek(1, Token);
        Check(1, 1);
        scene.Advance(1d / 120, Token);
        Check(1.25f, 1);
        scene.Advance(1d / 240, Token);
        Check(1.375f, 1);
        scene.Advance(1d / 240, Token);
        Check(1.5f, 1.25f);

        void Check(float display, float previousSolve)
        {
            Assert.Equal(display, scene.GetBoneWorldMatrices(p.Id)[1].M41, 5);
            Assert.Equal(display, scene.GetBoneWorldMatrices(l.Id)[0].M41, 5);
            Assert.Equal(display, scene.Frame.Surface.Snapshot.GetVertex(3).Position.X, 5);
            Assert.Equal(previousSolve, world.GetBodyWorldTransform(1).M41, 5);
        }
    }

    private static (PmxModel Leaf, PmxModel Parent, PmxModel Root) ChainModels() =>
        (Model([Bone("root")], 0, 0, center: new(0, 6, 0)),
         Model([Bone("root"), Bone("after", 0, after: true)], 0, 0),
         Model([Bone("root")], null, 0));

    private static void CheckChain(bool parentFirst, bool post, bool drop, Action<double, double> advance,
        Func<Matrix4x4> parent, Func<Matrix4x4> leaf, Func<float> vertex, ICharacterPhysicsMutableBackend world)
    {
        // The root travels one unit per frame. At frame 3 an active parent supplies
        // authored X=3 before physics and solved X=0 afterwards. A stopped parent
        // at frame 4 has already moved one unit from its end in either phase.
        int parentEnd = parentFirst ? 3 : 4;
        int anchor = parentFirst ? 1 : post ? 0 : 3;
        int body = world.GetBodyWorldTransform(0).M42 == 6 ? 0 : 1;
        if (!drop) advance(2, 2d / 30);
        advance(4, (drop ? 4d : 2d) / 30);
        var solved = world.GetBodyWorldTransform(body);
        advance(4.125, 1d / 240);
        Assert.Equal(solved, world.GetBodyWorldTransform(body));
        Check(4.125f);
        advance(4.25, 1d / 240);
        Check(4.25f);
        Assert.Equal(4.25f - parentEnd - anchor, world.GetBodyWorldTransform(body).M41, 5);

        void Check(float frame)
        {
            Assert.Equal(frame - parentEnd, parent().M41, 5);
            Assert.Equal(frame - parentEnd - anchor, leaf().M41, 5);
            Assert.Equal(frame - parentEnd - anchor, vertex(), 5);
        }
    }

    private static PmmModel ChainTrack(byte id, string name, PmxModel model, int end, PmmOutsideParent? slot)
    {
        byte[] linear = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 4).SelectMany(curve => curve).ToArray();
        return new()
        {
            Index = id, TransformOrderIndex = id, DrawOrderIndex = id, LastFrame = end, Visible = true,
            Name = new(0, name, []), Path = new(0, name + ".pmx", []), SelectedMorphIndices = [-1, -1, -1, -1],
            BoneNames = model.Bones.Select(b => new PmmString(0, b.Name, [])).ToArray(),
            BoneStates = model.Bones.Select((_, i) => new PmmBoneState(i, Vector3.Zero, Quaternion.Identity, false, false, 0)).ToArray(),
            InitialBoneKeyframes = model.Bones.Select((_, i) => new PmmBoneKeyframe { ObjectIndex = i,
                NextIndex = i == 0 ? model.Bones.Count : 0, Rotation = Quaternion.Identity, Interpolation = linear }).ToArray(),
            BoneKeyframes = [new() { RecordIndex = 1, ObjectIndex = model.Bones.Count, Frame = end,
                Translation = slot is null ? end * Vector3.UnitX : Vector3.Zero, Rotation = Quaternion.Identity, Interpolation = linear }],
            OutsideParentSubjectBoneIndices = slot is null ? [] : [0],
            InitialModelKeyframe = new() { Visible = true, OutsideParents = slot is null ? [] : [slot] },
            OutsideParentStates = slot is null ? [] : [new(0, 0, int.MaxValue, slot)]
        };
    }
}
