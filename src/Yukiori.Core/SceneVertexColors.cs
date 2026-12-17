// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Core;

/// <summary>
/// Immutable vertex-order RGBA vertex color stream (e.g. from PMX 2.1 VertexColor / UV1).
/// Absence of authored vertex colors is represented by null; renderers gracefully fall back to white (1,1,1,1).
/// </summary>
public sealed class SceneVertexColors
{
    private readonly Vector4[] vertices;
    public ReadOnlySpan<Vector4> Vertices => vertices;

    public SceneVertexColors(ReadOnlySpan<Vector4> vertices)
    {
        foreach (var color in vertices)
            if (!Finite(color))
                throw new ArgumentException("Vertex colors must be finite.", nameof(vertices));
        this.vertices = vertices.ToArray();
    }

    private static bool Finite(Vector4 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z) && float.IsFinite(value.W);
}
