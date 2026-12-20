// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Formats;
using Xunit;

namespace Yukiori.Formats.Tests;

public sealed class PmdIkAppendGoldenTests
{
    private const float PoseTolerance = 1e-5f;

    [Theory]
    [InlineData(true, 5, 100)]
    [InlineData(false, 5, 100)]
    [InlineData(true, 9, 100)]
    [InlineData(false, 9, 100)]
    [InlineData(true, 9, 50)]
    [InlineData(false, 9, 50)]
    [InlineData(true, 9, 25)]
    [InlineData(false, 9, 25)]
    [InlineData(true, 9, 0)]
    public void IkLinkAppendRecipientEvaluatesAfterDrivingIkInBothBoneIndexOrders(
        bool recipientBeforeController,
        byte appendType,
        ushort percent)
    {
        // Bone layout (5 bones total):
        //   joint -> tip (IK link + effector)
        //   goal (IK controller driving joint so tip reaches (0, 1, 0), i.e., +90 deg around +Z)
        //   grant (Type 5 or Type 9 inheriting rotation from IK link 'joint')
        //   grantChild (child of grant at +X rest offset, observing grant's final rotation)
        int grantIndex = recipientBeforeController ? 0 : 3;
        int jointIndex = recipientBeforeController ? 1 : 0;
        int tipIndex = recipientBeforeController ? 2 : 1;
        int goalIndex = recipientBeforeController ? 3 : 2;
        int grantChildIndex = 4;

        var bones = new ModelBone[5];
        bones[jointIndex] = new("joint", -1, Vector3.Zero) { Type = 4, TailIndex = tipIndex };
        bones[tipIndex] = new("tip", jointIndex, Vector3.UnitX) { Type = 6, TailIndex = -1 };
        bones[goalIndex] = new("goal", -1, Vector3.UnitY) { Type = 2, TailIndex = -1 };
        bones[grantIndex] = appendType == 5
            ? new("grant", -1, Vector3.Zero) { Type = 5, TailIndex = grantChildIndex, IkParent = (ushort)jointIndex }
            : new("grant", -1, Vector3.Zero) { Type = 9, TailIndex = jointIndex, IkParent = percent };
        bones[grantChildIndex] = new("grantChild", grantIndex, Vector3.UnitX) { Type = 0, TailIndex = -1 };

        var source = MinimalPmd(
            bones,
            [new PmdIkChain(goalIndex, tipIndex, 16, 0.5f, [jointIndex])]);

        var pmx = PmdPmxAdapter.Convert(source);

        // Deterministic DeformDepth golden contract:
        //   IK link stays pre-IK (0), IK controller is at Bones.Length (5),
        //   append recipient of IK link is strictly after controller (6),
        //   and ordinary child grantChild inherits DeformDepth >= grant (6) so it evaluates after IK and grant.
        Assert.Equal(0, pmx.Bones[jointIndex].DeformDepth);
        Assert.Equal(5, pmx.Bones[goalIndex].DeformDepth);
        Assert.Equal(6, pmx.Bones[grantIndex].DeformDepth);
        Assert.Equal(6, pmx.Bones[grantChildIndex].DeformDepth);
        Assert.True(pmx.Bones[grantIndex].DeformDepth > pmx.Bones[goalIndex].DeformDepth);
        Assert.True(pmx.Bones[grantChildIndex].DeformDepth >= pmx.Bones[grantIndex].DeformDepth);
        Assert.True(pmx.Bones[grantChildIndex].DeformDepth > pmx.Bones[goalIndex].DeformDepth);

        float expectedWeight = appendType == 5 ? 1f : percent * 0.01f;
        var grantBone = pmx.Bones[grantIndex];
        Assert.True(grantBone.Flags.HasFlag(PmxBoneFlags.AppendRotate));
        Assert.Equal(jointIndex, grantBone.AppendBoneIndex);
        Assert.Equal(expectedWeight, grantBone.AppendWeight, 6);
        Assert.Equal(appendType == 5, grantBone.Flags.HasFlag(PmxBoneFlags.Visible));
        Assert.Equal(appendType == 5, grantBone.Flags.HasFlag(PmxBoneFlags.AllowControl));
        Assert.Equal(appendType == 5, grantBone.Flags.HasFlag(PmxBoneFlags.TargetShowMode));
        Assert.Equal(appendType == 5 ? grantChildIndex : -1, grantBone.LinkBoneIndex);

        // Independent first-principles single-pass evaluation by (DeformDepth, BoneIndex):
        // IK rotates joint by exact +pi/2 around +Z; grant inherits expectedWeight * pi/2 around +Z;
        // grantChild evaluates after grant in a single pass with no post-loop global refresh.
        var worlds = EvaluateByDeformOrder(pmx, animatedRotations: null);
        AssertNear(Vector3.UnitY, worlds[tipIndex].Translation);

        float expectedAngle = expectedWeight * (MathF.PI / 2f);
        var expectedGrantTip = new Vector3(MathF.Cos(expectedAngle), MathF.Sin(expectedAngle), 0f);
        AssertNear(expectedGrantTip, worlds[grantChildIndex].Translation);

        // Verify binary PMX roundtrip preserves DeformDepth, IK, and Append contract.
        var reloaded = PmxReader.Read(new MemoryStream(PmxWriter.ToBytes(pmx)));
        Assert.Equal(pmx.Bones[goalIndex].DeformDepth, reloaded.Bones[goalIndex].DeformDepth);
        Assert.Equal(pmx.Bones[grantIndex].DeformDepth, reloaded.Bones[grantIndex].DeformDepth);
        Assert.Equal(pmx.Bones[grantChildIndex].DeformDepth, reloaded.Bones[grantChildIndex].DeformDepth);
        Assert.Equal(expectedWeight, reloaded.Bones[grantIndex].AppendWeight, 6);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostIkAppendMultiHopDescendantsPropagateDeformDepthAndPoseInBothOrders(bool reverseDescendantIndices)
    {
        // 7 bones total:
        //   joint -> tip (IK link + effector), goal (IK controller -> +90 deg around +Z)
        //   grant (Type 5 from joint) -> grantChild (+1 X) -> grantGrandChild (+1 X) -> grantGreatGrandChild (+1 X)
        // When reverseDescendantIndices is true, every child has a LOWER bone index than its parent,
        // forcing strict DeformDepth increments along the Parent chain.
        int greatGrandChildIndex = reverseDescendantIndices ? 0 : 6;
        int grandChildIndex = reverseDescendantIndices ? 1 : 5;
        int childIndex = reverseDescendantIndices ? 2 : 4;
        int grantIndex = reverseDescendantIndices ? 3 : 3;
        int jointIndex = reverseDescendantIndices ? 4 : 0;
        int tipIndex = reverseDescendantIndices ? 5 : 1;
        int goalIndex = reverseDescendantIndices ? 6 : 2;

        var bones = new ModelBone[7];
        bones[jointIndex] = new("joint", -1, Vector3.Zero) { Type = 4, TailIndex = tipIndex };
        bones[tipIndex] = new("tip", jointIndex, Vector3.UnitX) { Type = 6, TailIndex = -1 };
        bones[goalIndex] = new("goal", -1, Vector3.UnitY) { Type = 2, TailIndex = -1 };
        bones[grantIndex] = new("grant", -1, Vector3.Zero) { Type = 5, TailIndex = childIndex, IkParent = (ushort)jointIndex };
        bones[childIndex] = new("grantChild", grantIndex, new(1f, 0f, 0f)) { Type = 0, TailIndex = grandChildIndex };
        bones[grandChildIndex] = new("grantGrandChild", childIndex, new(2f, 0f, 0f)) { Type = 0, TailIndex = greatGrandChildIndex };
        bones[greatGrandChildIndex] = new("grantGreatGrandChild", grandChildIndex, new(3f, 0f, 0f)) { Type = 0, TailIndex = -1 };

        var source = MinimalPmd(bones, [new PmdIkChain(goalIndex, tipIndex, 16, 0.5f, [jointIndex])]);
        var pmx = PmdPmxAdapter.Convert(source);

        Assert.Equal(0, pmx.Bones[jointIndex].DeformDepth);
        Assert.Equal(7, pmx.Bones[goalIndex].DeformDepth);
        Assert.Equal(8, pmx.Bones[grantIndex].DeformDepth);
        if (reverseDescendantIndices)
        {
            Assert.Equal(9, pmx.Bones[childIndex].DeformDepth);
            Assert.Equal(10, pmx.Bones[grandChildIndex].DeformDepth);
            Assert.Equal(11, pmx.Bones[greatGrandChildIndex].DeformDepth);
        }
        else
        {
            Assert.Equal(8, pmx.Bones[childIndex].DeformDepth);
            Assert.Equal(8, pmx.Bones[grandChildIndex].DeformDepth);
            Assert.Equal(8, pmx.Bones[greatGrandChildIndex].DeformDepth);
        }

        // Verify strict (DeformDepth, BoneIndex) ordering: goal < grant < child < grandChild < greatGrandChild.
        (int Depth, int Index) Key(int i) => (pmx.Bones[i].DeformDepth, i);
        Assert.True(Key(goalIndex).CompareTo(Key(grantIndex)) < 0);
        Assert.True(Key(grantIndex).CompareTo(Key(childIndex)) < 0);
        Assert.True(Key(childIndex).CompareTo(Key(grandChildIndex)) < 0);
        Assert.True(Key(grandChildIndex).CompareTo(Key(greatGrandChildIndex)) < 0);

        // Single-pass evaluation must rotate the entire 3-hop chain along +Y.
        var worlds = EvaluateByDeformOrder(pmx, animatedRotations: null);
        AssertNear(Vector3.UnitY, worlds[tipIndex].Translation);
        AssertNear(new Vector3(0f, 1f, 0f), worlds[childIndex].Translation);
        AssertNear(new Vector3(0f, 2f, 0f), worlds[grandChildIndex].Translation);
        AssertNear(new Vector3(0f, 3f, 0f), worlds[greatGrandChildIndex].Translation);

        var reloaded = PmxReader.Read(new MemoryStream(PmxWriter.ToBytes(pmx)));
        Assert.Equal(pmx.Bones[childIndex].DeformDepth, reloaded.Bones[childIndex].DeformDepth);
        Assert.Equal(pmx.Bones[grandChildIndex].DeformDepth, reloaded.Bones[grandChildIndex].DeformDepth);
        Assert.Equal(pmx.Bones[greatGrandChildIndex].DeformDepth, reloaded.Bones[greatGrandChildIndex].DeformDepth);
    }

    [Fact]
    public void PreIkAppendThenIkThenChainedPostIkAppendFollowExactGoldenOrderAndPose()
    {
        // Pipeline (6 bones):
        //   0: driver (animated +40 deg around +Z)
        //   1: link (Type 9, 50% from driver => +20 deg pre-IK; ALSO IK link solved to reach (0,1,0) => +90 deg total)
        //   2: tip (child of link at +X)
        //   3: ikController (goal at (0,1,0), solves link to +90 deg around +Z)
        //   4: follow1 (Type 5, 100% from link => +90 deg around +Z)
        //   5: follow2 (Type 9, 25% from follow1 => +22.5 deg around +Z)
        ModelBone[] bones =
        [
            new("driver", -1, Vector3.Zero) { Type = 0 },
            new("link", -1, Vector3.Zero) { Type = 9, TailIndex = 0, IkParent = 50 },
            new("tip", 1, Vector3.UnitX) { Type = 6 },
            new("ikController", -1, Vector3.UnitY) { Type = 2 },
            new("follow1", -1, Vector3.Zero) { Type = 5, IkParent = 1 },
            new("follow2", -1, Vector3.Zero) { Type = 9, TailIndex = 4, IkParent = 25 },
        ];

        var source = MinimalPmd(bones, [new PmdIkChain(3, 2, 16, 0.5f, [1])]);
        var pmx = PmdPmxAdapter.Convert(source);

        // Exact hand-calculated DeformDepth table:
        Assert.Equal(0, pmx.Bones[0].DeformDepth); // driver
        Assert.Equal(1, pmx.Bones[1].DeformDepth); // link (pre-IK append)
        Assert.Equal(1, pmx.Bones[2].DeformDepth); // tip (child of pre-IK link, stays strictly below IK)
        Assert.Equal(6, pmx.Bones[3].DeformDepth); // ikController (= Bones.Length + 0)
        Assert.Equal(7, pmx.Bones[4].DeformDepth); // follow1 (= ikController + 1)
        Assert.Equal(8, pmx.Bones[5].DeformDepth); // follow2 (= follow1 + 1)

        var animated = new Quaternion[bones.Length];
        Array.Fill(animated, Quaternion.Identity);
        animated[0] = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 40f * MathF.PI / 180f);

        var worlds = EvaluateByDeformOrder(pmx, animated);

        // link solved by IK to +90 deg Z -> tip at (0, 1, 0)
        AssertNear(Vector3.UnitY, worlds[2].Translation);

        // follow1 gets 100% of link (+90 deg Z) -> +X axis maps to (0, 1, 0)
        AssertNear(Vector3.UnitY, Vector3.TransformNormal(Vector3.UnitX, worlds[4]));

        // follow2 gets 25% of follow1 (+22.5 deg Z) -> +X axis maps to (cos 22.5 deg, sin 22.5 deg, 0)
        float expectedRad = 22.5f * MathF.PI / 180f;
        AssertNear(new Vector3(MathF.Cos(expectedRad), MathF.Sin(expectedRad), 0f),
            Vector3.TransformNormal(Vector3.UnitX, worlds[5]));

        // Single-iteration capped IK (IkLimit = 0.35 * 4 = 1.4 rad ~= 80.21 deg) directly distinguishes
        // both pre-IK append execution and pre-IK tip world update (70 deg < 80.21 deg < 90 deg):
        //   - With pre-IK (+20 deg) + updated tip: remaining angle is 70 deg <= 1.4 rad -> exact +90 deg (0, 1, 0).
        //   - Without pre-IK (0 deg): remaining 90 deg clamps to 80.21 deg (short of +Y).
        //   - With stale tip at (1, 0, 0): local angle is 90 deg -> overshoots to +100.21 deg.
        var cappedPmx = PmdPmxAdapter.Convert(MinimalPmd(bones, [new PmdIkChain(3, 2, 1, 0.35f, [1])]));
        var cappedWorlds = EvaluateByDeformOrder(cappedPmx, animated);
        AssertNear(Vector3.UnitY, cappedWorlds[2].Translation);
        AssertNear(Vector3.UnitY, Vector3.TransformNormal(Vector3.UnitX, cappedWorlds[4]));
    }

