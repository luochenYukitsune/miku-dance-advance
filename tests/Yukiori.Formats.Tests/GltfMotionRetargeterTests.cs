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
