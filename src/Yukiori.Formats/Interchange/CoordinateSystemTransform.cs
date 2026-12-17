// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Formats.Interchange;

/// <summary>
/// Y-up coordinate system conventions encountered in 3D character and motion interchange.
/// Each convention defines handedness together with character-forward and character-left axes.
/// </summary>
public enum CoordinateSystemConvention
{
    /// <summary>
    /// MMD (PMX/PMD/VMD/DirectX): left-handed Y-up, character faces -Z, character's left is +X.
    /// </summary>
    MmdLeftHandedYUp = 0,

    /// <summary>
    /// glTF 2.0 and VRM 1.0: right-handed Y-up, character faces +Z, character's left is +X.
    /// </summary>
    GltfRightHandedYUp = 1,

    /// <summary>
    /// VRM 0.x: right-handed Y-up, character faces -Z, character's left is -X.
    /// </summary>
    Vrm0RightHandedYUp = 2,

    /// <summary>
    /// Unity: left-handed Y-up, character faces +Z, character's left is -X.
    /// </summary>
    UnityLeftHandedYUp = 3,
}

/// <summary>
/// Invertible linear coordinate-system and unit-scale transform between Y-up conventions
/// (e.g. glTF 2.0 / VRM right-handed Y-up in meters and MMD left-handed Y-up in MMD units).
/// </summary>
public sealed class CoordinateSystemTransform : IEquatable<CoordinateSystemTransform>
{
    /// <summary>
    /// Standard MMD scale factor: 1 meter = 12.5 MMD units (1 MMD unit = 0.08 meters).
    /// </summary>
    public const float DefaultMmdUnitsPerMeter = 12.5f;

    /// <summary>
    /// Reciprocal of <see cref="DefaultMmdUnitsPerMeter"/>: 1 MMD unit = 0.08 meters.
    /// </summary>
    public const float DefaultMetersPerMmdUnit = 1f / DefaultMmdUnitsPerMeter;

    private const double MinSquaredLength = 1e-24;

    private readonly double _unitScale;
    private readonly int _axisX;
    private readonly int _axisY;
    private readonly int _axisZ;
    private readonly int _quatX;
    private readonly int _quatY;
    private readonly int _quatZ;

    /// <summary>
    /// Identity transform in MMD left-handed Y-up space with unit scale 1.
    /// </summary>
    public static CoordinateSystemTransform Identity { get; } =
        new(CoordinateSystemConvention.MmdLeftHandedYUp, CoordinateSystemConvention.MmdLeftHandedYUp, 1.0);

    /// <summary>
    /// Default transform from glTF 2.0 / VRM 1.0 (right-handed Y-up, meters) to MMD (left-handed Y-up, MMD units).
    /// </summary>
    public static CoordinateSystemTransform GltfToMmdDefault { get; } = CreateGltfToMmd();

    /// <summary>
    /// Default transform from MMD (left-handed Y-up, MMD units) to glTF 2.0 / VRM 1.0 (right-handed Y-up, meters).
    /// </summary>
    public static CoordinateSystemTransform MmdToGltfDefault { get; } = CreateMmdToGltf();

    /// <summary>
    /// Default transform from VRM 0.x (right-handed Y-up, -Z forward, meters) to MMD (left-handed Y-up, MMD units).
    /// </summary>
    public static CoordinateSystemTransform Vrm0ToMmdDefault { get; } = CreateVrm0ToMmd();

    /// <summary>
    /// Default transform from MMD (left-handed Y-up, MMD units) to VRM 0.x (right-handed Y-up, -Z forward, meters).
    /// </summary>
    public static CoordinateSystemTransform MmdToVrm0Default { get; } = CreateMmdToVrm0();

    private CoordinateSystemTransform(
        CoordinateSystemConvention source,
        CoordinateSystemConvention target,
        double unitScale)
    {
        ValidatePositiveFiniteScale(unitScale, nameof(unitScale));

        Source = source;
        Target = target;
        _unitScale = unitScale;

        (int sx, int sy, int sz) = GetSemanticAxisSigns(source);
        (int tx, int ty, int tz) = GetSemanticAxisSigns(target);

        _axisX = sx * tx;
        _axisY = sy * ty;
        _axisZ = sz * tz;

        // For diagonal basis change C = diag(cx, cy, cz) with ci in {-1, +1},
        // similarity transform M' = C * M(q) * C corresponds to the Lie-group automorphism
        // q' = (cy*cz*x, cx*cz*y, cx*cy*z, w).
        _quatX = _axisY * _axisZ;
        _quatY = _axisX * _axisZ;
        _quatZ = _axisX * _axisY;
    }