    [Fact]
    public void MultipleIkChainsPreserveIkListOrderOverReversedBoneIndicesAndStayAfterPreIkAppends()
    {
        // 7 bones:
        //   0 -> 1 -> 6 is a pure pre-IK append chain (Type 5, then Type 9)
        //   3 = link, 4 = target, 5 = ikFirst (higher bone index, FIRST in IkChains)
        //   2 = ikSecond (lower bone index, SECOND in IkChains)
        ModelBone[] bones =
        [
            new("base", -1, Vector3.Zero) { Type = 0 },
            new("pre1", -1, Vector3.Zero) { Type = 5, IkParent = 0 },
            new("ikSecond", -1, Vector3.UnitY) { Type = 2 }, // Lower bone index, SECOND in IkChains
            new("link", -1, Vector3.Zero) { Type = 4 },
            new("target", 3, Vector3.UnitX) { Type = 6 },
            new("ikFirst", -1, Vector3.UnitY) { Type = 2 },  // Higher bone index, FIRST in IkChains
            new("pre2", -1, Vector3.Zero) { Type = 9, TailIndex = 1, IkParent = 50 },
        ];

        var source = MinimalPmd(
            bones,
            [
                new PmdIkChain(5, 4, 8, 0.25f, [3]),
                new PmdIkChain(2, 4, 8, 0.25f, [3]),
            ]);

        var pmx = PmdPmxAdapter.Convert(source);

        // Pre-IK append chain stays strictly below Bones.Length (7):
        Assert.Equal(0, pmx.Bones[0].DeformDepth);
        Assert.Equal(1, pmx.Bones[1].DeformDepth);
        Assert.Equal(2, pmx.Bones[6].DeformDepth);

        // IK list order is preserved even though BoneIndex 5 > BoneIndex 2:
        Assert.Equal(7, pmx.Bones[5].DeformDepth); // IkChains[0]
        Assert.Equal(8, pmx.Bones[2].DeformDepth); // IkChains[1]
        Assert.True(pmx.Bones[5].DeformDepth < pmx.Bones[2].DeformDepth);
    }

