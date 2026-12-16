// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.InteropServices;

namespace Yukiori.Core;

/// <summary>Independent format-neutral UV1..UV4 vectors, separate from the 32-byte base vertex.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct SceneAdditionalUvVertex(Vector4 Uv1, Vector4 Uv2, Vector4 Uv3, Vector4 Uv4);

/// <summary>Immutable vertex-order additional UV stream. Absence of additional channels is represented by null.</summary>
public sealed class SceneAdditionalUvs
{
    private readonly SceneAdditionalUvVertex[] vertices;
    public int ChannelCount { get; }
    public ReadOnlySpan<SceneAdditionalUvVertex> Vertices => vertices;

    /// <summary>Returns true when the 1-based additional UV channel (1..4) is populated in this stream.</summary>
    public bool HasChannel(int channelIndex) => channelIndex >= 1 && channelIndex <= ChannelCount;

    /// <summary>Reads the 1-based additional UV channel (1..4) for <paramref name="vertexIndex"/>,
    /// returning <see cref="Vector4.Zero"/> gracefully when the channel is absent.</summary>
    public Vector4 GetUv(int vertexIndex, int channelIndex)
    {
        if ((uint)vertexIndex >= (uint)vertices.Length)
            throw new ArgumentOutOfRangeException(nameof(vertexIndex));
        if (channelIndex is < 1 or > 4)
            throw new ArgumentOutOfRangeException(nameof(channelIndex), "Additional UV channel index must be between 1 and 4.");
        if (channelIndex > ChannelCount)
            return Vector4.Zero;
        ref readonly var row = ref vertices[vertexIndex];
        return channelIndex switch
        {
            1 => row.Uv1,
            2 => row.Uv2,
            3 => row.Uv3,
            _ => row.Uv4,
        };
    }

    public SceneAdditionalUvs(int channelCount, ReadOnlySpan<SceneAdditionalUvVertex> vertices)
    {
        if (channelCount is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(channelCount));
        foreach (var value in vertices)
            if (!Finite(value.Uv1) || !Finite(value.Uv2) || !Finite(value.Uv3) || !Finite(value.Uv4))
                throw new ArgumentException("Additional UV vectors must be finite.", nameof(vertices));
        ChannelCount = channelCount;
        this.vertices = vertices.ToArray();
    }

    private static bool Finite(Vector4 value) => float.IsFinite(value.X) && float.IsFinite(value.Y)
        && float.IsFinite(value.Z) && float.IsFinite(value.W);
}
