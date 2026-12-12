using System.Numerics;
using Mmd.Modern.Core;
using Mmd.Modern.Formats;
using Xunit;

namespace Mmd.Modern.Application.Tests;

public sealed class HeadlessCharacterSamplingTests
{
    [Fact]
    public void SampleAtCombinesFractionalBoneAndMorphTimeAcrossRepeatsAndSeeks()
    {
        using var controller = CreateController();

        foreach (float frame in new[] { 0f, 1.5f, 1.5f, 4f, .5f, 0f })
        {
            var sample = controller.SampleAt(frame);
            AssertPose(frame, controller.BoneWorldMatrices, sample);
        }
    }

    [Fact]
    public void PublishedPosesSurviveResamplingAndControllerDisposal()
    {
        using var controller = CreateController();
        var earlier = controller.SampleAt(1.5);
        var earlierBones = controller.BoneWorldMatrices;

        Assert.Throws<ArgumentOutOfRangeException>(() => controller.SampleAt(double.NaN));
        AssertPose(1.5f, controller.BoneWorldMatrices, earlier);

        var latest = controller.SampleAt(4);
        var latestBones = controller.BoneWorldMatrices;
        AssertPose(1.5f, earlierBones, earlier);

        controller.Dispose();
        Assert.Throws<ObjectDisposedException>(() => controller.SampleAt(4));
        AssertPose(1.5f, earlierBones, earlier);
        AssertPose(4, latestBones, latest);
    }

    private static void AssertPose(float frame, IReadOnlyList<Matrix4x4> bones,
        (OriginalStyleScene Surface, OriginalOutlineData Outline) sample)
    {
        // A 120-degree turn about (1, 1, 1) maps (x, y, z) to (z, x, y).
        float x = 1 + 2 * frame;
        Assert.Equal(new Matrix4x4(
            0, 1, 0, 0,
            0, 0, 1, 0,
            1, 0, 0, 0,
            x, -frame, 0, 1), Assert.Single(bones));

        // Rest vertex i is (i, 0, 0). Only vertex 1 moves by 4 * (frame / 4) along Y before skinning.
        Assert.Equal(3, sample.Surface.Snapshot.VertexCount);
        Assert.Equal(3, sample.Outline.VertexCount);
        var vertices = sample.Surface.Snapshot.Vertices;
        for (int i = 0; i < vertices.Length; i++)
        {
            var position = new Vector3(x, i - frame, i == 1 ? frame : 0);
            Assert.Equal(new SceneVertex(position, Vector3.UnitX, Vector2.Zero), vertices[i]);
            Assert.Equal(position, sample.Outline.Vertices[i].Position);
            Assert.Equal(Vector3.UnitX, sample.Outline.Vertices[i].Normal);
        }
    }

    private static CharacterAnimationController CreateController()
    {
        var model = MaterialMorphAdapterTests.Model([
            new() { Name = "lift", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Position,
                PositionOffsets = [new(1, new(0, 4, 0))] }
        ], rig: true);
        var rest = MaterialMorphAdapterTests.Baseline(model);
        var rotation = new Quaternion(.5f, .5f, .5f, .5f);
        var motion = new VmdMotion
        {
            BoneKeyframes = [
                new() { BoneName = "root", Translation = Vector3.UnitX, Rotation = rotation },
                new() { BoneName = "root", Frame = 4, Translation = new(9, -4, 0), Rotation = rotation }
            ],
            MorphKeyframes = [
                new() { MorphName = "lift" },
                new() { MorphName = "lift", Frame = 4, Weight = 1 }
            ]
        };
        return new(model, motion, rest.Surface, rest.Outline);
    }
}