    [Fact]
    public void SharedIkLinkDrivenByTwoIkChainsDefersAppendRecipientUntilAfterFinalDrivingIk()
    {
        // Shared link bone 0 is driven by IkChains[0] (goal0 at (0, 1, 0) -> +90 deg Z)
        // and then overwritten by IkChains[1] (goal1 at (0, -1, 0) -> -90 deg Z).
        // Recipient bone 4 (Type 5 from bone 0) and bone 5 (Type 9 50% from bone 4)
        // must evaluate strictly AFTER IkChains[1].
        ModelBone[] bones =
        [
            new("sharedLink", -1, Vector3.Zero) { Type = 4 },
            new("tip", 0, Vector3.UnitX) { Type = 6 },
            new("goal0", -1, Vector3.UnitY) { Type = 2 },
            new("goal1", -1, -Vector3.UnitY) { Type = 2 },
            new("follow1", -1, Vector3.Zero) { Type = 5, IkParent = 0 },
            new("follow2", -1, Vector3.Zero) { Type = 9, TailIndex = 4, IkParent = 50 },
        ];

        var source = MinimalPmd(
            bones,
            [
                new PmdIkChain(2, 1, 16, 0.5f, [0]),
                new PmdIkChain(3, 1, 16, 0.5f, [0]),
            ]);

        var pmx = PmdPmxAdapter.Convert(source);

        Assert.Equal(0, pmx.Bones[0].DeformDepth);
        Assert.Equal(6, pmx.Bones[2].DeformDepth); // IkChains[0]
        Assert.Equal(7, pmx.Bones[3].DeformDepth); // IkChains[1]
        Assert.Equal(8, pmx.Bones[4].DeformDepth); // follow1 > IkChains[1]
        Assert.Equal(9, pmx.Bones[5].DeformDepth); // follow2 > follow1

        var worlds = EvaluateByDeformOrder(pmx, animatedRotations: null);

        // Final IK (goal1 at -Y) rotates sharedLink to -90 deg Z -> tip at (0, -1, 0).
        AssertNear(-Vector3.UnitY, worlds[1].Translation);
        // follow1 gets 100% (-90 deg Z) -> +X maps to (0, -1, 0).
        AssertNear(-Vector3.UnitY, Vector3.TransformNormal(Vector3.UnitX, worlds[4]));
        // follow2 gets 50% (-45 deg Z) -> +X maps to (cos(-45), sin(-45), 0).
        float halfNeg = -MathF.PI / 4f;
        AssertNear(new Vector3(MathF.Cos(halfNeg), MathF.Sin(halfNeg), 0f),
            Vector3.TransformNormal(Vector3.UnitX, worlds[5]));
    }

