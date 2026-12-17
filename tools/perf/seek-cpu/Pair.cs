// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using static SeekCpu;

internal static class Pair
{
    private const int Small = 1024, Large = 10923; // Triangle counts.
    private const string Preparation = "Yukiori.Application.ParallelControllerPreparation.Degree";
    private const string Skinning = "Yukiori.Animation.ParallelSkinning.Degree";
    private static readonly double[] Frames = [0, 7.5, 15, 22.5, 30];
    private sealed record Actor(bool B, EditableSceneObject Item, SceneActorMotion Motion, int Count);
    private sealed record Saved(OriginalFrameScene Scene, IReadOnlyList<Matrix4x4>[] Bones);
    private sealed record Row(double Frame, string First, string? Second);

    private static Actor Create(bool b)
    {
        int triangles = b ? Large : Small;
        var model = Ball.CreatePoseGrid(triangles);
        uint[] keys = [0, 15, 30];
        float start = b ? -.25f : 0, peak = b ? -.75f : .25f;
        var motion = new VmdMotion
        {
            ModelName = model.Name,
            BoneKeyframes = keys.Select(f => new VmdBoneKeyframe
            {
                BoneName = "root", Frame = f,
                Translation = new(f == 15 ? peak : start, 0, 0)
            }).ToArray(),
            MorphKeyframes = keys.Select(f => new VmdMorphKeyframe
            {
                MorphName = "lift", Frame = f, Weight = (f == 15) != b ? .25f : 0
            }).ToArray()
        };
        var (surface, outline) = PmxCharacterLoader.PrepareRestPose(model);
        var rest = new OriginalFrameScene(surface, outline,
            new(Vector4.Zero, Matrix4x4.Identity, new(0, 0, 10), 30, 1),
            materials: PmxOriginalFrameAdapter.FromMaterials(model));
        var id = new Guid(b ? 2 : 1, 0, 0, new byte[8]);
        string name = b ? "B" : "A";
        var item = new EditableSceneObject(id, name, name + ".pmx", ModelRole.Character, rest,
            b ? new(512, -16, 4) : new(-32, 2, 1),
            b ? new(.5f, .5f, .5f, .5f) : Quaternion.Identity, b ? 2 : 1);
        return new(b, item, new(id, model, motion, PhysicsEnabled: false), 3 * triangles);
    }

