// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Security.Cryptography;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;

namespace CpuSample;

internal static class Example
{
    private const int Size = 65;

    private static OriginalFrameScene Scene(Pose pose)
    {
        // Use the actor's deformed triangle with an untextured red test material and a fixed camera.
        Vector3 focus = new(.25f, .5f, 0);
        var mesh = new SceneSnapshot(pose.Surface.Snapshot.Vertices, [0, 2, 1],
            [new("red", 0, 3, new(1, 0, 0, 1), Vector3.Zero, Vector3.Zero, 1)],
            camera: new(focus - 5 * Vector3.UnitZ, focus, Vector3.UnitY, 4, .1f, 20),
            lightDirection: -Vector3.UnitZ);
        var surface = new OriginalStyleScene(mesh, [new(Vector3.One)],
            new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp));
        return new(surface, options: new(OriginalAlphaBlendMode.Normal, true, false,
            PipelineMode: RenderPipelineMode.ModernV2));
    }

    internal static void Run()
    {
        using var motion = new MemoryStream(Fixtures.B());
        using var actor = new CharacterHost(Fixtures.Pmx(), motion);
        using var session = new D3D12FrameSession();
        var first = session.Capture(Scene(actor.Current), Size, Size).Rgba;
        if (session.ModernV2Statistics is null || session.IsWarp)
            throw new InvalidOperationException("Expected hardware Modern V2.");
        actor.SampleAt(4);
        var second = session.Capture(Scene(actor.Current), Size, Size).Rgba;
        // Pixel center is strictly inside the original triangle. After +4 Y even its bottom is outside.
        int center = Size * Size / 2 * 4;
        if (first.Length != Size * Size * 4 || second.Length != first.Length ||
            first[center] <= Math.Max(first[center + 1], first[center + 2]) ||
            !second.AsSpan(center, 4).SequenceEqual(second.AsSpan(0, 4)) ||
            !first.AsSpan(0, 4).SequenceEqual(second.AsSpan(0, 4)) ||
            first.AsSpan(center, 4).SequenceEqual(second.AsSpan(center, 4)))
            throw new InvalidOperationException("Unexpected offscreen coverage.");
        File.WriteAllBytes("frame.rgba", first);
        Console.WriteLine($"TRACE frame {Size}x{Size} {Convert.ToHexString(SHA256.HashData(first))}");
        session.Dispose();
        try { _ = session.PrewarmAsync(new()); }
        catch (ObjectDisposedException)
        {
            Console.WriteLine("PASS modern-coverage-release");
            return;
        }
        throw new InvalidOperationException("Disposed session still accepts work.");
    }
}