    [Fact]
    public void ParentDelayedIkUpdatesItsAppendRecipientAndLaterControllers()
    {
        // The first solve rotates link A from +X to +Y. Its grant rotates the second
        // goal via the reverse-index parent chain 7 -> 6 -> 1, so B must also reach +Y.
        ModelBone[] bones =
        [
            new("goalA", -1, Vector3.UnitY) { Type = 2 },
            new("goalB", 6, Vector3.UnitX) { Type = 2 },
            new("linkA", -1, Vector3.Zero) { Type = 4 },
            new("tipA", 2, Vector3.UnitX) { Type = 6 },
            new("linkB", -1, Vector3.Zero) { Type = 4 },
            new("tipB", 4, Vector3.UnitX) { Type = 6 },
            new("bridge", 7, Vector3.Zero),
            new("followA", -1, Vector3.Zero) { Type = 5, IkParent = 2 },
            new("followB", -1, Vector3.Zero) { Type = 5, IkParent = 4 },
        ];
        PmdIkChain[] chains = [new(0, 3, 16, .5f, [2]), new(1, 5, 16, .5f, [4])];
        var pmd = PmdReader.Read(new MemoryStream(PmdWriter.ToBytes(MinimalPmd(bones, chains))));
        var converted = PmdPmxAdapter.Convert(pmd);
        var pmx = PmxReader.Read(new MemoryStream(PmxWriter.ToBytes(converted)));
        Assert.Equal([9, 12, 0, 0, 0, 0, 11, 10, 13], pmx.Bones.Select(b => b.DeformDepth));
        var worlds = EvaluateByDeformOrder(pmx, animatedRotations: null);
        AssertNear(Vector3.UnitY, worlds[5].Translation);
        AssertNear(Vector3.UnitY, Vector3.TransformNormal(Vector3.UnitX, worlds[8]));

        // A third solve has no parent constraint but must follow B in IK-list order.
        var extended = MinimalPmd(
            [.. bones, new("goalC", -1, -Vector3.UnitY) { Type = 2 },
             new("linkC", -1, Vector3.Zero) { Type = 4 }, new("tipC", 10, Vector3.UnitX) { Type = 6 },
             new("followC", -1, Vector3.Zero) { Type = 9, TailIndex = 10, IkParent = 50 }],
            [.. chains, new(9, 11, 16, .5f, [10])]);
        var result = PmdPmxAdapter.Convert(extended);
        Assert.Equal(16, result.Bones[1].DeformDepth);
        Assert.Equal(17, result.Bones[9].DeformDepth);
        Assert.Equal(18, result.Bones[12].DeformDepth);
    }

    [Fact]
    public void EarlierIkGrantCanFeedALaterLinkBeforeItsSolve()
    {
        ModelBone[] bones =
        [
            new("goalA", -1, Vector3.UnitY) { Type = 2 },
            new("goalB", -1, Vector3.UnitY) { Type = 2 },
            new("linkA", -1, Vector3.Zero) { Type = 4 },
            new("tipA", 2, Vector3.UnitX) { Type = 6 },
            new("linkB", 6, Vector3.Zero) { Type = 4 },
            new("tipB", 4, Vector3.UnitX) { Type = 6 },
            new("followA", -1, Vector3.Zero) { Type = 5, IkParent = 2 },
        ];
        PmdIkChain[] chains = [new(0, 3, 16, .5f, [2]), new(1, 5, 16, .5f, [4])];
        var pmx = PmdPmxAdapter.Convert(MinimalPmd(bones, chains));

        // A's +90 degree turn reaches B through its parent. The reversed 6 -> 4
        // indices require another layer, and both link and tip must precede B.
        Assert.Equal([7, 10, 0, 0, 9, 9, 8], pmx.Bones.Select(b => b.DeformDepth));
        var worlds = EvaluateByDeformOrder(pmx, animatedRotations: null);
        AssertNear(Vector3.UnitY, worlds[5].Translation);

        // Reusing A's link after B must not move B's input behind the third solve.
        // An independent consumer of the same link must wait for that final solve.
        var shared = MinimalPmd(
            [.. bones, new("goalC", -1, -Vector3.UnitY) { Type = 2 },
             new("final", -1, Vector3.Zero) { Type = 5, IkParent = 2 }],
            [.. chains, new(7, 3, 16, .5f, [2])]);
        var repeated = PmdPmxAdapter.Convert(shared);
        Assert.Equal([9, 12, 0, 0, 11, 11, 10, 13, 14], repeated.Bones.Select(b => b.DeformDepth));
        var repeatedWorlds = EvaluateByDeformOrder(repeated, animatedRotations: null);
        AssertNear(Vector3.UnitY, repeatedWorlds[5].Translation);
        AssertNear(-Vector3.UnitY, Vector3.TransformNormal(Vector3.UnitX, repeatedWorlds[8]));
    }

