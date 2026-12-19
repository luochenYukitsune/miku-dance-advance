// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text;

namespace Yukiori.Formats.Pmx.Editing;

internal static class PmxStructureEditValidation
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static int ComputeMinimumSignedIndexSize(int count)
    {
        if (count <= sbyte.MaxValue + 1)
            return 1;
        if (count <= short.MaxValue + 1)
            return 2;
        return 4;
    }

    public static PmxHeader WidenHeaderIndexSizes(
        PmxHeader header,
        int? boneCount = null,
        int? morphCount = null,
        int? rigidBodyCount = null,
        int? textureCount = null)
    {
        int textureWidth = textureCount.HasValue
            ? Math.Max(header.TextureIndexSize, ComputeMinimumSignedIndexSize(textureCount.Value))
            : header.TextureIndexSize;
        int boneWidth = boneCount.HasValue
            ? Math.Max(header.BoneIndexSize, ComputeMinimumSignedIndexSize(boneCount.Value))
            : header.BoneIndexSize;
        int morphWidth = morphCount.HasValue
            ? Math.Max(header.MorphIndexSize, ComputeMinimumSignedIndexSize(morphCount.Value))
            : header.MorphIndexSize;
        int rigidBodyWidth = rigidBodyCount.HasValue
            ? Math.Max(header.RigidBodyIndexSize, ComputeMinimumSignedIndexSize(rigidBodyCount.Value))
            : header.RigidBodyIndexSize;

        return new PmxHeader
        {
            Version = header.Version,
            HeaderDataSize = header.HeaderDataSize,
            TextEncoding = header.TextEncoding,
            AdditionalUvCount = header.AdditionalUvCount,
            VertexIndexSize = header.VertexIndexSize,
            TextureIndexSize = textureWidth,
            MaterialIndexSize = header.MaterialIndexSize,
            BoneIndexSize = boneWidth,
            MorphIndexSize = morphWidth,
            RigidBodyIndexSize = rigidBodyWidth,
        };
    }

    public static void RequireValidText(string? value, string field, bool requireNonWhitespace = false)
    {
        if (value is null)
            throw new ArgumentException($"{field} must not be null.", field);
        if (requireNonWhitespace && string.IsNullOrWhiteSpace(value))
            throw new ArgumentException($"{field} must not be empty or whitespace.", field);
        if (value.Contains('\0'))
            throw new ArgumentException($"{field} must not contain NUL characters.", field);

        try
        {
            _ = StrictUtf8.GetByteCount(value);
        }
        catch (EncoderFallbackException ex)
        {
            throw new ArgumentException($"{field} contains invalid Unicode scalar values.", field, ex);
        }
    }

    public static void RequireFinite(float value, string field)
    {
        if (!float.IsFinite(value))
            throw new ArgumentException($"{field} must be finite (got {value}).", field);
    }

    public static void RequireNonNegativeFinite(float value, string field)
    {
        if (!float.IsFinite(value) || value < 0f)
            throw new ArgumentException($"{field} must be finite and non-negative (got {value}).", field);
    }

    public static void RequirePositiveFinite(float value, string field)
    {
        if (!float.IsFinite(value) || value <= 0f)
            throw new ArgumentException($"{field} must be finite and positive (got {value}).", field);
    }

    public static bool IsFinite(Vector3 value)
        => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    public static bool IsFinite(Vector4 value)
        => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z) && float.IsFinite(value.W);

    public static bool IsFinite(Quaternion value)
        => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z) && float.IsFinite(value.W);

    public static void RequireFinite(Vector3 value, string field)
    {
        if (!IsFinite(value))
            throw new ArgumentException($"{field} must contain only finite components (got {value}).", field);
    }

    public static void RequireFinite(Vector4 value, string field)
    {
        if (!IsFinite(value))
            throw new ArgumentException($"{field} must contain only finite components (got {value}).", field);
    }

    public static void RequireFinite(Quaternion value, string field)
    {
        if (!IsFinite(value))
            throw new ArgumentException($"{field} must contain only finite components (got {value}).", field);
    }

    public static void RequireNonNegativeFinite(Vector3 value, string field)
    {
        RequireFinite(value, field);
        if (value.X < 0f || value.Y < 0f || value.Z < 0f)
            throw new ArgumentException($"{field} components must be non-negative (got {value}).", field);
    }

    public static void RequireRangeBounds(Vector3 lower, Vector3 upper, string field)
    {
        RequireFinite(lower, field + ".lower");
        RequireFinite(upper, field + ".upper");
        if (lower.X > upper.X || lower.Y > upper.Y || lower.Z > upper.Z)
            throw new ArgumentException($"{field} lower limit {lower} must not exceed upper limit {upper}.", field);
    }

    public static void RequireIndexInRange(int index, int count, string field, bool allowNone = false)
    {
        int min = allowNone ? -1 : 0;
        if (index < min || index >= count)
            throw new ArgumentOutOfRangeException(field, index, $"{field} index {index} is outside [{min}, {count}).");
    }

    public static void RequireNoDirectedCycle(
        int nodeCount,
        Func<int, IEnumerable<int>> neighbors,
        string graphName,
        Func<int, bool>? shouldStartAt = null)
    {
        // 0 = unvisited, 1 = visiting (on current recursion stack), 2 = visited
        var state = new byte[nodeCount];
        var stack = new Stack<(int Node, IEnumerator<int> Enumerator)>();

        for (int start = 0; start < nodeCount; start++)
        {
            if (state[start] != 0 || (shouldStartAt is not null && !shouldStartAt(start)))
                continue;

            state[start] = 1;
            stack.Push((start, neighbors(start).GetEnumerator()));

            try
            {
                while (stack.Count > 0)
                {
                    var (current, enumerator) = stack.Peek();
                    if (!enumerator.MoveNext())
                    {
                        enumerator.Dispose();
                        stack.Pop();
                        state[current] = 2;
                        continue;
                    }

                    int next = enumerator.Current;
                    if (next < 0 || next >= nodeCount)
                        continue;

                    if (state[next] == 1)
                        throw new ArgumentException($"Cycle detected in {graphName} involving index {current} -> {next}.", graphName);

                    if (state[next] == 0)
                    {
                        state[next] = 1;
                        stack.Push((next, neighbors(next).GetEnumerator()));
                    }
                }
            }
            finally
            {
                while (stack.Count > 0)
                    stack.Pop().Enumerator.Dispose();
            }
        }
    }

    public static bool IsSafeRelativeTexturePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path[0] is '/' or '\\' || path.Contains(':'))
            return false;

        if (path.EndsWith('/') || path.EndsWith('\\'))
            return false;

        for (int i = 0; i < path.Length; i++)
        {
            char c = path[i];
            if (c < 0x20 || c is ':' or '?' or '*' or '"' or '<' or '>' or '|')
                return false;
        }

        string[] segments = path.Split(['/', '\\'], StringSplitOptions.None);
        bool hasFileSegment = false;
        for (int i = 0; i < segments.Length; i++)
        {
            string segment = segments[i];
            if (segment.Length == 0 || segment == "..")
                return false;

            if (segment == ".")
            {
                if (i == segments.Length - 1)
                    return false;
                continue;
            }

            if (i == segments.Length - 1)
                hasFileSegment = true;
        }

        return hasFileSegment;
    }

    public static string? TryResolveRelativeTexturePath(string baseDirectory, string relativeReference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        if (!IsSafeRelativeTexturePath(relativeReference))
            return null;

        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory)) + Path.DirectorySeparatorChar;
        string normalized = relativeReference
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);
        string fullPath = Path.GetFullPath(Path.Combine(root, normalized));
        StringComparison comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return fullPath.StartsWith(root, comparison) ? fullPath : null;
    }
}
