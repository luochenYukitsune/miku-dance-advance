// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using static SeekCpu;

internal static class Pose
{
    private const int Triangles = 1366; // 4096 vertices and a two-vertex tail.
    private const int Count = 3 * Triangles;
    private static readonly float[] Frames = [0, 1.5f, 1.5f, 4, .5f, 0];

    internal static (byte[] Pmx, byte[] Vmd) CreateInput(int triangles)
    {
        var model = Ball.CreatePoseGrid(triangles);
        var motion = new VmdMotion
        {
            ModelName = model.Name,
            BoneKeyframes = [
                new() { BoneName = "root", Frame = 0 },
                new() { BoneName = "root", Frame = 4, Translation = new(4, 0, 0) }
            ],
            MorphKeyframes = [
                new() { MorphName = "lift", Frame = 0, Weight = 0 },
                new() { MorphName = "lift", Frame = 4, Weight = 1 }
            ]
        };
        return (PmxWriter.ToBytes(model), VmdWriter.ToBytes(motion));
    }

    public static object Check()
    {
        var (pmx, vmd) = CreateInput(Triangles);
        return new
        {
            mode = "pose", vertices = Count,
            model = Convert.ToHexString(SHA256.HashData(pmx)),
            motion = Convert.ToHexString(SHA256.HashData(vmd)),
            poseOnly = Run(pmx, vmd, false), cpu = Run(pmx, vmd, true)
        };
    }

    private static void CheckPose(CharacterAnimationController actor, SceneSnapshot snapshot, float f)
    {
        Require(actor.BoneWorldMatrices.Single() == Matrix4x4.CreateTranslation(f, 8, 0), "Root");
        var deformation = snapshot.WholeDeformation ?? throw new InvalidOperationException("Expected deferred pose");
        Require(deformation.SkinMatrices.Length == 1 &&
                deformation.SkinMatrices[0] == Matrix4x4.CreateTranslation(f, 0, 0), "Skin");
        var morph = deformation.Morphs;
        if (morph == null || morph.Indices.IsEmpty) Require(f == 0, "Missing lift");
        else Require(morph.Indices.Length == 1 && morph.Indices[0] == Count - 1 &&
                     morph.Positions[0] == new Vector3(0, 0, f / 4), "Lift");
    }

    internal static SceneVertex Expected(int i, float f, int count = Count) => ExpectedVertex(i, f, i == count - 1 ? f / 4 : 0);

    internal static SceneVertex ExpectedVertex(int i, float dx, float z)
    {
        int x = 2 * (i / 3) + (i % 3 == 1 ? 1 : 0);
        int y = i % 3 == 2 ? 1 : 0;
        return new(new(x + dx, 8 + y, z), Vector3.UnitZ, new(x / 4096f, y));
    }

    private static void Read(SceneSnapshot snapshot, float f, SceneVertex[] buffer, long expectedTotal)
    {
        Require(snapshot.GetVertex(Count - 1) == Expected(Count - 1, f), "Tail");
        Require(snapshot.IsDeferredDeformationMaterialized && SceneDeformation.CpuMaterializations == expectedTotal,
                "First read");
        Require(snapshot.VertexChunkCount > 1 &&
                snapshot.GetVertexChunk(snapshot.VertexChunkCount - 1)[^1] == Expected(Count - 1, f), "Last chunk");
        // Clear the destination even for consecutive samples at the same frame.
        Array.Clear(buffer);
        snapshot.CopyVertices(0, buffer);
        for (int i = 0; i < Count; i++)
            if (buffer[i] != Expected(i, f)) throw new InvalidOperationException($"Frame {f}, vertex {i}");
        Require(SceneDeformation.CpuMaterializations == expectedTotal, "Repeated read");
    }

    private static object Run(byte[] pmx, byte[] vmd, bool consume)
    {
        var snapshots = new List<SceneSnapshot>();
        var rows = new List<object>();
        var buffer = new SceneVertex[Count];
        long start = SceneDeformation.CpuMaterializations;
        int expected = 0;
        using var model = new MemoryStream(pmx, writable: false);
        using var motion = new MemoryStream(vmd, writable: false);
        using (var actor = PmxCharacterLoader.Load(model, motion))
        {
            Require(!actor.PhysicsEnabled && !actor.SupportsPhysics && actor.UsesDeferredVertexSkinning &&
                    actor.DurationFrames == 4 && actor.MatchedMorphTrackCount == 1, "Configuration");
            for (int k = 0; k < Frames.Length; k++)
            {
                float frame = Frames[k];
                bool repeat = k > 0 && Frames[k - 1] == frame;
                var snapshot = actor.SampleAt(frame).Surface.Snapshot;
                Require(snapshot.VertexCount == Count && (k == 0 || ReferenceEquals(snapshot, snapshots[^1]) == repeat),
                        "Publication");
                CheckPose(actor, snapshot, frame);
                long atPose = SceneDeformation.CpuMaterializations - start;
                Require(atPose == expected && snapshot.IsDeferredDeformationMaterialized == (consume && repeat), "Pose read");
                if (consume)
                {
                    if (!repeat) expected++;
                    Read(snapshot, frame, buffer, start + expected);
                }
                snapshots.Add(snapshot);
                rows.Add(new { frame, repeat, rootX = actor.BoneWorldMatrices[0].M41, atPose,
                               after = SceneDeformation.CpuMaterializations - start });
            }
        }

        long closed = SceneDeformation.CpuMaterializations - start;
        Require(closed == expected, "Dispose");
        // A repeated frame shares a snapshot. In reverse order its later occurrence is read first.
        for (int k = Frames.Length - 1; k >= 0; k--)
        {
            if (!consume && (k == Frames.Length - 1 || Frames[k] != Frames[k + 1])) expected++;
            Read(snapshots[k], Frames[k], buffer, start + expected);
        }
        return new { rows, closed, retained = SceneDeformation.CpuMaterializations - start };
    }
}