    [Fact]
    public void ConflictingParentGrantAndIkOrderAreRejected()
    {
        ModelBone[] bones =
        [
            new("goalA", 4, Vector3.UnitY) { Type = 2 },
            new("goalB", -1, Vector3.UnitY) { Type = 2 },
            new("link", -1, Vector3.Zero) { Type = 4 },
            new("tip", 2, Vector3.UnitX) { Type = 6 },
            new("afterB", -1, Vector3.Zero) { Type = 5, IkParent = 2 },
        ];
        // A must run before B, but A is parented to a grant that needs B's solve.
        var impossible = MinimalPmd(bones, [new(0, 3, 16, .5f, [2]), new(1, 3, 16, .5f, [2])]);
        Assert.Throws<InvalidDataException>(() => PmdPmxAdapter.Convert(impossible));
    }

    [Fact]
    public void MaximumBoneCountAlternatingParentAndGrantChainIsStackSafe()
    {
        var bones = new ModelBone[ushort.MaxValue];
        bones[^1] = new("root", -1, Vector3.Zero);
        for (int i = bones.Length - 2; i >= 0; i--)
            bones[i] = i % 2 == 0
                ? new("child", i + 1, Vector3.Zero)
                : new("grant", -1, Vector3.Zero) { Type = 5, IkParent = (ushort)(i + 1) };
        var pmx = PmdPmxAdapter.Convert(MinimalPmd(bones, []));
        // Every edge costs exactly one layer, including reverse-index parents.
        Assert.Equal(bones.Length - 1, pmx.Bones[0].DeformDepth);
        Assert.Equal(0, pmx.Bones[^1].DeformDepth);

        bones[^1] = bones[^1] with { Parent = 0 };
        Assert.Throws<InvalidDataException>(() => PmdPmxAdapter.Convert(MinimalPmd(bones, [])));
    }

    [Fact]
    public void BoundaryBoneIndicesZeroLastAndUnattachedRigidBodyAreMappedExactly()
    {
        // Exercises exact boundary indices: 0 (first), N-1 (last), and -1 (none/unattached).
        ModelBone[] bones =
        [
            new("first", -1, new(1f, 2f, -3f)) { Type = 1, TailIndex = 3 },
            new("mid", 0, new(1f, 4f, -3f)) { Type = 5, TailIndex = 2, IkParent = 3 },
            new("target", 3, new(1f, 6f, -3f)) { Type = 9, TailIndex = 0, IkParent = 75 },
            new("last", 0, new(1f, 5f, -3f)) { Type = 2, TailIndex = 0 },
        ];

        var source = MinimalPmd(
            bones,
            [new PmdIkChain(BoneIndex: 3, TargetBoneIndex: 2, Iterations: 12, AngleLimit: 0.25f, Links: [0, 3])])
            with
            {
                HasToonExtension = true,
                HasPhysicsExtension = true,
                RigidBodies =
                [
                    new("unattached", -1, 0, 0xFFFF, 0, Vector3.One, new(0.5f, -1f, 2f), Vector3.Zero, 1, 0, 0, 0, 0, 0),
                    new("firstBody", 0, 1, 0x00FF, 1, Vector3.One, new(-1f, 0f, 3f), Vector3.Zero, 1, 0, 0, 0, 0, 1),
                    new("lastBody", 3, 2, 0x000F, 2, Vector3.One, new(2f, -5f, 1f), Vector3.Zero, 1, 0, 0, 0, 0, 2),
                ],
            };

        var pmx = PmdPmxAdapter.Convert(source);

        Assert.Equal(4, pmx.Bones.Count);
        Assert.Equal(-1, pmx.Bones[0].ParentIndex);
        Assert.Equal(3, pmx.Bones[0].LinkBoneIndex);
        Assert.Equal(3, pmx.Bones[1].AppendBoneIndex);
        Assert.Equal(1f, pmx.Bones[1].AppendWeight, 6);
        Assert.Equal(0, pmx.Bones[2].AppendBoneIndex);
        Assert.Equal(0.75f, pmx.Bones[2].AppendWeight, 6);
        Assert.Equal(-1, pmx.Bones[2].LinkBoneIndex); // Type 9 must not emit TargetShowMode link
        Assert.Equal(2, pmx.Bones[3].IkTargetBoneIndex);
        Assert.Equal([0, 3], pmx.Bones[3].IkLinks.Select(l => l.BoneIndex).ToArray());

        // Rigid body BoneIndex == -1 translates relative to Bones[0].Position while retaining BoneIndex == -1.
        Assert.Equal(-1, pmx.RigidBodies[0].BoneIndex);
        AssertNear(new(1.5f, 1f, -1f), pmx.RigidBodies[0].Translation);
        Assert.Equal(0, pmx.RigidBodies[1].BoneIndex);
        AssertNear(new(0f, 2f, 0f), pmx.RigidBodies[1].Translation);
        Assert.Equal(3, pmx.RigidBodies[2].BoneIndex);
        AssertNear(new(3f, 0f, -2f), pmx.RigidBodies[2].Translation);

        var roundtripped = PmxReader.Read(new MemoryStream(PmxWriter.ToBytes(pmx)));
        Assert.Equal(4, roundtripped.Bones.Count);
        Assert.Equal(3, roundtripped.RigidBodies.Count);
        AssertNear(new(1.5f, 1f, -1f), roundtripped.RigidBodies[0].Translation);
    }

