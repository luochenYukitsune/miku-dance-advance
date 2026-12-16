// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Formats;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class HeadlessCharacterLoadingTests
{
    [Fact]
    public void SamplesAfterClosingBothInputsAndDefersVerticesUntilReadEvenAfterDisposal()
    {
        // Both materials share the vertices and start at width 2. A tie selects the first at load.
        var model = MaterialMorphAdapterTests.Model([Lift(), MaterialMorphAdapterTests.Morph("edge",
            MaterialMorphAdapterTests.Offset(0, PmxMaterialMorphOperation.Add, Vector4.Zero, width: 4))], rig: true);
        var motion = new VmdMotion
        {
            BoneKeyframes = [new() { BoneName = "root", Translation = new(2, 0, 0) }],
            MorphKeyframes =
            [
                new() { MorphName = "中", Weight = 0 },
                new() { MorphName = "中", Frame = 1, Weight = 1 },
                new() { MorphName = "edge", Weight = .5f }
            ]
        };
        using var pmx = Prefixed(PmxWriter.ToBytes(model));
        using var vmd = Prefixed(VmdWriter.ToBytes(motion, new() { AnsiCodePage = 936 }));
        using var character = PmxCharacterLoader.Load(pmx, vmd);
        Assert.Equal(pmx.Length, pmx.Position);
        Assert.Equal(vmd.Length, vmd.Position);
        pmx.Dispose();
        vmd.Dispose();

        Assert.Empty(character.BoneWorldMatrices);
        Assert.Equal(2, character.MatchedMorphTrackCount);
        var (surface, outline) = character.SampleAt(.5);
        Assert.Equal(Matrix4x4.CreateTranslation(2, 0, 0), Assert.Single(character.BoneWorldMatrices));
        Assert.Equal(4f, outline.Materials[0].Width);
        Assert.Equal(2f, outline.Materials[1].Width);
        Assert.Same(surface.Snapshot, outline.DeferredSurface);
        var deformation = Assert.Single(surface.Snapshot.DeformationRanges).Deformation;
        Assert.False(deformation.IsMaterialized);
        character.Dispose();
        Assert.Throws<ObjectDisposedException>(() => character.SampleAt(.5));

        // Vertex 1 starts at (1,0,0). Half of the +4 Y morph precedes the root's +2 X translation.
        var expected = new Vector3(3, 2, 0);
        Assert.Equal(new OriginalOutlineVertex(expected, Vector3.UnitZ, OriginalOutlineVertexMode.Expand, 1, 0),
            outline.Vertices[1]);
        Assert.True(deformation.IsMaterialized);
        Assert.Equal(expected, surface.Snapshot.GetVertex(1).Position);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OmittedAndZeroKeyMotionsBindAtRestWithoutActivatingPhysics(bool supplyVmd)
    {
        using var pmx = new MemoryStream(PmxWriter.ToBytes(SharedPhysicsFixture.Model()));
        using var vmd = supplyVmd ? new MemoryStream(VmdWriter.ToBytes(new())) : null;
        using var character = PmxCharacterLoader.Load(pmx, vmd);
        Assert.True(character.SupportsPhysics);
        Assert.False(character.PhysicsEnabled);
        Assert.Equal(0u, character.DurationFrames);
        var pose = character.SampleAt(12.5);
        Assert.Equal(Matrix4x4.Identity, Assert.Single(character.BoneWorldMatrices));
        Assert.Equal(Vector3.UnitX, pose.Surface.Snapshot.GetVertex(1).Position);
        Assert.True(character.IsVisible);
        character.Dispose();
        Assert.True(pmx.CanRead);
        if (supplyVmd) Assert.True(vmd!.CanRead);
    }

    [Fact]
    public void ModelNamesResolveBoneBytesAndUnmatchedTracksStillContributeToDuration()
    {
        using var pmx = new MemoryStream(PmxWriter.ToBytes(EditedMotionProjectTests.Model("中")));
        using var vmd = new MemoryStream(VmdWriter.ToBytes(new()
        {
            BoneKeyframes = [new() { BoneName = "中", Translation = Vector3.UnitZ },
                new() { BoneName = "missing", Frame = 7, Translation = new(99, 0, 0) }],
            CameraKeyframes = [new() { Frame = 30, ViewAngle = 45 }]
        }, new() { AnsiCodePage = 936 }));
        using var character = PmxCharacterLoader.Load(pmx, vmd);
        Assert.Equal(7u, character.DurationFrames);
        Assert.Contains(character.Diagnostics, line => line.Contains("missing", StringComparison.Ordinal));
        character.SampleAt(7);
        Assert.Equal(Matrix4x4.CreateTranslation(Vector3.UnitZ), Assert.Single(character.BoneWorldMatrices));
    }

    [Fact]
    public void MorphOnlyMotionUsesTheLastDuplicateAndHonorsExplicitNameOverrides()
    {
        using var pmx = new MemoryStream(PmxWriter.ToBytes(MaterialMorphAdapterTests.Model([Lift()], rig: true)));
        using var vmd = new MemoryStream(VmdWriter.ToBytes(new()
        {
            MorphKeyframes = [new() { MorphName = "中", Weight = 1 }, new() { MorphName = "中", Weight = .25f }]
        }, new() { AnsiCodePage = 936 }));
        using var character = PmxCharacterLoader.Load(pmx, vmd);
        Assert.Equal(new Vector3(1, 1, 0), character.SampleAt(0).Surface.Snapshot.GetVertex(1).Position);

        // D6 D0 is "中" in CP936 and two half-width kana in CP932. An explicit choice wins over PMX candidates.
        pmx.Position = vmd.Position = 0;
        var kana = new VmdEncodedName("ﾖﾐ", [0xd6, 0xd0], 932);
        Assert.Throws<NotSupportedException>(() => PmxCharacterLoader.Load(pmx, vmd, ansiCodePage: 936,
            nameOverrides: [new(VmdNameKind.Morph, kana)]));
    }

    [Fact]
    public void RestPreparationRetainsHostImagesAndRejectsMissingRequiredToon()
    {
        var model = MaterialMorphAdapterTests.Model([], rig: true);
        var diffuse = new SceneTexture("diffuse", 1, 1, [12, 34, 56, 255]);
        var toon = new SceneTexture("toon", 1, 1, [90, 80, 70, 255]);
        Assert.Throws<NotSupportedException>(() => PmxCharacterLoader.PrepareRestPose(model, retainToonTextures: true));
        var (surface, _) = PmxCharacterLoader.PrepareRestPose(model, name => name == "diffuse" ? diffuse : null,
            retainToonTextures: true, loadDefaultToon: () => toon);
        Assert.All(surface.Snapshot.Materials, material =>
        {
            Assert.Same(diffuse, surface.Snapshot.Textures[material.DiffuseTexture]);
            Assert.Same(toon, surface.Snapshot.Textures[material.ToonTexture]);
        });
    }

    [Fact]
    public void DetachmentExcludesNamedTracksButKeepsModelVisibility()
    {
        using var pmx = new MemoryStream(PmxWriter.ToBytes(MaterialMorphAdapterTests.Model([Lift()], rig: true)));
        using var vmd = new MemoryStream(VmdWriter.ToBytes(new()
        {
            BoneKeyframes = [new() { BoneName = "root", Frame = 10, Translation = Vector3.UnitX }],
            MorphKeyframes = [new() { MorphName = "中", Frame = 20, Weight = 1 }],
            IkKeyframes = [new(), new() { Frame = 3, Visible = false, Switches = [new("unused", true)] }]
        }));
        using var character = PmxCharacterLoader.Load(pmx, vmd, new(["root"], ["中"], ["unused"], []));
        Assert.Equal(3u, character.DurationFrames);
        Assert.Equal(0, character.MatchedMorphTrackCount);
        Assert.DoesNotContain(character.Diagnostics, line => line.Contains("unused", StringComparison.Ordinal));
        character.SampleAt(2.5);
        Assert.True(character.IsVisible);
        var pose = character.SampleAt(3);
        Assert.False(character.IsVisible);
        Assert.Equal(Vector3.UnitX, pose.Surface.Snapshot.GetVertex(1).Position);
    }

    [Fact]
    public void DetachingTheLastTrackLeavesAnEmptyMotionWithoutChangingTheInput()
    {
        using var pmx = new MemoryStream(PmxWriter.ToBytes(EditedMotionProjectTests.Model()));
        using var vmd = new MemoryStream(VmdWriter.ToBytes(SharedPhysicsFixture.Motion(6, Vector3.UnitZ)));
        using var rest = PmxCharacterLoader.Load(pmx, vmd, new(["root"], [], [], []));
        Assert.Equal(0u, rest.DurationFrames);
        Assert.Equal(Vector3.Zero, rest.SampleAt(6).Surface.Snapshot.GetVertex(0).Position);
        pmx.Position = vmd.Position = 0;
        using var animated = PmxCharacterLoader.Load(pmx, vmd);
        Assert.Equal(6u, animated.DurationFrames);
        Assert.Equal(Vector3.UnitZ, animated.SampleAt(6).Surface.Snapshot.GetVertex(0).Position);
    }

    [Theory]
    [InlineData("bone")]
    [InlineData("morph")]
    [InlineData("camera")]
    public void NonemptyUnusableMotionFailsBindingAndLeavesBothStreamsOpen(string track)
    {
        var motion = track switch
        {
            "bone" => new VmdMotion { BoneKeyframes = [new() { BoneName = "ROOT" }] },
            "morph" => new VmdMotion { MorphKeyframes = [new() { MorphName = "unknown", Weight = 1 }] },
            "camera" => new VmdMotion { CameraKeyframes = [new() { ViewAngle = 30 }] },
            _ => throw new ArgumentOutOfRangeException(nameof(track))
        };
        using var pmx = new MemoryStream(PmxWriter.ToBytes(EditedMotionProjectTests.Model()));
        using var vmd = new MemoryStream(VmdWriter.ToBytes(motion));
        Assert.Throws<NotSupportedException>(() => PmxCharacterLoader.Load(pmx, vmd));
        Assert.True(vmd.CanRead);
        pmx.Position = 0;
        using var retry = PmxCharacterLoader.Load(pmx);
        Assert.Equal(Vector3.UnitY, retry.SampleAt(0).Surface.Snapshot.GetVertex(2).Position);
    }

    [Fact]
    public void InvalidPmxPreservesReaderDiagnosticsAndDoesNotConsumeMotion()
    {
        using var pmx = Prefixed("bad!"u8.ToArray());
        using var vmd = Prefixed(VmdWriter.ToBytes(new()));
        var error = Assert.Throws<PmxFormatException>(() => PmxCharacterLoader.Load(pmx, vmd));
        Assert.Equal("header.magic", error.Field);
        Assert.Equal(0L, error.Offset);
        Assert.True(pmx.CanRead);
        Assert.Equal(1L, vmd.Position);
    }

    [Fact]
    public void PmxByteBudgetIsRelativeToTheStartingPosition()
    {
        var bytes = PmxWriter.ToBytes(EditedMotionProjectTests.Model());
        using var pmx = Prefixed(bytes);
        var error = Assert.Throws<PmxFormatException>(() =>
            PmxCharacterLoader.Load(pmx, pmxOptions: new() { MaxInputBytes = bytes.Length - 1 }));
        Assert.Equal("input.length", error.Field);
        Assert.Equal(1L, pmx.Position);
        using var character = PmxCharacterLoader.Load(pmx, pmxOptions: new() { MaxInputBytes = bytes.Length });
        Assert.Equal(0u, character.DurationFrames);
    }

    [Fact]
    public void ZeroByteVmdIsMalformedAndTheSameStreamsCanBeReusedAfterFailure()
    {
        using var pmx = new MemoryStream(PmxWriter.ToBytes(EditedMotionProjectTests.Model()));
        using var vmd = new MemoryStream();
        var error = Assert.Throws<VmdFormatException>(() => PmxCharacterLoader.Load(pmx, vmd));
        Assert.Equal("header.signature", error.Field);
        Assert.Equal(0L, error.Offset);
        VmdWriter.Write(vmd, SharedPhysicsFixture.Motion(4, Vector3.UnitY));
        pmx.Position = vmd.Position = 0;
        using var character = PmxCharacterLoader.Load(pmx, vmd);
        Assert.Equal(Vector3.UnitY, character.SampleAt(4).Surface.Snapshot.GetVertex(0).Position);
    }

    private static MemoryStream Prefixed(byte[] bytes) => new([0xff, .. bytes], writable: false) { Position = 1 };

    private static PmxMorph Lift() => new()
    {
        Name = "中", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Position,
        PositionOffsets = [new(1, new(0, 4, 0))]
    };
}