    /// <summary>Source coordinate convention.</summary>
    public CoordinateSystemConvention Source { get; }

    /// <summary>Target coordinate convention.</summary>
    public CoordinateSystemConvention Target { get; }

    /// <summary>Positive linear scale factor applied to positions and translations (target units / source units).</summary>
    public float UnitScale => (float)_unitScale;

    /// <summary>Diagonal axis reflection signs (+1 or -1 per axis).</summary>
    public Vector3 AxisSigns => new(_axisX, _axisY, _axisZ);

    /// <summary>Whether the transform changes handedness (determinant of axis reflection matrix is -1).</summary>
    public bool FlipsHandedness => (_axisX * _axisY * _axisZ) < 0;

    /// <summary>Whether triangle index winding must be reversed to preserve outward face normals.</summary>
    public bool FlipsTriangleWinding => FlipsHandedness;

    /// <summary>Creates a transform between two Y-up conventions with an explicit positive unit scale.</summary>
    public static CoordinateSystemTransform Create(
        CoordinateSystemConvention source,
        CoordinateSystemConvention target,
        float unitScale = 1f)
    {
        ValidatePositiveFiniteScale(unitScale, nameof(unitScale));
        return new CoordinateSystemTransform(source, target, unitScale);
    }

    /// <summary>Creates a transform from glTF 2.0 (right-handed Y-up, +Z forward) to MMD (left-handed Y-up, -Z forward).</summary>
    public static CoordinateSystemTransform CreateGltfToMmd(float mmdUnitsPerMeter = DefaultMmdUnitsPerMeter)
    {
        ValidatePositiveFiniteScale(mmdUnitsPerMeter, nameof(mmdUnitsPerMeter));
        return new CoordinateSystemTransform(
            CoordinateSystemConvention.GltfRightHandedYUp,
            CoordinateSystemConvention.MmdLeftHandedYUp,
            mmdUnitsPerMeter);
    }

    /// <summary>Creates a transform from MMD (left-handed Y-up, -Z forward) to glTF 2.0 (right-handed Y-up, +Z forward).</summary>
    public static CoordinateSystemTransform CreateMmdToGltf(float mmdUnitsPerMeter = DefaultMmdUnitsPerMeter)
    {
        ValidatePositiveFiniteScale(mmdUnitsPerMeter, nameof(mmdUnitsPerMeter));
        return new CoordinateSystemTransform(
            CoordinateSystemConvention.MmdLeftHandedYUp,
            CoordinateSystemConvention.GltfRightHandedYUp,
            1.0 / mmdUnitsPerMeter);
    }

    /// <summary>Creates a transform from VRM 1.0 (glTF 2.0 +Z forward convention) to MMD.</summary>
    public static CoordinateSystemTransform CreateVrm1ToMmd(float mmdUnitsPerMeter = DefaultMmdUnitsPerMeter) =>
        CreateGltfToMmd(mmdUnitsPerMeter);

    /// <summary>Creates a transform from MMD to VRM 1.0 (glTF 2.0 +Z forward convention).</summary>
    public static CoordinateSystemTransform CreateMmdToVrm1(float mmdUnitsPerMeter = DefaultMmdUnitsPerMeter) =>
        CreateMmdToGltf(mmdUnitsPerMeter);

    /// <summary>Creates a transform from VRM 0.x (right-handed Y-up, -Z forward) to MMD.</summary>
    public static CoordinateSystemTransform CreateVrm0ToMmd(float mmdUnitsPerMeter = DefaultMmdUnitsPerMeter)
    {
        ValidatePositiveFiniteScale(mmdUnitsPerMeter, nameof(mmdUnitsPerMeter));
        return new CoordinateSystemTransform(
            CoordinateSystemConvention.Vrm0RightHandedYUp,
            CoordinateSystemConvention.MmdLeftHandedYUp,
            mmdUnitsPerMeter);
    }

    /// <summary>Creates a transform from MMD to VRM 0.x (right-handed Y-up, -Z forward).</summary>
    public static CoordinateSystemTransform CreateMmdToVrm0(float mmdUnitsPerMeter = DefaultMmdUnitsPerMeter)
    {
        ValidatePositiveFiniteScale(mmdUnitsPerMeter, nameof(mmdUnitsPerMeter));
        return new CoordinateSystemTransform(
            CoordinateSystemConvention.MmdLeftHandedYUp,
            CoordinateSystemConvention.Vrm0RightHandedYUp,
            1.0 / mmdUnitsPerMeter);
    }