    [Theory]
    [InlineData("ik-null")]
    [InlineData("ik-links-null")]
    [InlineData("ik-controller-negative")]
    [InlineData("ik-controller-overflow")]
    [InlineData("ik-controller-duplicate")]
    [InlineData("ik-target-negative")]
    [InlineData("ik-target-overflow")]
    [InlineData("ik-link-negative")]
    [InlineData("ik-link-overflow")]
    [InlineData("ik-angle-negative")]
    [InlineData("ik-angle-nan")]
    [InlineData("ik-angle-inf")]
    [InlineData("ik-angle-neg-inf")]
    [InlineData("ik-angle-4x-overflow")]
    [InlineData("bone-parent-underflow")]
    [InlineData("bone-parent-overflow")]
    [InlineData("bone-parent-self")]
    [InlineData("bone-parent-cycle-2")]
    [InlineData("bone-parent-cycle-3")]
    [InlineData("append5-overflow")]
    [InlineData("append5-self")]
    [InlineData("append9-negative")]
    [InlineData("append9-overflow")]
    [InlineData("append9-self")]
    [InlineData("append-cycle-2")]
    [InlineData("append-cycle-3")]
    [InlineData("twist-zero-axis")]
    [InlineData("rigidbody-no-bones")]
    public void InvalidBoundaryBoneIndicesCyclesAndMalformedIkAreRejected(string scenario)
    {
        ModelBone[] baseBones =
        [
            new("b0", -1, Vector3.Zero) { Type = 1, TailIndex = 1 },
            new("b1", 0, Vector3.UnitY) { Type = 0, TailIndex = 2 },
            new("b2", 1, new(0, 2, 0)) { Type = 2, TailIndex = -1 },
        ];

        PmdModel model = scenario switch
        {
            "ik-null" => MinimalPmd(baseBones, [null!]),
            "ik-links-null" => MinimalPmd(baseBones, [new(2, 1, 4, 0.25f, null!)]),
            "ik-controller-negative" => MinimalPmd(baseBones, [new(-1, 1, 4, 0.25f, [0])]),
            "ik-controller-overflow" => MinimalPmd(baseBones, [new(3, 1, 4, 0.25f, [0])]),
            "ik-controller-duplicate" => MinimalPmd(baseBones, [new(2, 1, 4, 0.25f, [0]), new(2, 1, 4, 0.25f, [1])]),
            "ik-target-negative" => MinimalPmd(baseBones, [new(2, -1, 4, 0.25f, [0])]),
            "ik-target-overflow" => MinimalPmd(baseBones, [new(2, 3, 4, 0.25f, [0])]),
            "ik-link-negative" => MinimalPmd(baseBones, [new(2, 1, 4, 0.25f, [-1])]),
            "ik-link-overflow" => MinimalPmd(baseBones, [new(2, 1, 4, 0.25f, [3])]),
            "ik-angle-negative" => MinimalPmd(baseBones, [new(2, 1, 4, -0.1f, [0])]),
            "ik-angle-nan" => MinimalPmd(baseBones, [new(2, 1, 4, float.NaN, [0])]),
            "ik-angle-inf" => MinimalPmd(baseBones, [new(2, 1, 4, float.PositiveInfinity, [0])]),
            "ik-angle-neg-inf" => MinimalPmd(baseBones, [new(2, 1, 4, float.NegativeInfinity, [0])]),
            "ik-angle-4x-overflow" => MinimalPmd(baseBones, [new(2, 1, 4, float.MaxValue / 2f, [0])]),
            "bone-parent-underflow" => MinimalPmd([baseBones[0] with { Parent = -2 }, baseBones[1], baseBones[2]], []),
            "bone-parent-overflow" => MinimalPmd([baseBones[0], baseBones[1] with { Parent = 3 }, baseBones[2]], []),
            "bone-parent-self" => MinimalPmd([baseBones[0], baseBones[1] with { Parent = 1 }, baseBones[2]], []),
            "bone-parent-cycle-2" => MinimalPmd([baseBones[0] with { Parent = 1 }, baseBones[1] with { Parent = 0 }, baseBones[2]], []),
            "bone-parent-cycle-3" => MinimalPmd([baseBones[0] with { Parent = 2 }, baseBones[1] with { Parent = 0 }, baseBones[2] with { Parent = 1 }], []),
            "append5-overflow" => MinimalPmd([baseBones[0] with { Type = 5, IkParent = 3 }, baseBones[1], baseBones[2]], []),
            "append5-self" => MinimalPmd([baseBones[0] with { Type = 5, IkParent = 0 }, baseBones[1], baseBones[2]], []),
            "append9-negative" => MinimalPmd([baseBones[0] with { Type = 9, TailIndex = -1, IkParent = 50 }, baseBones[1], baseBones[2]], []),
            "append9-overflow" => MinimalPmd([baseBones[0] with { Type = 9, TailIndex = 3, IkParent = 50 }, baseBones[1], baseBones[2]], []),
            "append9-self" => MinimalPmd([baseBones[0] with { Type = 9, TailIndex = 0, IkParent = 50 }, baseBones[1], baseBones[2]], []),
            "append-cycle-2" => MinimalPmd(
                [baseBones[0] with { Type = 5, IkParent = 1 }, baseBones[1] with { Type = 5, IkParent = 0 }, baseBones[2]], []),
            "append-cycle-3" => MinimalPmd(
                [
                    baseBones[0] with { Type = 5, IkParent = 1 },
                    baseBones[1] with { Type = 9, TailIndex = 2, IkParent = 50 },
                    baseBones[2] with { Type = 5, IkParent = 0 },
                ], []),
            "twist-zero-axis" => MinimalPmd(
                [baseBones[0] with { Type = 8, TailIndex = 1 }, baseBones[1] with { Position = Vector3.Zero }, baseBones[2]], []),
            "rigidbody-no-bones" => MinimalPmd([], []) with
            {
                Vertices = [],
                Indices = [],
                Materials = [],
                HasToonExtension = true,
                HasPhysicsExtension = true,
                RigidBodies = [new("orphan", -1, 0, 0xFFFF, 0, Vector3.One, Vector3.Zero, Vector3.Zero, 1, 0, 0, 0, 0, 0)],
            },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };

        Assert.Throws<InvalidDataException>(() => PmdPmxAdapter.Convert(model));
    }

