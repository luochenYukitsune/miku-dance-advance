// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text;
using Xunit;
using Yukiori.Formats.Gltf;
using Yukiori.Formats.Interchange;

namespace Yukiori.Formats.Tests;

public sealed class GltfMotionRetargeterTests
{
    private static GltfMotionConversionResult ConvertClip(byte[] bytes, IReadOnlyList<SkeletonBoneEntry>? target = null)
    {
        // Both node frames have a world +90 degree Z rest rotation. The anatomical
        // bind axes agree with the target, whose local frames are world-aligned.
        var frame = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2);
        var source = SkeletonBindPose.CreateCustom([
            new(HumanoidBoneId.Hips, null, Quaternion.Identity, frame),
            new(HumanoidBoneId.Spine, HumanoidBoneId.Hips, Quaternion.Identity, frame)]);
        return GltfMotionRetargeter.ConvertToVmd(bytes, 0,
            target ?? [new(4, "Root", "lower body"), new(7, "Torso", "upper body")],
            source, SkeletonBindPose.CreateTPose(), 1, 10);
    }

    [Theory]
    [InlineData("", false, false)]
    [InlineData("", true, true)]
    [InlineData("VRMC_vrm", true, false)]
    [InlineData("VRM", true, true)]
    public void IndependentVmdLayoutResolvesRestFramesAxesAndTiming(string extension, bool glb, bool negate)
    {
        var input = Fixture(extension, negate);
        if (glb)
        {
            var doc = GltfReader.Read(input);
            input = GltfWriter.ToGlbBytes(doc with { Buffers = [doc.Buffers[0] with { Uri = null }] });
            Assert.Equal("glTF"u8.ToArray(), input[..4]);
            Assert.Equal("BIN\0"u8.ToArray(), input[^124..^120]);
        }
        var result = ConvertClip(input);
        Assert.False(result.Diagnostics.RequiresPreWriteNotice);
        byte[] bytes = VmdWriter.ToBytes(result.Motion);
        using var reader = new BinaryReader(new MemoryStream(bytes));
        Assert.Equal("Vocaloid Motion Data 0002", Encoding.ASCII.GetString(reader.ReadBytes(30)).TrimEnd('\0'));
        reader.ReadBytes(20);
        Assert.Equal(5u, reader.ReadUInt32());
        var keys = new Dictionary<(string, uint), (Vector3 Position, Quaternion Rotation)>();
        for (int i = 0; i < 5; i++)
        {
            var name = Encoding.ASCII.GetString(reader.ReadBytes(15)).TrimEnd('\0');
            uint frame = reader.ReadUInt32();
            var position = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var rotation = new Quaternion(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            keys.Add((name, frame), (position, rotation));
            reader.ReadBytes(64);
        }
        Assert.Equal(new byte[20], reader.ReadBytes(20));
        Assert.Equal(bytes.Length, reader.BaseStream.Position);

        bool legacy = extension == "VRM";
        var root = keys[("Root", 30)];
        var spine = keys[("Torso", 30)];
        Near(Vector3.Zero, keys[("Root", 0)].Position);
        Near(Vector3.UnitX, Vector3.Transform(Vector3.UnitX, keys[("Root", 0)].Rotation));
        Near(legacy ? new(-1, 2, 3) : new(1, 2, -3), root.Position);
        Near(Vector3.UnitZ, Vector3.Transform(Vector3.UnitX, spine.Rotation));
        Near(legacy ? -Vector3.UnitY : Vector3.UnitY, Vector3.Transform(Vector3.UnitX, root.Rotation));
        var middle = keys[("Root", 15)];
        Near(Vector3.UnitY, middle.Position);
        Near(new(0.70710678f, legacy ? -0.70710678f : 0.70710678f, 0), Vector3.Transform(Vector3.UnitX, middle.Rotation));

        // Root at y=10, two units to spine, one unit along its X. Child then parent.
        Vector3 tip = new Vector3(0, 10, 0) + root.Position + Vector3.Transform(
            new Vector3(0, 2, 0) + Vector3.Transform(Vector3.UnitX, spine.Rotation), root.Rotation);
        Near(legacy ? new(1, 12, 4) : new(-1, 12, -2), tip);
    }

    [Fact]
    public void UnsupportedChannelHasARecoverablePreWriteLoss()
    {
        byte[] source = Fixture(path: "scale");
        byte[] original = source.ToArray();
        var result = ConvertClip(source);
        Assert.True(result.Diagnostics.RequiresPreWriteNotice);
        var loss = Assert.Single(result.Diagnostics.GetByFidelity(ConversionFidelity.Lost));
        Assert.Equal("Channels[0].scale", loss.Target);
        Assert.True(loss.RecoverableFromSourceMetadata);
        Assert.All(result.Motion.BoneKeyframes, k => Assert.Equal(Vector3.Zero, k.Translation));
        Assert.Equal(original, source);
        Array.Clear(source);
        var payload = Assert.Single(result.Diagnostics.SourceMetadata!.ProprietaryExtensions);
        Assert.Equal(GltfMotionRetargeter.SourcePayloadId, payload.ExtensionId);
        Assert.Equal(original, payload.ToByteArray());
        Assert.Equal("scale", GltfReader.Read(payload.ToByteArray()).Animations[0].Channels[0].Target.Path);
    }

    [Fact]
    public void OffGridKeysWarnAndCollisionsAbortWithoutMutatingSource()
    {
        var shifted = ConvertClip(Fixture(middle: 0.51f));
        Assert.Equal(1, Assert.Single(shifted.Diagnostics.GetByFidelity(ConversionFidelity.Approximated)).AffectedCount);
        byte[] collision = Fixture(middle: 0.01f);
        var original = collision.ToArray();
        Assert.Throws<InvalidDataException>(() => ConvertClip(collision));
        Assert.Equal(original, collision);
    }

    [Fact]
    public void MissingTargetIsReportedWithoutRedirectingItsRotation()
    {
        var result = ConvertClip(Fixture(), [new(4, "Root", "lower body")]);
        Assert.Equal("Channels[2].rotation", Assert.Single(result.Diagnostics.GetByFidelity(ConversionFidelity.Lost)).Target);
        Assert.Equal(3, result.Motion.BoneKeyframes.Count);
        Assert.All(result.Motion.BoneKeyframes, k => Assert.Equal("Root", k.BoneName));
    }

    [Fact]
    public void DuplicatePrimaryNamesCannotMergeTwoDistinctBindings()
    {
        Assert.Throws<InvalidDataException>(() => ConvertClip(Fixture(),
            [new(0, "Joint", "lower body"), new(1, "Joint", "upper body")]));
    }

    [Theory]
    [InlineData(0.5f, 0f, false)]
    [InlineData(0f, 0.5f, false)]
    [InlineData(0.5f, 0f, true)]
    [InlineData(0f, 0.5f, true)]
    public void LateKeysHoldTheirFirstValueFromFrameZero(float moveStart, float turnStart, bool sameBone)
    {
        var result = Transfer(StaggeredClip(moveStart, turnStart, sameBone));
        Assert.False(result.Diagnostics.RequiresPreWriteNotice);
        var motion = VmdReader.Read(new MemoryStream(VmdWriter.ToBytes(result.Motion)));
        var root = motion.BoneKeyframes.Where(k => k.BoneName == "Root").ToArray();
        var turn = motion.BoneKeyframes.Where(k => k.BoneName == (sameBone ? "Root" : "Torso")).ToArray();
        uint[] early = [0, 30], late = [0, 15, 30];
        Assert.Equal(sameBone || moveStart > 0 ? late : early, root.Select(k => k.Frame));
        Assert.Equal(sameBone || turnStart > 0 ? late : early, turn.Select(k => k.Frame));
        Near(new(2, 0, 0), root[0].Translation);
        Near(new(6, 0, 0), root[^1].Translation);
        Near(Vector3.UnitY, Vector3.Transform(Vector3.UnitX, turn[0].Rotation));
        Near(-Vector3.UnitX, Vector3.Transform(Vector3.UnitX, turn[^1].Rotation));
        if (moveStart > 0 || sameBone)
            Near(new(moveStart > 0 ? 2 : 4, 0, 0), root[1].Translation);
        if (turnStart > 0 || sameBone)
            Near(turnStart > 0 ? Vector3.UnitY : new(-0.70710678f, 0.70710678f, 0),
                Vector3.Transform(Vector3.UnitX, turn[1].Rotation));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsNonUniformScaleOnParentOrUnmappedAncestor(bool indirect)
    {
        var clip = StaggeredClip();
        var parent = new GltfNode { Name = "hips", Children = [1], Scale = [2, 1, 1] };
        var child = clip.Nodes[1];
        // At the 135 degree midpoint, scale (2,1,1) gives basis vectors with dot product +1.5.
        if (indirect)
            clip = clip with { Nodes = [clip.Nodes[0], child, new GltfNode
            {
                Children = [0], Matrix = [2, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]
            }] };
        else
            clip = clip with { Nodes = [parent, child] };
        var animation = clip.Animations[0];
        clip = clip with { Animations = [animation with { Channels = [animation.Channels[1]] }] };
        var error = Assert.Throws<InvalidDataException>(() => Transfer(clip));
        Assert.Contains(indirect ? "nodes[2]" : "nodes[0]", error.Message);
    }

    [Fact]
    public void UniformParentAndUnrelatedStretchDoNotChangeMotion()
    {
        var clip = StaggeredClip();
        var result = Transfer(clip with { Nodes = [
            clip.Nodes[0] with { Scale = [2, 2, 2] }, clip.Nodes[1], new GltfNode { Scale = [3, 1, 1] }] });
        Assert.False(result.Diagnostics.RequiresPreWriteNotice);
        Assert.Equal(VmdWriter.ToBytes(Transfer(clip).Motion), VmdWriter.ToBytes(result.Motion));
    }

    [Fact]
    public void MatrixAncestorMustPreserveAnglesAndHandedness()
    {
        var clip = StaggeredClip();
        var rotation = clip.Animations[0].Channels[1];
        clip = clip with { Animations = [clip.Animations[0] with { Channels = [rotation] }] };
        GltfDocument WithBasis(float x, float y, float z) => clip with
        {
            Nodes = [clip.Nodes[0] with { Matrix = [2, 0, 0, 0, x, y, 0, 0, 0, 0, z, 0, 0, 0, 0, 1] }, clip.Nodes[1]]
        };

        Assert.Equal(VmdWriter.ToBytes(Transfer(clip).Motion), VmdWriter.ToBytes(Transfer(WithBasis(0, 2, 2)).Motion));
        Assert.Throws<InvalidDataException>(() => Transfer(WithBasis(1.2f, 1.6f, 2))); // equal lengths, not orthogonal
        Assert.Throws<InvalidDataException>(() => Transfer(WithBasis(0, 2, -2)));
    }

    private static GltfMotionConversionResult Transfer(GltfDocument clip) =>
        GltfMotionRetargeter.ConvertToVmd(GltfWriter.ToGlbBytes(clip), 0,
            [new(0, "Root", "lower body"), new(1, "Torso", "upper body")],
            SkeletonBindPose.CreateTPose(), SkeletonBindPose.CreateTPose(), 1, 1);

    private static GltfDocument StaggeredClip(float moveStart = 0, float turnStart = 0, bool sameBone = false)
    {
        using var data = new MemoryStream();
        using (var writer = new BinaryWriter(data, Encoding.UTF8, leaveOpen: true))
            foreach (float value in new float[] { moveStart, 1, turnStart, 1, 2, 0, 0, 6, 0, 0,
                0, 0, 0.70710678f, 0.70710678f, 0, 0, 1, 0 })
                writer.Write(value);
        int size = (int)data.Length;
        GltfAccessor Accessor(string type, int offset) => new()
        {
            ComponentType = GltfComponentType.Float, Type = type, Count = 2, BufferView = 0, ByteOffset = offset
        };
        return new GltfDocument
        {
            Asset = new() { Version = "2.0" },
            Nodes = [new() { Name = "hips", Children = [1] }, new() { Name = "spine", Translation = [0, 1, 0] }],
            Buffers = [new() { ByteLength = size, Data = data.ToArray() }],
            BufferViews = [new() { Buffer = 0, ByteLength = size }],
            Accessors = [Accessor("SCALAR", 0) with { Min = [moveStart], Max = [1] },
                Accessor("SCALAR", 8) with { Min = [turnStart], Max = [1] }, Accessor("VEC3", 16), Accessor("VEC4", 40)],
            Animations = [new()
            {
                Samplers = [new() { Input = 0, Output = 2 }, new() { Input = 1, Output = 3 }],
                Channels = [new() { Sampler = 0, Target = new() { Node = 0, Path = "translation" } },
                    new() { Sampler = 1, Target = new() { Node = sameBone ? 0 : 1, Path = "rotation" } }]
            }]
        };
    }

    private static void Near(Vector3 expected, Vector3 actual) =>
        Assert.InRange(Vector3.Distance(expected, actual), 0, 1e-6f);

    private static byte[] Fixture(string extension = "", bool negate = false, string path = "translation", float middle = 0.5f)
    {
        const float s = 0.70710678f;
        float[] samples = [
            0, middle, 1, 0, 1,
            0, 1, 0, 0, 1.1f, 0, 0.1f, 1.2f, 0.3f,
            0, 0, s, s, 0, 0, negate ? -1 : 1, 0,
            0, 0, 0, 1, s, 0, 0, s];
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer))
            foreach (float value in samples) writer.Write(value);
        string data = Convert.ToBase64String(buffer.ToArray());
        string mapping = extension switch
        {
            "VRMC_vrm" => """
                "extensionsUsed":["VRMC_vrm"],"extensions":{"VRMC_vrm":{"specVersion":"1.0",
                "meta":{"name":"Test","authors":["Fixture"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},
                "humanoid":{"humanBones":{"hips":{"node":0},"spine":{"node":1}}}}},
                """,
            "VRM" => """
                "extensionsUsed":["VRM"],"extensions":{"VRM":{"specVersion":"0.0","meta":{"title":"Test"},
                "humanoid":{"humanBones":[{"bone":"hips","node":0},{"bone":"spine","node":1}]}}},
                """,
            _ => ""
        };
        // VRM node labels are deliberately reversed to catch name-based fallback.
        return Encoding.UTF8.GetBytes($$$"""
            {"asset":{"version":"2.0"},{{{mapping}}}
             "nodes":[{"name":"{{{(extension == "" ? "hips" : "spine")}}}","children":[1],
                       "translation":[0,1,0],"rotation":[0,0,0.70710678,0.70710678]},
                      {"name":"{{{(extension == "" ? "spine" : "hips")}}}","translation":[0,0.2,0]}],
             "buffers":[{"byteLength":120,"uri":"data:application/octet-stream;base64,{{{data}}}"}],
             "bufferViews":[{"buffer":0,"byteLength":120}],
             "accessors":[
              {"bufferView":0,"componentType":5126,"count":3,"type":"SCALAR","min":[0],"max":[1]},
              {"bufferView":0,"byteOffset":12,"componentType":5126,"count":2,"type":"SCALAR","min":[0],"max":[1]},
              {"bufferView":0,"byteOffset":20,"componentType":5126,"count":3,"type":"VEC3"},
              {"bufferView":0,"byteOffset":56,"componentType":5126,"count":2,"type":"VEC4"},
              {"bufferView":0,"byteOffset":88,"componentType":5126,"count":2,"type":"VEC4"}],
             "animations":[{"samplers":[{"input":0,"output":2},{"input":1,"output":3},{"input":1,"output":4}],
              "channels":[{"sampler":0,"target":{"node":0,"path":"{{{path}}}"}},
                          {"sampler":1,"target":{"node":0,"path":"rotation"}},
                          {"sampler":2,"target":{"node":1,"path":"rotation"}}]}]}
            """);
    }
}
