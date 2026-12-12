using System.Numerics;
using Mmd.Modern.Application;
using Mmd.Modern.Formats;
using Mmd.Modern.Physics.Runtime;
using Xunit;
using static Mmd.Modern.Tests.RealtimeMotionBoundaryTests;

namespace Mmd.Modern.Tests;

public sealed class RealtimePmmGravityTests
{
    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    public void DisplayBeforeTheNoiseKeyPreservesTheLastPhysicalGravity(ProjectPhysicsBackend backend, bool shared)
    {
        // Noise starts at frame 1 and holds the previous acceleration until its first half-second update.
        // A genuinely early tick still interpolates the linear track before the switch.
        Check(.75, -17.5f);
        Check(.75 - .00001, -19.9999f);
        Check(.625, -18.75f);
        Check(Math.BitDecrement(.75), -17.5f);

        void Check(double start, float gravity)
            => AssertFall(backend, shared, start, [gravity, gravity], [1d / 120, 1d / 120]);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    public void SubstepDisplaysDoNotAdvanceTheNoiseTrack(ProjectPhysicsBackend backend, bool shared)
    {
        // Ten 300 Hz updates cross four physical ticks but leave the display one ULP before frame 1.
        AssertFall(backend, shared, 0, [-12.5f, -15, -17.5f, -17.5f, -17.5f],
            [.. Enumerable.Repeat(1d / 300, 10), 1d / 120]);
    }

    private static void AssertFall(ProjectPhysicsBackend backend, bool shared, double start, float[] gravity, double[] split)
    {
        var token = TestContext.Current.CancellationToken;
        var model = FreeBall();
        var layout = new SceneCompositionEditor();
        var actor = layout.Add(model.Name, "free.pmx", ModelRole.Character, Rest(model));
        var controls = ScenePmmControlState.Create(GravityTrack(), [new(actor.Id, 0, model)]);
        var motion = PmmMotionAdapter.Convert(controls.ExportDocument().Models[0], model);
        // In undamped free fall, each acceleration contributes to every remaining step including its own.
        double displacement = gravity.Select((g, i) => (double)g * (gravity.Length - i)).Sum() / (120 * 120);
        Assert.Equal(Play([gravity.Length / 120d]), Play(split));

        (float Body, float Vertex) Play(double[] updates)
        {
            ObservedWorld world = null!;
            ObservedWorld Create() => world = new(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
            using var scene = new SceneAnimationSession(layout.Objects, [new(actor.Id, model, motion)], _ => Create(),
                sharedPhysicsFactory: shared ? Create : null, initialFrame: start, pmmControls: controls,
                cancellationToken: token) { ContinueAfterMotionEnd = true };
            Assert.Equal(shared, scene.UsesSharedPhysicsWorld);
            double display = start;
            foreach (double seconds in updates)
            {
                scene.Advance(seconds, token);
                display += seconds * 30;
                Assert.Equal(display, scene.CurrentFrame);
            }
            Assert.Equal(gravity.Select(g => new Vector3(0, g, 0)), world.GravitySteps);
            float body = world.GetBodyWorldTransform(0).M42;
            float vertex = scene.Frame.Surface.Snapshot.GetVertex(0).Position.Y;
            Assert.InRange(Math.Abs(body - model.RigidBodies[0].Translation.Y - displacement), 0, 1e-6);
            Assert.InRange(Math.Abs(vertex - model.Vertices[0].Position.Y - displacement), 0, 1e-6);
            return (body, vertex);
        }
    }

    private static PmmDocument GravityTrack()
    {
        byte[] linear = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 4).SelectMany(curve => curve).ToArray();
        return new()
        {
            AnsiCodePage = 932, PanelStates = new byte[7], OutputWidth = 640, OutputHeight = 480, CameraFov = 30,
            Camera = new() { InitialKeyframe = new() { Interpolation = new byte[24], Fov = 30, ParentModelIndex = -1, ParentBoneIndex = -1 } },
            Settings = new() { PhysicsSimulationMode = 1, EdgeColorRgb = [0, 0, 0], UnknownMatrix = new byte[64],
                SelectionTrailerFlag = 0, CameraLookAtModelIndex = -1, CameraLookAtBoneIndex = -1 },
            Models = [new()
            {
                Name = new(0, "free", []), Path = new(0, "free.pmx", []), BoneNames = [new(0, "root", [])],
                SelectedMorphIndices = [-1, -1, -1, -1], Visible = true, LastFrame = 60,
                InitialBoneKeyframes = [new() { NextIndex = 1, Rotation = Quaternion.Identity, Interpolation = linear }],
                BoneKeyframes = [new() { ObjectIndex = 1, Frame = 60, Rotation = Quaternion.Identity, Interpolation = linear }],
                InitialModelKeyframe = new() { Visible = true },
                BoneStates = [new(0, Vector3.Zero, Quaternion.Identity, false, false, 0)]
            }],
            Gravity = new()
            {
                InitialKeyframe = new() { NextIndex = 1, Acceleration = 1, Direction = -Vector3.UnitY },
                Keyframes = [new() { ObjectIndex = 1, Frame = 1, Acceleration = 2, Direction = -Vector3.UnitY, NoiseEnabled = true, Noise = 2 }]
            }
        };
    }
}