    [Fact]
    public void KneeIkLinkLimitsPreserveUnflippedMmdLeftHandedNegativeXConvention()
    {
        ModelBone[] bones =
        [
            new("左足", -1, new(0, 2, 0)) { Type = 4 },
            new("左ひざ", 0, new(0, 1, 0)) { Type = 4 },
            new("左足首", 1, new(0, 0, 0)) { Type = 6 },
            new("左足ＩＫ", -1, new(0, 0, 0)) { Type = 2 },
        ];

        var source = MinimalPmd(bones, [new PmdIkChain(3, 2, 40, 0.25f, [1, 0])]);
        var pmx = PmdPmxAdapter.Convert(source);

        var ikBone = pmx.Bones[3];
        Assert.Equal(2, ikBone.IkLinks.Count);

        var kneeLink = ikBone.IkLinks[0];
        Assert.Equal(1, kneeLink.BoneIndex);
        Assert.True(kneeLink.EnableLimit);
        AssertNear(new Vector3(-MathF.PI, 0f, 0f), kneeLink.LimitMin);
        AssertNear(new Vector3(-MathF.PI / 360f, 0f, 0f), kneeLink.LimitMax);

        var thighLink = ikBone.IkLinks[1];
        Assert.Equal(0, thighLink.BoneIndex);
        Assert.False(thighLink.EnableLimit);
        Assert.Equal(Vector3.Zero, thighLink.LimitMin);
        Assert.Equal(Vector3.Zero, thighLink.LimitMax);

        // First-principles kinematic verification in unflipped MMD left-handed Y-up space (+Y up, -Z forward, +Z backward):
        // Rotating a downward shin vector (0, -1, 0) by mid-limit angle (-pi/2) around +X must bend backward to (0, 0, +1).
        float midKneeAngle = -MathF.PI / 2f;
        Assert.InRange(midKneeAngle, kneeLink.LimitMin.X, kneeLink.LimitMax.X);
        var bentShin = Vector3.TransformNormal(new Vector3(0f, -1f, 0f), Matrix4x4.CreateRotationX(midKneeAngle));
        AssertNear(new Vector3(0f, 0f, 1f), bentShin);
    }

    [Theory]
    [InlineData(0f, 0f)]
    [InlineData(0.25f, 1f)]
    [InlineData(0.7853982f, 3.1415927f)]
    public void IkLimitScalesByExactlyFourAndTwistAxisStaysUnflipped(float pmdAngleLimit, float expectedPmxIkLimit)
    {
        ModelBone[] bones =
        [
            new("twist", -1, new(1f, 2f, -3f)) { Type = 8, TailIndex = 1 },
            new("twistTail", 0, new(4f, -2f, -3f)) { Type = 0, TailIndex = -1 },
            new("ikGoal", -1, new(-2f, 5f, 7f)) { Type = 2, TailIndex = -1 },
        ];

        var source = MinimalPmd(bones, [new PmdIkChain(2, 1, 20, pmdAngleLimit, [0])]) with
        {
            Vertices =
            [
                new(new(1.5f, -2.5f, 3.5f), new(0f, 0f, -1f), new(0.25f, 0.75f), 0, 1, 0.6f) { EdgeFlag = 0 },
                new(new(-1f, 0f, 2f), Vector3.UnitY, new(0.5f, 0.5f), 1, 2, 0.25f) { EdgeFlag = 1 },
                new(new(0f, 1f, -4f), Vector3.UnitX, Vector2.One, 0, 2, 1f) { EdgeFlag = 0 },
            ],
            Morphs =
            [
                new("base", 0, [new(0, new(10f, -20f, 30f))]),
                new("blink", 2, [new(0, new(0.5f, -0.25f, 0.125f))]),
            ],
        };

        var pmx = PmdPmxAdapter.Convert(source);

        // IK limit exact 4x conversion:
        Assert.Equal(expectedPmxIkLimit, pmx.Bones[2].IkLimit, 5);
        Assert.Equal(20, pmx.Bones[2].IkIterationCount);

        // Type 8 twist bone fixed axis: delta = (3, -4, 0), ||delta|| = 5 => (0.6, -0.8, 0), unflipped Z = 0:
        var twist = pmx.Bones[0];
        Assert.True(twist.Flags.HasFlag(PmxBoneFlags.FixedAxis));
        Assert.True(twist.Flags.HasFlag(PmxBoneFlags.TargetShowMode));
        AssertNear(new Vector3(0.6f, -0.8f, 0f), twist.FixedAxis);

        // Unflipped vertex position (with base morph absolute override on vertex 0), normal, UV, weights, edge scale:
        AssertNear(new Vector3(10f, -20f, 30f), pmx.Vertices[0].Position);
        AssertNear(new Vector3(0f, 0f, -1f), pmx.Vertices[0].Normal);
        Assert.Equal(new Vector2(0.25f, 0.75f), pmx.Vertices[0].Uv);
        Assert.Equal(PmxVertexWeightType.Bdef2, pmx.Vertices[0].WeightType);
        Assert.Equal([0, 1, -1, -1], pmx.Vertices[0].BoneIndices);
        Assert.Equal(0.6f, pmx.Vertices[0].BoneWeights[0], 6);
        Assert.Equal(0.4f, pmx.Vertices[0].BoneWeights[1], 6);
        Assert.Equal(1f, pmx.Vertices[0].EdgeScale);
        Assert.Equal(0f, pmx.Vertices[1].EdgeScale);

        // Expression morph resolves base vertex index and preserves unflipped delta:
        var morph = Assert.Single(pmx.Morphs);
        Assert.Equal(PmxMorphType.Position, morph.Type);
        Assert.Equal(2, morph.ControlPanel);
        var offset = Assert.Single(morph.PositionOffsets);
        Assert.Equal(0, offset.VertexIndex);
        AssertNear(new Vector3(0.5f, -0.25f, 0.125f), offset.Position);
    }

