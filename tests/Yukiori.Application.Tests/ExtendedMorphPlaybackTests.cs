// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Formats;
using Yukiori.Formats.Pmx.Editing;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class ExtendedMorphPlaybackTests
{
    [Fact]
    public void AdditionalUvOnlyMotionPublishesFractionalImmutableChannelsThroughSession()
    {
        var model = Model(); var rest = EditedMotionProjectTests.Rest(model);
        var layout = new SceneCompositionEditor(); var actor = layout.Add("actor", "actor.pmx", ModelRole.Character, rest);
        var motion = new VmdMotion { MorphKeyframes = [new() { MorphName = "uv", Weight = 0 }, new() { MorphName = "uv", Frame = 10, Weight = 1 }] };
        using var session = new SceneAnimationSession(layout.Objects, [new(actor.Id, model, motion, PhysicsEnabled: false)], _ => throw new InvalidOperationException());
        session.Advance(2.5 / 30, TestContext.Current.CancellationToken);
        var channels = session.GetMorphChannels(actor.Id);
        Assert.Equal(new Vector4(1.5f, 3, 4.5f, 6), channels.AdditionalUvs[0].Uv1);
        session.SetActorOptions(actor.Id, true, false, false, TestContext.Current.CancellationToken);
        Assert.Equal(new Vector4(1, 2, 3, 4), session.GetMorphChannels(actor.Id).AdditionalUvs[0].Uv1);
        Assert.Equal(new Vector4(1.5f, 3, 4.5f, 6), channels.AdditionalUvs[0].Uv1);
    }

    [Fact]
    public void TextureFactorsFollowMotionAndResetWithoutAccumulation()
    {
        var model = Model(); var rest = EditedMotionProjectTests.Rest(model);
        var motion = new VmdMotion { MorphKeyframes = [new() { MorphName = "texture", Weight = .5f }] };
        using var controller = new CharacterAnimationController(model, motion, rest.Surface, rest.Outline!);
        controller.Sample(0);
        Assert.Equal(new Vector4(.25f), controller.MorphChannels.TextureFactors[0].Diffuse.Add);
        controller.Sample(0, enableMorphs: false);
        Assert.Equal(PmxMaterialTextureFactors.Identity, controller.MorphChannels.TextureFactors[0]);
        controller.Sample(0);
        Assert.Equal(new Vector4(.25f), controller.MorphChannels.TextureFactors[0].Diffuse.Add);
    }

    [Theory]
    [InlineData(false, PmxMorphType.AdditionalUv1)]
    [InlineData(true, PmxMorphType.AdditionalUv2)]
    [InlineData(true, PmxMorphType.AdditionalUv3)]
    [InlineData(true, PmxMorphType.AdditionalUv4)]
    public void UndeclaredUvChannelIsRejectedBeforeAddingOrRetargetingMorph(bool hasUv1, PmxMorphType type)
    {
        var model = hasUv1 ? Model() : EditedMotionProjectTests.Model();
        var source = AddUv(PmxMorphType.Uv, "existing").Apply(model);
        var original = PmxWriter.ToBytes(source);
        var add = AddUv(type);
        var update = RetargetUv(source, type);

        Assert.Throws<ArgumentException>(() => add.Validate(source));
        Assert.Throws<ArgumentException>(() => add.Apply(source));
        Assert.Throws<ArgumentException>(() => update.Validate(source));
        Assert.Throws<ArgumentException>(() => update.Apply(source));
        Assert.Equal(original, PmxWriter.ToBytes(source));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeclaredUvChannelPlaysAfterEditAndRoundTrip(bool retarget)
    {
        var source = Model();
        if (retarget)
            source = AddUv(PmxMorphType.Uv).Apply(source);
        var patch = retarget ? RetargetUv(source, PmxMorphType.AdditionalUv1) : AddUv(PmxMorphType.AdditionalUv1);
        patch.Validate(source);
        using var bytes = new MemoryStream(PmxWriter.ToBytes(patch.Apply(source)));
        var reopened = PmxReader.Read(bytes);
        var rest = EditedMotionProjectTests.Rest(reopened);
        var motion = new VmdMotion { MorphKeyframes = [new() { MorphName = "edited", Weight = .5f }] };
        using var controller = new CharacterAnimationController(reopened, motion, rest.Surface, rest.Outline!);
        controller.Sample(0);
        Assert.Equal(new Vector4(3, 5, 7, 9), controller.MorphChannels.AdditionalUvs[0].Uv1);
    }

    static PmxMorphEditPatch AddUv(PmxMorphType type, string name = "edited") => new()
    {
        AddedMorphs = [new() { Name = name, EnglishName = "", ControlPanel = 4, Type = type,
            UvOffsets = [new(0, new(4, 6, 8, 10))] }]
    };

    static PmxMorphEditPatch RetargetUv(PmxModel source, PmxMorphType type) => new()
    {
        UpdatedMorphs = [new() { MorphIndex = source.Morphs.Count - 1, Type = type }]
    };

    static PmxModel Model()
    {
        var m = EditedMotionProjectTests.Model(); var h = m.Header;
        return new() { Header = new() { Version = h.Version, HeaderDataSize = 8, TextEncoding = h.TextEncoding,
            AdditionalUvCount = 1, VertexIndexSize = 1, TextureIndexSize = 1, MaterialIndexSize = 1, BoneIndexSize = 1, MorphIndexSize = 1, RigidBodyIndexSize = 1 },
            Name = m.Name, EnglishName = "", Comment = "", EnglishComment = "", Bones = m.Bones, Faces = m.Faces, Textures = m.Textures,
            Materials = m.Materials, DisplayFrames = [], RigidBodies = [], Joints = [], SoftBodies = [],
            Vertices = m.Vertices.Select(v => new PmxVertex { Position = v.Position, Normal = v.Normal, Uv = v.Uv,
                AdditionalUvs = [new(1, 2, 3, 4)], WeightType = v.WeightType, BoneIndices = v.BoneIndices, BoneWeights = v.BoneWeights, EdgeScale = v.EdgeScale }).ToArray(),
            Morphs = [new() { Name = "uv", EnglishName = "", ControlPanel = 0, Type = PmxMorphType.AdditionalUv1, UvOffsets = [new(0, new(2, 4, 6, 8))] },
                new() { Name = "texture", EnglishName = "", ControlPanel = 0, Type = PmxMorphType.Material,
                    MaterialOffsets = [new(-1, PmxMaterialMorphOperation.Add, Vector4.Zero, Vector3.Zero, 0, Vector3.Zero, Vector4.Zero, 0,
                        new(.5f), Vector4.Zero, Vector4.Zero)] }] };
    }
}
