// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Yukiori.Animation;
using Yukiori.Application;
using Yukiori.Core;

namespace CpuSample;

// 保存产品发布的只读值和引用。读取骨、显隐和通道不触发顶点求值。
public sealed record Pose(
    double SourceFrame, uint DurationFrames, bool Visible,
    IReadOnlyList<Matrix4x4> Bones, CharacterMorphChannels Channels,
    OriginalStyleScene Surface, OriginalOutlineData Outline)
{
    public double LocalFrame => Math.Min(SourceFrame, DurationFrames);
}

// 每个实例由调用方串行驱动。只借用 VMD 流，缓存自己的 PMX 字节，便于按同一模型重绑。
public sealed class CharacterHost : IDisposable
{
    private byte[] model;
    private CharacterAnimationController? active;
    private double sourceFrame;

    public CharacterHost(ReadOnlySpan<byte> pmx, Stream? vmd = null, double startFrame = 0)
    {
        model = pmx.ToArray();
        active = Prepare(vmd, startFrame);
        sourceFrame = startFrame;
    }

    private CharacterAnimationController Active =>
        active ?? throw new ObjectDisposedException(nameof(CharacterHost));

    private CharacterAnimationController Prepare(Stream? vmd, double frame)
    {
        using var pmx = new MemoryStream(model, writable: false);
        var next = PmxCharacterLoader.Load(pmx, vmd);
        try
        {
            next.SampleAt(frame);
            return next;
        }
        catch
        {
            next.Dispose();
            throw;
        }
    }

    public Pose Current
    {
        get
        {
            var actor = Active;
            var (surface, outline) = actor.CurrentSample;
            return new(sourceFrame, actor.DurationFrames, actor.IsVisible,
                actor.BoneWorldMatrices, actor.MorphChannels, surface, outline);
        }
    }

    public void SampleAt(double frame)
    {
        Active.SampleAt(frame);
        sourceFrame = frame;
    }

    public void Advance(double elapsedSeconds)
    {
        var actor = Active;
        double target = sourceFrame + elapsedSeconds * FramePlaybackClock.FramesPerSecond;
        // Advance 能接受超出 uint 的有限目标，后续绝对定位和换片却不能。
        if (target > uint.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(elapsedSeconds));
        actor.Advance(target, elapsedSeconds, applyImpulses: false);
        sourceFrame = target;
    }

    public void Reset()
    {
        Active.ResetPhysics(0);
        sourceFrame = 0;
    }

    public void Switch(Stream? vmd)
    {
        var previous = Active;
        active = Prepare(vmd, sourceFrame);
        previous.Dispose();
    }

    public void Dispose()
    {
        var previous = active;
        active = null;
        model = [];
        previous?.Dispose();
    }
}
