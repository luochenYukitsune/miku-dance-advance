// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application.MotionEditing;
using Yukiori.Core;
using Yukiori.Formats;

namespace Yukiori.Application;

/// <summary>Immutable inputs retained at one accessory sample. Source remains unmodified;
/// SourceGeometry shares its local streams and raw materials with the resolved World applied once.
/// Hidden samples retain these inputs independently of their empty drawable Frame.</summary>
public sealed class PmmAccessorySampleInputs
{
    public double SourceFrame { get; }
    public bool IsSavedPose { get; }
    public PmmAccessoryPose Pose { get; }
    public OriginalFrameScene Source { get; }
    public SceneSnapshot SourceGeometry { get; }
    public Matrix4x4 ParentWorld { get; }
    public Matrix4x4 World { get; }
    /// <summary>The original parsed .x document when supplied by prepared playback.
    /// Standalone neutral-frame sampling cannot reconstruct this format provenance.</summary>
    public XTextDocument? Document { get; }

    internal PmmAccessorySampleInputs(double sourceFrame, bool isSavedPose, PmmAccessoryPose pose,
        OriginalFrameScene source, Matrix4x4 parentWorld, Matrix4x4 world)
        : this(sourceFrame, isSavedPose, pose, source, source.Surface.Snapshot.WithWorld(world), parentWorld, world, null) { }

    private PmmAccessorySampleInputs(double sourceFrame, bool isSavedPose, PmmAccessoryPose pose,
        OriginalFrameScene source, SceneSnapshot sourceGeometry, Matrix4x4 parentWorld, Matrix4x4 world,
        XTextDocument? document)
    {
        SourceFrame = sourceFrame; IsSavedPose = isSavedPose; Pose = pose; Source = source;
        SourceGeometry = sourceGeometry; ParentWorld = parentWorld; World = world; Document = document;
    }

    internal PmmAccessorySampleInputs WithDocument(XTextDocument? document)
        => ReferenceEquals(Document, document) ? this
            : new(SourceFrame, IsSavedPose, Pose, Source, SourceGeometry, ParentWorld, World, document);
}