    private static PmdModel MinimalPmd(ModelBone[] bones, PmdIkChain[] ikChains)
    {
        ModelVertex[] vertices = bones.Length == 0
            ? []
            : [
                new(Vector3.Zero, Vector3.UnitY, Vector2.Zero, 0, 0, 1f),
                new(Vector3.UnitX, Vector3.UnitY, Vector2.UnitX, 0, 0, 1f),
                new(Vector3.UnitZ, Vector3.UnitY, Vector2.UnitY, 0, 0, 1f),
            ];
        ushort[] indices = vertices.Length == 0 ? [] : [0, 1, 2];
        ModelMaterial[] materials = vertices.Length == 0
            ? []
            : [new(Vector4.One, Vector3.One, Vector3.Zero, 5f, "", 0, 3)];

        return new PmdModel("golden", vertices, indices, materials, bones, 0)
        {
            HasAnimationTail = true,
            IkChains = ikChains,
            BoneDisplayFrames = [new("センター", [])],
        };
    }

    /// <summary>Independent first-principles single-pass reference evaluator scheduled strictly by
    /// (DeformDepth, BoneIndex) without any post-pass global refresh. Each bone computes its world
    /// transform once in its scheduled layer from its parent's current world matrix; IK iterations
    /// refresh only the active IK link prefix and effector, so any out-of-order descendant fails.</summary>
    private static Matrix4x4[] EvaluateByDeformOrder(PmxModel model, Quaternion[]? animatedRotations)
    {
        int n = model.Bones.Count;
        var baseRotations = new Quaternion[n];
        var locals = new Quaternion[n];
        var worlds = new Matrix4x4[n];

        for (int i = 0; i < n; i++)
        {
            var r = animatedRotations is not null ? animatedRotations[i] : Quaternion.Identity;
            baseRotations[i] = r;
            locals[i] = r;
            worlds[i] = Matrix4x4.CreateTranslation(model.Bones[i].Position);
        }

        void ComputeWorldSingle(int index)
        {
            var b = model.Bones[index];
            Vector3 restOffset = b.ParentIndex >= 0 ? b.Position - model.Bones[b.ParentIndex].Position : b.Position;
            var localMatrix = Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(locals[index]))
                * Matrix4x4.CreateTranslation(restOffset);
            worlds[index] = b.ParentIndex >= 0 ? localMatrix * worlds[b.ParentIndex] : localMatrix;
        }

        var order = Enumerable.Range(0, n)
            .OrderBy(i => model.Bones[i].DeformDepth)
            .ThenBy(i => i)
            .ToArray();

        foreach (int index in order)
        {
            var bone = model.Bones[index];

            if (bone.Flags.HasFlag(PmxBoneFlags.AppendRotate) && bone.AppendBoneIndex >= 0)
            {
                var srcRot = Quaternion.Normalize(locals[bone.AppendBoneIndex]);
                var scaled = ScaleRotation(srcRot, bone.AppendWeight);
                locals[index] = Quaternion.Normalize(baseRotations[index] * scaled);
            }

            ComputeWorldSingle(index);

            if (bone.Flags.HasFlag(PmxBoneFlags.Ik))
            {
                Vector3 targetPos = worlds[index].Translation;
                for (int iter = 0; iter < bone.IkIterationCount; iter++)
                {
                    for (int ordinal = 0; ordinal < bone.IkLinks.Count; ordinal++)
                    {
                        var link = bone.IkLinks[ordinal];
                        Vector3 linkPos = worlds[link.BoneIndex].Translation;
                        Vector3 effPos = worlds[bone.IkTargetBoneIndex].Translation;
                        Vector3 toEff = effPos - linkPos;
                        Vector3 toGoal = targetPos - linkPos;
                        if (toEff.LengthSquared() < 1e-12f || toGoal.LengthSquared() < 1e-12f)
                            continue;

                        Matrix4x4.Invert(worlds[link.BoneIndex], out var invLink);
                        Vector3 localEff = Vector3.Normalize(Vector3.TransformNormal(toEff, invLink));
                        Vector3 localGoal = Vector3.Normalize(Vector3.TransformNormal(toGoal, invLink));

                        float dot = Math.Clamp(Vector3.Dot(localEff, localGoal), -1f, 1f);
                        float angle = MathF.Acos(dot);
                        if (angle < 1e-6f) continue;

                        Vector3 axis = Vector3.Cross(localEff, localGoal);
                        if (axis.LengthSquared() < 1e-12f)
                            axis = Vector3.UnitZ;
                        else
                            axis = Vector3.Normalize(axis);

                        float clampedAngle = MathF.Min(angle, bone.IkLimit);
                        var delta = Quaternion.CreateFromAxisAngle(axis, clampedAngle);
                        locals[link.BoneIndex] = Quaternion.Normalize(locals[link.BoneIndex] * delta);

                        for (int prior = ordinal; prior >= 0; prior--)
                            ComputeWorldSingle(bone.IkLinks[prior].BoneIndex);
                        ComputeWorldSingle(bone.IkTargetBoneIndex);
                    }
                }
            }
        }

        return worlds;
    }

    private static Quaternion ScaleRotation(Quaternion q, float weight)
    {
        q = Quaternion.Normalize(q);
        if (q.W < 0f) q = new(-q.X, -q.Y, -q.Z, -q.W);
        var imag = new Vector3(q.X, q.Y, q.Z);
        float sinHalf = imag.Length();
        if (sinHalf < 1e-7f) return Quaternion.Identity;
        float halfAngle = MathF.Atan2(sinHalf, q.W);
        return Quaternion.CreateFromAxisAngle(imag / sinHalf, 2f * halfAngle * weight);
    }

    private static void AssertNear(Vector3 expected, Vector3 actual)
        => Assert.True(Vector3.Distance(expected, actual) <= PoseTolerance,
            $"Expected {expected}; actual {actual} (distance {Vector3.Distance(expected, actual)}).");
}