    /// <summary>Returns the exact inverse transform from <see cref="Target"/> back to <see cref="Source"/>.</summary>
    public CoordinateSystemTransform Inverse() =>
        new(Target, Source, 1.0 / _unitScale);

    /// <summary>Transforms a 3D position with axis mapping and unit scaling.</summary>
    public Vector3 TransformPosition(Vector3 position)
    {
        ValidateFinite(position, nameof(position));
        var result = new Vector3(
            (float)(position.X * _axisX * _unitScale),
            (float)(position.Y * _axisY * _unitScale),
            (float)(position.Z * _axisZ * _unitScale));
        EnsureFiniteOutput(result, nameof(position));
        return result;
    }

    /// <summary>Transforms a 3D translation delta with axis mapping and unit scaling.</summary>
    public Vector3 TransformTranslation(Vector3 translation) => TransformPosition(translation);

    /// <summary>Transforms a 3D direction vector with axis mapping only (preserving length).</summary>
    public Vector3 TransformDirection(Vector3 direction)
    {
        ValidateFinite(direction, nameof(direction));
        return new Vector3(
            direction.X * _axisX,
            direction.Y * _axisY,
            direction.Z * _axisZ);
    }

    /// <summary>
    /// Transforms a surface normal vector and normalizes it to unit length.
    /// Rejects non-finite or degenerate near-zero normals rather than emitting NaN.
    /// </summary>
    public Vector3 TransformNormal(Vector3 normal)
    {
        ValidateFinite(normal, nameof(normal));
        double nx = normal.X * _axisX;
        double ny = normal.Y * _axisY;
        double nz = normal.Z * _axisZ;
        double lengthSq = nx * nx + ny * ny + nz * nz;
        if (!double.IsFinite(lengthSq) || lengthSq <= MinSquaredLength)
            throw new ArgumentException("Normal vector must be finite and non-zero.", nameof(normal));

        double invLength = 1.0 / Math.Sqrt(lengthSq);
        return new Vector3((float)(nx * invLength), (float)(ny * invLength), (float)(nz * invLength));
    }

    /// <summary>
    /// Transforms a glTF-style tangent vector (normalized XYZ tangent direction + W bitangent handedness sign, which must be +1 or -1).
    /// When handedness flips, W is negated so the reconstructed bitangent direction remains consistent.
    /// </summary>
    public Vector4 TransformTangent(Vector4 tangent)
    {
        if (!float.IsFinite(tangent.X) || !float.IsFinite(tangent.Y) || !float.IsFinite(tangent.Z) || !float.IsFinite(tangent.W))
            throw new ArgumentException("Tangent components must be finite.", nameof(tangent));
        if (tangent.W is not (-1f or 1f))
            throw new ArgumentException("Tangent handedness sign W must be +1 or -1.", nameof(tangent));

        Vector3 dir = TransformNormal(new Vector3(tangent.X, tangent.Y, tangent.Z));
        float w = FlipsHandedness ? -tangent.W : tangent.W;
        return new Vector4(dir, w);
    }

    /// <summary>
    /// Transforms a rotation quaternion via change-of-basis similarity and normalizes it to unit length.
    /// Rejects non-finite or zero quaternions rather than emitting NaN.
    /// </summary>
    public Quaternion TransformRotation(Quaternion rotation)
    {
        Quaternion normalized = NormalizeFiniteQuaternion(rotation, nameof(rotation));
        return new Quaternion(
            normalized.X * _quatX,
            normalized.Y * _quatY,
            normalized.Z * _quatZ,
            normalized.W);
    }

    /// <summary>
    /// Transforms a single triangle's vertex indices, swapping the second and third indices
    /// when <see cref="FlipsTriangleWinding"/> is true so outward normals are preserved.
    /// </summary>
    public (int A, int B, int C) TransformTriangleIndices(int a, int b, int c)
    {
        if (a < 0) throw new ArgumentOutOfRangeException(nameof(a), a, "Triangle vertex index must be non-negative.");
        if (b < 0) throw new ArgumentOutOfRangeException(nameof(b), b, "Triangle vertex index must be non-negative.");
        if (c < 0) throw new ArgumentOutOfRangeException(nameof(c), c, "Triangle vertex index must be non-negative.");

        return FlipsTriangleWinding ? (a, c, b) : (a, b, c);
    }