    private static string CheckPart(ReadOnlySpan<SceneVertex> part, Matrix4x4 bone, bool b, double frame)
    {
        float q = (float)((15 - Math.Abs(frame - 15)) / 60);
        float dx = b ? -.25f - 2 * q : q;
        float lift = b ? .25f - q : q;
        Matrix4x4 root = b
            ? new(0,2,0,0, 0,0,2,0, 2,0,0,0, 512,2*dx-16,20,1)
            : Matrix4x4.CreateTranslation(dx - 32, 10, 1);
        Require(bone == root, "Placed root");
        for (int i = 0; i < part.Length; i++)
        {
            var expected = Pose.ExpectedVertex(i, dx, i == part.Length - 1 ? lift : 0);
            // Invert the placement independently. B cycles the axes and doubles lengths.
            var p = part[i].Position;
            var local = b ? new Vector3((p.Y + 16) / 2, (p.Z - 4) / 2, (p.X - 512) / 2)
                          : new Vector3(p.X + 32, p.Y - 2, p.Z - 1);
            if (local != expected.Position || part[i].Normal != (b ? Vector3.UnitX : Vector3.UnitZ) ||
                part[i].Uv != expected.Uv)
                throw new InvalidOperationException($"Frame {frame}, actor {(b ? "B" : "A")}, vertex {i}");
        }
        return Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(part)));
    }

    private static Row Inspect(Saved saved, Actor[] actors, double frame, SceneVertex[] buffer)
    {
        var snapshot = saved.Scene.Surface.Snapshot;
        Require(snapshot.World == Matrix4x4.Identity && !snapshot.HasDeferredDeformation &&
                snapshot.VertexCount == buffer.Length && snapshot.Indices.Length == buffer.Length &&
                saved.Scene.Materials.Count == actors.Length, "Immediate layout");
        if (actors.Any(a => a.B)) Require(snapshot.VertexChunkCount > 1, "Large grid chunks");
        Array.Clear(buffer);
        snapshot.CopyVertices(0, buffer);
        int offset = 0;
        var hashes = new string[actors.Length];
        for (int j = 0; j < actors.Length; j++)
        {
            var actor = actors[j];
            Require(saved.Scene.Materials[j].LightReceiverObjectId == actor.Item.Id, "Material owner");
            var part = buffer.AsSpan(offset, actor.Count);
            Require(snapshot.GetVertex(offset) == part[0] &&
                    snapshot.GetVertex(offset + part.Length - 1) == part[^1], "Segment endpoints");
            hashes[j] = CheckPart(part, saved.Bones[j].Single(), actor.B, frame);
            offset += part.Length;
        }
        return new(frame, hashes[0], hashes.ElementAtOrDefault(1));
    }

    private static Row[] Run(CancellationToken token, params Actor[] actors)
    {
        var buffer = new SceneVertex[actors.Sum(a => a.Count)];
        var saved = new Saved[Frames.Length];
        var rows = new Row[Frames.Length];
        // Supply motions in reverse order so that a positional binding cannot pass.
        var session = new SceneAnimationSession(actors.Select(a => a.Item), actors.Reverse().Select(a => a.Motion),
            _ => throw new InvalidOperationException("Unexpected backend"), cancellationToken: token)
            { DeferVertexSkinningToRenderer = false };
        using (session)
        {
            Require(!session.DeferVertexSkinningToRenderer && session.DurationFrames == Frames[^1], "Configuration");
            for (int k = 0; k < Frames.Length; k++)
            {
                var scene = k == 0 ? session.Frame : session.Advance(.25, token);
                Require(!session.IsFaulted && session.CurrentFrame == Frames[k] &&
                        session.Actors.Count == actors.Length, "Scene frame");
                for (int j = 0; j < actors.Length; j++)
                {
                    var state = session.Actors[j];
                    Require(state.ObjectId == actors[j].Item.Id && state.HasMotion && state.Visible &&
                            state.MorphsEnabled && state.LocalFrame == Frames[k] && !state.SupportsPhysics &&
                            !state.PhysicsEnabled && state.PhysicsBackend == null, "Actor state");
                }
                saved[k] = new(scene, actors.Select(a => session.GetBoneWorldMatrices(a.Item.Id)).ToArray());
                rows[k] = Inspect(saved[k], actors, Frames[k], buffer);
                if (k > 0) Require(Inspect(saved[k - 1], actors, Frames[k - 1], buffer) == rows[k - 1], "Previous frame");
            }
        }
        Require(session.CleanupDiagnostics.Count == 0, "Cleanup");
        try { session.Advance(.25); throw new InvalidOperationException("Advanced after disposal"); }
        catch (ObjectDisposedException) { }
        for (int k = saved.Length - 1; k >= 0; k--)
            Require(Inspect(saved[k], actors, Frames[k], buffer) == rows[k], "Retained frame");
        return rows;
    }

    private static Row[] Compare(CancellationToken token)
    {
        var a = Run(token, Create(false));
        var b = Run(token, Create(true));
        var ab = Run(token, Create(false), Create(true));
        var ba = Run(token, Create(true), Create(false));
        for (int k = 0; k < Frames.Length; k++)
        {
            Require(ab[k].First == a[k].First && ab[k].Second == b[k].First &&
                    ba[k].First == b[k].First && ba[k].Second == a[k].First, "Single and paired vertices");
        }
        return ab;
    }

    public static object Check()
    {
        Require(AppContext.GetData(Preparation) == null && AppContext.GetData(Skinning) == null, "Degree override");
        using var source = new CancellationTokenSource();
        Row[] serial;
        try
        {
            AppContext.SetData(Preparation, 1);
            AppContext.SetData(Skinning, 1);
            serial = Compare(source.Token);
        }
        finally
        {
            AppContext.SetData(Skinning, null);
            AppContext.SetData(Preparation, null);
        }
        var normal = Compare(CancellationToken.None);
        Require(serial.SequenceEqual(normal), "Serial and default vertices");
        return new { mode = "pair", vertices = new { a = 3 * Small, b = 3 * Large }, serial, @default = normal };
    }
}
