// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;

internal static class Load
{
    private const int Triangles = 10923;
    private const int Count = 3 * Triangles; // Last face crosses index 32767.

    public static object Check()
    {
        var (pmx, vmd) = Pose.CreateInput(Triangles);
        return new
        {
            mode = "load", vertices = Count, triangles = Triangles,
            model = Convert.ToHexString(SHA256.HashData(pmx)),
            motion = Convert.ToHexString(SHA256.HashData(vmd)),
            seekable = Run(pmx, vmd, false), segmented = Run(pmx, vmd, true),
            truncated = CheckTruncation(pmx, vmd)
        };
    }

    private static void Require(bool ok, string stage)
    {
        if (!ok) throw new InvalidDataException(stage);
    }

    private static MemoryStream Prefixed(byte[] bytes) => new([0, .. bytes], writable: false) { Position = 1 };

    private static void CheckEnd(Stream input)
    {
        Require(input.CanRead && input.ReadByte() == -1, "Caller stream not open at end");
        if (input is ShortInput source) Require(source.Split, "No short read");
    }

    private static void CheckModel(PmxModel model)
    {
        Require(model.Header.VertexIndexSize == 4 && model.Vertices.Count == Count &&
                model.Faces.Count == Triangles && model.Faces[^1] == new PmxTriangle(Count - 3, Count - 2, Count - 1) &&
                model.Vertices[^1].Position == Pose.Expected(Count - 1, 0, Count).Position &&
                model.Morphs.Single().PositionOffsets.Single() == new PmxMorph.PositionOffset(Count - 1, Vector3.UnitZ),
                "PMX tail");
    }

    private static object Run(byte[] pmx, byte[] vmd, bool segmented)
    {
        var options = new PmxReadOptions { MaxInputBytes = pmx.Length };
        using Stream body = segmented ? new ShortInput(pmx) : Prefixed(pmx);
        // Rewind the seekable input. A forward-only reader needs a separate copy of the cursor.
        using var first = segmented ? new ShortInput(pmx) : null;
        Stream input = first ?? body;
        CheckModel(PmxReader.Read(input, options));
        CheckEnd(input);
        if (!segmented) input.Position = 1;
        using Stream motion = segmented ? new ShortInput(vmd) : Prefixed(vmd);
        using var actor = PmxCharacterLoader.Load(body, motion, pmxOptions: options);
        CheckEnd(body);
        CheckEnd(motion);
        body.Dispose();
        motion.Dispose();
        return CheckSamples(actor, pmx.Length, vmd.Length);
    }

    private static object CheckSamples(CharacterAnimationController actor, int pmxBytes, int vmdBytes)
    {
        Require(actor.BoneWorldMatrices.Count == 0 && !actor.PhysicsEnabled && actor.UsesDeferredVertexSkinning &&
                actor.DurationFrames == 4 && actor.MatchedMorphTrackCount == 1, "Load state");

        var old = actor.SampleAt(1.5);
        var snapshot = old.Surface.Snapshot;
        Require(actor.BoneWorldMatrices.Single() == Matrix4x4.CreateTranslation(1.5f, 8, 0), "Retained root");
        var next = actor.SampleAt(4).Surface.Snapshot;
        Require(actor.BoneWorldMatrices.Single() == Matrix4x4.CreateTranslation(4, 8, 0), "Successor root");
        Require(snapshot.VertexCount == Count && next.VertexCount == Count &&
                snapshot.Indices.Length == Count && snapshot.Indices[^3..].SequenceEqual([(uint)Count - 3, (uint)Count - 2, (uint)Count - 1]) &&
                ReferenceEquals(old.Outline.DeferredSurface, snapshot), "Loaded topology");
        var tail = next.GetVertex(Count - 1);
        Require(tail == Pose.Expected(Count - 1, 4, Count), "Successor");
        actor.Dispose();

        Require(!snapshot.IsDeferredDeformationMaterialized && snapshot.WholeDeformation?.IsMaterialized == false,
                "Premature read");
        var edge = old.Outline.Vertices[Count - 1];
        Require(snapshot.IsDeferredDeformationMaterialized && edge.Position == Pose.Expected(Count - 1, 1.5f, Count).Position &&
                edge.Normal == Vector3.UnitZ, "Retained outline");
        for (int i = 0; i < Count; i++)
            if (snapshot.GetVertex(i) != Pose.Expected(i, 1.5f, Count))
                throw new InvalidDataException($"Retained vertex {i}");
        return new { pmxBytes, vmdBytes, successorZ = tail.Position.Z, retainedZ = edge.Position.Z };
    }

    private static object CheckTruncation(byte[] pmx, byte[] vmd)
    {
        // PMX 2.0 with no joints ends with the 32-bit joint count.
        using var input = Prefixed(pmx[..^1]);
        using var motion = new ShortInput(vmd);
        try
        {
            using var unexpected = PmxCharacterLoader.Load(input, motion);
            throw new InvalidDataException("Accepted truncated PMX");
        }
        catch (PmxFormatException e)
        {
            Require(e.Field == "joints.count" && e.Offset == pmx.Length - sizeof(int), "Truncated PMX location");
            Require(input.CanRead && motion.CanRead && !motion.ReadAttempted, "Failure consumed VMD or closed input");
            return new { field = e.Field, offset = e.Offset, motionRead = motion.ReadAttempted };
        }
    }

    private sealed class ShortInput(byte[] bytes) : Stream
    {
        private int offset;
        private bool closed;
        public bool ReadAttempted { get; private set; }
        public bool Split { get; private set; }
        public override bool CanRead => !closed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int start, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override int Read(byte[] buffer, int start, int count) => Read(buffer.AsSpan(start, count));
        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            ReadAttempted = true;
            int available = Math.Min(buffer.Length, bytes.Length - offset);
            int n = Math.Min(7, available);
            Split |= n < available;
            bytes.AsSpan(offset, n).CopyTo(buffer);
            offset += n;
            return n;
        }
        protected override void Dispose(bool disposing)
        {
            closed = true;
            base.Dispose(disposing);
        }
    }
}