    /// <summary>
    /// Copies a triangle index buffer from <paramref name="source"/> to <paramref name="destination"/>,
    /// flipping each triangle's winding when <see cref="FlipsTriangleWinding"/> is true.
    /// Validates all indices before writing and safely handles overlapping spans.
    /// </summary>
    public void TransformTriangleIndices(ReadOnlySpan<int> source, Span<int> destination)
    {
        if (source.Length % 3 != 0)
            throw new ArgumentException("Triangle index count must be a multiple of 3.", nameof(source));
        if (destination.Length < source.Length)
            throw new ArgumentException("Destination span is shorter than source triangle index span.", nameof(destination));

        ValidateNonNegativeTriangleIndices(source, nameof(source));

        if (source.IsEmpty)
            return;

        bool flip = FlipsTriangleWinding;
        bool copyBackward = source.Overlaps(destination.Slice(0, source.Length), out int elementOffset)
            && elementOffset > 0;

        if (copyBackward)
        {
            for (int i = source.Length - 3; i >= 0; i -= 3)
            {
                int a = source[i];
                int b = source[i + 1];
                int c = source[i + 2];
                destination[i] = a;
                destination[i + 1] = flip ? c : b;
                destination[i + 2] = flip ? b : c;
            }
        }
        else
        {
            for (int i = 0; i < source.Length; i += 3)
            {
                int a = source[i];
                int b = source[i + 1];
                int c = source[i + 2];
                destination[i] = a;
                destination[i + 1] = flip ? c : b;
                destination[i + 2] = flip ? b : c;
            }
        }
    }

    /// <summary>
    /// Transforms a triangle index buffer in place, flipping each triangle's winding when
    /// <see cref="FlipsTriangleWinding"/> is true. Validates all indices before mutating any element.
    /// </summary>
    public void TransformTriangleIndicesInPlace(Span<int> indices)
    {
        if (indices.Length % 3 != 0)
            throw new ArgumentException("Triangle index count must be a multiple of 3.", nameof(indices));

        ValidateNonNegativeTriangleIndices(indices, nameof(indices));

        if (!FlipsTriangleWinding)
            return;

        for (int i = 0; i < indices.Length; i += 3)
        {
            (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
        }
    }

    /// <summary>
    /// Transforms a row-vector affine/TRS 4x4 matrix by similarity S^-1 * M * S,
    /// where S applies axis reflection and unit scaling.
    /// </summary>
    public Matrix4x4 TransformMatrix(Matrix4x4 matrix)
    {
        ValidateFinite(matrix, nameof(matrix));

        double invScale = 1.0 / _unitScale;
        var result = new Matrix4x4(
            (float)(matrix.M11 * _axisX * _axisX),
            (float)(matrix.M12 * _axisX * _axisY),
            (float)(matrix.M13 * _axisX * _axisZ),
            (float)(matrix.M14 * _axisX * invScale),

            (float)(matrix.M21 * _axisY * _axisX),
            (float)(matrix.M22 * _axisY * _axisY),
            (float)(matrix.M23 * _axisY * _axisZ),
            (float)(matrix.M24 * _axisY * invScale),

            (float)(matrix.M31 * _axisZ * _axisX),
            (float)(matrix.M32 * _axisZ * _axisY),
            (float)(matrix.M33 * _axisZ * _axisZ),
            (float)(matrix.M34 * _axisZ * invScale),

            (float)(matrix.M41 * _axisX * _unitScale),
            (float)(matrix.M42 * _axisY * _unitScale),
            (float)(matrix.M43 * _axisZ * _unitScale),
            matrix.M44);

        EnsureFiniteOutput(result, nameof(matrix));
        return result;
    }

    /// <inheritdoc />
    public bool Equals(CoordinateSystemTransform? other) =>
        other is not null
        && Source == other.Source
        && Target == other.Target
        && _unitScale.Equals(other._unitScale);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is CoordinateSystemTransform other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Source, Target, _unitScale);

