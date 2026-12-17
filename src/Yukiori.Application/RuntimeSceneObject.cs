// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;

namespace Yukiori.Application;

/// <summary>
/// Runtime-neutral immutable scene object descriptor. Carries only identity, diagnostic name,
/// shading role, immutable rest-pose source frame and world placement; omits editor-only
/// fields such as SourcePath, NameFollowsSource, selection and undo history.
/// </summary>
internal sealed record RuntimeSceneObject(
    Guid Id,
    string Name,
    ModelRole Role,
    OriginalFrameScene Source,
    Vector3 Position,
    Quaternion Rotation,
    float Scale)
{
    public Matrix4x4 World =>
        Matrix4x4.CreateScale(Scale)
        * Matrix4x4.CreateFromQuaternion(Rotation)
        * Matrix4x4.CreateTranslation(Position);

    public string Key => "scene-object:" + Id.ToString("D");

    internal static void ValidateTransform(Vector3 position, Quaternion rotation, float scale)
    {
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z)
            || !float.IsFinite(scale) || scale <= 0
            || !float.IsFinite(rotation.LengthSquared())
            || MathF.Abs(rotation.LengthSquared() - 1f) > 1e-4f)
            throw new ArgumentOutOfRangeException(nameof(position));
    }

    internal static void ValidateCommon(RuntimeSceneObject item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Id == Guid.Empty)
            throw new ArgumentException("A runtime scene object requires a non-empty identity.", nameof(item));
        ArgumentException.ThrowIfNullOrWhiteSpace(item.Name);
        if (item.Source?.Outline is null || !Enum.IsDefined(item.Role))
            throw new ArgumentException("A runtime scene object requires a source frame with outline geometry and a valid role.", nameof(item));
        if (item.Source.Surface.Snapshot.HasDynamicVertices)
            throw new ArgumentException("Animation requires static source assets, not a previously sampled pose.", "objects");
        ValidateTransform(item.Position, item.Rotation, item.Scale);
    }
}
