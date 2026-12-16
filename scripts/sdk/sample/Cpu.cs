// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Yukiori.Application;
using Yukiori.Formats;
using static CpuSample.Host;

namespace CpuSample;

internal static class Example
{
    private static readonly byte[] Model = Fixtures.Pmx();
    private static readonly byte[] ClipA = Fixtures.A();
    private static readonly byte[] ClipB = Fixtures.B();

    internal static void Run()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Console.WriteLine($"HOST {RuntimeInformation.FrameworkDescription} {RuntimeInformation.RuntimeIdentifier}");
        CheckFixture("F.pmx", Model, "08BE96561B936E4ECFE64FE8D3349480B8428D559D879449151E7118A7D59EAA");
        CheckFixture("A.vmd", ClipA, "16B03251722733403D07102F3E5E5B172E044E799A561470B44F4305B5F59CFF");
        CheckFixture("B.vmd", ClipB, "5CD1E1F2B5A839B4B62568051F6D006F33B292B3B863321589683256E6962B16");
        (string Id, Action Check)[] cases =
        [
            ("P01 load-streams-and-unsampled-state", LoadStreams),
            ("P02 byte-budget-and-read-failures", InputErrors),
            ("P03 absent-empty-and-unmatched-motion", EmptyMotion),
            ("P04 absolute-pause-advance-reset", Sampling),
            ("P05 duplicate-keys-and-extra-track", Duplicates),
            ("P06 rotation-and-translation", Rotation),
            ("P07 invalid-time-and-recovery", InvalidTime),
            ("P08 numeric-failure-after-load", NumericFailure),
            ("P09 deferred-first-read-after-dispose", Lifetime),
            ("H01 same-frame-switch", SwitchAtFraction),
            ("H02 switch-failures-and-retry", RecoverSwitch),
            ("H03 beyond-tail-and-switch-back", BeyondEnd),
            ("H04 failed-clock-update-and-retry", ClockErrors),
            ("H05 interleaved-versus-alone", Isolation),
            ("H06 dispose-and-surviving-snapshots", DisposeHost),
            ("C01 public-contract-v1", ContractV1.Check),
            ("C02 quickstart", ReadExample),
        ];
        foreach (var (id, check) in cases)
        {
            check();
            Console.WriteLine("PASS " + id);
        }
    }

    private static void ReadExample()
    {
        using var pmx = Read(Model);
        using var vmd = Read(ClipA);
        // A at frame 1.5: X = 2t, hidden on [1, 3), additive tint = 1 - t/4.
        Equal((new Vector3(3, 0, 0), false, .625f), Quickstart.ReadPose(pmx, vmd), "quickstart");
        Equal(true, pmx.CanRead && vmd.CanRead, "quickstart borrows both streams");
    }

    private static void CheckFixture(string name, byte[] bytes, string expectedHash)
    {
        var actual = Convert.ToHexString(SHA256.HashData(bytes));
        Equal(expectedHash, actual, name);
        Console.WriteLine($"FIXTURE {name} {bytes.Length} {actual}");
    }

    private static void Equal<T>(T expected, T actual, string field)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{field} expected={expected} actual={actual}");
    }

    private static MemoryStream Read(byte[] bytes) => new(bytes, writable: false);

    private static CharacterAnimationController Load(byte[]? clip)
    {
        using var pmx = Read(Model);
        using var vmd = clip is null ? null : Read(clip);
        return PmxCharacterLoader.Load(pmx, vmd);
    }

    private static CharacterHost Open(byte[] clip, double frame = 0)
    {
        using var vmd = Read(clip);
        return new CharacterHost(Model, vmd, frame);
    }

    private static void SwitchTo(CharacterHost host, byte[] bytes)
    {
        using var vmd = Read(bytes);
        host.Switch(vmd);
        Equal(true, vmd.CanRead, "switch leaves input open");
    }

    private static Pose Published(CharacterAnimationController actor, double requested)
    {
        var sample = actor.CurrentSample;
        return new(requested, actor.DurationFrames, actor.IsVisible, actor.BoneWorldMatrices,
            actor.MorphChannels, sample.Surface, sample.Outline);
    }

    // 对二进制可精确表示的数值作相等断言。预期只由几何与关键帧手算。
    private static void CheckA(Pose pose, double source, bool morphs = true)
    {
        float t = (float)Math.Min(source, 4);
        CheckPose(pose, source, 4, t, t < 1 || t >= 3,
            new(2 * t, 0, 0), morphs ? t : 0, morphs ? 1 - t / 4 : 0);
    }

    private static void CheckB(Pose pose, double source)
    {
        float t = (float)Math.Min(source, 8);
        CheckPose(pose, source, 8, t, true, new(0, t, 0), 0, 0);
    }

    private static void CheckPose(Pose pose, double source, uint last, double local, bool visible,
        Vector3 offset, float lift, float tint)
    {
        Equal(source, pose.SourceFrame, "source");
        Equal(last, pose.DurationFrames, "end");
        Equal(local, pose.LocalFrame, "local");
        Equal(visible, pose.Visible, "visibility");
        Equal(1, pose.Bones.Count, "bones");
        Equal(offset, pose.Bones[0].Translation, "root translation");
        Equal(Matrix4x4.CreateTranslation(offset), pose.Bones[0], "root world");
        Equal(1, pose.Channels.TextureFactors.Count, "materials");
        var value = pose.Channels.TextureFactors[0].Diffuse;
        Equal(Vector4.One, value.Multiply, "diffuse multiply");
        Equal(new Vector4(tint), value.Add, "diffuse add");
        Equal(0, pose.Channels.Impulses.Count, "impulses");
        CheckVertices(pose, offset + new Vector3(0, lift, 0), offset + Vector3.UnitX, offset + new Vector3(0, 2, 0));
    }

    private static void CheckVertices(Pose pose, params Vector3[] expected)
    {
        var snapshot = pose.Surface.Snapshot;
        Equal(3, snapshot.VertexCount, "surface count");
        Equal(3, pose.Outline.VertexCount, "outline count");
        for (int i = 0; i < expected.Length; i++)
        {
            Equal(expected[i], snapshot.GetVertex(i).Position, $"vertex {i}");
            Equal(expected[i], pose.Outline.Vertices[i].Position, $"outline {i}");
        }
    }

    private static void Unchanged(Pose before, Pose after)
    {
        Equal(before.SourceFrame, after.SourceFrame, "unchanged source frame");
        Equal(before, after, "published pose");
        Equal(true, ReferenceEquals(before.Surface, after.Surface), "same surface");
        Equal(true, ReferenceEquals(before.Outline, after.Outline), "same outline");
        Equal(true, ReferenceEquals(before.Bones, after.Bones), "same bone snapshot");
        Equal(true, ReferenceEquals(before.Channels, after.Channels), "same channels");
    }

    private static void Trace(string label, Pose pose)
    {
        Console.WriteLine($"TRACE {label} source={pose.SourceFrame} local={pose.LocalFrame} end={pose.DurationFrames}" +
            $" root={pose.Bones[0].Translation} visible={pose.Visible} tint={pose.Channels.TextureFactors[0].Diffuse.Add.X}");
    }

    private sealed class Sequential(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    }

    private static void LoadStreams()
    {
        using var pmx = Read([42, .. Model]);
        using var vmd = Read([43, .. ClipA]);
        pmx.Position = vmd.Position = 1;
        using var actor = PmxCharacterLoader.Load(pmx, vmd, pmxOptions: new() { MaxInputBytes = Model.Length });
        Equal(true, pmx.CanRead && vmd.CanRead, "borrowed streams");
        pmx.Close();
        vmd.Close();
        Equal(false, actor.PhysicsEnabled, "physics");
        Equal(true, actor.UsesDeferredVertexSkinning, "defer");
        Equal(0, actor.BoneWorldMatrices.Count, "unsampled bones");
        Equal(2, actor.MatchedMorphTrackCount, "matched morph tracks");
        Throws<InvalidOperationException>(() => _ = actor.CurrentSample);
        actor.SampleAt(1.5);
        CheckA(Published(actor, 1.5), 1.5);

        using var model = new Sequential(Model);
        using var motion = new Sequential(ClipB);
        using var other = PmxCharacterLoader.Load(model, motion);
        Equal(true, model.CanRead && motion.CanRead, "sequential streams");
        other.SampleAt(1.5);
        CheckB(Published(other, 1.5), 1.5);
    }

    private static void InputErrors()
    {
        using var pmx = Read([13, .. Model]);
        pmx.Position = 1;
        using var vmd = Read(ClipA);
        var budget = Throws<PmxFormatException>(() =>
            PmxCharacterLoader.Load(pmx, vmd, pmxOptions: new() { MaxInputBytes = Model.Length - 1 }).Dispose());
        Equal(("input.length", 0L), (budget.Field, budget.Offset), "budget diagnostic");
        Equal(1L, pmx.Position, "PMX position");
        Equal(0L, vmd.Position, "VMD position");
        using var damaged = Read("NOPE"u8.ToArray());
        var bad = Throws<PmxFormatException>(() => PmxCharacterLoader.Load(damaged, vmd).Dispose());
        Equal(("header.magic", 0L), (bad.Field, bad.Offset), "bad PMX");
        Equal(true, damaged.CanRead, "PMX remains open");
        Equal(0L, vmd.Position, "VMD unopened");
        using var empty = Read([]);
        var shortFile = Throws<VmdFormatException>(() => PmxCharacterLoader.Load(pmx, empty).Dispose());
        Equal(("header.signature", 0L), (shortFile.Field, shortFile.Offset), "bad VMD");
        Equal(true, pmx.CanRead && empty.CanRead, "open after VMD failure");
        pmx.Position = 1;
        using var retry = PmxCharacterLoader.Load(pmx, vmd);
        retry.SampleAt(1.5);
        CheckA(Published(retry, 1.5), 1.5);
    }

    private static void EmptyMotion()
    {
        foreach (var clip in new byte[]?[] { null, Fixtures.Empty() })
        {
            using var actor = Load(clip);
            actor.SampleAt(9);
            CheckPose(Published(actor, 9), 9, 0, 0, true, Vector3.Zero, 0, 0);
        }
        Throws<NotSupportedException>(() => Load(Fixtures.NoMatch()).Dispose());
    }

    private static void Sampling()
    {
        using var actor = Load(ClipA);
        foreach (double frame in new[] { 0, 1.5, 1.5, 4, .5, 0, 1, 3 })
        {
            var sample = actor.SampleAt(frame);
            Equal((sample.Surface, sample.Outline), actor.CurrentSample, "absolute return");
            var held = Published(actor, frame);
            CheckA(held, frame);
            Unchanged(held, Published(actor, frame));
        }
        actor.SampleAt(1.5, enableMorphs: false);
        CheckA(Published(actor, 1.5), 1.5, morphs: false);
        actor.SampleAt(1.5);
        CheckA(Published(actor, 1.5), 1.5);
        var advanced = actor.Advance(2.5, 1d / 30);
        Equal((advanced.Surface, advanced.Outline), actor.CurrentSample, "advance return");
        CheckA(Published(actor, 2.5), 2.5);
        actor.Advance(5.5, .1);
        CheckA(Published(actor, 5.5), 5.5);
        var reset = actor.ResetPhysics(0);
        Equal((reset.Surface, reset.Outline), actor.CurrentSample, "reset return");
        CheckA(Published(actor, 0), 0);
        Equal(false, actor.PhysicsEnabled, "reset leaves physics off");
    }

    private static void Duplicates()
    {
        using var actor = Load(Fixtures.Duplicate());
        actor.SampleAt(7);
        CheckPose(Published(actor, 7), 7, 7, 7, true, new(2, 0, 0), 1, 0);
    }

    private static void Rotation()
    {
        using var actor = Load(Fixtures.Rotated());
        actor.SampleAt(0);
        var pose = Published(actor, 0);
        // q=(.5,.5,.5,.5) 将 (x,y,z) 变换为 (z,x,y)，再平移 (1,2,3)。
        Equal(new Matrix4x4(0,1,0,0, 0,0,1,0, 1,0,0,0, 1,2,3,1), pose.Bones[0], "rotated world");
        CheckVertices(pose, new(1,2,3), new(1,3,3), new(1,2,5));
    }

    private static void InvalidTime()
    {
        using var actor = Load(ClipA);
        actor.SampleAt(.5);
        var held = Published(actor, .5);
        double tooLarge = (double)uint.MaxValue + 1;
        foreach (double bad in new[] { -1, double.NaN, double.PositiveInfinity, double.NegativeInfinity, tooLarge })
        {
            Throws<ArgumentOutOfRangeException>(() => actor.SampleAt(bad));
            Unchanged(held, Published(actor, .5));
        }
        Throws<ArgumentOutOfRangeException>(() => actor.Advance(1, -.1));
        Unchanged(held, Published(actor, .5));

        const double maxSeconds = 86400;
        Equal(actor.Advance(4, maxSeconds), actor.CurrentSample, "elapsed limit return");
        var end = Published(actor, 4);
        CheckA(end, 4);
        var error = Throws<ArgumentOutOfRangeException>(() => actor.Advance(1, double.BitIncrement(maxSeconds)));
        Equal("elapsedSeconds", error.ParamName, "elapsed limit parameter");
        Unchanged(end, Published(actor, 4));
        actor.Advance(1, 1d / 30);
        CheckA(Published(actor, 1), 1);

        actor.Advance(tooLarge, 0);
        CheckA(Published(actor, tooLarge), tooLarge);
        actor.SampleAt(.5);
        actor.Advance(1.5, 1d / 30);
        CheckA(Published(actor, 1.5), 1.5);
    }

    private static void NumericFailure()
    {
        using var actor = Load(Fixtures.Overflow());
        actor.SampleAt(0);
        var held = Published(actor, 0);
        var e = Throws<ArgumentException>(() => actor.Advance(1, 1d / 30));
        Equal("vertexDeltas", e.ParamName, "finite vertex validation");
        Unchanged(held, Published(actor, 0));
        actor.SampleAt(0);
        CheckPose(Published(actor, 0), 0, 1, 0, true, Vector3.Zero, 0, 0);
    }

    private static void Lifetime()
    {
        using var actor = Load(ClipA);
        actor.SampleAt(1.5);
        var held = Published(actor, 1.5);
        var snapshot = held.Surface.Snapshot;
        Equal(true, snapshot.HasDeferredDeformation, "deferred");
        Equal(new Vector4(.625f), held.Channels.TextureFactors[0].Diffuse.Add, "held tint");
        Equal(new Vector3(3, 0, 0), held.Bones[0].Translation, "held root");
        Equal(false, snapshot.IsDeferredDeformationMaterialized, "pose only");
        actor.SampleAt(4);
        actor.Dispose();
        actor.Dispose();
        Throws<ObjectDisposedException>(() => _ = actor.CurrentSample);
        Throws<ObjectDisposedException>(() => actor.SampleAt(0));
        Throws<ObjectDisposedException>(() => actor.Advance(1, .1));
        Throws<ObjectDisposedException>(() => actor.ResetPhysics(0));
        Equal(false, snapshot.IsDeferredDeformationMaterialized, "deferred after disposal");
        CheckA(held, 1.5);
        Equal(true, snapshot.IsDeferredDeformationMaterialized, "first read");
    }

    private static void SwitchAtFraction()
    {
        using var host = Open(ClipA, .5);
        host.Advance(1d / 30);
        var held = host.Current;
        Trace("A", held);
        CheckA(held, 1.5);
        SwitchTo(host, ClipB);
        Trace("A->B", host.Current);
        CheckB(host.Current, 1.5);
        host.Advance(1d / 60);
        CheckB(host.Current, 2);
        CheckA(held, 1.5);
    }

    private static void RecoverSwitch()
    {
        using var host = Open(ClipA, 1.5);
        var held = host.Current;
        using var empty = Read([]);
        var bad = Throws<VmdFormatException>(() => host.Switch(empty));
        Equal(("header.signature", 0L), (bad.Field, bad.Offset), "truncated replacement");
        Equal(true, empty.CanRead, "failed replacement leaves stream open");
        Unchanged(held, host.Current);
        Throws<NotSupportedException>(() => SwitchTo(host, Fixtures.NoMatch()));
        Unchanged(held, host.Current);
        var overflow = Throws<ArgumentException>(() => SwitchTo(host, Fixtures.Overflow()));
        Equal("vertexDeltas", overflow.ParamName, "candidate rejected at first sample");
        Unchanged(held, host.Current);
        CheckA(host.Current, 1.5);
        host.Advance(1d / 60);
        Trace("failed-switch->A", host.Current);
        CheckA(host.Current, 2);
        SwitchTo(host, ClipB);
        CheckB(host.Current, 2);
    }

    private static void BeyondEnd()
    {
        using var host = Open(ClipA, 3.5);
        host.Advance(1d / 60);
        CheckA(host.Current, 4);
        host.Advance(.05);
        Trace("tail-A", host.Current);
        CheckA(host.Current, 5.5);
        SwitchTo(host, ClipB);
        Trace("tail-A->B", host.Current);
        CheckB(host.Current, 5.5);
        host.Advance(.1);
        CheckB(host.Current, 8.5);
        SwitchTo(host, ClipA);
        CheckA(host.Current, 8.5);
        host.Switch(null);
        CheckPose(host.Current, 8.5, 0, 0, true, Vector3.Zero, 0, 0);
        host.SampleAt(.5);
        SwitchTo(host, ClipB);
        CheckB(host.Current, .5);
        host.Reset();
        CheckB(host.Current, 0);
    }

    private static void ClockErrors()
    {
        using var host = Open(ClipA, 1.5);
        var held = host.Current;
        foreach (double bad in new[] { -.01, double.NaN, double.PositiveInfinity, 86401 })
        {
            Throws<ArgumentOutOfRangeException>(() => host.Advance(bad));
            Unchanged(held, host.Current);
        }
        Throws<ArgumentOutOfRangeException>(() => host.SampleAt(-1));
        Unchanged(held, host.Current);
        host.SampleAt(uint.MaxValue);
        Throws<ArgumentOutOfRangeException>(() => host.Advance(1d / 30));
        CheckA(host.Current, uint.MaxValue);
        host.SampleAt(.5);
        host.Advance(1d / 30);
        CheckA(host.Current, 1.5);

        using var unstable = Open(Fixtures.Overflow());
        var initial = unstable.Current;
        Throws<ArgumentException>(() => unstable.Advance(1d / 30));
        Unchanged(initial, unstable.Current);
        SwitchTo(unstable, ClipB);
        unstable.Advance(.05);
        CheckB(unstable.Current, 1.5);
    }

    private static void Isolation()
    {
        // 先完整运行并释放对照。两个实例都从同一套 F/A 字节独立创建。
        List<Pose> alone = [];
        using (var solo = Open(ClipA, .5))
        {
            alone.Add(solo.Current);
            solo.Advance(1d / 30); alone.Add(solo.Current);
            solo.Advance(.05); alone.Add(solo.Current);
            solo.Advance(.1); alone.Add(solo.Current);
            solo.SampleAt(.5); alone.Add(solo.Current);
        }

        using var left = Open(ClipA, 1.5);
        var prior = left.Current;
        using var right = Open(ClipA, .5);
        void Compare(int step, double source)
        {
            var actual = right.Current;
            var control = alone[step];
            CheckA(control, source);
            CheckA(actual, source);
            Equal(control.SourceFrame, actual.SourceFrame, "independent clock");
            Equal(control.Visible, actual.Visible, "independent visibility");
            Equal(control.Bones[0], actual.Bones[0], "independent pose");
            Equal(control.Channels.TextureFactors[0], actual.Channels.TextureFactors[0], "independent morph");
            Equal(true, control.Surface.Snapshot.Vertices.SequenceEqual(actual.Surface.Snapshot.Vertices), "surface values");
            Equal(true, control.Outline.Vertices.SequenceEqual(actual.Outline.Vertices), "outline values");
        }

        Compare(0, .5);
        Unchanged(prior, left.Current);
        right.Advance(1d / 30);
        Compare(1, 1.5);
        Unchanged(prior, left.Current);
        Equal(false, prior.Surface.Snapshot.IsDeferredDeformationMaterialized, "independent first read");
        var paused = right.Current;
        Throws<ArgumentException>(() => SwitchTo(left, Fixtures.Overflow()));
        Unchanged(paused, right.Current);
        SwitchTo(left, ClipB);
        CheckB(left.Current, 1.5);
        Unchanged(paused, right.Current);
        Compare(1, 1.5);
        right.Advance(.05);
        Compare(2, 3);
        CheckB(left.Current, 1.5);
        var atThree = right.Current;
        left.Reset();
        CheckB(left.Current, 0);
        Unchanged(atThree, right.Current);
        Compare(2, 3);
        left.Dispose();
        Throws<ObjectDisposedException>(() => _ = left.Current);
        Unchanged(atThree, right.Current);
        Compare(2, 3);
        right.Advance(.1);
        Compare(3, 6);
        Trace("right-after-left-dispose", right.Current);
        right.SampleAt(.5);
        Compare(4, .5);
        CheckA(prior, 1.5);
        CheckA(paused, 1.5);
    }

    private static void DisposeHost()
    {
        using var host = Open(ClipA, 1.5);
        var previous = host.Current;
        SwitchTo(host, ClipB);
        var last = host.Current;
        host.Dispose();
        host.Dispose();
        Throws<ObjectDisposedException>(() => _ = host.Current);
        Throws<ObjectDisposedException>(() => host.Advance(0));
        Throws<ObjectDisposedException>(() => host.SampleAt(0));
        Throws<ObjectDisposedException>(() => host.Reset());
        using var untouched = Read(ClipA);
        Throws<ObjectDisposedException>(() => host.Switch(untouched));
        Equal(0L, untouched.Position, "disposed host never reads replacement");
        Equal(false, previous.Surface.Snapshot.IsDeferredDeformationMaterialized, "original still lazy");
        Equal(false, last.Surface.Snapshot.IsDeferredDeformationMaterialized, "replacement still lazy");
        CheckA(previous, 1.5);
        CheckB(last, 1.5);
    }
}