    internal static Quaternion NormalizeFiniteQuaternion(Quaternion rotation, string paramName)
    {
        if (!float.IsFinite(rotation.X) || !float.IsFinite(rotation.Y)
            || !float.IsFinite(rotation.Z) || !float.IsFinite(rotation.W))
        {
            throw new ArgumentException("Quaternion components must be finite.", paramName);
        }

        double lengthSq = (double)rotation.X * rotation.X
            + (double)rotation.Y * rotation.Y
            + (double)rotation.Z * rotation.Z
            + (double)rotation.W * rotation.W;

        if (!double.IsFinite(lengthSq) || lengthSq <= 0.0)
            throw new ArgumentException("Quaternion must be finite and non-zero.", paramName);

        double invLength = 1.0 / Math.Sqrt(lengthSq);
        return new Quaternion(
            (float)(rotation.X * invLength),
            (float)(rotation.Y * invLength),
            (float)(rotation.Z * invLength),
            (float)(rotation.W * invLength));
    }

    internal static void ValidateFinite(Vector3 value, string paramName)
    {
        if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z))
            throw new ArgumentException("Vector3 components must be finite.", paramName);
    }

    private static void EnsureFiniteOutput(Vector3 value, string paramName)
    {
        if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z))
            throw new OverflowException($"Transformed '{paramName}' overflowed single-precision finite range.");
    }

    private static void EnsureFiniteOutput(Matrix4x4 m, string paramName)
    {
        if (!float.IsFinite(m.M11) || !float.IsFinite(m.M12) || !float.IsFinite(m.M13) || !float.IsFinite(m.M14)
            || !float.IsFinite(m.M21) || !float.IsFinite(m.M22) || !float.IsFinite(m.M23) || !float.IsFinite(m.M24)
            || !float.IsFinite(m.M31) || !float.IsFinite(m.M32) || !float.IsFinite(m.M33) || !float.IsFinite(m.M34)
            || !float.IsFinite(m.M41) || !float.IsFinite(m.M42) || !float.IsFinite(m.M43) || !float.IsFinite(m.M44))
        {
            throw new OverflowException($"Transformed '{paramName}' overflowed single-precision finite range.");
        }
    }

    private static void ValidateFinite(Matrix4x4 m, string paramName)
    {
        if (!float.IsFinite(m.M11) || !float.IsFinite(m.M12) || !float.IsFinite(m.M13) || !float.IsFinite(m.M14)
            || !float.IsFinite(m.M21) || !float.IsFinite(m.M22) || !float.IsFinite(m.M23) || !float.IsFinite(m.M24)
            || !float.IsFinite(m.M31) || !float.IsFinite(m.M32) || !float.IsFinite(m.M33) || !float.IsFinite(m.M34)
            || !float.IsFinite(m.M41) || !float.IsFinite(m.M42) || !float.IsFinite(m.M43) || !float.IsFinite(m.M44))
        {
            throw new ArgumentException("Matrix4x4 components must be finite.", paramName);
        }
    }

    private static void ValidateNonNegativeTriangleIndices(ReadOnlySpan<int> indices, string paramName)
    {
        for (int i = 0; i < indices.Length; i++)
        {
            if (indices[i] < 0)
                throw new ArgumentOutOfRangeException(paramName, indices[i], $"Triangle vertex index at position {i} must be non-negative.");
        }
    }

    private static void ValidatePositiveFiniteScale(double value, string paramName)
    {
        if (!double.IsFinite(value) || value <= 0.0)
            throw new ArgumentOutOfRangeException(paramName, value, "Scale factor must be finite and positive.");

        float single = (float)value;
        double inverse = 1.0 / value;
        float singleInverse = (float)inverse;
        if (!float.IsFinite(single) || single <= 0f
            || !double.IsFinite(inverse) || inverse <= 0.0
            || !float.IsFinite(singleInverse) || singleInverse <= 0f)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                value,
                "Scale factor and its reciprocal must both be finite positive single-precision values.");
        }
    }

    // Semantic signs encode (characterLeftAxisSign, upAxisSign, characterForwardAxisSign).
    private static (int X, int Y, int Z) GetSemanticAxisSigns(CoordinateSystemConvention convention) => convention switch
    {
        CoordinateSystemConvention.MmdLeftHandedYUp => (+1, +1, -1),
        CoordinateSystemConvention.GltfRightHandedYUp => (+1, +1, +1),
        CoordinateSystemConvention.Vrm0RightHandedYUp => (-1, +1, -1),
        CoordinateSystemConvention.UnityLeftHandedYUp => (-1, +1, +1),
        _ => throw new ArgumentOutOfRangeException(nameof(convention), convention, "Unsupported coordinate system convention."),
    };
}
