using System.Numerics;
using System.Reflection;
using Xunit;

namespace Mmd.Modern.Application.Tests;

public sealed partial class SharedRigidPlaybackTests
{
    [Fact]
    public void DisposingAnOldPreparationTwiceCannotReleaseAnOverlappingSamplesActiveBeforePose()
    {
        var model = Model();
        var rest = SharedPhysicsFixture.Rest(model);
        using var controller = new CharacterAnimationController(model, Motion(), rest.Surface, rest.Outline!);
        var begin = typeof(CharacterAnimationController).GetMethod("BeginSharedPhysicsSample",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        using var first = Prepare(1);
        var released = Before(first);
        first.Dispose();

        using var second = Prepare(2);
        var active = Before(second);
        Assert.Same(released, active);
        var saved = active.ToArray();

        first.Dispose();
        using var overlapping = Prepare(3);
        Assert.NotSame(active, Before(overlapping));
        AssertBitsEqual(saved, active);

        IDisposable Prepare(double frame) => (IDisposable)begin.Invoke(controller, [frame, true, true, null, false, null])!;
        static Matrix4x4[] Before(IDisposable sample) =>
            (Matrix4x4[])sample.GetType().GetProperty("BeforePhysicsBoneWorlds")!.GetValue(sample)!;
    }
}
