using System.Numerics;

namespace Mmd.Modern.Core;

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
